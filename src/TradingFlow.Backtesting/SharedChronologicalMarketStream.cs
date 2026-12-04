using System.Diagnostics;
using System.Runtime.CompilerServices;
using TradingFlow.Data.Candles;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Backtesting;

/// <summary>Validated book metadata ready to join a compatible shared-replay partition.</summary>
internal sealed record SharedPartitionBook(
    ReplayBookExecution Execution,
    BacktestRunConfig ResolvedRun,
    AuthorizedRuntimeStrategy[] RuntimeStrategies,
    StrategyDefinition[] Strategies,
    UniverseMembership? Membership,
    UniversePromotionEvidence? PromotionEvidence,
    DateTimeOffset DataStartUtc,
    DateTimeOffset EvaluationStartUtc,
    DateTimeOffset WindowEndUtc,
    string[] RequiredTimeframes,
    IReadOnlyDictionary<string, DateTimeOffset> PerStockStartsUtc,
    MarketEvidenceOperationalRules OperationalRules,
    string ExchangeTimezone);

/// <summary>
/// Reads each verified source candle once per compatible partition, derives missing timeframes once,
/// computes shared indicator projections in chronological session batches with bounded memory,
/// and exposes zero-copy per-book <see cref="PreparedBacktestMarket"/> views.
/// </summary>
internal sealed class SharedChronologicalMarketStream : IDisposable
{
    private readonly List<RollingCandleSeriesStore> ownedRollingStores;
    private readonly IndicatorSnapshotSpool? ownedSnapshotSpool;
    private readonly Dictionary<PrefixSeriesKey, TickerMarketState> tickerStatesByPrefix;
    private readonly Dictionary<PrefixSeriesKey, string> failuresByPrefix;
    private readonly Dictionary<(PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey), IReadOnlyList<IndicatorSnapshot>> snapshotsByKey;
    private readonly Dictionary<(string BenchmarkSymbol, DateTimeOffset DataStartUtc, DateTimeOffset WindowEndUtc), IReadOnlyList<OhlcvBar>> benchmarksByKey;
    private readonly IndicatorEngine sharedIndicatorEngine;
    private readonly MarketDataProvenance? sourceProvenance;
    private readonly PreparedMarketDataSummary preparedSummary;
    private readonly string scratchDirectory;
    private bool disposed;

    private SharedChronologicalMarketStream(
        List<RollingCandleSeriesStore> ownedRollingStores,
        IndicatorSnapshotSpool? ownedSnapshotSpool,
        Dictionary<PrefixSeriesKey, TickerMarketState> tickerStatesByPrefix,
        Dictionary<PrefixSeriesKey, string> failuresByPrefix,
        Dictionary<(PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey), IReadOnlyList<IndicatorSnapshot>> snapshotsByKey,
        Dictionary<(string BenchmarkSymbol, DateTimeOffset DataStartUtc, DateTimeOffset WindowEndUtc), IReadOnlyList<OhlcvBar>> benchmarksByKey,
        IndicatorEngine sharedIndicatorEngine,
        MarketDataProvenance? sourceProvenance,
        PreparedMarketDataSummary preparedSummary,
        string scratchDirectory)
    {
        this.ownedRollingStores = ownedRollingStores;
        this.ownedSnapshotSpool = ownedSnapshotSpool;
        this.tickerStatesByPrefix = tickerStatesByPrefix;
        this.failuresByPrefix = failuresByPrefix;
        this.snapshotsByKey = snapshotsByKey;
        this.benchmarksByKey = benchmarksByKey;
        this.sharedIndicatorEngine = sharedIndicatorEngine;
        this.sourceProvenance = sourceProvenance;
        this.preparedSummary = preparedSummary;
        this.scratchDirectory = scratchDirectory;
    }

    internal int BatchCountExecuted { get; private set; }

    /// <summary>
    /// Ingests every unique source series in <paramref name="books"/> once and computes shared indicators in chronological
    /// chunks of <paramref name="batchSessions"/> sessions (zero or negative executes a single full-horizon chunk).
    /// </summary>
    public static async Task<SharedChronologicalMarketStream> PreparePartitionAsync(
        IReadOnlyList<SharedPartitionBook> books,
        PreparedMarketDataHandle prepared,
        BacktestRunner helperRunner,
        string scratchDirectory,
        int batchSessions,
        BacktestReplayMetrics metrics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(books);
        if (books.Count == 0) throw new ArgumentException("Partition requires at least one book.", nameof(books));

        Directory.CreateDirectory(scratchDirectory);
        var rollingStores = new List<RollingCandleSeriesStore>();
        IndicatorSnapshotSpool? snapshotSpool = null;

        try
        {
            var ingestWatch = Stopwatch.StartNew();
            var (tickerStatesByPrefix, failuresByPrefix, sharedIndicatorEngine, sourceProvenance) =
                await IngestUniqueSeriesOnceAsync(books, prepared, rollingStores, scratchDirectory, cancellationToken);
            metrics.RecordStageTicks("shared_market_ingest", ingestWatch.ElapsedTicks);

            var indicatorWatch = Stopwatch.StartNew();
            var (spool, snapshotsByKey, batchCount) = ComputeSharedIndicatorsInBatches(
                books,
                tickerStatesByPrefix,
                sharedIndicatorEngine.EvidenceProfile,
                scratchDirectory,
                batchSessions,
                metrics,
                cancellationToken);
            snapshotSpool = spool;
            metrics.RecordStageTicks("shared_indicators", indicatorWatch.ElapsedTicks);

            var benchmarksByKey = await LoadSharedBenchmarksAsync(
                books,
                prepared,
                helperRunner,
                tickerStatesByPrefix,
                cancellationToken);

            metrics.ObserveScratchBytes(MeasureDirectoryBytes(scratchDirectory));

            return new SharedChronologicalMarketStream(
                rollingStores,
                snapshotSpool,
                tickerStatesByPrefix,
                failuresByPrefix,
                snapshotsByKey,
                benchmarksByKey,
                sharedIndicatorEngine,
                sourceProvenance,
                prepared.Summary,
                scratchDirectory)
            {
                BatchCountExecuted = batchCount
            };
        }
        catch
        {
            snapshotSpool?.Dispose();
            foreach (var store in rollingStores) store.Dispose();
            TryDeleteScratchDirectory(scratchDirectory);
            throw;
        }
    }

    /// <summary>
    /// Builds a zero-copy <see cref="PreparedBacktestMarket"/> view scoped exclusively to <paramref name="book"/>'s
    /// cohort, strategies, prefix origins, and shared benchmark series.
    /// </summary>
    public PreparedBacktestMarket CreateBookMarketView(SharedPartitionBook book)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var plan = StrategySubscriptionPlan.Create(
            book.RuntimeStrategies,
            book.ResolvedRun.Engine.IndicatorWarmupBars,
            book.OperationalRules);

        var states = new Dictionary<string, TickerMarketState>(StringComparer.OrdinalIgnoreCase);
        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var strategySnapshots = new List<PreparedStrategySnapshots>();
        var snapshotSetCount = 0;

        foreach (var ticker in book.ResolvedRun.Tickers)
        {
            var prefixKey = BuildPrefixKey(book, ticker);
            if (failuresByPrefix.TryGetValue(prefixKey, out var failure))
            {
                failures[ticker] = failure;
                continue;
            }

            if (!tickerStatesByPrefix.TryGetValue(prefixKey, out var sharedState))
            {
                continue;
            }

            var defaultSnapshots = new Dictionary<string, IReadOnlyList<IndicatorSnapshot>>(StringComparer.OrdinalIgnoreCase);
            var runtimeById = book.RuntimeStrategies.ToDictionary(r => r.Definition.StrategyId, StringComparer.Ordinal);
            foreach (var consumer in plan.Consumers)
            {
                var consumerSnapshots = new Dictionary<string, IReadOnlyList<IndicatorSnapshot>>(StringComparer.OrdinalIgnoreCase);
                foreach (var timeframe in ResolveConsumerIndicatorFrames(consumer, runtimeById[consumer.Strategy.StrategyId]))
                {
                    var key = consumer.GetIndicatorKey(timeframe);
                    if (snapshotsByKey.TryGetValue((prefixKey, timeframe.ToLowerInvariant(), key), out var series))
                    {
                        consumerSnapshots[timeframe] = series;
                        defaultSnapshots.TryAdd(timeframe, series);
                        snapshotSetCount++;
                    }
                }

                strategySnapshots.Add(new PreparedStrategySnapshots(consumer.Strategy.StrategyId, sharedState.Ticker, consumerSnapshots));
            }

            // Restrict the ticker's visible frames to those required by this book so unrelated sibling timeframes never leak.
            var requiredSet = book.RequiredTimeframes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bookBars = sharedState.BarsByTimeframe
                .Where(pair => requiredSet.Contains(pair.Key) || book.ResolvedRun.Intervals.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var bookBases = sharedState.BasisByTimeframe
                .Where(pair => bookBars.ContainsKey(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var bookSources = sharedState.SourceByTimeframe
                .Where(pair => bookBars.ContainsKey(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

            states[sharedState.Ticker] = sharedState with
            {
                BarsByTimeframe = bookBars,
                SnapshotsByTimeframe = defaultSnapshots,
                BasisByTimeframe = bookBases,
                SourceByTimeframe = bookSources
            };
        }

        var marketMetrics = new CandlePipelineMetrics(
            ReadCount: states.Values.Sum(s => s.BarsByTimeframe.Values.Sum(b => b.Count)),
            NormalizedCount: states.Values.Sum(s => s.BarsByTimeframe.Values.Sum(b => b.Count)),
            GroupedCount: states.Count,
            DerivedTimeframeCount: 0,
            IndicatorWorkItemCount: snapshotSetCount,
            IndicatorSnapshotSetCount: snapshotSetCount,
            FailureCount: failures.Count,
            SessionFilteredCount: 0,
            IncompleteBarFilteredCount: 0,
            MaxReadBufferDepth: 0,
            MaxNormalizeInputDepth: 0,
            MaxIndicatorInputDepth: 0);

        var pipelineResult = new CandlePipelineResult(states, failures, marketMetrics)
        {
            Indicators = sharedIndicatorEngine
        };

        var benchmark = book.ResolvedRun.Validation.Benchmark;
        var benchmarkBars = benchmark.Enabled && !String.IsNullOrWhiteSpace(benchmark.Ticker) &&
            benchmarksByKey.TryGetValue((benchmark.Ticker.Trim().ToUpperInvariant(), book.DataStartUtc, book.WindowEndUtc), out var sharedBenchmark)
                ? sharedBenchmark
                : Array.Empty<OhlcvBar>();

        return new PreparedBacktestMarket(
            pipelineResult,
            benchmarkBars,
            book.DataStartUtc,
            book.EvaluationStartUtc,
            book.EvaluationStartUtc,
            book.WindowEndUtc,
            preparedSummary)
        {
            SourceProvenance = sourceProvenance,
            StrategySnapshots = strategySnapshots,
            PriceBasis = MarketPriceBasis.FromBases(states.Values, sourceProvenance)
        };
    }

    // Disposes owned rolling candle stores and shared indicator spools, then removes this partition's transient scratch folder.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { ownedSnapshotSpool?.Dispose(); } catch { /* Best-effort disposal of transient spool. */ }
        foreach (var store in ownedRollingStores)
        {
            try { store.Dispose(); } catch { /* Best-effort disposal of transient rolling store. */ }
        }
        ownedRollingStores.Clear();
        TryDeleteScratchDirectory(scratchDirectory);
    }

    // Best-effort removal of this partition's transient scratch directory after handles are closed.
    private static void TryDeleteScratchDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch { /* Transient scratch cleanup must not mask a primary error or fail a completed partition. */ }
    }

    // Reads each unique (ticker, prefixStart, windowEnd) stream once into owned RollingCandleSeriesStore(s) with zero archive writes.
    private static async Task<(
        Dictionary<PrefixSeriesKey, TickerMarketState> States,
        Dictionary<PrefixSeriesKey, string> Failures,
        IndicatorEngine IndicatorEngine,
        MarketDataProvenance? Provenance)> IngestUniqueSeriesOnceAsync(
        IReadOnlyList<SharedPartitionBook> books,
        PreparedMarketDataHandle prepared,
        List<RollingCandleSeriesStore> rollingStores,
        string scratchDirectory,
        CancellationToken cancellationToken)
    {
        // Map each unique (ticker, prefixStart, windowEnd) to the first book admitting it and the union of required/download timeframes.
        var uniqueSeries = new Dictionary<PrefixSeriesKey, SeriesIngestionDemand>();
        foreach (var book in books)
        {
            foreach (var ticker in book.ResolvedRun.Tickers)
            {
                var key = BuildPrefixKey(book, ticker);
                if (!uniqueSeries.TryGetValue(key, out var demand))
                {
                    demand = new SeriesIngestionDemand(
                        book,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    uniqueSeries.Add(key, demand);
                }

                foreach (var interval in book.ResolvedRun.Intervals) demand.DownloadTimeframes.Add(interval);
                foreach (var frame in book.RequiredTimeframes) demand.RequiredTimeframes.Add(frame);
            }
        }

        // Group unique series into ingestion buckets where each ticker appears at most once per bucket (so RollingCandleSeriesStore
        // keys never collide when two cohorts request different PrefixStartUtc origins for the same stock).
        var buckets = BuildDisjointTickerBuckets(uniqueSeries);
        var statesByPrefix = new Dictionary<PrefixSeriesKey, TickerMarketState>();
        var failuresByPrefix = new Dictionary<PrefixSeriesKey, string>();
        IndicatorEngine? sharedEngine = null;
        MarketDataProvenance? provenance = null;

        var pipeline = new CandlePipelineEngine(NullCandleStore.Instance);
        var representative = books[0];
        var calendarEndDate = books
            .Select(book => BacktestCalendarBounds.IntradayLastRequiredDate(book.ResolvedRun, book.WindowEndUtc, book.ExchangeTimezone))
            .Where(date => date.HasValue)
            .Select(date => date!.Value)
            .DefaultIfEmpty()
            .Max();
        DateOnly? effectiveCalendarEnd = calendarEndDate == default ? null : calendarEndDate;

        for (var bucketIndex = 0; bucketIndex < buckets.Count; bucketIndex++)
        {
            var bucket = buckets[bucketIndex];
            var storePath = Path.Combine(scratchDirectory, $"shared-rolling-{bucketIndex}-{Guid.NewGuid():N}.sqlite");
            var rollingStore = new RollingCandleSeriesStore(storePath);
            rollingStores.Add(rollingStore);

            var bucketTickers = bucket.Keys.Select(k => k.Ticker).ToArray();
            var downloadTimeframes = bucket.Values.SelectMany(v => v.DownloadTimeframes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var requiredTimeframes = bucket.Values.SelectMany(v => v.RequiredTimeframes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            var providersByBook = new Dictionary<Guid, IMarketDataProvider>();
            // Caches each book's prepared provider instance once per ingestion bucket so each ticker routes to its admitting book.
            IMarketDataProvider ResolveBookProvider(SharedPartitionBook b)
            {
                if (!providersByBook.TryGetValue(b.Execution.Book.BookId, out var p))
                {
                    p = prepared.CreateProvider(b.ResolvedRun);
                    providersByBook.Add(b.Execution.Book.BookId, p);
                }
                return p;
            }

            var routesByTicker = bucket.ToDictionary(
                pair => pair.Key.Ticker,
                pair => (Provider: ResolveBookProvider(pair.Value.OwnerBook), pair.Key.PrefixStartUtc, pair.Key.WindowEndUtc,
                    DownloadFrames: pair.Value.DownloadTimeframes),
                StringComparer.OrdinalIgnoreCase);

            var representativeProvider = ResolveBookProvider(representative);
            provenance ??= MarketPriceBasis.ReadProvenance(representativeProvider);
            var composite = PartitionCompositeProvider.Create(routesByTicker, representativeProvider);
            var wrapped = CompletedBacktestDataProvider.Wrap(composite);

            // Sum per-book bar budgets across the cohort union (clamped to int.MaxValue); each book still enforces its own exact cap in RunPreparedCoreAsync.
            var maxRetained = (int)Math.Min(int.MaxValue, books.Sum(b => (long)b.ResolvedRun.Engine.MaxRetainedReplayBars));
            var boundedCapacity = books.Max(b => b.ResolvedRun.Engine.BoundedCapacity);
            var workerCount = books.Max(b => b.ResolvedRun.Engine.WorkerCount);

            // Always request the representative book's full [DataStartUtc, WindowEndUtc] calendar bounds so PreparedMarketDataHandle's
            // exact calendar pin matches even on Bucket 1+ where every stock has PerStockStartsUtc > DataStartUtc.
            var result = await pipeline.RunAsync(
                new CandlePipelineRequest(
                    bucketTickers,
                    downloadTimeframes,
                    requiredTimeframes,
                    representative.ResolvedRun.DerivedTimeframes.Source,
                    representative.DataStartUtc,
                    representative.WindowEndUtc,
                    boundedCapacity,
                    workerCount,
                    IncludeExtendedHours: true,
                    representative.ExchangeTimezone,
                    StoreContext: null,
                    MaxRetainedBars: maxRetained,
                    OperationalRules: representative.OperationalRules,
                    CalendarEndDateInclusive: effectiveCalendarEnd,
                    IndicatorTimeframes: [],
                    RollingSourceStore: rollingStore,
                    PersistCandleArchive: false,
                    UseDeterministicProgress: true),
                wrapped,
                cancellationToken);

            sharedEngine ??= result.Indicators
                ?? throw new InvalidDataException("Shared partition preparation requires an authoritative exchange calendar.");

            foreach (var key in bucket.Keys)
            {
                if (result.TickerStates.TryGetValue(key.Ticker, out var tickerState))
                {
                    statesByPrefix[key] = tickerState;
                }
                else if (result.Failures.TryGetValue(key.Ticker, out var failure))
                {
                    failuresByPrefix[key] = failure;
                }
            }
        }

        return (statesByPrefix, failuresByPrefix,
            sharedEngine ?? throw new InvalidDataException("Shared partition ingested zero ticker buckets."),
            provenance);
    }

    // Updates each unique (ticker, prefix, timeframe, indicatorKey) calculator once per bar in chronological BatchSessions chunks.
    private static (
        IndicatorSnapshotSpool? Spool,
        Dictionary<(PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey), IReadOnlyList<IndicatorSnapshot>> Snapshots,
        int BatchCount) ComputeSharedIndicatorsInBatches(
        IReadOnlyList<SharedPartitionBook> books,
        IReadOnlyDictionary<PrefixSeriesKey, TickerMarketState> statesByPrefix,
        MarketEvidenceProfile originalProfile,
        string scratchDirectory,
        int batchSessions,
        BacktestReplayMetrics metrics,
        CancellationToken cancellationToken)
    {
        // Collect unique indicator subscriptions across all books in the partition and union their IndicatorFeatureFlags.
        var streamSpecs = new Dictionary<(PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey), SharedIndicatorSpec>();
        foreach (var book in books)
        {
            var plan = StrategySubscriptionPlan.Create(
                book.RuntimeStrategies,
                book.ResolvedRun.Engine.IndicatorWarmupBars,
                book.OperationalRules);

            var runtimeById = book.RuntimeStrategies.ToDictionary(r => r.Definition.StrategyId, StringComparer.Ordinal);
            foreach (var consumer in plan.Consumers)
            {
                MarketEvidenceProfile? consumerProfile = null;
                foreach (var timeframe in ResolveConsumerIndicatorFrames(consumer, runtimeById[consumer.Strategy.StrategyId]))
                {
                    var normalizedFrame = timeframe.ToLowerInvariant();
                    var indicatorKey = consumer.GetIndicatorKey(normalizedFrame);
                    var frameFlags = BacktestRunner.ResolveTimeframeFeatureFlags(consumer.Features.Flags, normalizedFrame);

                    foreach (var ticker in book.ResolvedRun.Tickers)
                    {
                        var prefixKey = BuildPrefixKey(book, ticker);
                        if (!statesByPrefix.TryGetValue(prefixKey, out var state) ||
                            !state.BarsByTimeframe.TryGetValue(normalizedFrame, out var bars))
                        {
                            continue;
                        }

                        var specKey = (prefixKey, normalizedFrame, indicatorKey);
                        if (!streamSpecs.TryGetValue(specKey, out var existing))
                        {
                            consumerProfile ??= consumer.CreateEvidenceProfile(
                                originalProfile.SessionSchedules,
                                originalProfile.OperationalRules);
                            var basis = state.BasisByTimeframe.TryGetValue(normalizedFrame, out var admittedBasis)
                                ? admittedBasis
                                : MarketSourceBasis.FromSeries(bars);
                            streamSpecs.Add(specKey, new SharedIndicatorSpec(
                                specKey,
                                bars,
                                consumerProfile,
                                basis,
                                frameFlags,
                                TimeframeParser.Parse(normalizedFrame)));
                        }
                        else
                        {
                            existing.EnabledFeatures |= frameFlags;
                        }
                    }
                }
            }
        }

        var outputs = new Dictionary<(PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey), IReadOnlyList<IndicatorSnapshot>>();
        if (streamSpecs.Count == 0)
        {
            return (null, outputs, 1);
        }

        var spoolPath = Path.Combine(scratchDirectory, $"shared-indicators-{Guid.NewGuid():N}.sqlite");
        var spool = new IndicatorSnapshotSpool(spoolPath);

        try
        {
            // Build persistent per-stream indicator calculators whose state survives every batch boundary cleanly.
            var streams = new List<ActiveIndicatorStream>(streamSpecs.Count);
            foreach (var spec in streamSpecs.Values.OrderBy(s => s.Key.Prefix.Ticker, StringComparer.Ordinal)
                         .ThenBy(s => s.Key.Timeframe, StringComparer.Ordinal)
                         .ThenBy(s => s.Key.IndicatorKey, StringComparer.Ordinal))
            {
                var target = spool.CreateSeries();
                outputs[spec.Key] = target;
                streams.Add(new ActiveIndicatorStream(
                    spec,
                    new CandleCloseIndicators(spec.Profile, spec.Basis, spec.EnabledFeatures),
                    target));
            }

            var batchEndBoundsUtc = BuildBatchEndBoundsUtc(
                originalProfile.SessionSchedules,
                originalProfile.ExchangeTimeZone,
                books.Min(b => b.DataStartUtc),
                books.Max(b => b.WindowEndUtc),
                batchSessions);

            // Process all subscribed streams chronologically batch by batch; release any temporary bar buffers after each chunk.
            for (var batchIndex = 0; batchIndex < batchEndBoundsUtc.Count; batchIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var isFinalBatch = batchIndex == batchEndBoundsUtc.Count - 1;
                var exclusiveEndUtc = batchEndBoundsUtc[batchIndex];

                foreach (var stream in streams)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bars = stream.Spec.Bars;
                    if (stream.NextIndex >= bars.Count) continue;

                    var batchStopIndex = isFinalBatch
                        ? bars.Count
                        : ResolveBatchStopIndex(bars, stream.NextIndex, exclusiveEndUtc);
                    if (batchStopIndex <= stream.NextIndex) continue;

                    var processed = 0;
                    for (var i = stream.NextIndex; i < batchStopIndex; i++)
                    {
                        var bar = bars[i];
                        var completed = bar.Timestamp.Add(stream.Spec.Duration);
                        var available = bar.KnownAtUtc is { } received && received > completed ? received : completed;
                        if (available > stream.RunningClock) stream.RunningClock = available;
                        var snapshot = stream.Calculator.Append(bar);
                        stream.Target.Append(snapshot with
                        {
                            AvailableAtUtc = stream.RunningClock > completed ? stream.RunningClock : null
                        });
                        processed++;
                    }

                    stream.NextIndex = batchStopIndex;
                    if (processed > 0)
                    {
                        metrics.RecordIndicatorUpdates(stream.Spec.Key.Timeframe, processed);
                    }
                }
            }

            spool.CompleteWrites(cancellationToken);
            return (spool, outputs, batchEndBoundsUtc.Count);
        }
        catch
        {
            spool.Dispose();
            throw;
        }
    }

    // Loads each distinct benchmark series once across the partition, borrowing from already ingested cohort bars when present.
    private static async Task<Dictionary<(string BenchmarkSymbol, DateTimeOffset DataStartUtc, DateTimeOffset WindowEndUtc), IReadOnlyList<OhlcvBar>>>
        LoadSharedBenchmarksAsync(
            IReadOnlyList<SharedPartitionBook> books,
            PreparedMarketDataHandle prepared,
            BacktestRunner helperRunner,
            IReadOnlyDictionary<PrefixSeriesKey, TickerMarketState> statesByPrefix,
            CancellationToken cancellationToken)
    {
        var benchmarks = new Dictionary<(string, DateTimeOffset, DateTimeOffset), IReadOnlyList<OhlcvBar>>();
        foreach (var book in books)
        {
            var benchmark = book.ResolvedRun.Validation.Benchmark;
            if (!benchmark.Enabled || String.IsNullOrWhiteSpace(benchmark.Ticker)) continue;
            var key = (benchmark.Ticker.Trim().ToUpperInvariant(), book.DataStartUtc, book.WindowEndUtc);
            if (benchmarks.ContainsKey(key)) continue;

            var prefixKey = new PrefixSeriesKey(key.Item1, book.DataStartUtc, book.WindowEndUtc);
            if (statesByPrefix.TryGetValue(prefixKey, out var state) &&
                state.BarsByTimeframe.TryGetValue("1d", out var existingDaily))
            {
                benchmarks.Add(key, existingDaily);
                continue;
            }

            var provider = CompletedBacktestDataProvider.Wrap(prepared.CreateProvider(book.ResolvedRun));
            var bars = await helperRunner.LoadSharedBenchmarkBarsAsync(
                book.ResolvedRun,
                provider,
                book.DataStartUtc,
                book.WindowEndUtc,
                retainedMarketBarCount: 0,
                cancellationToken);
            benchmarks.Add(key, bars);
        }

        return benchmarks;
    }

    // Resolves the exact indicator timeframes required by a consumer, omitting dead 5m snapshots when RequiresFiveMinuteSnapshots is false.
    private static IEnumerable<string> ResolveConsumerIndicatorFrames(StrategySubscription consumer, AuthorizedRuntimeStrategy runtime)
    {
        var frames = consumer.IndicatorTimeframes.AsEnumerable();
        if (runtime.AdmissionProfile.ExecutionTimingPolicy == ExecutionRules.DecisionHourAsTradedTimingPolicy)
        {
            frames = frames.Append(ExecutionRules.DecisionHourFillTimeframe);
        }

        foreach (var timeframe in frames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (timeframe.Equals("5m", StringComparison.OrdinalIgnoreCase) && !consumer.Features.RequiresFiveMinuteSnapshots)
            {
                continue;
            }

            yield return timeframe;
        }
    }

    // Builds the unique prefix key for a ticker within a book so differing PrefixStartUtc origins never share IIR indicator state.
    private static PrefixSeriesKey BuildPrefixKey(SharedPartitionBook book, string ticker)
    {
        var normalized = ticker.Trim().ToUpperInvariant();
        var start = book.PerStockStartsUtc.TryGetValue(normalized, out var own) && own > book.DataStartUtc
            ? own
            : book.DataStartUtc;
        return new PrefixSeriesKey(normalized, start, book.WindowEndUtc);
    }

    // Packs unique (ticker, prefixStart, windowEnd) demands into the minimum number of ticker-disjoint ingestion buckets.
    private static List<Dictionary<PrefixSeriesKey, SeriesIngestionDemand>> BuildDisjointTickerBuckets(
        Dictionary<PrefixSeriesKey, SeriesIngestionDemand> uniqueSeries)
    {
        var buckets = new List<Dictionary<PrefixSeriesKey, SeriesIngestionDemand>>();
        var tickersPerBucket = new List<HashSet<string>>();

        foreach (var (key, demand) in uniqueSeries
                     .OrderBy(item => item.Key.PrefixStartUtc)
                     .ThenBy(item => item.Key.Ticker, StringComparer.Ordinal))
        {
            var placed = false;
            for (var i = 0; i < buckets.Count; i++)
            {
                if (!tickersPerBucket[i].Contains(key.Ticker))
                {
                    buckets[i].Add(key, demand);
                    tickersPerBucket[i].Add(key.Ticker);
                    placed = true;
                    break;
                }
            }

            if (!placed)
            {
                buckets.Add(new Dictionary<PrefixSeriesKey, SeriesIngestionDemand> { [key] = demand });
                tickersPerBucket.Add(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key.Ticker });
            }
        }

        return buckets;
    }

    // Partitions trading sessions inside [minStartUtc, maxEndUtc] into chronological chunks of batchSessions sessions each.
    private static IReadOnlyList<DateTimeOffset> BuildBatchEndBoundsUtc(
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules,
        string exchangeTimeZone,
        DateTimeOffset minStartUtc,
        DateTimeOffset maxEndUtc,
        int batchSessions)
    {
        if (batchSessions <= 0)
        {
            return [DateTimeOffset.MaxValue];
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(exchangeTimeZone);
        var startDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(minStartUtc, zone).DateTime);
        var endDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(maxEndUtc, zone).DateTime);
        var tradingDays = schedules.Values
            .Where(s => s.IsTradingDay && s.TradeDate >= startDate && s.TradeDate <= endDate)
            .OrderBy(s => s.TradeDate)
            .ToArray();

        if (tradingDays.Length <= batchSessions)
        {
            return [DateTimeOffset.MaxValue];
        }

        var bounds = new List<DateTimeOffset>((tradingDays.Length + batchSessions - 1) / batchSessions);
        for (var i = batchSessions; i < tradingDays.Length; i += batchSessions)
        {
            var boundaryDate = tradingDays[i].TradeDate;
            var localMidnight = boundaryDate.ToDateTime(TimeOnly.MinValue);
            var utc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localMidnight, zone), TimeSpan.Zero);
            bounds.Add(utc);
        }

        bounds.Add(DateTimeOffset.MaxValue);
        return bounds;
    }

    // Finds the first bar index at or after exclusiveEndUtc without scanning earlier already-processed batches.
    private static int ResolveBatchStopIndex(IReadOnlyList<OhlcvBar> bars, int currentIndex, DateTimeOffset exclusiveEndUtc)
    {
        if (bars is IIndexedCandleSeries indexed)
        {
            return Math.Max(currentIndex, indexed.LowerBoundTimestamp(exclusiveEndUtc));
        }

        var low = currentIndex;
        var high = bars.Count;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (bars[mid].Timestamp < exclusiveEndUtc) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    // Measures total bytes written under the transient partition scratch folder for peak_scratch_bytes telemetry.
    private static long MeasureDirectoryBytes(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { /* Ignore transient lock/delete race. */ }
        }
        return total;
    }

    private readonly record struct PrefixSeriesKey(string Ticker, DateTimeOffset PrefixStartUtc, DateTimeOffset WindowEndUtc);

    private sealed record SeriesIngestionDemand(
        SharedPartitionBook OwnerBook,
        HashSet<string> DownloadTimeframes,
        HashSet<string> RequiredTimeframes);

    private sealed class SharedIndicatorSpec(
        (PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey) key,
        IReadOnlyList<OhlcvBar> bars,
        MarketEvidenceProfile profile,
        MarketSourceBasis? basis,
        IndicatorFeatureFlags enabledFeatures,
        TimeSpan duration)
    {
        public (PrefixSeriesKey Prefix, string Timeframe, string IndicatorKey) Key { get; } = key;
        public IReadOnlyList<OhlcvBar> Bars { get; } = bars;
        public MarketEvidenceProfile Profile { get; } = profile;
        public MarketSourceBasis? Basis { get; } = basis;
        public IndicatorFeatureFlags EnabledFeatures { get; set; } = enabledFeatures;
        public TimeSpan Duration { get; } = duration;
    }

    private sealed class ActiveIndicatorStream(
        SharedIndicatorSpec spec,
        CandleCloseIndicators calculator,
        IndicatorSnapshotSpool.Series target)
    {
        public SharedIndicatorSpec Spec { get; } = spec;
        public CandleCloseIndicators Calculator { get; } = calculator;
        public IndicatorSnapshotSpool.Series Target { get; } = target;
        public int NextIndex { get; set; }
        public DateTimeOffset RunningClock { get; set; } = DateTimeOffset.MinValue;
    }

    // Routes each ticker in a shared partition bucket to the exact admitting book provider and its per-stock prefix start.
    private class PartitionCompositeProvider : IMarketDataProvider, IMarketDataCompletenessProvider, IMarketDataRequestBoundsProvider
    {
        private readonly IReadOnlyDictionary<string, (IMarketDataProvider Provider, DateTimeOffset PrefixStartUtc, DateTimeOffset WindowEndUtc, HashSet<string> DownloadFrames)> routes;
        protected readonly IMarketDataProvider Representative;

        protected PartitionCompositeProvider(
            IReadOnlyDictionary<string, (IMarketDataProvider Provider, DateTimeOffset PrefixStartUtc, DateTimeOffset WindowEndUtc, HashSet<string> DownloadFrames)> routes,
            IMarketDataProvider representative)
        {
            this.routes = routes;
            Representative = representative;
        }

        // Creates a calendar-capable composite provider whenever the representative prepared provider exposes exchange sessions.
        public static PartitionCompositeProvider Create(
            IReadOnlyDictionary<string, (IMarketDataProvider Provider, DateTimeOffset PrefixStartUtc, DateTimeOffset WindowEndUtc, HashSet<string> DownloadFrames)> routes,
            IMarketDataProvider representative) =>
            representative is IMarketSessionScheduleProvider calendar
                ? new CalendarPartitionCompositeProvider(routes, representative, calendar)
                : new PartitionCompositeProvider(routes, representative);

        public bool OmittedSubDailyIntervalsMeanNoQualifyingTrades =>
            routes.Values.Select(r => r.Provider).Distinct()
                .All(p => p is IMarketDataCompletenessProvider { OmittedSubDailyIntervalsMeanNoQualifyingTrades: true });

        public DateTimeOffset ResolveRequestStart(string ticker, DateTimeOffset requestedStart) =>
            routes.TryGetValue(ticker, out var route) ? route.PrefixStartUtc : requestedStart;

        // Reads each ticker once using its exact admitting provider, prefix start, window end, and admitted intervals.
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes,
            DateTimeOffset start,
            DateTimeOffset end,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var ticker in tickers)
            {
                if (!routes.TryGetValue(ticker, out var route)) continue;
                var allowedFrames = timeframes.Where(tf => route.DownloadFrames.Contains(tf)).ToArray();
                if (allowedFrames.Length == 0) continue;
                await foreach (var bar in route.Provider.GetBarsAsync([ticker], allowedFrames, route.PrefixStartUtc, route.WindowEndUtc, cancellationToken))
                {
                    yield return bar;
                }
            }
        }
    }

    private sealed class CalendarPartitionCompositeProvider(
        IReadOnlyDictionary<string, (IMarketDataProvider Provider, DateTimeOffset PrefixStartUtc, DateTimeOffset WindowEndUtc, HashSet<string> DownloadFrames)> routes,
        IMarketDataProvider representative,
        IMarketSessionScheduleProvider calendar)
        : PartitionCompositeProvider(routes, representative), IMarketSessionScheduleProvider
    {
        // Serves authoritative exchange sessions from the prepared representative provider without network fallback.
        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDateInclusive,
            DateOnly endDateInclusive,
            CancellationToken cancellationToken) =>
            calendar.LoadMarketSessionSchedulesAsync(startDateInclusive, endDateInclusive, cancellationToken);
    }
}
