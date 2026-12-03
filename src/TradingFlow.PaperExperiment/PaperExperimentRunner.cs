using System.Text.Json;
using System.Text.RegularExpressions;

namespace TradingFlow.PaperExperiment;

public sealed class PaperExperimentRunner : IDisposable
{
    private readonly IPaperBroker broker;
    private readonly IExperimentClock clock;
    private readonly bool ownsBroker;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Production construction has no configurable host or caller-supplied HttpClient.
    public PaperExperimentRunner(string keyId, string secretKey)
        : this(new AlpacaPaperBroker(keyId, secretKey), new SystemExperimentClock()) => ownsBroker = true;

    // Tests inject a broker and clock; this never constructs a network transport.
    public PaperExperimentRunner(IPaperBroker broker, IExperimentClock? clock = null)
    {
        this.broker = broker;
        this.clock = clock ?? new SystemExperimentClock();
    }

    internal DateTimeOffset UtcNow => clock.UtcNow;
    internal Task<AccountSnapshot> ReadAccountAsync(CancellationToken ct) => broker.GetAccountAsync(ct);
    internal void BindCoordinationEvidence(string directory)
    {
        if (broker is AlpacaPaperBroker alpaca) alpaca.EvidenceDirectory = directory;
    }

    internal async Task<MarketSession> PreviousSessionAsync(DateTimeOffset open, CancellationToken ct)
    {
        var date = NyDate(open);
        for (var day = date.AddDays(-1); day >= date.AddDays(-20); day = day.AddDays(-1))
        {
            var session = await broker.GetSessionAsync(day, ct);
            if (session is null) continue;
            if (session.Date != day || session.CloseUtc <= session.OpenUtc || session.CloseUtc >= open)
                throw new InvalidDataException("Invalid preceding exchange session.");
            return session;
        }
        throw new InvalidDataException("Preceding exchange session is unavailable.");
    }

    // Count real exchange sessions, including holidays and DST, rather than adding weekdays.
    internal async Task<DateTimeOffset> SessionOffsetAsync(DateTimeOffset open, int offset, CancellationToken ct)
    {
        if (offset is < 0 or > 10) throw new ArgumentOutOfRangeException(nameof(offset));
        var date = NyDate(open);
        var initial = await broker.GetSessionAsync(date, ct);
        if (initial is null || initial.Date != date || initial.OpenUtc != open || initial.CloseUtc <= open)
            throw new InvalidDataException("Rolling boundary is not an exchange opening time.");
        var found = 0;
        for (var day = date; day <= date.AddDays(60); day = day.AddDays(1))
        {
            var session = day == date ? initial : await broker.GetSessionAsync(day, ct);
            if (session is null) continue;
            if (session.Date != day || NyDate(session.OpenUtc) != day || session.CloseUtc <= session.OpenUtc)
                throw new InvalidDataException("Invalid exchange session in rolling horizon.");
            if (found++ == offset) return session.OpenUtc;
        }
        throw new InvalidDataException("Exchange calendar did not supply the complete rolling horizon.");
    }

    // Reconcile one frozen cohort, then preview or perform only currently due, regular-session actions.
    public async Task<CycleResult> RunOnceAsync(RunSpec spec, bool execute, CancellationToken cancellationToken = default)
    {
        ValidateSpec(spec);
        using var lease = PaperStateStore.AcquireLock(spec);
        if (broker is AlpacaPaperBroker alpaca) alpaca.EvidenceDirectory = Path.Combine(spec.StateDirectory, "receipts");
        var store = new PaperStateStore(spec);
        var state = store.Load(spec);
        ValidateState(spec, state);
        await ValidateScheduleAsync(spec, cancellationToken);
        ValidateAccount(spec, await broker.GetAccountAsync(cancellationToken));
        await RefreshOrdersAsync(state, cancellationToken);
        var positions = await broker.GetPositionsAsync(cancellationToken);
        var openOrders = await broker.GetOpenOrdersAsync(cancellationToken);
        ValidateReconciliation(spec, state, positions, openOrders);
        foreach (var symbol in spec.Symbols)
        {
            var asset = await broker.GetAssetAsync(symbol, cancellationToken);
            if (asset.Symbol != symbol || !asset.Tradable || !asset.Fractionable || asset.Status != "active" || asset.AssetClass != "us_equity")
                throw new InvalidOperationException($"{symbol} is not an active, tradable, fractionable US equity.");
        }
        var market = await ObserveSessionAsync(cancellationToken);
        if (!execute)
        {
            if (state.Orders.Count == 0) await ValidateEntryResourcesAsync(spec, state, cancellationToken);
            return Result("preview", $"Read-only preflight passed: {spec.Symbols.Count} symbols × ${spec.PerSymbolUsd}; maximum ${spec.Symbols.Count * spec.PerSymbolUsd}. Clock open={market.IsRegular}. Entry {spec.Entry:O}; exit {spec.Exit:O}. No stop orders.", state);
        }
        if (state.Completed)
        {
            SaveFinalReport(spec, state);
            return Result("completed", "Run-owned shares are flat; no reentry is permitted.", state);
        }
        var now = clock.UtcNow;
        if (now < spec.Entry) return Result("waiting", "Entry window has not opened.", state);
        if (now >= spec.Entry.AddMinutes(5))
        {
            state.EntryClosed = true;
            store.Save(state);
        }
        if (!market.IsRegular) return Result("waiting", "Broker clock and exchange calendar do not both confirm regular hours; no order writes.", state);
        if (state.EntryClosed && await CancelPendingEntriesAsync(spec, state, store, cancellationToken))
            return Result("canceling_entries", "Late or due-exit entry orders were canceled; terminal confirmation is required before selling.", state);
        if (state.EntryClosed && state.Orders.Any(o => o.Intent.Side == "buy" && o.SubmissionAttempted && o.Observation is null))
            throw new InvalidOperationException("An entry submission remains unacknowledged after the cutoff; no new buy or sell is allowed until its client ID is reconciled.");
        if (now >= spec.Exit) return await ExitAsync(spec, state, store, cancellationToken);
        if (state.EntryClosed) return Result("holding", "Entry window is closed permanently; holding only actual run fills until the scheduled exit.", state);
        return await EnterAsync(spec, state, store, cancellationToken);
    }

    // Reject malformed or widened plans independently of receipt parsing in the Windows entrypoint.
    private static void ValidateSpec(RunSpec spec)
    {
        if (!Regex.IsMatch(spec.DecisionHash, "^[a-fA-F0-9]{64}$") || !Guid.TryParse(spec.ExpectedAccountId, out _) ||
            spec.Symbols.Count is < 1 or > 5 || spec.Symbols.Distinct(StringComparer.Ordinal).Count() != spec.Symbols.Count ||
            spec.Symbols.Any(s => !Regex.IsMatch(s, "^[A-Z][A-Z0-9.-]{0,14}$")) ||
            spec.PerSymbolUsd <= 0 || spec.PerSymbolUsd > 2000 || spec.PerSymbolUsd * spec.Symbols.Count > 10000 ||
            spec.Entry >= spec.Exit || string.IsNullOrWhiteSpace(spec.StateDirectory))
            throw new InvalidDataException("Frozen run must have a SHA-256 receipt identity, explicit account UUID, distinct symbols, at most $2,000 each and $10,000 total, and ordered entry/exit times.");
    }

    // Structurally corrupt state may not mint new intents, change ownership, or skip an earlier exit attempt.
    private static void ValidateState(RunSpec spec, PaperState state)
    {
        var buys = state.Orders.Where(o => o.Intent.Side == "buy").ToArray();
        if ((state.Orders.Count != 0 && buys.Length != spec.Symbols.Count) ||
            state.Orders.Select(o => o.Intent.ClientOrderId).Distinct(StringComparer.Ordinal).Count() != state.Orders.Count ||
            (state.Completed && (!state.EntryClosed || state.CompletedAtUtc is null)))
            throw new InvalidDataException("Paper state cohort or completion structure is corrupt.");
        foreach (var symbol in spec.Symbols)
        {
            var entries = buys.Where(o => o.Intent.Symbol == symbol).ToArray();
            if (state.Orders.Count > 0 && entries.Length != 1) throw new InvalidDataException("Paper state entry cohort is incomplete or duplicated.");
            var sellAttempt = 0;
            foreach (var saved in state.Orders.Where(o => o.Intent.Symbol == symbol))
            {
                var intent = saved.Intent;
                var isBuy = intent.Side == "buy";
                var sequence = isBuy ? 0 : sellAttempt++;
                if (intent.Side is not ("buy" or "sell") || intent.ClientOrderId != ClientId(spec, symbol, intent.Side, sequence) ||
                    (isBuy && (intent.Notional != spec.PerSymbolUsd || intent.Quantity is not null)) ||
                    (!isBuy && (intent.Notional is not null || intent.Quantity is not > 0 || !state.EntryClosed)) ||
                    (saved.Observation is not null && !saved.SubmissionAttempted))
                    throw new InvalidDataException("Paper state intent differs from its frozen cohort.");
                if (saved.Observation is not null) ValidateOrder(saved, saved.Observation);
            }
        }
        if (state.Orders.Any(o => !spec.Symbols.Contains(o.Intent.Symbol)) ||
            (state.Completed && spec.Symbols.Any(s => OwnedQuantity(state, s) != 0)))
            throw new InvalidDataException("Paper state contains foreign symbols or a nonflat completion.");
    }

    // The frozen dates must resolve to real calendar opens; early-close sessions remain broker-authoritative.
    private async Task ValidateScheduleAsync(RunSpec spec, CancellationToken ct)
    {
        foreach (var expected in new[] { spec.Entry, spec.Exit })
        {
            var date = NyDate(expected);
            var session = await broker.GetSessionAsync(date, ct);
            if (session is null || session.Date != date || session.OpenUtc != expected || session.CloseUtc <= session.OpenUtc)
                throw new InvalidDataException($"Frozen time {expected:O} is not the broker calendar's opening time for {date}.");
        }
    }

    // Both independent clocks must agree with today's calendar, including its actual close, just before writes.
    private async Task<(bool IsRegular, MarketSession? Session)> ObserveSessionAsync(CancellationToken ct)
    {
        var observed = await broker.GetClockAsync(ct);
        var now = clock.UtcNow;
        if ((now - observed.TimestampUtc).Duration() > TimeSpan.FromSeconds(30))
            throw new InvalidOperationException("Alpaca clock differs from local UTC by over 30 seconds.");
        var date = NyDate(now);
        var session = await broker.GetSessionAsync(date, ct);
        if (session is not null && (session.Date != date || session.CloseUtc <= session.OpenUtc || NyDate(session.OpenUtc) != date || NyDate(session.CloseUtc) != date))
            throw new InvalidDataException("Broker calendar returned an invalid current session.");
        return (session is not null && observed.IsOpen && now >= session.OpenUtc && now < session.CloseUtc &&
            observed.TimestampUtc >= session.OpenUtc && observed.TimestampUtc < session.CloseUtc, session);
    }

    // UUID binding and every account restriction are enforced on reads and again immediately before mutation.
    private static void ValidateAccount(RunSpec spec, AccountSnapshot account)
    {
        if (!string.Equals(account.Id, spec.ExpectedAccountId, StringComparison.OrdinalIgnoreCase) ||
            account.Status != "ACTIVE" || account.AccountBlocked || account.TradingBlocked || account.TradeSuspended)
            throw new InvalidOperationException("Paper account ID or active/trading restriction checks failed.");
    }

    // Refresh every intent by stable client ID, preserving fill monotonicity and refusing missing acknowledged orders.
    private async Task RefreshOrdersAsync(PaperState state, CancellationToken ct)
    {
        foreach (var order in state.Orders)
        {
            var latest = await broker.FindOrderAsync(order.Intent.ClientOrderId, ct);
            if (latest is null)
            {
                if (order.Observation is not null) throw new InvalidOperationException("An acknowledged broker order disappeared; reconcile before continuing.");
                continue;
            }
            ValidateOrder(order, latest);
            order.SubmissionAttempted = true;
            order.Observation = latest;
        }
    }

    // Broker identity, order shape and cumulative fills must remain exactly consistent with our saved intent.
    private static void ValidateOrder(OrderState saved, OrderObservation order)
    {
        var intent = saved.Intent;
        if (order.ClientOrderId != intent.ClientOrderId || order.Symbol != intent.Symbol || order.Side != intent.Side ||
            order.Type != "market" || order.TimeInForce != "day" || order.ExtendedHours || order.OrderClass != "simple" ||
            order.FilledQuantity < 0 || (order.FilledQuantity > 0 && order.FilledAveragePrice is not > 0) ||
            order.FilledQuantity < (saved.Observation?.FilledQuantity ?? 0) ||
            (intent.Notional.HasValue && order.Notional != intent.Notional) ||
            (intent.Quantity.HasValue && (order.Quantity != intent.Quantity || order.FilledQuantity > intent.Quantity)) ||
            order.Status is "replaced" or "pending_replace" ||
            (saved.Observation is not null && saved.Observation.Id != order.Id))
            throw new InvalidOperationException($"Broker order {intent.ClientOrderId} differs from its frozen intent or regressed fills.");
    }

    // Selected positions must equal actual entry fills less exit fills; no external same-symbol ownership is inferred.
    private static void ValidateReconciliation(RunSpec spec, PaperState state, IReadOnlyList<PositionSnapshot> positions, IReadOnlyList<OrderObservation> openOrders)
    {
        if (positions.GroupBy(p => p.Symbol).Any(g => g.Count() != 1)) throw new InvalidOperationException("Duplicate account positions cannot be reconciled.");
        var known = state.Orders.Select(o => o.Intent.ClientOrderId).ToHashSet(StringComparer.Ordinal);
        if (openOrders.Any(o => spec.Symbols.Contains(o.Symbol) && !known.Contains(o.ClientOrderId)))
            throw new InvalidOperationException("Foreign open orders overlap a selected symbol.");
        foreach (var open in openOrders.Where(o => known.Contains(o.ClientOrderId)))
        {
            var saved = state.Orders.Single(o => o.Intent.ClientOrderId == open.ClientOrderId);
            ValidateOrder(saved, open);
            if (saved.Observation is null || Terminal(saved.Observation))
                throw new InvalidOperationException("Open-order collection conflicts with the stable client-ID lookup.");
        }
        foreach (var symbol in spec.Symbols)
        {
            var expected = OwnedQuantity(state, symbol);
            var actual = positions.SingleOrDefault(p => p.Symbol == symbol)?.Quantity ?? 0;
            if (expected < 0 || expected != actual) throw new InvalidOperationException($"{symbol} account quantity {actual} differs from run-owned fills {expected}; no writes.");
        }
    }

    // Cash-only capacity must cover every still-unsubmitted allocation, excluding broker-reserved own orders.
    private async Task ValidateEntryResourcesAsync(RunSpec spec, PaperState state, CancellationToken ct)
    {
        var account = await broker.GetAccountAsync(ct);
        ValidateAccount(spec, account);
        var open = await broker.GetOpenOrdersAsync(ct);
        var positions = await broker.GetPositionsAsync(ct);
        ValidateReconciliation(spec, state, positions, open);
        var pending = state.Orders.Count == 0 ? spec.Symbols.Count : state.Orders.Count(o => o.Intent.Side == "buy" && o.Observation is null);
        var available = Math.Min(account.Cash, Math.Min(account.NonMarginableBuyingPower, account.BuyingPower));
        if (available < pending * spec.PerSymbolUsd) throw new InvalidOperationException($"Cash-only capacity ${available} cannot cover ${pending * spec.PerSymbolUsd} remaining entries.");
    }

    // Persist the whole cohort first, then submit each symbol once using stable receipt-bound client IDs.
    private async Task<CycleResult> EnterAsync(RunSpec spec, PaperState state, PaperStateStore store, CancellationToken ct)
    {
        await ValidateEntryResourcesAsync(spec, state, ct);
        if (state.Orders.Count == 0)
        {
            foreach (var symbol in spec.Symbols) state.Orders.Add(new OrderState { Intent = new OrderIntent(ClientId(spec, symbol, "buy", 0), symbol, "buy", spec.PerSymbolUsd, null) });
            store.Save(state);
        }
        foreach (var order in state.Orders.Where(o => o.Intent.Side == "buy" && o.Observation is null))
        {
            await RefreshOrdersAsync(state, ct);
            if (order.Observation is not null) continue;
            await ValidateEntryResourcesAsync(spec, state, ct);
            if (!await MayWriteAsync(spec, true, ct)) break;
            await SubmitAsync(spec, true, order, state, store, ct);
        }
        store.Save(state);
        return Result("entered_or_pending", "Cohort entry attempts reconciled; terminal or partial entries are never topped up or reentered.", state);
    }

    // Cancel outstanding entry orders after the five-minute window and wait for authoritative terminal status.
    private async Task<bool> CancelPendingEntriesAsync(RunSpec spec, PaperState state, PaperStateStore store, CancellationToken ct)
    {
        var pending = state.Orders.Where(o => o.Intent.Side == "buy" && o.Observation is not null && !Terminal(o.Observation)).ToArray();
        foreach (var order in pending)
        {
            if (!await MayWriteAsync(spec, false, ct)) return true;
            store.Save(state);
            await broker.CancelOrderAsync(order.Observation!.Id, ct);
        }
        return pending.Length > 0;
    }

    // Liquidate only reconciled fill-owned shares; retry residuals only after the preceding sell is terminal.
    private async Task<CycleResult> ExitAsync(RunSpec spec, PaperState state, PaperStateStore store, CancellationToken ct)
    {
        if (state.Orders.Any(o => o.Intent.Side == "buy" && o.SubmissionAttempted && o.Observation is null))
            throw new InvalidOperationException("An attempted entry/exit has no broker receipt; reconcile its client ID before exit.");
        foreach (var symbol in spec.Symbols)
        {
            await RefreshOrdersAsync(state, ct);
            ValidateReconciliation(spec, state, await broker.GetPositionsAsync(ct), await broker.GetOpenOrdersAsync(ct));
            if (state.Orders.Any(o => o.Intent.Symbol == symbol && o.Observation is not null && !Terminal(o.Observation))) continue;
            var owned = OwnedQuantity(state, symbol);
            if (owned == 0) continue;
            var sells = state.Orders.Count(o => o.Intent.Symbol == symbol && o.Intent.Side == "sell");
            var order = state.Orders.LastOrDefault(o => o.Intent.Symbol == symbol && o.Intent.Side == "sell" && o.Observation is null);
            if (order is null)
            {
                order = new OrderState { Intent = new OrderIntent(ClientId(spec, symbol, "sell", sells), symbol, "sell", null, owned) };
                state.Orders.Add(order);
                store.Save(state);
            }
            if (await MayWriteAsync(spec, false, ct)) await SubmitAsync(spec, false, order, state, store, ct);
        }
        await RefreshOrdersAsync(state, ct);
        ValidateReconciliation(spec, state, await broker.GetPositionsAsync(ct), await broker.GetOpenOrdersAsync(ct));
        state.Completed = state.Orders.All(o => !o.SubmissionAttempted || (o.Observation is not null && Terminal(o.Observation))) && spec.Symbols.All(s => OwnedQuantity(state, s) == 0);
        if (state.Completed) state.CompletedAtUtc ??= clock.UtcNow;
        store.Save(state);
        if (state.Completed) SaveFinalReport(spec, state);
        return Result(state.Completed ? "completed" : "exiting", state.Completed ? "All actual run-owned fills are flat and reconciled." : "Exit submitted or pending; residual shares will be recovered during regular hours.", state);
    }

    // Retrieve before every POST, including retries after timeout; save ambiguous intent before making the request.
    private async Task SubmitAsync(RunSpec spec, bool entry, OrderState order, PaperState state, PaperStateStore store, CancellationToken ct)
    {
        var existing = await broker.FindOrderAsync(order.Intent.ClientOrderId, ct);
        if (existing is not null)
        {
            ValidateOrder(order, existing);
            order.SubmissionAttempted = true;
            order.Observation = existing;
            store.Save(state);
            return;
        }
        if (!await MayWriteAsync(spec, entry, ct)) return;
        order.SubmissionAttempted = true;
        store.Save(state);
        var response = await broker.SubmitOrderAsync(order.Intent, ct);
        ValidateOrder(order, response);
        order.Observation = response;
        store.Save(state);
    }

    // Re-read account and market at the write boundary; late entry and all extended-hours writes fail closed.
    private async Task<bool> MayWriteAsync(RunSpec spec, bool entry, CancellationToken ct)
    {
        ValidateAccount(spec, await broker.GetAccountAsync(ct));
        if (!(await ObserveSessionAsync(ct)).IsRegular) return false;
        var now = clock.UtcNow;
        return !entry || (now >= spec.Entry && now < spec.Entry.AddMinutes(5));
    }

    // Realised order-level accounting retains the actual cumulative fills; fees are not invented.
    private static void SaveFinalReport(RunSpec spec, PaperState state)
    {
        var report = new { spec.DecisionHash, spec.Entry, spec.Exit, CompletedUtc = state.CompletedAtUtc,
            Valuation = "realised; order cumulative fills; fees not supplied by order API", NoStop = true,
            Symbols = spec.Symbols.Select(symbol => new { Symbol = symbol,
                EntryUsd = state.Orders.Where(o => o.Intent.Symbol == symbol && o.Intent.Side == "buy").Sum(o => o.Observation?.FilledQuantity * o.Observation?.FilledAveragePrice ?? 0),
                ExitUsd = state.Orders.Where(o => o.Intent.Symbol == symbol && o.Intent.Side == "sell").Sum(o => o.Observation?.FilledQuantity * o.Observation?.FilledAveragePrice ?? 0),
                RemainingShares = OwnedQuantity(state, symbol) }), Orders = state.Orders };
        var path = Path.Combine(spec.StateDirectory, $"completed-{spec.DecisionHash.ToLowerInvariant()}.json");
        var json = JsonSerializer.Serialize(report, PaperStateStore.JsonOptions);
        if (File.Exists(path))
        {
            if (File.ReadAllText(path) != json) throw new InvalidDataException("The existing immutable completion report differs from reconciled fills.");
            return;
        }
        var temporary = path + ".new";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            file.Write(bytes);
            file.Flush(true);
        }
        File.Move(temporary, path, false);
    }

    // Treat only these broker statuses as final; unknown and pending states reserve ownership and prevent resubmission.
    private static bool Terminal(OrderObservation order) => order.Status is "filled" or "canceled" or "expired" or "rejected";
    // Attribute quantity exclusively to actual broker fills, never requested notional or intended shares.
    private static decimal OwnedQuantity(PaperState state, string symbol) => state.Orders.Where(o => o.Intent.Symbol == symbol)
        .Sum(o => (o.Intent.Side == "buy" ? 1 : -1) * (o.Observation?.FilledQuantity ?? 0));
    // Receipt and account binding give deterministic client IDs under Alpaca's length limit.
    private static string ClientId(RunSpec spec, string symbol, string side, int attempt) =>
        $"tfp-{PaperStateStore.Digest($"{spec.DecisionHash.ToLowerInvariant()}|{spec.ExpectedAccountId.ToLowerInvariant()}|{symbol}|{side}|{attempt}")[..40]}";
    // Convert UTC observations to the source exchange date, including DST.
    private static DateOnly NyDate(DateTimeOffset utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, NewYork).DateTime);
    // Return cumulative observed fills to make each cycle independently reviewable.
    private CycleResult Result(string status, string message, PaperState state) => new(status, message, clock.UtcNow,
        state.Orders.Where(o => o.Observation is not null).Select(o => o.Observation!).ToArray());
    // Dispose only the production transport that this runner created itself.
    public void Dispose() { if (ownsBroker && broker is IDisposable disposable) disposable.Dispose(); }
}
