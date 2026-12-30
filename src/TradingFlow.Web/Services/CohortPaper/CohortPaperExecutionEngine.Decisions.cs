namespace TradingFlow.Web.Services.CohortPaper;

public sealed partial class CohortPaperExecutionEngine
{
    // Only for the record of decisions, filled during one check: the prices a sale asked for and the last answers about sale orders.
    private readonly Dictionary<string, CohortQuoteSnapshot> saleQuotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CohortOrderSnapshot> saleOrders = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Cohort, string Symbol), IReadOnlyList<string>> saleReasons = [];
    private readonly Dictionary<(string Cohort, string Symbol), string> saleGaps = [];

    // Forgets the previous check.
    private void BeginDecisionRecord()
    {
        saleQuotes.Clear();
        saleOrders.Clear();
        saleReasons.Clear();
        saleGaps.Clear();
    }

    // Hands everything that was decided about held stocks to the record. It reads nothing from Alpaca and changes nothing.
    private void RecordDecisions(HoldingsCheck check, IReadOnlyList<CohortSleeveStatus> parts, IReadOnlyList<(string Cohort, CohortHeldLot Lot)> heldBefore, DateTimeOffset nowUtc)
    {
        decisions?.Record(check.Session, nowUtc, () => [.. ReadDecisions(check, parts, heldBefore), .. ClosedPositions(check.State, heldBefore)]);
    }

    // The decision about every stock that was held at the beginning of the check.
    private IEnumerable<CohortSaleDecision> ReadDecisions(HoldingsCheck check, IReadOnlyList<CohortSleeveStatus> parts, IReadOnlyList<(string Cohort, CohortHeldLot Lot)> heldBefore) =>
        parts.Where(part => part.State != "disabled").SelectMany(part => heldBefore.Where(held => held.Cohort == part.Cohort)
            .Select(held => Decide(part, held.Lot, check.State.Sleeves[part.Cohort]) with
            {
                ListSha256 = part.SnapshotManifestSha256, ListDecisionDate = part.DecisionDate, ListEntryDate = part.IntendedEntryDate, MarketWindow = check.WindowName, TrialRun = options.DryRun
            }));

    // Reads the decision about one stock from what the check reported.
    private CohortSaleDecision Decide(CohortSleeveStatus part, CohortHeldLot lot, CohortSleeveState sleeve)
    {
        var sale = part.Actions.LastOrDefault(action => action.Side == "sell" && SameSymbol(action.Symbol, lot.Symbol));
        var reasons = saleReasons.GetValueOrDefault((part.Cohort, lot.Symbol.ToUpperInvariant())) ?? (sale is null ? [] : [sale.Reason]);
        var prefix = $"{lot.Symbol}: ";
        string[] missing = [.. part.UncheckedStocks.Where(stock => stock.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(stock => stock[prefix.Length..])];
        if (missing.Length == 0) missing = NotChecked(part, lot);
        if (saleGaps.GetValueOrDefault((part.Cohort, lot.Symbol.ToUpperInvariant())) is { } gap) missing = [.. missing, gap];
        var quote = sale is null ? null : saleQuotes.GetValueOrDefault(lot.Symbol);
        return new(part.Cohort, PositionId(lot), lot.Symbol, lot.Quantity, sale is not null ? "sell" : missing.Length > 0 ? "unknown" : "hold", reasons, missing)
        {
            Bid = quote?.BidPrice, Ask = quote?.AskPrice, QuoteAtUtc = quote?.TimestampUtc, SaleStatus = sale?.Status, SaleDetail = sale?.Reason, Order = NewestSale(sleeve, lot.EntryClientOrderId)
        };
    }

    // Says why a stock was not looked at, or which value was missing for all stocks, or nothing.
    private static string[] NotChecked(CohortSleeveStatus part, CohortHeldLot lot) => part.State switch
    {
        "stops_only" => ["Market Predictor no longer makes this list; only the stop is kept"],
        "signal_unavailable" or "entry_session_blocked" => ["no usable list for the session"],
        "risk_unknown" => ["the list does not say whether the market is under stress"],
        "defensive_exit_pending" when lot.IsDefensiveAsset => ["its shares or orders at Alpaca are not confirmed yet"],
        _ => []
    };

    // Positions of this session that are gone: their sale orders stay in the state, so the record can name the last one.
    private IEnumerable<CohortSaleDecision> ClosedPositions(CohortPaperStateDocument state, IReadOnlyList<(string Cohort, CohortHeldLot Lot)> heldBefore) =>
        state.Sleeves.Values.SelectMany(sleeve => sleeve.Orders.Where(order => order.Side == "sell" && order.LotEntryClientOrderId is not null)
            .GroupBy(order => order.LotEntryClientOrderId!, StringComparer.Ordinal).Where(group => !heldBefore.Any(held => PositionId(held.Lot) == group.Key))
            .Select(group => new CohortSaleDecision(sleeve.Cohort, group.Key, group.Last().Symbol, group.Last().WholeQuantity, "closed", [], []) { Order = NewestSale(sleeve, group.Key), TrialRun = options.DryRun }));

    // The newest sale order of a position; a protective stop counts, because it can be what sold the stock.
    private CohortSaleOrder? NewestSale(CohortSleeveState sleeve, string? entryClientOrderId) =>
        sleeve.Orders.LastOrDefault(order => order.Side == "sell" && order.SubmissionAttempted && entryClientOrderId is not null && order.LotEntryClientOrderId == entryClientOrderId) is { } record
            ? new(record.ClientOrderId, record.IsProtectiveStop, record.BrokerRejectedSubmission ? "rejected" : saleOrders.GetValueOrDefault(record.ClientOrderId)?.Status,
                saleOrders.GetValueOrDefault(record.ClientOrderId)?.FilledQuantity, saleOrders.GetValueOrDefault(record.ClientOrderId)?.FilledAveragePrice)
            : null;

    // Every purchase has its own order name, so a stock that is bought again is a new position.
    private static string PositionId(CohortHeldLot lot) => lot.EntryClientOrderId ?? $"{lot.Symbol}-{lot.EntryDate:yyyyMMdd}";
}
