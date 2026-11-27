using LeanOrbComparison;

var checks = new (string Name, Action Run)[] {
    ("completed breakout and next-open timing", NextOpen), ("four shared slots and alphabetical priority", Slots),
    ("partial fills use lagged liquidity", Partials), ("adverse stop wins same-bar target", Adverse),
    ("fixed/regulatory parent fees", Fees), ("missing deadline remains inconclusive", Missing),
    ("daily future data cannot qualify today", DailyCausality), ("unrounded CSV decimals", Decimals),
    ("completed-close continuation", Continuation), ("confirmed quiet differs from unknown missing", Quiet),
    ("Wilder ATR seed excludes unanchored first range", AtrSeed), ("short cash and regulatory fees", ShortAccounting),
    ("last observed opening exits before session close", Deadline)
};
foreach (var check in checks) { check.Run(); Console.WriteLine("PASS " + check.Name); }
Console.WriteLine($"{checks.Length} independent deterministic fixtures passed. Real LEAN engine fixture remains a separate required check.");

static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

// Standard Wilder ATR needs a previous close for each of its initial fourteen true ranges.
static void AtrSeed()
{
    var open = new DateTimeOffset(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);
    var date = new DateOnly(2026, 10, 1);
    var s = new TradingSession(date, open, open.AddHours(6.5));
    var daily = Enumerable.Range(0, 15).Select(index => new Candle("ABC", open.AddDays(index - 15), 10,
        index == 0 ? 20 : 10.2m, index == 0 ? 1 : 9.8m, 10, 2000000)).Append(new("ABC", open, 10, 1000, 1, 900, 999999999)).ToArray();
    var p = new IndependentOrbPolicy(new(), ["ABC"], [s], new() { ["ABC"] = daily }, date, date.AddDays(1));
    p.Process(open, [new("ABC", open, 10, 10.2m, 9.8m, 10, 10000)]);
    Require(!p.Eligible("ABC", s), "ATR is 0.4; neither the first unanchored range nor today's future daily range may qualify it.");
}

// Short proceeds increase cash while signed inventory preserves marked equity and fixed sell fees occur on entry.
static void ShortAccounting()
{
    var (p, s, _) = Warm();
    p.Admit([new("ABC", s.Date, s.OpenUtc.AddMinutes(15), false, 10, 11, 10.1m, 9.9m, .01m)]);
    var step = p.Process(s.OpenUtc.AddMinutes(15), [new("ABC", s.OpenUtc.AddMinutes(15), 10, 10.1m, 9.9m, 10, 10000)]);
    var fill = step.Fills.Single();
    Require(!fill.Buy && fill.Entry && fill.Price == 9.99m && fill.Fees.Sec > 0 && fill.Fees.Taf > 0, "Short entry charges actual sell regulatory fees.");
    Require(p.Cash > 10000 && p.Equity < 10000 && fill.PositionQuantity < 0, "Short cash proceeds must not become fictitious profit.");
}

// Session liquidation uses the final five-minute interval's opening and the preceding completed volume.
static void Deadline()
{
    var (p, s, _) = Warm(); Breakout(p, s);
    p.Process(s.OpenUtc.AddMinutes(20), [new("ABC", s.OpenUtc.AddMinutes(20), 10.20m, 10.4m, 10.1m, 10.3m, 10000)]);
    for (var at = s.OpenUtc.AddMinutes(25); at < s.DeadlineUtc; at = at.AddMinutes(5))
        p.Process(at, [new("ABC", at, 10.3m, 10.4m, 10.2m, 10.3m, 10000)]);
    var step = p.Process(s.DeadlineUtc, [new("ABC", s.DeadlineUtc, 10.3m, 10.4m, 10.2m, 10.3m, 10000)]);
    Require(step.Fills.Single().Reason == "session_deadline" && step.Fills[0].FillTimeUtc == s.DeadlineUtc && p.OpenPositions == 0,
        "Deadline is 15:55 opening, not 16:00 close.");
}

// An attested quiet interval creates neither a candle nor liquidity, but does not poison later observations.
static void Quiet()
{
    var date = new DateOnly(2026, 10, 1);
    var open = new DateTimeOffset(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);
    var session = new TradingSession(date, open, open.AddHours(6.5));
    var daily = new Dictionary<string, Candle[]> { ["ABC"] = [] };
    var known = new IndependentOrbPolicy(new(), ["ABC"], [session], daily, date, date.AddDays(1), [("ABC", open)]);
    var step = known.Process(open, []);
    Require(known.Comparable && step.Fills.Count == 0 && step.Orders.Count == 0, "Confirmed quiet cannot fabricate data or fills.");
    known.Process(open.AddMinutes(5), [new("ABC", open.AddMinutes(5), 10, 11, 9, 10, 100)]);
    Require(known.Comparable, "Later observed intervals stay usable after positively attested quiet.");
    var unknown = new IndependentOrbPolicy(new(), ["ABC"], [session], daily, date, date.AddDays(1));
    unknown.Process(open, []);
    Require(!unknown.Comparable && unknown.Limitations.Any(value => value.Contains("unverified_interval_missing", StringComparison.Ordinal)), "Unverified absence must be explicit and inconclusive.");
}

static (IndependentOrbPolicy Policy, TradingSession Session, string[] Names) Warm(string[]? names = null)
{
    names ??= ["ABC"];
    var dates = Enumerable.Range(0, 60).Select(index => new DateOnly(2026, 8, 25).AddDays(index))
        .Where(date => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(21).ToArray();
    var sessions = dates.Select(date => new TradingSession(date,
        new DateTimeOffset(date.ToDateTime(new TimeOnly(13, 30)), TimeSpan.Zero),
        new DateTimeOffset(date.ToDateTime(new TimeOnly(20, 0)), TimeSpan.Zero))).ToArray();
    var daily = names.ToDictionary(name => name, name => sessions.Select(s => new Candle(name, s.OpenUtc.AddHours(-9.5), 10, 11, 9, 10, 2000000)).ToArray());
    var policy = new IndependentOrbPolicy(new OrbSettings(), names, sessions, daily, dates[^1], dates[^1].AddDays(1));
    foreach (var s in sessions.SkipLast(1))
        for (var at = s.OpenUtc; at < s.CloseUtc; at = at.AddMinutes(5))
            policy.Process(at, names.Select(name => new Candle(name, at, 10, 10.05m, 9.95m, 10, 10000)).ToArray());
    var current = sessions[^1];
    for (var index = 0; index < 3; index++)
        policy.Process(current.OpenUtc.AddMinutes(index * 5), names.Select(name => new Candle(name,
            current.OpenUtc.AddMinutes(index * 5), 10, 10.05m, 9.95m, 10.02m, 20000)).ToArray());
    return (policy, current, names);
}

static PolicyStep Breakout(IndependentOrbPolicy policy, TradingSession session, decimal volume = 20000) => policy.Process(session.OpenUtc.AddMinutes(15),
    [new("ABC", session.OpenUtc.AddMinutes(15), 10.02m, 10.25m, 10.05m, 10.20m, volume)]);

static void NextOpen()
{
    var (p, s, _) = Warm(); var signal = Breakout(p, s);
    Require(signal.Orders.Count == 1 && signal.Fills.Count == 0, "Signal must not fill its own completed candle.");
    var next = p.Process(s.OpenUtc.AddMinutes(20), [new("ABC", s.OpenUtc.AddMinutes(20), 10.20m, 10.40m, 10.10m, 10.30m, 10000)]);
    Require(next.Fills.Count == 1 && next.Fills[0].FillTimeUtc == s.OpenUtc.AddMinutes(20), "Earliest fill is 09:50 New York.");
    Require(next.Fills[0].Price == 10.2102m && next.Fills[0].Fees.Total == 1m, "Entry has adverse 10bps and one fixed buy fee.");
}

static void Slots()
{
    var (p, s, names) = Warm(["EEE", "DDD", "CCC", "BBB", "AAA"]);
    p.Admit(names.Reverse().Select(name => new Signal(name, s.Date, s.OpenUtc.AddMinutes(20), true, 10, 9,
        10, 9, 0.01m)).ToArray());
    Require(p.PendingParents == 4 && p.OpenPositions == 0, "Only four parents may reserve shared cash/slots.");
}

static void Partials()
{
    var (p, s, _) = Warm(); Breakout(p, s, 40);
    var first = p.Process(s.OpenUtc.AddMinutes(20), [new("ABC", s.OpenUtc.AddMinutes(20), 10.20m, 10.40m, 10.10m, 10.30m, 60)]);
    var second = p.Process(s.OpenUtc.AddMinutes(25), [new("ABC", s.OpenUtc.AddMinutes(25), 10.25m, 10.40m, 10.10m, 10.30m, 5000)]);
    Require(first.Fills.Single().Quantity == 2 && second.Fills.Single().Quantity == 3, "Opening liquidity must use 5% of the preceding bar, never future volume.");
    Require(first.Fills[0].Fees.Fixed == 1 && second.Fills[0].Fees.Fixed == 0, "Partial entry must not pay fixed fee twice.");
}

static void Adverse()
{
    var (p, s, _) = Warm(); Breakout(p, s);
    var step = p.Process(s.OpenUtc.AddMinutes(20), [new("ABC", s.OpenUtc.AddMinutes(20), 10.20m, 11m, 9.80m, 10.20m, 100000)]);
    Require(step.Fills.Count == 2 && step.Fills[1].Reason == "stop_loss" && step.Fills[1].Price == 10.03995m, "Same-bar ambiguity must charge the actual stop, not the target or opening price.");
    Require(p.OpenPositions == 0 && p.Cash < 10000, "The round trip must lose cash and leave no synthetic inventory.");
}

static void Fees()
{
    var fees = new FeeSchedule(new());
    Require(fees.Charge("entry", true, 1, 100).Total == 1 && fees.Charge("entry", true, 2, 100).Total == 0, "One fixed buy per parent.");
    var a = fees.Charge("exit", false, 25000, 10); var b = fees.Charge("exit", false, 50000, 10); var c = fees.Charge("exit", false, 1000, 10);
    Require(a.Fixed == 1 && b.Fixed == 0 && a.Taf + b.Taf == 8.30m && c.Taf == 0, "TAF cap applies across partial sells.");
    Require(a.Sec == 250000m * 0.0000278m && c.Sec > 0, "SEC fees apply to actual sell notional even after TAF cap.");
}

static void Missing()
{
    var (p, s, _) = Warm(); Breakout(p, s);
    p.Process(s.OpenUtc.AddMinutes(20), [new("ABC", s.OpenUtc.AddMinutes(20), 10.20m, 10.40m, 10.10m, 10.30m, 10000)]);
    var missing = p.Process(s.DeadlineUtc, []);
    Require(!p.Comparable && p.OpenPositions == 1 && missing.Fills.Count == 0, "Missing deadline price cannot be shifted to another bar or silently valued flat.");
}

static void DailyCausality()
{
    var (p, s, _) = Warm(); Require(p.Eligible("ABC", s), "The prior daily history qualifies.");
    Require(p.Process(s.OpenUtc.AddMinutes(15), [new("ABC", s.OpenUtc.AddMinutes(15), 10.02m, 10.04m, 9.96m, 10.02m, 20000)]).Fills.Count == 0,
        "Future daily close must not manufacture a breakout.");
}

static void Decimals()
{
    var row = CsvInputs.ParseCandle("ABC,2026-10-01T13:30:00Z,10.123456789,10.3,10.1,10.234567891,1234.56789");
    Require(row.Open == 10.123456789m && row.Volume == 1234.56789m, "Source decimal precision must remain unchanged.");
}

static void Continuation()
{
    var (p, s, _) = Warm(); Breakout(p, s);
    p.Process(s.OpenUtc.AddMinutes(20), [new("ABC", s.OpenUtc.AddMinutes(20), 10.20m, 10.40m, 10.10m, 10.30m, 10000)]);
    p.Process(s.OpenUtc.AddMinutes(25), [new("ABC", s.OpenUtc.AddMinutes(25), 10.30m, 10.65m, 10.25m, 10.62m, 10000)]);
    p.Process(s.OpenUtc.AddMinutes(30), [new("ABC", s.OpenUtc.AddMinutes(30), 10.62m, 10.67m, 10.40m, 10.65m, 10000)]);
    p.Process(s.OpenUtc.AddMinutes(35), [new("ABC", s.OpenUtc.AddMinutes(35), 10.65m, 10.69m, 10.50m, 10.66m, 10000)]);
    var last = p.Process(s.OpenUtc.AddMinutes(40), [new("ABC", s.OpenUtc.AddMinutes(40), 10.60m, 10.65m, 10.49m, 10.60m, 10000)]);
    Require(last.Fills.Single().Price == 10.4895m, "Two fresh continuation candles must tighten the stop for the following bar only.");
}
