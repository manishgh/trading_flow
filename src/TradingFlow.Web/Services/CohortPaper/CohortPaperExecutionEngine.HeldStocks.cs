namespace TradingFlow.Web.Services.CohortPaper;

public sealed partial class CohortPaperExecutionEngine
{
    // Answers that say a held stock has no reason to be sold. Any other answer that is no sell reason counts as unknown.
    private static readonly HashSet<string> KeepActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "BUY",
        "HOLD",
        "AVOID_OVERNIGHT_BINARY"
    };

    // Market Predictor's answer from the list in use, or none with the reason.
    private sealed record HeldStocksAnswer(CohortMonitorResult? Monitor, string? Problem);

    // Ask Market Predictor about the held stocks. No held stock needs no question; an answer that does not belong to the
    // list in use is not used at all.
    private async Task<HeldStocksAnswer> ReadHeldStocksAsync(string cohort, CohortShadowShortlist shortlist,
        IReadOnlyList<CohortHeldLot> lots, CancellationToken ct)
    {
        if (lots.Count == 0) return new(null, null);
        var answer = await signals.MonitorAsync(cohort, [.. lots.Select(lot => new CohortMonitorPosition(lot.Symbol, lot.EntryDate))], [], ct);
        var problem = AnswerProblem(cohort, shortlist, answer);
        if (problem is not null)
            logger.LogWarning("CohortPaper {Cohort} has no usable sell check for its held stocks: {Problem}", cohort, problem);
        return new(problem is null ? answer : null, problem);
    }

    // Says why an answer does not belong to the list in use, or null when it does.
    private static string? AnswerProblem(string cohort, CohortShadowShortlist shortlist, CohortMonitorResult answer)
    {
        if (!answer.IsAvailable) return $"Market Predictor gave no answer ({answer.AvailabilityReason ?? answer.AvailabilityStatus})";
        if (!answer.IsLive || answer.MacroRegime?.RetrospectiveReplay == true) return "the answer does not come from the nightly list";
        if (!answer.Cohort.Equals(cohort, StringComparison.OrdinalIgnoreCase)) return $"the answer is for {answer.Cohort}";
        if (answer.SessionDate != shortlist.DecisionDate || answer.IntendedEntryDate != shortlist.IntendedEntryDate)
            return $"the answer is for {answer.IntendedEntryDate ?? "no day"}, not {shortlist.IntendedEntryDate}";
        if (answer.SnapshotManifestSha256 != shortlist.SnapshotManifestSha256) return "the answer comes from another list than the one in use";
        return answer.Items.GroupBy(item => item.Ticker, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } twice
            ? $"the answer contains {twice.Key} more than once"
            : null;
    }

    // Says why nobody knows whether a held stock must be sold, or null when the answer clearly says to keep it. Call this only
    // after no sell reason was found, so that one missing value never hides a reason to sell.
    private static string? UnknownReason(CohortMonitorItem? item) => item switch
    {
        null => "Market Predictor did not mention it",
        { Status: "out_of_universe" } => "Market Predictor no longer follows it",
        { IsMonitored: false } => $"Market Predictor answered '{item.Status ?? "nothing"}'",
        { CombinedSignalAction: not { Length: > 0 } } => "the answer has no decision",
        { FinraDtcVeto: null } => "the short-interest check is missing",
        { CatalystNewsSignal: null or { NegativeNewsOrFilingTrigger: null } } => "the news check is missing",
        _ when !KeepActions.Contains(item.CombinedSignalAction) => $"the decision '{item.CombinedSignalAction}' is not known here",
        _ => null
    };

    // Every held stock of a part whose list cannot be used, with the same reason.
    private static IReadOnlyList<string> WithoutSellCheck(CohortSleeveState sleeve, string reason) =>
        [.. sleeve.Lots.Where(lot => !lot.IsDefensiveAsset).Select(lot => $"{lot.Symbol}: {reason}")];

    // The market-stress value that decides about this part, or null when the list does not contain it.
    private static bool? StressValue(string cohort, CohortShadowShortlist shortlist) =>
        shortlist.MacroRegime is not { Available: not false } macro ? null
        : cohort.Equals("midcap_liquid", StringComparison.OrdinalIgnoreCase) ? macro.Macro2Of3Stress
        : macro.VixBackwardation;

    // Shares of this part's stocks that Alpaca holds, and how many of them have a working stop in the given open orders.
    // A buy that is not filled yet holds nothing and needs no stop.
    private static (int Needed, int Verified) CountStopShares(CohortSleeveState sleeve,
        IReadOnlyDictionary<string, CohortPositionSnapshot> positions, IReadOnlyList<CohortOrderSnapshot> openOrders)
    {
        var stocks = sleeve.Lots.Where(lot => !lot.IsDefensiveAsset)
            .Select(lot => (Lot: lot, Shares: (int)Math.Clamp(positions.GetValueOrDefault(lot.Symbol)?.Quantity ?? 0m, 0m, lot.Quantity))).ToArray();
        return (stocks.Sum(stock => stock.Shares), stocks.Where(stock => GetOpenSells(openOrders, stock.Lot.Symbol) is [var stop] &&
            (HasExactStopCoverage(sleeve, stock.Lot, stop) || IsFullTradingFlowBackstop(stock.Lot, stop))).Sum(stock => stock.Shares));
    }
}
