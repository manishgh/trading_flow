namespace LeanOrbComparison;

/// <summary>Independent completed-bar ORB specification; contains no TradingFlow assembly references or implementation calls.</summary>
public sealed class IndependentOrbPolicy
{
    private sealed class Parent(Signal signal, string id, int quantity, decimal cap)
    {
        public Signal Signal { get; } = signal;
        public string Id { get; } = id;
        public int Requested { get; } = quantity;
        public decimal Cap { get; } = cap;
        public int Entered, Exited, FillCount, Confirmations;
        public decimal EntryNotional, Stop = signal.Stop, Target, Mark;
        public bool Pending = true, StopMarket, Activated, ExitOrdered;
        public Candle? Previous;
        public int Open => Entered - Exited;
        public decimal Average => Entered == 0 ? Signal.Reference : EntryNotional / Entered;
        public decimal Risk => Math.Abs(Average - Signal.Stop);
    }
    private readonly OrbSettings settings;
    private readonly DateOnly scoreStart, scoreEnd;
    private readonly string[] symbols;
    private readonly TradingSession[] calendar;
    private readonly Dictionary<string, Candle[]> daily;
    private readonly Dictionary<(string, DateTimeOffset), Candle> history = [];
    private readonly Dictionary<(string, DateOnly), int> filledParents = [];
    private readonly Dictionary<(string, DateOnly), DateTimeOffset> resolved = [];
    private readonly HashSet<(string, DateOnly)> rearmed = [];
    private readonly HashSet<(string, DateOnly)> broken = [];
    private readonly HashSet<(string, DateTimeOffset)> quiet;
    private readonly List<Parent> live = [];
    private readonly FeeSchedule fees;
    private readonly List<PolicyOrder> orders = [];
    private readonly List<PolicyFill> fills = [];
    private readonly List<string> cancels = [];
    private readonly List<PolicyEvent> events = [];
    private DateTimeOffset? previousFrame;
    public decimal Cash { get; private set; }
    public decimal TotalFees { get; private set; }
    public bool Comparable { get; private set; } = true;
    public IReadOnlyCollection<string> Limitations => limitations;
    private readonly HashSet<string> limitations = new(StringComparer.Ordinal);
    public int OpenPositions => live.Count(parent => parent.Open > 0);
    public int PendingParents => live.Count(parent => parent.Pending);
    public decimal Equity => Cash + live.Sum(parent => (parent.Signal.Long ? 1 : -1) * parent.Open * parent.Mark);

    /// <summary>Freezes source calendar/daily history and scoring bounds; daily observations are selected strictly before each session.</summary>
    public IndependentOrbPolicy(OrbSettings settings, IEnumerable<string> symbols, TradingSession[] calendar,
        Dictionary<string, Candle[]> daily, DateOnly start, DateOnly end, IEnumerable<(string Symbol, DateTimeOffset TimeUtc)>? confirmedQuiet = null)
    {
        this.settings = settings; this.symbols = symbols.Order(StringComparer.Ordinal).ToArray(); this.calendar = calendar;
        this.daily = daily; scoreStart = start; scoreEnd = end; Cash = settings.Capital; fees = new(settings);
        quiet = confirmedQuiet?.ToHashSet() ?? [];
        limitations.Add("Five-minute OHLC cannot establish intrabar path; stop wins when both protective levels are touched.");
        limitations.Add("Historical short borrow/locates are unproved; no borrow charge is invented.");
        limitations.Add("No quiet interval is inferred from an absent candle; missing evidence makes affected economics inconclusive.");
        limitations.Add("Input prices already carry the pinned provider adjustment; no secondary corporate-action adjustment is applied.");
    }

    /// <summary>Processes one native five-minute interval: opening protection, lagged-volume entries, adverse intrabar protection, then completed-close decisions.</summary>
    public PolicyStep Process(DateTimeOffset start, IReadOnlyList<Candle> frame)
    {
        orders.Clear(); fills.Clear(); cancels.Clear(); events.Clear();
        if (previousFrame is { } old && start <= old) throw new InvalidDataException("Frames must advance exactly once.");
        previousFrame = start;
        var session = calendar.SingleOrDefault(s => start >= s.OpenUtc && start < s.CloseUtc);
        if (session is null) return Snapshot();
        var bars = frame.ToDictionary(bar => bar.Symbol, StringComparer.Ordinal);
        foreach (var symbol in symbols)
        {
            if (bars.TryGetValue(symbol, out var bar))
            {
                if (bar.TimeUtc != start) throw new InvalidDataException("A frame contains a different source interval.");
                history.Add((symbol, start), bar);
            }
            else if (!quiet.Contains((symbol, start)))
            {
                broken.Add((symbol, session.Date));
                if (session.Date >= scoreStart && session.Date < scoreEnd || live.Any(parent => parent.Signal.Symbol == symbol && (parent.Open > 0 || parent.Pending)))
                    Missing(session, symbol, start, "unverified_interval_missing");
            }
        }
        foreach (var parent in live.ToArray())
        {
            if (parent.Signal.Session != session.Date || !bars.TryGetValue(parent.Signal.Symbol, out var bar)) continue;
            parent.Mark = bar.Open;
            if (start >= session.DeadlineUtc) Deadline(parent, bar, session);
            else Execute(parent, bar, session);
            parent.Mark = bar.Close;
            if (parent.Open > 0) AdvanceProtection(parent, bar);
            if (!parent.Pending && parent.Open == 0)
            {
                resolved[(parent.Signal.Symbol, session.Date)] = fills.LastOrDefault(fill => fill.ParentId == parent.Id)?.FillTimeUtc ?? bar.EndUtc;
                live.Remove(parent);
            }
        }
        foreach (var bar in frame)
        {
            var key = (bar.Symbol, session.Date);
            if (resolved.TryGetValue(key, out var at) && bar.TimeUtc >= at && !live.Any(parent => parent.Signal.Symbol == bar.Symbol))
            {
                var range = Opening(bar.Symbol, session);
                if (range is not null && bar.Close >= range.Value.Low && bar.Close <= range.Value.High) rearmed.Add(key);
            }
        }
        if (session.Date >= scoreStart && session.Date < scoreEnd && Comparable && start.AddMinutes(5) < session.DeadlineUtc)
        {
            var signals = frame.Select(bar => EvaluateSignal(bar, session)).Where(signal => signal is not null).Select(signal => signal!).ToArray();
            Admit(signals);
        }
        if (start >= session.DeadlineUtc)
            foreach (var parent in live.Where(parent => parent.Signal.Session == session.Date).ToArray())
                if (!bars.ContainsKey(parent.Signal.Symbol) && parent.Open > 0) Missing(session, parent.Signal.Symbol, start, "session_exit_open_missing");
        return Snapshot();
    }

    /// <summary>Sizes simultaneous valid signals alphabetically, reserves shared marked capital, and consumes rearm even on capital rejection.</summary>
    public void Admit(IReadOnlyList<Signal> signals)
    {
        foreach (var signal in signals.OrderBy(signal => signal.AtUtc).ThenBy(signal => signal.Symbol, StringComparer.Ordinal))
        {
            var key = (signal.Symbol, signal.Session);
            if (live.Any(parent => parent.Signal.Symbol == signal.Symbol) || filledParents.GetValueOrDefault(key) >= 2) continue;
            if (resolved.ContainsKey(key) && !rearmed.Contains(key)) continue;
            resolved[key] = signal.AtUtc; rearmed.Remove(key);
            if (live.Count >= settings.Slots) { Event(signal, "rejected", "four_shared_slots_reserved"); continue; }
            var equity = Equity;
            var available = equity - live.Sum(parent => (parent.Pending ? parent.Requested : parent.Open) * Math.Max(parent.Average, parent.Signal.Reference));
            var cap = Math.Max(0, Math.Min(equity * settings.PositionPct / 100m, Math.Min(equity / settings.Slots,
                available - settings.FixedBuy - settings.FixedSell)));
            var slip = settings.SlippageBps / 10000m;
            var estimatedEntry = signal.Reference * (signal.Long ? 1 + slip : 1 - slip);
            var estimatedStop = signal.Stop * (signal.Long ? 1 - slip : 1 + slip);
            var loss = signal.Long ? estimatedEntry - estimatedStop : estimatedStop - estimatedEntry;
            var riskCash = equity * settings.RiskPct / 100m - settings.FixedBuy - settings.FixedSell;
            var quantity = loss <= 0 || riskCash <= 0 ? 0 : (int)Math.Min(Int32.MaxValue,
                Math.Floor(Math.Min(riskCash / loss, Math.Min(cap / estimatedEntry, cap / signal.Reference))));
            if (quantity <= 0) { Event(signal, "rejected", "risk_or_cap_allows_no_whole_share"); continue; }
            var id = $"{signal.Session:yyyy-MM-dd}/{signal.Symbol}/{signal.AtUtc:HHmmss}/{(signal.Long ? "long" : "short")}";
            var parent = new Parent(signal, id, quantity, cap) { Mark = signal.Reference };
            live.Add(parent);
            orders.Add(new(id + "/entry", id, signal.Symbol, signal.Long, true, quantity));
            Event(signal, "signal", "completed_close_next_open", id, quantity);
        }
    }

    /// <summary>Builds independently calculated daily eligibility and a strict 20-session median opening-volume test from causal source rows.</summary>
    public Signal? EvaluateSignal(Candle bar, TradingSession session)
    {
        if (bar.TimeUtc < session.OpenUtc.AddMinutes(15) || broken.Contains((bar.Symbol, session.Date))) return null;
        var priorSessions = calendar.Where(item => item.Date < session.Date).TakeLast(20).ToArray();
        if (priorSessions.Length != 20 || priorSessions.Any(item => broken.Contains((bar.Symbol, item.Date)))) return null;
        var volumes = priorSessions.Select(item => Opening(bar.Symbol, item)).ToArray();
        var range = Opening(bar.Symbol, session);
        if (range is null || volumes.Any(item => item is null) || !Eligible(bar.Symbol, session)) return null;
        var sorted = volumes.Select(item => item!.Value.Volume).Order().ToArray();
        var median = (sorted[9] + sorted[10]) / 2m;
        if (median <= 0 || range.Value.Volume <= median || range.Value.Open == range.Value.Close) return null;
        var isLong = range.Value.Close > range.Value.Open;
        var tick = Tick(bar.Close);
        var trigger = isLong ? Up(range.Value.High + tick, tick) : Down(range.Value.Low - tick, tick);
        var stop = isLong ? Down(bar.Low, tick) : Up(bar.High, tick);
        if (!(isLong ? bar.Close > trigger && stop < bar.Close : bar.Close < trigger && stop > bar.Close) || stop <= 0) return null;
        return new(bar.Symbol, session.Date, bar.EndUtc, isLong, bar.Close, stop, range.Value.High, range.Value.Low, tick);
    }

    /// <summary>Uses previous-session daily volume and independently seeded Wilder ATR; the current day's open is the sole same-session eligibility price.</summary>
    public bool Eligible(string symbol, TradingSession session)
    {
        if (!history.TryGetValue((symbol, session.OpenUtc), out var first) || first.Open < 5 || !daily.TryGetValue(symbol, out var all)) return false;
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var prior = all.Where(bar => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.TimeUtc, zone).DateTime) < session.Date).ToArray();
        if (prior.Length < 15 || prior.TakeLast(14).Average(bar => bar.Volume) < 1000000m) return false;
        var ranges = prior.Skip(1).Select((bar, index) =>
            Math.Max(bar.High - bar.Low, Math.Max(Math.Abs(bar.High - prior[index].Close), Math.Abs(bar.Low - prior[index].Close)))).ToArray();
        var atr = ranges.Take(14).Average();
        foreach (var value in ranges.Skip(14)) atr = (atr * 13 + value) / 14m;
        return atr > 0.50m;
    }

    /// <summary>Runs known opening events first, then adversarial intrabar stop/target selection with one shared participation pool.</summary>
    private void Execute(Parent parent, Candle bar, TradingSession session)
    {
        var lag = history.GetValueOrDefault((bar.Symbol, bar.TimeUtc.AddMinutes(-5)));
        var used = 0;
        if (parent.Open > 0 && (parent.StopMarket || (parent.Signal.Long ? bar.Open <= parent.Stop : bar.Open >= parent.Stop)))
            used += Exit(parent, bar, bar.Open, "stop_loss", Capacity(lag?.Volume ?? 0), true);
        else if (parent.Open > 0 && parent.Target > 0 && (parent.Signal.Long ? bar.Open >= parent.Target : bar.Open <= parent.Target))
            used += Exit(parent, bar, bar.Open, "take_profit", Capacity(lag?.Volume ?? 0), true);
        if (parent.Pending && !parent.StopMarket && bar.TimeUtc >= parent.Signal.AtUtc)
        {
            if (lag is null)
            {
                if (!quiet.Contains((bar.Symbol, bar.TimeUtc.AddMinutes(-5)))) { Missing(session, bar.Symbol, bar.TimeUtc, "lagged_liquidity_missing"); CancelEntry(parent); }
                return;
            }
            var remaining = Math.Max(0, Capacity(lag.Volume) - used);
            var qty = Math.Min(parent.Requested - parent.Entered, remaining);
            if (qty > 0)
            {
                var price = Slip(bar.Open, parent.Signal.Long);
                if (parent.Entered == 0) filledParents[(bar.Symbol, session.Date)] = filledParents.GetValueOrDefault((bar.Symbol, session.Date)) + 1;
                Fill(parent, bar, qty, price, true, "next_open", bar.TimeUtc);
                used += qty;
                parent.Target = parent.Signal.Long ? Up(parent.Average + 3 * parent.Risk, parent.Signal.Tick) : Down(parent.Average - 3 * parent.Risk, parent.Signal.Tick);
                if (parent.Entered == parent.Requested) parent.Pending = false;
                if (parent.Risk <= 0 || (parent.Signal.Long ? price <= parent.Signal.Stop : price >= parent.Signal.Stop))
                { parent.StopMarket = true; CancelEntry(parent); }
                if (parent.Entered * parent.Average > parent.Cap) { parent.StopMarket = true; CancelEntry(parent); }
            }
        }
        if (parent.Open <= 0) return;
        var stop = parent.StopMarket || (parent.Signal.Long ? bar.Low <= parent.Stop : bar.High >= parent.Stop);
        var target = parent.Target > 0 && (parent.Signal.Long ? bar.High >= parent.Target : bar.Low <= parent.Target);
        if (stop || target)
        {
            var previouslyMarket = parent.StopMarket;
            parent.StopMarket |= stop;
            var raw = stop ? previouslyMarket ? bar.Open : parent.Signal.Long ? Math.Min(bar.Open, parent.Stop) : Math.Max(bar.Open, parent.Stop) : parent.Target;
            Exit(parent, bar, raw, stop ? "stop_loss" : "take_profit", Math.Max(0, Capacity(bar.Volume) - used), false);
        }
    }

    /// <summary>Closes only at the observed last-bar opening; missing or insufficient liquidity stays explicitly unresolved.</summary>
    private void Deadline(Parent parent, Candle bar, TradingSession session)
    {
        CancelEntry(parent);
        if (parent.Open == 0) return;
        if (bar.TimeUtc != session.DeadlineUtc) { Missing(session, bar.Symbol, bar.TimeUtc, "deadline_was_not_observed"); return; }
        var previous = history.GetValueOrDefault((bar.Symbol, bar.TimeUtc.AddMinutes(-5)));
        Exit(parent, bar, bar.Open, "session_deadline", Capacity(previous?.Volume ?? 0), true);
        if (parent.Open > 0) Missing(session, bar.Symbol, bar.TimeUtc, "deadline_liquidity_insufficient");
    }

    /// <summary>Creates one persistent exit parent and records only executable whole shares; target limits never accept adverse fills below/above their limit.</summary>
    private int Exit(Parent parent, Candle bar, decimal raw, string reason, int capacity, bool atOpen)
    {
        CancelEntry(parent);
        if (!parent.ExitOrdered)
        {
            orders.Add(new(parent.Id + "/exit", parent.Id, bar.Symbol, !parent.Signal.Long, false, parent.Open));
            parent.ExitOrdered = true;
        }
        var qty = Math.Min(parent.Open, capacity);
        if (qty <= 0) return 0;
        var price = Slip(raw, !parent.Signal.Long);
        if (reason == "take_profit") price = parent.Signal.Long ? Math.Max(parent.Target, price) : Math.Min(parent.Target, price);
        Fill(parent, bar, qty, price, false, reason, atOpen ? bar.TimeUtc : bar.EndUtc);
        return qty;
    }

    /// <summary>Applies actual signed cash, weighted entry and six-place fees exactly once per modeled fill.</summary>
    private void Fill(Parent parent, Candle bar, int quantity, decimal price, bool entry, string reason, DateTimeOffset at)
    {
        var buy = entry ? parent.Signal.Long : !parent.Signal.Long;
        var charge = fees.Charge(parent.Id + (entry ? "/entry" : "/exit"), buy, quantity, price);
        Cash += (buy ? -1 : 1) * quantity * price - charge.Total;
        TotalFees += charge.Total;
        if (entry) { parent.Entered += quantity; parent.EntryNotional += quantity * price; }
        else parent.Exited += quantity;
        fills.Add(new(parent.Id, bar.Symbol, parent.Signal.Session, parent.Signal.AtUtc, bar.TimeUtc, at, buy, entry, quantity,
            price, charge, reason, ++parent.FillCount, Cash, (parent.Signal.Long ? 1 : -1) * parent.Open, Equity));
    }

    /// <summary>Updates protection from completed closes only, effective on subsequent source intervals.</summary>
    private void AdvanceProtection(Parent parent, Candle bar)
    {
        var sign = parent.Signal.Long ? 1 : -1;
        if (!parent.Activated && sign * (bar.Close - parent.Average) >= 2.4m * parent.Risk)
        {
            var regulatory = (parent.EntryNotional * settings.SecRate + Math.Min(parent.Entered * settings.TafPerShare, settings.TafCap)) / parent.Entered;
            var costs = parent.Average * settings.SlippageBps * 2 / 10000m + (settings.FixedBuy + settings.FixedSell) / parent.Entered + regulatory + parent.Signal.Tick;
            var stop = parent.Signal.Long ? Up(parent.Average + costs, parent.Signal.Tick) : Down(parent.Average - costs, parent.Signal.Tick);
            if (Tighter(parent, stop, bar.Close)) { parent.Stop = stop; parent.Activated = true; }
        }
        else if (parent.Activated && parent.Previous is { } previous)
        {
            var trend = bar.TimeUtc == previous.TimeUtc.AddMinutes(5) && (parent.Signal.Long
                ? bar.High > previous.High && bar.Low > previous.Low && bar.Close > previous.Close
                : bar.High < previous.High && bar.Low < previous.Low && bar.Close < previous.Close);
            parent.Confirmations = trend ? parent.Confirmations + 1 : 0;
            if (parent.Confirmations >= 2)
            {
                parent.Confirmations = 0;
                var stop = parent.Signal.Long ? Down(bar.Low, parent.Signal.Tick) : Up(bar.High, parent.Signal.Tick);
                if (Tighter(parent, stop, bar.Close))
                { parent.Stop = stop; parent.Target = parent.Signal.Long ? Up(parent.Target + parent.Risk, parent.Signal.Tick) : Down(parent.Target - parent.Risk, parent.Signal.Tick); }
            }
        }
        parent.Previous = bar;
    }

    /// <summary>Requires a strictly tighter non-marketable protective stop.</summary>
    private static bool Tighter(Parent p, decimal stop, decimal close) => stop > 0 && (p.Signal.Long ? stop > p.Stop && stop < close : stop < p.Stop && stop > close);
    /// <summary>Returns exact opening observations; it does not substitute older sessions for missing data.</summary>
    private (decimal Open, decimal Close, decimal High, decimal Low, decimal Volume)? Opening(string symbol, TradingSession session)
    {
        var bars = Enumerable.Range(0, 3).Select(index => history.GetValueOrDefault((symbol, session.OpenUtc.AddMinutes(index * 5)))).ToArray();
        return bars.Any(bar => bar is null) ? null : (bars[0]!.Open, bars[2]!.Close, bars.Max(bar => bar!.High), bars.Min(bar => bar!.Low), bars.Sum(bar => bar!.Volume));
    }
    /// <summary>Cancels an unfilled entry remainder while leaving actual inventory protected.</summary>
    private void CancelEntry(Parent parent) { if (parent.Pending) cancels.Add(parent.Id + "/entry"); parent.Pending = false; }
    /// <summary>Records an explicit data limitation and prevents newly admitted risk after unknown active exposure.</summary>
    private void Missing(TradingSession session, string symbol, DateTimeOffset at, string reason)
    { Comparable = false; limitations.Add($"{session.Date:yyyy-MM-dd}/{symbol}/{at:O}: {reason}"); events.Add(new(session.Date, symbol, at, "inconclusive", reason)); }
    /// <summary>Captures a causal signal decision without importing another engine's candidate identity.</summary>
    private void Event(Signal signal, string kind, string reason, string? parent = null, int quantity = 0) => events.Add(new(signal.Session,
        signal.Symbol, signal.AtUtc, kind, reason, parent, signal.Long, quantity, signal.Reference, signal.Stop));
    /// <summary>Returns immutable per-frame instructions for genuine LEAN order submission and fill events.</summary>
    private PolicyStep Snapshot() => new(orders.ToArray(), fills.ToArray(), cancels.Distinct().ToArray(), events.ToArray());
    /// <summary>Computes integer liquidity capacity from the selected observed completed volume.</summary>
    private int Capacity(decimal volume) => (int)Math.Min(Int32.MaxValue, Decimal.Floor(volume * settings.ParticipationPct / 100m));
    /// <summary>Applies directionally adverse configured slippage without importing a trading simulator.</summary>
    private decimal Slip(decimal raw, bool buy) => Decimal.Round(raw * (1 + (buy ? 1 : -1) * settings.SlippageBps / 10000m), 6);
    private static decimal Tick(decimal price) => price >= 1 ? 0.01m : 0.0001m;
    private static decimal Up(decimal price, decimal tick) => Decimal.Ceiling(price / tick) * tick;
    private static decimal Down(decimal price, decimal tick) => Decimal.Floor(price / tick) * tick;
}
