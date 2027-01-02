using System.Globalization;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Web.Services.Signals;

/// <summary>One strategy's result for a stock in the words of the desk. Tone is "good", "warn" or "muted".</summary>
/// <param name="Strategy">The strategy as "id@version", which the chart asks its marks for.</param>
/// <param name="Entry">For a signal the close it appeared at or the price of its stop order; otherwise the price the day's close must pass.</param>
/// <param name="ShowsCatalyst">Whether the page also asks for the stock's last earnings and good news.</param>
public sealed record SignalView(string Strategy, string Name, string State, string Label, string Tone, string Detail, string Direction, decimal? Entry, decimal? Stop, decimal? Target, IReadOnlyList<StrategyRuleCheck> Rules, bool ShowsCatalyst = false);

/// <summary>Turns the nightly check of a stock into words. It describes rules and never says what to do; no order code uses it.</summary>
public static class SignalPresenter
{
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    /// <summary>Writes the result with the distance of the price now to the entry.</summary>
    public static SignalView Present(ListedStockCheck listed, decimal? priceNow)
    {
        var check = listed.Check;
        var name = $"{listed.Strategy.GroupName} {listed.Strategy.Strategy.Identity.SemanticVersion}";
        var side = check.Direction == "short" ? "short" : "long";
        var open = check.Rules.Count(rule => !rule.Passed);
        var state = IsWaiting(check) ? "waiting" : check.State;
        var day = check.Day?.ToString("d MMM", Text);
        var (label, tone, detail) = state switch
        {
            "signal" => ($"Signal {side}", "good", $"All rules were met at the close of {day}: entry {Price(check.Entry)}, stop {Price(check.Stop)}, target {Price(check.Target)}.{(check.Plan is { } plan ? " " + plan : "")}"),
            "near" => ($"Near {side}", "warn", $"Only rules of the breakout day are open. {DescribeEntry(check, priceNow)}{(check.Missing is { } unknown ? " " + unknown : "")}"),
            "open" => ("Rules open", "muted", $"{open} of {check.Rules.Count} rules were not met at the close of {day}. {DescribeEntry(check, priceNow)}"),
            "waiting" => ($"Maybe {side}", "warn", $"All rules that can be checked were met at the close of {day}. {check.Missing}"),
            _ => ("Not checked", "muted", check.Missing ?? "The rules could not be checked.")
        };
        // A same-day signal names its time, and its check words the details; the day is added, because the last trading day stays on the desk until the next one begins.
        if (check.Detail is { } words) (label, detail) = (state == "signal" ? $"{label} {OpeningRangeDayChecker.Clock(check.DecidedAtUtc!.Value)}" : label, $"{day}: {words}{(check.Missing is { } gap ? " " + gap : "")}");
        return new(listed.Strategy.Key, name, state, label, tone, detail, side, check.Entry, check.Stop, check.Target, check.Rules, listed.Strategy.ShowsCatalyst);
    }

    /// <summary>
    /// The place of a stock in the view before the open: news with a move in its direction first, then signals and those that wait for one fact, then stocks whose rules are met except the
    /// breakout, the nearest first, and then the rest in its own order.
    /// </summary>
    public static decimal? Place(decimal? morning, IReadOnlyList<ListedStockCheck> checks, decimal? priceNow)
    {
        if (morning >= Desk.MorningPresenter.NewsPlace) return morning + 2m * Desk.MorningPresenter.NewsPlace;
        if (checks.Any(listed => listed.Check.State == "signal")) return 2m * Desk.MorningPresenter.NewsPlace + (morning ?? 0m);
        if (checks.Any(listed => IsWaiting(listed.Check))) return 2m * Desk.MorningPresenter.NewsPlace - 1m;
        var distances = checks.Where(listed => listed.Check.State == "near").Select(listed => Distance(listed.Check, priceNow)).OfType<decimal>().ToArray();
        return distances.Length > 0 ? Desk.MorningPresenter.NewsPlace + (Desk.MorningPresenter.NewsPlace - 1m) / (1m + distances.Min()) : morning;
    }

    // A stock whose only open question is a fact that is not known yet, such as the VIX close.
    private static bool IsWaiting(StockDayCheck check) => check.State == "missing" && check.Rules.Count > 0;

    // How far the entry is away, measured in usual day ranges; zero when the price is already beyond it, and null when a value is unknown.
    private static decimal? Distance(StockDayCheck check, decimal? priceNow) =>
        check is { Entry: { } entry, DayRange: > 0m and var range } && (priceNow ?? check.Close) is { } price ? Math.Max(0m, check.Direction == "short" ? price - entry : entry - price) / range : null;

    private static string DescribeEntry(StockDayCheck check, decimal? priceNow)
    {
        if (check.Entry is not { } entry) return "The entry price is only known when the setup is complete.";
        var words = $"Entry needs a day's close {(check.Direction == "short" ? "below" : "above")} {Price(entry)}";
        return priceNow is not > 0m ? words + "." : $"{words}, {(Math.Abs(entry / priceNow.Value - 1m) * 100m).ToString("0.0", Text)}% from the price now.";
    }

    private static string Price(decimal? price) => price is { } value ? value.ToString("0.00", Text) : "none";
}
