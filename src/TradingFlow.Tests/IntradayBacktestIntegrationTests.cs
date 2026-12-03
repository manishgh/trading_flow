using System.Runtime.CompilerServices;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Data.Csv;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Services;
using TradingFlow.Application.Jobs;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;

namespace TradingFlow.Tests;

public sealed partial class IntradayBacktestIntegrationTests
{
    /// <summary>The ordinary prepared runner retains all ORB versions, fractional source evidence, actual-fill 3R and monthly identity.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task PreparedRunner_PublishesVerifiedIntradayArtifactsAndMonthlyResults(bool outwardRounding, bool completedBreakout, bool retrospective)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-intraday-integration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repo = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            var artifacts = RetiredStrategyFixtures.SetAsideEnabledCatalog(root, reader);
            var strategyPath = RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml");
            if (!completedBreakout) strategyPath = Path.Combine(repo, "src", "TradingFlow.Tests", "Fixtures", "Strategies",
                outwardRounding ? "opening-range-breakout-stop-market.v2.fixture.yaml" : "opening-range-breakout-stop-market.v1.fixture.yaml");
            var runtime = !completedBreakout
                ? StrategyRunArtifactValidator.CreateDiagnosticRuntimeStrategy(reader.ReadStrategy(strategyPath)) // The stop-market path has no catalog identity.
                : new StrategyRunArtifactValidator(reader, artifacts).ReadAndValidateRuntimeArtifact(strategyPath, StrategySelectionMode.Backtest);
            var profile = reader.ReadBacktestRun(Path.Combine(repo, "configs", "backtest", "swing-backtest-profile.yaml"));
            var start = DateTimeOffset.Parse("2026-10-01T13:30:00Z");
            var end = DateTimeOffset.Parse("2026-10-01T20:00:00Z");
            var run = BacktestExecutionProfileResolver.Resolve(profile, [runtime.Definition]) with
            {
                RunName = retrospective ? Guid.NewGuid().ToString("N") : "synthetic-intraday-integration",
                Provider = "synthetic-intraday",
                TimeWindow = new("fixed", 1, start, end, 1),
                Tickers = ["ABC"],
                Strategies = [strategyPath],
                RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
                CachePolicy = "use_cache",
                Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode,
                    ResolvedSource = "synthetic_fixture", SelectedSourceTickers = ["ABC"], ResolvedAtUtc = start },
                Portfolio = profile.Portfolio with { MaxConcurrentPositions = 1, PreventOverlappingTickerPositions = true },
                Artifacts = new("full")
            };
            var provider = new SyntheticIntradayProvider(run.RawRoot, outwardRounding);
            var calendar = await provider.LoadMarketSessionSchedulesAsync(new(2026, 8, 1), new(2026, 10, 1), default);
            run = BacktestSessionContextResolver.IncludeCompletedSessions(run, start, calendar,
                TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), 20);
            var request = new PreparedMarketDataRequest(1, "synthetic-intraday-integration", end,
                [new(run.RunName, run with { Strategies = [] }, [runtime.Definition])]);
            var reference = await PreparedMarketDataService.WriteRequestAsync(request, Path.Combine(root, "admission", "request.json"), default);
            var admitted = retrospective ? await AdmitRetrospectiveFixtureAsync(root, run, runtime, reference) : null;
            using var observationBoundary = ResearchObservationBoundary.Enter(admitted?.Admission.ObservationCutoffUtc);
            using var retrospectiveScope = RetrospectiveWishlistExecution.Enter(admitted?.Admission.RetrospectiveWishlist);
            if (admitted is not null)
                await RetrospectiveWishlistPreparation.RequireRequestAsync(admitted.Admission.RetrospectiveWishlist!, run.RunName, reference, default);
            var runner = new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider);
            var result = await runner.RunAsync(run, [runtime.Definition], DateTimeOffset.UtcNow,
                Path.Combine(run.ResultsRoot, "result.json"), default, preparedDataReference: reference);
            Assert.True(result.EconomicResultsComplete);
            Assert.NotNull(result.PreparedMarketData);
            if (retrospective)
            {
                Assert.NotNull(result.RetrospectiveWishlist);
                Assert.Equal(result.PreparedMarketData.SnapshotSha256, result.RetrospectiveWishlist.PreparedSnapshotSha256);
                Assert.Equal(admitted!.Admission.RetrospectiveWishlist!.PlanSha256, result.RetrospectiveWishlist.PlanSha256);
                Assert.Equal(retrospectiveScope!.RequireResult(result.PreparedMarketData), result.RetrospectiveWishlist);
                admitted.Job.Status = "completed";
                admitted.Job.ResultReference = result.ResultPath;
                admitted.Job.FinishedAt = result.FinishedAt;
                await admitted.Registry.RecordQueueResultAsync(admitted.Job, null, default);
                var ledger = await admitted.Registry.ReadLedgerAsync(default);
                Assert.True(Assert.Single(Assert.Single(ledger.Starts).Executions).RetrospectiveWishlist);
                var trial = Assert.Single(ledger.Trials);
                Assert.Equal("false", trial.Trial.Formulas["dataset_evidence_frozen"]);
                Assert.Equal(1m, Assert.Single(trial.Results).Metrics["retrospective_wishlist"]);
            }
            else Assert.Null(result.RetrospectiveWishlist);
            Assert.Equal(new[] { "all" }, result.PreparedMarketData.PriceAdjustments);
            var trade = Assert.Single(result.CompletedTrades);
            Assert.Equal(start.AddMinutes(completedBreakout ? 20 : 15), trade.EntryTimestamp);
            Assert.Equal(start.AddHours(6).AddMinutes(25), trade.ExitTimestamp);
            Assert.Equal("session_deadline", trade.ExitReason);
            Assert.True(trade.ShareQuantity > 0);
            Assert.True(trade.Fees > 0);
            var state = Assert.IsType<BacktestPortfolioState>(result.PortfolioState);
            Assert.Equal(IntradayPortfolioExecution.ValuationBasis, state.ValuationBasis);
            Assert.Empty(state.OpenPositions);
            Assert.Empty(state.PendingOrders);
            Assert.Equal(1, state.ClosedTradeCount);
            Assert.Equal(2, state.Fills.Count);
            Assert.All(state.Fills, fill => Assert.Equal(new DateOnly(2026, 10, 1), fill.SourceSessionDate));
            Assert.Equal(1, provider.BarCaptures);
            Assert.Equal(21 * 78, provider.CapturedBars);
            Assert.All(provider.RequestedTimeframes, timeframe => Assert.Equal("5m", timeframe));
            await AssertOpeningRangeArtifactsAsync(result, state, start, outwardRounding, completedBreakout);
            // Monthly publication requires a selectable catalog identity, which the stop-market variant does not have.
            if (!completedBreakout) return;
            var saved = JsonSerializer.Deserialize<BacktestResult>(await File.ReadAllTextAsync(result.ResultPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Assert.Equal(result.RetrospectiveWishlist, saved.RetrospectiveWishlist);
            var identity = new StrategyReference(runtime.Identity.StrategyId, runtime.Identity.SemanticVersion, runtime.Identity.ContentSha256);
            var report = new MonthlyRunResultWriter(new StrategyRunArtifactValidator(reader, artifacts))
                .Create(run, saved, end, "synthetic-cohort", [identity]);
            Assert.Null(report.UnavailableReason);
            var month = Assert.Single(report.Results);
            Assert.Equal("2026-10", month.Month);
            Assert.Equal(identity, month.Strategy);
            Assert.Equal(1, month.ClosedTrades);
            Assert.Equal(run.Portfolio.StartingCapital, month.OpeningEquity);
            Assert.Equal(state.Sessions[^1].Equity, month.ClosingEquity);
            Assert.Equal(state.Sessions[^1].Fees, month.Fees);
        }
        finally
        {
            // These files are isolated synthetic fixtures; verify ownership before recursive cleanup.
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(root), ignoreCase: true);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record RetrospectiveFixture(SqliteResearchTrialRegistry Registry, PersistedJob Job, ResearchWorkerAdmission Admission);

    /// <summary>The two published ORB versions also traverse real prepared sources and persist retrospective provenance under the exact review path.</summary>
    [Theory]
    [InlineData("opening-range-breakout.bt-v4.yaml")]
    [InlineData("opening-range-breakout.bt-v5.yaml")]
    public async Task PublishedRetrospectiveRecipes_PersistVerifiedMembershipAndSnapshot(string strategyFile)
    {
        await WithRecipeRunAsync(null, (result, _) => {
            Assert.NotNull(result.RetrospectiveWishlist);
            Assert.Equal(result.PreparedMarketData!.SnapshotSha256, result.RetrospectiveWishlist.PreparedSnapshotSha256);
            var saved = JsonSerializer.Deserialize<BacktestResult>(File.ReadAllText(result.ResultPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Assert.Equal(result.RetrospectiveWishlist, saved.RetrospectiveWishlist);
        }, strategyFile: strategyFile, retrospective: true);
    }

    /// <summary>Uses the real deployment review, trial reservation, durable matrix and worker-binding path with isolated synthetic source receipts.</summary>
    private static async Task<RetrospectiveFixture> AdmitRetrospectiveFixtureAsync(string root, BacktestRunConfig run,
        AuthorizedRuntimeStrategy runtime, PreparedMarketDataRequestReference reference)
    {
        var snapshot = Guid.NewGuid();
        var identity = new StrategyReference(runtime.Identity.StrategyId, runtime.Identity.SemanticVersion, runtime.Identity.ContentSha256);
        var command = new StartBacktestRequest("1.0", run.RunName, snapshot, [identity], run.TimeWindow.Start!.Value, run.TimeWindow.End!.Value,
            10000, 1, 25, 5, "use_cache", "full", "stable-retrospective", "synthetic.yaml");
        var variant = ResearchQueue.WorkflowVariant(identity, command, null, null);
        Assert.False(variant.DatasetEvidenceFrozen);
        var planHash = ResearchStartIdentity.HashText("synthetic saved wishlist plan");
        var code = ResearchStartIdentity.HashText("synthetic worker build");
        var start = new FrozenResearchStart(ResearchStartIdentity.StartId("saved-plan", "synthetic:stable-retrospective"), ResearchStartKind.Portfolio,
            planHash, code, [variant], new Dictionary<string, string[]> { [run.RunName] = [variant.VariantKey] });
        var registry = new SqliteResearchTrialRegistry(new(Path.Combine(root, "registry.db"), ResearchTrialRegistryOpenMode.OpenOrCreate),
            new([], [], [new(planHash, "synthetic retrospective approval", run.TimeWindow.End.Value, AllowRetrospectiveWishlist: true)]));
        var reserved = await registry.ReserveStartAsync(start, default);
        Assert.True(reserved.Binding.RetrospectiveWishlist);
        var request = DurableFileJobRequest.Capture(run.Strategies.Append(reference.Path)) with { PreparedMarketData = reference,
            Workflow = new(new("backtest", snapshot, null, [identity]), planHash) };
        var job = new PersistedJob { Id = Guid.ParseExact(run.RunName, "N"), JobType = "backtest", RunName = run.RunName,
            ConfigPath = run.Strategies[0], RequestJson = request.Serialize() };
        await registry.FreezeQueueJobsAsync(start.StartId, [job], default);
        return new(registry, job, await registry.RequireQueueAdmissionAsync(job, code, default));
    }

    /// <summary>
    /// ORB 2.0.0 (published recipe) through the ordinary prepared runner. Fixture: twenty prior sessions with daily range
    /// 95-100 (daily ATR 5) and 100,000 shares per bar; the current first bar opens 99, closes 99.5 (long), high 100, on
    /// 200,000 shares (relative volume 2). Expected: one stop order at 100 placed at 09:35, protective stop 100 - 0.1 x 5 =
    /// 99.50, no target; the next bar (09:35-09:40) trades 98-100, so the order fills inside it (stamped 09:40) and the stop is hit.
    /// </summary>
    [Fact]
    public async Task PublishedRecipe_PlacesOneStopOrderAtTheRangeWithAtrStopAndNoTarget()
    {
        await WithRecipeRunAsync(null, (result, _) =>
        {
            Assert.True(result.EconomicResultsComplete);
            var trade = Assert.Single(result.CompletedTrades);
            Assert.Equal("long", trade.Direction);
            // The 09:35-09:40 bar trades through the trigger after its open; an intrabar stop fill is stamped at that bar's end.
            Assert.Equal(DateTimeOffset.Parse("2026-10-01T13:40:00Z"), trade.EntryTimestamp);
            Assert.Equal(99.5m, trade.StopLossPrice);
            Assert.Equal(0m, trade.TakeProfitPrice);
            // Entry and stop fall in the same five-minute bar: counted as a loss and labelled because their order is unknown.
            Assert.Equal("stop_loss_entry_bar_order_unknown", trade.ExitReason);
            Assert.Equal(1, result.CandidateTradeCount);
        });
    }

    // ORB 2.1.0 exits at the official close, which it reads from daily bars. Through the ordinary prepared runner those
    // bars must be read with the exact range the plan downloaded (from the warmup start); on 11 November 2026 every real
    // 2.1.0 run stopped with "No unique pinned source request" because the reader asked from the window start instead.
    [Fact]
    public async Task PublishedRecipeWithCloseExit_ReadsTheDailyClosesThePlanDownloaded()
    {
        await WithRecipeRunAsync(null, (result, _) =>
        {
            Assert.True(result.EconomicResultsComplete);
            var trade = Assert.Single(result.CompletedTrades);
            // The stop is measured from the actual fill (trigger 100 plus the profile's slippage), 0.1 x ATR 5 below it.
            Assert.True(trade.EntryPrice > 100m);
            Assert.Equal(trade.EntryPrice - 0.5m, trade.StopLossPrice);
            Assert.Equal("stop_loss_entry_bar_order_unknown", trade.ExitReason);
        }, strategyFile: "opening-range-breakout.bt-v5.yaml", profileFile: "orb-published-recipe-profile.yaml");
    }

    // The saved plan's final daily candle is allowed at the official close, while a receipt one tick later cannot supply that auction price.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedRecipeFinalSessionClose_RequiresDailyPriceKnownByAuctionClock(bool delayed)
    {
        var close = DateTimeOffset.Parse("2026-10-01T20:00:00Z");
        await WithRecipeRunAsync(null, (result, _) =>
        {
            Assert.Contains(result.PortfolioState!.Fills, fill => fill.IsEntry && fill.TimestampUtc == close.AddHours(-6).AddMinutes(-25));
            if (delayed)
            {
                Assert.False(result.EconomicResultsComplete);
                Assert.Empty(result.CompletedTrades);
                Assert.Contains(result.UnifiedPortfolio!.ExecutionFailures!, failure => failure.Reason == "session_close_price_missing");
                Assert.DoesNotContain(result.PortfolioState!.Fills, fill => !fill.IsEntry && fill.TimestampUtc == close);
            }
            else
            {
                Assert.True(result.EconomicResultsComplete);
                var trade = Assert.Single(result.CompletedTrades);
                Assert.Equal(close, trade.ExitTimestamp);
                Assert.Equal("session_close", trade.ExitReason.Split(';')[0]);
            }
        }, strategyFile: "opening-range-breakout.bt-v5.yaml", profileFile: "orb-published-recipe-profile.yaml",
            configureProvider: provider =>
            {
                provider.CurrentDailyCloseKnownAtUtc = delayed ? close.AddTicks(1) : close;
                provider.KeepEntryBarAboveStop = true;
            });
    }

    // A saved plan's daily eligibility reaches the five-minute ORB replay: the stock (prior close $99, 7.8M shares a day)
    // trades when it passes, and its candidate is refused as universe_membership_missing when the minimum price is $200.
    [Theory]
    [InlineData(5, true)]
    [InlineData(200, false)]
    public async Task PublishedRecipe_TradesOnlyOnDaysTheStockIsEligible(int minPrice, bool eligible)
    {
        var rules = new DailyScreenRules(minPrice, DailyScreenPriceBasis.PriorClose, 5, MinAverageShareVolume: 1_000_000m, MinHistorySessions: 5);
        await WithRecipeRunAsync(rules, (result, root) =>
        {
            Assert.True(result.EconomicResultsComplete);
            Assert.Equal(1, result.CandidateTradeCount);
            Assert.Equal(eligible ? 1 : 0, result.CompletedTrades.Count);
            var refusals = result.UnifiedPortfolio!.AdmissionRejectionCounts ?? new Dictionary<string, int>();
            Assert.Equal(eligible ? 0 : 1, refusals.GetValueOrDefault("portfolio_universe_membership_missing"));
            // The published record lists the days the stock qualified on, so each refusal can be checked afterwards.
            var record = Assert.Single(Directory.EnumerateFiles(root, "synthetic-orb-recipe-daily-eligibility.json", SearchOption.AllDirectories));
            using var json = JsonDocument.Parse(File.ReadAllText(record));
            var days = json.RootElement.GetProperty("eligibleDays").GetProperty("ABC").EnumerateArray().Select(day => day.GetString()).ToArray();
            Assert.Equal(eligible ? "2026-10-01" : "none", days.SingleOrDefault() ?? "none");
        });
    }

    // A missing candle (on the trade day or the prior day that feeds the ATR) no longer withholds the economics when trade
    // records show only odd-lot prints in it; a regular sale in it keeps the gap and the economics stay unavailable.
    [Theory]
    [InlineData("2026-10-01T15:00:00Z", "I", true)]
    [InlineData("2026-09-30T15:00:00Z", "I", true)]
    [InlineData("2026-10-01T15:00:00Z", "", false)]
    public async Task PublishedRecipe_ConfirmedQuietIntervalKeepsEconomics(string omitted, string code, bool quiet)
    {
        var gap = DateTimeOffset.Parse(omitted);
        var trades = new FixedTradeSource(new SipTradePrint(gap.AddSeconds(20), "A", code.Length == 0 ? [" "] : [" ", code]));
        await WithRecipeRunAsync(null, (result, root) =>
        {
            Assert.Equal(quiet, result.EconomicResultsComplete);
            Assert.Equal([(gap, gap.AddMinutes(5))], trades.Requests);
            var record = Assert.Single(Directory.EnumerateFiles(root, "synthetic-orb-recipe-quiet-intervals.json", SearchOption.AllDirectories));
            using var json = JsonDocument.Parse(File.ReadAllText(record));
            var stock = json.RootElement.GetProperty("stocks").GetProperty("ABC");
            Assert.Equal(quiet ? 1 : 0, stock.GetProperty("confirmedQuietIntervalsUtc").GetArrayLength());
            Assert.Equal(quiet ? 0 : 1, stock.GetProperty("unresolvedGapsUtc").GetArrayLength());
            if (!quiet) return;
            var trade = Assert.Single(result.CompletedTrades);
            Assert.Equal(99.5m, trade.StopLossPrice);
        }, omitBarAt: gap, trades: trades);
    }

    // Answers every request with the same prints and records the requested ranges.
    private sealed class FixedTradeSource(params SipTradePrint[] prints) : IIntervalTradePrintSource
    {
        public List<(DateTimeOffset Start, DateTimeOffset End)> Requests { get; } = [];

        public Task<IntervalTradePrints?> GetTradesAsync(string ticker, DateTimeOffset startUtc, DateTimeOffset endUtc,
            DateOnly sessionDate, CancellationToken cancellationToken)
        {
            Requests.Add((startUtc, endUtc));
            return Task.FromResult<IntervalTradePrints?>(new(prints, "synthetic-trades"));
        }
    }

    // Runs the published ORB recipe on one synthetic stock and session through the ordinary prepared runner, optionally with
    // a plan's daily eligibility rules, one omitted candle and a trade-record source, then deletes the isolated folder.
    private static async Task WithRecipeRunAsync(DailyScreenRules? eligibility, Action<BacktestResult, string> verify,
        DateTimeOffset? omitBarAt = null, IIntervalTradePrintSource? trades = null,
        string strategyFile = "opening-range-breakout.bt-v4.yaml", string profileFile = "swing-backtest-profile.yaml", bool retrospective = false,
        Action<SyntheticIntradayProvider>? configureProvider = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-orb-recipe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repo = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            var artifacts = RetiredStrategyFixtures.SetAsideEnabledCatalog(root, reader);
            var strategyPath = RetiredStrategyFixtures.Strategy(strategyFile);
            var runtime = new StrategyRunArtifactValidator(reader, artifacts).ReadAndValidateRuntimeArtifact(strategyPath, StrategySelectionMode.Backtest);
            var profilePath = File.Exists(RetiredStrategyFixtures.Profile(profileFile))
                ? RetiredStrategyFixtures.Profile(profileFile)
                : Path.Combine(repo, "configs", "backtest", profileFile);
            var profile = reader.ReadBacktestRun(profilePath);
            var start = DateTimeOffset.Parse("2026-10-01T13:30:00Z");
            var end = DateTimeOffset.Parse("2026-10-01T20:00:00Z");
            var run = BacktestExecutionProfileResolver.Resolve(profile, [runtime.Definition]) with
            {
                RunName = retrospective ? Guid.NewGuid().ToString("N") : "synthetic-orb-recipe",
                Provider = "synthetic-intraday",
                TimeWindow = new("fixed", 1, start, end, 1),
                Tickers = ["ABC"],
                Strategies = [strategyPath],
                RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
                CachePolicy = "use_cache",
                Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode,
                    ResolvedSource = "synthetic_fixture", SelectedSourceTickers = ["ABC"], ResolvedAtUtc = start, DailyEligibility = eligibility },
                Portfolio = profile.Portfolio with { MaxConcurrentPositions = 1, PreventOverlappingTickerPositions = true },
                Artifacts = new("full")
            };
            Assert.Equal(ExecutionReplayPolicy.IntradayRthFiveMinuteStopMarketV1, run.Engine.ExecutionReplayPolicyId);
            var provider = new SyntheticIntradayProvider(run.RawRoot, outwardRounding: false) { OmitBarAt = omitBarAt };
            configureProvider?.Invoke(provider);
            var calendar = await provider.LoadMarketSessionSchedulesAsync(new(2026, 8, 1), new(2026, 10, 1), default);
            run = BacktestSessionContextResolver.IncludeCompletedSessions(run, start, calendar,
                TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), 20);
            var request = new PreparedMarketDataRequest(1, "synthetic-orb-recipe", end,
                [new(run.RunName, run with { Strategies = [] }, [runtime.Definition])]);
            var reference = await PreparedMarketDataService.WriteRequestAsync(request, Path.Combine(root, "admission", "request.json"), default);
            var admitted = retrospective ? await AdmitRetrospectiveFixtureAsync(root, run, runtime, reference) : null;
            using var observationBoundary = ResearchObservationBoundary.Enter(admitted?.Admission.ObservationCutoffUtc);
            using var retrospectiveScope = RetrospectiveWishlistExecution.Enter(admitted?.Admission.RetrospectiveWishlist);
            if (admitted is not null)
                await RetrospectiveWishlistPreparation.RequireRequestAsync(admitted.Admission.RetrospectiveWishlist!, run.RunName, reference, default);
            var runner = new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider,
                intervalTradePrintSourceFactory: _ => trades);

            var result = await runner.RunAsync(run, [runtime.Definition], DateTimeOffset.UtcNow,
                Path.Combine(run.ResultsRoot, "result.json"), default, preparedDataReference: reference);

            verify(result, root);
        }
        finally
        {
            // These files are isolated synthetic fixtures; verify ownership before recursive cleanup.
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(root), ignoreCase: true);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Reads retained ordinary artifacts to prove that the shared decision, typed stop intent and real fills survived publication.</summary>
    private static async Task AssertOpeningRangeArtifactsAsync(BacktestResult result, BacktestPortfolioState state,
        DateTimeOffset start, bool outwardRounding, bool completedBreakout)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var hypotheses = JsonSerializer.Deserialize<BacktestExecutionAuditEvent[]>(
            await File.ReadAllTextAsync(result.CandidateHypothesisAuditPath!), options)!;
        Assert.NotEmpty(hypotheses);
        var candidate = hypotheses.Select(item => JsonSerializer.Deserialize<BacktestCandidateTrade>(item.EvidenceJson!, options)!)
            .Single(item => item.CandidateId == result.CompletedTrades.Single().CandidateId);
        Assert.Equal(completedBreakout ? ExecutionReplayPolicy.IntradayRthFiveMinuteNextBarMarketV1 : ExecutionReplayPolicy.IntradayRthFiveMinuteStopMarketV1, candidate.ExecutionReplay!.PolicyId);
        var intent = Assert.IsType<IntradayExecutionEvidence>(candidate.IntradayExecution);
        Assert.Equal(completedBreakout ? IntradayEntryOrderMode.NextBarMarket : IntradayEntryOrderMode.StopMarket, intent.EntryOrderMode);
        Assert.Equal(start.AddMinutes(15), intent.OpeningRangeCompletedAtUtc);
        Assert.Equal(2m, intent.OpeningRelativeVolume);
        Assert.Equal(20, intent.OpeningVolumeBaselineSampleCount);
        Assert.Equal(outwardRounding ? 100.0051m : 100m, intent.OpeningRangeHigh);
        Assert.Equal(outwardRounding ? 97.9976m : 98m, intent.OpeningRangeLow);
        Assert.Equal(completedBreakout ? 100.1m : outwardRounding ? 100.02m : 100.01m, intent.LimitPrice);
        Assert.Equal(completedBreakout ? 99.5m : outwardRounding ? 97.99m : 98m, candidate.StopLossPrice);
        Assert.True(state.Fills.Single(fill => fill.IsEntry).Price >= intent.LimitPrice);
        var trade = Assert.Single(result.CompletedTrades);
        var originalRisk = trade.EntryPrice - candidate.StopLossPrice;
        var expectedTarget = decimal.Ceiling((trade.EntryPrice + 3m * originalRisk) / intent.TickSize) * intent.TickSize;
        Assert.Equal(expectedTarget, trade.TakeProfitPrice);
        Assert.True(trade.ShareQuantity * intent.LimitPrice <= 2500m);
        // The ordinary latest-fifty display may omit the early filled hypothesis; complete retained journals above preserve it.
        var detail = state.IntradayDecisions.First();
        Assert.Equal(completedBreakout ? "next_bar_market" : "stop_market", detail.EntryOrderMode);
        Assert.Equal(2m, detail.OpeningRelativeVolume);
        Assert.Equal(20, detail.OpeningVolumeBaselineSampleCount);
        var executions = JsonSerializer.Deserialize<BacktestExecutionAuditEvent[]>(
            await File.ReadAllTextAsync(result.PortfolioExecutionAuditPath!), options)!;
        Assert.Contains(executions, item => item.State == "OrderFilled" && item.ReferenceId == candidate.CandidateId);
        var decisions = await CandidateAuditFixtureReader.ReadAsync(result);
        Assert.NotEmpty(decisions);
        Assert.Contains(decisions.SelectMany(item => item.Transitions),
            transition => transition.EvidenceJson.Contains("opening_range_breakout", StringComparison.Ordinal));
    }

    /// <summary>Archives complete synthetic sessions: twenty prior regular sessions plus the current opening-range session.</summary>
    private sealed class SyntheticIntradayProvider(string rawRoot, bool outwardRounding, string adjustmentPolicy = "all", int sessionCount = 21) : IMarketDataProvider, IMarketSessionScheduleProvider,
        IMarketDataProvenanceProvider, IMarketDataCacheSourceDescriptorProvider, IHistoricalMarketDataEvidenceProvider
    {
        private readonly IRawArchiveWriter archive = new FileSystemRawArchiveWriter(new(rawRoot));
        private readonly IReadOnlyList<DateOnly> sessionDates = SessionDates(sessionCount);
        private static readonly TimeZoneInfo ExchangeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        public int BarCaptures { get; private set; }
        // One five-minute interval to leave out, as a provider does when no trade in it sets a price.
        public DateTimeOffset? OmitBarAt { get; init; }
        public DateTimeOffset? CurrentDailyCloseKnownAtUtc { get; set; }
        public bool KeepEntryBarAboveStop { get; set; }
        public int CapturedBars { get; private set; }
        public long FineRowsRead { get; private set; }
        public List<string> RequestedTimeframes { get; } = [];
        public List<(string Ticker, string Timeframe)> RequestedSources { get; } = [];
        public MarketDataProvenance MarketDataProvenance => new("synthetic-intraday-v1", "sip", adjustmentPolicy);
        public MarketDataCacheSourceDescriptor CacheSourceDescriptor => new("synthetic-intraday-v1", "sip", adjustmentPolicy, "synthetic-v1");
        public string HistoricalEndpointIdentity => "synthetic://intraday-bars-v1";
        public string HistoricalParserVersion => "synthetic-intraday-v1";
        public string HistoricalCalendarIdentity => "synthetic://twenty-prior-plus-current-sessions-v1";

        /// <summary>Captures exactly the requested bars and retains a real fixture receipt, with no historical-receipt claim.</summary>
        public async Task<HistoricalBarsCapture> CaptureHistoricalBarsAsync(string ticker, string timeframe,
            DateTimeOffset startUtc, DateTimeOffset endUtc, long maximumBars, CancellationToken cancellationToken)
        {
            var started = DateTimeOffset.UtcNow;
            var bars = new List<OhlcvBar>();
            await foreach (var bar in GetBarsAsync([ticker], [timeframe], startUtc, endUtc, cancellationToken))
            {
                if (bars.Count >= maximumBars) throw new InvalidOperationException("Synthetic source exceeds its accepted row allowance.");
                bars.Add(bar);
            }
            BarCaptures++;
            CapturedBars += bars.Count;
            return new(bars, await ArchiveAsync("bars", bars, started, cancellationToken));
        }

        /// <summary>Captures every requested calendar date, preserving closed dates as explicit fixture evidence.</summary>
        public async Task<HistoricalCalendarCapture> CaptureHistoricalCalendarAsync(DateOnly startDate, DateOnly endDate,
            CancellationToken cancellationToken)
        {
            var started = DateTimeOffset.UtcNow;
            var sessions = await LoadMarketSessionSchedulesAsync(startDate, endDate, cancellationToken);
            return new(sessions, await ArchiveAsync("calendar", sessions, started, cancellationToken));
        }

        /// <summary>Provides full session bars with a high-volume opening range on the current session.</summary>
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> timeframes,
            DateTimeOffset start, DateTimeOffset end, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var timeframe in timeframes)
            {
                RequestedTimeframes.Add(timeframe);
                foreach (var ticker in tickers) RequestedSources.Add((ticker, timeframe));
                if (timeframe == "1d")
                {
                    // Daily candles for the daily eligibility check: one per session dated midnight New York, matching the
                    // regular-session five-minute candles below (78 bars of 100,000 shares, open and close $99).
                    foreach (var ticker in tickers)
                    foreach (var date in sessionDates)
                    {
                        var at = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), ExchangeZone));
                        if (at < start || at >= end) continue;
                        var known = date == new DateOnly(2026, 10, 1) && CurrentDailyCloseKnownAtUtc is { } selected
                            ? selected : at.AddHours(16);
                        var closeFixture = date == new DateOnly(2026, 10, 1) && KeepEntryBarAboveStop;
                        yield return new(ticker, at, timeframe, 99m, 100.2m, closeFixture ? 98m : 95m,
                            closeFixture ? 100.1m : 99m, closeFixture ? 8_100_000m : 7_800_000m,
                            "sip", adjustmentPolicy, known, end);
                    }
                    continue;
                }
                Assert.Equal("5m", timeframe);
                foreach (var ticker in tickers)
                foreach (var date in sessionDates)
                for (var slot = 0; slot < 78; slot++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var at = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(new TimeOnly(9, 30)), ExchangeZone)).AddMinutes(slot * 5);
                    if (at < start || at >= end || at == OmitBarAt) continue;
                    var current = date == new DateOnly(2026, 10, 1);
                    var (open, high, low, close) = !current ? (99m, 100m, 95m, 99m) : slot switch {
                        // The published v5 range is slot0; its next-bar entry is slot1, so every later bar must preserve the position for the close test.
                        > 0 when KeepEntryBarAboveStop => (100.05m, 100.2m, 99.9m, 100.1m),
                        < 3 => (99m, outwardRounding ? 100.0051m : 100m, outwardRounding ? 97.9976m : 98m, 99.5m),
                        3 => (100.05m, 100.2m, 99.5m, 100.1m),
                        _ => (100.1m, 100.2m, 99.8m, 100.1m)
                    };
                    var volume = current && slot < 3 ? 200000m : 100000m;
                    FineRowsRead++;
                    yield return new(ticker, at, timeframe, open, high, low, close, volume, "sip", adjustmentPolicy, at.AddMinutes(5), end);
                }
            }
        }

        /// <summary>Returns every declared synthetic trading date plus explicit closed dates, so baseline selection never guesses weekdays.</summary>
        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(DateOnly startDateInclusive,
            DateOnly endDateInclusive, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(
                Enumerable.Range(startDateInclusive.DayNumber, endDateInclusive.DayNumber - startDateInclusive.DayNumber + 1)
                    .Select(DateOnly.FromDayNumber).ToDictionary(date => date, date =>
                        sessionDates.Contains(date)
                            ? MarketSessionSchedule.RegularDay(date) : MarketSessionSchedule.Closed(date)));

        /// <summary>Declares exactly twenty completed prior sessions for the ORB volume baseline.</summary>
        internal static IReadOnlyList<DateOnly> SessionDates(int count = 21)
        {
            var current = new DateOnly(2026, 10, 1);
            var dates = new List<DateOnly> { current };
            for (var date = current.AddDays(-1); dates.Count < count; date = date.AddDays(-1))
                if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) dates.Add(date);
            return dates.Order().ToArray();
        }

        /// <summary>Labels synthetic bytes and actual collection clocks rather than asserting historical provider receipts.</summary>
        private async Task<HistoricalQueryEvidence> ArchiveAsync<T>(string kind, T payload, DateTimeOffset started, CancellationToken token)
        {
            var receipt = await archive.ArchiveAsync(new("synthetic-intraday-v1", kind, DateTimeOffset.UtcNow, "json", "application/json",
                Attributes: new Dictionary<string, string> { ["syntheticFixture"] = "true", ["originalHistoricalReceiptClaim"] = "false" }),
                JsonSerializer.SerializeToUtf8Bytes(payload), token);
            return new(started, DateTimeOffset.UtcNow, true, [receipt]);
        }
    }
}
