using System.Globalization;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>
/// What the automatic paper buyer last checked, in words for Operations and the desk. Nothing here reads the broker again:
/// the text always names the time of the check it describes.
/// </summary>
/// <param name="Label">Short state.</param>
/// <param name="Tone">good, bad or muted.</param>
/// <param name="Detail">List, sell checks and stops of every part.</param>
/// <param name="CheckedAtUtc">When the last complete check ran; null when there was none.</param>
public sealed record AutomaticBuyerState(string Label, string Tone, string Detail, DateTimeOffset? CheckedAtUtc)
{
    // A check normally runs every minute, so five minutes without one mean that checking stopped or keeps failing. With a
    // longer pause in the settings, three missed checks mean the same.
    private static readonly TimeSpan OldestUsableCheck = TimeSpan.FromMinutes(5);
    private const int MissedChecksUntilOld = 3;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Describes the last check; null when the automatic buyer is switched off or absent.</summary>
    public static AutomaticBuyerState? Describe(CohortPaperOptions? options, CohortPaperStatus? status, DateTimeOffset nowUtc)
    {
        if (options is not { Enabled: true }) return null;
        if (status?.LastCompletedCheckUtc is not { } checkedAt)
            return new("Automatic buyer: not checked yet", "bad", status?.Summary ?? "Its first check has not finished.", null);
        var parts = status.Sleeves.Where(sleeve => sleeve.State != "disabled").ToArray();
        // Between the close and the next session's list there is nothing to check a held stock against.
        var inSession = status.MarketWindow != "closed_monitoring_only";
        var detail = (options.DryRun ? "Trial run, no order is sent. " : String.Empty) + String.Join(" ", parts.Select(part => DescribePart(part, inSession)));
        var oldestUsable = TimeSpan.FromSeconds(Math.Max(OldestUsableCheck.TotalSeconds, MissedChecksUntilOld * options.PollIntervalSeconds));
        if (nowUtc - checkedAt > oldestUsable || status.MarketWindow == "error")
            return new("Automatic buyer: last check failed or is old", "bad", $"Last complete check {Time(checkedAt)}. {status.Summary} At that time: {detail}", checkedAt);
        var attention = status.Problems.Count > 0 || status.DecisionLogProblem is not null || parts.Any(part => part.SharesWithStop < part.SharesNeedingStop || part.State == "other_model" ||
            (inSession && (part.UncheckedStocks.Count > 0 || UnsentSales(part).Any() || part.State is "signal_unavailable" or "entry_session_blocked" or "risk_unknown")));
        if (status.Problems.Count > 0) detail += $" Not confirmed at Alpaca: {String.Join(" ", status.Problems)}";
        if (status.DecisionLogProblem is { } unwritten) detail += $" {unwritten}";
        return new(attention ? "Automatic buyer: needs attention" : "Automatic buyer: checked", attention ? "bad" : "good",
            $"Checked {Time(checkedAt)}. {detail}", checkedAt);
    }

    /// <summary>One part: may it buy, its last list, its stops and the held stocks without a sell check.</summary>
    public static string DescribePart(CohortSleeveStatus part, bool inSession)
    {
        var buying = part.AllowNewEntries ? WhyNoBuying(part) ?? "may buy" : "buys nothing";
        var list = part.State == "stops_only" ? "no list any more"
            : part.LastListReadAtUtc is { } read ? $"list for {part.IntendedEntryDate ?? "an unknown day"} read {Time(read)}"
            : "no list read yet";
        if (inSession && part.State is ("signal_unavailable" or "entry_session_blocked")) list = $"no usable list for this session ({list})";
        var stops = part.SharesNeedingStop == 0 ? "holds no stocks that need a stop" : $"{part.SharesWithStop} of {part.SharesNeedingStop} shares have a working stop";
        var unknown = inSession && part.UncheckedStocks.Count > 0 ? $"; no sell check for {String.Join(", ", part.UncheckedStocks)}" : String.Empty;
        var unsent = inSession ? String.Concat(UnsentSales(part).Select(sale => $"; {sale.Symbol} should be sold but is not sold yet: {sale.Reason}")) : String.Empty;
        return $"{part.DisplayName}: {buying}, {list}, {stops}{unknown}{unsent}.";
    }

    // Sales that have a reason but were not finished at the last check.
    private static IEnumerable<CohortPlannedAction> UnsentSales(CohortSleeveStatus part) =>
        part.Actions.Where(action => action is { Side: "sell", Status: "skipped" or "existing" });

    // Why a part that may buy buys nothing at the moment, or null when nothing holds it back.
    private static string? WhyNoBuying(CohortSleeveStatus part) => part.State switch
    {
        "other_model" => "buys nothing, because the list comes from another model than the approved one",
        "entries_blocked" => "buying waits for the account check on Operations",
        "protection_blocked" => "buying waits until shares and stops are confirmed",
        "sell_check_unknown" => "buying waits for the sell check of its stocks",
        "risk_unknown" => "buys nothing, because the list does not say whether the market is under stress",
        "signal_unavailable" or "entry_session_blocked" => "buys only with a list for the session",
        "macro_stress_defensive" => "buys no stocks while the market is under stress, only the defensive fund",
        "rotating_from_defensive" or "defensive_exit_pending" => "buys nothing until the defensive fund is sold",
        _ => part.Actions.FirstOrDefault(action => action is { Side: "buy", Status: "blocked" }) is { } blocked ? $"buying was refused ({blocked.Reason})" : null
    };

    // New York time first, because lists and sessions follow it, with UTC beside it.
    private static string Time(DateTimeOffset utc) => String.Create(CultureInfo.InvariantCulture,
        $"{TimeZoneInfo.ConvertTime(utc, NewYork):d MMM HH:mm} New York ({utc.UtcDateTime:HH:mm} UTC)");
}
