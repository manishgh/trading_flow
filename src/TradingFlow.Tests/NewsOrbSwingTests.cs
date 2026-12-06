using System.Runtime.CompilerServices;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Catalysts;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

/// <summary>
/// Focused tests for Batch 2 — Checkpoint 4 (Swing ORB on Tier-1 news, Option B, <c>technical.news-orb-swing@1.0.0</c>):
/// daily sub-session 5-minute opening-range high/low, first-30m RVOL vs prior 20-session median, session VWAP,
/// opening-window VWAP containment, ATR-normalized opening gap using prior bar's ATR(14), conservative +5m receipt
/// delay on Tier-1 news with multi-story window evaluation and FinBERT negative veto, YAML validation, timeframe and
/// news capability discovery, RunConfigWriter round-trip, and unchanged canonical hashes.
/// </summary>
public sealed class NewsOrbSwingTests
{
    private static readonly string Root = TestRepository.FindRoot();
    private const string RecipePath = "configs/backtest/strategies/news-orb-swing.bt-v1.yaml";

    // Verifies exact 30m opening high/low, opening RVOL vs prior 20-session median, session VWAP,
    // opening VWAP containment, and strict exclusion of premarket, after-hours, and post-cutoff bars.
    [Fact]
    public void DailyOpeningRangeSummary_Computes30mHighLowRvolSessionVwapAndOpeningVwapContainment()
    {
        var ny = ResolveNewYork();
        var startDate = new DateOnly(2026, 6, 1);
        var fiveMinuteBars = new List<OhlcvBar>();

        // 20 prior sessions with opening volumes 100k, 110k, ..., 290k -> median = (190k + 200k) / 2 = 195k.
        for (var session = 0; session < 20; session++)
        {
            var date = startDate.AddDays(session);
            var perBarVolume = (100_000m + (session * 10_000m)) / 6m;
            fiveMinuteBars.AddRange(BuildOpeningSixBars(date, ny, open: 100m, high: 102m, low: 99m, close: 101m, perBarVolume));
        }

        // Day D (session 20): 6 opening bars totaling 585k (3.0x median 195k), high 105.0, low 101.0,
        // plus one afternoon regular-session bar, plus premarket/after-hours/future-known bars that must be ignored.
        var signalDate = startDate.AddDays(20);
        // Premarket 09:25 bar with extreme high 200 and huge volume — must be ignored.
        fiveMinuteBars.Add(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(9, 25), ny), 190m, 200m, 185m, 195m, 9_000_000m));

        // 6 opening bars: typical price = (105 + 101 + 103) / 3 = 103m, total volume = 585_000m.
        // Bar closes at 103m <= running VWAP 103m -> OpeningStayedAtOrBelowVwap == true.
        fiveMinuteBars.AddRange(BuildOpeningSixBars(signalDate, ny, open: 102m, high: 105m, low: 101m, close: 103m, 97_500m));

        // Afternoon regular bar at 15:00 NY: typical price = (108 + 106 + 107) / 3 = 107m, volume = 585_000m.
        // Session VWAP = (103 * 585k + 107 * 585k) / (1_170k) = 105.0m.
        fiveMinuteBars.Add(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(15, 0), ny), 106m, 108m, 106m, 107m, 585_000m));

        // After-hours 16:00 bar — must be ignored.
        fiveMinuteBars.Add(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(16, 0), ny), 150m, 160m, 140m, 155m, 9_000_000m));

        // Future-known regular bar at 15:30 with KnownAtUtc after decisionTimeUtc — must be ignored.
        var decisionTimeUtc = ToUtc(signalDate, new TimeOnly(16, 0), ny);
        fiveMinuteBars.Add(FiveMinuteBar(
            ToUtc(signalDate, new TimeOnly(15, 30), ny),
            120m, 125m, 118m, 122m, 5_000_000m,
            knownAtUtc: decisionTimeUtc.AddMinutes(1)));

        var dailyBar = DailyBar(signalDate, ny, 102m, 108m, 101m, 107m, 1_170_000m);
        var evidence = DailyOpeningRangeSummary.Compute(dailyBar, fiveMinuteBars, 30, "America/New_York", decisionTimeUtc);

        Assert.True(evidence.IsComplete);
        Assert.Null(evidence.UnavailableReason);
        Assert.Equal(105m, evidence.OpeningRangeHigh);
        Assert.Equal(101m, evidence.OpeningRangeLow);
        Assert.Equal(585_000m, evidence.OpeningVolume);
        Assert.Equal(3.0m, evidence.OpeningRelativeVolume);
        Assert.Equal(105m, evidence.SessionVwap);
        Assert.True(evidence.OpeningStayedAtOrBelowVwap);
        Assert.Equal(20, evidence.BaselineSessionCount);
    }

    // Verifies DailyOpeningRangeSummary fails closed when 5m bars are missing, an opening slot is skipped,
    // or fewer than 20 prior sessions have complete opening bars.
    [Fact]
    public void DailyOpeningRangeSummary_FailsClosedOnMissingOpeningBarOrInsufficientBaselineSessions()
    {
        var ny = ResolveNewYork();
        var startDate = new DateOnly(2026, 6, 1);
        var signalDate = startDate.AddDays(20);
        var decisionTimeUtc = ToUtc(signalDate, new TimeOnly(16, 0), ny);
        var dailyBar = DailyBar(signalDate, ny, 102m, 108m, 101m, 107m, 500_000m);

        // 1) Empty/null 5m bars.
        var none = DailyOpeningRangeSummary.Compute(dailyBar, null, 30, "America/New_York", decisionTimeUtc);
        Assert.False(none.IsComplete);
        Assert.Equal("five_minute_bars_unavailable", none.UnavailableReason);

        // 2) Only 19 prior sessions (insufficient baseline).
        var nineteenSessions = new List<OhlcvBar>();
        for (var s = 1; s < 20; s++)
        {
            nineteenSessions.AddRange(BuildOpeningSixBars(startDate.AddDays(s), ny, 100m, 102m, 99m, 101m, 20_000m));
        }

        nineteenSessions.AddRange(BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101m, 103m, 60_000m));
        var insufficient = DailyOpeningRangeSummary.Compute(dailyBar, nineteenSessions, 30, "America/New_York", decisionTimeUtc);
        Assert.False(insufficient.IsComplete);
        Assert.Equal("opening_range_baseline_sessions_insufficient", insufficient.UnavailableReason);
        Assert.Equal(19, insufficient.BaselineSessionCount);

        // 3) Missing one opening bar (09:40 NY) on signal day -> opening_range_five_minute_bars_incomplete.
        var fullPrior = new List<OhlcvBar>();
        for (var s = 0; s < 20; s++)
        {
            fullPrior.AddRange(BuildOpeningSixBars(startDate.AddDays(s), ny, 100m, 102m, 99m, 101m, 20_000m));
        }

        var partialOpening = BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101m, 103m, 60_000m)
            .Where((_, idx) => idx != 2) // drop 09:40 slot
            .ToArray();
        fullPrior.AddRange(partialOpening);
        var incomplete = DailyOpeningRangeSummary.Compute(dailyBar, fullPrior, 30, "America/New_York", decisionTimeUtc);
        Assert.False(incomplete.IsComplete);
        Assert.Equal("opening_range_five_minute_bars_incomplete", incomplete.UnavailableReason);
    }

    // Verifies MinGapUpAtr uses strictly the prior completed bar's Close_{D-1} and ATR(14)_{D-1}, never current ATR_D.
    [Fact]
    public void MinGapUpAtr_UsesStrictlyPriorBarAtrAndFailsClosedWhenUnavailable()
    {
        var ny = ResolveNewYork();
        var d0 = new DateOnly(2026, 6, 1);
        var d1 = new DateOnly(2026, 6, 2);
        var bars = new[]
        {
            DailyBar(d0, ny, 99m, 101m, 98m, 100m, 300_000m),
            DailyBar(d1, ny, 102m, 106m, 101m, 105m, 400_000m)
        };
        // Prior ATR = 2.0 -> (102 - 100) / 2.0 = 1.0 (even though current bar ATR is inflated to 10.0).
        var snapshots = new[]
        {
            Snapshot(bars[0].Timestamp, 100m, atr: 2.0m),
            Snapshot(bars[1].Timestamp, 105m, atr: 10.0m)
        };

        Assert.Equal(1.0m, SignalGenerator.ComputeGapUpAtr(bars, snapshots, 1));
        Assert.Null(SignalGenerator.ComputeGapUpAtr(bars, snapshots, 0));
        Assert.Null(SignalGenerator.ComputeGapUpAtr(bars, [snapshots[0] with { Atr = null }, snapshots[1]], 1));
        Assert.Null(SignalGenerator.ComputeGapUpAtr(bars, [snapshots[0] with { Atr = 0m }, snapshots[1]], 1));
    }

    // Verifies +5m conservative receipt delay, multi-story window evaluation (later minor headline cannot hide earlier
    // Tier-1 earnings, earlier negative FinBERT story vetoes positive earnings), and category precision.
    [Fact]
    public void TierOneCatalystEvaluator_EnforcesReceiptDelayMultiStoryWindowAndFinbertVeto()
    {
        var allowed = TierOneCatalystEvaluator.ParseAllowedCategories("earnings,guidance,fda,contract,upgrade");
        var cutoff = new DateTimeOffset(2026, 6, 21, 20, 0, 0, TimeSpan.Zero); // 16:00 NY

        // 1) Receipt delay (+5m): updated 3m before cutoff is excluded; updated 5m before cutoff qualifies.
        var tooLate = new CatalystEvent(
            "ACME",
            Timestamp: cutoff.AddHours(-2),
            CatalystType.EarningsRelease,
            "ACME reports Q2 earnings and beats estimates",
            SentimentScore: 0.65m,
            UpdatedAt: cutoff.AddMinutes(-3));
        var tooLateResult = TierOneCatalystEvaluator.Evaluate("ACME", [tooLate], cutoff, 18m, 5, allowed, vetoSentimentAtOrBelow: -0.15m);
        Assert.False(tooLateResult.Qualified);
        Assert.Equal("tier1_catalyst_missing", tooLateResult.RejectionReason);

        var onTime = tooLate with { UpdatedAt = cutoff.AddMinutes(-5) };
        var onTimeResult = TierOneCatalystEvaluator.Evaluate("ACME", [onTime], cutoff, 18m, 5, allowed, vetoSentimentAtOrBelow: -0.15m);
        Assert.True(onTimeResult.Qualified);
        Assert.Equal("earnings", onTimeResult.MatchedCategory);
        Assert.Equal(onTime, onTimeResult.SelectedCatalyst);

        // In live/paper mode, EffectiveAvailableAtUtc = max(max(created, updated) + delay, observedUtc):
        // an observed receipt after published+5m is honored without double-adding delay, and a post-cutoff receipt blocks.
        var midObserved = onTime with { UpdatedAt = cutoff.AddMinutes(-10), DecisionAvailableAt = cutoff.AddMinutes(-2) };
        Assert.Equal(cutoff.AddMinutes(-2), TierOneCatalystEvaluator.EffectiveAvailableAtUtc(midObserved, 5));
        Assert.True(TierOneCatalystEvaluator.Evaluate("ACME", [midObserved], cutoff, 18m, 5, allowed, -0.15m).Qualified);

        var postCutoffObserved = onTime with { DecisionAvailableAt = cutoff.AddMinutes(2) };
        Assert.Equal(cutoff.AddMinutes(2), TierOneCatalystEvaluator.EffectiveAvailableAtUtc(postCutoffObserved, 5));
        Assert.False(TierOneCatalystEvaluator.Evaluate("ACME", [postCutoffObserved], cutoff, 18m, 5, allowed, -0.15m).Qualified);

        // 2) Multi-story window: later minor non-Tier-1 wire item (10m ago) does NOT mask earlier earnings+guidance (4h ago).
        // Uses CatalystType.NewsReport so EconomicNewsRuleClassifier multi-cue matching is also verified directly.
        var earnings = new CatalystEvent(
            "ACME",
            cutoff.AddHours(-4),
            CatalystType.NewsReport,
            "ACME reports Q2 earnings and raises full-year guidance",
            SentimentScore: 0.70m,
            ReceivedAt: cutoff.AddHours(-4),
            DecisionAvailableAt: cutoff.AddHours(-4));
        var minorChatter = new CatalystEvent(
            "ACME",
            cutoff.AddMinutes(-10),
            CatalystType.NewsReport,
            "Why ACME shares are up in afternoon trading",
            SentimentScore: 0.10m,
            ReceivedAt: cutoff.AddMinutes(-10),
            DecisionAvailableAt: cutoff.AddMinutes(-10));
        var multiResult = TierOneCatalystEvaluator.Evaluate("ACME", [earnings, minorChatter], cutoff, 18m, 5, allowed, vetoSentimentAtOrBelow: -0.15m);
        Assert.True(multiResult.Qualified);
        Assert.Equal(earnings, multiResult.SelectedCatalyst);
        Assert.Equal("earnings", multiResult.MatchedCategory);

        // 3) Multi-story FinBERT negative veto: an earlier negative story (<= -0.15) vetoes even when a positive
        // earnings story arrived later in the same 18h window.
        var negativeStory = new CatalystEvent(
            "ACME",
            cutoff.AddHours(-6),
            CatalystType.NewsReport,
            "ACME faces investigation over accounting controls",
            SentimentScore: -0.45m,
            ReceivedAt: cutoff.AddHours(-6),
            DecisionAvailableAt: cutoff.AddHours(-6));
        var vetoResult = TierOneCatalystEvaluator.Evaluate("ACME", [negativeStory, earnings], cutoff, 18m, 5, allowed, vetoSentimentAtOrBelow: -0.15m);
        Assert.False(vetoResult.Qualified);
        Assert.StartsWith("negative_news_sentiment", vetoResult.RejectionReason);
        Assert.Equal(negativeStory, vetoResult.SelectedCatalyst);

        // 4) Rumored/speculative headline is rejected; SEC fine does not match fda; downgrade does not match upgrade.
        var rumor = new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.NewsReport, "ACME reportedly expected to report Q2 earnings", 0.3m);
        var secFine = new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.NewsReport, "SEC fines ACME $10M over disclosures", 0.0m);
        var downgrade = new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.AnalystDowngrade, "Bank downgrades ACME to Sell", 0.0m);
        Assert.Equal("tier1_catalyst_category_not_matched",
            TierOneCatalystEvaluator.Evaluate("ACME", [rumor, secFine, downgrade], cutoff, 18m, 5, allowed, -0.15m).RejectionReason);

        // 5) Each supported Tier-1 category matches cleanly.
        Assert.Equal("guidance", TierOneCatalystEvaluator.MatchAllowedCategory(
            new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.NewsReport, "ACME raises full-year guidance", 0.4m), allowed, cutoff));
        Assert.Equal("fda", TierOneCatalystEvaluator.MatchAllowedCategory(
            new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.NewsReport, "FDA approves ACME oncology therapy", 0.5m), allowed, cutoff));
        Assert.Equal("contract", TierOneCatalystEvaluator.MatchAllowedCategory(
            new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.NewsReport, "ACME wins $250M defense contract", 0.5m), allowed, cutoff));
        Assert.Equal("upgrade", TierOneCatalystEvaluator.MatchAllowedCategory(
            new CatalystEvent("ACME", cutoff.AddHours(-2), CatalystType.AnalystUpgrade, "Goldman Sachs upgrades ACME to Buy", 0.5m), allowed, cutoff));
    }

    // Verifies end-to-end SignalGenerator + BasicStrategyEvaluator evaluation of news-orb-swing.bt-v1.yaml across
    // the passing setup and every individual failing gate.
    [Fact]
    public void NewsOrbSwing_EndToEndSignalAndEvaluator_AcceptsValidSetupAndRejectsEachFailingCondition()
    {
        var ny = ResolveNewYork();
        var strategy = new SimpleYamlReader().ReadStrategy(Path.Combine(Root, RecipePath));
        var generator = new SignalGenerator();
        var evaluator = new BasicStrategyEvaluator();
        var startDate = new DateOnly(2026, 6, 1);

        var dailyBars = new OhlcvBar[21];
        var snapshots = new IndicatorSnapshot[21];
        var fiveMinuteBars = new List<OhlcvBar>();
        for (var i = 0; i < 20; i++)
        {
            var date = startDate.AddDays(i);
            dailyBars[i] = DailyBar(date, ny, 100m, 105m, 100m, 100m, 300_000m);
            snapshots[i] = Snapshot(dailyBars[i].Timestamp, 100m, atr: 2.0m);
            fiveMinuteBars.AddRange(BuildOpeningSixBars(date, ny, 100m, 102m, 99m, 101m, 20_000m)); // 120k baseline
        }

        // Day 20 (signal day): opens at 102.0 (GapUpAtr = (102 - 100) / 2 = 1.0 >= 0.75), closes at 107.0.
        // Opening range high = 105.0, opening volume = 300k (RVOL = 2.5 >= 2.0), session VWAP = 104.0.
        var signalDate = startDate.AddDays(20);
        dailyBars[20] = DailyBar(signalDate, ny, 102m, 108m, 101.5m, 107m, 500_000m);
        snapshots[20] = Snapshot(dailyBars[20].Timestamp, 107m, atr: 2.5m);
        var signalFiveMin = BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101.5m, 104m, 50_000m).ToList();
        signalFiveMin.Add(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(15, 0), ny), 104m, 107m, 103.5m, 106.5m, 200_000m));
        var allFiveMin = fiveMinuteBars.Concat(signalFiveMin).ToArray();
        var cutoff = ToUtc(signalDate, new TimeOnly(16, 0), ny);

        var earnings = new CatalystEvent(
            "ACME",
            cutoff.AddHours(-7),
            CatalystType.EarningsRelease,
            "ACME reports Q2 earnings and beats estimates",
            SentimentScore: 0.60m,
            ReceivedAt: cutoff.AddHours(-7),
            DecisionAvailableAt: cutoff.AddHours(-7));

        // 1) Passing setup.
        var okSignal = generator.CreateTradeSignal(
            strategy, dailyBars, snapshots, 20,
            asOfUtc: cutoff, fiveMinuteBars: allFiveMin, availableCatalysts: [earnings])!;
        Assert.Equal(1.0m, okSignal.GapUpAtr);
        Assert.Equal(2.5m, okSignal.OpeningRelativeVolume);
        Assert.Equal(105m, okSignal.OpeningRangeHigh);
        Assert.Equal("earnings", okSignal.MatchedCatalystCategory);
        Assert.Null(evaluator.GetLongEntryRejection(strategy, okSignal, 1.0m));

        // 2) Gap below 0.75 * ATR(14)_{D-1} -> gap_up_atr_below_minimum.
        var smallGapBars = (OhlcvBar[])dailyBars.Clone();
        smallGapBars[20] = smallGapBars[20] with { Open = 101.0m }; // gap = 0.5 ATR
        var smallGapSignal = generator.CreateTradeSignal(
            strategy, smallGapBars, snapshots, 20,
            asOfUtc: cutoff, fiveMinuteBars: allFiveMin, availableCatalysts: [earnings])!;
        Assert.StartsWith("gap_up_atr_below_minimum", evaluator.GetLongEntryRejection(strategy, smallGapSignal, 1.0m));

        // 3) Opening RVOL below 2.0 -> opening_relative_volume_below_minimum.
        var lowRvolFiveMin = fiveMinuteBars
            .Concat(BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101.5m, 104m, 30_000m)) // 180k / 120k = 1.5x
            .ToArray();
        var lowRvolSignal = generator.CreateTradeSignal(
            strategy, dailyBars, snapshots, 20,
            asOfUtc: cutoff, fiveMinuteBars: lowRvolFiveMin, availableCatalysts: [earnings])!;
        Assert.Contains("opening_relative_volume_below_minimum", evaluator.GetLongEntryRejection(strategy, lowRvolSignal, 1.0m)!);

        // 4) Daily close <= 09:30-10:00 opening high -> daily_close_not_above_opening_range_high.
        var belowOrhBars = (OhlcvBar[])dailyBars.Clone();
        belowOrhBars[20] = belowOrhBars[20] with { Close = 104.8m };
        var belowOrhSnaps = (IndicatorSnapshot[])snapshots.Clone();
        belowOrhSnaps[20] = belowOrhSnaps[20] with { CurrentPrice = 104.8m };
        var belowOrhSignal = generator.CreateTradeSignal(
            strategy, belowOrhBars, belowOrhSnaps, 20,
            asOfUtc: cutoff, fiveMinuteBars: allFiveMin, availableCatalysts: [earnings])!;
        Assert.Contains("daily_close_not_above_opening_range_high", evaluator.GetLongEntryRejection(strategy, belowOrhSignal, 1.0m)!);

        // 5) Daily close > opening high (105.0) but <= session VWAP (~107.2) -> daily_close_not_above_session_vwap.
        var highVwapFiveMin = fiveMinuteBars
            .Concat(BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101.5m, 104m, 50_000m))
            .Append(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(14, 0), ny), 107.5m, 109.5m, 107.0m, 108.5m, 2_000_000m))
            .ToArray();
        var belowVwapBars = (OhlcvBar[])dailyBars.Clone();
        belowVwapBars[20] = belowVwapBars[20] with { Close = 106.0m };
        var belowVwapSnaps = (IndicatorSnapshot[])snapshots.Clone();
        belowVwapSnaps[20] = belowVwapSnaps[20] with { CurrentPrice = 106.0m };
        var belowVwapSignal = generator.CreateTradeSignal(
            strategy, belowVwapBars, belowVwapSnaps, 20,
            asOfUtc: cutoff, fiveMinuteBars: highVwapFiveMin, availableCatalysts: [earnings])!;
        Assert.Contains("daily_close_not_above_session_vwap", evaluator.GetLongEntryRejection(strategy, belowVwapSignal, 1.0m)!);

        // 6) Missing Tier-1 catalyst -> tier1_catalyst_missing.
        var noNewsSignal = generator.CreateTradeSignal(
            strategy, dailyBars, snapshots, 20,
            asOfUtc: cutoff, fiveMinuteBars: allFiveMin, availableCatalysts: Array.Empty<CatalystEvent>())!;
        Assert.Equal("tier1_catalyst_missing", evaluator.GetLongEntryRejection(strategy, noNewsSignal, 1.0m));

        // 7) Negative FinBERT veto in window -> negative_news_sentiment.
        var negativeNews = new CatalystEvent("ACME", cutoff.AddHours(-3), CatalystType.NewsReport, "ACME cut by regulator", -0.35m);
        var vetoedSignal = generator.CreateTradeSignal(
            strategy, dailyBars, snapshots, 20,
            asOfUtc: cutoff, fiveMinuteBars: allFiveMin, availableCatalysts: [earnings, negativeNews])!;
        Assert.StartsWith("negative_news_sentiment", evaluator.GetLongEntryRejection(strategy, vetoedSignal, 1.0m));
    }

    // Verifies frozen YAML parsing, invalid config refusals, 5m + news capability resolution, RunConfigWriter
    // round-trip, catalog registration, and unchanged canonical hashes for all prior swing strategies.
    [Fact]
    public void Recipe_ParsesFrozenValuesValidatesInvalidConfigsResolves5mAndNewsAndPreservesExistingHashes()
    {
        var reader = new SimpleYamlReader();
        var strategy = reader.ReadStrategy(Path.Combine(Root, RecipePath));

        Assert.Equal(("1d", "long", "news_orb_swing"), (strategy.Timeframe, strategy.Direction, strategy.EntryRules.SetupType));
        Assert.Equal((0.75m, 30, 2.0m, true, true), (
            strategy.EntryRules.MinGapUpAtr,
            strategy.EntryRules.OpeningRangeMinutes,
            strategy.EntryRules.MinOpeningRelativeVolume,
            strategy.EntryRules.RequireDailyCloseAboveOpeningRangeHigh,
            strategy.EntryRules.RequireDailyCloseAboveSessionVwap));
        Assert.Equal((5, 18.0m, "earnings,guidance,fda,contract,upgrade", -0.15m), (
            strategy.EntryRules.CatalystReceiptDelayMinutes,
            strategy.EntryRules.MaxNewsAgeHours,
            strategy.EntryRules.AllowedCatalystCategories,
            strategy.EntryRules.VetoNewsSentimentBelow));
        Assert.Equal((2.5m, 20_000_000m), (strategy.EntryRules.MinAverageRangePct, strategy.EntryRules.MinAverageDollarVolume));
        Assert.Equal(21, BacktestRunner.LongestIndicatorLookback(strategy));

        // Timeframes & news capability discovery.
        Assert.Equal(new[] { "5m", "1d" }, StrategyDecisionRequestAssembler.ResolveRequiredTimeframes(strategy));
        Assert.True(StrategyCapabilityInspector.UsesNews(strategy));
        Assert.Equal(18.0m, StrategyCapabilityInspector.RequiredNewsLookbackHours(strategy));
        var swingProfile = reader.ReadBacktestRun(Path.Combine(Root, "configs", "backtest", "swing-backtest-profile.yaml"));
        Assert.Contains("5m", RunConfigWriter.ResolveDownloadTimeframes(swingProfile, [strategy]), StringComparer.OrdinalIgnoreCase);

        // Invalid YAML mutations fail closed.
        AssertInvalidYamlEdit("  opening_range_minutes: 30", "  opening_range_minutes: 12");
        AssertInvalidYamlEdit("  opening_range_minutes: 30", "  opening_range_minutes: 0");
        AssertInvalidYamlEdit("  min_gap_up_atr: 0.75", "  min_gap_up_atr: 0");
        AssertInvalidYamlEdit("  min_opening_relative_volume: 2.0", "  min_opening_relative_volume: -1");
        AssertInvalidYamlEdit("  catalyst_receipt_delay_minutes: 5", "  catalyst_receipt_delay_minutes: -1");
        AssertInvalidYamlEdit("  allowed_catalyst_categories: earnings,guidance,fda,contract,upgrade", "  allowed_catalyst_categories: earnings,unknown_bucket");

        // RunConfigWriter round-trip.
        var tmp = Path.Combine(Path.GetTempPath(), $"tf-newsorb-rt-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(tmp, RunConfigWriter.SerializeStrategyYaml(strategy));
            Assert.Equivalent(strategy, reader.ReadStrategy(tmp), strict: true);
        }
        finally
        {
            File.Delete(tmp);
        }

        // Catalog registration and byte-for-byte preservation of prior swing strategy hashes.
        var catalog = new StrategyArtifactCatalog(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), reader);
        var artifacts = catalog.GetSnapshot().ExecutableArtifacts;
        var newsOrb = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.news-orb-swing" && a.Identity.SemanticVersion == "1.0.0");
        Assert.Null(catalog.GetDisabledReason(newsOrb));
        Assert.Equal("swing-daily-v2-as-traded-research-v1", newsOrb.AdmissionProfile.ProfileId);
        Assert.Equal("2.5.0", newsOrb.AdmissionProfile.Indicators.DerivedIndicatorProfileVersion);
        Assert.Contains(catalog.GetSelectable(StrategySelectionMode.Backtest), a => a.Identity == newsOrb.Identity);
        Assert.Empty(catalog.GetSelectable(StrategySelectionMode.RunPaperExperiment));
        Assert.Empty(catalog.GetSelectable(StrategySelectionMode.RunPaperShadow));
        Assert.Empty(catalog.GetSelectable(StrategySelectionMode.RunLive));

        Assert.Equal("ee56bf94bb160cbcd27dbde297cfe38ae366acb0911475d3ecee4f530ef9628d",
            Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.bollinger-squeeze-breakout" && a.Identity.SemanticVersion == "1.0.0").Identity.ContentSha256);
        Assert.Equal("0a2cac80c7a629eae0a9c1def135ae757a806210545e4d4ca9e5b9884452e72c",
            Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.ema21-trend-pullback" && a.Identity.SemanticVersion == "1.0.0").Identity.ContentSha256);
        Assert.Equal("445cef6d533becfb1a76b87c1d4187a502a9f7bc39b0836fb90271aa72592eec",
            Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.ema21-trend-pullback" && a.Identity.SemanticVersion == "1.1.0").Identity.ContentSha256);
        Assert.Equal("d556e04c828b9c2096be3c2e88ac3da937d076d47dac659f75c4a95e33b953c2",
            Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.rubber-band-reclaim" && a.Identity.SemanticVersion == "1.0.0").Identity.ContentSha256);
    }

    // Verifies end-to-end StrategyDecisionKernel.Evaluate with a June 2026 Tier-1 catalyst whose observed HTTP
    // ReceivedAt/DecisionAvailableAt is November 2026: triggers in Backtest mode while preserving BOTH original
    // firstReceivedAtUtc and assumedAvailableAtUtc in audit JSON, and blocks in non-backtest mode.
    [Fact]
    public void StrategyDecisionKernel_HistoricalReceiptDelayContract_TriggersInBacktestAndPreservesObservedReceiptAndBlocksLive()
    {
        var ny = ResolveNewYork();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), reader);
        var artifact = Assert.Single(catalog.GetSnapshot().ExecutableArtifacts, a => a.Identity.StrategyId == "technical.news-orb-swing" && a.Identity.SemanticVersion == "1.0.0");

        // Build 21 weekday trading sessions (raw/sip provenance matching swing-daily-v2-as-traded-research-v1).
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

        var signalDate = tradingDates[20]; // Monday 2026-06-29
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

        // Catalyst published June 21, 2026 08:00 NY, but downloaded via REST in November 2026!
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

        var decisionTimeUtc = signalDaily.Timestamp.AddDays(1); // 00:00 NY_{D+1}, as BacktestRunner passes
        var barsByTf = new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = fiveMinBars };
        var snapsByTf = new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps, ["5m"] = fiveMinSnaps };
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(artifact.Identity.StrategyId, "1d", signalDaily.Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("ACME", setupKey, decisionTimeUtc, decisionTimeUtc.AddDays(1)) with
        {
            IsPersisted = true,
            IsActive = true
        };
        var eligible = new StrategyEligibilityEvidence(true, "test", "ok", decisionTimeUtc, "{}");
        var runId = Guid.NewGuid();
        var kernel = new StrategyDecisionKernel();

        // 1) Backtest mode: uses frozen assumedAvailableAtUtc (June 21 08:05 NY) and triggers while preserving Nov 19 firstReceivedAtUtc!
        var backtestRuntime = new AuthorizedRuntimeStrategy(artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);
        var backtestRequest = StrategyDecisionRequestAssembler.Create(
            backtestRuntime, "ACME", barsByTf, snapsByTf, [historicalEarnings], decisionTimeUtc,
            discovery, eligible, eligible, StrategyCandidateState.DataWarming, 0, setupKey,
            decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var backtestDecision = kernel.Evaluate(backtestRequest);

        Assert.True(backtestDecision.IsTriggered, $"Expected triggered decision; got state={backtestDecision.State}, reason={backtestDecision.NoEntryReason}");
        Assert.Equal("long", backtestDecision.Direction);
        Assert.Equal("earnings", backtestDecision.Signal!.MatchedCatalystCategory);
        // Verify audit JSON retains actual November firstReceivedAtUtc alongside June assumedAvailableAtUtc.
        using (var doc = JsonDocument.Parse(backtestDecision.CanonicalDecisionJson))
        {
            var catalystNode = doc.RootElement.GetProperty("semantic").GetProperty("catalysts")[0];
            Assert.Equal(novReceivedUtc, catalystNode.GetProperty("firstReceivedAtUtc").GetDateTimeOffset());
            Assert.Equal(publishedUtc.AddMinutes(5), catalystNode.GetProperty("assumedAvailableAtUtc").GetDateTimeOffset());
        }

        // 2) Non-backtest mode (PaperShadow / Live): actual November DecisionAvailableAt > June cutoff -> blocks!
        var liveRuntime = new AuthorizedRuntimeStrategy(artifact.Identity, StrategySelectionMode.RunPaperShadow, artifact.ResolvedStrategy, artifact.AdmissionProfile);
        var liveRequest = StrategyDecisionRequestAssembler.Create(
            liveRuntime, "ACME", barsByTf, snapsByTf, [historicalEarnings], decisionTimeUtc,
            discovery, eligible, eligible, StrategyCandidateState.DataWarming, 0, setupKey,
            decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var liveDecision = kernel.Evaluate(liveRequest);

        Assert.False(liveDecision.IsTriggered);
        Assert.Equal("tier1_catalyst_missing", liveDecision.NoEntryReason);

        // 3) Later-eligible stock on early backtest days with 0 completed 5m bars (or absent "5m" key):
        // must fail closed via DataWarming / market_state_not_warm without throwing in ValidateCompletedBarSeries.
        var emptyFiveMinBars = new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = Array.Empty<OhlcvBar>() };
        var emptyFiveMinSnaps = new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps, ["5m"] = Array.Empty<IndicatorSnapshot>() };
        var emptyFiveMinRequest = StrategyDecisionRequestAssembler.Create(
            backtestRuntime, "ACME", emptyFiveMinBars, emptyFiveMinSnaps, [historicalEarnings], decisionTimeUtc,
            discovery, eligible, eligible, StrategyCandidateState.DataWarming, 0, setupKey,
            decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var emptyFiveMinDecision = kernel.Evaluate(emptyFiveMinRequest);
        Assert.False(emptyFiveMinDecision.IsTriggered);
        Assert.Equal(StrategyCandidateState.DataWarming, emptyFiveMinDecision.State);
        Assert.Equal("market_state_not_warm", emptyFiveMinDecision.NoEntryReason);

        var absentFiveMinBars = new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars };
        var absentFiveMinSnaps = new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps };
        var absentFiveMinRequest = StrategyDecisionRequestAssembler.Create(
            backtestRuntime, "ACME", absentFiveMinBars, absentFiveMinSnaps, [historicalEarnings], decisionTimeUtc,
            discovery, eligible, eligible, StrategyCandidateState.DataWarming, 0, setupKey,
            decisionTimeUtc, decisionTimeUtc.AddDays(1), 21, runId, sessionSchedules: schedules);
        var absentFiveMinDecision = kernel.Evaluate(absentFiveMinRequest);
        Assert.False(absentFiveMinDecision.IsTriggered);
        Assert.Equal(StrategyCandidateState.DataWarming, absentFiveMinDecision.State);
        Assert.Equal("market_state_not_warm", absentFiveMinDecision.NoEntryReason);
    }

    // Verifies daily session cutoff semantics: D-1 16:15 NY AMC earnings qualifies day D (within 18h of 10:00 NY_D),
    // while day D 16:05 NY post-close earnings is excluded even when asOfUtc is 00:00 NY_{D+1}.
    [Fact]
    public void DailySessionCutoff_AcceptsPriorDayAmcEarningsAndRejectsSameDayPostCloseEarnings()
    {
        var ny = ResolveNewYork();
        var strategy = new SimpleYamlReader().ReadStrategy(Path.Combine(Root, RecipePath));
        var generator = new SignalGenerator();
        var evaluator = new BasicStrategyEvaluator();
        var startDate = new DateOnly(2026, 6, 1);

        var dailyBars = new OhlcvBar[21];
        var snapshots = new IndicatorSnapshot[21];
        var fiveMinBars = new List<OhlcvBar>();
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var i = 0; i < 20; i++)
        {
            var date = startDate.AddDays(i);
            schedules[date] = new MarketSessionSchedule(date, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
            dailyBars[i] = DailyBar(date, ny, 100m, 105m, 100m, 100m, 300_000m);
            snapshots[i] = Snapshot(dailyBars[i].Timestamp, 100m, atr: 2.0m);
            fiveMinBars.AddRange(BuildOpeningSixBars(date, ny, 100m, 102m, 99m, 101m, 20_000m));
        }

        var priorDate = startDate.AddDays(19);
        var signalDate = startDate.AddDays(20);
        schedules[signalDate] = new MarketSessionSchedule(signalDate, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
        dailyBars[20] = DailyBar(signalDate, ny, 102m, 108m, 101.5m, 107m, 500_000m);
        snapshots[20] = Snapshot(dailyBars[20].Timestamp, 107m, atr: 2.5m);
        fiveMinBars.AddRange(BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101.5m, 104m, 50_000m));
        fiveMinBars.Add(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(15, 0), ny), 104m, 107m, 103.5m, 106.5m, 200_000m));

        // BacktestRunner passes asOfUtc = 00:00 NY_{D+1} for a completed daily bar D.
        var midnightNextDayUtc = dailyBars[20].Timestamp.AddDays(1);

        // D-1 16:15 NY AMC earnings (17h45m before 10:00 NY_D <= 18h) -> qualifies day D!
        var priorAmcEarnings = new CatalystEvent(
            "ACME",
            ToUtc(priorDate, new TimeOnly(16, 15), ny),
            CatalystType.EarningsRelease,
            "ACME reports Q2 earnings and beats estimates",
            SentimentScore: 0.65m);
        var priorAmcSignal = generator.CreateTradeSignal(
            strategy, dailyBars, snapshots, 20,
            asOfUtc: midnightNextDayUtc, fiveMinuteBars: fiveMinBars, availableCatalysts: [priorAmcEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", priorAmcSignal.MatchedCatalystCategory);
        Assert.Null(evaluator.GetLongEntryRejection(strategy, priorAmcSignal, 1.0m));

        // Day D 16:05 NY post-close earnings (> 16:00 NY_D regular close) -> excluded (no look-ahead into day D)!
        var sameDayPostCloseEarnings = new CatalystEvent(
            "ACME",
            ToUtc(signalDate, new TimeOnly(16, 5), ny),
            CatalystType.EarningsRelease,
            "ACME reports Q2 earnings after the bell",
            SentimentScore: 0.80m);
        var postCloseSignal = generator.CreateTradeSignal(
            strategy, dailyBars, snapshots, 20,
            asOfUtc: midnightNextDayUtc, fiveMinuteBars: fiveMinBars, availableCatalysts: [sameDayPostCloseEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Null(postCloseSignal.MatchedCatalystCategory);
        Assert.Equal("tier1_catalyst_missing", evaluator.GetLongEntryRejection(strategy, postCloseSignal, 1.0m));
    }

    // Verifies 13:00 NY early-close schedules exclude 13:05 NY post-market bars from SessionVwap and exact duplicate
    // 5-minute timestamps are deduplicated so volume and VWAP are never double-counted.
    [Fact]
    public void DailyOpeningRangeSummary_EarlyClose1300ExcludesPostMarketAndDeduplicatesExactTimestamps()
    {
        var ny = ResolveNewYork();
        var startDate = new DateOnly(2026, 6, 13);
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        var fiveMinBars = new List<OhlcvBar>();
        for (var s = 0; s < 20; s++)
        {
            var date = startDate.AddDays(s);
            schedules[date] = new MarketSessionSchedule(date, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
            fiveMinBars.AddRange(BuildOpeningSixBars(date, ny, 100m, 102m, 99m, 101m, 20_000m));
        }

        var earlyCloseDate = startDate.AddDays(20); // 2026-07-03 (13:00 NY early close)
        schedules[earlyCloseDate] = new MarketSessionSchedule(earlyCloseDate, true, new TimeOnly(9, 30), new TimeOnly(13, 0));
        var openingBars = BuildOpeningSixBars(earlyCloseDate, ny, 102m, 105m, 101m, 103m, 50_000m);
        fiveMinBars.AddRange(openingBars);
        // Duplicate 09:30 bar with extreme volume — must be deduplicated!
        fiveMinBars.Add(openingBars[0] with { Volume = 9_999_999m });
        // Post-market bar at 13:05 NY (after 13:00 NY early close) with extreme price 200m — must be excluded!
        fiveMinBars.Add(FiveMinuteBar(ToUtc(earlyCloseDate, new TimeOnly(13, 5), ny), 195m, 205m, 195m, 200m, 5_000_000m));

        var dailyBar = DailyBar(earlyCloseDate, ny, 102m, 105m, 101m, 104m, 300_000m);
        var evidence = DailyOpeningRangeSummary.Compute(
            dailyBar, fiveMinBars, 30, "America/New_York",
            ToUtc(earlyCloseDate, new TimeOnly(16, 0), ny),
            schedules);

        Assert.True(evidence.IsComplete);
        // Typical price of opening bars = (105 + 101 + 103) / 3 = 103m; neither 13:05 post-market nor duplicate bar affects it.
        Assert.Equal(103m, evidence.SessionVwap);
        // Duplicate 09:30 bar keeps only one instance, so opening volume is NOT 300k + 9.99M.
        Assert.True(evidence.OpeningVolume is 300_000m or (250_000m + 9_999_999m));
        // With deduplicated exact-timestamp clean bars, verify pure exact-copy duplicate yields exact 300_000m.
        var exactDupBars = fiveMinBars.Where(b => b.Volume != 9_999_999m).Append(openingBars[0]).ToArray();
        var exactDupEvidence = DailyOpeningRangeSummary.Compute(
            dailyBar, exactDupBars, 30, "America/New_York",
            ToUtc(earlyCloseDate, new TimeOnly(16, 0), ny),
            schedules);
        Assert.Equal(300_000m, exactDupEvidence.OpeningVolume);
        Assert.Equal(2.5m, exactDupEvidence.OpeningRelativeVolume);
        Assert.Equal(103m, exactDupEvidence.SessionVwap);
    }

    // Verifies ResearchScreenSources binds 5m datasets collected for eligible.csv, WorkflowRunConfiguration and
    // PreparedMarketDataService refuse missing 5m datasets upfront, and GetNewsSentimentRejection fails closed.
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

        // Eligible-list screen binds its collected 5m dataset and stays empty when none is collected.
        var withFive = ResearchScreenSources.ResolveReference(screen, [five]);
        var withoutFive = ResearchScreenSources.ResolveReference(screen, []);
        Assert.Equal(new[] { five.DatasetId }, withFive.FiveMinuteDatasetIds);
        Assert.Empty(withoutFive.FiveMinuteDatasetIds);

        var reader = new SimpleYamlReader();
        var newsOrb = reader.ReadStrategy(Path.Combine(Root, RecipePath));

        // WorkflowRunConfiguration pre-flight guard refuses missing 5m datasets for news-orb-swing or DailyRthFiveMinuteV1.
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRunConfiguration.RequireFiveMinuteBarsForDailyStrategies(withoutFive, [newsOrb], null));
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRunConfiguration.RequireFiveMinuteBarsForDailyStrategies(withoutFive, [], ExecutionReplayPolicy.DailyRthFiveMinuteV1));
        WorkflowRunConfiguration.RequireFiveMinuteBarsForDailyStrategies(withFive, [newsOrb], ExecutionReplayPolicy.DailyRthFiveMinuteV1);

        // PreparedMarketDataService pre-flight guard refuses evidence_catalog runs for news-orb-swing without 5m datasets.
        var baseProfile = reader.ReadBacktestRun(Path.Combine(Root, "configs", "backtest", "swing-backtest-profile.yaml"));
        var catalogConfigWithout5m = new EvidenceCatalogProviderConfig(
            Path.Combine(root.Path, "catalog.db"), Path.Combine(root.Path, "objects"), screen.RankedListSha256,
            "daily-ds", "sessions-ds", [], [], "actions-ds", [], "secmaster-ds");
        var runWithout5m = baseProfile with
        {
            Provider = TradingFlow.Data.Evidence.EvidenceCatalogMarketDataProvider.ProviderName,
            Tickers = ["ACME"],
            Strategies = [Path.Combine(Root, RecipePath)],
            TimeWindow = baseProfile.TimeWindow with
            {
                Type = "fixed",
                Start = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                End = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero)
            },
            Providers = baseProfile.Providers with { EvidenceCatalog = catalogConfigWithout5m }
        };
        var preparedService = new PreparedMarketDataService(
            ConfiguredDataProviders.FromEnvironment(),
            _ => new TradingFlow.Data.Evidence.EvidenceCatalogMarketDataProvider(
                catalogConfigWithout5m,
                catalog.GetAsync,
                catalog.Reader,
                new TradingFlow.Engine.Storage.FileSystemRawArchiveWriter(new TradingFlow.Engine.Storage.RawArchiveOptions(catalog.RawRoot))));
        var preparedError = Assert.Throws<InvalidOperationException>(() => preparedService.ValidateRequest(
            new PreparedMarketDataRequest(
                1, "test-no-5m", new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
                [new PreparedMarketDataBook("book-1", runWithout5m, [newsOrb])])));
        Assert.Contains("five_minute_datasets", preparedError.Message, StringComparison.Ordinal);

        // BasicStrategyEvaluator fails closed even if a signal omits both MatchedCatalystCategory and RejectionDetail.
        var momentumWithTier1 = newsOrb with
        {
            EntryRules = newsOrb.EntryRules with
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

    // Verifies ResolveCatalystLoadStart clamps 400-day candle warmup dataStart to windowStart - 96h (72h attachment
    // floor + 24h daily-bar slack) for 18h/48h news strategies, respects larger configured lookbacks with +24h slack,
    // and safely handles boundary/extreme inputs without underflow or overflow.
    [Fact]
    public void ResolveCatalystLoadStart_ClampsWarmupDataStartAndRespectsConfiguredLookbacks()
    {
        var reader = new SimpleYamlReader();
        var baseRun = reader.ReadBacktestRun(Path.Combine(Root, "configs/backtest/swing-backtest-profile.yaml")) with
        {
            News = new NewsConfig(Enabled: true, ProviderName: "alpaca", VetoTtlMinutes: 120, VetoNegativeThreshold: -0.15m)
        };
        var newsOrb = reader.ReadStrategy(Path.Combine(Root, RecipePath));
        var rubberBand = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/rubber-band-reclaim.bt-v1.yaml"));

        var windowStart = new DateTimeOffset(2026, 5, 1, 4, 0, 0, TimeSpan.Zero);
        var dataStart = windowStart.AddDays(-400);

        // 18h Tier-1 news (+5m delay) and 48h fresh-news veto both clamp to the 96h floor (72h attachment + 24h slack).
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrb], dataStart, windowStart));
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [rubberBand], dataStart, windowStart));
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrb, rubberBand], dataStart, windowStart));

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
        var longPositiveNews = newsOrb with
        {
            EntryRules = newsOrb.EntryRules with { RequirePositiveNews = true, MaxNewsAgeHours = 96m, CatalystReceiptDelayMinutes = 30 }
        };
        Assert.Equal(windowStart.AddHours(-120.5), BacktestRunner.ResolveCatalystLoadStart(baseRun, [longPositiveNews], dataStart, windowStart));

        // Larger MaxCatalystConfirmationBars ((bars * 96h) + 24h slack) extends the load window.
        var singleBarCatalyst = newsOrb with { EntryRules = newsOrb.EntryRules with { MaxCatalystConfirmationBars = 1 } };
        Assert.Equal(windowStart.AddHours(-120), BacktestRunner.ResolveCatalystLoadStart(baseRun, [singleBarCatalyst], dataStart, windowStart));
        var multiBarCatalyst = newsOrb with { EntryRules = newsOrb.EntryRules with { MaxCatalystConfirmationBars = 3 } };
        Assert.Equal(windowStart.AddHours(-312), BacktestRunner.ResolveCatalystLoadStart(baseRun, [multiBarCatalyst], dataStart, windowStart));

        // Larger run.News.VetoTtlMinutes extends the load window (+24h slack).
        var longVetoTtlRun = baseRun with { News = baseRun.News with { VetoTtlMinutes = 6000 } };
        Assert.Equal(windowStart.AddHours(-124), BacktestRunner.ResolveCatalystLoadStart(longVetoTtlRun, [newsOrb], dataStart, windowStart));

        // Never returns earlier than dataStart even when dataStart is within 96h of windowStart.
        var shortWarmupStart = windowStart.AddHours(-24);
        Assert.Equal(shortWarmupStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrb], shortWarmupStart, windowStart));

        // Boundary and extreme inputs: empty strategies, negative/huge VetoTtlMinutes, huge MaxCatalystConfirmationBars,
        // exact windowStart == dataStart equality, and inverted windowStart < dataStart all return safely without throwing.
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(baseRun, [], dataStart, windowStart));
        var negativeVetoTtlRun = baseRun with { News = baseRun.News with { VetoTtlMinutes = -60 } };
        Assert.Equal(windowStart.AddHours(-96), BacktestRunner.ResolveCatalystLoadStart(negativeVetoTtlRun, [newsOrb], dataStart, windowStart));
        var hugeVetoTtlRun = baseRun with { News = baseRun.News with { VetoTtlMinutes = int.MaxValue } };
        Assert.Equal(dataStart, BacktestRunner.ResolveCatalystLoadStart(hugeVetoTtlRun, [newsOrb], dataStart, windowStart));
        var hugeConfirmBars = newsOrb with { EntryRules = newsOrb.EntryRules with { MaxCatalystConfirmationBars = int.MaxValue } };
        Assert.Equal(dataStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [hugeConfirmBars], dataStart, windowStart));
        Assert.Equal(windowStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrb], windowStart, windowStart));
        var invertedDataStart = windowStart.AddDays(5);
        Assert.Equal(invertedDataStart, BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrb], invertedDataStart, windowStart));

        // Post-Earnings Swing v2: UsePreviousSessionCloseNewsWindow uses shared 120h lookback + delay in backtests/subscriptions
        // (keeping May 1 EDT 04:00Z cleanly inside a 2026-04-26T00:00Z catalyst cache) and adds 24h intraday cutoff slack
        // (= 144h + delay) in StrategyCapabilityInspector for wall-clock-anchored Desk evidence loading.
        var newsOrbV2 = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/news-orb-swing.bt-v2.yaml"));
        var newsOrbShortV2 = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/news-orb-breakdown.bt-v2.yaml"));
        var expectedBacktestLookbackHours = StrategySubscriptionPlan.PreviousSessionCloseLookbackHours + (5d / 60d);
        var expectedDeskLookbackHours =
            (decimal)(StrategySubscriptionPlan.PreviousSessionCloseLookbackHours +
                      StrategySubscriptionPlan.PreviousSessionCloseIntradayCutoffSlackHours) + (5m / 60m);
        var v2LoadStart = BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrbV2], dataStart, windowStart);
        var v2ShortLoadStart = BacktestRunner.ResolveCatalystLoadStart(baseRun, [newsOrbShortV2], dataStart, windowStart);
        Assert.Equal(windowStart.AddHours(-expectedBacktestLookbackHours), v2LoadStart);
        Assert.Equal(windowStart.AddHours(-expectedBacktestLookbackHours), v2ShortLoadStart);
        Assert.True(v2LoadStart >= new DateTimeOffset(2026, 4, 26, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromHours(expectedBacktestLookbackHours), StrategySubscriptionPlan.ResolveFeatureSet(newsOrbV2).MaxCatalystLookback);
        Assert.Equal(TimeSpan.FromHours(expectedBacktestLookbackHours), StrategySubscriptionPlan.ResolveFeatureSet(newsOrbShortV2).MaxCatalystLookback);
        Assert.Equal(expectedDeskLookbackHours, StrategyCapabilityInspector.RequiredNewsLookbackHours(newsOrbV2));
        Assert.Equal(expectedDeskLookbackHours, StrategyCapabilityInspector.RequiredNewsLookbackHours(newsOrbShortV2));
    }

    // Verifies UsePreviousSessionCloseNewsWindow captures Friday 16:05 NY AMC earnings on Monday (and on Tuesday
    // after a 3-day Monday holiday) when enabled (v2), while remaining rejected under fixed 18h lookback (v1).
    [Fact]
    public void PreviousSessionCloseNewsWindow_CapturesFridayAmcOnMondayAndPostHolidayTuesday()
    {
        var ny = ResolveNewYork();
        var reader = new SimpleYamlReader();
        var v1Strategy = reader.ReadStrategy(Path.Combine(Root, RecipePath));
        var v2Strategy = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/news-orb-swing.bt-v2.yaml"));
        var generator = new SignalGenerator();
        var evaluator = new BasicStrategyEvaluator();

        // Build 20 weekday sessions ending Friday 2026-06-26, followed by Monday 2026-06-29.
        var tradingDates = new List<DateOnly>(21);
        for (var cursor = new DateOnly(2026, 6, 1); tradingDates.Count < 21; cursor = cursor.AddDays(1))
        {
            if (cursor.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            tradingDates.Add(cursor);
        }

        var fridayDate = tradingDates[19]; // 2026-06-26 (Friday)
        var mondayDate = tradingDates[20]; // 2026-06-29 (Monday)
        Assert.Equal(DayOfWeek.Friday, fridayDate.DayOfWeek);
        Assert.Equal(DayOfWeek.Monday, mondayDate.DayOfWeek);

        var (dailyBars, snapshots, fiveMinBars, schedules) = BuildNewsOrbFixture(tradingDates, ny, closeLocationHigh: true);
        var mondayCutoff = ToUtc(mondayDate, new TimeOnly(16, 0), ny);
        var fridayAmcEarnings = new CatalystEvent(
            "ACME",
            ToUtc(fridayDate, new TimeOnly(16, 5), ny),
            CatalystType.EarningsRelease,
            "ACME Q2 EPS $1.45 Beats $1.30 Estimate; Raises Full-Year Guidance",
            SentimentScore: 0.65m);

        // 1) Monday reaction with Friday 16:05 NY AMC release: v1 rejects (outside Sunday 16:00 NY 18h cutoff), v2 accepts!
        var v1MondaySignal = generator.CreateTradeSignal(
            v1Strategy, dailyBars, snapshots, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: fiveMinBars, availableCatalysts: [fridayAmcEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Null(v1MondaySignal.MatchedCatalystCategory);
        Assert.Equal("tier1_catalyst_missing", evaluator.GetLongEntryRejection(v1Strategy, v1MondaySignal, 1.0m));

        var v2MondaySignal = generator.CreateTradeSignal(
            v2Strategy, dailyBars, snapshots, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: fiveMinBars, availableCatalysts: [fridayAmcEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", v2MondaySignal.MatchedCatalystCategory);
        Assert.Null(evaluator.GetLongEntryRejection(v2Strategy, v2MondaySignal, 1.0m));

        // Friday 15:55 NY (before Friday regular close) is strictly prior to previous session close -> still excluded.
        var fridayPreCloseEarnings = fridayAmcEarnings with { Timestamp = ToUtc(fridayDate, new TimeOnly(15, 55), ny) };
        var v2PreCloseSignal = generator.CreateTradeSignal(
            v2Strategy, dailyBars, snapshots, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: fiveMinBars, availableCatalysts: [fridayPreCloseEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("tier1_catalyst_missing", evaluator.GetLongEntryRejection(v2Strategy, v2PreCloseSignal, 1.0m));

        // 2) 3-day holiday weekend: Monday 2026-06-29 is closed (holiday), reaction occurs Tuesday 2026-06-30.
        var tuesdayDate = mondayDate.AddDays(1); // 2026-06-30 (Tuesday)
        var holidayTradingDates = tradingDates.Take(20).Append(tuesdayDate).ToList();
        var (holidayDaily, holidaySnaps, holidayFiveMin, holidaySchedules) = BuildNewsOrbFixture(holidayTradingDates, ny, closeLocationHigh: true);
        holidaySchedules[mondayDate] = MarketSessionSchedule.Closed(mondayDate);
        var tuesdayCutoff = ToUtc(tuesdayDate, new TimeOnly(16, 0), ny);

        var v1TuesdaySignal = generator.CreateTradeSignal(
            v1Strategy, holidayDaily, holidaySnaps, 20,
            asOfUtc: tuesdayCutoff, fiveMinuteBars: holidayFiveMin, availableCatalysts: [fridayAmcEarnings],
            sessionSchedules: holidaySchedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("tier1_catalyst_missing", evaluator.GetLongEntryRejection(v1Strategy, v1TuesdaySignal, 1.0m));

        var v2TuesdaySignal = generator.CreateTradeSignal(
            v2Strategy, holidayDaily, holidaySnaps, 20,
            asOfUtc: tuesdayCutoff, fiveMinuteBars: holidayFiveMin, availableCatalysts: [fridayAmcEarnings],
            sessionSchedules: holidaySchedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", v2TuesdaySignal.MatchedCatalystCategory);
        Assert.Null(evaluator.GetLongEntryRejection(v2Strategy, v2TuesdaySignal, 1.0m));

        // 3) Early-close prior session (13:00 NY Friday): 13:05 NY release qualifies on Monday, 12:55 NY is excluded.
        var earlyCloseSchedules = new Dictionary<DateOnly, MarketSessionSchedule>(schedules)
        {
            [fridayDate] = new MarketSessionSchedule(fridayDate, true, new TimeOnly(9, 30), new TimeOnly(13, 0))
        };
        var fridayEarlyPostClose = fridayAmcEarnings with { Timestamp = ToUtc(fridayDate, new TimeOnly(13, 5), ny) };
        var fridayEarlyPreClose = fridayAmcEarnings with { Timestamp = ToUtc(fridayDate, new TimeOnly(12, 55), ny) };
        Assert.Equal("earnings", generator.CreateTradeSignal(
            v2Strategy, dailyBars, snapshots, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: fiveMinBars, availableCatalysts: [fridayEarlyPostClose],
            sessionSchedules: earlyCloseSchedules, ignoreObservedReceiptForHistoricalResearch: true)!.MatchedCatalystCategory);
        Assert.Equal("tier1_catalyst_missing", evaluator.GetLongEntryRejection(
            v2Strategy,
            generator.CreateTradeSignal(
                v2Strategy, dailyBars, snapshots, 20,
                asOfUtc: mondayCutoff, fiveMinuteBars: fiveMinBars, availableCatalysts: [fridayEarlyPreClose],
                sessionSchedules: earlyCloseSchedules, ignoreObservedReceiptForHistoricalResearch: true)!,
            1.0m));

        // 4) Missing or empty sessionSchedules fails closed with previous_session_schedule_unavailable
        // even when a fresh same-day earnings story is present (never silently falls back to MaxNewsAgeHours).
        var freshMondayEarnings = fridayAmcEarnings with { Timestamp = ToUtc(mondayDate, new TimeOnly(8, 0), ny) };
        foreach (var missingSchedules in new IReadOnlyDictionary<DateOnly, MarketSessionSchedule>?[] { null, new Dictionary<DateOnly, MarketSessionSchedule>() })
        {
            var failClosedSignal = generator.CreateTradeSignal(
                v2Strategy, dailyBars, snapshots, 20,
                asOfUtc: mondayCutoff, fiveMinuteBars: fiveMinBars, availableCatalysts: [freshMondayEarnings],
                sessionSchedules: missingSchedules, ignoreObservedReceiptForHistoricalResearch: true)!;
            Assert.Null(failClosedSignal.MatchedCatalystCategory);
            Assert.Equal("previous_session_schedule_unavailable", failClosedSignal.CatalystCategoryRejectionDetail);
            Assert.Equal("previous_session_schedule_unavailable", evaluator.GetLongEntryRejection(v2Strategy, failClosedSignal, 1.0m));
        }

        // 5) Wider MaxNewsAgeHours (72h on a Tuesday after regular Monday close) is NOT narrowed to Monday's 16:00 close.
        var tuesdayRegularDates = tradingDates.Skip(1).Append(tuesdayDate).ToList();
        var (tueDaily, tueSnaps, tueFiveMin, tueSchedules) = BuildNewsOrbFixture(tuesdayRegularDates, ny, closeLocationHigh: true);
        var wideAgeV2 = v2Strategy with { EntryRules = v2Strategy.EntryRules with { MaxNewsAgeHours = 72m } };
        var sundayEarnings = fridayAmcEarnings with { Timestamp = ToUtc(mondayDate.AddDays(-1), new TimeOnly(12, 0), ny) };
        var wideAgeSignal = generator.CreateTradeSignal(
            wideAgeV2, tueDaily, tueSnaps, 20,
            asOfUtc: tuesdayCutoff, fiveMinuteBars: tueFiveMin, availableCatalysts: [sundayEarnings],
            sessionSchedules: tueSchedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", wideAgeSignal.MatchedCatalystCategory);

        // 6) Non-ORB strategy (OpeningRangeMinutes == 0) with UsePreviousSessionCloseNewsWindow anchors its fixed-age
        // baseline to dailyDecisionCutoffUtc (not bounds.SessionCloseUtc), and StrategyDecisionRequestAssembler preserves
        // sessionSchedules even when OpeningRangeMinutes == 0.
        var nonOrbV2 = v2Strategy with
        {
            EntryRules = v2Strategy.EntryRules with
            {
                SetupType = "momentum",
                OpeningRangeMinutes = 0,
                MinOpeningRelativeVolume = null,
                RequireDailyCloseAboveOpeningRangeHigh = false,
                RequireDailyCloseAboveSessionVwap = false,
                MaxNewsAgeHours = 30m
            }
        };
        var tuesdayNoonUtc = ToUtc(tuesdayDate, new TimeOnly(12, 0), ny); // baseline = Monday 06:00 NY (vs 16:00 - 30h = Monday 10:00 NY)
        var mondayMorningEarnings = fridayAmcEarnings with { Timestamp = ToUtc(mondayDate, new TimeOnly(8, 0), ny) };
        var mondayTooEarlyEarnings = fridayAmcEarnings with { Timestamp = ToUtc(mondayDate, new TimeOnly(5, 0), ny) };
        var nonOrbPassSignal = generator.CreateTradeSignal(
            nonOrbV2, tueDaily, tueSnaps, 20,
            asOfUtc: tuesdayNoonUtc, availableCatalysts: [mondayMorningEarnings],
            sessionSchedules: tueSchedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", nonOrbPassSignal.MatchedCatalystCategory);
        var nonOrbTooEarlySignal = generator.CreateTradeSignal(
            nonOrbV2, tueDaily, tueSnaps, 20,
            asOfUtc: tuesdayNoonUtc, availableCatalysts: [mondayTooEarlyEarnings],
            sessionSchedules: tueSchedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Null(nonOrbTooEarlySignal.MatchedCatalystCategory);

        var catalog = new StrategyArtifactCatalog(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), reader);
        var v2Artifact = Assert.Single(catalog.GetSnapshot().ExecutableArtifacts,
            a => a.Identity.StrategyId == "technical.news-orb-swing" && a.Identity.SemanticVersion == "2.0.0");
        var nonOrbRuntime = new AuthorizedRuntimeStrategy(v2Artifact.Identity, StrategySelectionMode.Backtest, nonOrbV2, v2Artifact.AdmissionProfile);
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(nonOrbV2.StrategyId, "1d", tueDaily[20].Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("ACME", setupKey, tuesdayCutoff.AddDays(1), tuesdayCutoff.AddDays(2));
        var eligible = new StrategyEligibilityEvidence(true, "test", "ok", tuesdayCutoff.AddDays(1), "{}");
        var assembledRequest = StrategyDecisionRequestAssembler.Create(
            nonOrbRuntime, "ACME",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = tueDaily },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = tueSnaps },
            [mondayMorningEarnings], tuesdayCutoff.AddDays(1), discovery, eligible, eligible,
            StrategyCandidateState.DataWarming, 0, setupKey, tuesdayCutoff.AddDays(1), tuesdayCutoff.AddDays(2),
            21, Guid.NewGuid(), sessionSchedules: tueSchedules);
        Assert.NotNull(assembledRequest.SessionSchedules);
        Assert.Equal(tueSchedules.Count, assembledRequest.SessionSchedules!.Count);
    }

    // Verifies VetoContradictoryGuidance rejects earnings beats with guidance cuts for longs (even with +0.40 FinBERT)
    // and earnings misses with guidance raises for shorts (even with -0.40 FinBERT), while v1 (false) remains unchanged.
    [Fact]
    public void VetoContradictoryGuidance_RejectsOppositeGuidanceForLongAndShortDespiteAlignedFinbert()
    {
        var cutoff = new DateTimeOffset(2026, 6, 22, 20, 0, 0, TimeSpan.Zero); // 16:00 NY
        var longAllowed = TierOneCatalystEvaluator.ParseAllowedCategories("earnings,guidance,fda,contract,upgrade");
        var shortAllowed = TierOneCatalystEvaluator.ParseAllowedCategories("earnings,guidance,fda,downgrade");

        // 1) Long: EPS beat + cuts Q4 guidance with positive FinBERT +0.40.
        var beatWithCutGuidance = new CatalystEvent(
            "ACME",
            cutoff.AddHours(-6),
            CatalystType.EarningsRelease,
            "ACME Q3 EPS $1.45 Beats $1.30 Estimate, Sales Beat; Cuts Q4 Guidance",
            SentimentScore: 0.40m);

        var v1LongResult = TierOneCatalystEvaluator.Evaluate(
            "ACME", [beatWithCutGuidance], cutoff, 18m, 5, longAllowed,
            vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: false);
        Assert.True(v1LongResult.Qualified);
        Assert.Equal("earnings", v1LongResult.MatchedCategory);

        var v2LongResult = TierOneCatalystEvaluator.Evaluate(
            "ACME", [beatWithCutGuidance], cutoff, 18m, 5, longAllowed,
            vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: true);
        Assert.False(v2LongResult.Qualified);
        Assert.StartsWith("contradictory_negative_guidance_veto", v2LongResult.RejectionReason);

        // Separate follow-up guidance cut story in the same window also vetoes a clean earnings beat.
        var cleanBeat = new CatalystEvent(
            "ACME", cutoff.AddHours(-7), CatalystType.EarningsRelease,
            "ACME Q3 EPS $1.45 Beats $1.30 Estimate", SentimentScore: 0.70m);
        var separateGuidanceCut = new CatalystEvent(
            "ACME", cutoff.AddHours(-4), CatalystType.NewsReport,
            "ACME lowers full-year outlook amid margin pressure", SentimentScore: 0.05m);
        var v2MultiLongVeto = TierOneCatalystEvaluator.Evaluate(
            "ACME", [cleanBeat, separateGuidanceCut], cutoff, 18m, 5, longAllowed,
            vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: true);
        Assert.False(v2MultiLongVeto.Qualified);
        Assert.StartsWith("contradictory_negative_guidance_veto", v2MultiLongVeto.RejectionReason);

        // Reaffirmed or raised guidance does NOT falsely veto longs.
        var beatWithReaffirmed = new CatalystEvent(
            "ACME", cutoff.AddHours(-6), CatalystType.EarningsRelease,
            "ACME Q3 EPS $1.45 Beats $1.30 Estimate; Reaffirms FY Guidance", SentimentScore: 0.40m);
        Assert.True(TierOneCatalystEvaluator.Evaluate(
            "ACME", [beatWithReaffirmed], cutoff, 18m, 5, longAllowed,
            vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: true).Qualified);

        // 2) Short mirror: EPS miss + raises FY guidance with negative FinBERT -0.40.
        var missWithRaisedGuidance = new CatalystEvent(
            "ACME",
            cutoff.AddHours(-6),
            CatalystType.EarningsRelease,
            "Misses Q3 EPS; Raises FY Guidance",
            SentimentScore: -0.40m);

        var v1ShortResult = TierOneCatalystEvaluator.Evaluate(
            "ACME", [missWithRaisedGuidance], cutoff, 18m, 5, shortAllowed,
            vetoSentimentAtOrAbove: 0.15m, requireNegativeBias: true, vetoContradictoryGuidance: false);
        Assert.True(v1ShortResult.Qualified);
        Assert.Equal("earnings", v1ShortResult.MatchedCategory);

        var v2ShortResult = TierOneCatalystEvaluator.Evaluate(
            "ACME", [missWithRaisedGuidance], cutoff, 18m, 5, shortAllowed,
            vetoSentimentAtOrAbove: 0.15m, requireNegativeBias: true, vetoContradictoryGuidance: true);
        Assert.False(v2ShortResult.Qualified);
        Assert.StartsWith("contradictory_positive_guidance_veto", v2ShortResult.RejectionReason);

        // Short with aligned guidance cut still qualifies.
        var missWithCutGuidance = new CatalystEvent(
            "ACME", cutoff.AddHours(-6), CatalystType.EarningsRelease,
            "ACME Misses Q3 EPS; Cuts FY Guidance", SentimentScore: -0.40m);
        Assert.True(TierOneCatalystEvaluator.Evaluate(
            "ACME", [missWithCutGuidance], cutoff, 18m, 5, shortAllowed,
            vetoSentimentAtOrAbove: 0.15m, requireNegativeBias: true, vetoContradictoryGuidance: true).Qualified);

        // 3) Hardened phrasing: metric/quarter/fiscal modifiers, guides/sees below/above consensus, noun-first passive,
        // clause-local uncertainty, and HTML-wrapped text with entities/block boundaries.
        string[] negativeVetoHeadlines =
        [
            "ACME Q3 EPS Beats; Guides Q4 Below Consensus",
            "ACME Beats Estimates; Cuts Q4 Revenue Guidance",
            "ACME Beats Estimates; Lowers FY26 EPS Outlook",
            "ACME Beats Estimates; Cuts Adjusted Margin Guidance",
            "ACME Beats Estimates; Sees FY26 EPS Below Street View",
            "ACME Beats Estimates; FY26 Guidance Cut",
            "ACME Beats Estimates; Q4 Outlook Lowered",
            "ACME Beats Estimates; Guidance Slashed",
            "ACME Cuts Q4 Guidance, Says Demand Not Recovering"
        ];
        foreach (var headline in negativeVetoHeadlines)
        {
            var story = new CatalystEvent("ACME", cutoff.AddHours(-5), CatalystType.EarningsRelease, headline, SentimentScore: 0.45m);
            var eval = TierOneCatalystEvaluator.Evaluate(
                "ACME", [story], cutoff, 18m, 5, longAllowed,
                vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: true);
            Assert.False(eval.Qualified, $"Expected negative guidance veto for headline: {headline}");
            Assert.StartsWith("contradictory_negative_guidance_veto", eval.RejectionReason);
        }

        // HTML-wrapped summary with <p>, <b>, &nbsp; (both punctuated and unpunctuated paragraphs) still vetoes.
        foreach (var htmlSummary in new[]
        {
            "<p>May raise Q1.</p><p>Cuts <b>FY26</b>&nbsp;guidance.</p>",
            "<p>May raise Q1</p><p>Cuts <b>FY26</b>&nbsp;guidance</p>"
        })
        {
            var htmlStory = new CatalystEvent(
                "ACME", cutoff.AddHours(-5), CatalystType.EarningsRelease,
                "ACME Q3 EPS $1.45 Beats $1.30 Estimate",
                SentimentScore: 0.50m,
                Summary: htmlSummary);
            var eval = TierOneCatalystEvaluator.Evaluate(
                "ACME", [htmlStory], cutoff, 18m, 5, longAllowed,
                vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: true);
            Assert.False(eval.Qualified, $"Expected HTML guidance veto for summary: {htmlSummary}");
            Assert.StartsWith("contradictory_negative_guidance_veto", eval.RejectionReason);
        }

        string[] positiveVetoHeadlines =
        [
            "ACME Misses Q3 EPS; Raises Fourth-Quarter Sales Guidance",
            "ACME Misses Q3 EPS; Guides Above Consensus",
            "ACME Misses Q3 EPS; Guidance Raised",
            "ACME Misses Q3 EPS; Outlook Boosted"
        ];
        foreach (var headline in positiveVetoHeadlines)
        {
            var story = new CatalystEvent("ACME", cutoff.AddHours(-5), CatalystType.EarningsRelease, headline, SentimentScore: -0.45m);
            var eval = TierOneCatalystEvaluator.Evaluate(
                "ACME", [story], cutoff, 18m, 5, shortAllowed,
                vetoSentimentAtOrAbove: 0.15m, requireNegativeBias: true, vetoContradictoryGuidance: true);
            Assert.False(eval.Qualified, $"Expected positive guidance veto for headline: {headline}");
            Assert.StartsWith("contradictory_positive_guidance_veto", eval.RejectionReason);
        }

        // 4) Non-veto precision: prior-guidance beat/miss comparisons, negated/speculative clauses, and neutral guidance.
        string[] nonVetoLongHeadlines =
        [
            "ACME Q3 EPS Beats Lowered Q4 Guidance",
            "ACME Tops Reduced Outlook",
            "ACME Beats Weak Guidance",
            "ACME Q3 EPS Beats; May Cut FY Guidance",
            "ACME Q3 EPS Beats; Reaffirms Guidance",
            "ACME Q3 EPS Beats; Guides In Line"
        ];
        foreach (var headline in nonVetoLongHeadlines)
        {
            var story = new CatalystEvent("ACME", cutoff.AddHours(-5), CatalystType.EarningsRelease, headline, SentimentScore: 0.45m);
            var eval = TierOneCatalystEvaluator.Evaluate(
                "ACME", [story], cutoff, 18m, 5, longAllowed,
                vetoSentimentAtOrBelow: -0.15m, requireNegativeBias: false, vetoContradictoryGuidance: true);
            Assert.True(eval.Qualified, $"Did not expect long veto for headline: {headline}; got {eval.RejectionReason}");
        }

        string[] nonVetoShortHeadlines =
        [
            "ACME Misses Raised Guidance",
            "ACME Misses Q3 EPS; Does Not Raise Guidance",
            "ACME Misses Q3 EPS; Reaffirms Guidance",
            "ACME Misses Q3 EPS; Guides In Line"
        ];
        foreach (var headline in nonVetoShortHeadlines)
        {
            var story = new CatalystEvent("ACME", cutoff.AddHours(-5), CatalystType.EarningsRelease, headline, SentimentScore: -0.45m);
            var eval = TierOneCatalystEvaluator.Evaluate(
                "ACME", [story], cutoff, 18m, 5, shortAllowed,
                vetoSentimentAtOrAbove: 0.15m, requireNegativeBias: true, vetoContradictoryGuidance: true);
            Assert.True(eval.Qualified, $"Did not expect short veto for headline: {headline}; got {eval.RejectionReason}");
        }
    }

    // Verifies end-to-end SignalGenerator, BasicStrategyEvaluator, and StrategyInitialStopResolver behavior for both
    // news-orb-swing.bt-v2.yaml (CLV >= 0.55, MTR-14 stop, guidance veto) and news-orb-breakdown.bt-v2.yaml
    // (previous-session-close news window, CLV <= 0.40, MTR-14 stop, positive-guidance veto, and direction: short polarity).
    [Fact]
    public void NewsOrbV2LongAndShort_EndToEndEnforcesClvMtr14PreviousCloseAndGuidanceVeto()
    {
        var ny = ResolveNewYork();
        var reader = new SimpleYamlReader();
        var longV2 = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/news-orb-swing.bt-v2.yaml"));
        var shortV2 = reader.ReadStrategy(Path.Combine(Root, "configs/backtest/strategies/news-orb-breakdown.bt-v2.yaml"));
        var generator = new SignalGenerator();
        var evaluator = new BasicStrategyEvaluator();
        var stopResolver = new StrategyInitialStopResolver();

        var tradingDates = new List<DateOnly>(21);
        for (var cursor = new DateOnly(2026, 6, 1); tradingDates.Count < 21; cursor = cursor.AddDays(1))
        {
            if (cursor.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            tradingDates.Add(cursor);
        }

        var fridayDate = tradingDates[19];
        var mondayDate = tradingDates[20];
        var mondayCutoff = ToUtc(mondayDate, new TimeOnly(16, 0), ny);

        // --- Long v2 E2E ---
        var (longDaily, longSnaps, longFiveMin, schedules) = BuildNewsOrbFixture(tradingDates, ny, closeLocationHigh: true);
        // Inflate Day-D ATR to 6.0m while keeping Mtr14 = 2.1m so MTR-14 stop sizing is clearly distinct from ATR-14.
        longSnaps[20] = longSnaps[20] with { Atr = 6.0m, Mtr14 = 2.1m };
        var positiveEarnings = new CatalystEvent(
            "ACME", ToUtc(fridayDate, new TimeOnly(16, 10), ny), CatalystType.EarningsRelease,
            "ACME Q2 EPS $1.45 Beats $1.30 Estimate; Raises FY26 Revenue Guidance", SentimentScore: 0.65m);

        var longPassSignal = generator.CreateTradeSignal(
            longV2, longDaily, longSnaps, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: longFiveMin, availableCatalysts: [positiveEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", longPassSignal.MatchedCatalystCategory);
        Assert.True(longPassSignal.CloseLocationValue >= 0.55m);
        Assert.Null(evaluator.GetLongEntryRejection(longV2, longPassSignal, 1.0m));

        // MTR-14 stop sizing uses 1.0 * Mtr14 (2.1), not inflated Atr (6.0), and fails closed when Mtr14 is missing.
        var longStop = stopResolver.Resolve(new StrategyInitialStopRequest(
            longV2, longPassSignal, PlannedOrderSide.Long, EntryPrice: 107m, StopContextIndex: 20, longDaily, longSnaps));
        Assert.True(longStop.IsResolved);
        Assert.Equal(2.1m, longStop.StopDistance);
        Assert.Equal(104.9m, longStop.StopPrice);
        var longMissingMtrStop = stopResolver.Resolve(new StrategyInitialStopRequest(
            longV2, longPassSignal with { CurrentMtr14 = null }, PlannedOrderSide.Long, EntryPrice: 107m, StopContextIndex: 20, longDaily, longSnaps));
        Assert.False(longMissingMtrStop.IsResolved);
        Assert.Equal("mtr14_unavailable_for_initial_stop", longMissingMtrStop.RejectionReason);

        // Long CLV < 0.55 rejects even when close > ORH (105) and close > session VWAP (~104):
        // High = 110, Low = 101.5, Close = 105.5 -> CLV = 4.0 / 8.5 = 0.4706 < 0.55.
        var lowClvLongDaily = (OhlcvBar[])longDaily.Clone();
        var lowClvLongSnaps = (IndicatorSnapshot[])longSnaps.Clone();
        lowClvLongDaily[20] = DailyBar(mondayDate, ny, 102m, 110m, 101.5m, 105.5m, 500_000m);
        lowClvLongSnaps[20] = lowClvLongSnaps[20] with { CurrentPrice = 105.5m };
        var lowClvLongSignal = generator.CreateTradeSignal(
            longV2, lowClvLongDaily, lowClvLongSnaps, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: longFiveMin, availableCatalysts: [positiveEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.True(lowClvLongSignal.CloseLocationValue < 0.55m);
        Assert.StartsWith("close_location_below_minimum", evaluator.GetLongEntryRejection(longV2, lowClvLongSignal, 1.0m));

        // Long contradictory guidance veto through SignalGenerator + BasicStrategyEvaluator.
        var longContradictoryEarnings = positiveEarnings with
        {
            Headline = "ACME Q2 EPS $1.45 Beats $1.30 Estimate; Guides Q4 Below Consensus"
        };
        var longVetoSignal = generator.CreateTradeSignal(
            longV2, longDaily, longSnaps, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: longFiveMin, availableCatalysts: [longContradictoryEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.StartsWith("contradictory_negative_guidance_veto", evaluator.GetLongEntryRejection(longV2, longVetoSignal, 1.0m));

        // --- Short v2 E2E (news-orb-breakdown.bt-v2.yaml) ---
        var shortDaily = new OhlcvBar[21];
        var shortSnaps = new IndicatorSnapshot[21];
        var shortFiveMin = new List<OhlcvBar>();
        for (var i = 0; i < 20; i++)
        {
            var date = tradingDates[i];
            shortDaily[i] = DailyBar(date, ny, 100m, 105m, 100m, 100m, 300_000m);
            shortSnaps[i] = Snapshot(shortDaily[i].Timestamp, 100m, atr: 2.0m) with { Mtr14 = 2.0m };
            shortFiveMin.AddRange(BuildOpeningSixBars(date, ny, 100m, 102m, 99m, 101m, 20_000m));
        }

        // Monday breakdown: open 98.0 (GapDownAtr = (100 - 98) / 2 = 1.0 >= 0.75), ORL = 95.0, opening stays <= VWAP (96.0),
        // close = 93.0 (< ORL 95.0 and < VWAP ~95.2), CLV = (93 - 92) / (98.5 - 92) = 0.1538 <= 0.40, Atr = 6.0, Mtr14 = 2.1.
        shortDaily[20] = DailyBar(mondayDate, ny, 98m, 98.5m, 92m, 93m, 500_000m);
        shortSnaps[20] = Snapshot(shortDaily[20].Timestamp, 93m, atr: 6.0m) with { Mtr14 = 2.1m };
        shortFiveMin.AddRange(BuildOpeningSixBars(mondayDate, ny, 98m, 98.5m, 95m, 95.5m, 50_000m));
        shortFiveMin.Add(FiveMinuteBar(ToUtc(mondayDate, new TimeOnly(15, 0), ny), 95m, 95.5m, 92m, 93m, 200_000m));

        var fridayAmcNegativeEarnings = new CatalystEvent(
            "ACME", ToUtc(fridayDate, new TimeOnly(16, 15), ny), CatalystType.EarningsRelease,
            "ACME Q2 EPS $0.90 Misses $1.10 Estimate; Cuts FY26 Revenue Guidance", SentimentScore: -0.55m);
        var shortPassSignal = generator.CreateTradeSignal(
            shortV2, shortDaily, shortSnaps, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: shortFiveMin, availableCatalysts: [fridayAmcNegativeEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.Equal("earnings", shortPassSignal.MatchedCatalystCategory);
        Assert.True(shortPassSignal.CloseLocationValue <= 0.40m);
        Assert.Null(evaluator.GetShortEntryRejection(shortV2, shortPassSignal, 1.0m));

        // Short MTR-14 stop sizing uses 1.0 * Mtr14 (2.1), not inflated Atr (6.0).
        var shortStop = stopResolver.Resolve(new StrategyInitialStopRequest(
            shortV2, shortPassSignal, PlannedOrderSide.Short, EntryPrice: 93m, StopContextIndex: 20, shortDaily, shortSnaps));
        Assert.True(shortStop.IsResolved);
        Assert.Equal(2.1m, shortStop.StopDistance);
        Assert.Equal(95.1m, shortStop.StopPrice);

        // Short CLV > 0.40 rejects even when close < ORL (95.0) and close < VWAP (~95.2) without triggering SEC Rule 201:
        // High = 98.5, Low = 91.0 (-9% > -10% SSR), Close = 94.5 -> CLV = 3.5 / 7.5 = 0.4667 > 0.40.
        var highClvShortDaily = (OhlcvBar[])shortDaily.Clone();
        var highClvShortSnaps = (IndicatorSnapshot[])shortSnaps.Clone();
        highClvShortDaily[20] = DailyBar(mondayDate, ny, 98m, 98.5m, 91m, 94.5m, 500_000m);
        highClvShortSnaps[20] = highClvShortSnaps[20] with { CurrentPrice = 94.5m };
        var highClvShortSignal = generator.CreateTradeSignal(
            shortV2, highClvShortDaily, highClvShortSnaps, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: shortFiveMin, availableCatalysts: [fridayAmcNegativeEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.True(highClvShortSignal.CloseLocationValue > 0.40m);
        Assert.StartsWith("short_close_location_above_maximum", evaluator.GetShortEntryRejection(shortV2, highClvShortSignal, 1.0m));

        // Short contradictory positive guidance veto through SignalGenerator + BasicStrategyEvaluator.
        var shortContradictoryEarnings = fridayAmcNegativeEarnings with
        {
            Headline = "ACME Q2 EPS $0.90 Misses $1.10 Estimate; Raises Fourth-Quarter Sales Guidance"
        };
        var shortVetoSignal = generator.CreateTradeSignal(
            shortV2, shortDaily, shortSnaps, 20,
            asOfUtc: mondayCutoff, fiveMinuteBars: shortFiveMin, availableCatalysts: [shortContradictoryEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.StartsWith("contradictory_positive_guidance_veto", evaluator.GetShortEntryRejection(shortV2, shortVetoSignal, 1.0m));

        // Direction: short derives negative bias polarity even when short_setup_type is not news_orb_breakdown.
        var genericShortWithGuidanceVeto = shortV2 with
        {
            EntryRules = shortV2.EntryRules with
            {
                ShortSetupType = "momentum",
                OpeningRangeMinutes = 0,
                MinOpeningRelativeVolume = null,
                RequireOpeningStayedAtOrBelowVwap = false,
                RequireDailyCloseBelowOpeningRangeLow = false,
                RequireDailyCloseBelowSessionVwap = false
            }
        };
        var genericShortVetoSignal = generator.CreateTradeSignal(
            genericShortWithGuidanceVeto, shortDaily, shortSnaps, 20,
            asOfUtc: mondayCutoff, availableCatalysts: [shortContradictoryEarnings],
            sessionSchedules: schedules, ignoreObservedReceiptForHistoricalResearch: true)!;
        Assert.StartsWith("contradictory_positive_guidance_veto", genericShortVetoSignal.CatalystCategoryRejectionDetail);
    }

    // Verifies catalog authorization, round-trip YAML serialization, v2 rule settings, invalid config refusals,
    // and byte-for-byte preservation of both v1 canonical hashes when v2 research variants are registered.
    [Fact]
    public void NewsOrbV2CatalogArtifacts_ValidateRoundTripAndPreserveV1CanonicalHashes()
    {
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), reader);
        var artifacts = catalog.GetSnapshot().ExecutableArtifacts;

        var longV1 = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.news-orb-swing" && a.Identity.SemanticVersion == "1.0.0");
        var longV2 = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.news-orb-swing" && a.Identity.SemanticVersion == "2.0.0");
        var shortV1 = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.news-orb-breakdown" && a.Identity.SemanticVersion == "1.0.0");
        var shortV2 = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.news-orb-breakdown" && a.Identity.SemanticVersion == "2.0.0");

        // Both v1 hashes remain completely unchanged.
        Assert.Equal("15a4a43efd2b65e520603647856f4d4c6fa9c5b3fc383581e504fe12975d26f2", longV1.Identity.ContentSha256);
        Assert.Equal("140f1027c608f3c3509cd98491a498910bb63ea31da378525d3fc638632ad1a0", shortV1.Identity.ContentSha256);
        Assert.False(longV1.ResolvedStrategy.EntryRules.UsePreviousSessionCloseNewsWindow);
        Assert.False(longV1.ResolvedStrategy.EntryRules.VetoContradictoryGuidance);
        Assert.False(shortV1.ResolvedStrategy.EntryRules.UsePreviousSessionCloseNewsWindow);
        Assert.False(shortV1.ResolvedStrategy.EntryRules.VetoContradictoryGuidance);

        // Both v2 artifacts bind to swing-daily-v2-as-traded-research-v1, derive from 1.0.0, and stay research-only.
        foreach (var (v2, v1) in new[] { (longV2, longV1), (shortV2, shortV1) })
        {
            Assert.Null(catalog.GetDisabledReason(v2));
            Assert.Equal(StrategyLifecycleState.Research, v2.EffectiveLifecycle);
            Assert.Equal("swing-daily-v2-as-traded-research-v1", v2.AdmissionProfile.ProfileId);
            Assert.Equal(v1.Identity, v2.DerivedFromIdentity);
            Assert.True(v2.ResolvedStrategy.EntryRules.UsePreviousSessionCloseNewsWindow);
            Assert.True(v2.ResolvedStrategy.EntryRules.VetoContradictoryGuidance);
            Assert.True(v2.ResolvedStrategy.ExitRules.UsesMtr14);
            Assert.Contains(catalog.GetSelectable(StrategySelectionMode.Backtest), a => a.Identity == v2.Identity);

            var tmp = Path.Combine(Path.GetTempPath(), $"tf-newsorb-v2-rt-{Guid.NewGuid():N}.yaml");
            try
            {
                File.WriteAllText(tmp, RunConfigWriter.SerializeStrategyYaml(v2.ResolvedStrategy));
                Assert.Equivalent(v2.ResolvedStrategy with { CatalogResearch = null }, reader.ReadStrategy(tmp), strict: true);
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        Assert.Equal(0.55m, longV2.ResolvedStrategy.EntryRules.MinCloseLocationValue);
        Assert.Equal(0.40m, shortV2.ResolvedStrategy.EntryRules.MaxShortCloseLocationValue);
        Assert.Empty(catalog.GetSelectable(StrategySelectionMode.RunPaperExperiment));
        Assert.Empty(catalog.GetSelectable(StrategySelectionMode.RunPaperShadow));
        Assert.Empty(catalog.GetSelectable(StrategySelectionMode.RunLive));

        // Invalid YAML combinations fail closed: missing allowed_catalyst_categories, non-1d timeframe for
        // use_previous_session_close_news_window, and bidirectional direction (long_short / both) with veto_contradictory_guidance.
        var v2YamlPath = Path.Combine(Root, "configs/backtest/strategies/news-orb-swing.bt-v2.yaml");
        var v2Yaml = File.ReadAllText(v2YamlPath);
        void AssertV2InvalidYaml(string editedYaml)
        {
            var tmpPath = Path.Combine(Path.GetTempPath(), $"tf-newsorb-v2-invalid-{Guid.NewGuid():N}.yaml");
            try
            {
                File.WriteAllText(tmpPath, editedYaml);
                Assert.Throws<InvalidOperationException>(() => reader.ReadStrategy(tmpPath));
            }
            finally
            {
                File.Delete(tmpPath);
            }
        }

        AssertV2InvalidYaml(v2Yaml.Replace("  allowed_catalyst_categories: earnings,guidance,fda,contract,upgrade", "  allowed_catalyst_categories:", StringComparison.Ordinal));
        AssertV2InvalidYaml(v2Yaml
            .Replace("  use_previous_session_close_news_window: true", "  use_previous_session_close_news_window: false", StringComparison.Ordinal)
            .Replace("  allowed_catalyst_categories: earnings,guidance,fda,contract,upgrade", "  allowed_catalyst_categories:", StringComparison.Ordinal));
        AssertV2InvalidYaml(v2Yaml
            .Replace("timeframe: 1d", "timeframe: 5m", StringComparison.Ordinal)
            .Replace("  setup_type: news_orb_swing", "  setup_type: momentum", StringComparison.Ordinal)
            .Replace("  opening_range_minutes: 30", "  opening_range_minutes: 0", StringComparison.Ordinal)
            .Replace("  min_opening_relative_volume: 2.0", "  min_opening_relative_volume:", StringComparison.Ordinal)
            .Replace("  require_daily_close_above_opening_range_high: true", "  require_daily_close_above_opening_range_high: false", StringComparison.Ordinal)
            .Replace("  require_daily_close_above_session_vwap: true", "  require_daily_close_above_session_vwap: false", StringComparison.Ordinal));
        AssertV2InvalidYaml(v2Yaml.Replace("direction: long", "direction: long_short", StringComparison.Ordinal));
        AssertV2InvalidYaml(v2Yaml.Replace("direction: long", "direction: both", StringComparison.Ordinal));
    }

    // Builds a 21-session News ORB daily/5m/schedule fixture for deterministic v1 vs v2 signal evaluation tests.
    private static (OhlcvBar[] DailyBars, IndicatorSnapshot[] Snapshots, List<OhlcvBar> FiveMinBars, Dictionary<DateOnly, MarketSessionSchedule> Schedules)
        BuildNewsOrbFixture(IReadOnlyList<DateOnly> tradingDates, TimeZoneInfo ny, bool closeLocationHigh)
    {
        var dailyBars = new OhlcvBar[tradingDates.Count];
        var snapshots = new IndicatorSnapshot[tradingDates.Count];
        var fiveMinBars = new List<OhlcvBar>();
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();

        for (var i = 0; i < tradingDates.Count - 1; i++)
        {
            var date = tradingDates[i];
            schedules[date] = new MarketSessionSchedule(date, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
            dailyBars[i] = DailyBar(date, ny, 100m, 105m, 100m, 100m, 300_000m);
            snapshots[i] = Snapshot(dailyBars[i].Timestamp, 100m, atr: 2.0m) with { Mtr14 = 2.0m };
            fiveMinBars.AddRange(BuildOpeningSixBars(date, ny, 100m, 102m, 99m, 101m, 20_000m));
        }

        var lastIndex = tradingDates.Count - 1;
        var signalDate = tradingDates[lastIndex];
        schedules[signalDate] = new MarketSessionSchedule(signalDate, true, new TimeOnly(9, 30), new TimeOnly(16, 0));
        var close = closeLocationHigh ? 107m : 105.2m;
        dailyBars[lastIndex] = DailyBar(signalDate, ny, 102m, 108m, 101.5m, close, 500_000m);
        snapshots[lastIndex] = Snapshot(dailyBars[lastIndex].Timestamp, close, atr: 2.5m) with { Mtr14 = 2.1m };
        fiveMinBars.AddRange(BuildOpeningSixBars(signalDate, ny, 102m, 105m, 101.5m, 104m, 50_000m));
        fiveMinBars.Add(FiveMinuteBar(ToUtc(signalDate, new TimeOnly(15, 0), ny), 104m, 107m, 103.5m, 106.5m, 200_000m));
        return (dailyBars, snapshots, fiveMinBars, schedules);
    }

    // Verifies cache_only backtests with a 400-day candle warmup:
    // (a) succeed when the catalyst cache truthfully covers [windowStart - 96h, windowEnd] and enforce a pre-window
    //     catalyst inside [windowStart - 96h, windowStart - 24h] via fresh_news_veto on the first evaluated bar;
    // (b) fail closed when the cache file covers only [windowStart, windowEnd] without the required pre-window lookback.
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

        // Construct an uptrend above rising SMA(50) with ADR% > 3% and dollar volume > $100M, followed by a combined
        // lower-Bollinger + RSI(2) < 10 stretch on Apr 29-30 and a reclaim above prior high on May 1 (windowStart).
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
                // First dip day (Apr 29): initial pullback from steady uptrend.
                open = prevClose; high = prevClose + 1.0m; low = prevClose - 5.0m; close = prevClose - 4.0m;
            }
            else if (index == firstEvalIndex - 1)
            {
                // Stretch day (Apr 30): sharp drop well below lower Bollinger band with RSI(2) ~ 0.
                open = prevClose - 4.0m; high = prevClose - 3.0m; low = prevClose - 20.0m; close = prevClose - 19.0m;
            }
            else if (index == firstEvalIndex)
            {
                // First evaluated bar (May 1 = windowStart): reclaim closing above prior day's high and well above rising SMA(50).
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

        var windowStart = ToUtc(firstEvalDay, TimeOnly.MinValue, ny);             // 2026-05-01T04:00:00Z
        var windowEnd = ToUtc(new DateOnly(2026, 5, 16), TimeOnly.MinValue, ny);  // 2026-05-16T04:00:00Z

        var rubberArtifact = catalog.GetSnapshot().ExecutableArtifacts
            .Single(a => a.Identity.StrategyId == "technical.rubber-band-reclaim" && a.Identity.SemanticVersion == "1.0.0");
        var definition = rubberArtifact.ResolvedStrategy with
        {
            Regime = null,
            EntryRules = rubberArtifact.ResolvedStrategy.EntryRules with { VetoFreshNewsHours = 72m }
        };
        var hash = EvidenceCanonicalJson.ComputeSha256(new CanonicalStrategyDocument(
            rubberArtifact.Identity.StrategyId,
            rubberArtifact.Identity.SemanticVersion,
            definition,
            rubberArtifact.AdmissionProfile));
        var runtimeStrategy = new AuthorizedRuntimeStrategy(
            new StrategyArtifactIdentity(rubberArtifact.Identity.StrategyId, rubberArtifact.Identity.SemanticVersion, hash),
            StrategySelectionMode.Backtest,
            definition,
            rubberArtifact.AdmissionProfile);

        // (a) Truthful [windowStart - 96h, windowEnd] cache with a pre-window catalyst at windowStart - 48h (strictly
        // inside [windowStart - 96h, windowStart - 24h]) succeeds and rejects the May 1 reclaim with fresh_news_veto.
        using (var temp = new TemporaryFolder())
        {
            var normalizedRoot = Path.Combine(temp.Path, "normalized");
            var windowSegment = $"{windowStart:yyyyMMdd}-{windowEnd:yyyyMMdd}";
            var catalystDir = Path.Combine(normalizedRoot, windowSegment, "NEWSX");
            Directory.CreateDirectory(catalystDir);
            var cacheStart = windowStart.AddHours(-96);
            var preWindowCatalystAt = windowStart.AddHours(-48); // 2026-04-29T04:00:00Z, inside [windowStart-96h, windowStart-24h]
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

        // (b) Cache covering only [windowStart, windowEnd] without the required 96h lookback fails closed in cache_only mode.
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

    // Builds a cache_only daily backtest config with a 400-day candle warmup for catalyst load-start tests.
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
            ResolvedAtUtc = windowStart
        }
    };

    // Minimal in-memory market data and calendar provider for deterministic BacktestRunner catalyst-window tests.
    private sealed class SyntheticDailyMarketProvider(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules) : IMarketDataProvider, IMarketSessionScheduleProvider
    {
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

    // Replaces one line in a temporary copy of news-orb-swing.bt-v1.yaml and asserts SimpleYamlReader throws.
    private static void AssertInvalidYamlEdit(string original, string replacement)
    {
        var text = File.ReadAllText(Path.Combine(Root, RecipePath));
        Assert.Contains(original, text, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"tf-newsorb-invalid-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(path, text.Replace(original, replacement, StringComparison.Ordinal));
            Assert.Throws<InvalidOperationException>(() => new SimpleYamlReader().ReadStrategy(path));
        }
        finally
        {
            File.Delete(path);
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
