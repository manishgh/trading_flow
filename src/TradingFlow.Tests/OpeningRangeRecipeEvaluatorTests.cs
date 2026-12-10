using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Tests;

/// <summary>
/// Decisions of the published opening-range recipe (technical.opening-range-breakout@2.0.0, Zarattini, Barbon and Aziz):
/// direction from the 5-minute range, opening volume against its 14-session mean, stop order at the range, stop at
/// 10% of the 14-session daily ATR, one order per stock per session. Prior sessions: daily range 95-100 (ATR 5) and
/// 100,000 shares in each first bar.
/// </summary>
public sealed class OpeningRangeRecipeEvaluatorTests
{
    private static readonly DateOnly Today = new(2026, 10, 1);
    private static readonly DateTimeOffset Open = new(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);

    // Long: body up, volume twice the mean; trigger at the range high and stop 0.5 (10% of ATR 5) below it.
    [Fact]
    public void BullishRange_PlacesStopOrderAtHighWithAtrFractionStop()
    {
        var signal = Assert.IsType<IntradayBreakoutSignal>(Evaluate(Bar(Open, 99m, 100m, 98m, 99.5m, 200_000m)).Signal);

        Assert.Equal(("long", 100m, 99.5m, 5m, 2m), (signal.Direction, signal.LimitPrice, signal.InitialStopPrice,
            signal.DailyAtr!.Value, signal.OpeningRelativeVolume!.Value));
        Assert.Equal(IntradayEntryOrderMode.StopMarket, signal.EntryOrderMode);
        Assert.Equal(1, signal.MaxFilledParentTradesPerSession);
    }

    // Short: body down; trigger at the range low and stop 0.5 above it.
    [Fact]
    public void BearishRange_PlacesStopOrderAtLowWithAtrFractionStop()
    {
        var signal = Assert.IsType<IntradayBreakoutSignal>(Evaluate(Bar(Open, 99.5m, 100m, 98m, 99m, 200_000m)).Signal);

        Assert.Equal(("short", 98m, 98.5m), (signal.Direction, signal.LimitPrice, signal.InitialStopPrice));
    }

    // No order on a doji, on volume below the mean, without the full ATR history, or after the range has completed.
    [Theory]
    [InlineData("doji", "opening_range_doji")]
    [InlineData("low_volume", "opening_range_relative_volume_below_minimum")]
    [InlineData("short_atr_history", "opening_range_daily_atr_unavailable")]
    [InlineData("later_bar", "opening_range_order_placed_at_range_completion")]
    public void RecipeRejectsWithANamedReason(string scenario, string reason)
    {
        var first = scenario switch
        {
            "doji" => Bar(Open, 99m, 100m, 98m, 99m, 200_000m),
            "low_volume" => Bar(Open, 99m, 100m, 98m, 99.5m, 99_999m),
            _ => Bar(Open, 99m, 100m, 98m, 99.5m, 200_000m)
        };
        var evaluation = scenario == "later_bar"
            ? Evaluate(first, Bar(Open.AddMinutes(5), 99.5m, 100m, 99m, 99.6m, 100_000m))
            : Evaluate(first, dailySessions: scenario == "short_atr_history" ? 14 : 15);

        Assert.Null(evaluation.Signal);
        Assert.Equal(reason, evaluation.RejectionReason);
    }

    // True range includes the gap from the previous close: each day trades 95-100 after closing at 105 the day before,
    // so every true range is 10 (|95 - 105|) and the stop sits 1.00 (10% of ATR 10) below the trigger.
    [Fact]
    public void DailyAtr_UsesTrueRangeIncludingTheGapFromThePreviousClose()
    {
        var signal = Assert.IsType<IntradayBreakoutSignal>(Evaluate(Bar(Open, 99m, 100m, 98m, 99.5m, 200_000m),
            dailyClose: _ => 105m).Signal);

        Assert.Equal((10m, 99m), (signal.DailyAtr!.Value, signal.InitialStopPrice));
    }

    // Opening volume exactly equal to the mean passes (the paper requires at least 100%).
    [Fact]
    public void RelativeVolumeOfExactlyOne_IsAccepted()
    {
        var signal = Assert.IsType<IntradayBreakoutSignal>(Evaluate(Bar(Open, 99m, 100m, 98m, 99.5m, 100_000m)).Signal);

        Assert.Equal(1m, signal.OpeningRelativeVolume);
    }

    // A daily bar that was not yet known at the decision time cannot supply the ATR.
    [Fact]
    public void DailyBarKnownAfterTheDecision_IsRejected()
    {
        var evaluation = Evaluate(Bar(Open, 99m, 100m, 98m, 99.5m, 200_000m), dailyKnownLate: true);

        Assert.Equal("opening_range_daily_atr_unavailable", evaluation.RejectionReason);
    }

    // The opt-in close exit keeps the order live to 16:00 New York (20:00 UTC in October) instead of 15:55; the kept 2.0.0
    // file does not opt in, so its deadline and its canonical rule text are unchanged.
    [Fact]
    public void ExitAtSessionClose_MovesTheDeadlineToTheCloseOnlyWhenDeclared()
    {
        var bar = Bar(Open, 99m, 100m, 98m, 99.5m, 200_000m);
        var kept = Assert.IsType<IntradayBreakoutSignal>(Evaluate(bar).Signal);
        var atClose = Assert.IsType<IntradayBreakoutSignal>(Evaluate(bar, rules: rules => rules with { ExitAtSessionClose = true }).Signal);

        Assert.Equal(new DateTimeOffset(2026, 10, 1, 19, 55, 0, TimeSpan.Zero), kept.SessionDeadlineUtc);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 20, 0, 0, TimeSpan.Zero), atClose.SessionDeadlineUtc);
        Assert.Equal(atClose.SessionDeadlineUtc, atClose.ExpiresAtUtc);
        var keptRules = System.Text.Json.JsonSerializer.Serialize(KeptStrategy().EntryRules.OpeningRangeBreakout);
        Assert.DoesNotContain("StopFromFill", keptRules, StringComparison.Ordinal);
        Assert.DoesNotContain("ExitAtSessionClose", keptRules, StringComparison.Ordinal);
    }

    // The fill-based stop and the close exit belong to the published recipe only.
    [Fact]
    public void FillStopAndCloseExit_AreRefusedOutsideThePublishedRecipe()
    {
        var strategy = KeptStrategy();
        var other = new OpeningRangeBreakoutRules(StopFromFill: true);

        Assert.Throws<InvalidOperationException>(() => other.Validate(strategy));
        Assert.Throws<InvalidOperationException>(() => new OpeningRangeBreakoutRules(MinOpeningGapAtr: 0.25m).Validate(strategy));
        Assert.Throws<InvalidOperationException>(() => new OpeningRangeBreakoutRules(RequireOpeningCloseAlignedWithVwap: true).Validate(strategy));
        Assert.Throws<InvalidOperationException>(() =>
            (strategy.EntryRules.OpeningRangeBreakout! with { MinOpeningGapAtr = 0m }).Validate(strategy));
        Assert.Throws<InvalidOperationException>(() =>
            (strategy.EntryRules.OpeningRangeBreakout! with { MinOpeningGapAtr = 5.5m }).Validate(strategy));
    }

    // Stocks-in-Play V6 directional opening gap and opening-range VWAP close alignment accept aligned high-beta opens
    // and reject flat/counter-gap or weak-close setups for both long and short directions.
    [Fact]
    public void StocksInPlayV6_EnforcesDirectionalGapAndOpeningVwapAlignment()
    {
        OpeningRangeBreakoutRules WithV6(OpeningRangeBreakoutRules r) => r with
        {
            MinRelativeVolume = 2.0m,
            MinOpeningGapAtr = 0.25m,
            RequireOpeningCloseAlignedWithVwap = true
        };

        // Long pass: prior close 99, ATR 5, open 100.5 (gap +0.30 ATR >= 0.25), typical VWAP = (102.5+100+102)/3 = 101.5 < close 102.
        var longPass = Assert.IsType<IntradayBreakoutSignal>(
            Evaluate(Bar(Open, 100.5m, 102.5m, 100m, 102m, 250_000m), rules: WithV6).Signal);
        Assert.Equal("long", longPass.Direction);

        // Long fail (gap too small: +0.20 ATR < 0.25).
        var longFlatGap = Evaluate(Bar(Open, 100m, 102m, 99.8m, 101.8m, 250_000m), rules: WithV6);
        Assert.Null(longFlatGap.Signal);
        Assert.Equal("opening_range_gap_below_minimum", longFlatGap.RejectionReason);

        // Long fail (green candle with upper wick: typical VWAP = (104+100.5+101)/3 = 101.833 > close 101).
        var longWeakVwap = Evaluate(Bar(Open, 100.5m, 104m, 100.5m, 101m, 250_000m), rules: WithV6);
        Assert.Null(longWeakVwap.Signal);
        Assert.Equal("opening_range_close_not_aligned_with_vwap", longWeakVwap.RejectionReason);

        // Short pass: prior close 99, ATR 5, open 97.5 (gap -0.30 ATR >= 0.25), typical VWAP = (98+96+96.2)/3 = 96.733 > close 96.2.
        var shortPass = Assert.IsType<IntradayBreakoutSignal>(
            Evaluate(Bar(Open, 97.5m, 98m, 96m, 96.2m, 250_000m), rules: WithV6).Signal);
        Assert.Equal("short", shortPass.Direction);

        // Short fail (counter-gap up on a red candle).
        var shortCounterGap = Evaluate(Bar(Open, 100.5m, 100.5m, 98.5m, 98.7m, 250_000m), rules: WithV6);
        Assert.Null(shortCounterGap.Signal);
        Assert.Equal("opening_range_gap_below_minimum", shortCounterGap.RejectionReason);
    }

    // V6 binds to the as-traded sip/raw admission profile without altering the canonical hashes of kept V3/V4/V5 recipes.
    [Fact]
    public void StocksInPlayV6_AsTradedProfileAndKeptHashesArePreserved()
    {
        var repoRoot = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
        var artifacts = catalog.GetSnapshot().ExecutableArtifacts;

        var v6 = Assert.Single(artifacts, a =>
            a.Identity.StrategyId == "technical.opening-range-breakout" && a.Identity.SemanticVersion == "3.0.0");
        Assert.Equal(OpeningRangeBreakoutRules.AsTradedExecutionTimingPolicy, v6.AdmissionProfile.ExecutionTimingPolicy);
        Assert.True(ExecutionRules.IsAsTradedResearchTiming(v6.AdmissionProfile.ExecutionTimingPolicy));
        Assert.Equal("raw", TradingFlow.Engine.Indicators.MarketEvidenceOperationalRules
            .ForExecutionTimingPolicy(v6.AdmissionProfile.ExecutionTimingPolicy).RequiredAdjustmentPolicy);
        Assert.Equal(0.25m, v6.ResolvedStrategy.EntryRules.OpeningRangeBreakout!.MinOpeningGapAtr);
        Assert.True(v6.ResolvedStrategy.EntryRules.OpeningRangeBreakout!.RequireOpeningCloseAlignedWithVwap);
        Assert.Equal(0.40m, v6.ResolvedStrategy.ExitRules.StopAtrMultiple);

        // Existing ORB versions keep their exact legacy hashes and adjusted sip/all policy.
        var v5 = Assert.Single(artifacts, a =>
            a.Identity.StrategyId == "technical.opening-range-breakout" && a.Identity.SemanticVersion == "2.1.0");
        Assert.Equal("b71cf7b8a017004937efb28d6d25c57d931061c522a7444067d2463e6ac33750", v5.Identity.ContentSha256);
        var keptRulesJson = System.Text.Json.JsonSerializer.Serialize(KeptStrategy().EntryRules.OpeningRangeBreakout);
        Assert.DoesNotContain("MinOpeningGapAtr", keptRulesJson, StringComparison.Ordinal);
        Assert.DoesNotContain("RequireOpeningCloseAlignedWithVwap", keptRulesJson, StringComparison.Ordinal);
    }

    // Evaluate the kept ORB 2.0.0 file at the close of the last supplied current-session bar.
    private static IntradayBreakoutEvaluation Evaluate(OhlcvBar first, OhlcvBar? second = null, int dailySessions = 15,
        Func<int, decimal>? dailyClose = null, bool dailyKnownLate = false, Func<OpeningRangeBreakoutRules, OpeningRangeBreakoutRules>? rules = null)
    {
        var strategy = KeptStrategy();
        if (rules is not null)
            strategy = strategy with { EntryRules = strategy.EntryRules with { OpeningRangeBreakout = rules(strategy.EntryRules.OpeningRangeBreakout!) } };
        var current = second is null ? new[] { first } : new[] { first, second };
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        var prior = new List<DateOnly>();
        for (var date = Today.AddDays(-30); date <= Today; date = date.AddDays(1))
        {
            var trading = date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && date != new DateOnly(2026, 9, 7);
            schedules[date] = trading ? MarketSessionSchedule.RegularDay(date) : MarketSessionSchedule.Closed(date);
            if (trading && date < Today) prior.Add(date);
        }
        DateTimeOffset SessionOpen(DateOnly date) => new(date.ToDateTime(new TimeOnly(13, 30)), TimeSpan.Zero);
        var baseline = prior.TakeLast(14).Select(date => Bar(SessionOpen(date), 99m, 100m, 98m, 99m, 100_000m)).ToList();
        var asOf = current[^1].Timestamp.AddMinutes(5);
        var daily = prior.TakeLast(dailySessions).Select((date, index) =>
            new OhlcvBar("ABC", SessionOpen(date), "1d", 99m, 100m, 95m, dailyClose?.Invoke(index) ?? 99m, 7_800_000m, "sip", "all",
                dailyKnownLate && index == dailySessions - 1 ? asOf.AddMinutes(1) : SessionOpen(date).AddHours(7))).ToList();
        var context = new IntradayBreakoutContext(schedules, 0.01m, asOf)
            { OpeningRangeBaselineBars = baseline, PriorSessionDailyBars = daily };
        return new OpeningRangeBreakoutEvaluator().Evaluate(strategy, current, [], context, asOf);
    }

    // The kept ORB 2.0.0 strategy fixture, read through the production reader.
    private static StrategyDefinition KeptStrategy() => new SimpleYamlReader().ReadStrategy(
        RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v4.yaml"));

    // Five-minute SIP bar known at its own close.
    private static OhlcvBar Bar(DateTimeOffset start, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
        new("ABC", start, "5m", open, high, low, close, volume, "sip", "all", start.AddMinutes(5));
}
