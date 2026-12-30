using System.Globalization;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Engine.Strategies;

/// <summary>One entry rule in words, with the measured value of the completed day.</summary>
/// <param name="NeedsBreakoutDay">The rule can only be met on the day of the breakout itself, so an open one does not speak against the stock.</param>
public sealed record StrategyRuleCheck(string Rule, bool Passed, string? Measured, bool NeedsBreakoutDay);

/// <summary>
/// Lists all entry rules of a strategy, met and missing. The decision itself stops at the first missing rule, so each rule is asked for on its
/// own: the same <see cref="StrategyDecisionBrain"/> judges a copy of the strategy in which every other rule is switched off. No rule is
/// calculated a second time here.
/// </summary>
public static class StrategyRuleReporter
{
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;
    private static readonly StrategyDecisionBrain Brain = new();

    // One rule: its words (null when the strategy does not use it), how to switch it off, and what to show as measured.
    // The decision code has one setup rule for a squeeze's two halves. A half stays switched on for the other one, and Others gives a signal in which that other half is met.
    private sealed record Rule(Func<StrategyDefinition, string?> Words, Func<StrategyDefinition, StrategyDefinition> Off,
        Func<TradeSignal, IndicatorSnapshot, string?>? Measured = null, bool NeedsBreakoutDay = false, Func<TradeSignal, TradeSignal>? Others = null);

    private static readonly Rule[] LongRules =
    [
        .. SetupRules(isShort: false),
        Entry(rules => rules.MinCloseLocationValue is { } least ? $"Close in the upper {Percent(1m - least)} of the day's range" : null,
            rules => rules with { MinCloseLocationValue = null }, (signal, _) => CloseLocation(signal), needsBreakoutDay: true),
        Entry(rules => rules.MinBreakoutVolumeVs50DayAverage is { } least ? $"Volume at least {Number(least)} times the 50-day average" : null,
            rules => rules with { MinBreakoutVolumeVs50DayAverage = null }, (signal, _) => Times(signal.BreakoutVolumeVs50DayAverage), needsBreakoutDay: true),
        Entry(rules => rules.RequirePriceAboveSma10 ? "Price above its 10-day average" : null, rules => rules with { RequirePriceAboveSma10 = false }, (_, day) => Average(day.Sma10)),
        Entry(rules => rules.RequireSma10AboveSma20 ? "10-day average above the 20-day average" : null, rules => rules with { RequireSma10AboveSma20 = false }),
        Entry(rules => rules.RequireSma20AboveSma50 ? "20-day average above the 50-day average (simple averages)" : null, rules => rules with { RequireSma20AboveSma50 = false }),
        Entry(rules => rules.RequirePriceAboveSma50 ? "Price above its 50-day average" : null, rules => rules with { RequirePriceAboveSma50 = false }, (_, day) => Average(day.Sma50)),
        Entry(rules => rules.RequirePriceAboveSma150 ? "Price above its 150-day average" : null, rules => rules with { RequirePriceAboveSma150 = false }, (_, day) => Average(day.Sma150)),
        Entry(rules => rules.RequirePriceAboveSma200 ? "Price above its 200-day average" : null, rules => rules with { RequirePriceAboveSma200 = false }, (_, day) => Average(day.Sma200)),
        Entry(rules => rules.RequireEma20AboveEma50 ? "20-day average above the 50-day average" : null, rules => rules with { RequireEma20AboveEma50 = false }),
        Entry(rules => rules.RequireSma50AboveSma150 ? "50-day average above the 150-day average" : null, rules => rules with { RequireSma50AboveSma150 = false }),
        Entry(rules => rules.RequireSma150AboveSma200 ? "150-day average above the 200-day average" : null, rules => rules with { RequireSma150AboveSma200 = false }),
        Entry(rules => rules.Sma50RisingLookbackBars > 0 ? $"50-day average higher than {rules.Sma50RisingLookbackBars} days ago" : null, rules => rules with { Sma50RisingLookbackBars = 0 }),
        Entry(rules => rules.Sma200RisingLookbackBars > 0 ? $"200-day average higher than {rules.Sma200RisingLookbackBars} days ago" : null, rules => rules with { Sma200RisingLookbackBars = 0 }),
        Entry(rules => rules.MinPriceVs52WeekLowPct is { } least ? $"At least {Number(least)}% above the lowest price of the year" : null,
            rules => rules with { MinPriceVs52WeekLowPct = null }, (signal, _) => Percentage(signal.PriceVs52WeekLowPct)),
        Entry(rules => rules.MaxPriceVs52WeekHighPct is { } most ? $"At most {Number(Math.Abs(most))}% below the highest price of the year" : null,
            rules => rules with { MaxPriceVs52WeekHighPct = null }, (signal, _) => Percentage(signal.PriceVs52WeekHighPct)),
        .. SharedRules()
    ];

    private static readonly Rule[] ShortRules =
    [
        .. SetupRules(isShort: true),
        Entry(rules => rules.MaxShortCloseLocationValue is { } most ? $"Close in the lower {Percent(most)} of the day's range" : null,
            rules => rules with { MaxShortCloseLocationValue = null }, (signal, _) => CloseLocation(signal), needsBreakoutDay: true),
        Entry(rules => rules.RequirePriceBelowSma50ForShort ? "Price below its 50-day average" : null, rules => rules with { RequirePriceBelowSma50ForShort = false }, (_, day) => Average(day.Sma50)),
        Entry(rules => rules.Sma50FallingLookbackBars > 0 ? $"50-day average lower than {rules.Sma50FallingLookbackBars} days ago" : null, rules => rules with { Sma50FallingLookbackBars = 0 }),
        new(strategy => strategy.Execution.EnforceSecRule201 ? "No fall of 10% that limits short sales" : null,
            strategy => strategy with { Execution = strategy.Execution with { EnforceSecRule201 = false } }),
        .. SharedRules()
    ];

    /// <summary>
    /// Reports every rule the strategy uses for one completed day. A rule this list has no words for still appears, with the decision's own
    /// reason, so a missing rule is never hidden.
    /// </summary>
    public static IReadOnlyList<StrategyRuleCheck> Describe(StrategyDefinition strategy, TradeSignal signal, IndicatorSnapshot day)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentNullException.ThrowIfNull(signal);
        var isShort = strategy.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
        var rules = isShort ? ShortRules : LongRules;
        var used = rules.Where(rule => rule.Words(strategy) is not null).ToArray();
        var checks = used.Select(rule => new StrategyRuleCheck(rule.Words(strategy)!, Reject(Without(used.Where(other => other != rule && (rule.Others is null || other.Others is null))), (rule.Others ?? Same)(signal)) is null,
            rule.Measured?.Invoke(signal, day), rule.NeedsBreakoutDay)).ToList();
        if (Reject(Without(used), signal) is { } unnamed) checks.Add(new("Another rule of the strategy", false, unnamed, false));
        return checks;

        StrategyDefinition Without(IEnumerable<Rule> off) => off.Aggregate(strategy, (left, rule) => rule.Off(left));

        string? Reject(StrategyDefinition only, TradeSignal seen)
        {
            var volume = StrategyDecisionBrain.ResolveEntryRelativeVolume(only, day);
            return isShort ? Brain.GetShortEntryRejection(only, seen, day, volume) : Brain.GetLongEntryRejection(only, seen, day, volume);
        }
    }

    /// <summary>
    /// The price the next completed day must close beyond, from the newest days including the last one, or null when the strategy has no such
    /// price. It uses the same look-back as the setup rule.
    /// </summary>
    public static decimal? NextEntryPrice(StrategyDefinition strategy, IReadOnlyList<OhlcvBar> days)
    {
        var rules = strategy.EntryRules;
        var isShort = strategy.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
        var count = isShort ? rules.RecentLowLookbackBars > 0 ? rules.RecentLowLookbackBars : rules.RecentHighLookbackBars
            : rules.VcpContraction?.TightWindowBars ?? rules.RecentHighLookbackBars;
        var isBreakout = (isShort ? rules.ShortSetupType : rules.SetupType) is "bollinger_squeeze_breakout" or "bollinger_squeeze_breakdown" or VcpContractionRules.SetupType;
        if (!isBreakout || count <= 0 || days.Count < count) return null;
        var newest = days.Skip(days.Count - count);
        return isShort ? newest.Min(day => day.Low) : newest.Max(day => day.High);
    }

    // The setup of the strategy. A squeeze is two rules: the narrow band before, and the close beyond the last days' range.
    private static IEnumerable<Rule> SetupRules(bool isShort)
    {
        yield return new(strategy => IsSqueeze(strategy, isShort) ? $"Narrow price band before: among the narrowest {Percent(strategy.EntryRules.MaxBollingerWidthPercentile ?? 0m)} of {strategy.EntryRules.BollingerSqueezeLookbackBars} days" : null,
            strategy => strategy with { EntryRules = strategy.EntryRules with { MaxBollingerWidthPercentile = Decimal.MaxValue } },
            (signal, _) => signal.PriorBollingerWidthPercentile is { } rank ? $"narrowest {Percent(rank)}" : "not enough days",
            Others: signal => signal with { IsRecentHighBreakout = true, IsRecentLowBreakdown = true });
        yield return new(strategy => IsSqueeze(strategy, isShort) ? $"Close {(isShort ? "below the lowest" : "above the highest")} price of the {BreakoutDays(strategy, isShort)} days before" : null,
            strategy => IsSqueeze(strategy, isShort) ? WithoutSetup(strategy, isShort) : strategy, NeedsBreakoutDay: true,
            Others: signal => signal with { PriorBollingerWidthPercentile = 0m });
        yield return new(strategy => IsSqueeze(strategy, isShort) ? null : OtherSetup(strategy, isShort), strategy => IsSqueeze(strategy, isShort) ? strategy : WithoutSetup(strategy, isShort),
            (signal, _) => (signal.VcpContractionRejectionDetail ?? signal.OneilBaseRejectionDetail ?? signal.Ema21PullbackRejectionDetail) is { } detail ? detail.Replace('_', ' ') : null);
    }

    // Rules that both directions use.
    private static IEnumerable<Rule> SharedRules()
    {
        yield return Entry(rules => !rules.VolumeConfirmationMode.Equals("hard_gate", StringComparison.OrdinalIgnoreCase) ? null
                : rules.MinVolumeSpike > 0m ? $"Volume at least {Number(rules.MinVolumeSpike)} times normal" : "Enough earlier days to know the normal volume",
            rules => rules with { VolumeConfirmationMode = "none" }, (_, day) => Times(day.RelativeVolume), needsBreakoutDay: true);
        yield return Entry(rules => rules.MinAverageRangePct is { } least ? $"Moves at least {Number(least)}% on a normal day" : null,
            rules => rules with { MinAverageRangePct = null }, (signal, _) => Percentage(signal.AverageRangePct));
        yield return Entry(rules => rules.MinAverageDollarVolume is { } least ? $"At least {Millions(least)} traded on a normal day" : null,
            rules => rules with { MinAverageDollarVolume = null }, (signal, _) => signal.AverageDollarVolume is { } traded ? Millions(traded) : null);
        foreach (var rule in ShapeRules()) yield return rule;
        yield return Entry(rules => rules.VetoFreshNewsHours is { } hours ? $"No news in the last {Number(hours)} hours" : null, rules => rules with { VetoFreshNewsHours = null });
        yield return new(strategy => strategy.EntryRules.ExcludeDaysBeforeEarnings is { } days ? $"No earnings within {days} trading days"
                : strategy.ExitRules.ExitBeforeEarningsClose ? "No earnings directly ahead" : null,
            strategy => strategy with { EntryRules = strategy.EntryRules with { ExcludeDaysBeforeEarnings = null }, ExitRules = strategy.ExitRules with { ExitBeforeEarningsClose = false } },
            (signal, _) => signal.EarningsScheduleUnavailable ? "earnings dates could not be read"
                : signal.UpcomingEarningsReportDate is { } date ? $"known date {date.ToString("d MMM yyyy", Text)}" : "no date known");
    }

    // The rules about the shape of the day, each on its own.
    private static IEnumerable<Rule> ShapeRules()
    {
        yield return Shape(shape => shape.MinAverageVolume is { } least ? $"At least {Count(least)} shares traded on a normal day (20 days)" : null,
            shape => shape with { MinAverageVolume = null }, day => day.AverageVolume is { } volume ? Count(volume) : null);
        yield return Shape(shape => shape.MinVolumeVsAverage is { } least ? $"Volume at least {Number(least)} times the 20-day average" : null, shape => shape with { MinVolumeVsAverage = null }, day => Times(day.VolumeVsAverage));
        yield return Shape(shape => shape.MinExtensionAtr is { } least ? $"{Extended(shape)} at least {Number(least)} usual day ranges above the 10-day average" : null, shape => shape with { MinExtensionAtr = null }, day => Ranges(day.ExtensionAtr));
        yield return Shape(shape => shape.MaxExtensionAtr is { } most ? $"{Extended(shape)} at most {Number(most)} usual day ranges above the 10-day average" : null, shape => shape with { MaxExtensionAtr = null }, day => Ranges(day.ExtensionAtr));
        yield return Shape(shape => shape.MinRisingCloses is { } days ? $"At least {days} closes in a row above the close before" : null, shape => shape with { MinRisingCloses = null }, day => $"{day.RisingCloses}");
        yield return Shape(shape => shape.MaxRangeAtr is { } most ? $"Quiet day: at most {Number(most)} of the usual day range" : null, shape => shape with { MaxRangeAtr = null }, day => Ranges(day.RangeAtr));
        yield return Shape(shape => shape.MinCloseVsHighPct is { } least ? $"Close at most {Number(100m - least)}% below the highest price of 20 days" : null,
            shape => shape with { MinCloseVsHighPct = null }, day => day.CloseVsHighPct is { } place ? $"{(100m - place).ToString("0.0", Text)}% below" : null);
    }

    // One rule about the shape of the day, with its measured value.
    private static Rule Shape(Func<DailyShapeRules, string?> words, Func<DailyShapeRules, DailyShapeRules> off, Func<DailyShape, string?> measured) =>
        Entry(rules => rules.DailyShape is { } shape ? words(shape) : null, rules => rules with { DailyShape = off(rules.DailyShape!) }, (signal, _) => (signal.DailyShape is { } day ? measured(day) : null) ?? "not enough days");

    private static string Extended(DailyShapeRules shape) => shape.ExtensionFrom == DailyShapeRules.High ? "Highest price" : "Close";

    private static Rule Entry(Func<EntryRules, string?> words, Func<EntryRules, EntryRules> off, Func<TradeSignal, IndicatorSnapshot, string?>? measured = null, bool needsBreakoutDay = false) =>
        new(strategy => words(strategy.EntryRules), strategy => strategy with { EntryRules = off(strategy.EntryRules) }, measured, needsBreakoutDay);

    private static bool IsSqueeze(StrategyDefinition strategy, bool isShort) =>
        (isShort ? strategy.EntryRules.ShortSetupType : strategy.EntryRules.SetupType) is "bollinger_squeeze_breakout" or "bollinger_squeeze_breakdown";

    private static int BreakoutDays(StrategyDefinition strategy, bool isShort) =>
        isShort && strategy.EntryRules.RecentLowLookbackBars > 0 ? strategy.EntryRules.RecentLowLookbackBars : strategy.EntryRules.RecentHighLookbackBars;

    // "momentum" is the setup that is always met, so the other rules stand alone.
    private static StrategyDefinition WithoutSetup(StrategyDefinition strategy, bool isShort) =>
        strategy with { EntryRules = isShort ? strategy.EntryRules with { ShortSetupType = "momentum" } : strategy.EntryRules with { SetupType = "momentum" } };

    // The other setups are one rule each; a setup without words of its own shows its name from the strategy file.
    private static string? OtherSetup(StrategyDefinition strategy, bool isShort) => (isShort ? strategy.EntryRules.ShortSetupType : strategy.EntryRules.SetupType) switch
    {
        "momentum" => null,
        VcpContractionRules.SetupType => $"Quiet base with shrinking moves and volume, then a close above the highest price of its last {strategy.EntryRules.VcpContraction?.TightWindowBars} days",
        OneilBaseBreakoutRules.SetupType => "Complete chart base, then a close above its highest price",
        "ema21_pullback_reclaim" => "Small fall back to the 21-day average, then a rise again",
        "mean_reversion_reclaim" => "Oversold, then a close above the day before",
        var other => $"Setup \"{other.Replace('_', ' ')}\""
    };

    private static TradeSignal Same(TradeSignal signal) => signal;

    private static string? CloseLocation(TradeSignal signal) => signal.CloseLocationValue is { } place ? $"at {Percent(place)} of the range" : null;

    private static string? Average(decimal? average) => average is { } value ? $"average {value.ToString("0.00", Text)}" : "not enough days";

    private static string? Times(decimal? ratio) => ratio is { } value ? $"{value.ToString("0.0#", Text)} times" : "unknown";

    private static string? Percentage(decimal? value) => value is { } percent ? $"{percent.ToString("0.0", Text)}%" : "unknown";

    private static string Percent(decimal share) => (share * 100m).ToString("0.#", Text) + "%";

    private static string Number(decimal value) => value.ToString("0.##", Text);

    private static string? Ranges(decimal? value) => value is { } ranges ? $"{ranges.ToString("0.0#", Text)} day ranges" : null;

    private static string Count(decimal shares) => shares >= 1_000_000m ? $"{(shares / 1_000_000m).ToString("#,0.0#", Text)} million" : shares.ToString("#,0", Text);

    private static string Millions(decimal dollars) => $"{(dollars / 1_000_000m).ToString("#,0.#", Text)} million dollars";
}
