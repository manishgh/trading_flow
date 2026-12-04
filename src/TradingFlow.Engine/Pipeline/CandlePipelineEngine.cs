using System.Collections.Concurrent;
using System.Threading.Tasks.Dataflow;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Pipeline;

/// <summary>
/// Defines one market-data preparation run. DownloadTimeframes are requested
/// from the provider; RequiredTimeframes are what strategies need. Missing
/// required timeframes are derived from DeriveFromTimeframe when possible.
/// </summary>
public sealed record CandlePipelineRequest(
    IReadOnlyCollection<string> Tickers,
    IReadOnlyCollection<string> DownloadTimeframes,
    IReadOnlyCollection<string> RequiredTimeframes,
    string DeriveFromTimeframe,
    DateTimeOffset Start,
    DateTimeOffset End,
    int BoundedCapacity,
    int WorkerCount,
    bool IncludeExtendedHours = true,
    string ExchangeTimezone = "America/New_York",
    CandleStoreContext? StoreContext = null,
    int MaxRetainedBars = 1_000_000,
    MarketEvidenceOperationalRules? OperationalRules = null,
    DateOnly? CalendarEndDateInclusive = null,
    IReadOnlyCollection<string>? IndicatorTimeframes = null,
    IReadOnlyCollection<string>? ExecutionOnlyTimeframes = null,
    IRollingCandleSeriesStore? RollingExecutionStore = null,
    IRollingCandleSeriesStore? RollingSourceStore = null,
    bool PersistCandleArchive = true,
    bool UseDeterministicProgress = false);

public sealed record CandleEvent(MarketBarEvent MarketEvent)
{
    public string Ticker => MarketEvent.Bar.Ticker;
    public string Timeframe => MarketEvent.Bar.Timeframe;
    public OhlcvBar Bar => MarketEvent.Bar;
}

public sealed record NormalizedCandleEvent(
    string Ticker,
    string Timeframe,
    OhlcvBar Bar);

public sealed record CandlePipelineMetrics(
    int ReadCount,
    int NormalizedCount,
    int GroupedCount,
    int DerivedTimeframeCount,
    int IndicatorWorkItemCount,
    int IndicatorSnapshotSetCount,
    int FailureCount,
    int SessionFilteredCount,
    int IncompleteBarFilteredCount,
    int MaxReadBufferDepth,
    int MaxNormalizeInputDepth,
    int MaxIndicatorInputDepth);

public sealed record CanonicalCandleSeriesSource(string NativeTimeframe, DateTimeOffset StartUtc,
    DateTimeOffset EndUtc, bool IsDerived)
{
    /// <summary>Effective omission and inferred-coverage rules used after applying provider adapters.</summary>
    public bool OmittedSubDailyIntervalsMeanNoQualifyingTrades { get; init; }
}

public sealed record TickerMarketState(
    string Ticker,
    IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> BarsByTimeframe,
    IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> SnapshotsByTimeframe)
{
    public IReadOnlyList<OhlcvBar> AllBars => BarsByTimeframe.Values.SelectMany(x => x).ToArray();

    /// <summary>Whole-series source facts captured at canonical admission, avoiding a second historical scan for subscriptions.</summary>
    public IReadOnlyDictionary<string, MarketSourceBasis> BasisByTimeframe { get; init; } =
        new Dictionary<string, MarketSourceBasis>(StringComparer.OrdinalIgnoreCase);
    /// <summary>Actual admitted native dependency and complete requested seed bounds, captured before derivation.</summary>
    public IReadOnlyDictionary<string, CanonicalCandleSeriesSource> SourceByTimeframe { get; init; } =
        new Dictionary<string, CanonicalCandleSeriesSource>(StringComparer.OrdinalIgnoreCase);
}

public sealed record CandlePipelineResult(
    IReadOnlyDictionary<string, TickerMarketState> TickerStates,
    IReadOnlyDictionary<string, string> Failures,
    CandlePipelineMetrics Metrics)
{
    public IReadOnlyList<OhlcvBar> AllBars => TickerStates.Values.SelectMany(x => x.AllBars).ToArray();

    /// <summary>
    /// The indicator engine (with the run's market evidence profile and calendar) that computed these snapshots, so a later
    /// provisional snapshot (decision-hour timing) is computed exactly as the completed ones were. Null when not produced here.
    /// </summary>
    public IndicatorEngine? Indicators { get; init; }

    /// <summary>A provider-wide HTTP failure confirmed by the batch and every independent retry.</summary>
    public string? SharedProviderFailure { get; init; }
}

internal sealed record TickerTimeframeBars(
    string Ticker,
    string Timeframe,
    IReadOnlyList<OhlcvBar> Bars);

internal sealed record IndicatorComputeResult(
    string Ticker,
    string Timeframe,
    IReadOnlyList<IndicatorSnapshot> Snapshots);

/// <summary>
/// Shared candle preparation engine for backtest, paper, and live flows.
/// It uses bounded TPL Dataflow blocks so large multi-ticker reads can run in
/// parallel while still applying backpressure when normalization/indicator work
/// falls behind provider reads.
/// </summary>
public sealed class CandlePipelineEngine
{
    private const int NormalizedProgressEventInterval = 25_000;
    private static readonly TimeSpan NormalizedProgressMinimumInterval = TimeSpan.FromSeconds(2);

    private readonly MarketDataReplayAdapter replayAdapter = new();
    private readonly ICandleStore candleStore;

    public CandlePipelineEngine(ICandleStore? candleStore = null)
    {
        this.candleStore = candleStore ?? NullCandleStore.Instance;
    }

    public async Task<CandlePipelineResult> RunAsync(
        CandlePipelineRequest request,
        IMarketDataProvider provider,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        if (request.MaxRetainedBars <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "A positive MaxRetainedBars limit is required for every candle pipeline run.");
        }

        var workerCount = ResolveWorkerCount(request.WorkerCount);
        var executionOnlyTimeframes = ValidateRollingExecutionRequest(request);
        var sourceStore = request.RollingSourceStore ?? request.RollingExecutionStore;
        var rollingSeriesKeys = new ConcurrentDictionary<TickerTimeframeKey, byte>();
        var capacity = request.BoundedCapacity <= 0 ? 1000 : request.BoundedCapacity;
        var providerConfirmsSparseNoTradeIntervals =
            provider is IMarketDataCompletenessProvider
            {
                OmittedSubDailyIntervalsMeanNoQualifyingTrades: true
            };
        if (request.UseDeterministicProgress && provider is IMarketSessionScheduleProvider)
            progress?.Report("Reading verified exchange sessions.");
        var marketEvidenceProfile = await ResolveMarketEvidenceProfileAsync(
            request,
            provider,
            cancellationToken);
        var indicatorEngine = new IndicatorEngine(marketEvidenceProfile);
        var resamplingProfile = provider is IMarketSessionScheduleProvider
            ? marketEvidenceProfile
            : new MarketEvidenceProfile(
                "calendar_unverified_resampling_v1",
                MarketEvidenceProfile.DefaultLookbackSessions,
                MarketEvidenceProfile.DefaultMinimumValidSamples,
                request.ExchangeTimezone,
                allowStandardWeekdayFallback: true);
        var barResampler = new BarResampler(resamplingProfile);
        var barsByKey = new ConcurrentDictionary<
            TickerTimeframeKey,
            ConcurrentDictionary<DateTimeOffset, OhlcvBar>>();
        var sourceBases = new ConcurrentDictionary<TickerTimeframeKey, MarketSourceBasis>();
        var retainedBarBudget = new RetainedBarBudget(request.MaxRetainedBars);
        ReplayBarBudgetExceededException? budgetExceeded = null;
        Exception? rollingStoreFailure = null;
        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipelineToken = pipelineCts.Token;
        var failures = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var metrics = new MutablePipelineMetrics();
        var normalizedProgress = new ThrottledCounterProgress(
            request.UseDeterministicProgress ? null : progress,
            NormalizedProgressEventInterval,
            NormalizedProgressMinimumInterval,
            count => $"Normalized {count:N0} candle event(s).");
        var linkOptions = new DataflowLinkOptions
        {
            PropagateCompletion = true
        };

        // Provider reads push into a bounded buffer. This is the first pressure
        // valve when hundreds of symbols produce many candles at once.
        var readBuffer = new BufferBlock<CandleEvent>(new DataflowBlockOptions
        {
            BoundedCapacity = capacity,
            CancellationToken = pipelineToken
        });

        // Normalize is intentionally separate from grouping. Bad bars should
        // fail one ticker/timeframe without poisoning the rest of the batch.
        TransformBlock<CandleEvent, NormalizedCandleEvent?>? normalizeBlock = null;
        normalizeBlock = new TransformBlock<CandleEvent, NormalizedCandleEvent?>(
            candle =>
            {
                try
                {
                    metrics.ObserveNormalizeInputDepth(normalizeBlock!.InputCount);
                    var normalized = Normalize(candle);
                    var count = metrics.IncrementNormalized();
                    normalizedProgress.Report(count);

                    return normalized;
                }
                catch (Exception exception)
                {
                    failures[NormalizeTickerForFailure(candle.Ticker)] = exception.Message;
                    return null;
                }
            },
            new ExecutionDataflowBlockOptions
            {
                BoundedCapacity = capacity,
                MaxDegreeOfParallelism = workerCount,
                EnsureOrdered = false,
                CancellationToken = pipelineToken
            });

        // Grouped bars are the in-memory market state seed. Unique-bar budget
        // reservation happens right after deduplication here, avoiding a second
        // multi-million-entry identity dictionary.
        var groupBlock = new ActionBlock<NormalizedCandleEvent?>(
            normalized =>
            {
                if (normalized is null)
                {
                    return;
                }

                if (!request.IncludeExtendedHours && !IsRegularSessionBar(normalized.Bar.Timestamp, normalized.Timeframe, request.ExchangeTimezone))
                {
                    metrics.IncrementSessionFiltered();
                    return;
                }

                var key = new TickerTimeframeKey(normalized.Ticker, normalized.Timeframe);
                if (request.RollingSourceStore is not null || executionOnlyTimeframes.Contains(normalized.Timeframe))
                {
                    RollingCandleAddResult admitted;
                    try { admitted = sourceStore!.Add(normalized.Bar, pipelineToken); }
                    catch (Exception failure)
                    {
                        Interlocked.CompareExchange(ref rollingStoreFailure, failure, null);
                        pipelineCts.Cancel();
                        throw;
                    }
                    if (admitted == RollingCandleAddResult.Conflict)
                    {
                        failures[normalized.Ticker] =
                            $"{MarketDataUnavailable.BarsUnusable}: Conflicting completed {normalized.Timeframe} bars exist at {normalized.Bar.Timestamp:O}.";
                        return;
                    }
                    rollingSeriesKeys.TryAdd(key, 0);
                    if (admitted == RollingCandleAddResult.Duplicate) return;
                }
                else
                {
                    var bars = barsByKey.GetOrAdd(key, _ => new ConcurrentDictionary<DateTimeOffset, OhlcvBar>());
                    if (!bars.TryAdd(normalized.Bar.Timestamp, normalized.Bar))
                    {
                        if (bars[normalized.Bar.Timestamp] != normalized.Bar)
                            failures[normalized.Ticker] =
                                $"{MarketDataUnavailable.BarsUnusable}: Conflicting completed {normalized.Timeframe} bars exist at {normalized.Bar.Timestamp:O}.";
                        return;
                    }
                }

                sourceBases.AddOrUpdate(key, static (_, bar) => MarketSourceBasis.FromBar(bar),
                    static (_, basis, bar) => basis.Observe(bar), normalized.Bar);

                try
                {
                    retainedBarBudget.ReserveUniqueBar();
                }
                catch (ReplayBarBudgetExceededException exceeded)
                {
                    Interlocked.CompareExchange(ref budgetExceeded, exceeded, null);
                    pipelineCts.Cancel();
                    throw;
                }

                metrics.IncrementGrouped();
            },
            new ExecutionDataflowBlockOptions
            {
                BoundedCapacity = capacity,
                MaxDegreeOfParallelism = workerCount,
                EnsureOrdered = false,
                CancellationToken = pipelineToken
            });

        readBuffer.LinkTo(normalizeBlock, linkOptions);
        normalizeBlock.LinkTo(groupBlock, linkOptions);

        var downloadedTimeframes = request.DownloadTimeframes.Count == 0
            ? request.RequiredTimeframes
            : request.DownloadTimeframes;

        progress?.Report($"Reading market data for {request.Tickers.Count} ticker(s), {downloadedTimeframes.Count} timeframe(s).");
        string? sharedProviderFailure = null;
        try
        {
            // Prefer provider batch reads for API efficiency. If the provider
            // rejects the batch, fallback below isolates the bad ticker instead
            // of taking down the whole run.
            await ReadProviderBarsAsync(request.Tickers);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref budgetExceeded) is { } exceeded)
        {
            throw exceeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReplayBarBudgetExceededException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref rollingStoreFailure) is { } storageFailure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(storageFailure).Throw();
            if (Volatile.Read(ref budgetExceeded) is { } exceeded)
            {
                throw exceeded;
            }

            progress?.Report($"Batch market data read failed: {exception.Message}. Retrying unresolved ticker(s) one at a time.");

            // A paginated batch can fail after yielding a prefix. Retry every
            // ticker independently; logical duplicates are idempotent, while a
            // partial ticker must never be mistaken for complete history.
            var providerFailure = ClassifySharedProviderFailure(exception);
            var retryMatches = 0;
            foreach (var ticker in request.Tickers)
            {
                try
                {
                    await ReadProviderBarsAsync([ticker]);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref budgetExceeded) is { } exceededDuringRetry)
                {
                    throw exceededDuringRetry;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ReplayBarBudgetExceededException)
                {
                    throw;
                }
                catch (Exception tickerException)
                {
                    if (Volatile.Read(ref budgetExceeded) is { } exceededDuringRetry)
                    {
                        throw exceededDuringRetry;
                    }

                    failures[NormalizeTickerForFailure(ticker)] = tickerException.Message;
                    if (providerFailure is not null && ClassifySharedProviderFailure(tickerException) == providerFailure)
                    {
                        retryMatches++;
                    }
                }
            }

            if (providerFailure is not null && request.Tickers.Count > 1 && retryMatches == request.Tickers.Count)
            {
                sharedProviderFailure = $"Historical market data provider {providerFailure} failed for the batch and every independent symbol read.";
            }
        }
        finally
        {
            readBuffer.Complete();
        }

        try
        {
            await groupBlock.Completion;
        }
        catch when (Volatile.Read(ref budgetExceeded) is { } exceeded)
        {
            throw exceeded;
        }

        if (Volatile.Read(ref budgetExceeded) is { } deferredExceeded)
        {
            throw deferredExceeded;
        }

        normalizedProgress.Flush(metrics.NormalizedCount);
        if (request.UseDeterministicProgress)
            progress?.Report($"Normalized {metrics.NormalizedCount:N0} candle event(s).");

        // Any malformed or conflicting bar invalidates the ticker's prepared
        // market state. This prevents parallel normalization order from choosing
        // a nondeterministic winner that a backtest could still evaluate.
        var grouped = barsByKey
            .Where(item => !failures.ContainsKey(item.Key.Ticker))
            .GroupBy(x => x.Key.Ticker, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.ToDictionary(
                    item => item.Key.Timeframe,
                    item => (IReadOnlyList<OhlcvBar>)item.Value.Values.OrderBy(x => x.Timestamp).ToArray(),
                    StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        // Release temporary per-ticker grouping dictionaries before indicator computation to lower peak heap commit.
        barsByKey.Clear();
        // Execution-only frames enter market state as bounded disk windows, never a whole-history dictionary or array.
        foreach (var key in rollingSeriesKeys.Keys.Where(key => !failures.ContainsKey(key.Ticker)))
        {
            if (!grouped.TryGetValue(key.Ticker, out var series))
                grouped.Add(key.Ticker, series = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase));
            series.Add(key.Timeframe, sourceStore!.OpenSeries(key.Ticker, key.Timeframe, cancellationToken));
        }

        foreach (var ticker in request.Tickers)
        {
            if (!grouped.ContainsKey(ticker) && !failures.ContainsKey(ticker))
            {
                failures[ticker] = $"{MarketDataUnavailable.BarsMissing}: No market data bars were returned for ticker {ticker}.";
            }
        }

        // Persist provider bars before deriving so recovery/audit can distinguish
        // raw feed candles from bars created by our resampler.
        await PersistCandlesAsync(request, grouped, "provider", cancellationToken);
        var nativeFrames = grouped.ToDictionary(item => item.Key,
            item => item.Value.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        if (request.UseDeterministicProgress) progress?.Report("Preparing required timeframes from admitted candle series.");
        var derivedBars = DeriveMissingTimeframes(
            request,
            grouped,
            failures,
            metrics,
            providerConfirmsSparseNoTradeIntervals,
            barResampler,
            retainedBarBudget,
            sourceBases,
            cancellationToken,
            request.UseDeterministicProgress ? null : progress);
        await PersistCandlesAsync(request, derivedBars, "derived", cancellationToken);

        foreach (var failedTicker in failures.Keys)
        {
            grouped.Remove(failedTicker);
        }

        var snapshotsByTicker = new ConcurrentDictionary<string, ConcurrentDictionary<string, IReadOnlyList<IndicatorSnapshot>>>(StringComparer.OrdinalIgnoreCase);
        await ComputeIndicatorsAsync(
            grouped,
            request.IndicatorTimeframes,
            snapshotsByTicker,
            workerCount,
            capacity,
            metrics,
            indicatorEngine,
            cancellationToken);

        var sourceBounds = provider as IMarketDataRequestBoundsProvider;
        var states = new ConcurrentDictionary<string, TickerMarketState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ticker, barsByTimeframe) in grouped)
        {
            var sourceStart = sourceBounds?.ResolveRequestStart(ticker, request.Start) ?? request.Start;
            states[ticker] = new TickerMarketState(
                ticker,
                barsByTimeframe,
                snapshotsByTicker.TryGetValue(ticker, out var snapshots)
                    ? snapshots.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, IReadOnlyList<IndicatorSnapshot>>(StringComparer.OrdinalIgnoreCase))
            {
                BasisByTimeframe = barsByTimeframe.Keys.Where(frame => sourceBases.ContainsKey(new(ticker, frame)))
                    .ToDictionary(frame => frame, frame => sourceBases[new(ticker, frame)], StringComparer.OrdinalIgnoreCase),
                SourceByTimeframe = barsByTimeframe.Keys.ToDictionary(frame => frame, frame =>
                    new CanonicalCandleSeriesSource(nativeFrames[ticker].Contains(frame) ? frame : request.DeriveFromTimeframe,
                        sourceStart, request.End, !nativeFrames[ticker].Contains(frame))
                    {
                        OmittedSubDailyIntervalsMeanNoQualifyingTrades = providerConfirmsSparseNoTradeIntervals
                    }, StringComparer.OrdinalIgnoreCase)
            };
        }

        progress?.Report($"Built candle pipeline state for {states.Count}/{request.Tickers.Count} ticker(s).");
        return new CandlePipelineResult(states, failures, metrics.ToImmutable(failures.Count))
        {
            Indicators = indicatorEngine,
            SharedProviderFailure = sharedProviderFailure
        };

        // Report fixed doubling milestones from the serialized source read, regardless of worker timing.
        void ReportProviderReadProgress(int count)
        {
            if (!request.UseDeterministicProgress || progress is null || count % NormalizedProgressEventInterval != 0) return;
            var multiple = count / NormalizedProgressEventInterval;
            if ((multiple & (multiple - 1)) == 0) progress.Report($"Read {count:N0} candle event(s).");
        }

        // Let the caller classify batch and independent read outcomes using the original exception.
        async Task ReadProviderBarsAsync(IReadOnlyCollection<string> tickers)
        {
            await foreach (var providerBar in provider.GetBarsAsync(tickers, downloadedTimeframes, request.Start, request.End, pipelineToken))
            {
                var bar = providerConfirmsSparseNoTradeIntervals &&
                    providerBar.CoverageVerifiedThroughUtc is null
                        ? providerBar with { CoverageVerifiedThroughUtc = request.End.ToUniversalTime() }
                        : providerBar;
                var normalizedBar = CanonicalMarketBarValidator.Normalize(bar);
                var isStructurallyValid = CanonicalMarketBarValidator.IsValid(
                    normalizedBar,
                    requireOneMinuteSource: false,
                    out _);
                if (isStructurallyValid &&
                    !CanonicalMarketBarValidator.IsCompletedAsOf(normalizedBar, request.End))
                {
                    ReportProviderReadProgress(metrics.IncrementRead());
                    metrics.IncrementIncompleteBarFiltered();
                    continue;
                }

                var replayEvent = replayAdapter.Create(
                    normalizedBar,
                    request.StoreContext?.ProviderName ?? provider.GetType().Name,
                    "historical");
                ReportProviderReadProgress(metrics.IncrementRead());
                var accepted = await readBuffer.SendAsync(new CandleEvent(replayEvent), pipelineToken);
                if (!accepted && Volatile.Read(ref budgetExceeded) is { } exceeded)
                {
                    throw exceeded;
                }

                metrics.ObserveReadBufferDepth(readBuffer.Count);
            }
        }
    }

    // A borrowed execution frame cannot also feed indicators or resampling; callers retain the generic path for those strategies.
    private static HashSet<string> ValidateRollingExecutionRequest(CandlePipelineRequest request)
    {
        var frames = new HashSet<string>(request.ExecutionOnlyTimeframes ?? [], StringComparer.OrdinalIgnoreCase);
        if (frames.Count == 0) return frames;
        var downloads = request.DownloadTimeframes.Count == 0 ? request.RequiredTimeframes : request.DownloadTimeframes;
        if (request.RollingExecutionStore is null || request.IndicatorTimeframes is null ||
            frames.Overlaps(request.IndicatorTimeframes) || frames.Contains(request.DeriveFromTimeframe) ||
            frames.Any(frame => !downloads.Contains(frame, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Rolling execution frames require a supplied store, explicit non-overlapping indicator frames, a separate derivation source and original download admission.", nameof(request));
        return frames;
    }

    // Generic symbol errors, omissions and transport exceptions without an
    // explicit provider-wide HTTP status cannot establish a shared outage.
    private static string? ClassifySharedProviderFailure(Exception exception) =>
        exception is HttpRequestException { StatusCode: { } status } ? (int)status switch
        {
            401 or 403 => "authentication or data access",
            429 => "rate limit",
            >= 500 and < 600 => "service",
            _ => null
        } : null;

    // Borrow already sorted provider series so persistence does not allocate a second whole-batch bar array.
    private async Task PersistCandlesAsync(
        CandlePipelineRequest request,
        IReadOnlyDictionary<string, Dictionary<string, IReadOnlyList<OhlcvBar>>> grouped,
        string source,
        CancellationToken cancellationToken)
    {
        if (!request.PersistCandleArchive || request.StoreContext is null)
        {
            return;
        }

        var bars = new SortedCandleSeriesCollection(
            grouped.Values.SelectMany(timeframes => timeframes.Values));
        if (bars.Count == 0)
        {
            return;
        }

        await candleStore.UpsertBarsAsync(
            new CandleStoreWriteRequest(request.StoreContext, source, bars),
            cancellationToken);
    }

    private async Task PersistCandlesAsync(
        CandlePipelineRequest request,
        IReadOnlyCollection<OhlcvBar> bars,
        string source,
        CancellationToken cancellationToken)
    {
        if (!request.PersistCandleArchive || request.StoreContext is null || bars.Count == 0)
        {
            return;
        }

        await candleStore.UpsertBarsAsync(
            new CandleStoreWriteRequest(request.StoreContext, source, bars),
            cancellationToken);
    }

    // Computes IndicatorSnapshots across grouped ticker/timeframe series, restricting to indicatorTimeframes when specified.
    private async Task ComputeIndicatorsAsync(
        IReadOnlyDictionary<string, Dictionary<string, IReadOnlyList<OhlcvBar>>> grouped,
        IReadOnlyCollection<string>? indicatorTimeframes,
        ConcurrentDictionary<string, ConcurrentDictionary<string, IReadOnlyList<IndicatorSnapshot>>> snapshotsByTicker,
        int workerCount,
        int capacity,
        MutablePipelineMetrics metrics,
        IndicatorEngine indicatorEngine,
        CancellationToken cancellationToken)
    {
        var allowedIndicatorTimeframes = indicatorTimeframes is null
            ? null
            : new HashSet<string>(indicatorTimeframes, StringComparer.OrdinalIgnoreCase);
        var linkOptions = new DataflowLinkOptions
        {
            PropagateCompletion = true
        };

        // Indicator work is independent per ticker/timeframe, so this block can
        // fan out safely. Ordering inside each bar list was established earlier.
        TransformBlock<TickerTimeframeBars, IndicatorComputeResult>? indicatorComputeBlock = null;
        indicatorComputeBlock = new TransformBlock<TickerTimeframeBars, IndicatorComputeResult>(
            item =>
            {
                metrics.ObserveIndicatorInputDepth(indicatorComputeBlock!.InputCount);
                metrics.IncrementIndicatorWorkItem();
                var snapshots = ApplySnapshotAvailability(indicatorEngine.Compute(item.Bars), item.Bars);
                return new IndicatorComputeResult(item.Ticker, item.Timeframe, snapshots);
            },
            new ExecutionDataflowBlockOptions
            {
                BoundedCapacity = capacity,
                MaxDegreeOfParallelism = workerCount,
                EnsureOrdered = false,
                CancellationToken = cancellationToken
            });

        var indicatorMaterializeBlock = new ActionBlock<IndicatorComputeResult>(
            result =>
            {
                var tickerSnapshots = snapshotsByTicker.GetOrAdd(
                    result.Ticker,
                    _ => new ConcurrentDictionary<string, IReadOnlyList<IndicatorSnapshot>>(StringComparer.OrdinalIgnoreCase));
                tickerSnapshots[result.Timeframe] = result.Snapshots;
                metrics.IncrementIndicatorSnapshotSet();
            },
            new ExecutionDataflowBlockOptions
            {
                BoundedCapacity = capacity,
                MaxDegreeOfParallelism = workerCount,
                EnsureOrdered = false,
                CancellationToken = cancellationToken
            });

        indicatorComputeBlock.LinkTo(indicatorMaterializeBlock, linkOptions);
        foreach (var item in grouped.SelectMany(tickerGroup => tickerGroup.Value
                     .Where(timeframeGroup => allowedIndicatorTimeframes is null || allowedIndicatorTimeframes.Contains(timeframeGroup.Key))
                     .Select(timeframeGroup => new TickerTimeframeBars(
                         tickerGroup.Key,
                         timeframeGroup.Key,
                         timeframeGroup.Value))))
        {
            await indicatorComputeBlock.SendAsync(item, cancellationToken);
            metrics.ObserveIndicatorInputDepth(indicatorComputeBlock.InputCount);
        }

        indicatorComputeBlock.Complete();
        await indicatorMaterializeBlock.Completion;
    }

    // Batch-reference snapshots obey the same completed-bar and cumulative prerequisite receipt clock as incremental subscriptions.
    private static IReadOnlyList<IndicatorSnapshot> ApplySnapshotAvailability(IReadOnlyList<IndicatorSnapshot> snapshots,
        IReadOnlyList<OhlcvBar> bars)
    {
        var result = new IndicatorSnapshot[snapshots.Count];
        var available = DateTimeOffset.MinValue;
        for (var index = 0; index < snapshots.Count; index++)
        {
            var bar = bars[index];
            var completed = bar.Timestamp.Add(TimeframeParser.Parse(bar.Timeframe));
            var current = bar.KnownAtUtc is { } known && known > completed ? known : completed;
            if (current > available) available = current;
            result[index] = snapshots[index] with { AvailableAtUtc = available > completed ? available : null };
        }
        return result;
    }

    private IReadOnlyCollection<OhlcvBar> DeriveMissingTimeframes(
        CandlePipelineRequest request,
        IDictionary<string, Dictionary<string, IReadOnlyList<OhlcvBar>>> grouped,
        IDictionary<string, string> failures,
        MutablePipelineMetrics metrics,
        bool providerConfirmsSparseNoTradeIntervals,
        BarResampler barResampler,
        RetainedBarBudget retainedBarBudget,
        ConcurrentDictionary<TickerTimeframeKey, MarketSourceBasis> sourceBases,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        var derivedSeries = new List<IReadOnlyList<OhlcvBar>>();
        var totalTickers = grouped.Count;
        var completedTickers = 0;
        var nextProgressReportAt = DateTimeOffset.MinValue;
        foreach (var (ticker, barsByTimeframe) in grouped)
        {
            var missing = request.RequiredTimeframes
                .Where(timeframe => !barsByTimeframe.ContainsKey(timeframe))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (missing.Length == 0)
            {
                completedTickers++;
                continue;
            }

            if (!barsByTimeframe.TryGetValue(request.DeriveFromTimeframe, out var sourceBars))
            {
                failures[ticker] =
                    $"Cannot derive required timeframes [{String.Join(", ", missing)}] because source timeframe {request.DeriveFromTimeframe} was not loaded.";
                completedTickers++;
                continue;
            }

            foreach (var target in missing)
            {
                if (TimeframeParser.Parse(target) < TimeframeParser.Parse(request.DeriveFromTimeframe))
                {
                    failures[ticker] = FinerTimeframeFailure(request, ticker, target);
                    continue;
                }

                var resampled = request.RollingSourceStore is { } store
                    ? ResampleToStore(store, sourceBars, target, request.End, providerConfirmsSparseNoTradeIntervals,
                        barResampler, retainedBarBudget, cancellationToken)
                    : providerConfirmsSparseNoTradeIntervals
                        ? barResampler.ResampleAuthoritativeSparseHistory(sourceBars, target, request.End)
                        : barResampler.ResampleComplete(sourceBars, target);
                MarketSourceBasis? basis = null;
                for (var i = 0; i < resampled.Count; i++)
                {
                    if (request.RollingSourceStore is null) retainedBarBudget.ReserveUniqueBar();
                    basis = basis is null ? MarketSourceBasis.FromBar(resampled[i]) : basis.Observe(resampled[i]);
                }
                if (basis is not null) sourceBases[new(ticker, target)] = basis;
                barsByTimeframe[target] = resampled;
                derivedSeries.Add(resampled);
                metrics.IncrementDerivedTimeframe();
            }

            completedTickers++;
            var now = DateTimeOffset.UtcNow;
            if (progress is not null && (completedTickers == totalTickers || now >= nextProgressReportAt))
            {
                nextProgressReportAt = now.AddSeconds(2);
                progress.Report($"Derived missing timeframes for {completedTickers}/{totalTickers} ticker(s).");
            }
        }

        return new SortedCandleSeriesCollection(derivedSeries);
    }

    // Ordered canonical sources need only one target bucket in memory; the existing resampler still owns coverage and provenance rules.
    private static IReadOnlyList<OhlcvBar> ResampleToStore(IRollingCandleSeriesStore store,
        IReadOnlyList<OhlcvBar> source, string target, DateTimeOffset end, bool sparse, BarResampler resampler,
        RetainedBarBudget retainedBarBudget, CancellationToken cancellationToken)
    {
        if (source.Count == 0) return Array.Empty<OhlcvBar>();
        var bucket = new List<OhlcvBar>();
        DateTimeOffset? start = null;
        foreach (var bar in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = resampler.GetBucketWindow(bar.Timestamp, target).StartUtc;
            if (start is { } previous && previous != next) FlushBucket();
            start = next;
            bucket.Add(bar);
        }
        FlushBucket();
        return store.OpenSeries(source[0].Ticker, target, cancellationToken);

        // Flush completed real records through the shared resampler without inventing absent source intervals.
        void FlushBucket()
        {
            var rows = sparse ? resampler.ResampleAuthoritativeSparseHistory(bucket, target, end)
                : resampler.ResampleComplete(bucket, target);
            foreach (var row in rows)
            {
                retainedBarBudget.ReserveUniqueBar();
                if (store.Add(row, cancellationToken) == RollingCandleAddResult.Conflict)
                    throw new InvalidDataException("A derived canonical interval changed during bounded resampling.");
            }
            bucket.Clear();
        }
    }

    /// <summary>Uses the caller's immutable strategy evidence rules with the provider's actual calendar, preserving production defaults.</summary>
    private static async Task<MarketEvidenceProfile> ResolveMarketEvidenceProfileAsync(
        CandlePipelineRequest request,
        IMarketDataProvider provider,
        CancellationToken cancellationToken)
    {
        if (provider is not IMarketSessionScheduleProvider scheduleProvider)
        {
            return new MarketEvidenceProfile(MarketEvidenceProfile.ProductionVersion,
                MarketEvidenceProfile.DefaultLookbackSessions, MarketEvidenceProfile.DefaultMinimumValidSamples,
                request.ExchangeTimezone, operationalRules: request.OperationalRules,
                allowStandardWeekdayFallback: false);
        }

        var exchangeTimeZone = ResolveTimezone(request.ExchangeTimezone);
        var localStart = TimeZoneInfo.ConvertTime(request.Start, exchangeTimeZone);
        var localEnd = TimeZoneInfo.ConvertTime(request.End, exchangeTimeZone);
        var firstDate = DateOnly.FromDateTime(localStart.DateTime).AddDays(-1);
        var lastRequiredDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(request.End.AddTicks(-1), exchangeTimeZone).DateTime);
        if (request.CalendarEndDateInclusive is { } declaredEnd && declaredEnd < lastRequiredDate)
            throw new ArgumentOutOfRangeException(nameof(request.CalendarEndDateInclusive), "Calendar override cannot omit a source date before the exclusive candle cutoff.");
        var lastDate = request.CalendarEndDateInclusive ?? DateOnly.FromDateTime(localEnd.DateTime).AddDays(1);
        var schedules = await scheduleProvider.LoadMarketSessionSchedulesAsync(
            firstDate,
            lastDate,
            cancellationToken);
        return new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion,
            MarketEvidenceProfile.DefaultLookbackSessions,
            MarketEvidenceProfile.DefaultMinimumValidSamples,
            request.ExchangeTimezone,
            schedules,
            request.OperationalRules ?? MarketEvidenceOperationalRules.Production,
            allowStandardWeekdayFallback: false);
    }

    private static NormalizedCandleEvent Normalize(CandleEvent candle)
    {
        var normalized = CanonicalMarketBarValidator.Normalize(candle.Bar);
        if (!CanonicalMarketBarValidator.IsValid(normalized, requireOneMinuteSource: false, out var failure))
        {
            throw new InvalidOperationException(
                $"{MarketDataUnavailable.BarsUnusable}: Invalid candle for {normalized.Ticker} {normalized.Timeframe} at {normalized.Timestamp:O}: {failure}");
        }

        return new NormalizedCandleEvent(normalized.Ticker, normalized.Timeframe, normalized);
    }

    private static int ResolveWorkerCount(int configuredWorkerCount)
    {
        if (configuredWorkerCount > 0)
        {
            return configuredWorkerCount;
        }

        return Math.Max(1, Environment.ProcessorCount - 1);
    }

    /// <summary>
    /// Why a required timeframe finer than the derivation source is missing for one stock. When that timeframe was downloaded,
    /// the provider simply returned no bars for this stock, which is missing data (a named reason a research screen skips and
    /// counts); when it was never downloaded, the run settings are wrong, which stays an error that stops the run.
    /// </summary>
    private static string FinerTimeframeFailure(CandlePipelineRequest request, string ticker, string target)
    {
        var downloaded = request.DownloadTimeframes.Any(timeframe => timeframe.Equals(target, StringComparison.OrdinalIgnoreCase));
        return downloaded
            ? $"{MarketDataUnavailable.BarsMissing}: the provider returned no {target} bars for {ticker} in the requested window."
            : $"Cannot derive required timeframe {target} from coarser source timeframe {request.DeriveFromTimeframe}. " +
              $"Add {target} to market_data.download_timeframes.";
    }

    private static string NormalizeTickerForFailure(string ticker)
    {
        return String.IsNullOrWhiteSpace(ticker)
            ? "UNKNOWN"
            : ticker.Trim().ToUpperInvariant();
    }

    private static bool IsRegularSessionBar(DateTimeOffset timestamp, string timeframe, string timezoneId)
    {
        var exchangeTime = TimeZoneInfo.ConvertTime(timestamp, ResolveTimezone(timezoneId));
        if (exchangeTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        if (timeframe.EndsWith("d", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var timeOfDay = exchangeTime.TimeOfDay;
        return timeOfDay >= new TimeSpan(9, 30, 0) && timeOfDay < new TimeSpan(16, 0, 0);
    }

    private static TimeZoneInfo ResolveTimezone(string timezoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
        }
        catch (TimeZoneNotFoundException) when (timezoneId.Equals("America/New_York", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private readonly record struct TickerTimeframeKey(string Ticker, string Timeframe);

    // Enforces MaxRetainedBars with a single atomic counter reserved only when a unique bar enters grouped storage.
    private sealed class RetainedBarBudget(int maximumBars)
    {
        private int reservedCount;

        public void ReserveUniqueBar()
        {
            if (Interlocked.Increment(ref reservedCount) > maximumBars)
            {
                throw new ReplayBarBudgetExceededException(maximumBars);
            }
        }
    }

    private sealed class ReplayBarBudgetExceededException(int maximumBars)
        : InvalidOperationException(
            $"Candle replay exceeds the configured retained-bar budget of {maximumBars:N0}. " +
            "Reduce the universe/window or raise engine.max_retained_replay_bars deliberately.");

    private sealed class MutablePipelineMetrics
    {
        private int readCount;
        private int normalizedCount;
        private int groupedCount;
        private int derivedTimeframeCount;
        private int indicatorWorkItemCount;
        private int indicatorSnapshotSetCount;
        private int sessionFilteredCount;
        private int incompleteBarFilteredCount;
        private int maxReadBufferDepth;
        private int maxNormalizeInputDepth;
        private int maxIndicatorInputDepth;

        public int IncrementRead() => Interlocked.Increment(ref readCount);

        public int IncrementNormalized() => Interlocked.Increment(ref normalizedCount);

        public int IncrementGrouped() => Interlocked.Increment(ref groupedCount);

        public int IncrementDerivedTimeframe() => Interlocked.Increment(ref derivedTimeframeCount);

        public int IncrementIndicatorWorkItem() => Interlocked.Increment(ref indicatorWorkItemCount);

        public int IncrementIndicatorSnapshotSet() => Interlocked.Increment(ref indicatorSnapshotSetCount);

        public int IncrementSessionFiltered() => Interlocked.Increment(ref sessionFilteredCount);

        public int IncrementIncompleteBarFiltered() => Interlocked.Increment(ref incompleteBarFilteredCount);

        public int NormalizedCount => Volatile.Read(ref normalizedCount);

        public int ReadCount => Volatile.Read(ref readCount);

        public void ObserveReadBufferDepth(int observed) => ObserveMax(ref maxReadBufferDepth, observed);

        public void ObserveNormalizeInputDepth(int observed) => ObserveMax(ref maxNormalizeInputDepth, observed);

        public void ObserveIndicatorInputDepth(int observed) => ObserveMax(ref maxIndicatorInputDepth, observed);

        public CandlePipelineMetrics ToImmutable(int failureCount)
        {
            return new CandlePipelineMetrics(
                readCount,
                normalizedCount,
                groupedCount,
                derivedTimeframeCount,
                indicatorWorkItemCount,
                indicatorSnapshotSetCount,
                failureCount,
                sessionFilteredCount,
                incompleteBarFilteredCount,
                maxReadBufferDepth,
                maxNormalizeInputDepth,
                maxIndicatorInputDepth);
        }

        private static void ObserveMax(ref int currentMax, int observed)
        {
            var snapshot = currentMax;
            while (observed > snapshot)
            {
                var original = Interlocked.CompareExchange(ref currentMax, observed, snapshot);
                if (original == snapshot)
                {
                    return;
                }

                snapshot = original;
            }
        }
    }

    private sealed class ThrottledCounterProgress(
        IProgress<string>? progress,
        int eventInterval,
        TimeSpan minimumInterval,
        Func<int, string> format)
    {
        private readonly object gate = new();
        private DateTimeOffset lastReportAt = DateTimeOffset.MinValue;
        private int lastReportedCount;

        public void Report(int count)
        {
            if (progress is null || count <= 0 || count % eventInterval != 0)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            lock (gate)
            {
                if (count == lastReportedCount || now - lastReportAt < minimumInterval)
                {
                    return;
                }

                lastReportedCount = count;
                lastReportAt = now;
            }

            progress.Report(format(count));
        }

        public void Flush(int count)
        {
            if (progress is null || count <= 0)
            {
                return;
            }

            lock (gate)
            {
                if (count == lastReportedCount)
                {
                    return;
                }

                lastReportedCount = count;
                lastReportAt = DateTimeOffset.UtcNow;
            }

            progress.Report(format(count));
        }
    }
}
