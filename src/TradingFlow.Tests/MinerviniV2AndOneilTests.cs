using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using Xunit;

namespace TradingFlow.Tests;

/// <summary>
/// Deterministic unit, causality, and round-trip parity tests for all Phase 2 Minervini VCP v2,
/// William O'Neil CAN SLIM base breakout, Market Gate (M) traffic-light, and institutional winner-hold exit primitives.
/// </summary>
public sealed class MinerviniV2AndOneilTests
{
    // The fill session can tighten only the following open. Late prices and late indicators are independent.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Breakeven_UsesOnlyEvidenceKnownAtTheNextOpen(bool lateBar, bool lateIndicator)
    {
        var source = LoadMinerviniV1();
        var strategy = source with { ExitRules = source.ExitRules with
        {
            EnableAtrTrailingStop = false, BreakevenActivationR = 1m, BreakevenOffsetR = 0.05m
        }};
        var monday = new DateOnly(2026, 6, 1);
        var tuesday = monday.AddDays(1);
        var open = new DateTimeOffset(2026, 6, 2, 13, 30, 0, TimeSpan.Zero);
        var bars = new[]
        {
            AsDeskBenchmarkBar(Daily("TEST", monday, 100m, 105m, 99m, 104m, 1_000_000m, lateBar ? open.AddMinutes(90) : open)),
            AsDeskBenchmarkBar(Daily("TEST", tuesday, 104m, 104m, 100m, 101m, 1_000_000m))
        };
        var snapshot = Snap(104m, 99m, 1m, bars[0].Timestamp) with { AvailableAtUtc = lateIndicator ? open.AddTicks(1) : open };
        // Compute through the same stepped-stop path used by the five-minute simulator.
        IReadOnlyDictionary<DateOnly, decimal>? Calculate() => BacktestRunner.BuildSteppedTrailingStopsBySession(
            strategy, bars, [snapshot, Snap(101m, 99m, 1m, bars[1].Timestamp)], 0, 1, 100m, 95m, 5m, false,
            BuildWeekdaySchedules(monday, tuesday));

        if (lateBar || lateIndicator)
        {
            Assert.Throws<InvalidDataException>(() => Calculate());
            return;
        }

        var stop = Assert.Single(Calculate()!);
        Assert.Equal(tuesday, stop.Key);
        Assert.Equal(100.25m, stop.Value);
        // Long breakeven is supported in paper: the runner moves the stop attached to the position's own entry.
        TechnicalExecutionEngine.RequireNoBacktestOnlyRules(strategy);
    }

    // The opening gap changes the denominator but must never change existing strategies' planning risk.
    [Fact]
    public void ProgressRisk_UsesActualOpeningFillAndOriginalStopForEitherSide()
    {
        var baseline = LoadMinerviniV1();
        var strategy = baseline with { ExitRules = baseline.ExitRules with
        {
            StaleTradeMaxHoldBars = 15, StaleTradeMinProfitR = 0.5m
        }};
        Assert.Equal(5m, TechnicalExecutionEngine.ResolveProgressRiskDistance(baseline, false, 102m, 95m, 5m));
        Assert.Equal(7m, TechnicalExecutionEngine.ResolveProgressRiskDistance(strategy, false, 102m, 95m, 5m));
        Assert.Equal(7m, TechnicalExecutionEngine.ResolveProgressRiskDistance(strategy, true, 98m, 105m, 5m));
        var day = new DateOnly(2026, 6, 1);
        var bar = AsDeskBenchmarkBar(Daily("TEST", day, 102m, 105m, 101m, 105m, 10000m));
        Assert.Equal(0, TechnicalExecutionEngine.FindProgressEntryIndex(strategy, [bar], bar.Timestamp.AddHours(9.5)));
        Assert.Equal(1, TechnicalExecutionEngine.FindProgressEntryIndex(strategy, [bar], bar.Timestamp.AddDays(-3)));
    }

    private static readonly string Root = TestRepository.FindRoot();

    /// <summary>Proves the declared market-gate warm-up applies on both engine paths and an invalid SMA cannot disable it.</summary>
    [Fact]
    public void MarketTrafficLight_RequiresDeclaredWarmupAndRefusesInvalidSma()
    {
        var rules = MarketGateRules.Default;
        var regime = new RegimeRules("SPY", RegimeRules.MarketTrafficLight, 10, MarketGate: rules);
        var bars = BuildBullishSeries("SPY", regime.RequiredCloses, distDaysAtEnd: 0);
        var calendar = RegimeCalendarBuilder.Build(bars, regime.SmaPeriod, marketGate: rules, benchmarkSymbol: "SPY");
        var beforeWarm = ToDecisionUtc(DateOnly.FromDateTime(bars[^1].Timestamp.UtcDateTime));
        var afterWarm = beforeWarm.AddDays(1);
        var early = RegimeGateService.Evaluate(regime, bars, beforeWarm);
        Assert.Equal(MarketTrafficLightEvaluator.MarketRedReason, early.Rejection);
        Assert.Equal(0m, early.RiskScale);
        Assert.Equal(early, calendar.EntryDecisionFor(beforeWarm, "AAPL"));
        var ready = RegimeGateService.Evaluate(regime, bars, afterWarm);
        Assert.Null(ready.Rejection);
        Assert.Equal(ready, calendar.EntryDecisionFor(afterWarm, "AAPL"));

        var invalid = regime with { SmaPeriod = 0 };
        Assert.Throws<InvalidOperationException>(() => invalid.Validate());
        var invalidDecision = RegimeGateService.Evaluate(invalid, bars, afterWarm);
        Assert.Equal(MarketTrafficLightEvaluator.MarketRedReason, invalidDecision.Rejection);
        Assert.Equal(0m, invalidDecision.RiskScale);
        Assert.Equal(invalidDecision, RegimeCalendarBuilder.Build(bars, 0, marketGate: rules, benchmarkSymbol: "SPY")
            .EntryDecisionFor(afterWarm, "AAPL"));
        Assert.Equal(RegimeEntryDecision.Allowed, RegimeGateService.Evaluate(invalid with { Rule = RegimeRules.Off, MarketGate = null }, bars, afterWarm));

        var noBars = RegimeGateService.Evaluate(regime, [], afterWarm);
        Assert.Equal(noBars, RegimeCalendarBuilder.Build([], regime.SmaPeriod, marketGate: rules, benchmarkSymbol: "SPY")
            .EntryDecisionFor(afterWarm, "AAPL"));
    }

    /// <summary>
    /// Verifies Market Gate (M) counts distribution days (-0.20% on higher volume), transitions Green (1.0x) ->
    /// Yellow (0.50x at 4 dist days) -> Red (0.0x at 6 dist days), and expires distribution days after a +5% rally.
    /// </summary>
    [Fact]
    public void MarketTrafficLight_TracksDistributionDaysTransitionsAndRallyExpiry()
    {
        var rules = MarketGateRules.Default;
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2026, 1, 2);

        // 115 rising sessions above 50-SMA (Green, 0 distribution days); the fixed light window is 110 sessions.
        decimal price = 100m;
        for (var i = 0; i < 115; i++)
        {
            day = NextWeekday(day);
            price += 0.30m;
            bars.Add(Daily("SPY", day, price - 0.1m, price + 0.2m, price - 0.2m, price, 10_000_000m));
        }

        var afterWarmup = ToDecisionUtc(NextWeekday(day));
        var green = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, afterWarmup);
        Assert.Equal(MarketTrafficLightState.Green, green.Light);
        Assert.Equal(0, green.ActiveDistributionDays);
        Assert.Equal(1.0m, green.RiskScale);
        Assert.True(green.AboveSma);

        // Inject 4 distribution days (down >= 0.25% on higher volume) while staying above 50-SMA -> Yellow (0.50x).
        for (var d = 0; d < 4; d++)
        {
            day = NextWeekday(day);
            price *= 0.996m; // -0.40%
            var vol = 10_000_000m + ((d + 1) * 1_000_000m);
            bars.Add(Daily("SPY", day, price + 0.2m, price + 0.3m, price - 0.2m, price, vol));
        }

        var yellowTime = ToDecisionUtc(NextWeekday(day));
        var yellow = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, yellowTime);
        Assert.Equal(MarketTrafficLightState.Yellow, yellow.Light);
        Assert.Equal(4, yellow.ActiveDistributionDays);
        Assert.Equal(0.50m, yellow.RiskScale);

        // Inject 2 more distribution days (total 6) -> Red (0.0x).
        for (var d = 0; d < 2; d++)
        {
            day = NextWeekday(day);
            price *= 0.995m;
            var vol = 15_000_000m + ((d + 1) * 1_000_000m);
            bars.Add(Daily("SPY", day, price + 0.2m, price + 0.3m, price - 0.2m, price, vol));
        }

        var redTime = ToDecisionUtc(NextWeekday(day));
        var red = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, redTime);
        Assert.Equal(MarketTrafficLightState.Red, red.Light);
        Assert.Equal(6, red.ActiveDistributionDays);
        Assert.Equal(0m, red.RiskScale);

        // A +8.5% rally from the 6th distribution day close clears +5% above ALL 6 prior distribution closes -> Green (0 dist days).
        day = NextWeekday(day);
        price *= 1.085m;
        bars.Add(Daily("SPY", day, price - 1m, price + 0.5m, price - 1.5m, price, 18_000_000m));
        var recoveredTime = ToDecisionUtc(NextWeekday(day));
        var recovered = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, recoveredTime);
        Assert.Equal(MarketTrafficLightState.Green, recovered.Light);
        Assert.Equal(0, recovered.ActiveDistributionDays);
        Assert.Equal(1.0m, recovered.RiskScale);
    }

    /// <summary>A distribution session remains active for the next 24 trading sessions and expires on the 25th.</summary>
    [Fact]
    public void MarketTrafficLight_ExpiresDistributionBySessionCountWithoutRally()
    {
        var rules = MarketGateRules.Default;
        var bars = BuildBullishSeries("SPY", 115, distDaysAtEnd: 1);
        var distribution = bars[^1];
        var day = DateOnly.FromDateTime(distribution.Timestamp.UtcDateTime);
        for (var i = 1; i <= 25; i++)
        {
            day = NextWeekday(day);
            bars.Add(Daily("SPY", day, distribution.Close, distribution.High, distribution.Low, distribution.Close, distribution.Volume));
        }

        var calendar = RegimeCalendarBuilder.Build(bars, 50, marketGate: rules, benchmarkSymbol: "SPY");
        var twentyFourthDay = DateOnly.FromDateTime(bars[^2].Timestamp.UtcDateTime);
        var before = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(day));
        Assert.Equal(twentyFourthDay, before.AsOfSession);
        Assert.Equal(1, before.ActiveDistributionDays);
        Assert.Equal(before, calendar.TrafficLightAt(ToDecisionUtc(day)));
        var after = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(day)));
        Assert.Equal(day, after.AsOfSession);
        Assert.Equal(0, after.ActiveDistributionDays);
        Assert.Equal(after, calendar.TrafficLightAt(ToDecisionUtc(NextWeekday(day))));
    }

    /// <summary>
    /// Verifies the Follow-Through Day (FTD) state machine: below 50-SMA stays Red until Day >= 4 rallies >= +1.25%
    /// on higher volume (shifting to Yellow pilot risk 0.50x), undercutting Day 1 low invalidates the FTD back to Red,
    /// and reclaiming 50-SMA then later losing 50-SMA resets the prior FTD cycle.
    /// </summary>
    [Fact]
    public void MarketTrafficLight_FollowThroughDayTriggersInvalidatesAndGraduatesCleanly()
    {
        var rules = MarketGateRules.Default;
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2026, 1, 2);

        // 110 flat sessions at 100, so the fixed 110-session light window is full before the correction.
        for (var i = 0; i < 110; i++)
        {
            day = NextWeekday(day);
            bars.Add(Daily("SPY", day, 100m, 100.5m, 99.5m, 100m, 10_000_000m));
        }

        // Sharp correction to 85 (well below 50-SMA).
        for (var i = 0; i < 5; i++)
        {
            day = NextWeekday(day);
            var c = 97m - (i * 3m);
            bars.Add(Daily("SPY", day, c + 1m, c + 1.5m, c - 1m, c, 15_000_000m));
        }

        Assert.Equal(MarketTrafficLightState.Red,
            MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(day))).Light);

        // Rally Day 1 (up close at 86, Day 1 low = 84.5), Days 2-3 hold above 84.5.
        day = NextWeekday(day);
        bars.Add(Daily("SPY", day, 85m, 86.5m, 84.5m, 86m, 12_000_000m)); // Day 1
        day = NextWeekday(day);
        bars.Add(Daily("SPY", day, 86m, 87m, 85.2m, 86.4m, 11_000_000m)); // Day 2
        day = NextWeekday(day);
        bars.Add(Daily("SPY", day, 86.4m, 87m, 85.5m, 86.2m, 10_000_000m)); // Day 3 (still Red before Day 4)
        Assert.Equal(MarketTrafficLightState.Red,
            MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(day))).Light);

        // Rally Day 4: +2.0% gain on higher volume (14M > 10M) while still below 50-SMA -> FTD active -> Yellow (0.50x)!
        day = NextWeekday(day);
        bars.Add(Daily("SPY", day, 86.5m, 88.2m, 86.3m, 88.0m, 14_000_000m)); // Day 4 FTD
        var ftdSnap = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(day)));
        Assert.True(ftdSnap.HasActiveFollowThroughDay);
        Assert.False(ftdSnap.AboveSma);
        Assert.Equal(MarketTrafficLightState.Yellow, ftdSnap.Light);
        Assert.Equal(0.50m, ftdSnap.RiskScale);

        // Undercutting Day 1 low (84.0 < 84.5) kills the FTD back to Red.
        var undercutBars = new List<OhlcvBar>(bars);
        var undercutDay = NextWeekday(day);
        undercutBars.Add(Daily("SPY", undercutDay, 87m, 87.2m, 84.0m, 84.2m, 16_000_000m));
        var failedSnap = MarketTrafficLightEvaluator.EvaluateAt("SPY", undercutBars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(undercutDay)));
        Assert.False(failedSnap.HasActiveFollowThroughDay);
        Assert.Equal(MarketTrafficLightState.Red, failedSnap.Light);

        // Continuing from FTD: reclaim 50-SMA -> Green; later drop back below 50-SMA -> Red (prior FTD does NOT linger forever).
        day = NextWeekday(day);
        bars.Add(Daily("SPY", day, 99m, 102m, 98.5m, 101.5m, 15_000_000m));
        var graduated = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(day)));
        Assert.Equal(MarketTrafficLightState.Green, graduated.Light);

        day = NextWeekday(day);
        bars.Add(Daily("SPY", day, 98m, 98.5m, 95m, 95.5m, 14_000_000m));
        var freshCorrection = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, ToDecisionUtc(NextWeekday(day)));
        Assert.False(freshCorrection.HasActiveFollowThroughDay);
        Assert.Equal(MarketTrafficLightState.Red, freshCorrection.Light);
    }

    /// <summary>
    /// Review finding (21 Dec 2026): the follow-through-day state used to carry forward from the start of whatever history
    /// a caller loaded, so a paper decision (about 110 sessions) and a backtest calendar (years) could disagree in a long
    /// correction. Every path must now compute the light from the same fixed trailing window. A follow-through day 45
    /// sessions back is inside the window (Yellow, half size); one 75 sessions back is outside it (Red), on every path.
    /// </summary>
    [Theory]
    [InlineData(45, MarketTrafficLightState.Yellow)]
    [InlineData(75, MarketTrafficLightState.Red)]
    public void MarketTrafficLight_SameLightWhateverHistoryTheCallerLoaded(int sessionsSinceFtd, MarketTrafficLightState expected)
    {
        var rules = MarketGateRules.Default;
        var regime = new RegimeRules("SPY", RegimeRules.MarketTrafficLight, 50, MarketGate: rules);
        var bars = BuildCorrectionWithFollowThroughDay(sessionsSinceFtd);
        var lastDay = DateOnly.FromDateTime(bars[^1].Timestamp.UtcDateTime);
        var decision = ToDecisionUtc(NextWeekday(lastDay));
        var schedules = BuildWeekdaySchedules(DateOnly.FromDateTime(bars[0].Timestamp.UtcDateTime), NextWeekday(lastDay));
        var paperLength = bars.TakeLast(regime.RequiredCloses).ToList();

        var fullHistory = MarketTrafficLightEvaluator.EvaluateAt("SPY", bars, 50, 0, false, rules, decision, schedules);
        var paperHistory = MarketTrafficLightEvaluator.EvaluateAt("SPY", paperLength, 50, 0, false, rules, decision, schedules);
        var backtest = RegimeCalendarBuilder.Build(bars, 50, 0, schedules, false, false, rules, "SPY").EntryDecisionFor(decision, "AAPL");
        var paper = RegimeGateService.Evaluate(regime, paperLength, decision, schedules: schedules);

        Assert.Equal(expected, fullHistory.Light);
        Assert.False(fullHistory.AboveSma);
        Assert.Equal(fullHistory, paperHistory);
        Assert.Equal(fullHistory, backtest.TrafficLight);
        Assert.Equal(backtest, paper);
        Assert.Equal(MarketTrafficLightState.Red, MarketTrafficLightEvaluator.EvaluateAt(
            "SPY", paperLength.Skip(1).ToList(), 50, 0, false, rules, decision, schedules).Light);
    }

    /// <summary>
    /// Regression test for the P0 historical-revision parity finding: when a Tuesday benchmark bar is revised on
    /// Thursday (KnownAtUtc = Thursday), Wednesday's decision MUST still see Tuesday's original bar (never Thursday's
    /// revision or a dropped Tuesday), and the calendar, live/paper gate and Desk must select the same known evidence.
    /// </summary>
    [Fact]
    public void MarketTrafficLight_RevisedHistoricalBarPreservesPointInTimeParityBetweenBacktestAndLive()
    {
        var rules = MarketGateRules.Default with { YellowMinDistributionDays = 1, RedMinDistributionDays = 2 };
        var regime = new RegimeRules("SPY", RegimeRules.MarketTrafficLight, 10, MarketGate: rules);
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2026, 3, 2);

        // 75 clean rising sessions at 80..154, ending Monday (the fixed light window for a 10-day average is 70).
        for (var i = 0; i < 75; i++)
        {
            day = NextWeekday(day);
            var close = 80m + i;
            bars.Add(Daily("SPY", day, close - 0.3m, close + 0.3m, close - 0.4m, close, 10_000_000m));
        }

        // Tuesday: originally reported at 155, Green and with no distribution day.
        var tuesday = NextWeekday(day);
        var wednesday = NextWeekday(tuesday);
        var thursday = NextWeekday(wednesday);
        var friday = NextWeekday(thursday);

        bars.Add(Daily("SPY", tuesday, 154.5m, 155.5m, 154m, 155m, 10_000_000m, knownAtUtc: ToDecisionUtc(wednesday)));
        bars.Add(Daily("SPY", wednesday, 155m, 156.5m, 154.8m, 156m, 10_000_000m, knownAtUtc: ToDecisionUtc(thursday)));
        // Thursday's revision makes Tuesday a distribution day. Thursday itself adds one more distribution day.
        var thursdayRevisionKnownUtc = ToDecisionUtc(thursday).AddHours(4);
        bars.Add(Daily("SPY", tuesday, 154.5m, 155.5m, 149m, 150m, 15_000_000m, knownAtUtc: thursdayRevisionKnownUtc));
        bars.Add(Daily("SPY", thursday, 156m, 156.5m, 154m, 155m, 12_000_000m, knownAtUtc: ToDecisionUtc(friday)));

        // Match native SIP/all daily evidence at New York midnight, with a continuous synthetic weekday schedule.
        bars = bars.Select(AsDeskBenchmarkBar).ToList();
        var schedules = BuildWeekdaySchedules(new DateOnly(2026, 3, 2), friday);
        var calendar = RegimeCalendarBuilder.Build(bars, regime.SmaPeriod, 0, schedules, false, false, rules, "SPY");
        var strategy = LoadMinerviniV1() with { Regime = regime };
        var benchmarks = new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["SPY"] = bars };

        // On Wednesday decision time (before Thursday's revision arrived): BOTH backtest calendar and live gate MUST see Green!
        var wedDecisionUtc = ToDecisionUtc(wednesday);
        var backtestWed = calendar.EntryDecisionFor(wedDecisionUtc, "AAPL");
        var liveWed = RegimeGateService.Evaluate(regime, bars, wedDecisionUtc, schedules: schedules);
        Assert.Null(backtestWed.Rejection);
        Assert.Equal(MarketTrafficLightState.Green, backtestWed.TrafficLight!.Light);
        Assert.Equal(tuesday, backtestWed.TrafficLight.AsOfSession);
        Assert.Equal(0, backtestWed.TrafficLight.ActiveDistributionDays);
        Assert.Equal(liveWed, backtestWed);
        Assert.Equal(155m, MarketTrafficLightEvaluator.SelectKnownSessionBars(bars, wedDecisionUtc, schedules)[^1].Close);
        var deskWed = StockStrategyEvidenceLoader.ResolveRegime(strategy, benchmarks, schedules, wedDecisionUtc, null, null, out var missingWed);
        Assert.Null(missingWed);
        Assert.True(deskWed!.IsEligible);

        // On Friday decision time (after Thursday's revision arrived): BOTH backtest calendar and live gate MUST see Red!
        var friDecisionUtc = ToDecisionUtc(friday);
        var backtestFri = calendar.EntryDecisionFor(friDecisionUtc, "AAPL");
        var liveFri = RegimeGateService.Evaluate(regime, bars, friDecisionUtc, schedules: schedules);
        Assert.Equal(MarketTrafficLightEvaluator.MarketRedReason, backtestFri.Rejection);
        Assert.Equal(MarketTrafficLightState.Red, backtestFri.TrafficLight!.Light);
        Assert.Equal(thursday, backtestFri.TrafficLight.AsOfSession);
        Assert.Equal(2, backtestFri.TrafficLight.ActiveDistributionDays);
        Assert.Equal(liveFri, backtestFri);
        Assert.Equal(150m, MarketTrafficLightEvaluator.SelectKnownSessionBars(bars, friDecisionUtc, schedules)[^3].Close);
        var withoutRevision = RegimeGateService.Evaluate(regime, bars.Where(bar => bar.KnownAtUtc != thursdayRevisionKnownUtc).ToArray(),
            friDecisionUtc, schedules: schedules);
        Assert.Equal(MarketTrafficLightState.Yellow, withoutRevision.TrafficLight!.Light);
        Assert.Equal(1, withoutRevision.TrafficLight.ActiveDistributionDays);
        var deskFri = StockStrategyEvidenceLoader.ResolveRegime(strategy, benchmarks, schedules, friDecisionUtc, null, null, out var missingFri);
        Assert.Null(missingFri);
        Assert.False(deskFri!.IsEligible);
        Assert.Contains(MarketTrafficLightEvaluator.MarketRedReason, deskFri.EvidenceJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies SPY + QQQ Traffic Light parity: Nasdaq stocks take Math.Min(SPY scale, QQQ scale) and refuse if QQQ is Red,
    /// while NYSE stocks only evaluate SPY.
    /// </summary>
    [Fact]
    public void MarketTrafficLight_CombinesSpyAndQqqRiskScaleForNasdaqStocks()
    {
        var rules = MarketGateRules.Default;
        var spyBars = BuildBullishSeries("SPY", 115, distDaysAtEnd: 0); // Green (1.0x)
        var qqqBars = BuildBullishSeries("QQQ", 115, distDaysAtEnd: 4); // Yellow (0.50x)
        var decisionUtc = ToDecisionUtc(DateOnly.FromDateTime(spyBars[^1].Timestamp.UtcDateTime).AddDays(3));

        var exchanges = new Dictionary<string, string> { ["NVDA"] = RegimeRules.NasdaqExchange, ["JPM"] = "NYSE" };
        var spyCal = RegimeCalendarBuilder.Build(spyBars, 50, 0, null, false, false, rules, "SPY");
        var qqqCal = RegimeCalendarBuilder.Build(qqqBars, 50, 0, null, false, false, rules, "QQQ");
        var combined = spyCal.WithNasdaqHomeMarket(qqqCal, exchanges);

        var nvda = combined.EntryDecisionFor(decisionUtc, "NVDA");
        var jpm = combined.EntryDecisionFor(decisionUtc, "JPM");

        Assert.Null(nvda.Rejection);
        Assert.Equal(0.50m, nvda.RiskScale);
        Assert.Equal(MarketTrafficLightState.Green, nvda.TrafficLight!.Light);
        Assert.Equal(MarketTrafficLightState.Yellow, nvda.NasdaqTrafficLight!.Light);

        Assert.Null(jpm.Rejection);
        Assert.Equal(1.0m, jpm.RiskScale);

        var qqqRedBars = BuildBullishSeries("QQQ", 60, distDaysAtEnd: 6);
        var qqqRedCal = RegimeCalendarBuilder.Build(qqqRedBars, 50, marketGate: rules, benchmarkSymbol: "QQQ");
        var combinedRed = spyCal.WithNasdaqHomeMarket(qqqRedCal, exchanges);
        var regime = new RegimeRules("SPY", RegimeRules.MarketTrafficLight, 50, NasdaqListingBenchmark: "QQQ", MarketGate: rules);
        var refused = combinedRed.EntryDecisionFor(decisionUtc, "NVDA");
        Assert.Equal(MarketTrafficLightEvaluator.NasdaqMarketRedReason, refused.Rejection);
        Assert.Equal(0m, refused.RiskScale);
        Assert.Equal(MarketTrafficLightState.Red, refused.NasdaqTrafficLight!.Light);
        Assert.Equal(refused, RegimeGateService.Evaluate(regime, spyBars, decisionUtc, "NASDAQ", nasdaqHomeMarketBars: qqqRedBars));
        Assert.Equal(jpm, combinedRed.EntryDecisionFor(decisionUtc, "JPM"));
    }

    /// <summary>
    /// Verifies Minervini VCP v2 primitives: ATR(5)/ATR(20) contraction, VDU(5/50), 3-stage progressive contraction,
    /// heavy-red-pause veto, max pivot extension anti-chase cap, and tighter breakout-bar-low structural stop floor.
    /// </summary>
    [Fact]
    public void MinerviniVcpV2_EnforcesContractionVduRedBarVetoExtensionCapAndTightStop()
    {
        var baseStrategy = LoadMinerviniV1();
        var v2Rules = new VcpContractionRules(
            BaseLookbackBars: 65,
            TightWindowBars: 8,
            MaxBaseDepthPct: 35m,
            MaxTightRangePct: 10m,
            MaxContractionRatio: 0.60m,
            MaxDryUpVolumeRatio: 0.85m,
            MaxStopPct: 8m,
            MaxAtrContractionRatio: 0.75m,
            MaxVduVolumeRatio5Vs50: 0.70m,
            RequireProgressiveContractions: true,
            MaxHeavyRedPauseBars: 0,
            HeavyRedVolumeRatio: 1.25m,
            MaxPivotExtensionPct: 4.0m,
            UseBreakoutBarLowStopFloor: true);
        var v2Strategy = baseStrategy with { EntryRules = baseStrategy.EntryRules with { VcpContraction = v2Rules } };

        var bars = BuildCleanProgressiveVcpBars();
        var snaps = bars.Select(b => Snap(b.Close, sma50: 85m, rvol: 1.8m, ts: b.Timestamp)).ToList();
        var breakoutIndex = bars.Count - 1;
        var generator = new SignalGenerator();

        // 1. Clean 3-stage progressive VCP breakout passes and applies tighter breakout-bar-low stop floor.
        var ok = generator.CreateTradeSignal(v2Strategy, bars, snaps, breakoutIndex)!;
        Assert.True(ok.IsVcpContractionBreakout, $"Expected VCP v2 breakout; got {ok.VcpContractionRejectionDetail}");
        Assert.NotNull(ok.SetupPivotPrice);
        Assert.NotNull(ok.SetupPivotExtensionPct);
        Assert.True(ok.SetupPivotExtensionPct <= 4.0m);
        // Tight low is 96.5, breakout bar low is 99.0, tightHigh * 0.985 = 98.5 -> floor raises stop to 98.5!
        Assert.Equal(98.5m, ok.SetupStructuralStopPrice);

        // 2. Over-extended breakout close (+6% above pivot 100) is rejected by MaxPivotExtensionPct (4.0%).
        var extended = bars.ToList();
        extended[breakoutIndex] = extended[breakoutIndex] with { High = 107m, Close = 106m };
        var extSnaps = extended.Select(b => Snap(b.Close, sma50: 85m, rvol: 1.8m, ts: b.Timestamp)).ToList();
        var extResult = generator.CreateTradeSignal(v2Strategy, extended, extSnaps, breakoutIndex)!;
        Assert.False(extResult.IsVcpContractionBreakout);
        Assert.Equal("pivot_extension_exceeds_maximum", extResult.VcpContractionRejectionDetail);

        // 3. Heavy red selling bar inside the tight pause (bar index-6, outside final 5-bar VDU) vetoes the setup (PDF Figure 6).
        var heavyRed = bars.ToList();
        var pauseBarIdx = breakoutIndex - 6;
        heavyRed[pauseBarIdx] = heavyRed[pauseBarIdx] with
        {
            Open = 99.5m,
            High = 99.6m,
            Low = 97.5m,
            Close = 97.6m,
            Volume = 1_500_000m // > 1.25x Vol50 while keeping 8-bar average <= 0.85x and final 5-bar VDU <= 0.70x
        };
        var redSnaps = heavyRed.Select(b => Snap(b.Close, sma50: 85m, rvol: 1.8m, ts: b.Timestamp)).ToList();
        var redResult = generator.CreateTradeSignal(v2Strategy, heavyRed, redSnaps, breakoutIndex)!;
        Assert.False(redResult.IsVcpContractionBreakout);
        Assert.Equal("heavy_red_selling_bars_in_pause", redResult.VcpContractionRejectionDetail);

        // 4. Heavy volume in the final 5-bar VDU window triggers vdu_5d_volume_not_dried_up.
        var highVdu = bars.ToList();
        highVdu[breakoutIndex - 2] = highVdu[breakoutIndex - 2] with { Volume = 2_000_000m };
        var vduSnaps = highVdu.Select(b => Snap(b.Close, sma50: 85m, rvol: 1.8m, ts: b.Timestamp)).ToList();
        var vduResult = generator.CreateTradeSignal(v2Strategy, highVdu, vduSnaps, breakoutIndex)!;
        Assert.False(vduResult.IsVcpContractionBreakout);
        Assert.Equal("vdu_5d_volume_not_dried_up", vduResult.VcpContractionRejectionDetail);

        // 5. A middle-stage lower low breaks progressive contraction, while the two-stage tight/base ratio still passes.
        var brokenProgression = bars.ToList();
        var middleIdx = breakoutIndex - v2Rules.BaseLookbackBars + 30;
        brokenProgression[middleIdx] = brokenProgression[middleIdx] with { Low = 79m };
        var progressionResult = generator.CreateTradeSignal(v2Strategy, brokenProgression, snaps, breakoutIndex)!;
        Assert.False(progressionResult.IsVcpContractionBreakout);
        Assert.Equal("progressive_contraction_not_confirmed", progressionResult.VcpContractionRejectionDetail);
        var withoutProgression = v2Strategy with { EntryRules = v2Strategy.EntryRules with
            { VcpContraction = v2Rules with { RequireProgressiveContractions = false } } };
        Assert.True(generator.CreateTradeSignal(withoutProgression, brokenProgression, snaps, breakoutIndex)!.IsVcpContractionBreakout);

        // 6. Wide daily ranges inside the otherwise valid tight pivot fail ATR(5)/ATR(20) independently of base geometry.
        var highAtr = bars.ToList();
        for (var i = breakoutIndex - 5; i < breakoutIndex; i++)
            highAtr[i] = highAtr[i] with { High = 100m, Low = 96.5m };
        var highAtrResult = generator.CreateTradeSignal(v2Strategy, highAtr, snaps, breakoutIndex)!;
        Assert.False(highAtrResult.IsVcpContractionBreakout);
        Assert.Equal("atr_contraction_ratio_exceeds_maximum", highAtrResult.VcpContractionRejectionDetail);
        var withoutAtr = v2Strategy with { EntryRules = v2Strategy.EntryRules with
            { VcpContraction = v2Rules with { MaxAtrContractionRatio = null } } };
        Assert.True(generator.CreateTradeSignal(withoutAtr, highAtr, snaps, breakoutIndex)!.IsVcpContractionBreakout);
    }

    /// <summary>
    /// Verifies O'Neil CAN SLIM base detection across Cup-with-Handle (upper-half vs lower-half handle rejection),
    /// Double Bottom "W" (middle-peak buy pivot below left peak), Flat Base, and pattern precedence fallback
    /// when Cup-with-Handle fails breakout validation but another pattern qualifies.
    /// </summary>
    [Fact]
    public void OneilBaseDetector_MatchesCupDoubleBottomFlatBaseRejectsLowerHandleAndFallsThroughOnFailedBreakout()
    {
        var baseStrategy = LoadMinerviniV1();
        var oneilRules = new OneilBaseBreakoutRules();
        var strategy = baseStrategy with
        {
            EntryRules = baseStrategy.EntryRules with
            {
                SetupType = OneilBaseBreakoutRules.SetupType,
                VcpContraction = null,
                OneilBase = oneilRules
            }
        };

        // 1. Valid Cup-with-Handle (prior +40% uptrend, 22% U-shaped cup, 8-bar upper-half handle, +2% breakout).
        var (cupBars, cupSnaps) = BuildCupWithHandleBars(handleInLowerHalf: false);
        var cupEval = OneilBaseDetector.Evaluate(strategy, cupBars, cupSnaps, cupBars.Count - 1);
        Assert.True(cupEval.IsBreakout, $"Expected Cup-with-Handle breakout; got {cupEval.RejectionDetail}");
        Assert.Equal(OneilBaseDetector.CupWithHandlePattern, cupEval.Pattern);
        Assert.NotNull(cupEval.PivotPrice);
        Assert.True(cupEval.PivotExtensionPct <= 5.0m);

        // A shallower rounded base passes as a saucer with an upper-half quiet handle.
        var (saucerBars, saucerSnaps) = BuildCupWithHandleBars(handleInLowerHalf: false, cupBottom: 90m);
        var saucerEval = OneilBaseDetector.Evaluate(strategy, saucerBars, saucerSnaps, saucerBars.Count - 1);
        Assert.True(saucerEval.IsBreakout, $"Expected Saucer-with-Handle breakout; got {saucerEval.RejectionDetail}");
        Assert.Equal(OneilBaseDetector.SaucerWithHandlePattern, saucerEval.Pattern);

        // 2. Lower-half handle (PDF Figure 6 failure sign) is explicitly rejected.
        var (lowHandleBars, lowHandleSnaps) = BuildCupWithHandleBars(handleInLowerHalf: true);
        var lowHandleEval = OneilBaseDetector.Evaluate(strategy, lowHandleBars, lowHandleSnaps, lowHandleBars.Count - 1);
        Assert.False(lowHandleEval.IsBreakout);
        Assert.Equal("handle_in_lower_half_of_base", lowHandleEval.RejectionDetail);

        // 3. Double Bottom "W": left peak = 100, first low = 80, middle peak = 93, second low = 78.5 (undercut),
        // breakout bar closes at 95 (above middle peak 93, STILL below left peak 100!).
        var (wBars, wSnaps) = BuildDoubleBottomBars();
        var wEval = OneilBaseDetector.Evaluate(strategy, wBars, wSnaps, wBars.Count - 1);
        Assert.True(wEval.IsBreakout, $"Expected Double Bottom W breakout; got {wEval.RejectionDetail}");
        Assert.Equal(OneilBaseDetector.DoubleBottomPattern, wEval.Pattern);
        Assert.Equal(93m, wEval.PivotPrice);

        // 4. Flat Base (>= 25 bars, <= 15% depth, +40% prior uptrend, right-side VDU).
        var (flatBars, flatSnaps) = BuildFlatBaseBars();
        var flatEval = OneilBaseDetector.Evaluate(strategy, flatBars, flatSnaps, flatBars.Count - 1);
        Assert.True(flatEval.IsBreakout, $"Expected Flat Base breakout; got {flatEval.RejectionDetail}");
        Assert.Equal(OneilBaseDetector.FlatBasePattern, flatEval.Pattern);

        // 5. A valid cup geometry has an overextended pivot, while the flat-base pivot on the same bar is valid.
        var (fallbackBars, fallbackSnaps) = BuildCupFailingBreakoutWithValidFlatBaseFallback();
        var fallbackStrategy = strategy with
        {
            EntryRules = strategy.EntryRules with
            {
                OneilBase = oneilRules with { HandleMaxBars = 16, MaxHeavyRedPauseBars = null, EnableDoubleBottom = false }
            }
        };
        var cupOnly = fallbackStrategy with { EntryRules = fallbackStrategy.EntryRules with
            { OneilBase = fallbackStrategy.EntryRules.OneilBase! with { EnableFlatBase = false } } };
        var cupOnlyEval = OneilBaseDetector.Evaluate(cupOnly, fallbackBars, fallbackSnaps, fallbackBars.Count - 1);
        Assert.False(cupOnlyEval.IsBreakout);
        Assert.Equal("pivot_extension_exceeds_maximum", cupOnlyEval.RejectionDetail);
        var fallbackEval = OneilBaseDetector.Evaluate(fallbackStrategy, fallbackBars, fallbackSnaps, fallbackBars.Count - 1);
        Assert.True(fallbackEval.IsBreakout, $"Expected pattern fallback to Flat Base; got {fallbackEval.RejectionDetail}");
        Assert.Equal(OneilBaseDetector.FlatBasePattern, fallbackEval.Pattern);
    }

    /// <summary>
    /// Verifies institutional winner-hold exits in TechnicalExecutionEngine:
    /// 1) 50-SMA floor holds light-volume single dip, exits on heavy-volume break or 2 consecutive closes below SMA50;
    /// 2) Stale-trade exit closes laggards &lt; +0.5R at bar 15 while keeping trend winners &gt;= +0.5R;
    /// 3) Breakeven profit-protect stop ratchets stop to entry + offset*1R once peak profit reaches BreakevenActivationR.
    /// </summary>
    [Fact]
    public void WinnerHoldExits_EnforceSma50FloorStaleTradeAndBreakevenRatchet()
    {
        var baseStrategy = LoadMinerviniV1();
        var strategy = baseStrategy with
        {
            ExitRules = baseStrategy.ExitRules with
            {
                ExitOnCloseBelowSma50 = true,
                RequireConfirmedSma50Exit = true,
                Sma50ExitMinVolumeVs50DayAverage = 1.25m,
                StaleTradeMaxHoldBars = 15,
                StaleTradeMinProfitR = 0.50m,
                BreakevenActivationR = 1.50m,
                BreakevenOffsetR = 0.10m,
                EnableAtrTrailingStop = false,
                MaxHoldBars = 90
            }
        };

        var engine = new TechnicalExecutionEngine();
        var entryUtc = new DateTimeOffset(2026, 6, 1, 13, 30, 0, TimeSpan.Zero);
        var nowUtc = entryUtc.AddDays(10);

        var prevAboveSma50 = Snap(105m, sma50: 100m, rvol: 0.90m);
        var lightDipBelowSma50 = Snap(99m, sma50: 100m, rvol: 0.80m);
        var heavyBreakBelowSma50 = Snap(99m, sma50: 100m, rvol: 1.50m);
        var secondDipBelowSma50 = Snap(98.5m, sma50: 100m, rvol: 0.85m);

        // Light-volume 1-day dip below SMA50 -> HOLD.
        Assert.Null(engine.GetTechnicalExitReason(strategy, lightDipBelowSma50, barsHeld: 5, previousSnapshot: prevAboveSma50));
        // Heavy-volume 1-day crack below SMA50 -> EXIT immediately.
        Assert.Equal("technical_exit_below_sma50_heavy_volume",
            engine.GetTechnicalExitReason(strategy, heavyBreakBelowSma50, barsHeld: 5, previousSnapshot: prevAboveSma50));
        // 2 consecutive closes below SMA50 even on light volume -> EXIT.
        Assert.Equal("technical_exit_below_sma50",
            engine.GetTechnicalExitReason(strategy, secondDipBelowSma50, barsHeld: 6, previousSnapshot: lightDipBelowSma50));

        // Stale-trade exit at bar 15: laggard (+0.2R) exits, winner (+1.2R) keeps compounding!
        var laggardSnap = Snap(101m, sma50: 95m, rvol: 1.0m); // (101-100)/5 = +0.2R < 0.5R
        var winnerSnap = Snap(106m, sma50: 95m, rvol: 1.0m);  // (106-100)/5 = +1.2R >= 0.5R
        Assert.Equal("stale_trade_exit",
            engine.GetTechnicalOrTimeExitReason(strategy, laggardSnap, barsHeld: 15, nowUtc, entryUtc, entryPrice: 100m, stopDistance: 5m));
        Assert.Null(
            engine.GetTechnicalOrTimeExitReason(strategy, winnerSnap, barsHeld: 15, nowUtc, entryUtc, entryPrice: 100m, stopDistance: 5m));
        // Boundaries: one bar before the limit the laggard still holds, and exactly +0.5R at the limit is not "below" it.
        Assert.Null(engine.GetTechnicalOrTimeExitReason(strategy, laggardSnap, barsHeld: 14, nowUtc, entryUtc, entryPrice: 100m, stopDistance: 5m));
        Assert.Null(engine.GetTechnicalOrTimeExitReason(strategy, Snap(102.5m, sma50: 95m, rvol: 1.0m), barsHeld: 15, nowUtc, entryUtc,
            entryPrice: 100m, stopDistance: 5m));

        // Breakeven profit-protect stop ratchet: below 1.5R keeps initial stop 95; at >= 1.5R (high 108) ratchets to 100 + 0.10*5 = 100.50!
        var notYet = engine.CalculateEffectiveStopLoss(strategy, winnerSnap, entryPrice: 100m, stopDistance: 5m,
            initialStopLossPrice: 95m, currentStopLossPrice: 95m, highestHighSinceEntry: 107m); // 1.4R
        Assert.Equal(95m, notYet);

        var ratcheted = engine.CalculateEffectiveStopLoss(strategy, winnerSnap, entryPrice: 100m, stopDistance: 5m,
            initialStopLossPrice: 95m, currentStopLossPrice: 95m, highestHighSinceEntry: 108m); // 1.6R >= 1.5R
        Assert.Equal(100.5m, ratcheted);
    }

    /// <summary>
    /// Review finding (21 Dec 2026): the 5% pivot-extension and 8% stop caps were checked only on the breakout close.
    /// They are re-checked at the actual fill price, so a gap up cannot fill far past the pivot with a wide stop.
    /// Pivot 100 and planned stop 93: a 101 fill passes; 105.5 is 5.5% above the pivot; 102 leaves the stop 8.8% away.
    /// </summary>
    [Theory]
    [InlineData(101.0, 100.0, null)]
    [InlineData(105.5, 100.0, OpeningGapEntryGuard.FillPivotExtensionExceededReason)]
    [InlineData(102.0, 100.0, OpeningGapEntryGuard.FillStopPctExceededReason)]
    [InlineData(101.0, null, OpeningGapEntryGuard.FillPivotMissingReason)]
    public void FillCaps_RecheckPivotExtensionAndStopWidthAtTheFill(double fill, double? pivot, string? expectedReason)
    {
        var baseStrategy = LoadMinerviniV1();
        var oneil = baseStrategy with
        {
            EntryRules = baseStrategy.EntryRules with
            {
                SetupType = OneilBaseBreakoutRules.SetupType,
                VcpContraction = null,
                OneilBase = new OneilBaseBreakoutRules()
            }
        };

        var reason = OpeningGapEntryGuard.GetFillCapRejectionReason(
            oneil, isShort: false, (decimal?)pivot, (decimal)fill, initialStopPrice: 93m);

        if (expectedReason is null) Assert.Null(reason);
        else Assert.StartsWith(expectedReason, reason);
        // VCP v1 declares no pivot-extension cap, so it has no fill caps and keeps its existing behavior.
        Assert.False(OpeningGapEntryGuard.HasFillCaps(baseStrategy));
        Assert.Null(OpeningGapEntryGuard.GetFillCapRejectionReason(baseStrategy, false, null, (decimal)fill, 93m));
    }

    /// <summary>
    /// The 50-day-average floor exit is long-only, so any strategy that can enter short (short, both, long_short with
    /// enable_short) is refused when it sets it; a long-only strategy is accepted.
    /// </summary>
    [Theory]
    [InlineData("short", true, true)]
    [InlineData("long_short", true, true)]
    [InlineData("both", true, true)]
    [InlineData("long_short", false, false)]
    [InlineData("long", false, false)]
    public void Sma50FloorExit_IsRefusedOnStrategiesThatCanEnterShort(string direction, bool enableShort, bool refused)
    {
        var v1 = LoadMinerviniV1();
        var strategy = v1 with
        {
            Direction = direction,
            EntryRules = v1.EntryRules with { EnableShort = enableShort },
            ExitRules = v1.ExitRules with { ExitOnCloseBelowSma50 = true }
        };
        var validate = () => strategy.ExitRules.ValidateWinnerHoldExits(strategy.AllowsShortEntries());
        if (refused) Assert.Throws<InvalidOperationException>(validate);
        else validate();
    }

    /// <summary>
    /// The heavy-volume test of the 50-day floor exit compares today's volume with the prior 50 sessions' mean volume
    /// (plan: 1.25x), not the 20-session median. At exactly 1.25x it exits; just below, or without 50 earlier sessions,
    /// it holds. With only the confirmed rule, one light close below the average holds and a second one exits.
    /// </summary>
    [Fact]
    public void Sma50FloorExit_MeasuresHeavyVolumeAgainstThe50DayAverage()
    {
        var baseStrategy = LoadMinerviniV1();
        var heavyOnly = baseStrategy with
        {
            ExitRules = baseStrategy.ExitRules with { ExitOnCloseBelowSma50 = true, Sma50ExitMinVolumeVs50DayAverage = 1.25m }
        };
        var engine = new TechnicalExecutionEngine();
        var above = Snap(105m, sma50: 100m, rvol: 1m);
        IndicatorSnapshot Below(decimal? average) => Snap(99m, sma50: 100m, rvol: 1m) with { AverageVolume50 = average };

        Assert.Equal("technical_exit_below_sma50_heavy_volume",
            engine.GetTechnicalExitReason(heavyOnly, Below(800_000m), barsHeld: 5, previousSnapshot: above));
        Assert.Null(engine.GetTechnicalExitReason(heavyOnly, Below(800_001m), barsHeld: 5, previousSnapshot: above));
        Assert.Null(engine.GetTechnicalExitReason(heavyOnly, Below(null), barsHeld: 5, previousSnapshot: above));

        var confirmedOnly = baseStrategy with
        {
            ExitRules = baseStrategy.ExitRules with { ExitOnCloseBelowSma50 = true, RequireConfirmedSma50Exit = true }
        };
        Assert.Null(engine.GetTechnicalExitReason(confirmedOnly, Below(1_000_000m), barsHeld: 5, previousSnapshot: above));
        Assert.Equal("technical_exit_below_sma50",
            engine.GetTechnicalExitReason(confirmedOnly, Below(1_000_000m), barsHeld: 6, previousSnapshot: Below(1_000_000m)));
    }

    /// <summary>
    /// A heavy red bar is a close below the prior close that drops at least 2.5% or closes in the bottom quarter of its
    /// range, on at least 1.5x the 50-day average volume (plan values).
    /// </summary>
    [Theory]
    [InlineData(97.0, 98.0, 96.0, 1_600_000, 1)]  // -3.0% on 1.6x
    [InlineData(99.0, 100.0, 98.0, 2_000_000, 0)] // -1.0%, closes mid-range
    [InlineData(99.0, 102.0, 98.5, 1_600_000, 1)] // -1.0%, closes in the bottom quarter
    [InlineData(97.0, 98.0, 96.0, 1_400_000, 0)]  // -3.0% on only 1.4x
    [InlineData(100.5, 101.0, 99.0, 3_000_000, 0)] // up close
    public void HeavyRedBar_UsesPlanDropAndVolumeThresholds(double close, double high, double low, double volume, int expected)
    {
        var previous = Daily("TEST", new DateOnly(2026, 6, 1), 100m, 100.5m, 99.5m, 100m, 1_000_000m);
        var bar = Daily("TEST", new DateOnly(2026, 6, 2), 100m, (decimal)high, (decimal)low, (decimal)close, (decimal)volume);
        Assert.Equal(expected, OneilBaseDetector.CountHeavyRedPauseBars([previous, bar], 1, 2, 1_000_000m, 1.5m, 2.5m));
    }

    /// <summary>
    /// The double bottom's two lows (80 and 78.5, 1.9% apart) must sit within the 3% tolerance and far enough apart;
    /// a 1% tolerance or a 60-session spacing rejects the same "W". The detector also refuses a history shorter than
    /// its declared requirement instead of quietly shortening its search.
    /// </summary>
    [Fact]
    public void OneilDoubleBottom_EnforcesLowTolerance_LowSpacing_AndFullHistory()
    {
        var baseStrategy = LoadMinerviniV1();
        StrategyDefinition WithRules(OneilBaseBreakoutRules rules) => baseStrategy with
        {
            EntryRules = baseStrategy.EntryRules with { SetupType = OneilBaseBreakoutRules.SetupType, VcpContraction = null, OneilBase = rules }
        };
        var doubleBottomOnly = new OneilBaseBreakoutRules(EnableFlatBase: false, EnableCupWithHandle: false);
        var (bars, snaps) = BuildDoubleBottomBars();

        Assert.True(OneilBaseDetector.Evaluate(WithRules(doubleBottomOnly), bars, snaps, bars.Count - 1).IsBreakout);
        Assert.Equal("double_bottom_second_leg_not_undercut_or_test", OneilBaseDetector.Evaluate(
            WithRules(doubleBottomOnly with { DoubleBottomLowsTolerancePct = 1m }), bars, snaps, bars.Count - 1).RejectionDetail);
        Assert.Equal("double_bottom_lows_too_close", OneilBaseDetector.Evaluate(
            WithRules(doubleBottomOnly with { DoubleBottomMinLowSpacingBars = 60 }), bars, snaps, bars.Count - 1).RejectionDetail);

        var required = doubleBottomOnly.RequiredHistoryBars;
        var exact = bars.TakeLast(required).ToList();
        Assert.True(OneilBaseDetector.Evaluate(WithRules(doubleBottomOnly), exact, snaps.TakeLast(required).ToList(), required - 1).IsBreakout);
        var shortHistory = bars.TakeLast(required - 1).ToList();
        Assert.Equal("insufficient_oneil_base_history", OneilBaseDetector.Evaluate(
            WithRules(doubleBottomOnly), shortHistory, snaps.TakeLast(required - 1).ToList(), required - 2).RejectionDetail);
    }

    /// <summary>
    /// Stale-trade and breakeven exits are computed from the assumed entry fill, so every replay that cannot know that fill
    /// in advance is refused: nonzero size-dependent impact, SIP trade replay, breakeven in decision-hour replay, and a
    /// published result whose actual portfolio fill differs from the assumed price or session.
    /// </summary>
    [Fact]
    public void ProgressExits_RefuseReplaysThatCannotKnowTheEntryFillInAdvance()
    {
        var run = new SimpleYamlReader().ReadBacktestRun(Path.Combine(Root, "configs", "backtest", "swing-backtest-profile.yaml"));
        var zeroImpact = run with { Portfolio = run.Portfolio with { ImpactBpsAtMaxParticipation = 0m } };
        var baseStrategy = LoadMinerviniV1();
        var stale = baseStrategy with { ExitRules = baseStrategy.ExitRules with { StaleTradeMaxHoldBars = 20, StaleTradeMinProfitR = 0.5m } };
        var breakeven = stale with { ExitRules = stale.ExitRules with { BreakevenActivationR = 1.5m } };

        BacktestRunner.RequireProgressExitPreconditions(zeroImpact, stale);
        Assert.Throws<NotSupportedException>(() => BacktestRunner.RequireProgressExitPreconditions(
            run with { Portfolio = run.Portfolio with { ImpactBpsAtMaxParticipation = 5m } }, stale));
        Assert.Throws<NotSupportedException>(() => BacktestRunner.ValidateFineExecutionPolicy(
            zeroImpact with { Engine = zeroImpact.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthSipPortfolioV1 } },
            null, stale));
        BacktestRunner.ValidateDecisionHourExitPolicy(zeroImpact, stale);
        Assert.Throws<NotSupportedException>(() => BacktestRunner.ValidateDecisionHourExitPolicy(zeroImpact, breakeven));

        // Pivot-extension and stop caps are checked on the open plus fixed slippage, so every replay whose fill can
        // differ from that price is refused: size-dependent impact, SIP replay and decision-hour replay.
        var capped = baseStrategy with
        {
            EntryRules = baseStrategy.EntryRules with
            {
                VcpContraction = baseStrategy.EntryRules.VcpContraction! with { MaxPivotExtensionPct = 5m }
            }
        };
        BacktestRunner.RequireFillCapPreconditions(zeroImpact, capped);
        BacktestRunner.RequireFillCapPreconditions(run with { Portfolio = run.Portfolio with { ImpactBpsAtMaxParticipation = 5m } }, baseStrategy);
        Assert.Throws<NotSupportedException>(() => BacktestRunner.RequireFillCapPreconditions(
            run with { Portfolio = run.Portfolio with { ImpactBpsAtMaxParticipation = 5m } }, capped));
        Assert.Throws<NotSupportedException>(() => BacktestRunner.RequireFillCapPreconditions(
            zeroImpact with { Engine = zeroImpact.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthSipPortfolioV1 } }, capped));
        Assert.Throws<NotSupportedException>(() => BacktestRunner.ValidateDecisionHourExitPolicy(zeroImpact, capped));

        var open = new DateTimeOffset(2026, 6, 1, 13, 30, 0, TimeSpan.Zero);
        var session = new DateOnly(2026, 6, 1);
        var candidate = new BacktestCandidateTrade("X", stale.StrategyName, "long", open, 100, 10, 300,
            open.AddDays(3), 100, "technical_exit", 90, CandidateId: "X-1");
        BacktestPortfolioFill Fill(decimal price, DateOnly day) => new("X-1", stale.StrategyId, "X", true, true, 10, price, 0m, open, day);
        BacktestRunner.RequireMatchingProgressExitFillBasis([candidate], _ => stale, [Fill(100m, session)]);
        Assert.Throws<InvalidDataException>(() => BacktestRunner.RequireMatchingProgressExitFillBasis([candidate], _ => stale, [Fill(100.5m, session)]));
        Assert.Throws<InvalidDataException>(() => BacktestRunner.RequireMatchingProgressExitFillBasis([candidate], _ => stale, [Fill(100m, session.AddDays(1))]));
    }

    /// <summary>
    /// The split-history guard must know how far back the O'Neil detector reads (and the 50-day floor exit, 51), so a frozen
    /// research screen whose split rule covers fewer sessions cannot feed them prices that straddle an unadjusted split.
    /// </summary>
    [Fact]
    public void SplitHistoryGuard_CoversTheOneilBaseSearchAndThe50DayExit()
    {
        // A 300-bar cup search plus the 65-bar prior uptrend (366 bars) is longer than every other rule of the strategy
        // (the 52-week range reads 252), so the guard must report exactly the detector's requirement.
        var v1 = LoadMinerviniV1();
        var rules = new OneilBaseBreakoutRules(CupMaxBars: 300);
        var oneil = v1 with
        {
            EntryRules = v1.EntryRules with { SetupType = OneilBaseBreakoutRules.SetupType, VcpContraction = null, OneilBase = rules }
        };
        Assert.Equal(366, rules.RequiredHistoryBars);
        Assert.Equal(366, BacktestRunner.LongestIndicatorLookback(oneil));
    }

    /// <summary>
    /// Verifies lossless YAML round-trip through RunConfigWriter.SerializeStrategyYaml and SimpleYamlReader.ReadStrategy
    /// for all market-gate, VCP v2, O'Neil base, and winner-hold exit fields, plus StrategySubscriptionPlan flags.
    /// </summary>
    [Fact]
    public void MinerviniOneilConfigRoundTrip_PreservesAllNewRulesAndSubscribesRequiredIndicators()
    {
        var baseStrategy = LoadMinerviniV1();
        var oneilStrategy = baseStrategy with
        {
            StrategyId = "technical.oneil-canslim",
            StrategyName = "O'Neil CAN SLIM Test",
            Regime = new RegimeRules(
                "SPY",
                RegimeRules.MarketTrafficLight,
                50,
                NasdaqListingBenchmark: "QQQ",
                MarketGate: new MarketGateRules(25, 0.20m, 5.0m, 4, 6, 0.50m, true, 4, 1.25m)),
            EntryRules = baseStrategy.EntryRules with
            {
                SetupType = OneilBaseBreakoutRules.SetupType,
                VcpContraction = null,
                OneilBase = new OneilBaseBreakoutRules(MaxPivotExtensionPct: 4.5m, MaxStopPct: 7.5m)
            },
            ExitRules = baseStrategy.ExitRules with
            {
                ExitOnCloseBelowSma50 = true,
                RequireConfirmedSma50Exit = true,
                Sma50ExitMinVolumeVs50DayAverage = 1.25m,
                StaleTradeMaxHoldBars = 20,
                StaleTradeMinProfitR = 0.50m,
                BreakevenActivationR = 1.50m,
                BreakevenOffsetR = 0.05m
            }
        };

        var yaml = RunConfigWriter.SerializeStrategyYaml(oneilStrategy);
        using var temp = new TemporaryFolder();
        var path = Path.Combine(temp.Path, "oneil-roundtrip.yaml");
        File.WriteAllText(path, yaml);

        var parsed = new SimpleYamlReader().ReadStrategy(path);
        Assert.Equal(oneilStrategy.Regime, parsed.Regime);
        Assert.Equal(oneilStrategy.EntryRules.OneilBase, parsed.EntryRules.OneilBase);
        Assert.Equal(oneilStrategy.ExitRules, parsed.ExitRules);

        var features = StrategySubscriptionPlan.ResolveFeatureSet(parsed);
        Assert.True(features.Flags.HasFlag(IndicatorFeatureFlags.Sma50));
        Assert.True(features.Flags.HasFlag(IndicatorFeatureFlags.AverageVolume50));
        Assert.True(features.RequiredLookbackBars >= 196);

        // The default veto must apply when the YAML omits its limit, and explicit null must survive serialization.
        File.WriteAllText(path, yaml.Replace("    max_heavy_red_pause_bars: 0", "", StringComparison.Ordinal));
        Assert.Equal(0, new SimpleYamlReader().ReadStrategy(path).EntryRules.OneilBase!.MaxHeavyRedPauseBars);
        var noRedVeto = oneilStrategy with { EntryRules = oneilStrategy.EntryRules with
            { OneilBase = oneilStrategy.EntryRules.OneilBase! with { MaxHeavyRedPauseBars = null } } };
        File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(noRedVeto));
        Assert.Equal(noRedVeto.EntryRules.OneilBase, new SimpleYamlReader().ReadStrategy(path).EntryRules.OneilBase);

        // VCP v2 fields must also survive the actual run-config writer and strategy reader.
        var v2Rules = new VcpContractionRules(MaxAtrContractionRatio: 0.75m, MaxVduVolumeRatio5Vs50: 0.70m,
            RequireProgressiveContractions: true, MaxHeavyRedPauseBars: 0, HeavyRedVolumeRatio: 1.25m,
            MaxPivotExtensionPct: 4.0m, UseBreakoutBarLowStopFloor: true);
        var v2Strategy = baseStrategy with { Regime = oneilStrategy.Regime, ExitRules = oneilStrategy.ExitRules,
            EntryRules = baseStrategy.EntryRules with { VcpContraction = v2Rules } };
        File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(v2Strategy));
        var parsedV2 = new SimpleYamlReader().ReadStrategy(path);
        Assert.Equal(v2Rules, parsedV2.EntryRules.VcpContraction);
        Assert.Equal(v2Strategy.Regime, parsedV2.Regime);
        Assert.Equal(v2Strategy.ExitRules, parsedV2.ExitRules);

        // Malformed traffic-light YAML must raise a concrete error instead of loading as an inactive regime.
        File.WriteAllText(path, yaml.Replace("  sma_period: 50", "  sma_period: 0", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => new SimpleYamlReader().ReadStrategy(path));
    }

    // Loads the active Minervini VCP v1 strategy as a clean baseline template for synthetic Phase 2 tests.
    private static StrategyDefinition LoadMinerviniV1() =>
        new SimpleYamlReader().ReadStrategy(Path.Combine(Root, "configs", "backtest", "strategies", "minervini-vcp.bt-v1.yaml"));

    // Builds a clean 3-stage progressive VCP (20% left -> 10% middle -> 3.5% tight 8-bar pivot) + breakout bar.
    private static List<OhlcvBar> BuildCleanProgressiveVcpBars()
    {
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2026, 1, 2);

        // 20 warmup bars.
        for (var i = 0; i < 20; i++)
        {
            day = NextWeekday(day);
            bars.Add(Daily("VCPX", day, 90m, 92m, 88m, 91m, 1_000_000m));
        }

        // Left outer half (28 bars): range 80..100 (20% depth), heavy volume 1.2M.
        for (var i = 0; i < 28; i++)
        {
            day = NextWeekday(day);
            var low = i == 10 ? 80m : 87m;
            var high = i == 0 ? 100m : 97m;
            bars.Add(Daily("VCPX", day, 92m, high, low, 93m, 1_200_000m));
        }

        // Middle outer half (29 bars): tighter range 90..99.5 (~9.5% depth), higher low >= 80, normal volume 900K.
        for (var i = 0; i < 29; i++)
        {
            day = NextWeekday(day);
            var low = i == 8 ? 90m : 93m;
            var high = i == 2 ? 99.5m : 98m;
            bars.Add(Daily("VCPX", day, 95m, high, low, 96m, 900_000m));
        }

        // Tight 8-bar pivot window: range 96.5..100.0 (3.5% range), dry-up volume 400K (well below 0.70x Vol50), small TR.
        for (var i = 0; i < 8; i++)
        {
            day = NextWeekday(day);
            var low = i == 3 ? 96.5m : 98.0m;
            var high = i == 5 ? 100.0m : 99.2m;
            bars.Add(Daily("VCPX", day, 98.4m, high, low, 98.8m, 400_000m));
        }

        // Breakout bar D: breaks above 100.0 to close 102.0 (+2.0% extension <= 4.0%), low = 99.0, strong volume 1.8M.
        day = NextWeekday(day);
        bars.Add(Daily("VCPX", day, 99.2m, 102.5m, 99.0m, 102.0m, 1_800_000m));
        return bars;
    }

    // Builds a rounded base at the requested depth, with a prior uptrend and a quiet upper- or lower-half handle.
    private static (List<OhlcvBar> Bars, List<IndicatorSnapshot> Snaps) BuildCupWithHandleBars(bool handleInLowerHalf, decimal cupBottom = 78m)
    {
        var (bars, day) = StartWithQuietHistory();

        // Prior uptrend: 60 bars rising smoothly from 65 to 100 (+53.8%).
        for (var i = 0; i < 60; i++)
        {
            day = NextWeekday(day);
            var p = 65m + (35m * i / 59m);
            bars.Add(Daily("CUPX", day, p - 0.5m, p + 0.5m, p - 0.8m, p, 1_000_000m));
        }

        // Left peak at 100, rounded decline to the chosen bottom, then recovery to 98.
        for (var i = 0; i < 40; i++)
        {
            day = NextWeekday(day);
            decimal p;
            if (i < 15) p = 100m - ((100m - cupBottom) * i / 14m);
            else if (i < 22) p = cupBottom + ((i - 15) % 2) * 0.5m;
            else p = cupBottom + ((98m - cupBottom) * (i - 21) / 18m);
            bars.Add(Daily("CUPX", day, p - 0.4m, p + 0.6m, p - 0.6m, p, 1_000_000m));
        }

        // 8-bar quiet handle: upper half (above the cup/saucer midpoint) vs lower half (81..86).
        var hHigh = handleInLowerHalf ? 86m : 98m;
        var hLow = handleInLowerHalf ? 81m : Math.Max(93m, Math.Ceiling((cupBottom + 100m) / 2m) + 1m);
        for (var i = 0; i < 8; i++)
        {
            day = NextWeekday(day);
            var c = (hHigh + hLow) / 2m;
            bars.Add(Daily("CUPX", day, c, i == 0 ? hHigh : c + 1m, i == 4 ? hLow : c - 1m, c, 450_000m));
        }

        // Breakout bar: closes +2% above handle high on strong volume.
        day = NextWeekday(day);
        var bClose = hHigh * 1.02m;
        bars.Add(Daily("CUPX", day, hHigh - 0.5m, bClose + 0.4m, hHigh - 1m, bClose, 1_800_000m));

        var snaps = bars.Select(b => Snap(b.Close, sma50: 80m, rvol: 1.5m, ts: b.Timestamp)).ToList();
        return (bars, snaps);
    }

    // Builds a synthetic O'Neil Double Bottom "W": prior +45% uptrend, left peak 100, first low 80, mid peak 93, undercut 78.5, breakout 95.
    private static (List<OhlcvBar> Bars, List<IndicatorSnapshot> Snaps) BuildDoubleBottomBars()
    {
        var (bars, day) = StartWithQuietHistory();

        // Prior uptrend: 60 bars from 68 to 100.
        for (var i = 0; i < 60; i++)
        {
            day = NextWeekday(day);
            var p = 68m + (32m * i / 59m);
            bars.Add(Daily("DBLX", day, p - 0.4m, p + 0.4m, p - 0.6m, p, 1_000_000m));
        }

        // Left peak = 100 (idx 60), leg 1 down to 80, rally to middle peak 93, leg 2 undercut to 78.5,
        // then crisp 4-bar right-side climb (84 -> 88 -> 90.5 -> 92.2) straight into middle-peak breakout (no 5-bar handle!).
        decimal[] shape =
        [
            100m, 98m, 95m, 92m, 89m, 86m, 84m, 82m, 81m, 80.5m, 80m, // down to 80
            82m, 84m, 86m, 88m, 89m, 90m, 91m, 92m, 92.5m, 93m,       // up to mid peak 93
            91m, 89m, 87m, 85m, 83m, 81.5m, 80m, 79.5m, 79m, 78.5m,   // undercut to 78.5
            84m, 88m, 90.5m, 92.2m                                     // crisp 4-bar right leg below mid peak 93
        ];
        for (var i = 0; i < shape.Length; i++)
        {
            day = NextWeekday(day);
            var p = shape[i];
            var vol = i >= shape.Length - 4 ? 500_000m : 1_000_000m;
            var high = p == 93m ? 93m : (p == 100m ? 100m : p + 0.3m);
            var low = p == 80m ? 80m : (p == 78.5m ? 78.5m : p - 0.3m);
            bars.Add(Daily("DBLX", day, p, high, low, p, vol));
        }

        // Breakout bar above middle peak 93 -> closes 95 (+2.15% above 93, pause low 88 -> stop 7.4% <= 8.0%).
        day = NextWeekday(day);
        bars.Add(Daily("DBLX", day, 92.5m, 95.5m, 92.2m, 95.0m, 1_800_000m));

        var snaps = bars.Select(b => Snap(b.Close, sma50: 85m, rvol: 1.5m, ts: b.Timestamp)).ToList();
        return (bars, snaps);
    }

    // Builds a synthetic O'Neil Flat Base (+45% prior advance, 30-bar sideways range 92..100 = 8% depth, quiet right side, breakout 102).
    private static (List<OhlcvBar> Bars, List<IndicatorSnapshot> Snaps) BuildFlatBaseBars()
    {
        var (bars, day) = StartWithQuietHistory();

        for (var i = 0; i < 60; i++)
        {
            day = NextWeekday(day);
            var p = 68m + (32m * i / 59m);
            bars.Add(Daily("FLTX", day, p - 0.4m, p + 0.4m, p - 0.6m, p, 1_000_000m));
        }

        for (var i = 0; i < 30; i++)
        {
            day = NextWeekday(day);
            var p = 96m + ((i % 4) - 1.5m);
            var high = i == 5 ? 100m : Math.Min(99.5m, p + 0.8m);
            var low = i == 12 ? 92m : Math.Max(95.5m, p - 0.8m);
            var vol = i >= 22 ? 450_000m : 950_000m;
            bars.Add(Daily("FLTX", day, p, high, low, p, vol));
        }

        day = NextWeekday(day);
        bars.Add(Daily("FLTX", day, 99.5m, 102.5m, 99.2m, 102.0m, 1_800_000m));

        var snaps = bars.Select(b => Snap(b.Close, sma50: 88m, rvol: 1.5m, ts: b.Timestamp)).ToList();
        return (bars, snaps);
    }

    // Builds a valid rounded base with an overextended 95.0 handle pivot and a valid 99.5 flat-base pivot on the same breakout.
    private static (List<OhlcvBar> Bars, List<IndicatorSnapshot> Snaps) BuildCupFailingBreakoutWithValidFlatBaseFallback()
    {
        var (bars, day) = StartWithQuietHistory();

        // Prior uptrend: 60 bars from 60 to 100 (+66%).
        for (var i = 0; i < 60; i++)
        {
            day = NextWeekday(day);
            var p = 60m + (40m * i / 59m);
            bars.Add(Daily("FLLX", day, p - 0.4m, p + 0.4m, p - 0.6m, p, 1_000_000m));
        }

        // Rounded dip (100 -> 88 -> 99.5 over 19 bars), followed by an upper-half quiet handle at 94.2..95.
        // Cup-with-Handle pivot = 95.0 -> breakout close 101.0 is +6.3% extended (> 5% cap, FAILS Cup-with-Handle!).
        // Meanwhile Flat Base (25 bars ending D-1, range 88..99.5 = 11.5% <= 15%) has pivot = 99.5 -> close 101.0 is +1.5% (VALID Flat Base!).
        for (var i = 0; i < 19; i++)
        {
            day = NextWeekday(day);
            var p = i < 7 ? 100m - (12m * i / 6m)
                : i < 12 ? 88.2m
                : 88.5m + (11m * (i - 11) / 8m);
            var high = i == 0 ? 100m : (i == 18 ? 99.5m : p + 0.3m);
            var low = i >= 7 && i < 12 ? 88.0m : p - 0.3m;
            bars.Add(Daily("FLLX", day, p, high, low, p, 950_000m));
        }

        // 16 upper-half bars at 94.2..95 give every tested handle length a 95 pivot and the flat base a valid stop.
        for (var i = 0; i < 16; i++)
        {
            day = NextWeekday(day);
            bars.Add(Daily("FLLX", day, 94.5m, 95m, 94.2m, 94.7m, 450_000m));
        }

        // Breakout bar closes at 101.0 (+6.3% above 95 handle -> Cup fails extension, +1.5% above 99.5 flat base -> Flat Base PASSES!).
        day = NextWeekday(day);
        bars.Add(Daily("FLLX", day, 96m, 101.5m, 95.8m, 101.0m, 1_800_000m));

        var snaps = bars.Select(b => Snap(b.Close, sma50: 85m, rvol: 1.5m, ts: b.Timestamp)).ToList();
        return (bars, snaps);
    }

    // Builds a rising bullish index series with an optional exact number of trailing distribution days.
    private static List<OhlcvBar> BuildBullishSeries(string symbol, int totalBars, int distDaysAtEnd)
    {
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2026, 1, 2);
        decimal price = 100m;
        for (var i = 0; i < totalBars - distDaysAtEnd; i++)
        {
            day = NextWeekday(day);
            price += 0.40m;
            bars.Add(Daily(symbol, day, price - 0.2m, price + 0.3m, price - 0.3m, price, 10_000_000m));
        }

        for (var d = 0; d < distDaysAtEnd; d++)
        {
            day = NextWeekday(day);
            price *= 0.996m;
            bars.Add(Daily(symbol, day, price + 0.2m, price + 0.3m, price - 0.2m, price, 12_000_000m + (d * 1_000_000m)));
        }

        return bars;
    }

    // Builds 150 rising sessions, a 40-session 1% daily decline on flat volume (no distribution days), an O'Neil rally
    // (Day 1 up close, Days 2-3 small gains, Day 4 +2% on higher volume = follow-through day), then sessionsSinceFtd
    // sessions drifting 0.02 lower with closes near the bar high, so no new rally Day 1, undercut or distribution day.
    private static List<OhlcvBar> BuildCorrectionWithFollowThroughDay(int sessionsSinceFtd)
    {
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2025, 1, 2);
        var price = 100m;
        void Add(decimal close, decimal low, decimal high, decimal volume)
        {
            day = NextWeekday(day);
            bars.Add(Daily("SPY", day, close, high, low, close, volume));
        }

        for (var i = 0; i < 150; i++) { price += 0.5m; Add(price, price - 0.3m, price + 0.3m, 10_000_000m); }
        for (var i = 0; i < 40; i++) { price = decimal.Round(price * 0.99m, 4); Add(price, price - 0.05m, price + 0.15m, 10_000_000m); }
        var day1Low = price - 0.2m;
        price += 0.5m; Add(price, day1Low, price + 0.1m, 10_000_000m);
        price += 0.3m; Add(price, price - 0.05m, price + 0.05m, 10_000_000m);
        price += 0.2m; Add(price, price - 0.05m, price + 0.05m, 10_000_000m);
        price = decimal.Round(price * 1.02m, 4); Add(price, price - 0.05m, price + 0.05m, 12_000_000m);
        for (var i = 0; i < sessionsSinceFtd; i++) { price -= 0.02m; Add(price, price - 0.01m, price + 0.05m, 10_000_000m); }
        return bars;
    }

    // Starts an O'Neil fixture with 150 quiet sessions at 30, far below every base, so the detector's full history
    // requirement (longest base search + prior-uptrend lookback) is met without adding a peak or low to the base itself.
    private static (List<OhlcvBar> Bars, DateOnly Day) StartWithQuietHistory()
    {
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2025, 1, 20);
        for (var i = 0; i < 150; i++)
        {
            day = NextWeekday(day);
            bars.Add(Daily("TEST", day, 30m, 30.2m, 29.8m, 30m, 1_000_000m));
        }

        return (bars, day);
    }

    // Converts a synthetic daily benchmark to the native New York midnight SIP/all representation used by the Desk.
    private static OhlcvBar AsDeskBenchmarkBar(OhlcvBar bar)
    {
        var local = bar.Timestamp.UtcDateTime.Date;
        var midnight = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return bar with
        {
            Timestamp = new DateTimeOffset(midnight, VixRegime.NewYorkTimeZone.GetUtcOffset(midnight)).ToUniversalTime(),
            DataFeed = "sip",
            AdjustmentPolicy = "all"
        };
    }

    // Builds a complete synthetic weekday calendar for point-in-time benchmark evidence checks.
    private static IReadOnlyDictionary<DateOnly, MarketSessionSchedule> BuildWeekdaySchedules(DateOnly start, DateOnly end)
    {
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            schedules[day] = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                ? MarketSessionSchedule.Closed(day)
                : MarketSessionSchedule.RegularDay(day);
        }
        return schedules;
    }

    private static OhlcvBar Daily(string symbol, DateOnly day, decimal open, decimal high, decimal low, decimal close, decimal volume, DateTimeOffset? knownAtUtc = null) =>
        new(symbol, new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "1d", open, high, low, close, volume, KnownAtUtc: knownAtUtc);

    private static DateTimeOffset ToDecisionUtc(DateOnly day) =>
        new(day.ToDateTime(new TimeOnly(14, 0)), TimeSpan.Zero);

    private static DateOnly NextWeekday(DateOnly day)
    {
        var next = day.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            next = next.AddDays(1);
        return next;
    }

    private static IndicatorSnapshot Snap(decimal close, decimal sma50, decimal rvol, DateTimeOffset? ts = null) =>
        new("TEST", ts ?? new DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.Zero), "1d", close, 1_000_000m,
            Vwap: null, Rsi: 55m, Atr: 2m, Ema20: close - 1m, Ema50: sma50, Ema200: sma50 - 10m,
            BollingerMiddle: null, BollingerUpper: null, BollingerLower: null, RelativeVolume: rvol,
            MacdLine: null, MacdSignal: null, MacdHistogram: null, Sma50: sma50, AverageVolume50: 1_000_000m / rvol);
}
