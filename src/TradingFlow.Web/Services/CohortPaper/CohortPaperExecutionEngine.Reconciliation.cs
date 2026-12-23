namespace TradingFlow.Web.Services.CohortPaper;

public sealed partial class CohortPaperExecutionEngine
{
    private sealed record LotEvidence(int Shares, bool EntryPending, bool SellPending,
        bool CanRestoreStop, string? Problem = null);

    // Reconcile each allocation using its own fills, then compare the pooled quantity against the broker.
    // A mismatch leaves every allocation of that symbol intact and prevents further orders for it.
    private async Task<(List<string> Problems, HashSet<string> UncertainSymbols)> ReconcileAndProtectAsync(
        CohortPaperStateDocument state,
        IReadOnlyDictionary<string, CohortPositionSnapshot> positions,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        DateOnly sessionDate, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var problems = new List<string>();
        var uncertain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allocations = state.Sleeves.Values.SelectMany(sleeve =>
            sleeve.Lots.Select(lot => (Sleeve: sleeve, Lot: lot))).ToArray();
        foreach (var group in allocations.GroupBy(a => a.Lot.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            var owners = group.ToArray();
            if (owners.Length > 1 && owners.Any(a => !a.Lot.IsDefensiveAsset))
            {
                problems.Add($"{group.Key}: multiple sleeve allocations claim the same stock.");
                uncertain.Add(group.Key);
                continue;
            }

            var evidence = new List<LotEvidence>();
            foreach (var owner in owners)
                evidence.Add(await ReadLotEvidenceAsync(owner.Sleeve, owner.Lot, ct));

            var brokerShares = positions.GetValueOrDefault(group.Key)?.Quantity ?? 0m;
            if (evidence.Any(e => e.Problem is not null) || evidence.Sum(e => e.Shares) != brokerShares)
            {
                var details = String.Join(" ", evidence.Select(e => e.Problem).Where(p => p is not null));
                problems.Add($"{group.Key}: recorded fills account for {evidence.Sum(e => e.Shares)} shares, broker reports {brokerShares}. {details}");
                uncertain.Add(group.Key);
                continue;
            }

            for (var index = 0; index < owners.Length; index++)
            {
                var (sleeve, lot) = owners[index];
                var result = evidence[index];
                var openSells = GetOpenSells(openOrders, lot.Symbol);
                if (result.EntryPending)
                {
                    if (result.Shares > 0)
                        problems.Add($"{lot.Symbol}: entry partially filled and not terminal; protection of current shares is uncertain.");
                    uncertain.Add(lot.Symbol);
                    continue;
                }
                if (result.Shares == 0)
                {
                    // Closed orders can be retained in the audit ledger. Only broker-proven flat lots are removed.
                    if (result.SellPending || openSells.Length > 0)
                    {
                        problems.Add($"{lot.Symbol}: sell is still pending despite zero attributed shares.");
                        uncertain.Add(lot.Symbol);
                        continue;
                    }
                    sleeve.Lots.Remove(lot);
                    continue;
                }

                // Preserve original legacy share baseline before reducing Quantity on partial fills so fills are never double-subtracted.
                var reconciled = !lot.TrackEntryFills && lot.LegacyExitBaselineQuantity is null && result.Shares != lot.Quantity
                    ? lot with { Quantity = result.Shares, LegacyExitBaselineQuantity = lot.Quantity }
                    : lot with { Quantity = result.Shares };
                sleeve.Lots[sleeve.Lots.IndexOf(lot)] = reconciled;
                if (result.SellPending)
                {
                    problems.Add($"{lot.Symbol}: an exit or stop fill is still pending; wait for its terminal status.");
                    uncertain.Add(lot.Symbol);
                    continue;
                }
                if (lot.IsDefensiveAsset)
                {
                    if (openSells.Length > 0)
                    {
                        problems.Add($"{lot.Symbol}: an open sell reserves pooled defensive shares; wait for its reconciliation.");
                        uncertain.Add(lot.Symbol);
                    }
                    continue;
                }

                if (openSells.Length == 1 && HasExactStopCoverage(sleeve, reconciled, openSells[0]))
                    continue;

                if (openSells.Length == 0 && result.CanRestoreStop && !options.DryRun &&
                    options.Sleeves.Any(cfg => cfg.Enabled && cfg.Cohort.Equals(sleeve.Cohort, StringComparison.OrdinalIgnoreCase)))
                {
                    // After a restart, restore protection on the confirmed remainder before asking for signals.
                    // An interrupted sell never inherits a new quantity or competes with the replacement stop.
                    AbandonPendingExitHandoffs(state, sleeve, reconciled, sessionDate);
                    uncertain.Add(lot.Symbol);
                    if (HasRejectedStopRestoreThisSession(sleeve, reconciled, sessionDate))
                    {
                        problems.Add($"{lot.Symbol}: GTC stop restoration was rejected earlier this session; manual review required.");
                        continue;
                    }
                    stateStore.Save(state);
                    var rejectionDetail = await RestoreStopAsync(state, sleeve, reconciled, sessionDate, nowUtc, ct);
                    if (rejectionDetail is not null)
                    {
                        problems.Add(rejectionDetail);
                        continue;
                    }
                    problems.Add($"{lot.Symbol}: awaiting broker confirmation of the restored GTC stop.");
                    continue;
                }
                problems.Add($"{lot.Symbol}: expected one executable owned stop for {result.Shares} shares; found {openSells.Length} open sell order(s).");
            }
        }
        return (problems, uncertain);
    }

    // Derive remaining shares from the entry and every exactly attributed sale or protective stop.
    // Old lots stay at their recorded quantity until an explicitly verified exit starts.
    private async Task<LotEvidence> ReadLotEvidenceAsync(CohortSleeveState sleeve, CohortHeldLot lot, CancellationToken ct)
    {
        var originalShares = lot.LegacyExitBaselineQuantity ?? lot.Quantity;
        if (String.IsNullOrWhiteSpace(lot.EntryClientOrderId))
            return new(originalShares, false, false, false, "Missing lot entry identity.");
        var sales = sleeve.Orders.Where(o => o.Side == "sell" && o.LotEntryClientOrderId == lot.EntryClientOrderId).ToArray();
        if (sleeve.Orders.Any(o => o.Side == "sell" && o.LotEntryClientOrderId is null &&
            SameSymbol(o.Symbol, lot.Symbol) && o.SessionDate >= lot.EntryDate))
            return new(originalShares, false, false, false, "Historical sell does not identify its entry lot.");

        CohortOrderSnapshot? dayStop = null;
        if (lot.TrackEntryFills)
        {
            var entry = sleeve.Orders.SingleOrDefault(o => o.Side == "buy" && o.ClientOrderId == lot.EntryClientOrderId);
            if (entry is null || await ReadRecordedOrderAsync(sleeve, entry, ct) is not { } entryOrder ||
                !ValidFillQuantity(entryOrder))
                return new(originalShares, false, false, false, "Cannot verify the exact entry order and its fills.");
            originalShares = (int)entryOrder.FilledQuantity;
            if (!IsTerminal(entryOrder))
                return new(originalShares, true, false, false);
            if (!lot.IsDefensiveAsset && originalShares > 0)
            {
                var legs = entryOrder.Legs.Where(leg => OwnsInitialStop(sleeve, lot, leg)).ToArray();
                if (legs.Length != 1 || entryOrder.Legs.Count != 1 || legs[0].TimeInForce != "day" ||
                    legs[0].StopPrice != lot.StopLossPrice || !ValidFillQuantity(legs[0]) ||
                    legs[0].RequestedQuantity != originalShares)
                    return new(originalShares, false, false, false, "Cannot identify one DAY stop from the filled OTO entry.");
                dayStop = legs[0];
            }
        }
        else if (lot.LegacyHandoffStopId is { } stopId)
        {
            dayStop = await broker.FindOrderByIdAsync(stopId, ct);
            if (dayStop is null || !MatchesVerifiedStop(lot, dayStop, stopId))
                return new(originalShares, false, false, false, "Cannot verify the legacy stop involved in the exit handoff.");
        }

        decimal remaining = originalShares;
        var canRestore = false;
        var sellPending = false;
        if (dayStop is not null)
        {
            if (!ValidFillQuantity(dayStop) || dayStop.FilledQuantity < lot.LegacyHandoffStopFilledBefore)
                return new(originalShares, false, false, false, "DAY stop fill quantity cannot be verified.");
            remaining -= dayStop.FilledQuantity - lot.LegacyHandoffStopFilledBefore;
            canRestore = PermitsRestoration(dayStop, sales);
            sellPending = !IsTerminal(dayStop) && !IsExecutableStop(dayStop);
        }

        foreach (var sale in sales)
        {
            if (!sale.SubmissionAttempted)
                continue;
            var order = await ReadRecordedOrderAsync(sleeve, sale, ct);
            if (order is null && sale.BrokerRejectedSubmission &&
                await broker.FindOrderByClientIdAsync(sale.ClientOrderId, ct) is null)
                continue;
            if (order is null || !ValidFillQuantity(order))
                return new(originalShares, false, false, false, $"Cannot verify sell order {sale.ClientOrderId}; awaiting broker evidence.");
            remaining -= order.FilledQuantity;
            if (sale.IsProtectiveStop)
            {
                canRestore = PermitsRestoration(order, sales);
                sellPending |= !IsTerminal(order) && !IsExecutableStop(order);
            }
            else
            {
                sellPending |= !IsTerminal(order);
            }
        }
        if (remaining < 0 || remaining > Int32.MaxValue)
            return new(originalShares, false, false, false, "Attributed sales exceed the lot's original shares.");
        return new((int)remaining, false, sellPending, canRestore && !sellPending);
    }

    // Permit a new GTC stop only after a confirmed expiry or our own recorded cancellation handoff.
    private static bool PermitsRestoration(CohortOrderSnapshot stop, IReadOnlyList<CohortSubmittedOrderRecord> sales) =>
        stop.Status == "expired" || (stop.Status == "canceled" &&
            sales.Any(s => !s.IsProtectiveStop && s.HandoffStopBrokerOrderId == stop.OrderId));

    // A saved order intent cannot prove fills until its broker identity and immutable terms match.
    private async Task<CohortOrderSnapshot?> ReadRecordedOrderAsync(
        CohortSleeveState sleeve, CohortSubmittedOrderRecord record, CancellationToken ct)
    {
        var order = await broker.FindOrderByClientIdAsync(record.ClientOrderId, ct);
        if (order is null || order.ClientOrderId != record.ClientOrderId ||
            (!String.IsNullOrEmpty(record.BrokerOrderId) && order.OrderId != record.BrokerOrderId) ||
            String.IsNullOrWhiteSpace(order.OrderId) || !SameSymbol(record.Symbol, order.Symbol) ||
            order.Side != record.Side || order.RequestedQuantity != record.WholeQuantity ||
            !String.IsNullOrEmpty(order.ReplacedByOrderId))
            return null;
        var termsMatch = record.IsProtectiveStop
            ? order.OrderType == "stop" && order.TimeInForce == "gtc" && order.StopPrice == record.StopLossPrice
            : order.OrderType == "limit" && order.LimitPrice == record.LimitPrice;
        if (!termsMatch)
            return null;
        if (String.IsNullOrEmpty(record.BrokerOrderId))
            sleeve.Orders[sleeve.Orders.IndexOf(record)] = record with { BrokerOrderId = order.OrderId };
        return order;
    }

    // Persist the entry and its reserved shares before POST; roll back the phantom lot only on explicit 400/422 rejection.
    private async Task<CohortOrderSnapshot?> SubmitTrackedEntryAsync(CohortPaperStateDocument state,
        CohortSleeveState sleeve, CohortHeldLot lot, string reason, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var record = new CohortSubmittedOrderRecord(lot.EntryClientOrderId!, String.Empty, lot.Symbol,
            "buy", lot.Quantity, lot.EntryPrice, lot.StopLossPrice, reason, lot.EntryDate, nowUtc);
        var trackedLot = lot with { TrackEntryFills = true };
        sleeve.Lots.Add(trackedLot);
        sleeve.Orders.Add(record);
        stateStore.Save(state);
        try
        {
            var submitted = await broker.SubmitLimitOrderAsync(new(record.ClientOrderId, lot.Symbol, "buy",
                lot.Quantity, lot.EntryPrice, lot.StopLossPrice), ct);
            SaveBrokerOrderIdentity(state, sleeve, record, submitted);
            return submitted;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
        {
            if (await broker.FindOrderByClientIdAsync(record.ClientOrderId, ct) is { } existing)
            {
                SaveBrokerOrderIdentity(state, sleeve, record, existing);
                return existing;
            }
            sleeve.Lots.Remove(trackedLot);
            var idx = sleeve.Orders.IndexOf(record);
            if (idx >= 0) sleeve.Orders[idx] = record with { BrokerRejectedSubmission = true };
            stateStore.Save(state);
            logger.LogWarning(ex, "CohortPaper broker rejected entry {ClientOrderId} (HTTP {Status}); phantom lot rolled back.",
                record.ClientOrderId, (int?)ex.StatusCode);
            return null;
        }
    }

    // Persist the POST result independently of Market Predictor availability or later sleeve failures.
    private void SaveBrokerOrderIdentity(CohortPaperStateDocument state, CohortSleeveState sleeve,
        CohortSubmittedOrderRecord record, CohortOrderSnapshot order)
    {
        if (order.ClientOrderId != record.ClientOrderId || String.IsNullOrWhiteSpace(order.OrderId))
            throw new InvalidDataException($"Broker did not confirm the requested order {record.ClientOrderId}.");
        sleeve.Orders[sleeve.Orders.IndexOf(record)] = record with { BrokerOrderId = order.OrderId };
        stateStore.Save(state);
    }

    // Re-read positions and all open orders immediately before sending a standalone protective stop.
    // A changed snapshot or rejection must remain visible as an unresolved coverage problem.
    private async Task<string?> RestoreStopAsync(CohortPaperStateDocument state, CohortSleeveState sleeve,
        CohortHeldLot lot, DateOnly sessionDate, DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (lot.StopLossPrice is not > 0m)
            return $"{lot.Symbol}: missing recorded stop price, no restoration submitted.";
        var currentPositions = await broker.GetPositionsAsync(ct);
        var currentOrders = await broker.GetOpenOrdersAsync(ct);
        if (currentPositions.SingleOrDefault(p => SameSymbol(p.Symbol, lot.Symbol))?.Quantity != lot.Quantity ||
            currentOrders.Any(o => SameSymbol(o.Symbol, lot.Symbol)))
            return $"{lot.Symbol}: shares or orders changed during reconciliation, no restoration submitted.";
        var sequence = sleeve.Orders.Count(o => o.IsProtectiveStop && SameSymbol(o.Symbol, lot.Symbol) && o.SessionDate == sessionDate);
        var clientId = CohortPaperStateStore.BuildClientOrderId(sleeve.Cohort, sessionDate, lot.Symbol, "stop", sequence);
        if (await broker.FindOrderByClientIdAsync(clientId, ct) is not null)
            throw new InvalidOperationException($"Unexpected broker order already exists for GTC protection {clientId}.");
        var record = new CohortSubmittedOrderRecord(clientId, String.Empty, lot.Symbol, "sell", lot.Quantity,
            0m, lot.StopLossPrice, "verified_overnight_protection", sessionDate, nowUtc)
        {
            LotEntryClientOrderId = lot.EntryClientOrderId,
            IsProtectiveStop = true
        };
        sleeve.Orders.Add(record);
        stateStore.Save(state);
        try
        {
            var submitted = await broker.SubmitStopOrderAsync(new(clientId, lot.Symbol, lot.Quantity, lot.StopLossPrice.Value), ct);
            SaveBrokerOrderIdentity(state, sleeve, record, submitted);
            logger.LogInformation("CohortPaper {Cohort} protecting {Qty} {Symbol} with GTC stop {Stop} ({OrderId}).",
                sleeve.Cohort, lot.Quantity, lot.Symbol, lot.StopLossPrice, submitted.OrderId);
            return null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
        {
            if (await broker.FindOrderByClientIdAsync(clientId, ct) is { } existing)
            {
                SaveBrokerOrderIdentity(state, sleeve, record, existing);
                return null;
            }
            var idx = sleeve.Orders.IndexOf(record);
            if (idx >= 0) sleeve.Orders[idx] = record with { BrokerRejectedSubmission = true };
            stateStore.Save(state);
            logger.LogWarning(ex, "CohortPaper broker rejected GTC stop restore {ClientOrderId} (HTTP {Status}); manual review required.",
                clientId, (int?)ex.StatusCode);
            return $"{lot.Symbol}: broker rejected GTC stop restoration (HTTP {(int?)ex.StatusCode}); new buys blocked until reviewed.";
        }
    }

    // Prevents repeating rejected stop restoration on every poll when Alpaca rejected the stop price this session.
    private static bool HasRejectedStopRestoreThisSession(
        CohortSleeveState sleeve, CohortHeldLot lot, DateOnly sessionDate) =>
        sleeve.Orders.Any(o =>
            o.IsProtectiveStop && o.LotEntryClientOrderId == lot.EntryClientOrderId &&
            o.SessionDate == sessionDate && o.BrokerRejectedSubmission &&
            o.StopLossPrice == lot.StopLossPrice);

    // Verify both ownership and executable remaining stop shares; other sells are never interchangeable.
    private static bool HasExactStopCoverage(CohortSleeveState sleeve, CohortHeldLot lot, CohortOrderSnapshot order) =>
        OwnsStockStop(sleeve, lot, order) &&
        IsExecutableStop(order) &&
        order.StopPrice == lot.StopLossPrice && ValidFillQuantity(order) &&
        order.RequestedQuantity - order.FilledQuantity == lot.Quantity;

    // A standalone stop is owned only through its persisted order identity and entry-lot link.
    private static bool OwnsStockStop(CohortSleeveState sleeve, CohortHeldLot lot, CohortOrderSnapshot order) =>
        OwnsInitialStop(sleeve, lot, order) ||
        (order.Side == "sell" && order.OrderType == "stop" && order.TimeInForce == "gtc" &&
         String.IsNullOrEmpty(order.ReplacedByOrderId) && SameSymbol(order.Symbol, lot.Symbol) &&
         sleeve.Orders.Count(record => record.IsProtectiveStop && record.ClientOrderId == order.ClientOrderId &&
            record.BrokerOrderId == order.OrderId && record.LotEntryClientOrderId == lot.EntryClientOrderId &&
            record.WholeQuantity == order.RequestedQuantity && record.StopLossPrice == order.StopPrice) == 1);

    // A conditional stop is owned only when Alpaca identifies the exact recorded buy as its parent.
    private static bool OwnsInitialStop(CohortSleeveState sleeve, CohortHeldLot lot, CohortOrderSnapshot order) =>
        order.OrderType is "stop" or "stop_limit" && order.Side == "sell" && SameSymbol(lot.Symbol, order.Symbol) &&
        String.IsNullOrEmpty(order.ReplacedByOrderId) &&
        !String.IsNullOrWhiteSpace(lot.EntryClientOrderId) &&
        !String.IsNullOrWhiteSpace(order.ParentOrderId) &&
        order.ParentClientOrderId == lot.EntryClientOrderId &&
        sleeve.Orders.Count(entry => entry.ClientOrderId == lot.EntryClientOrderId &&
            entry.BrokerOrderId == order.ParentOrderId && entry.Side == "buy" && SameSymbol(entry.Symbol, lot.Symbol)) == 1;

    // All sell-order checks use the broker's complete open-order snapshot for this exact symbol.
    private static CohortOrderSnapshot[] GetOpenSells(IReadOnlyList<CohortOrderSnapshot> orders, string symbol) =>
        orders.Where(o => o.Side == "sell" && SameSymbol(o.Symbol, symbol)).ToArray();

    // Replacements and done-for-day orders are ambiguous for share reuse until further broker evidence.
    private static bool IsTerminal(CohortOrderSnapshot order) =>
        order.Status is "filled" or "canceled" or "expired" or "rejected";

    // Only whole-share fills in the requested quantity range can change a sleeve's allocation.
    private static bool ValidFillQuantity(CohortOrderSnapshot order) =>
        order.FilledQuantity >= 0m && order.FilledQuantity <= order.RequestedQuantity &&
        order.FilledQuantity <= Int32.MaxValue && Decimal.Truncate(order.FilledQuantity) == order.FilledQuantity &&
        (order.Status != "filled" || order.FilledQuantity == order.RequestedQuantity);

    // Broker symbols are canonicalized; retain case-insensitive comparison for durable legacy state.
    private static bool SameSymbol(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    // A terminal direct lookup may omit the parent fields; the handoff already saved the proven owned ID.
    private static bool MatchesVerifiedStop(CohortHeldLot lot, CohortOrderSnapshot order, string id) =>
        order.OrderId == id && SameSymbol(order.Symbol, lot.Symbol) && order.Side == "sell" &&
        order.OrderType is "stop" or "stop_limit" && order.StopPrice == lot.StopLossPrice &&
        String.IsNullOrEmpty(order.ReplacedByOrderId) && ValidFillQuantity(order);

    // Only statuses that can execute a stop count as live protective coverage.
    private static bool IsExecutableStop(CohortOrderSnapshot order) =>
        order.Status is "new" or "partially_filled" or "accepted_for_bidding";
}
