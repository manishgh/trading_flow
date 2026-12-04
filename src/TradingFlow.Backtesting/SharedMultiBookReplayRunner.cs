using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

/// <summary>
/// Single-process multi-book replay executor implementing <see cref="IMultiBookBacktestExecutor"/>.
/// Partitions admitted books by source compatibility, reads verified source candles once per partition through
/// <see cref="SharedChronologicalMarketStream"/>, computes shared indicators once in chronological session batches,
/// and evaluates each funded book in strict isolation (cash, positions, fills, risk, failures, journals, and artifacts).
/// </summary>
public sealed class SharedMultiBookReplayRunner(
    SimpleYamlReader yamlReader,
    StrategyArtifactCatalog strategyArtifacts,
    IArtifactWriter? artifactWriter = null,
    ILogger<BacktestRunner>? logger = null,
    ConfiguredDataProviders? dataProviders = null,
    IPreparedMarketDataBindingStore? preparedDataBindingStore = null,
    Func<BacktestRunConfig, IIntervalTradePrintSource?>? intervalTradePrintSourceFactory = null) : IMultiBookBacktestExecutor
{
    private readonly SimpleYamlReader yamlReader = yamlReader ?? throw new ArgumentNullException(nameof(yamlReader));
    private readonly StrategyArtifactCatalog strategyArtifacts = strategyArtifacts ?? throw new ArgumentNullException(nameof(strategyArtifacts));
    private readonly IArtifactWriter artifactWriter = artifactWriter ?? AtomicFileArtifactWriter.Instance;
    private readonly ILogger<BacktestRunner> logger = logger ?? NullLogger<BacktestRunner>.Instance;
    private readonly ConfiguredDataProviders dataProviders = dataProviders ?? ConfiguredDataProviders.FromEnvironment();
    private readonly IPreparedMarketDataBindingStore? preparedDataBindingStore = preparedDataBindingStore;
    private readonly Func<BacktestRunConfig, IIntervalTradePrintSource?>? intervalTradePrintSourceFactory = intervalTradePrintSourceFactory;

    /// <summary>
    /// Controls persistent disk indicator caching during single-process multi-book streaming (Decision D4: default off).
    /// </summary>
    public bool UseDiskIndicatorProjectionCache { get; init; }

    /// <summary>
    /// Executes every admitted book in <paramref name="books"/> against the borrowed <paramref name="prepared"/> snapshot,
    /// returning one isolated <see cref="ReplayBookOutcome"/> per book ID without pooling portfolio state across books.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, ReplayBookOutcome>> ExecuteAsync(
        IReadOnlyList<ReplayBookExecution> books,
        PreparedMarketDataHandle prepared,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(books);
        ArgumentNullException.ThrowIfNull(prepared);

        var outcomes = new Dictionary<Guid, ReplayBookOutcome>(books.Count);
        if (books.Count == 0) return outcomes;

        var replayClock = Stopwatch.StartNew();
        var partitions = await PrepareAndPartitionBooksAsync(books, prepared, outcomes, cancellationToken);

        foreach (var (partitionKey, partitionBooks) in partitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ExecutePartitionAsync(partitionKey, partitionBooks, prepared, outcomes, replayClock, cancellationToken);
        }

        return outcomes;
    }

    // Validates and resolves each book independently so one invalid or cancelled book never poisons sibling books.
    private async Task<Dictionary<CompatibilityPartitionKey, List<SharedPartitionBook>>> PrepareAndPartitionBooksAsync(
        IReadOnlyList<ReplayBookExecution> books,
        PreparedMarketDataHandle prepared,
        Dictionary<Guid, ReplayBookOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        var partitions = new Dictionary<CompatibilityPartitionKey, List<SharedPartitionBook>>();

        foreach (var execution in books)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var spec = execution.Book;
            if (execution.CancellationToken.IsCancellationRequested)
            {
                outcomes[spec.BookId] = new ReplayBookOutcome(null, "The book execution was cancelled before replay started.");
                continue;
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, execution.CancellationToken);
                using var observation = ResearchObservationBoundary.Enter(execution.ObservationCutoffUtc);
                using var retrospective = RetrospectiveWishlistExecution.Enter(execution.RetrospectiveWishlist);
                retrospective?.RecordVerifiedPreparation(prepared);

                var scopedRun = NormalizeBookRun(spec);
                var strategies = spec.Strategies.ToArray();
                var helperRunner = CreateScopedRunner(prepared, spec);
                var metadata = await helperRunner.PrepareBookMetadataAsync(scopedRun, strategies, spec.ResultPath, spec.PreparedReference, linked.Token);
                // Verify this book is admitted by the borrowed prepared handle before it can enter a shared partition.
                var bookProvider = prepared.CreateProvider(metadata.ResolvedRun);
                var sparseNoTradeIntervals = bookProvider is IMarketDataCompletenessProvider
                    { OmittedSubDailyIntervalsMeanNoQualifyingTrades: true };
                (bookProvider as IDisposable)?.Dispose();

                var evidenceRules = strategies
                    .Select(s => MarketEvidenceOperationalRules.ForExecutionTimingPolicy(s.AdmissionProfile.ExecutionTimingPolicy))
                    .Distinct()
                    .ToArray();
                if (evidenceRules.Length != 1)
                    throw new InvalidOperationException("Shared market preparation requires strategies with the same admitted price-adjustment basis.");

                var exchangeTimezone = BacktestRunner.ResolveSharedExchangeTimezone(metadata.Strategies);
                var perStockStarts = ResearchScreenDataWindows.Starts(
                    metadata.ResolvedRun,
                    metadata.DataStart,
                    metadata.EvaluationStart,
                    metadata.WindowEnd);

                var partitionBook = new SharedPartitionBook(
                    execution,
                    metadata.ResolvedRun,
                    strategies,
                    metadata.Strategies,
                    metadata.Membership,
                    metadata.PromotionEvidence,
                    metadata.DataStart,
                    metadata.EvaluationStart,
                    metadata.WindowEnd,
                    metadata.RequiredTimeframes,
                    perStockStarts,
                    evidenceRules[0],
                    exchangeTimezone);

                var calendarEndDate = BacktestCalendarBounds.IntradayLastRequiredDate(
                    metadata.ResolvedRun,
                    metadata.WindowEnd,
                    exchangeTimezone);
                var canonicalIntervals = String.Join(",", metadata.ResolvedRun.Intervals
                    .Select(i => i.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                var canonicalRequired = String.Join(",", metadata.RequiredTimeframes
                    .Select(i => i.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                var partitionKey = new CompatibilityPartitionKey(
                    prepared.Summary.SnapshotSha256,
                    metadata.ResolvedRun.Provider.Trim().ToLowerInvariant(),
                    metadata.ResolvedRun.Providers.Alpaca.DataFeed.Trim().ToLowerInvariant(),
                    exchangeTimezone,
                    evidenceRules[0].RequiredAdjustmentPolicy.Trim().ToLowerInvariant(),
                    execution.ObservationCutoffUtc,
                    metadata.DataStart,
                    metadata.WindowEnd,
                    calendarEndDate,
                    metadata.ResolvedRun.DerivedTimeframes.Source.Trim().ToLowerInvariant(),
                    canonicalIntervals,
                    canonicalRequired,
                    sparseNoTradeIntervals,
                    spec.BatchSessions);

                if (!partitions.TryGetValue(partitionKey, out var bucket))
                {
                    bucket = new List<SharedPartitionBook>();
                    partitions.Add(partitionKey, bucket);
                }

                bucket.Add(partitionBook);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcomes[spec.BookId] = new ReplayBookOutcome(null, "The book execution was cancelled during preparation.");
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
            {
                outcomes[spec.BookId] = new ReplayBookOutcome(null, failure.Message);
            }
        }

        return partitions;
    }

    // Prepares shared source data and indicators once for a compatible partition, then replays each book in strict isolation.
    private async Task ExecutePartitionAsync(
        CompatibilityPartitionKey partitionKey,
        IReadOnlyList<SharedPartitionBook> partitionBooks,
        PreparedMarketDataHandle prepared,
        Dictionary<Guid, ReplayBookOutcome> outcomes,
        Stopwatch replayClock,
        CancellationToken cancellationToken)
    {
        var scratchRoot = ResolvePartitionScratchDirectory(partitionBooks[0].Execution.Book.ResultPath);
        var helperRunner = CreateScopedRunner(prepared, partitionBooks[0].Execution.Book);
        SharedChronologicalMarketStream sharedStream;
        try
        {
            sharedStream = await SharedChronologicalMarketStream.PreparePartitionAsync(
                partitionBooks,
                prepared,
                helperRunner,
                scratchRoot,
                partitionKey.BatchSessions,
                prepared.Metrics,
                cancellationToken);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep partition-preparation failures isolated to this partition's books so sibling partitions still publish.
            foreach (var partitionBook in partitionBooks)
            {
                outcomes[partitionBook.Execution.Book.BookId] = new ReplayBookOutcome(null, failure.Message);
            }
            return;
        }

        using var ownedStream = sharedStream;

        foreach (var partitionBook in partitionBooks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var execution = partitionBook.Execution;
            var spec = execution.Book;

            if (execution.CancellationToken.IsCancellationRequested)
            {
                outcomes[spec.BookId] = new ReplayBookOutcome(null, "The book execution was cancelled before book replay.");
                continue;
            }

            var bookWatch = Stopwatch.StartNew();
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, execution.CancellationToken);
                using var observation = ResearchObservationBoundary.Enter(execution.ObservationCutoffUtc);
                using var retrospective = RetrospectiveWishlistExecution.Enter(execution.RetrospectiveWishlist);
                retrospective?.RecordVerifiedPreparation(prepared);

                var bookMarketView = sharedStream.CreateBookMarketView(partitionBook);
                var bookRunner = CreateScopedRunner(prepared, spec);
                var progress = new MetricProgressBridge(prepared.Metrics, replayClock);
                var startedAt = DateTimeOffset.UtcNow;

                var result = await bookRunner.RunValidatedWithSharedMarketAsync(
                    partitionBook.ResolvedRun,
                    partitionBook.RuntimeStrategies,
                    startedAt,
                    spec.ResultPath,
                    bookMarketView,
                    partitionBook.Membership,
                    partitionBook.PromotionEvidence,
                    linked.Token,
                    progress,
                    spec.PreparedReference);

                if (result.CandidateTradeCount > 0)
                {
                    prepared.Metrics.ObserveFirstDecision(replayClock.ElapsedMilliseconds);
                }
                if (result.AcceptedTradeCount > 0)
                {
                    prepared.Metrics.ObserveFirstFill(replayClock.ElapsedMilliseconds);
                }

                outcomes[spec.BookId] = new ReplayBookOutcome(result);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcomes[spec.BookId] = new ReplayBookOutcome(null, "The book execution was cancelled.");
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
            {
                outcomes[spec.BookId] = new ReplayBookOutcome(null, failure.Message);
            }
            finally
            {
                prepared.Metrics.RecordStageTicks("book_replay", bookWatch.ElapsedTicks);
            }
        }
    }

    // Creates a fresh BacktestRunner borrowing the shared verified prepared handle with per-book audit and cache settings.
    private BacktestRunner CreateScopedRunner(PreparedMarketDataHandle prepared, ReplayBookSpec spec) =>
        new(
            yamlReader,
            strategyArtifacts,
            artifactWriter,
            logger,
            marketDataProviderFactory: null,
            decisionContextProvider: null,
            opportunityObserver: null,
            eventPortfolioReplay: null,
            dataProviders: dataProviders,
            preparedDataBindingStore: preparedDataBindingStore,
            intervalTradePrintSourceFactory: intervalTradePrintSourceFactory,
            verifiedPreparedData: prepared)
        {
            CompactIntradayAudit = spec.CompactIntradayAudit,
            UseDiskIndicatorProjectionCache = UseDiskIndicatorProjectionCache,
            ReplayMetrics = prepared.Metrics
        };

    // Applies explicit book cohort and portfolio selections without altering unrelated frozen configuration fields.
    private static BacktestRunConfig NormalizeBookRun(ReplayBookSpec spec)
    {
        var run = spec.Run;
        var tickers = spec.CohortSymbols.Count > 0 ? spec.CohortSymbols : run.Tickers;
        if (!ReferenceEquals(run.Portfolio, spec.Portfolio) || !ReferenceEquals(run.Tickers, tickers))
        {
            run = run with { Portfolio = spec.Portfolio, Tickers = tickers };
        }
        return run;
    }

    // Allocates an isolated transient directory beside the first book's output root for the partition's rolling stores.
    private static string ResolvePartitionScratchDirectory(string resultPath)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(resultPath)) ?? Path.GetTempPath();
        return Path.Combine(parent, ".shared-replay-" + Guid.NewGuid().ToString("N"));
    }

    private sealed record CompatibilityPartitionKey(
        string SnapshotSha256,
        string Provider,
        string DataFeed,
        string ExchangeTimezone,
        string RequiredAdjustmentPolicy,
        DateTimeOffset? ObservationCutoffUtc,
        DateTimeOffset DataStartUtc,
        DateTimeOffset WindowEndUtc,
        DateOnly? CalendarEndDate,
        string DeriveFromTimeframe,
        string CanonicalIntervals,
        string CanonicalRequiredTimeframes,
        bool OmittedSubDailyIntervalsMeanNoQualifyingTrades,
        int BatchSessions);

    // Captures first-decision and first-fill wall-clock latency from BacktestRunner progress updates.
    private sealed class MetricProgressBridge(BacktestReplayMetrics metrics, Stopwatch replayClock) : IProgress<BacktestProgress>
    {
        public void Report(BacktestProgress value)
        {
            if (value.Stage.Equals("running_strategy_ticker", StringComparison.OrdinalIgnoreCase) ||
                value.Stage.Equals("intraday_candidates", StringComparison.OrdinalIgnoreCase))
            {
                metrics.ObserveFirstDecision(replayClock.ElapsedMilliseconds);
            }
            else if (value.Stage.Equals("first_fill", StringComparison.OrdinalIgnoreCase) ||
                     (value.Message?.Contains("first fill", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                metrics.ObserveFirstFill(replayClock.ElapsedMilliseconds);
            }
        }
    }
}
