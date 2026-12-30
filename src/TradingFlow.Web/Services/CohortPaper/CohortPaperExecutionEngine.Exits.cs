namespace TradingFlow.Web.Services.CohortPaper;

public sealed partial class CohortPaperExecutionEngine
{
    // How often one sale may be prepared again on the same day after its stop was put back before the sale was sent.
    private const int MostUnsentSales = 3;
    private const int CancelReads = 4;
    private static readonly TimeSpan CancelReadPause = TimeSpan.FromMilliseconds(300);

    // Exit only a reconciled lot and never cancel a sell that lacks exact ownership and remaining coverage.
    private async Task<CohortPlannedAction> ExecuteOrPlanSellAsync(
        CohortSleeveConfig cfg,
        CohortSleeveState sleeveState,
        CohortPaperStateDocument allState,
        CohortHeldLot lot,
        string reason,
        DateOnly sessionDate,
        DateTimeOffset nowUtc,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        bool executeWrites,
        CancellationToken ct)
    {
        var today = sleeveState.Orders.Where(o => o.SessionDate == sessionDate && SameSymbol(o.Symbol, lot.Symbol)).ToArray();
        var unsent = today.Count(IsUnsentSaleGivenUp);
        if (unsent >= MostUnsentSales)
            return ExitAction(lot, reason, "existing", $"prepared {unsent} times today without being sent; sell it yourself if it must go");
        var attempt = unsent + today.Count(o => o.BrokerRateLimited);
        var clientOrderId = CohortPaperStateStore.BuildClientOrderId(cfg.Cohort, sessionDate, lot.Symbol, "sell", attempt);
        var existingRecord = sleeveState.Orders.FirstOrDefault(o => o.ClientOrderId == clientOrderId);
        // A sale that was prepared but never sent goes on under its own ID, with shares and stop read again below.
        if (existingRecord is { SubmissionAttempted: true } or { HandoffAbandoned: true })
            return ExitAction(lot, reason, "existing", "recorded exit already attempted this session");
        var openSells = GetOpenSells(openOrders, lot.Symbol);
        if (!CanHandOffProtection(sleeveState, lot, openSells))
            return ExitAction(lot, reason, "skipped", "open sell ownership unresolved");

        var quote = saleQuotes[lot.Symbol] = await broker.GetLatestQuoteAsync(lot.Symbol, ct);
        var quoteError = ValidateQuote(quote, nowUtc, options);
        if (quoteError is not null)
            return ExitAction(lot, reason, "skipped", quoteError);

        var limitPrice = RoundDownCent(quote.BidPrice!.Value * (1m - options.SellLimitCollarPct));
        if (!executeWrites)
            return new("sell", lot.Symbol, lot.Quantity, limitPrice, null, reason, "planned");

        // A broker order bearing our ID without a durable intent is an ownership discrepancy.
        if (await broker.FindOrderByClientIdAsync(clientOrderId, ct) is not null)
            return ExitAction(lot, reason, "uncertain", "existing broker exit lacks a recorded submission");

        var currentPositions = await broker.GetPositionsAsync(ct);
        var currentOrders = await broker.GetOpenOrdersAsync(ct);
        openSells = GetOpenSells(currentOrders, lot.Symbol);
        if (!HasExactPositionAllocation(allState, lot, currentPositions) ||
            HasOpenBuy(lot, currentOrders) || !CanHandOffProtection(sleeveState, lot, openSells))
            return ExitAction(lot, reason, "uncertain", "fresh broker position or order ownership changed");

        var stop = openSells.SingleOrDefault();
        lot = BeginExitHandoff(allState, sleeveState, lot, stop, clientOrderId, limitPrice, reason, sessionDate, nowUtc);
        if (stop is not null)
        {
            if (!await TryCancelStopAsync(lot, stop, ct))
                return ExitAction(lot, reason, "pending", "Alpaca did not confirm the request to cancel the stop; the next check goes on from there");
            if (!await ConfirmStopCanceledAsync(lot, stop, ct))
                return ExitAction(lot, reason, "pending", "awaiting terminal stop cancellation and unchanged fills");
        }

        // Even a confirmed cancellation can race a fill or a new outside order. Read both snapshots again.
        currentPositions = await broker.GetPositionsAsync(ct);
        currentOrders = await broker.GetOpenOrdersAsync(ct);
        if (!HasExactPositionAllocation(allState, lot, currentPositions) ||
            currentOrders.Any(order => SameSymbol(order.Symbol, lot.Symbol)))
            return ExitAction(lot, reason, "pending", "shares or open orders changed during protective-stop handoff");

        var submitted = await SubmitRecordedExitAsync(allState, sleeveState, clientOrderId, limitPrice, ct);
        if (submitted is null)
            return ExitAction(lot, reason, "pending", "broker rejected the exit; awaiting fill reconciliation before restoring protection");
        logger.LogInformation("CohortPaper {Cohort} SELL {Qty} {Symbol} @ limit {Limit} (reason={Reason}, id={OrderId})",
            cfg.Cohort, lot.Quantity, lot.Symbol, limitPrice, reason, submitted.OrderId);
        return new("sell", lot.Symbol, lot.Quantity, limitPrice, null, reason, "submitted");
    }

    // A prepared sale that never reached Alpaca and whose stop was put back, or whose reason went away.
    private static bool IsUnsentSaleGivenUp(CohortSubmittedOrderRecord order) =>
        order is { Side: "sell", IsProtectiveStop: false, SubmissionAttempted: false, HandoffAbandoned: true };

    // A canceled stop may have filled while the process was away. Never reuse an earlier sell quantity.
    private void AbandonPendingExitHandoffs(CohortPaperStateDocument state, CohortSleeveState sleeve, CohortHeldLot lot, DateOnly sessionDate)
    {
        var changed = false;
        for (var i = 0; i < sleeve.Orders.Count; i++)
        {
            var order = sleeve.Orders[i];
            if (!order.IsProtectiveStop && order.Side == "sell" &&
                order.LotEntryClientOrderId == lot.EntryClientOrderId &&
                order.SessionDate == sessionDate &&
                !order.SubmissionAttempted && !order.HandoffAbandoned)
            {
                sleeve.Orders[i] = order with { HandoffAbandoned = true };
                changed = true;
            }
        }
        if (changed)
            stateStore.Save(state);
    }

    // Persist the handoff before any cancellation, preserving the legacy lot's baseline and proven stop identity.
    private CohortHeldLot BeginExitHandoff(CohortPaperStateDocument state, CohortSleeveState sleeve,
        CohortHeldLot lot, CohortOrderSnapshot? stop, string clientOrderId, decimal limitPrice, string reason,
        DateOnly sessionDate, DateTimeOffset nowUtc)
    {
        if (!lot.TrackEntryFills && lot.LegacyExitBaselineQuantity is null)
        {
            var tracked = lot with { LegacyExitBaselineQuantity = lot.Quantity };
            if (stop is not null && OwnsInitialStop(sleeve, lot, stop))
            {
                tracked = tracked with
                {
                    LegacyHandoffStopId = stop.OrderId,
                    LegacyHandoffStopFilledBefore = stop.FilledQuantity
                };
            }
            sleeve.Lots[sleeve.Lots.IndexOf(lot)] = tracked;
            lot = tracked;
        }
        sleeve.Orders.RemoveAll(order => order.ClientOrderId == clientOrderId && !order.SubmissionAttempted);
        sleeve.Orders.Add(new(clientOrderId, String.Empty, lot.Symbol, "sell", lot.Quantity, limitPrice,
            null, reason, sessionDate, nowUtc)
        {
            LotEntryClientOrderId = lot.EntryClientOrderId,
            HandoffStopBrokerOrderId = stop?.OrderId,
            SubmissionAttempted = false
        });
        stateStore.Save(state);
        return lot;
    }

    // Ask Alpaca to cancel the stop. A failure concerns only this stock: the prepared sale stays and the other stocks are checked.
    private async Task<bool> TryCancelStopAsync(CohortHeldLot lot, CohortOrderSnapshot stop, CancellationToken ct)
    {
        try
        {
            await broker.CancelOrderAsync(stop.OrderId, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Alpaca did not cancel the stop of {Symbol} for its sale.", lot.Symbol);
            return false;
        }
    }

    // Cancel acknowledgment alone cannot release shares. Require the exact order's terminal status, which Alpaca often
    // reports only a moment later, so read it a few times before leaving the sale to the next check.
    private async Task<bool> ConfirmStopCanceledAsync(CohortHeldLot lot, CohortOrderSnapshot before, CancellationToken ct)
    {
        var after = await broker.FindOrderByIdAsync(before.OrderId, ct);
        for (var read = 1; read < CancelReads && after?.Status == "pending_cancel"; read++)
        {
            await Task.Delay(CancelReadPause, ct);
            after = await broker.FindOrderByIdAsync(before.OrderId, ct);
        }
        return after is not null && MatchesVerifiedStop(lot, after, before.OrderId) &&
            after.ClientOrderId == before.ClientOrderId && after.RequestedQuantity == before.RequestedQuantity &&
            after.FilledQuantity == before.FilledQuantity && after.Status is "canceled" or "expired";
    }

    // Persist the attempt and fresh limit price before POST. Only an explicit rejection can initiate recovery without a broker ID.
    private async Task<CohortOrderSnapshot?> SubmitRecordedExitAsync(CohortPaperStateDocument state,
        CohortSleeveState sleeve, string clientOrderId, decimal limitPrice, CancellationToken ct)
    {
        var index = sleeve.Orders.FindIndex(o => o.ClientOrderId == clientOrderId);
        var record = sleeve.Orders[index] with { SubmissionAttempted = true, LimitPrice = limitPrice };
        sleeve.Orders[index] = record;
        stateStore.Save(state);
        try
        {
            var submitted = await broker.SubmitLimitOrderAsync(new(record.ClientOrderId, record.Symbol, "sell",
                record.WholeQuantity, record.LimitPrice, null), ct);
            SaveBrokerOrderIdentity(state, sleeve, record, submitted);
            return submitted;
        }
        catch (HttpRequestException ex) when (IsExplicitRejection(ex))
        {
            sleeve.Orders[index] = record with { BrokerRejectedSubmission = true, BrokerRateLimited = IsRateLimit(ex) };
            stateStore.Save(state);
            logger.LogWarning(ex, "CohortPaper broker rejected exit {ClientOrderId}; awaiting order and share reconciliation.", clientOrderId);
            return null;
        }
    }

    // Defensive shares are pooled. Stock exits require a verified owner and a live stop on both reads.
    private static bool CanHandOffProtection(CohortSleeveState sleeve, CohortHeldLot lot, CohortOrderSnapshot[] sells) =>
        lot.IsDefensiveAsset
            ? sells.Length == 0 && lot.TrackEntryFills
            : sells.Length == 1 && HasExactStopCoverage(sleeve, lot, sells[0]);

    // The total broker holding must exactly equal the recorded allocations before releasing any shares.
    private static bool HasExactPositionAllocation(CohortPaperStateDocument state, CohortHeldLot lot,
        IReadOnlyList<CohortPositionSnapshot> positions)
    {
        var allocations = state.Sleeves.Values.SelectMany(s => s.Lots)
            .Where(other => SameSymbol(other.Symbol, lot.Symbol)).ToArray();
        if (allocations.Length == 0 ||
            (allocations.Length > 1 && allocations.Any(other => !other.IsDefensiveAsset)))
            return false;
        return positions.SingleOrDefault(p => SameSymbol(p.Symbol, lot.Symbol))?.Quantity ==
            allocations.Sum(other => other.Quantity);
    }

    // An unsettled buy can increase the shares during an exit and must finish first.
    private static bool HasOpenBuy(CohortHeldLot lot, IReadOnlyList<CohortOrderSnapshot> orders) =>
        orders.Any(o => o.Side == "buy" && SameSymbol(o.Symbol, lot.Symbol));

    // Include the specific handoff condition in the operator-visible action.
    private static CohortPlannedAction ExitAction(CohortHeldLot lot, string reason, string status, string detail) =>
        new("sell", lot.Symbol, lot.Quantity, null, null, $"{reason} ({detail})", status);
}
