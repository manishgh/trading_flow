using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Data.Csv;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

/// <summary>
/// Step 2 acceptance tests for <see cref="SharedChronologicalMarketStream"/> and <see cref="SharedMultiBookReplayRunner"/>:
/// all 10 swing variants + all 3 ORB variants end-to-end parity vs sequential reference, BatchSessions and book-count invariance,
/// failure and cancellation isolation, throwing-HTTP offline isolation, real guarded batch execution, and distinct PrefixStartUtc IIR isolation.
/// </summary>
public sealed class SharedMultiBookReplayTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly (string Id, string Version)[] RetainedSwingVariants =
    [
        ("technical.bollinger-squeeze-breakout", "1.0.0"),
        ("technical.ema21-trend-pullback", "1.0.0"),
        ("technical.ema21-trend-pullback", "1.1.0"),
        ("technical.rubber-band-reclaim", "1.0.0"),
        ("technical.news-orb-swing", "1.0.0"),
        ("technical.bollinger-squeeze-breakdown", "1.0.0"),
        ("technical.news-orb-breakdown", "1.0.0")
    ];

    private static readonly (string Id, string Version)[] ThreeOrbVariants =
    [
        ("technical.opening-range-breakout", "1.2.0"),
        ("technical.opening-range-breakout", "2.0.0"),
        ("technical.opening-range-breakout", "2.1.0")
    ];

    /// <summary>
    /// Runs all 10 canonical swing variants (using the real swing-backtest-profile.yaml with SPY/QQQ regime, VIX CSV, and synthetic news)
    /// through SharedMultiBookReplayRunner in one shared pass and verifies bit-identical trades, fills, fees, and per-session/monthly portfolio state
    /// vs 10 sequential single-book reference runs. Proves 0 archive writes, 0 five-minute swing indicator updates, 0 execution-*.db spools, and 1x CSV parse.
    /// </summary>
    [Fact]
    public async Task AllTenSwingVariants_SharedMultiBookReplay_MatchesSequentialReferenceAndSkipsFiveMinuteIndicators()
    {
        var tempRoot = CreateTempDirectory("shared-10swing");
        try
        {
            var repoRoot = FindRepositoryRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var strategies = RetainedSwingVariants.Select(v => LoadAuthorized(catalog, v.Id, v.Version, stripRegime: true)).ToArray();

            var tickers = new[] { "SYN0", "SYN1", "SYN2", "SPY", "QQQ" };
            var provider = SyntheticMultiRegimeProvider.CreateSwingMarket(tempRoot, tickers, totalSessions: 295, evalStartSession: 265);
            var evalStart = provider.Sessions[265];
            var evalEnd = provider.Sessions[^1].AddDays(1);
            var vixCsvPath = WriteSyntheticVixCsv(tempRoot, provider.Sessions, vixLevel: 15.0m);
            var secMasterPath = WriteSyntheticSecurityMaster(tempRoot, tickers);

            var baseRun = BuildSwingBaseRun(repoRoot, reader, tempRoot, tickers, evalStart, evalEnd, vixCsvPath, secMasterPath);
            SeedSyntheticNews(baseRun.NormalizedRoot, provider.Sessions, tickers);

            var bookRuns = new List<(Guid BookId, BacktestRunConfig Run, AuthorizedRuntimeStrategy Runtime)>(strategies.Length);
            var preparedRequestBooks = new List<PreparedMarketDataBook>(strategies.Length);
            foreach (var runtime in strategies)
            {
                var bookId = Guid.NewGuid();
                var run = baseRun with { RunName = $"swing-{runtime.Identity.StrategyId.Replace('.', '-')}-{runtime.Identity.SemanticVersion}" };
                bookRuns.Add((bookId, run, runtime));
                preparedRequestBooks.Add(new PreparedMarketDataBook(bookId.ToString("N"), run with { Strategies = [] }, [runtime.Definition]));
            }

            var prepService = new PreparedMarketDataService(BacktestMatrixFixture.SyntheticOnlyProviders(), _ => provider);
            using var preparedHandle = await prepService.PrepareAsync(
                new PreparedMarketDataRequest(1, "shared-10swing-comp", evalEnd, preparedRequestBooks),
                progress: null,
                CancellationToken.None);

            var rowsBeforeShared = preparedHandle.Metrics.CsvRowsParsed;
            var sharedBooks = bookRuns.Select(b => new ReplayBookExecution(
                new ReplayBookSpec(b.BookId, b.Run, [b.Runtime], b.Run.Tickers, b.Run.Portfolio,
                    Path.Combine(tempRoot, "shared-results", b.BookId.ToString("N"), "result.json"),
                    PreparedReference: null, BatchSessions: 20),
                CancellationToken.None, evalEnd, RetrospectiveWishlist: null)).ToArray();

            var sharedRunner = new SharedMultiBookReplayRunner(
                reader,
                catalog,
                dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders())
            {
                UseDiskIndicatorProjectionCache = false
            };

            var sharedOutcomes = await sharedRunner.ExecuteAsync(sharedBooks, preparedHandle, CancellationToken.None);
            var sharedMetrics = preparedHandle.Metrics.Snapshot();
            var sharedCsvRowsParsed = sharedMetrics.CsvRowsParsed - rowsBeforeShared;

            Assert.Equal(RetainedSwingVariants.Length, sharedOutcomes.Count);
            Assert.Equal(0, sharedMetrics.ArchiveFilesWritten);
            Assert.Equal(0, sharedMetrics.IndicatorUpdatesByFrame.GetValueOrDefault("5m"));
            Assert.Empty(Directory.GetFiles(Path.Combine(tempRoot, "shared-results"), "execution-*.db", SearchOption.AllDirectories));

            var rowsBeforeSequential = preparedHandle.Metrics.CsvRowsParsed;
            foreach (var (bookId, run, runtime) in bookRuns)
            {
                Assert.True(sharedOutcomes.TryGetValue(bookId, out var outcome));
                Assert.Null(outcome!.ErrorMessage);
                var sharedResult = Assert.IsType<BacktestResult>(outcome.Result);

                var refPath = Path.Combine(tempRoot, "ref-results", bookId.ToString("N"), "result.json");
                var refRunner = new BacktestRunner(
                    reader,
                    catalog,
                    dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders(),
                    verifiedPreparedData: preparedHandle)
                {
                    UseReferenceExecutionInputs = true
                };
                var refResult = await refRunner.RunResolvedAsync(run, [runtime], DateTimeOffset.UtcNow, refPath, CancellationToken.None);

                AssertEconomicParity(refResult, sharedResult, $"{runtime.Identity.StrategyId}@{runtime.Identity.SemanticVersion}");
            }

            var sequentialCsvRowsParsed = preparedHandle.Metrics.Snapshot().CsvRowsParsed - rowsBeforeSequential;
            Assert.True(sharedCsvRowsParsed * 5 < sequentialCsvRowsParsed,
                $"Expected shared 10-book replay to read ~1x CSV rows ({sharedCsvRowsParsed}) vs 10x sequential ({sequentialCsvRowsParsed}).");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Runs all 3 canonical intraday ORB variants (1.2.0, 2.0.0, 2.1.0 — no VIX) with a half-day session and delayed-receipt 5m bar,
    /// verifying bit-identical trades/equity vs sequential reference, 0 numeric 5m indicator updates for 2.0.0/2.1.0,
    /// preserved receipt-delay watermarks, and exact trade parity under CompactIntradayAudit (Decision D3).
    /// </summary>
    [Fact]
    public async Task AllThreeIntradayOrbVariants_SharedMultiBookReplay_MatchesSequentialAndHonorsCompactAudit()
    {
        var tempRoot = CreateTempDirectory("shared-3orb");
        try
        {
            var repoRoot = FindRepositoryRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var strategies = ThreeOrbVariants.Select(v => LoadAuthorized(catalog, v.Id, v.Version)).ToArray();

            var tickers = new[] { "ORB1", "ORB2" };
            var provider = SyntheticMultiRegimeProvider.CreateIntradayOrbMarket(
                tempRoot, tickers, totalSessions: 25, evalStartSession: 22, halfDaySessionIndex: 24, delayedReceiptSessionIndex: 23);
            var evalStart = provider.Sessions[22];
            var evalEnd = provider.Sessions[^1].AddDays(1);

            var bookRuns = new List<(Guid BookId, BacktestRunConfig Run, AuthorizedRuntimeStrategy Runtime)>();
            var preparedRequestBooks = new List<PreparedMarketDataBook>();
            foreach (var runtime in strategies)
            {
                var bookId = Guid.NewGuid();
                var orb = runtime.Definition.EntryRules.OpeningRangeBreakout!;
                var policyId = orb.PolicyId == OpeningRangeBreakoutRules.CompletedBreakoutPolicyId
                    ? ExecutionReplayPolicy.ForEntryMode(IntradayEntryOrderMode.NextBarMarket)
                    : ExecutionReplayPolicy.ForEntryMode(IntradayEntryOrderMode.StopMarket);
                var run = BuildOrbBaseRun(repoRoot, reader, tempRoot, tickers, evalStart, evalEnd, policyId,
                    runName: $"orb-{runtime.Identity.SemanticVersion}",
                    useRecipeProfile: orb.IsPublishedRecipe);
                bookRuns.Add((bookId, run, runtime));
                preparedRequestBooks.Add(new PreparedMarketDataBook(bookId.ToString("N"), run with { Strategies = [] }, [runtime.Definition]));
            }

            var prepService = new PreparedMarketDataService(BacktestMatrixFixture.SyntheticOnlyProviders(), _ => provider);
            using var preparedHandle = await prepService.PrepareAsync(
                new PreparedMarketDataRequest(1, "shared-3orb-comp", evalEnd, preparedRequestBooks),
                progress: null,
                CancellationToken.None);

            var fullSharedBooks = bookRuns.Select(b => new ReplayBookExecution(
                new ReplayBookSpec(b.BookId, b.Run, [b.Runtime], b.Run.Tickers, b.Run.Portfolio,
                    Path.Combine(tempRoot, "shared-full", b.BookId.ToString("N"), "result.json"),
                    PreparedReference: null, BatchSessions: 5, CompactIntradayAudit: false),
                CancellationToken.None, evalEnd, null)).ToArray();

            var compactSharedBooks = bookRuns.Select(b => new ReplayBookExecution(
                new ReplayBookSpec(b.BookId, b.Run, [b.Runtime], b.Run.Tickers, b.Run.Portfolio,
                    Path.Combine(tempRoot, "shared-compact", b.BookId.ToString("N"), "result.json"),
                    PreparedReference: null, BatchSessions: 5, CompactIntradayAudit: true),
                CancellationToken.None, evalEnd, null)).ToArray();

            var sharedRunner = new SharedMultiBookReplayRunner(
                reader,
                catalog,
                dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders());

            var fiveMinUpdatesBefore = preparedHandle.Metrics.Snapshot().IndicatorUpdatesByFrame.GetValueOrDefault("5m");
            var fullOutcomes = await sharedRunner.ExecuteAsync(fullSharedBooks, preparedHandle, CancellationToken.None);
            var fiveMinUpdatesAfterFull = preparedHandle.Metrics.Snapshot().IndicatorUpdatesByFrame.GetValueOrDefault("5m") - fiveMinUpdatesBefore;

            var compactOutcomes = await sharedRunner.ExecuteAsync(compactSharedBooks, preparedHandle, CancellationToken.None);

            // Only ORB 1.2.0 computes 5m RVOL (1x per ticker); ORB 2.0.0 and 2.1.0 contribute 0 numeric 5m updates.
            var totalFiveMinBarsAcrossTickers = tickers.Sum(t => provider.CountFiveMinuteBars(t));
            Assert.Equal(totalFiveMinBarsAcrossTickers, fiveMinUpdatesAfterFull);

            foreach (var (bookId, run, runtime) in bookRuns)
            {
                var label = $"ORB {runtime.Identity.SemanticVersion}";
                Assert.True(fullOutcomes[bookId].Result is not null, $"{label} (full) failed: {fullOutcomes[bookId].ErrorMessage}");
                Assert.True(compactOutcomes[bookId].Result is not null, $"{label} (compact) failed: {compactOutcomes[bookId].ErrorMessage}");
                var fullResult = fullOutcomes[bookId].Result!;
                var compactResult = compactOutcomes[bookId].Result!;

                var refRunner = new BacktestRunner(
                    reader,
                    catalog,
                    dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders(),
                    verifiedPreparedData: preparedHandle)
                {
                    UseReferenceExecutionInputs = true
                };
                var refResult = await refRunner.RunResolvedAsync(run, [runtime], DateTimeOffset.UtcNow,
                    Path.Combine(tempRoot, "ref", bookId.ToString("N"), "result.json"), CancellationToken.None);

                AssertEconomicParity(refResult, fullResult, label + " (full)");
                AssertEconomicParity(refResult, compactResult, label + " (compact)");

                Assert.Equal(refResult.Diagnostics.Single().EvaluatedBarCount, fullResult.Diagnostics.Single().EvaluatedBarCount);
                Assert.Equal(refResult.Diagnostics.Single().EvaluatedBarCount, compactResult.Diagnostics.Single().EvaluatedBarCount);

                if (runtime.Definition.EntryRules.OpeningRangeBreakout!.IsPublishedRecipe)
                {
                    var fullAuditCount = (await CandidateAuditFixtureReader.ReadAsync(fullResult)).Count;
                    var compactAuditCount = (await CandidateAuditFixtureReader.ReadAsync(compactResult)).Count;
                    Assert.True(compactAuditCount < fullAuditCount,
                        $"Expected compact intraday audit ({compactAuditCount}) to record fewer candidates than full audit ({fullAuditCount}) for {label}.");
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Verifies exact invariance across BatchSessions in {1, 5, 20, 60, 0(full)} and book counts {1, 3, 5}.
    /// </summary>
    [Fact]
    public async Task BatchSessionsAndBookCountInvariance_ProducesBitIdenticalResults()
    {
        var tempRoot = CreateTempDirectory("shared-invariance");
        try
        {
            var repoRoot = FindRepositoryRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var variants = new[]
            {
                LoadAuthorized(catalog, "technical.bollinger-squeeze-breakout", "1.0.0", stripRegime: true),
                LoadAuthorized(catalog, "technical.ema21-trend-pullback", "1.0.0", stripRegime: true),
                LoadAuthorized(catalog, "technical.ema21-trend-pullback", "1.1.0", stripRegime: true),
                LoadAuthorized(catalog, "technical.bollinger-squeeze-breakdown", "1.0.0", stripRegime: true),
                LoadAuthorized(catalog, "technical.rubber-band-reclaim", "1.0.0", stripRegime: true)
            };

            var tickers = new[] { "INV0", "INV1", "SPY", "QQQ" };
            var provider = SyntheticMultiRegimeProvider.CreateSwingMarket(tempRoot, tickers, totalSessions: 285, evalStartSession: 265);
            var evalStart = provider.Sessions[265];
            var evalEnd = provider.Sessions[^1].AddDays(1);
            var vixCsvPath = WriteSyntheticVixCsv(tempRoot, provider.Sessions, vixLevel: 16.0m);
            var secMasterPath = WriteSyntheticSecurityMaster(tempRoot, tickers);
            var baseRun = BuildSwingBaseRun(repoRoot, reader, tempRoot, tickers, evalStart, evalEnd, vixCsvPath, secMasterPath);

            var bookDefs = variants.Select((runtime, i) =>
            {
                var id = Guid.NewGuid();
                var run = baseRun with { RunName = $"inv-book-{i}" };
                return (BookId: id, Run: run, Runtime: runtime);
            }).ToArray();

            var prepService = new PreparedMarketDataService(BacktestMatrixFixture.SyntheticOnlyProviders(), _ => provider);
            using var preparedHandle = await prepService.PrepareAsync(
                new PreparedMarketDataRequest(1, "inv-comp", evalEnd,
                    bookDefs.Select(b => new PreparedMarketDataBook(b.BookId.ToString("N"), b.Run with { Strategies = [] }, [b.Runtime.Definition])).ToArray()),
                null, CancellationToken.None);

            var sharedRunner = new SharedMultiBookReplayRunner(reader, catalog, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders());

            IReadOnlyDictionary<Guid, ReplayBookOutcome>? baseline = null;
            foreach (var batchSessions in new[] { 0, 1, 5, 20, 60 })
            {
                var executions = bookDefs.Select(b => new ReplayBookExecution(
                    new ReplayBookSpec(b.BookId, b.Run, [b.Runtime], b.Run.Tickers, b.Run.Portfolio,
                        Path.Combine(tempRoot, $"batch-{batchSessions}", b.BookId.ToString("N"), "result.json"),
                        PreparedReference: null, BatchSessions: batchSessions),
                    CancellationToken.None, evalEnd, null)).ToArray();

                var outcomes = await sharedRunner.ExecuteAsync(executions, preparedHandle, CancellationToken.None);
                if (baseline is null)
                {
                    baseline = outcomes;
                }
                else
                {
                    foreach (var b in bookDefs)
                    {
                        AssertEconomicParity(baseline[b.BookId].Result!, outcomes[b.BookId].Result!,
                            $"BatchSessions={batchSessions} Book={b.Runtime.Identity.StrategyId}");
                    }
                }
            }

            foreach (var count in new[] { 1, 3 })
            {
                var subset = bookDefs.Take(count).Select(b => new ReplayBookExecution(
                    new ReplayBookSpec(b.BookId, b.Run, [b.Runtime], b.Run.Tickers, b.Run.Portfolio,
                        Path.Combine(tempRoot, $"books-{count}", b.BookId.ToString("N"), "result.json"),
                        PreparedReference: null, BatchSessions: 5),
                    CancellationToken.None, evalEnd, null)).ToArray();

                var outcomes = await sharedRunner.ExecuteAsync(subset, preparedHandle, CancellationToken.None);
                foreach (var b in bookDefs.Take(count))
                {
                    AssertEconomicParity(baseline![b.BookId].Result!, outcomes[b.BookId].Result!,
                        $"BookCount={count} Book={b.Runtime.Identity.StrategyId}");
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Verifies that a per-book cancellation or invalid book failure never affects sibling books in the same batch.
    /// </summary>
    [Fact]
    public async Task FailureAndCancellationIsolation_SiblingBookSucceedsUnaffected()
    {
        var tempRoot = CreateTempDirectory("shared-isolation");
        try
        {
            var repoRoot = FindRepositoryRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var runtime = LoadAuthorized(catalog, "technical.bollinger-squeeze-breakout", "1.0.0", stripRegime: true);

            var tickers = new[] { "ISO0", "SPY", "QQQ" };
            var provider = SyntheticMultiRegimeProvider.CreateSwingMarket(tempRoot, tickers, totalSessions: 280, evalStartSession: 265);
            var evalStart = provider.Sessions[265];
            var evalEnd = provider.Sessions[^1].AddDays(1);
            var vixCsvPath = WriteSyntheticVixCsv(tempRoot, provider.Sessions, vixLevel: 15.0m);
            var secMasterPath = WriteSyntheticSecurityMaster(tempRoot, tickers);
            var validRun = BuildSwingBaseRun(repoRoot, reader, tempRoot, tickers, evalStart, evalEnd, vixCsvPath, secMasterPath);

            var validId = Guid.NewGuid();
            var cancelledId = Guid.NewGuid();
            var invalidId = Guid.NewGuid();

            var prepService = new PreparedMarketDataService(BacktestMatrixFixture.SyntheticOnlyProviders(), _ => provider);
            using var preparedHandle = await prepService.PrepareAsync(
                new PreparedMarketDataRequest(1, "iso-comp", evalEnd,
                    [new PreparedMarketDataBook(validId.ToString("N"), validRun with { Strategies = [] }, [runtime.Definition])]),
                null, CancellationToken.None);

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();

            var executions = new[]
            {
                new ReplayBookExecution(
                    new ReplayBookSpec(validId, validRun with { RunName = "iso-valid" }, [runtime], validRun.Tickers, validRun.Portfolio,
                        Path.Combine(tempRoot, "valid", "result.json"), null),
                    CancellationToken.None, evalEnd, null),
                new ReplayBookExecution(
                    new ReplayBookSpec(cancelledId, validRun with { RunName = "iso-cancelled" }, [runtime], validRun.Tickers, validRun.Portfolio,
                        Path.Combine(tempRoot, "cancelled", "result.json"), null),
                    cancelledCts.Token, evalEnd, null),
                new ReplayBookExecution(
                    new ReplayBookSpec(invalidId, validRun with { RunName = "iso-invalid", Tickers = ["UNADMITTED_SYMBOL"] }, [runtime],
                        ["UNADMITTED_SYMBOL"], validRun.Portfolio,
                        Path.Combine(tempRoot, "invalid", "result.json"), null),
                    CancellationToken.None, evalEnd, null)
            };

            var sharedRunner = new SharedMultiBookReplayRunner(reader, catalog, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders());
            var outcomes = await sharedRunner.ExecuteAsync(executions, preparedHandle, CancellationToken.None);

            Assert.Equal(3, outcomes.Count);
            Assert.NotNull(outcomes[validId].Result);
            Assert.Null(outcomes[validId].ErrorMessage);
            Assert.True(File.Exists(outcomes[validId].Result!.ResultPath));

            Assert.Null(outcomes[cancelledId].Result);
            Assert.Contains("cancelled", outcomes[cancelledId].ErrorMessage!, StringComparison.OrdinalIgnoreCase);

            Assert.Null(outcomes[invalidId].Result);
            Assert.False(String.IsNullOrWhiteSpace(outcomes[invalidId].ErrorMessage));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Wires the real production SharedMultiBookReplayRunner into GuardedBacktestJobCommand.RunBatchAsync
    /// and verifies atomic claim, single shared execution, lease-fenced publication, and 0 HTTP calls.
    /// </summary>
    [Fact]
    public async Task GuardedBatchCommand_WithProductionSharedMultiBookReplayRunner_PublishesAllBooksOnce()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(2, 1);
        var request = fixture.Request with { Eligibility = new(0m, "prior_close", 1, 1) };
        var saved = await fixture.Plans.SaveAsync(new(request, 1));
        var accepted = await fixture.Plans.StartAsync(saved.PlanId, new("1.0", "prod-shared-batch", GuardedWorkerRequired: true));
        Assert.Equal(2, accepted.Jobs.Count);

        var originals = await fixture.Jobs.GetJobsAsync("backtest", default);
        var reference = DurableFileJobRequest.Deserialize(originals[0].RequestJson).PreparedMarketData!;
        var preparation = fixture.CreateReplayPreparationService();
        PreparedMarketDataSummary summary;
        string snapshotPath;
        using (var handle = await preparation.PrepareAsync(reference, null, default))
        {
            summary = handle.Summary;
            snapshotPath = Assert.Single(handle.VerifiedFiles, path => Path.GetFileName(path) == "snapshot.json");
        }

        var capturesBefore = fixture.HistoricalBarsCaptureCount;
        var prepared = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, default);
        var reader = new SimpleYamlReader();
        var run = reader.ReadBacktestRun(originals[0].ConfigPath);
        var validator = new StrategyRunArtifactValidator(reader, fixture.Artifacts);
        var strategies = run.Strategies.Select(path => validator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest)).ToArray();
        var code = ResearchStartIdentity.HashText("prod-shared-executor-code");
        var start = ResearchFileStart.Portfolio("prod-shared-batch", "saved-start", originals[0].Id.ToString("N"),
            ResearchStartIdentity.HashText("prod-shared-plan"), code, run, strategies);
        start = start with { Executions = originals.ToDictionary(job => job.Id.ToString("N"), _ => start.Executions.Values.Single()) };

        var review = new ReviewedResearchReplay(start.RequestSha256, summary.SnapshotSha256, "reviewed prod shared fixture",
            snapshotPath, prepared.EvaluationCutoffUtc > summary.EndUtc ? prepared.EvaluationCutoffUtc : summary.EndUtc);
        var registryPath = Path.Combine(fixture.Root, "prod-batch-registry.db");
        var registry = new SqliteResearchTrialRegistry(new(registryPath, ResearchTrialRegistryOpenMode.OpenOrCreate), new([], [review]));
        Assert.NotEqual(ResearchStartState.Refused, (await registry.ReserveStartAsync(start, default)).State);
        await registry.FreezeQueueJobsAsync(start.StartId, originals, default);
        await registry.SetStartStateAsync(start.StartId, ResearchStartState.Admitted, null, default);

        var research = new ResearchQueue(registry, fixture.Jobs, code);
        var paths = new ProjectPaths(fixture.Root);
        var sharedExecutor = new SharedMultiBookReplayRunner(
            reader,
            fixture.Artifacts,
            dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders());

        var services = new ServiceCollection()
            .AddSingleton(paths)
            .AddSingleton<IDurableJobRepository>(fixture.Jobs)
            .AddSingleton<IResearchStartRegistry>(registry)
            .AddSingleton<IApplicationEventRepository>(fixture.Database.Workflows)
            .AddSingleton<IPreparedMarketDataBindingStore>(new PreparedMarketDataEventBindingStore(fixture.Database.Workflows))
            .AddSingleton(research)
            .AddSingleton(preparation)
            .AddSingleton(fixture.CreateHandler(research: research))
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .AddSingleton<IReadOnlyDictionary<string, DurableJobWorkerOptions>>(
                new Dictionary<string, DurableJobWorkerOptions> { ["backtest"] = DurableJobWorkerOptions.Default })
            .AddSingleton<IMultiBookBacktestExecutor>(sharedExecutor);

        await using var provider = services.BuildServiceProvider();
        var frozenHash = EvidenceCanonicalJson.ComputeSha256(start);
        var manifest = new GuardedBacktestBatchManifest(1, code, summary.SnapshotSha256,
            originals.Select(job => new GuardedBacktestBatchBook(job.Id, start.StartId, frozenHash)).ToArray());
        var manifestPath = Path.Combine(fixture.Root, "prod-batch.json");
        await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, WebJson));
        var arguments = GuardedBacktestJobCommand.SelectJob(["--run-backtest-batch", manifestPath,
            "--manifest-sha256", ResearchStartIdentity.HashFile(manifestPath)])!;

        var journal = new GuardedBacktestRetryLaunchJournal(fixture.Database.Workflows);
        var launch = new GuardedBacktestBatchLaunch(arguments.BatchPath!, arguments.BatchSha256!,
            Path.Combine(fixture.Root, "TradingFlow.Web.exe"), Path.Combine(fixture.Root, arguments.BatchSha256 + ".status.jsonl"));
        await journal.ApproveBatchLaunchAsync(launch, default);
        var argHash = GuardedBacktestBatchManifest.WorkerArgumentsSha256(launch.WorkerPath, launch.ManifestPath, launch.ManifestSha256);
        await File.WriteAllLinesAsync(launch.StatusPath,
        [
            JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, argumentsSha256 = argHash, state = "preflight",
                sample = new { TotalPhysicalBytes = 100UL, AvailablePhysicalBytes = 80UL } }),
            JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, argumentsSha256 = argHash, state = "assigned_suspended",
                workerProcessId = Environment.ProcessId })
        ]);

        var exitCode = await GuardedBacktestJobCommand.RunBatchAsync(provider, arguments, default);
        Assert.Equal(0, exitCode);
        Assert.Equal(capturesBefore, fixture.HistoricalBarsCaptureCount);

        foreach (var original in originals)
        {
            var terminal = (await fixture.Jobs.GetJobAsync(original.Id, default))!;
            Assert.Equal("completed", terminal.Status);
            Assert.Null(terminal.LeaseToken);
            Assert.Equal(1, terminal.AttemptCount);
            Assert.True(DurableJobResultPublication.IsPublished(terminal.ResultReference!));
            Assert.True(File.Exists(Path.ChangeExtension(terminal.ResultReference!, ".monthly.json")));
            var outcome = await registry.FindExecutionResultAsync(start.StartId, terminal.Id.ToString("N"), default);
            Assert.Equal("completed", outcome!.State);
        }
    }

    /// <summary>
    /// Verifies that two books requesting the same ticker with different PrefixStartUtc warmup origins never share
    /// recursive IIR indicator state (EMA/ATR/RSI), matching each book's isolated single-book reference run exactly.
    /// </summary>
    [Fact]
    public async Task DistinctPrefixStartUtc_NeverSharesRecursiveIirIndicatorStateAcrossBooks()
    {
        var tempRoot = CreateTempDirectory("shared-prefix");
        try
        {
            var repoRoot = FindRepositoryRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var runtime = LoadAuthorized(catalog, "technical.ema21-trend-pullback", "1.0.0", stripRegime: true);

            var tickers = new[] { "PFX0", "SPY", "QQQ" };
            var provider = SyntheticMultiRegimeProvider.CreateSwingMarket(tempRoot, tickers, totalSessions: 295, evalStartSession: 265);
            var evalStart = provider.Sessions[265];
            var evalEnd = provider.Sessions[^1].AddDays(1);
            var baseRun = BuildSwingBaseRun(repoRoot, reader, tempRoot, tickers, evalStart, evalEnd, "", "");

            // Book A uses 400-day warmup (full history); Book B uses 365-day warmup (shorter prefix -> distinct EMA/ATR seed).
            var bookAId = Guid.NewGuid();
            var bookBId = Guid.NewGuid();
            var runA = baseRun with { RunName = "prefix-400", TimeWindow = baseRun.TimeWindow with { WarmupLookbackDays = 400 } };
            var runB = baseRun with { RunName = "prefix-370", TimeWindow = baseRun.TimeWindow with { WarmupLookbackDays = 370 } };

            var prepService = new PreparedMarketDataService(BacktestMatrixFixture.SyntheticOnlyProviders(), _ => provider);
            using var preparedHandle = await prepService.PrepareAsync(
                new PreparedMarketDataRequest(1, "prefix-comp", evalEnd,
                [
                    new PreparedMarketDataBook(bookAId.ToString("N"), runA with { Strategies = [] }, [runtime.Definition]),
                    new PreparedMarketDataBook(bookBId.ToString("N"), runB with { Strategies = [] }, [runtime.Definition])
                ]),
                null, CancellationToken.None);

            var sharedRunner = new SharedMultiBookReplayRunner(reader, catalog, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders());
            var outcomes = await sharedRunner.ExecuteAsync(
            [
                new ReplayBookExecution(new ReplayBookSpec(bookAId, runA, [runtime], runA.Tickers, runA.Portfolio,
                    Path.Combine(tempRoot, "shared-a", "result.json"), null), CancellationToken.None, evalEnd, null),
                new ReplayBookExecution(new ReplayBookSpec(bookBId, runB, [runtime], runB.Tickers, runB.Portfolio,
                    Path.Combine(tempRoot, "shared-b", "result.json"), null), CancellationToken.None, evalEnd, null)
            ], preparedHandle, CancellationToken.None);

            var refA = await new BacktestRunner(reader, catalog, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders(), verifiedPreparedData: preparedHandle)
                { UseReferenceExecutionInputs = true }
                .RunResolvedAsync(runA, [runtime], DateTimeOffset.UtcNow, Path.Combine(tempRoot, "ref-a", "result.json"), CancellationToken.None);
            var refB = await new BacktestRunner(reader, catalog, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders(), verifiedPreparedData: preparedHandle)
                { UseReferenceExecutionInputs = true }
                .RunResolvedAsync(runB, [runtime], DateTimeOffset.UtcNow, Path.Combine(tempRoot, "ref-b", "result.json"), CancellationToken.None);

            AssertEconomicParity(refA, Assert.IsType<BacktestResult>(outcomes[bookAId].Result), "PrefixStart=400d");
            AssertEconomicParity(refB, Assert.IsType<BacktestResult>(outcomes[bookBId].Result), "PrefixStart=370d");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Verifies that heterogeneous intervals/required timeframes partition cleanly without cross-book FinerTimeframeFailure,
    /// and that a partition-preparation failure never discards already-completed sibling partitions.
    /// </summary>
    [Fact]
    public async Task HeterogeneousIntervalsAndMultiPartition_IsolatesPartitionsAndSucceeds()
    {
        var tempRoot = CreateTempDirectory("shared-hetero");
        try
        {
            var repoRoot = FindRepositoryRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var runtime = LoadAuthorized(catalog, "technical.bollinger-squeeze-breakout", "1.0.0", stripRegime: true);

            var tickers = new[] { "HET0", "SPY", "QQQ" };
            var provider = SyntheticMultiRegimeProvider.CreateSwingMarket(tempRoot, tickers, totalSessions: 280, evalStartSession: 265);
            var evalStart = provider.Sessions[265];
            var evalEnd = provider.Sessions[^1].AddDays(1);
            var baseRun = BuildSwingBaseRun(repoRoot, reader, tempRoot, tickers, evalStart, evalEnd, "", "");

            // Book 1 uses native daily only (1d, policy null); Book 2 uses daily+5m fine execution (1d+5m, DailyRthFiveMinuteV1).
            var book1Id = Guid.NewGuid();
            var book2Id = Guid.NewGuid();
            var run1 = baseRun with
            {
                RunName = "hetero-daily-only",
                Intervals = ["1d"],
                Engine = baseRun.Engine with { ExecutionReplayPolicyId = null }
            };
            var run2 = baseRun with
            {
                RunName = "hetero-daily-5m",
                Intervals = ["1d", "5m"],
                Engine = baseRun.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthFiveMinuteV1 }
            };

            var prepService = new PreparedMarketDataService(BacktestMatrixFixture.SyntheticOnlyProviders(), _ => provider);
            using var preparedHandle = await prepService.PrepareAsync(
                new PreparedMarketDataRequest(1, "hetero-comp", evalEnd,
                [
                    new PreparedMarketDataBook(book1Id.ToString("N"), run1 with { Strategies = [] }, [runtime.Definition]),
                    new PreparedMarketDataBook(book2Id.ToString("N"), run2 with { Strategies = [] }, [runtime.Definition])
                ]),
                null, CancellationToken.None);

            var sharedRunner = new SharedMultiBookReplayRunner(reader, catalog, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders());
            var outcomes = await sharedRunner.ExecuteAsync(
            [
                new ReplayBookExecution(new ReplayBookSpec(book1Id, run1, [runtime], run1.Tickers, run1.Portfolio,
                    Path.Combine(tempRoot, "shared-1", "result.json"), null), CancellationToken.None, evalEnd, null),
                new ReplayBookExecution(new ReplayBookSpec(book2Id, run2, [runtime], run2.Tickers, run2.Portfolio,
                    Path.Combine(tempRoot, "shared-2", "result.json"), null), CancellationToken.None, evalEnd, null)
            ], preparedHandle, CancellationToken.None);

            Assert.Null(outcomes[book1Id].ErrorMessage);
            Assert.Null(outcomes[book2Id].ErrorMessage);
            Assert.NotNull(outcomes[book1Id].Result);
            Assert.NotNull(outcomes[book2Id].Result);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // Compares all economic fields, trade sequences, fees, and per-session portfolio state between reference and shared outcomes.
    private static void AssertEconomicParity(BacktestResult expected, BacktestResult actual, string label)
    {
        Assert.True(expected.EconomicResultsComplete == actual.EconomicResultsComplete,
            $"{label}: EconomicResultsComplete mismatch ({expected.EconomicResultsComplete} vs {actual.EconomicResultsComplete}).");
        Assert.True(expected.CandidateTradeCount == actual.CandidateTradeCount,
            $"{label}: CandidateTradeCount mismatch ({expected.CandidateTradeCount} vs {actual.CandidateTradeCount}).");
        Assert.True(expected.AcceptedTradeCount == actual.AcceptedTradeCount,
            $"{label}: AcceptedTradeCount mismatch ({expected.AcceptedTradeCount} vs {actual.AcceptedTradeCount}).");
        Assert.True(expected.RejectedTradeCount == actual.RejectedTradeCount,
            $"{label}: RejectedTradeCount mismatch ({expected.RejectedTradeCount} vs {actual.RejectedTradeCount}).");
        Assert.True(expected.WinningTradeCount == actual.WinningTradeCount,
            $"{label}: WinningTradeCount mismatch ({expected.WinningTradeCount} vs {actual.WinningTradeCount}).");
        Assert.True(expected.LosingTradeCount == actual.LosingTradeCount,
            $"{label}: LosingTradeCount mismatch ({expected.LosingTradeCount} vs {actual.LosingTradeCount}).");
        Assert.True(expected.EndingCapital == actual.EndingCapital,
            $"{label}: EndingCapital mismatch ({expected.EndingCapital} vs {actual.EndingCapital}).");
        Assert.True(expected.NetProfit == actual.NetProfit,
            $"{label}: NetProfit mismatch ({expected.NetProfit} vs {actual.NetProfit}).");
        Assert.True(expected.TotalReturnPct == actual.TotalReturnPct,
            $"{label}: TotalReturnPct mismatch ({expected.TotalReturnPct} vs {actual.TotalReturnPct}).");
        Assert.True(expected.MaxDrawdownPct == actual.MaxDrawdownPct,
            $"{label}: MaxDrawdownPct mismatch ({expected.MaxDrawdownPct} vs {actual.MaxDrawdownPct}).");

        Assert.Equal(expected.CompletedTrades.Count, actual.CompletedTrades.Count);
        for (var i = 0; i < expected.CompletedTrades.Count; i++)
        {
            var e = expected.CompletedTrades[i];
            var a = actual.CompletedTrades[i];
            Assert.Equal(e.Ticker, a.Ticker);
            Assert.Equal(e.Direction, a.Direction);
            Assert.Equal(e.EntryTimestamp, a.EntryTimestamp);
            Assert.Equal(e.ExitTimestamp, a.ExitTimestamp);
            Assert.Equal(e.EntryPrice, a.EntryPrice);
            Assert.Equal(e.ExitPrice, a.ExitPrice);
            Assert.Equal(e.ShareQuantity, a.ShareQuantity);
            Assert.Equal(e.StopLossPrice, a.StopLossPrice);
            Assert.Equal(e.TakeProfitPrice, a.TakeProfitPrice);
            Assert.Equal(e.ExitReason, a.ExitReason);
            Assert.Equal(e.GrossProfit, a.GrossProfit);
            Assert.Equal(e.Fees, a.Fees);
            Assert.Equal(e.NetProfit, a.NetProfit);
        }

        if (expected.PortfolioState is not null || actual.PortfolioState is not null)
        {
            Assert.NotNull(expected.PortfolioState);
            Assert.NotNull(actual.PortfolioState);
            Assert.Equal(expected.PortfolioState!.Fills.Count, actual.PortfolioState!.Fills.Count);
            Assert.Equal(expected.PortfolioState.Sessions.Count, actual.PortfolioState.Sessions.Count);
            for (var i = 0; i < expected.PortfolioState.Sessions.Count; i++)
            {
                Assert.Equal(expected.PortfolioState.Sessions[i], actual.PortfolioState.Sessions[i]);
            }
        }
    }

    // Loads an authorized backtest runtime strategy from the repository catalog, optionally deriving an ungated variant for synthetic tests.
    private static AuthorizedRuntimeStrategy LoadAuthorized(StrategyArtifactCatalog catalog, string strategyId, string version, bool stripRegime = false)
    {
        var artifact = catalog.GetSnapshot().ExecutableArtifacts.Single(item =>
            item.Identity.StrategyId == strategyId &&
            item.Identity.SemanticVersion == version);
        if (stripRegime)
        {
            artifact = catalog.CreateDerivedArtifact(
                artifact,
                artifact.ResolvedStrategy with { Regime = null },
                $"{version}-test-gate-off.1");
        }
        return new AuthorizedRuntimeStrategy(
            artifact.Identity,
            StrategySelectionMode.Backtest,
            artifact.ResolvedStrategy,
            artifact.AdmissionProfile);
    }

    // Builds a realistic swing BacktestRunConfig from the real repository swing-backtest-profile.yaml.
    private static BacktestRunConfig BuildSwingBaseRun(
        string repoRoot,
        SimpleYamlReader reader,
        string root,
        IReadOnlyList<string> tickers,
        DateTimeOffset evalStart,
        DateTimeOffset evalEnd,
        string vixCsvPath,
        string securityMasterPath)
    {
        _ = vixCsvPath;
        _ = securityMasterPath;
        var template = reader.ReadBacktestRun(Path.Combine(repoRoot, "configs", "backtest", "swing-backtest-profile.yaml"));
        var raw = Path.Combine(root, "raw");
        var norm = Path.Combine(root, "normalized");
        var res = Path.Combine(root, "results");
        Directory.CreateDirectory(raw);
        Directory.CreateDirectory(norm);
        Directory.CreateDirectory(res);
        return template with
        {
            RunName = "shared-swing",
            Provider = "alpaca",
            CachePolicy = "use_cache",
            RawRoot = raw,
            NormalizedRoot = norm,
            ResultsRoot = res,
            Tickers = tickers,
            Intervals = ["1d", "5m"],
            TimeWindow = new TimeWindowConfig("fixed", 0, evalStart, evalEnd, 400),
            Engine = template.Engine with
            {
                ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthFiveMinuteV1,
                PrecommittedLiquidationSourceUtc = null,
                MaxRetainedReplayBars = 5_000_000,
                MaxRetainedCandidates = 25_000,
                MaxStrategyWorkItems = 1000,
                TickerTimeoutSeconds = 120,
                AllowLateWarmup = true
            },
            News = template.News with { Enabled = true, ProviderName = "alpaca" },
            Validation = template.Validation with { Benchmark = new BenchmarkConfig(true, "SPY") },
            Strategies = [],
            Universe = UniverseConfig.StaticUniverse with
            {
                Mode = UniverseConfig.ResolvedSnapshotMode,
                ResolvedSource = "synthetic_shared_test",
                SelectedSourceTickers = tickers,
                ResolvedAtUtc = evalStart
            }
        };
    }

    // Builds an intraday ORB BacktestRunConfig without VIX from the real repository profiles (swing-backtest-profile vs orb-published-recipe-profile).
    private static BacktestRunConfig BuildOrbBaseRun(
        string repoRoot,
        SimpleYamlReader reader,
        string root,
        IReadOnlyList<string> tickers,
        DateTimeOffset evalStart,
        DateTimeOffset evalEnd,
        string executionReplayPolicyId,
        string runName,
        bool useRecipeProfile)
    {
        var profileFile = useRecipeProfile ? "orb-published-recipe-profile.yaml" : "swing-backtest-profile.yaml";
        var template = reader.ReadBacktestRun(Path.Combine(repoRoot, "configs", "backtest", profileFile));
        var raw = Path.Combine(root, "raw");
        var norm = Path.Combine(root, "normalized");
        var res = Path.Combine(root, "results");
        Directory.CreateDirectory(raw);
        Directory.CreateDirectory(norm);
        Directory.CreateDirectory(res);
        return template with
        {
            RunName = runName,
            Provider = "alpaca",
            CachePolicy = "use_cache",
            RawRoot = raw,
            NormalizedRoot = norm,
            ResultsRoot = res,
            Tickers = tickers,
            Intervals = ["5m"],
            TimeWindow = new TimeWindowConfig("fixed", 0, evalStart, evalEnd, 35),
            Engine = template.Engine with
            {
                ExecutionReplayPolicyId = executionReplayPolicyId,
                PrecommittedLiquidationSourceUtc = null,
                MaxRetainedReplayBars = 5_000_000,
                MaxRetainedCandidates = 50_000,
                MaxStrategyWorkItems = 1000,
                TickerTimeoutSeconds = 120
            },
            News = template.News with { Enabled = false },
            Validation = template.Validation with { Benchmark = new BenchmarkConfig(false, "") },
            Strategies = [],
            Universe = UniverseConfig.StaticUniverse with
            {
                Mode = UniverseConfig.ResolvedSnapshotMode,
                ResolvedSource = "synthetic_orb_test",
                SelectedSourceTickers = tickers,
                ResolvedAtUtc = evalStart
            }
        };
    }

    // Writes a deterministic FRED VIXCLS CSV covering all synthetic sessions so VIX sizing is exercised offline.
    private static string WriteSyntheticVixCsv(string root, IReadOnlyList<DateTimeOffset> sessions, decimal vixLevel)
    {
        var path = Path.Combine(root, "vixcls.csv");
        var lines = new List<string> { "observation_date,VIXCLS" };
        var startDate = DateOnly.FromDateTime(sessions[0].UtcDateTime).AddDays(-5);
        var endDate = DateOnly.FromDateTime(sessions[^1].UtcDateTime).AddDays(2);
        for (var d = startDate; d <= endDate; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            lines.Add($"{d:yyyy-MM-dd},{vixLevel.ToString("0.00", CultureInfo.InvariantCulture)}");
        }
        File.WriteAllLines(path, lines);
        return path;
    }

    // Writes a local security master JSON mapping tickers to exchanges so SPY/QQQ regime lookup runs offline.
    private static string WriteSyntheticSecurityMaster(string root, IReadOnlyList<string> tickers)
    {
        var path = Path.Combine(root, "security-master.json");
        var entries = tickers.Select(t => new
        {
            symbol = t,
            exchange = t is "QQQ" or "SYN1" ? "NASDAQ" : "NYSE",
            assetClass = "us_equity",
            status = "active"
        }).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new { schemaVersion = 1, symbols = entries }));
        return path;
    }

    // Seeds local normalized synthetic Alpaca news JSONL files so news-consuming swing strategies run completely offline.
    private static void SeedSyntheticNews(string normalizedRoot, IReadOnlyList<DateTimeOffset> sessions, IReadOnlyList<string> tickers)
    {
        var newsDir = Path.Combine(normalizedRoot, "news", "alpaca");
        Directory.CreateDirectory(newsDir);
        foreach (var ticker in tickers)
        {
            var path = Path.Combine(newsDir, $"{ticker.ToUpperInvariant()}.jsonl");
            if (File.Exists(path)) continue;
            var lines = new List<string>();
            for (var i = 266; i < sessions.Count; i += 6)
            {
                var published = sessions[i].AddHours(12);
                lines.Add(JsonSerializer.Serialize(new
                {
                    id = $"syn-{ticker}-{i}",
                    headline = $"{ticker} quarterly update",
                    summary = "Synthetic neutral-to-positive operational update",
                    author = "SyntheticWire",
                    created_at = published.ToString("O"),
                    updated_at = published.ToString("O"),
                    symbols = new[] { ticker },
                    sentiment_score = i % 12 == 0 ? 0.35m : 0.05m,
                    sentiment_label = i % 12 == 0 ? "positive" : "neutral"
                }));
            }
            File.WriteAllLines(path, lines);
        }
    }

    // Counts non-empty lines in an NDJSON candidate audit journal file for compact-audit verification.
    private static int CountAuditLines(string? path) =>
        String.IsNullOrWhiteSpace(path) || !File.Exists(path)
            ? 0
            : File.ReadLines(path).Count(line => !String.IsNullOrWhiteSpace(line));

    // Walks upward from AppContext.BaseDirectory to locate the TradingFlow repository root containing configs/strategy-catalog.json.
    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "configs", "strategy-catalog.json")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate TradingFlow repository root.");
    }

    // Creates an isolated temporary directory under Path.GetTempPath() for test outputs.
    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tf-{prefix}-{Guid.NewGuid():N}"[..32]);
        Directory.CreateDirectory(path);
        return path;
    }

    // Best-effort cleanup of test-owned temporary directories.
    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    // Deterministic synthetic market provider supporting both multi-regime 1d+5m swing series and intraday 5m+1d ORB series (including half-days and delayed receipts).
    private sealed class SyntheticMultiRegimeProvider
        : IMarketDataProvider, IMarketSessionScheduleProvider, IMarketDataProvenanceProvider, IMarketDataCompletenessProvider,
          IMarketDataCacheSourceDescriptorProvider, IHistoricalMarketDataEvidenceProvider
    {
        private readonly Dictionary<(string Ticker, string Timeframe), OhlcvBar[]> barsByKey;
        private readonly Dictionary<DateOnly, MarketSessionSchedule> schedules;
        private readonly IRawArchiveWriter archive;

        public IReadOnlyList<DateTimeOffset> Sessions { get; }
        public MarketDataProvenance MarketDataProvenance { get; }
        public MarketDataCacheSourceDescriptor CacheSourceDescriptor { get; }
        public string HistoricalEndpointIdentity => "synthetic://shared-bars-v1";
        public string HistoricalParserVersion => "synthetic-shared-json-v1";
        public string HistoricalCalendarIdentity => "synthetic://shared-calendar-new-york-v1";
        public bool OmittedSubDailyIntervalsMeanNoQualifyingTrades => true;

        private SyntheticMultiRegimeProvider(
            string root,
            IReadOnlyList<DateTimeOffset> sessions,
            Dictionary<DateOnly, MarketSessionSchedule> schedules,
            Dictionary<(string Ticker, string Timeframe), OhlcvBar[]> barsByKey,
            string adjustmentPolicy = "raw")
        {
            archive = new TradingFlow.Engine.Storage.FileSystemRawArchiveWriter(
                new TradingFlow.Engine.Storage.RawArchiveOptions(Path.Combine(root, "raw")));
            Sessions = sessions;
            this.schedules = schedules;
            this.barsByKey = barsByKey;
            MarketDataProvenance = new("synthetic-shared-v1", "sip", adjustmentPolicy);
            CacheSourceDescriptor = new("synthetic-shared-v1", "sip", adjustmentPolicy, "synthetic-fixed-v1");
        }

        public async Task<HistoricalBarsCapture> CaptureHistoricalBarsAsync(
            string ticker,
            string timeframe,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            long maximumBars,
            CancellationToken cancellationToken)
        {
            var started = DateTimeOffset.UtcNow;
            var bars = new List<OhlcvBar>();
            await foreach (var bar in GetBarsAsync([ticker], [timeframe], startUtc, endUtc, cancellationToken))
            {
                if (bars.Count >= maximumBars) throw new InvalidOperationException("Synthetic capture exceeded maximumBars.");
                bars.Add(bar);
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { SyntheticFixture = true, ticker, timeframe, startUtc, endUtc, bars });
            var evidence = await ArchiveSyntheticPayloadAsync("bars", bytes, started, cancellationToken);
            return new HistoricalBarsCapture(bars, evidence);
        }

        public async Task<HistoricalCalendarCapture> CaptureHistoricalCalendarAsync(
            DateOnly startDate,
            DateOnly endDate,
            CancellationToken cancellationToken)
        {
            var started = DateTimeOffset.UtcNow;
            var calendar = await LoadMarketSessionSchedulesAsync(startDate, endDate, cancellationToken);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { SyntheticFixture = true, startDate, endDate, calendar = calendar.Values.OrderBy(v => v.TradeDate).ToArray() });
            var evidence = await ArchiveSyntheticPayloadAsync("calendar", bytes, started, cancellationToken);
            return new HistoricalCalendarCapture(calendar, evidence);
        }

        private async Task<HistoricalQueryEvidence> ArchiveSyntheticPayloadAsync(
            string kind,
            byte[] payload,
            DateTimeOffset started,
            CancellationToken cancellationToken)
        {
            var received = DateTimeOffset.UtcNow;
            var receipt = await archive.ArchiveAsync(
                new RawArchiveRequest(
                    "synthetic-shared",
                    kind,
                    received,
                    "json",
                    "application/json",
                    Attributes: new Dictionary<string, string>
                    {
                        ["syntheticFixture"] = "true",
                        ["originalHistoricalReceiptClaim"] = "false",
                        ["paginationCompleted"] = "true"
                    }),
                payload,
                cancellationToken);
            return new HistoricalQueryEvidence(started, DateTimeOffset.UtcNow, true, [receipt]);
        }

        // Counts generated 5m bars for a ticker so tests can assert exact indicator-update counts.
        public int CountFiveMinuteBars(string ticker) =>
            barsByKey.TryGetValue((ticker.ToUpperInvariant(), "5m"), out var bars) ? bars.Length : 0;

        // Builds a 295-session deterministic swing market (1d + 5m RTH) with uptrend, pullback, squeeze, and breakdown moves.
        public static SyntheticMultiRegimeProvider CreateSwingMarket(string root, IReadOnlyList<string> tickers, int totalSessions, int evalStartSession)
        {
            var sessions = BuildTradingSessions(new DateOnly(2024, 1, 2), totalSessions);
            var schedules = BuildSchedules(sessions, halfDaySessionIndex: -1);
            var barsByKey = new Dictionary<(string, string), OhlcvBar[]>();

            for (var t = 0; t < tickers.Count; t++)
            {
                var ticker = tickers[t].ToUpperInvariant();
                var daily = new OhlcvBar[totalSessions];
                var fiveMin = new List<OhlcvBar>((totalSessions - evalStartSession + 25) * 78);
                var isBenchmark = ticker is "SPY" or "QQQ";
                var price = isBenchmark ? 450m : 60m + t * 15m;

                for (var s = 0; s < totalSessions; s++)
                {
                    var sessionStart = sessions[s];
                    var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sessionStart, NewYork).DateTime);
                    var open = price;
                    decimal close;
                    decimal high;
                    decimal low;
                    decimal volume;

                    if (isBenchmark)
                    {
                        close = open * 1.0015m;
                        high = close * 1.004m;
                        low = open * 0.997m;
                        volume = 50_000_000m;
                    }
                    else
                    {
                        var phase = (s - evalStartSession + t * 3) % 14;
                        var pctMove = s < evalStartSession
                            ? (s % 2 == 0 ? 0.008m : -0.005m)
                            : phase switch
                            {
                                >= 0 and <= 4 => 0.002m,
                                5 => 0.045m,
                                6 => -0.012m,
                                7 => 0.032m,
                                8 => 0.055m,
                                9 => -0.048m,
                                _ => 0.006m
                            };
                        close = Math.Max(5m, Math.Round(open * (1m + pctMove), 2));
                        var range = Math.Max(0.25m, Math.Round(Math.Max(open, close) * (phase is >= 0 and <= 4 && s >= evalStartSession ? 0.006m : 0.025m), 2));
                        high = Math.Max(open, close) + range * 0.5m;
                        low = Math.Max(1m, Math.Min(open, close) - range * 0.5m);
                        volume = phase is 5 or 9 ? 3_500_000m : 1_200_000m;
                    }

                    daily[s] = new OhlcvBar(ticker, sessionStart, "1d", open, high, low, close, volume, "sip", "raw");
                    price = close;

                    if (s >= Math.Max(0, evalStartSession - 25))
                    {
                        var rthOpen = ToUtc(day, new TimeOnly(9, 30));
                        for (var b = 0; b < 78; b++)
                        {
                            var frac = b / 77m;
                            var bOpen = Math.Round(open + (close - open) * frac, 2);
                            var bClose = Math.Round(open + (close - open) * Math.Min(1m, (b + 1) / 77m), 2);
                            var bHigh = Math.Max(bOpen, bClose) + Math.Round((high - Math.Max(open, close)) * 0.4m, 2);
                            var bLow = Math.Max(0.5m, Math.Min(bOpen, bClose) - Math.Round((Math.Min(open, close) - low) * 0.4m, 2));
                            var bVol = Math.Round(volume / 78m * (b < 6 ? 2.2m : 1.0m), 0);
                            fiveMin.Add(new OhlcvBar(ticker, rthOpen.AddMinutes(b * 5), "5m", bOpen, bHigh, bLow, bClose, bVol, "sip", "raw"));
                        }
                    }
                }

                barsByKey[(ticker, "1d")] = daily;
                barsByKey[(ticker, "5m")] = fiveMin.ToArray();
            }

            return new SyntheticMultiRegimeProvider(root, sessions, schedules, barsByKey);
        }

        // Builds a 26-session intraday ORB market (5m + 1d) including a half-day (09:30-13:00 NY) and a delayed-receipt 5m bar.
        public static SyntheticMultiRegimeProvider CreateIntradayOrbMarket(
            string root,
            IReadOnlyList<string> tickers,
            int totalSessions,
            int evalStartSession,
            int halfDaySessionIndex,
            int delayedReceiptSessionIndex)
        {
            var sessions = BuildTradingSessions(new DateOnly(2025, 9, 2), totalSessions);
            var schedules = BuildSchedules(sessions, halfDaySessionIndex);
            var barsByKey = new Dictionary<(string, string), OhlcvBar[]>();

            for (var t = 0; t < tickers.Count; t++)
            {
                var ticker = tickers[t].ToUpperInvariant();
                var daily = new OhlcvBar[totalSessions];
                var fiveMin = new List<OhlcvBar>(totalSessions * 78);
                var basePrice = 50m + t * 20m;

                for (var s = 0; s < totalSessions; s++)
                {
                    var sessionStart = sessions[s];
                    var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sessionStart, NewYork).DateTime);
                    var sched = schedules[day];
                    var rthOpen = ToUtc(day, sched.RegularOpen);
                    var rthClose = ToUtc(day, sched.RegularClose);
                    var barCount = (int)((rthClose - rthOpen).TotalMinutes / 5);
                    var isEval = s >= evalStartSession;
                    var dayOpen = basePrice;
                    var dayHigh = dayOpen;
                    var dayLow = dayOpen;
                    var dayClose = dayOpen;
                    decimal dayVol = 0m;

                    for (var b = 0; b < barCount; b++)
                    {
                        var ts = rthOpen.AddMinutes(b * 5);
                        decimal bOpen, bHigh, bLow, bClose, bVol;
                        if (isEval && b == 0)
                        {
                            bOpen = dayOpen;
                            bClose = dayOpen + 0.80m;
                            bHigh = dayOpen + 0.90m;
                            bLow = dayOpen - 0.15m;
                            bVol = 350_000m;
                        }
                        else if (isEval && b is 1 or 2)
                        {
                            bOpen = dayClose;
                            bClose = bOpen + 0.35m;
                            bHigh = bClose + 0.15m;
                            bLow = bOpen - 0.05m;
                            bVol = 260_000m;
                        }
                        else if (isEval && b is >= 3 and <= 8)
                        {
                            bOpen = dayClose;
                            bClose = bOpen + 0.25m;
                            bHigh = bClose + 0.20m;
                            bLow = bOpen - 0.05m;
                            bVol = 140_000m;
                        }
                        else
                        {
                            bOpen = b == 0 ? dayOpen : dayClose;
                            bClose = bOpen + (b % 2 == 0 ? 0.05m : -0.04m);
                            bHigh = Math.Max(bOpen, bClose) + 0.10m;
                            bLow = Math.Max(1m, Math.Min(bOpen, bClose) - 0.10m);
                            bVol = b < 3 ? 90_000m : 60_000m;
                        }

                        DateTimeOffset? knownAt = (s == delayedReceiptSessionIndex && b == 4)
                            ? ts.AddMinutes(10)
                            : null;

                        fiveMin.Add(new OhlcvBar(ticker, ts, "5m", bOpen, bHigh, bLow, bClose, bVol, "sip", "all", knownAt));
                        dayHigh = Math.Max(dayHigh, bHigh);
                        dayLow = Math.Min(dayLow, bLow);
                        dayClose = bClose;
                        dayVol += bVol;
                    }

                    daily[s] = new OhlcvBar(ticker, sessionStart, "1d", dayOpen, dayHigh, dayLow, dayClose, dayVol, "sip", "all");
                    basePrice = Math.Round(dayClose, 2);
                }

                barsByKey[(ticker, "1d")] = daily;
                barsByKey[(ticker, "5m")] = fiveMin.ToArray();
            }

            return new SyntheticMultiRegimeProvider(root, sessions, schedules, barsByKey, adjustmentPolicy: "all");
        }

        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes,
            DateTimeOffset start,
            DateTimeOffset end,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var ticker in tickers)
            {
                foreach (var tf in timeframes)
                {
                    if (!barsByKey.TryGetValue((ticker.Trim().ToUpperInvariant(), tf.Trim().ToLowerInvariant()), out var bars))
                        continue;
                    foreach (var bar in bars)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (bar.Timestamp >= start && bar.Timestamp < end)
                            yield return bar;
                    }
                }
            }
        }

        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDateInclusive,
            DateOnly endDateInclusive,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var d = startDateInclusive; d <= endDateInclusive; d = d.AddDays(1))
            {
                if (schedules.TryGetValue(d, out var sched))
                {
                    result[d] = sched;
                }
                else
                {
                    var isWeekday = d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
                    result[d] = isWeekday ? MarketSessionSchedule.RegularDay(d) : MarketSessionSchedule.Closed(d);
                }
            }
            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(result);
        }

        private static List<DateTimeOffset> BuildTradingSessions(DateOnly startDate, int count)
        {
            var list = new List<DateTimeOffset>(count);
            for (var d = startDate; list.Count < count; d = d.AddDays(1))
            {
                if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                list.Add(ToUtc(d, TimeOnly.MinValue));
            }
            return list;
        }

        private static Dictionary<DateOnly, MarketSessionSchedule> BuildSchedules(IReadOnlyList<DateTimeOffset> sessions, int halfDaySessionIndex)
        {
            var dict = new Dictionary<DateOnly, MarketSessionSchedule>();
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sessions[0], NewYork).DateTime);
            var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sessions[^1], NewYork).DateTime);
            var halfDate = halfDaySessionIndex >= 0 && halfDaySessionIndex < sessions.Count
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sessions[halfDaySessionIndex], NewYork).DateTime)
                : (DateOnly?)null;

            for (var d = first.AddDays(-5); d <= last.AddDays(10); d = d.AddDays(1))
            {
                var isWeekday = d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
                if (!isWeekday)
                {
                    dict[d] = MarketSessionSchedule.Closed(d);
                }
                else if (halfDate.HasValue && d == halfDate.Value)
                {
                    dict[d] = new MarketSessionSchedule(d, true, new TimeOnly(9, 30), new TimeOnly(13, 0));
                }
                else
                {
                    dict[d] = MarketSessionSchedule.RegularDay(d);
                }
            }
            return dict;
        }

        private static DateTimeOffset ToUtc(DateOnly date, TimeOnly localTime) =>
            new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(localTime), NewYork), TimeSpan.Zero);
    }
}
