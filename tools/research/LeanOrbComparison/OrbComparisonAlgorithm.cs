using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Data;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;

namespace LeanOrbComparison;

/// <summary>Isolated real LEAN algorithm: strict custom subscriptions, real orders/fill events and independent ORB decisions.</summary>
public sealed class OrbComparisonAlgorithm : QCAlgorithm
{
    private IndependentOrbPolicy policy = null!;
    private TradingSession[] sessions = [];
    private string input = "", output = "";
    private string[] names = [];
    private readonly Dictionary<string, Symbol> symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<PolicyFill>> quotes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Queue<PolicyFill>> expected = [];
    private readonly Dictionary<string, OrderTicket> tickets = new(StringComparer.Ordinal);
    private readonly HashSet<string> deferredCancels = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, DateTimeOffset), Candle> delivered = [];
    private readonly Dictionary<(string, DateTimeOffset), Candle> expectedRows = [];
    private readonly List<string> failures = [];
    private StreamWriter fills = null!, events = null!, sessionWriter = null!;
    private DateOnly? lastSession;
    private DateTimeOffset? lastFrame;
    private DateOnly scoreStart;
    private Dictionary<string, Candle[]> daily = [];
    private int realFillCount;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Loads only local pinned CSVs, explicitly disables fill-forward and uses a constant benchmark.</summary>
    public override void Initialize()
    {
        input = Path.GetFullPath(Required("ORB_INPUT")); output = Path.GetFullPath(Required("ORB_OUTPUT"));
        Directory.CreateDirectory(output);
        names = Required("ORB_SYMBOLS").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(name => name.ToUpperInvariant()).Order(StringComparer.Ordinal).ToArray();
        var start = DateOnly.ParseExact(Required("ORB_START"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = DateOnly.ParseExact(Required("ORB_END"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        scoreStart = start;
        sessions = CsvInputs.Sessions(Path.Combine(input, "sessions.csv"));
        var source = names.SelectMany(name => CsvInputs.Candles(Path.Combine(input, name + ".5m.csv"))).ToArray();
        if (source.Length == 0 || end <= start) throw new InvalidDataException("Empty source or scoring interval.");
        foreach (var row in source.Where(bar => DateOnly.FromDateTime(bar.TimeUtc.UtcDateTime) < end && sessions.Any(session => bar.TimeUtc >= session.OpenUtc && bar.TimeUtc < session.CloseUtc)))
            expectedRows.Add((row.Symbol, row.TimeUtc), row);
        CsvInputs.WriteSubscriptionSlices(Path.Combine(output, "native5m"), source);
        var quiet = CsvInputs.Quiet(Path.Combine(input, "quiet-intervals.csv"));
        if (quiet.Any(item => !names.Contains(item.Symbol, StringComparer.Ordinal) || source.Any(bar => bar.Symbol == item.Symbol && bar.TimeUtc == item.TimeUtc)))
            throw new InvalidDataException("Quiet receipt contains an unknown symbol or an observed candle.");
        SetTimeZone(TimeZones.Utc);
        SetStartDate(source.Min(bar => bar.TimeUtc).UtcDateTime.Date);
        SetEndDate(end.AddDays(-1).ToDateTime(TimeOnly.MinValue));
        SetCash(10000m);
        SetBenchmark(_ => 10000m);
        Transactions.MarketOrderFillTimeout = TimeSpan.FromMilliseconds(20);
        daily = names.ToDictionary(name => name, name => CsvInputs.Candles(Path.Combine(input, name + ".1d.csv")), StringComparer.Ordinal);
        policy = new(new OrbSettings(), names, sessions, daily, start, end, quiet);
        foreach (var name in names)
        {
            var security = AddData<NativeFiveMinuteBar>(name, Resolution.Minute, TimeZones.Utc, false, 1m);
            security.SetFeeModel(new ConstantFeeModel(0));
            security.SetFillModel(new ReplayFillModel(this));
            symbols.Add(name, security.Symbol);
        }
        fills = Writer("fills.jsonl"); events = Writer("events.jsonl"); sessionWriter = Writer("sessions.jsonl");
        File.WriteAllText(Path.Combine(output, "assumptions.json"), JsonSerializer.Serialize(new {
            strategy = "independently specified ORB 1.2.0", settings = new OrbSettings(), scoreStartSession = start, scoreEndSessionExclusive = end,
            timezone = "America/New_York", sourceBarTimestamp = "UTC start; delivered at start + 5 minutes",
            inputAdjustment = "all (already supplied; no additional LEAN adjustment)", benchmark = "constant 10000; no SPY data",
            confirmedQuietIntervals = quiet.Length,
            feesPrecision = "six decimal places, midpoint to even; raw decimal components retained; cents only in comparison",
            clockLimitation = "LEAN portfolio/order events occur on delivered completed data. Modeled opening fills retain their source opening time separately; no claim of tick-level execution.",
            engineAssembly = typeof(QCAlgorithm).Assembly.FullName, algorithmAssembly = GetType().Assembly.FullName
        }, Json));
    }

    /// <summary>Feeds observed same-time native intervals into the independent policy, then submits its genuine LEAN parent orders.</summary>
    public override void OnData(Slice slice)
    {
        var rows = slice.Get<NativeFiveMinuteBar>().Values.Select(bar => bar.Source).ToArray();
        if (rows.Length == 0) return;
        var start = rows[0].TimeUtc;
        if (rows.Any(bar => bar.TimeUtc != start)) throw new InvalidDataException("LEAN slice mixed source interval starts.");
        var session = sessions.SingleOrDefault(item => start >= item.OpenUtc && start < item.CloseUtc);
        if (session is null) return;
        if (lastSession is { } previous && previous != session.Date) WriteSession(previous);
        lastSession = session.Date;
        // A missing entire frame cannot disappear just because the data feed had no slice for it.
        if (lastFrame is { } old)
            for (var missed = old.AddMinutes(5); missed < start; missed = missed.AddMinutes(5))
                if (sessions.Any(item => missed >= item.OpenUtc && missed < item.CloseUtc)) ProcessStep(policy.Process(missed, []));
        lastFrame = start;
        foreach (var row in rows)
            if (!delivered.TryAdd((row.Symbol, row.TimeUtc), row)) throw new InvalidDataException("LEAN delivered a duplicate source candle.");
        ProcessStep(policy.Process(start, rows));
    }

    /// <summary>Queues model quotes before LEAN receives the corresponding order, preserving real parent/partial-fill identity.</summary>
    private void ProcessStep(PolicyStep step)
    {
        foreach (var fill in step.Fills)
        {
            var key = fill.ParentId + (fill.Entry ? "/entry" : "/exit");
            if (!quotes.TryGetValue(key, out var queue)) quotes[key] = queue = new();
            queue.Enqueue(fill);
        }
        foreach (var order in step.Orders)
        {
            if (tickets.ContainsKey(order.Key)) throw new InvalidDataException("Duplicate independent parent submitted to LEAN.");
            tickets[order.Key] = MarketOrder(symbols[order.Symbol], order.Buy ? order.Quantity : -order.Quantity,
                asynchronous: true, tag: order.Key);
        }
        foreach (var key in step.CancelKeys)
        {
            deferredCancels.Add(key);
            CancelWhenDrained(key);
        }
        foreach (var entry in step.Events) Write(events, entry);
    }

    /// <summary>Exposes only one unconsumed quote for a known parent; LEAN's fill model cannot invent price/quantity from cached data.</summary>
    public bool TryTakeQuote(string key, out PolicyFill quote)
    {
        if (quotes.TryGetValue(key, out var queue) && queue.TryDequeue(out var next)) { quote = next; return true; }
        quote = null!; return false;
    }

    /// <summary>Pairs every emitted LEAN event with the exact model quote it must account for once.</summary>
    public void ExpectOrderEvent(int orderId, PolicyFill quote)
    {
        if (!expected.TryGetValue(orderId, out var queue)) expected[orderId] = queue = new();
        queue.Enqueue(quote);
    }

    /// <summary>Writes real LEAN order events and portfolio cash, retaining modeled source-time semantics and independently calculated fees.</summary>
    public override void OnOrderEvent(OrderEvent orderEvent)
    {
        if (orderEvent.Status == OrderStatus.Invalid)
        { failures.Add("LEAN rejected " + orderEvent.OrderId + ": " + orderEvent.Message); return; }
        if (orderEvent.FillQuantity == 0) return;
        if (!expected.TryGetValue(orderEvent.OrderId, out var queue) || !queue.TryDequeue(out var quote))
            throw new InvalidDataException("LEAN produced a fill without an independent observed-bar quote.");
        if (Math.Abs(orderEvent.FillQuantity) != quote.Quantity || orderEvent.FillPrice != quote.Price || orderEvent.OrderFee.Value.Amount != quote.Fees.Total)
            throw new InvalidDataException("Real LEAN fill disagrees with its frozen independent execution quote.");
        realFillCount++;
        Write(fills, new { session = quote.Session, symbol = quote.Symbol, signalTimeUtc = quote.SignalTimeUtc,
            fillBarStartUtc = quote.FillBarStartUtc, fillTimeUtc = quote.FillTimeUtc, leanEventTimeUtc = orderEvent.UtcTime,
            side = quote.Buy ? "buy" : "sell", role = quote.Entry ? "entry" : "exit", parentId = quote.ParentId,
            orderId = orderEvent.OrderId, fillNumber = quote.FillNumber, quantity = quote.Quantity, price = quote.Price,
            fixedFee = quote.Fees.Fixed, secFee = quote.Fees.Sec, tafFee = quote.Fees.Taf, totalFee = quote.Fees.Total,
            reason = quote.Reason, cash = Portfolio.Cash, positionQuantity = Portfolio[orderEvent.Symbol].Quantity,
            equity = Portfolio.TotalPortfolioValue, policyCash = quote.Cash, policyEquity = quote.Equity, status = orderEvent.Status.ToString() });
        var key = quote.ParentId + (quote.Entry ? "/entry" : "/exit");
        CancelWhenDrained(key);
    }

    /// <summary>Cancels only after current observed partial fills have been delivered to LEAN, avoiding cancellation-before-fill races.</summary>
    private void CancelWhenDrained(string key)
    {
        if (deferredCancels.Contains(key) && (!quotes.TryGetValue(key, out var queue) || queue.Count == 0) && tickets.TryGetValue(key, out var ticket))
        { ticket.Cancel("independent parent remainder cancelled"); deferredCancels.Remove(key); }
    }

    /// <summary>Captures actual LEAN session balances after its preceding source interval's order events.</summary>
    private void WriteSession(DateOnly date)
    {
        if (date < scoreStart) return;
        Write(sessionWriter, new { session = date, cash = Portfolio.Cash, equity = Portfolio.TotalPortfolioValue,
            policyCash = policy.Cash, policyEquity = policy.Equity, totalFees = policy.TotalFees, openPositions = policy.OpenPositions,
            pendingParents = policy.PendingParents, comparable = policy.Comparable && failures.Count == 0 });
    }

    /// <summary>Publishes independent ingestion fingerprints and explicit unresolved/model-clock limitations, without declaring aggregate parity.</summary>
    public override void OnEndOfAlgorithm()
    {
        if (lastSession is { } date && lastFrame is { } frame)
        {
            var session = sessions.Single(item => item.Date == date);
            for (var missing = frame.AddMinutes(5); missing < session.CloseUtc; missing = missing.AddMinutes(5)) ProcessStep(policy.Process(missing, []));
        }
        var unconsumed = quotes.Values.Sum(queue => queue.Count) + expected.Values.Sum(queue => queue.Count);
        if (unconsumed > 0) failures.Add($"{unconsumed} expected quotes/events were not completed by LEAN.");
        var missingRows = expectedRows.Keys.Where(key => !delivered.ContainsKey(key)).ToArray();
        if (missingRows.Length > 0) failures.Add($"LEAN omitted {missingRows.Length} expected native rows; first {missingRows[0]}.");
        if (delivered.Any(pair => !expectedRows.TryGetValue(pair.Key, out var expectedRow) || expectedRow != pair.Value)) failures.Add("LEAN delivered an unexpected or changed native row.");
        if (lastSession is { } last) WriteSession(last);
        File.WriteAllText(Path.Combine(output, "limitations.json"), JsonSerializer.Serialize(new { comparable = policy.Comparable && failures.Count == 0,
            realLeanFillCount = realFillCount, limitations = policy.Limitations, engineFailures = failures,
            zeroTradeWarning = realFillCount == 0 ? "Zero fills do not validate execution behavior." : null }, Json));
        var fingerprints = delivered.Values.GroupBy(bar => bar.Symbol).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => {
            var rows = group.OrderBy(bar => bar.TimeUtc).ToArray();
            var bytes = Encoding.UTF8.GetBytes(String.Join("\n", rows.Select(CanonicalRow)) + "\n");
            return new { symbol = group.Key, rows = rows.Length, warmupRows = rows.Count(bar => DateOnly.FromDateTime(bar.TimeUtc.UtcDateTime) < scoreStart), scoringRows = rows.Count(bar => DateOnly.FromDateTime(bar.TimeUtc.UtcDateTime) >= scoreStart), firstUtc = rows[0].TimeUtc, lastUtc = rows[^1].TimeUtc,
                parsedRowsSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        }).ToArray();
        File.WriteAllText(Path.Combine(output, "ingestion.json"), JsonSerializer.Serialize(new {
            canonicalFormat = "symbol|UTC ticks|open|high|low|close|volume; G29 invariant decimals; LF after every row; ordered by UTC source start",
            expectedNativeRows = expectedRows.Count, deliveredNativeRows = delivered.Count, missingNativeRows = missingRows.Length,
            sources = fingerprints,
            loadedDaily = daily.Select(pair => new { symbol = pair.Key, rows = pair.Value.Length, parsedRowsSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(String.Join("\n", pair.Value.Select(CanonicalRow)) + "\n"))) }) }, Json));
        fills.Dispose(); events.Dispose(); sessionWriter.Dispose();
    }

    /// <summary>Canonicalizes parsed values without rounding so input parity includes all actual decimal precision.</summary>
    private static string CanonicalRow(Candle bar) => String.Join("|", bar.Symbol, bar.TimeUtc.UtcTicks.ToString(CultureInfo.InvariantCulture),
        bar.Open.ToString("G29", CultureInfo.InvariantCulture), bar.High.ToString("G29", CultureInfo.InvariantCulture),
        bar.Low.ToString("G29", CultureInfo.InvariantCulture), bar.Close.ToString("G29", CultureInfo.InvariantCulture), bar.Volume.ToString("G29", CultureInfo.InvariantCulture));
    private StreamWriter Writer(string name) => new(Path.Combine(output, name), append: false, new UTF8Encoding(false)) { AutoFlush = true };
    private static void Write<T>(TextWriter writer, T value) => writer.WriteLine(JsonSerializer.Serialize(value, Json));
    private static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new InvalidDataException(name + " is required.");
}

/// <summary>Native five-minute source data, not reconstructed minute bars; LEAN schedules each row at its actual interval end.</summary>
public sealed class NativeFiveMinuteBar : BaseData
{
    public Candle Source { get; set; } = null!;
    public override DateTime EndTime { get => Time.AddMinutes(5); set => Time = value.AddMinutes(-5); }

    /// <summary>Clones the immutable parsed candle explicitly, avoiding LEAN's reflection cloner for positional records.</summary>
    public override BaseData Clone() => new NativeFiveMinuteBar { Symbol = Symbol, Time = Time, Value = Value, Source = Source };

    /// <summary>Returns only the explicitly supplied local symbol file, never a remote or default equity-data path.</summary>
    public override SubscriptionDataSource GetSource(SubscriptionDataConfig config, DateTime date, bool isLiveMode) =>
        new(Path.Combine(Environment.GetEnvironmentVariable("ORB_OUTPUT")!, "native5m", config.Symbol.Value, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv"), SubscriptionTransportMedium.LocalFile);

    /// <summary>Filters the shared CSV to the requested UTC file date while preserving prices and disabling synthetic observations.</summary>
    public override BaseData Reader(SubscriptionDataConfig config, string line, DateTime date, bool isLiveMode)
    {
        if (String.IsNullOrWhiteSpace(line) || line.StartsWith("symbol,", StringComparison.OrdinalIgnoreCase)) return null!;
        var bar = CsvInputs.ParseCandle(line);
        if (bar.TimeUtc.UtcDateTime.Date != date.Date) return null!;
        if (bar.Symbol != config.Symbol.Value) throw new InvalidDataException("CSV symbol differs from its LEAN subscription.");
        return new NativeFiveMinuteBar { Symbol = config.Symbol, Time = bar.TimeUtc.UtcDateTime, Value = bar.Close, Source = bar };
    }
}
