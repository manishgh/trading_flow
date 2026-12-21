using System.Runtime.CompilerServices;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Data.Evidence;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Research;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Services;
using Xunit;

namespace TradingFlow.Tests;

/// <summary>
/// Preserves shared causality, catalyst-window clamping, cache-only catalyst enforcement, and five-minute
/// evidence-catalog pre-flight guards exercised by the kept active swing strategies.
/// </summary>
public sealed class SwingCatalystAndPreflightTests
{
    private static readonly string Root = TestRepository.FindRoot();

    /// <summary>
    /// Verifies StrategyDecisionKernel honors a strategy's frozen historical receipt-delay contract (+5m) in
    /// Backtest mode while preserving the actual observed HTTP firstReceivedAtUtc in audit JSON, blocks when
    /// observed receipt is in the future under Paper/Live mode, and fails closed when required 5m bars are absent.
    /// </summary>
    [Fact]
    public void StrategyDecisionKernel_HistoricalReceiptDelayContract_TriggersInBacktestAndPreservesObservedReceiptAndBlocksLive()
    {
        var ny = ResolveNewYork();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), reader);
        var baseArtifact = Assert.Single(catalog.GetSnapshot().ExecutableArtifacts,
            a => a.Identity.StrategyId == "technical.ema21-trend-pullback" && a.Identity.SemanticVersion == "3.1.0");
        var definition = BuildReceiptDelayCatalystDefinition(baseArtifact.ResolvedStrategy);
        var runtimeBacktest = TestRepository.DiagnosticRuntime(baseArtifact, definition, "3.1.0");
        var runtimeLive = runtimeBacktest with { SelectionMode = StrategySelectionMode.RunPaperShadow };

        var tradingDates = new List<DateOnly>(21);
        for (var cursor = new DateOnly(2026, 6, 1); tradingDates.Count < 21; cursor = cursor.AddDays(1))
        {
            if (cursor.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            tradingDates.Add(cursor);
        }

        var dailyBars = new List<OhlcvBar>(21);
        var dailySnaps = new List<IndicatorSnapshot>(21);
        var fiveMinBars = new List<OhlcvBar>();
        var fiveMinSnaps = new List<IndicatorSnapshot>();
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();

        for (var i = 0; i < 20; i++)
        {
            var date = tradingDates[i];
            schedules[date] = new MarketSessionSchedule(date, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
            var dBar = DailyBar(date, ny, 100m, 105m, 100m, 100m, 300_000m) with { DataFeed = "sip", AdjustmentPolicy = "raw" };
            dailyBars.Add(dBar);
            dailySnaps.Add(Snapshot(dBar.Timestamp, 100m, atr: 2.0m) with
            {
                DataFeed = "sip",
                AdjustmentPolicy = "raw",
                MarketEvidenceReliability = "verified_same_feed"
            });
            foreach (var b5 in BuildOpeningSixBars(date, ny, 100m, 102m, 99m, 101m, 20_000m))
            {
                var tagged = b5 with { DataFeed = "sip", AdjustmentPolicy = "raw" };
                fiveMinBars.Add(tagged);
                fiveMinSnaps.Add(Snapshot(tagged.Timestamp, tagged.Close, atr: 0.5m) with
                {
                    Timeframe = "5m",
                    DataFeed = "sip",
                    AdjustmentPolicy = "raw",
                    MarketEvidenceReliability = "verified_same_feed"
                });
            }
        }

        var signalDate = tradingDates[20];
        schedules[signalDate] = new MarketSessionSchedule(signalDate, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
        var signalDaily = DailyBar(signalDate, ny, 102m, 108m, 101.5m, 107m, 500_000m) with { DataFeed = "sip", AdjustmentPolicy = "raw" };
        dailyBars.Add(signalDaily);
        dailySnaps.Add(Snapshot(signalDaily.Timestamp, 107m, atr: 2.5m) with
        {
            DataFeed = "sip",
            AdjustmentPolicy = "raw",
            MarketEvidenceReliability = "verified_same_feed"
        });
        var dayFiveMin = BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101.5m, 104m, 50_000m)
            .Append(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(15, 0), ny), 104m, 107m, 103.5m, 106.5m, 200_000m));
        foreach (var b5 in dayFiveMin)
        {
            var tagged = b5 with { DataFeed = "sip", AdjustmentPolicy = "raw" };
            fiveMinBars.Add(tagged);
            fiveMinSnaps.Add(Snapshot(tagged.Timestamp, tagged.Close, atr: 0.5m) with
            {
                Timeframe = "5m",
                DataFeed = "sip",
                AdjustmentPolicy = "raw",
                MarketEvidenceReliability = "verified_same_feed"
            });
        }

        var publishedUtc = ToUtc(signalDate, new TimeOnly(8, 0), ny);
        var novReceivedUtc = new DateTimeOffset(2026, 11, 19, 15, 0, 0, TimeSpan.Zero);
        var historicalEarnings = new CatalystEvent(
            "ACME",
            publishedUtc,
            CatalystType.EarningsRelease,
            "ACME reports Q2 earnings and beats estimates",
            SentimentScore: 0.75m,
            Provider: "alpaca",
            ExternalId: "art-june-2026",
            ReceivedAt: novReceivedUtc,
            UpdatedAt: publishedUtc,
            AvailabilityEvidence: CatalystAvailabilityEvidence.ObservedReceiptTime,
            DecisionAvailableAt: novReceivedUtc,
            DecisionAvailabilityEvidence: CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
            ClassificationVersion: "finbert-v1");

        var decisionTimeUtc = signalDaily.Timestamp.AddDays(1);
        var barsByTf = new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = fiveMinBars };
        var snapsByTf = new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps, ["5m"] = fiveMinSnaps };
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtimeBacktest.Identity.StrategyId, "1d", signalDaily.Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("ACME", setupKey, decisionTimeUtc, decisionTimeUtc.AddDays(1)) with
        {
            IsPersisted = true,
            IsActive = true
        };
        var eligible = new StrategyEligibilityEvidence(true, "test", "ok", decisionTimeUtc, "{}");
        var runId = Guid.NewGuid();
        var kernel = new StrategyDecisionKernel();

        // Backtest mode honors frozen +5m receipt delay while preserving actual November firstReceivedAtUtc in audit JSON.
        var backtestRequest = StrategyDecisionRequestAssembler.Create(
            runtimeBacktest, "ACME", barsByTf, snapsByTf, [historicalEarnings], decisionTimeUtc,
            discovery, eligible, eligible, StrategyCandidateState.DataWarming, 0, setupKey,
            decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var backtestDecision = kernel.Evaluate(backtestRequest);

        Assert.True(backtestDecision.IsTriggered, $"Expected triggered decision; got state={backtestDecision.State}, reason={backtestDecision.NoEntryReason}");
        Assert.Equal("long", backtestDecision.Direction);
        Assert.Equal("earnings", backtestDecision.Signal!.MatchedCatalystCategory);
        using (var doc = JsonDocument.Parse(backtestDecision.CanonicalDecisionJson))
        {
            var catalystNode = doc.RootElement.GetProperty("semantic").GetProperty("catalysts")[0];
            Assert.Equal(novReceivedUtc, catalystNode.GetProperty("firstReceivedAtUtc").GetDateTimeOffset());
            Assert.Equal(publishedUtc.AddMinutes(5), catalystNode.GetProperty("assumedAvailableAtUtc").GetDateTimeOffset());
        }

        // Paper/Live mode refuses future observed receipt times.
        var liveRequest = StrategyDecisionRequestAssembler.Create(
            runtimeLive, "ACME", barsByTf, snapsByTf, [historicalEarnings], decisionTimeUtc,
            discovery, eligible, eligible, StrategyCandidateState.DataWarming, 0, setupKey,
            decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var liveDecision = kernel.Evaluate(liveRequest);
        Assert.False(liveDecision.IsTriggered);
        Assert.Equal("tier1_catalyst_missing", liveDecision.NoEntryReason);

        // Missing or empty 5m bars for a 5m-dependent daily strategy fail closed via DataWarming.
        var emptyFiveMinRequest = StrategyDecisionRequestAssembler.Create(
            runtimeBacktest, "ACME",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = Array.Empty<OhlcvBar>() },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps, ["5m"] = Array.Empty<IndicatorSnapshot>() },
            [historicalEarnings], decisionTimeUtc, discovery, eligible, eligible,
            StrategyCandidateState.DataWarming, 0, setupKey, decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var emptyFiveMinDecision = kernel.Evaluate(emptyFiveMinRequest);
        Assert.False(emptyFiveMinDecision.IsTriggered);
        Assert.Equal(StrategyCandidateState.DataWarming, emptyFiveMinDecision.State);
        Assert.Equal("market_state_not_warm", emptyFiveMinDecision.NoEntryReason);

        var absentFiveMinRequest = StrategyDecisionRequestAssembler.Create(
            runtimeBacktest, "ACME",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
            [historicalEarnings], decisionTimeUtc, discovery, eligible, eligible,
            StrategyCandidateState.DataWarming, 0, setupKey, decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var absentFiveMinDecision = kernel.Evaluate(absentFiveMinRequest);
        Assert.False(absentFiveMinDecision.IsTriggered);
        Assert.Equal(StrategyCandidateState.DataWarming, absentFiveMinDecision.State);
        Assert.Equal("market_state_not_warm", absentFiveMinDecision.NoEntryReason);
    }

    /// <summary>
    /// Verifies ResearchScreenSources binds 5m datasets collected for eligible.csv, WorkflowRunConfiguration and
    /// PreparedMarketDataService refuse missing 5m datasets upfront for DailyRthFiveMinuteV1 and 5m-dependent daily
    /// strategies, and BasicStrategyEvaluator fails closed on missing Tier-1 catalyst labels.
    /// </summary>
    [Fact]
    public async Task ResearchScreenSources_BindsEligibleFiveMinuteDatasetsAndPreFlightGuardsRefuseMissing5m()
    {
        using var root = new TemporaryFolder();
        var folder = Path.Combine(root.Path, "screen-eligible");
        Directory.CreateDirectory(folder);
        await File.WriteAllLinesAsync(Path.Combine(folder, "eligible.csv"),
            ["session_date,ticker", "2026-06-21,ACME"]);
        await ResearchScreenManifest.PublishAsync(
            folder,
            new ResearchScreenInputs("daily-ds", "actions-ds", null, "sessions-ds", "secmaster-ds"),
            new DailyScreenRules(5m, DailyScreenPriceBasis.PriorClose, 20, MinAverageDollarVolume: 20_000_000m, MinHistorySessions: 253, MinAverageRangePercent: 2.5m),
            null,
            new DateOnly(2026, 6, 1),
            new DateOnly(2026, 6, 30),
            "test",
            null,
            default);
        var screen = PublishedResearchScreen.Read(folder);
        using var catalog = new SyntheticEvidenceCatalog();
        var five = await catalog.BarsAsync("5m", screen.RankedListSha256,
            [SyntheticEvidenceCatalog.Row("ACME", "5m", new(2026, 6, 21, 13, 30, 0, TimeSpan.Zero), 100m)]);

        var withFive = ResearchScreenSources.ResolveReference(screen, [five]);
        var withoutFive = ResearchScreenSources.ResolveReference(screen, []);
        Assert.Equal(new[] { five.DatasetId }, withFive.FiveMinuteDatasetIds);
        Assert.Empty(withoutFive.FiveMinuteDatasetIds);

        var reader = new SimpleYamlReader();
        var bollingerPath = Path.Combine(Root, "configs", "backtest", "strategies", "bollinger-squeeze-breakout.bt-v1.2-3r.yaml");
        var ema21 = reader.ReadStrategy(Path.Combine(Root, "configs", "backtest", "strategies", "ema21-trend-pullback.bt-v3.1.yaml"));
        var fiveMinuteDailyStrategy = BuildReceiptDelayCatalystDefinition(ema21);

        // WorkflowRunConfiguration pre-flight guard refuses missing 5m datasets for DailyRthFiveMinuteV1 or 5m-dependent daily setups.
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRunConfiguration.RequireFiveMinuteBarsForDailyStrategies(withoutFive, [fiveMinuteDailyStrategy], null));
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRunConfiguration.RequireFiveMinuteBarsForDailyStrategies(withoutFive, [], ExecutionReplayPolicy.DailyRthFiveMinuteV1));
        WorkflowRunConfiguration.RequireFiveMinuteBarsForDailyStrategies(withFive, [fiveMinuteDailyStrategy], ExecutionReplayPolicy.DailyRthFiveMinuteV1);

        // PreparedMarketDataService pre-flight guard refuses evidence_catalog runs with DailyRthFiveMinuteV1 and no 5m datasets.
        var baseProfile = reader.ReadBacktestRun(Path.Combine(Root, "configs", "backtest", "swing-backtest-profile.yaml"));
        var catalogConfigWithout5m = new EvidenceCatalogProviderConfig(
            Path.Combine(root.Path, "catalog.db"), Path.Combine(root.Path, "objects"), screen.RankedListSha256,
            "daily-ds", "sessions-ds", [], [], "actions-ds", [], "secmaster-ds");
        var runWithout5m = baseProfile with
        {
            Provider = EvidenceCatalogMarketDataProvider.ProviderName,
            Tickers = ["ACME"],
            Strategies = [bollingerPath],
            Engine = baseProfile.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthFiveMinuteV1 },
            TimeWindow = baseProfile.TimeWindow with
            {
                Type = "fixed",
                Start = new DateTimeOffset(2026, 6, 1, 4, 0, 0, TimeSpan.Zero),
                End = new DateTimeOffset(2026, 7, 1, 4, 0, 0, TimeSpan.Zero)
            },
            Providers = baseProfile.Providers with { EvidenceCatalog = catalogConfigWithout5m },
            Universe = UniverseConfig.StaticUniverse with { RankedMembership = new(screen.ManifestPath, screen.ManifestSha256) }
        };
        var preparedService = new PreparedMarketDataService(
            ConfiguredDataProviders.FromEnvironment(),
            _ => new EvidenceCatalogMarketDataProvider(
                catalogConfigWithout5m,
                catalog.GetAsync,
                catalog.Reader,
                new FileSystemRawArchiveWriter(new RawArchiveOptions(catalog.RawRoot))));
        var preparedError = Assert.Throws<InvalidOperationException>(() => preparedService.ValidateRequest(
            new PreparedMarketDataRequest(
                1, "test-no-5m", new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
                [new PreparedMarketDataBook("book-1", runWithout5m, [fiveMinuteDailyStrategy])])));
        Assert.Contains("five_minute_datasets", preparedError.Message, StringComparison.Ordinal);

        // BasicStrategyEvaluator fails closed even if a signal omits both MatchedCatalystCategory and RejectionDetail.
        var momentumWithTier1 = fiveMinuteDailyStrategy with
        {
            EntryRules = fiveMinuteDailyStrategy.EntryRules with
            {
                SetupType = "momentum",
                OpeningRangeMinutes = 0,
                MinOpeningRelativeVolume = null,
                RequireDailyCloseAboveOpeningRangeHigh = false,
                RequireDailyCloseAboveSessionVwap = false,
                MinGapUpAtr = null,
                MinAverageRangePct = null,
                MinAverageDollarVolume = null
            }
        };
        var blankSignal = new TradeSignal(
            "ACME", new DateTimeOffset(2026, 6, 21, 4, 0, 0, TimeSpan.Zero), "1d",
            107m, 500_000m, 55m, 2m,
            true, false, false, false, false, false, false, false,
            true, true, true, null, true, true, true);
        Assert.Equal("tier1_catalyst_missing", new BasicStrategyEvaluator().GetLongEntryRejection(momentumWithTier1, blankSignal, 1.0m));
    }

    /// <summary>
    /// Verifies ResolveCatalystLoadStart clamps 400-day candle warmup dataStart to windowStart - 96h for standard
    /// news lookbacks, honors larger configured lookbacks (+24h slack) and previous-session-close windows, and safely
    /// handles boundary/extreme inputs without underflow or overflow.
    /// </summary>
    [Fact]
    public void ResolveCatalystLoadStart_ClampsWarmupDataStartAndRespectsConfiguredLookbacks()
    {
        var reader = new SimpleYamlReader();
        var baseRun = reader.ReadBacktestRun(Path.Combine(Root, "configs/backtest/swing-backtest-profile.yaml")) with
        {
            News = new NewsConfig(Enabled: true, ProviderName: "alpaca", VetoTtlMinutes: 120, VetoNegativeThreshold: -0.15m)
        };
        var ema21 = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/ema21-trend-pullback.bt-v3.1.yaml"));
        var rubberBand = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/rubber-band-reclaim.bt-v2.yaml"));
        var tier1News = BuildReceiptDelayCatalystDefinition(ema21);

        var windowStart = new DateTimeOffset(2026, 5, 1, 4, 0, 0, TimeSpan.Zero);
        var dataStart = windowStart.AddDays(-400);

        // 18h Tier-1 news (+5m delay) and 48h fresh-news veto both clamp to the 96h floor (72h attachment + 24h slack).
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [tier1News], dataStart, windowStart));
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [rubberBand], dataStart, windowStart));
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [tier1News, rubberBand], dataStart, windowStart));

        // Unused MaxNewsAgeHours (when UsesMaxNewsAge == false) must not widen the load window past VetoFreshNewsHours / 96h floor.
        var unusedMaxNewsAge = rubberBand with
        {
            EntryRules = rubberBand.EntryRules with { VetoFreshNewsHours = 48m, MaxNewsAgeHours = 120m }
        };
        Assert.False(HistoricalNewsPresenceEvaluation.UsesMaxNewsAge(unusedMaxNewsAge.EntryRules));
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [unusedMaxNewsAge], dataStart, windowStart));

        // Larger VetoFreshNewsHours extends the load window (+24h daily-bar slack).
        var longFreshVeto = rubberBand with { EntryRules = rubberBand.EntryRules with { VetoFreshNewsHours = 120m } };
        Assert.Equal(windowStart.AddHours(-144), BacktestRunner.ResolveCatalystLoadStart(baseRun, [longFreshVeto], dataStart, windowStart));

        // Larger active MaxNewsAgeHours (plus 24h slack and receipt delay) extends the load window.
        var longPositiveNews = tier1News with
        {
            EntryRules = tier1News.EntryRules with { RequirePositiveNews = true, MaxNewsAgeHours = 96m, CatalystReceiptDelayMinutes = 30 }
        };
        Assert.Equal(windowStart.AddHours(-120.5), BacktestRunner.ResolveCatalystLoadStart(baseRun, [longPositiveNews], dataStart, windowStart));

        // Larger MaxCatalystConfirmationBars ((bars * 96h) + 24h slack) extends the load window.
        var singleBarCatalyst = tier1News with { EntryRules = tier1News.EntryRules with { MaxCatalystConfirmationBars = 1 } };
        Assert.Equal(windowStart.AddHours(-120), BacktestRunner.ResolveCatalystLoadStart(baseRun, [singleBarCatalyst], dataStart, windowStart));
        var multiBarCatalyst = tier1News with { EntryRules = tier1News.EntryRules with { MaxCatalystConfirmationBars = 3 } };
        Assert.Equal(windowStart.AddHours(-312), BacktestRunner.ResolveCatalystLoadStart(baseRun, [multiBarCatalyst], dataStart, windowStart));

        // Larger run.News.VetoTtlMinutes extends the load window (+24h slack).
        var longVetoTtlRun = baseRun with { News = baseRun.News with { VetoTtlMinutes = 6000 } };
        Assert.Equal(windowStart.AddHours(-124), BacktestRunner.ResolveCatalystLoadStart(longVetoTtlRun, [tier1News], dataStart, windowStart));

        // Never returns earlier than dataStart even when dataStart is within 96h of windowStart.
        var shortWarmupStart = windowStart.AddHours(-24);
        Assert.Equal(shortWarmupStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [tier1News], shortWarmupStart, windowStart));

        // Boundary and extreme inputs return safely without throwing.
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [], dataStart, windowStart));
        var negativeVetoTtlRun = baseRun with { News = baseRun.News with { VetoTtlMinutes = -60 } };
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(negativeVetoTtlRun, [tier1News], dataStart, windowStart));
        var hugeVetoTtlRun = baseRun with { News = baseRun.News with { VetoTtlMinutes = int.MaxValue } };
        Assert.Equal(dataStart, BacktestRunner.ResolveCatalystLoadStart(hugeVetoTtlRun, [tier1News], dataStart, windowStart));
        var hugeConfirmBars = tier1News with { EntryRules = tier1News.EntryRules with { MaxCatalystConfirmationBars = int.MaxValue } };
        Assert.Equal(dataStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [hugeConfirmBars], dataStart, windowStart));
        Assert.Equal(windowStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [tier1News], windowStart, windowStart));
        var invertedDataStart = windowStart.AddDays(5);
        Assert.Equal(invertedDataStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [tier1News], invertedDataStart, windowStart));

        // Previous-session-close news window uses shared 120h lookback + delay in backtests and 144h + delay on Desk.
        var prevSessionCloseLong = tier1News with
        {
            EntryRules = tier1News.EntryRules with { UsePreviousSessionCloseNewsWindow = true }
        };
        var expectedBacktestLookbackHours = StrategySubscriptionPlan.PreviousSessionCloseLookbackHours + (5d / 60d);
        var expectedDeskLookbackHours =
            (decimal)(StrategySubscriptionPlan.PreviousSessionCloseLookbackHours +
                      StrategySubscriptionPlan.PreviousSessionCloseIntradayCutoffSlackHours) + (5m / 60m);
        var prevSessionLoadStart = BacktestRunner.ResolveCatalystLoadStart(baseRun, [prevSessionCloseLong], dataStart, windowStart);
        Assert.Equal(windowStart.AddHours(-expectedBacktestLookbackHours), prevSessionLoadStart);
        Assert.True(prevSessionLoadStart >= new DateTimeOffset(2026, 4, 26, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromHours(expectedBacktestLookbackHours), StrategySubscriptionPlan.ResolveFeatureSet(prevSessionCloseLong).MaxCatalystLookback);
        Assert.Equal(expectedDeskLookbackHours, StrategyCapabilityInspector.RequiredNewsLookbackHours(prevSessionCloseLong));
    }

    /// <summary>
    /// Verifies cache_only backtests with a 400-day candle warmup succeed when the catalyst cache truthfully covers
    /// [windowStart - 96h, windowEnd] (enforcing a pre-window fresh_news_veto on rubber-band-reclaim@2.0.0) and fail
    /// closed when the cache omits the required 96h pre-window lookback.
    /// </summary>
    [Fact]
    public async Task BacktestRunner_CacheOnlyMode_SucceedsWithTruthfulEvaluationWindowCatalystCache()
    {
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), reader);
        var baseProfile = reader.ReadBacktestRun(Path.Combine(Root, "configs/backtest/swing-backtest-profile.yaml"));
        var ny = ResolveNewYork();

        var tradingDays = new List<DateOnly>();
        for (var day = new DateOnly(2025, 3, 20); day <= new DateOnly(2026, 5, 15); day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                tradingDays.Add(day);
        }

        var firstEvalDay = new DateOnly(2026, 5, 1);
        var firstEvalIndex = tradingDays.IndexOf(firstEvalDay);
        Assert.True(firstEvalIndex >= 60);
        var prevClose = 100m + ((firstEvalIndex - 3) * 0.2m) + 0.2m;
        var dailyBars = new List<OhlcvBar>(tradingDays.Count);
        for (var index = 0; index < tradingDays.Count; index++)
        {
            var day = tradingDays[index];
            var ts = ToUtc(day, TimeOnly.MinValue, ny);
            decimal open, high, low, close;
            if (index == firstEvalIndex - 2)
            {
                open = prevClose; high = prevClose + 1.0m; low = prevClose - 5.0m; close = prevClose - 4.0m;
            }
            else if (index == firstEvalIndex - 1)
            {
                open = prevClose - 4.0m; high = prevClose - 3.0m; low = prevClose - 20.0m; close = prevClose - 19.0m;
            }
            else if (index == firstEvalIndex)
            {
                open = prevClose - 8.0m; high = prevClose + 3.0m; low = prevClose - 9.0m; close = prevClose + 2.0m;
            }
            else
            {
                var basePrice = 100m + (index * 0.2m);
                open = basePrice;
                high = basePrice + 3.0m;
                low = basePrice - 2.5m;
                close = basePrice + 0.2m;
            }
            dailyBars.Add(new OhlcvBar("NEWSX", ts, "1d", open, high, low, close, 1_000_000m,
                "sip", "raw", KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1)));
        }

        var schedules = Enumerable.Range(0, (tradingDays[^1].DayNumber - tradingDays[0].DayNumber) + 10)
            .Select(offset => tradingDays[0].AddDays(-5 + offset))
            .ToDictionary(day => day, day => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                ? MarketSessionSchedule.Closed(day)
                : MarketSessionSchedule.RegularDay(day));

        var windowStart = ToUtc(firstEvalDay, TimeOnly.MinValue, ny);
        var windowEnd = ToUtc(new DateOnly(2026, 5, 16), TimeOnly.MinValue, ny);

        var rubberArtifact = catalog.GetSnapshot().ExecutableArtifacts
            .Single(a => a.Identity.StrategyId == "technical.rubber-band-reclaim" && a.Identity.SemanticVersion == "2.0.0");
        var definition = rubberArtifact.ResolvedStrategy with
        {
            Regime = null,
            Research = null,
            EntryRules = rubberArtifact.ResolvedStrategy.EntryRules with
            {
                VetoFreshNewsHours = 72m,
                RequirePriceAboveSma200 = false,
                ExcludeDaysBeforeEarnings = null
            }
        };
        var runtimeStrategy = TestRepository.DiagnosticRuntime(rubberArtifact, definition, rubberArtifact.Identity.SemanticVersion);

        // (a) Truthful [windowStart - 96h, windowEnd] cache enforces pre-window fresh_news_veto on the first evaluated bar.
        using (var temp = new TemporaryFolder())
        {
            var normalizedRoot = Path.Combine(temp.Path, "normalized");
            var windowSegment = $"{windowStart:yyyyMMdd}-{windowEnd:yyyyMMdd}";
            var catalystDir = Path.Combine(normalizedRoot, windowSegment, "NEWSX");
            Directory.CreateDirectory(catalystDir);
            var cacheStart = windowStart.AddHours(-96);
            var preWindowCatalystAt = windowStart.AddHours(-48);
            var preWindowEvent = new CatalystEvent(
                Ticker: "NEWSX",
                Timestamp: preWindowCatalystAt,
                Type: CatalystType.NewsReport,
                Headline: "Pre-window earnings guidance update",
                SentimentScore: 0.40m,
                Provider: "alpaca",
                ExternalId: "pre-window-1",
                ReceivedAt: preWindowCatalystAt,
                UpdatedAt: preWindowCatalystAt,
                AvailabilityEvidence: CatalystAvailabilityEvidence.ObservedReceiptTime,
                DecisionAvailableAt: preWindowCatalystAt,
                DecisionAvailabilityEvidence: CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
                ClassificationVersion: "finbert-test-v1");
            var cachePath = Path.Combine(catalystDir,
                $"catalysts_alpaca_{cacheStart.UtcDateTime:yyyyMMddHHmm}_{windowEnd.UtcDateTime:yyyyMMddHHmm}.json");
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(new[] { preWindowEvent }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var run = BuildCacheOnlyTestRun(baseProfile, temp.Path, normalizedRoot, windowStart, windowEnd);
            var runner = new BacktestRunner(
                reader,
                catalog,
                marketDataProviderFactory: _ => new SyntheticDailyMarketProvider(dailyBars, schedules));

            var result = await runner.RunValidatedAsync(
                run,
                [runtimeStrategy],
                DateTimeOffset.UtcNow,
                Path.Combine(run.ResultsRoot, "result.json"),
                default);

            Assert.True(result.EconomicResultsComplete);
            Assert.DoesNotContain(result.TickerResults, item => !String.IsNullOrWhiteSpace(item.ErrorMessage));
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Contains(diagnostic.RejectionCounts, pair => pair.Key.StartsWith("fresh_news_veto", StringComparison.Ordinal) && pair.Value >= 1);
            Assert.Contains(
                diagnostic.RejectionExamples.Where(pair => pair.Key.StartsWith("fresh_news_veto", StringComparison.Ordinal)).SelectMany(pair => pair.Value),
                example => example.Contains("AgeHours: 48.0, VetoWithin: 72.0", StringComparison.Ordinal) &&
                           example.Contains("Pre-window earnings guidance update", StringComparison.Ordinal));
        }

        // (b) Cache covering only [windowStart, windowEnd] without the required 96h lookback fails closed.
        using (var missingLookbackTemp = new TemporaryFolder())
        {
            var normalizedRoot = Path.Combine(missingLookbackTemp.Path, "normalized");
            var windowSegment = $"{windowStart:yyyyMMdd}-{windowEnd:yyyyMMdd}";
            var catalystDir = Path.Combine(normalizedRoot, windowSegment, "NEWSX");
            Directory.CreateDirectory(catalystDir);
            var shortCachePath = Path.Combine(catalystDir,
                $"catalysts_alpaca_{windowStart.UtcDateTime:yyyyMMddHHmm}_{windowEnd.UtcDateTime:yyyyMMddHHmm}.json");
            await File.WriteAllTextAsync(shortCachePath, "[]");

            var run = BuildCacheOnlyTestRun(baseProfile, missingLookbackTemp.Path, normalizedRoot, windowStart, windowEnd);
            var runner = new BacktestRunner(
                reader,
                catalog,
                marketDataProviderFactory: _ => new SyntheticDailyMarketProvider(dailyBars, schedules));

            var failure = await Assert.ThrowsAsync<FileNotFoundException>(() => runner.RunValidatedAsync(
                run,
                [runtimeStrategy],
                DateTimeOffset.UtcNow,
                Path.Combine(run.ResultsRoot, "result.json"),
                default));
            Assert.Contains("No cached alpaca catalysts cover NEWSX", failure.Message, StringComparison.Ordinal);
        }
    }

    // Derives an in-memory Tier-1 catalyst + 30m opening-range daily definition preserving ema21@3.1.0's +5m receipt delay.
    private static StrategyDefinition BuildReceiptDelayCatalystDefinition(StrategyDefinition ema21V31) => ema21V31 with
    {
        Regime = null,
        Research = null,
        EntryRules = ema21V31.EntryRules with
        {
            SetupType = "news_orb_swing",
            MinVolumeSpike = 0m,
            VolumeConfirmationMode = "none",
            MinEntryRsi = 0m,
            MaxEntryRsi = 100m,
            TrendFilter = "none",
            MacdFilter = "none",
            RequirePriceAboveBollingerMiddle = false,
            RequireMacdHistogramPositive = false,
            RequirePriceAboveVwap = false,
            RequirePriceAboveEma20 = false,
            RequirePriceAboveEma50 = false,
            RequireEma20AboveEma50 = false,
            RequirePriceAboveSma50 = false,
            RequirePriceAboveSma200 = false,
            Sma50RisingLookbackBars = 0,
            MinCloseLocationValue = null,
            MinAverageRangePct = null,
            MinAverageDollarVolume = null,
            ExcludeDaysBeforeEarnings = null,
            RequirePositiveNews = true,
            MinNewsSentiment = 0.20m,
            MaxNewsAgeHours = 18m,
            AllowedCatalystCategories = "earnings",
            CatalystReceiptDelayMinutes = 5,
            OpeningRangeMinutes = 30,
            MinOpeningRelativeVolume = 1.5m,
            RequireDailyCloseAboveOpeningRangeHigh = true,
            RequireDailyCloseAboveSessionVwap = true,
            MinGapUpAtr = 0.5m
        }
    };

    // Builds a cache_only daily backtest config with a 400-day candle warmup and frozen daily eligibility rules.
    private static BacktestRunConfig BuildCacheOnlyTestRun(
        BacktestRunConfig baseProfile,
        string rootPath,
        string normalizedRoot,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd) => baseProfile with
    {
        RunName = "cache-only-clamped-catalyst-test",
        Provider = "evidence_catalog",
        Tickers = ["NEWSX"],
        Intervals = ["1d"],
        DerivedTimeframes = new DerivedTimeframeConfig("1d"),
        RawRoot = Path.Combine(rootPath, "raw"),
        NormalizedRoot = normalizedRoot,
        ResultsRoot = Path.Combine(rootPath, "results"),
        CachePolicy = "cache_only",
        Engine = baseProfile.Engine with
        {
            WorkerCount = 1,
            IndicatorWarmupBars = 60,
            FailFast = true,
            ExecutionReplayPolicyId = null
        },
        TimeWindow = new TimeWindowConfig(
            "fixed",
            LookbackDays: 15,
            Start: windowStart,
            End: windowEnd,
            WarmupLookbackDays: 400),
        News = baseProfile.News with { Enabled = true, ProviderName = "alpaca", VetoTtlMinutes = 120 },
        Universe = UniverseConfig.StaticUniverse with
        {
            Mode = UniverseConfig.ResolvedSnapshotMode,
            ResolvedSource = "test_fixture",
            SelectedSourceTickers = ["NEWSX"],
            ResolvedAtUtc = windowStart,
            DailyEligibility = new(1m, DailyScreenPriceBasis.PriorClose, 1, MinHistorySessions: 1)
        }
    };

    // Minimal in-memory market data, session-schedule, and raw-SIP provenance provider for catalyst-window tests.
    private sealed class SyntheticDailyMarketProvider(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules)
        : IMarketDataProvider, IMarketSessionScheduleProvider, IMarketDataProvenanceProvider
    {
        public MarketDataProvenance MarketDataProvenance => new("alpaca", "sip", "raw");

        /// <summary>Streams matching in-memory bars within [start, end] for requested tickers and timeframes.</summary>
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes,
            DateTimeOffset start,
            DateTimeOffset end,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var bar in bars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tickers.Contains(bar.Ticker, StringComparer.OrdinalIgnoreCase) &&
                    timeframes.Contains(bar.Timeframe, StringComparer.OrdinalIgnoreCase) &&
                    bar.Timestamp >= start && bar.Timestamp <= end)
                {
                    yield return bar;
                }
            }
            await Task.CompletedTask;
        }

        /// <summary>Returns the prebuilt trading-day schedule over the requested date range.</summary>
        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDateInclusive,
            DateOnly endDateInclusive,
            CancellationToken cancellationToken)
        {
            var slice = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var day = startDateInclusive; day <= endDateInclusive; day = day.AddDays(1))
            {
                slice[day] = schedules.TryGetValue(day, out var schedule)
                    ? schedule
                    : day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                        ? MarketSessionSchedule.Closed(day)
                        : MarketSessionSchedule.RegularDay(day);
            }
            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(slice);
        }
    }

    // Builds the six consecutive 5-minute opening bars (09:30..09:55 NY) for a session date.
    private static OhlcvBar[] BuildOpeningSixBars(
        DateOnly date,
        TimeZoneInfo ny,
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        decimal perBarVolume) =>
        Enumerable.Range(0, 6)
            .Select(slot => FiveMinuteBar(ToUtc(date, new TimeOnly(9, 30).AddMinutes(slot * 5), ny), open, high, low, close, perBarVolume))
            .ToArray();

    // Builds a single 5-minute OHLCV bar with optional KnownAtUtc receipt timestamp.
    private static OhlcvBar FiveMinuteBar(
        DateTimeOffset timestampUtc,
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        decimal volume,
        DateTimeOffset? knownAtUtc = null) => new(
        "ACME", timestampUtc, "5m", open, high, low, close, volume, KnownAtUtc: knownAtUtc);

    // Builds a single completed daily OHLCV bar anchored at midnight NY for the given session date.
    private static OhlcvBar DailyBar(
        DateOnly date,
        TimeZoneInfo ny,
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        decimal volume) => new(
        "ACME", ToUtc(date, new TimeOnly(0, 0), ny), "1d", open, high, low, close, volume);

    // Builds a minimal daily IndicatorSnapshot with explicit price and ATR for deterministic signal tests.
    private static IndicatorSnapshot Snapshot(DateTimeOffset timestampUtc, decimal close, decimal? atr) => new(
        "ACME",
        timestampUtc,
        "1d",
        close,
        300_000m,
        Vwap: null,
        Rsi: 50m,
        Atr: atr,
        Ema20: null,
        Ema50: null,
        Ema200: null,
        BollingerMiddle: null,
        BollingerUpper: null,
        BollingerLower: null,
        RelativeVolume: 1.0m,
        MacdLine: null,
        MacdSignal: null,
        MacdHistogram: null);

    // Resolves the New York timezone across Windows and Linux runtimes.
    private static TimeZoneInfo ResolveNewYork()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
    }

    // Converts a New York date and wall-clock time to UTC.
    private static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo ny)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, ny.GetUtcOffset(local)).ToUniversalTime();
    }
}
