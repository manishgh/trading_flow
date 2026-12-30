using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TradingFlow.Domain.Market;

namespace TradingFlow.CandleService;

/// <summary>The stocks a program wants to have collected.</summary>
public sealed record RegistrationRequest(string[] Symbols);

/// <summary>
/// A candle as programs get it, with the moment it counts as known. The basis is "received" when that moment is real, and "modelled"
/// when the candle was downloaded later and the moment is only the end of the candle plus this reader's fixed delay.
/// </summary>
public sealed record CandleAnswer(
    string Symbol, string Timeframe, DateTimeOffset Start, DateTimeOffset End, double Open, double High, double Low, double Close, long Volume,
    double? AveragePrice, long? TradeCount, string Adjustment, string Feed, string Arrival, DateTimeOffset ReceivedAtUtc,
    DateTimeOffset AvailableAtUtc, string AvailableBasis, long? Sequence)
{
    /// <summary>Adds the reader's rule for when it treats a candle as known.</summary>
    public static CandleAnswer From(Candle candle, Reader reader, string adjustment)
    {
        var end = candle.End.AddSeconds(reader.KnownAfterSeconds.TryGetValue(candle.Timeframe, out var delay) ? delay : reader.KnownAfterSeconds["5m"]);
        var isReceived = CandleService.Arrival.IsReceivedInTime(candle.Arrival);
        return new(candle.Symbol, candle.Timeframe, candle.Start, candle.End, candle.Open, candle.High, candle.Low, candle.Close, candle.Volume,
            candle.AveragePrice, candle.TradeCount, adjustment, "sip", candle.Arrival, candle.Received,
            isReceived && candle.Received > end ? candle.Received : end, isReceived ? "received" : "modelled", candle.Sequence);
    }
}

/// <summary>Answers requests about the stocks that are collected now: lists, recent candles, indicators, gaps and the running stream.</summary>
public sealed class LiveRequests(
    MinuteStore store, MinuteCollector collector, TradingDays days, RecentCandles candles, IndicatorBoard indicators, MinuteGaps gaps, BeforeTheOpen early,
    CandleServiceSettings settings, TimeProvider clock, ILogger<LiveRequests> logger)
{
    private const string Held = "held";
    private const int MostCandles = 50_000;
    private const int StreamPage = 1_000;
    private static readonly TimeSpan StreamCheck = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TooFarBehind = TimeSpan.FromDays(1);

    /// <summary>Adds the requests to the pipe.</summary>
    public static void Map(RouteGroupBuilder pipe)
    {
        pipe.MapPut("/registrations/{name}", async (HttpContext context, LiveRequests live, string name) => Results.Json(live.Register(CandlePipe.ReaderOf(context), name,
            await JsonSerializer.DeserializeAsync<RegistrationRequest>(context.Request.Body, CandleFiles.Json, context.RequestAborted)), CandleFiles.Json));
        pipe.MapGet("/registrations", (HttpContext context, LiveRequests live) => Results.Json(live.ReadLists(CandlePipe.ReaderOf(context)), CandleFiles.Json));
        pipe.MapDelete("/registrations/{name}", (HttpContext context, LiveRequests live, string name) =>
        {
            live.Unregister(CandlePipe.ReaderOf(context), name);
            return Results.NoContent();
        });
        pipe.MapGet("/bars/latest", (HttpContext context, LiveRequests live, string symbols, string timeframe, int count, string? adjustment) =>
            Results.Json(live.ReadLatest(CandlePipe.ReaderOf(context), symbols, timeframe, count, adjustment ?? "raw"), CandleFiles.Json));
        pipe.MapGet("/indicators", (HttpContext context, LiveRequests live, string symbols, string timeframe) =>
            Results.Json(live.ReadIndicators(CandlePipe.ReaderOf(context), symbols, timeframe), CandleFiles.Json));
        pipe.MapGet("/before-open", (HttpContext context, LiveRequests live, string symbols) =>
            Results.Json(live.ReadBeforeOpen(CandlePipe.ReaderOf(context), symbols), CandleFiles.Json));
        pipe.MapGet("/gaps", (HttpContext context, LiveRequests live, string symbol, DateOnly from, DateOnly to) =>
            Results.Json(live.FindGaps(CandlePipe.ReaderOf(context), symbol, from, to), CandleFiles.Json));
        pipe.MapGet("/stream", (HttpContext context, LiveRequests live, long? after) =>
            TypedResults.ServerSentEvents(live.StreamAsync(CandlePipe.ReaderOf(context), after, context.RequestAborted)));
    }

    /// <summary>The reader's lists by name, with their stocks.</summary>
    internal object ReadLists(Reader reader)
    {
        RequireStarted();
        return new { lists = store.Lists(reader.Name + "/") };
    }

    /// <summary>Removes one of the reader's lists. Its stocks are collected on only when another list has them.</summary>
    internal void Unregister(Reader reader, string name)
    {
        RequireStarted();
        store.Unregister($"{reader.Name}/{name}");
        logger.LogInformation("{Reader} removed the list {Name}.", reader.Name, name);
    }

    /// <summary>
    /// Replaces one of the reader's named lists. New stocks are loaded within seconds to minutes. Names that cannot be US stocks, such as
    /// option contracts, are left out and returned. The list of held stocks is never refused for size, because they must be collected until sold.
    /// </summary>
    internal object Register(Reader reader, string name, RegistrationRequest? request)
    {
        RequireStarted();
        if (request?.Symbols is null || name.Length > 100) throw new RequestRefused(400, "Give the list as {\"symbols\": [\"AAPL\"]}.");
        var names = request.Symbols.Where(symbol => !String.IsNullOrWhiteSpace(symbol)).Select(StockName.ToStored).Distinct(StringComparer.Ordinal).ToLookup(StockName.IsStock);
        var symbols = names[true].ToArray();
        if (!store.Register($"{reader.Name}/{name}", symbols, name == Held ? Int32.MaxValue : settings.MaximumStocks))
            throw new RequestRefused(409, $"All lists together would have more than {settings.MaximumStocks} stocks. Nothing was changed.");
        logger.LogInformation("{Reader} registered {Count} stocks as {Name}.", reader.Name, symbols.Length, name);
        return new { name, stocks = symbols.Length, all_stocks = store.Symbols.Count, not_stocks = names[false] };
    }

    /// <summary>
    /// The newest candles of registered stocks, oldest first, for live calculation and display. Daily candles reach back 560 days, which
    /// touches sealed months; the approved design allows that here only, and every such request is logged.
    /// </summary>
    internal object ReadLatest(Reader reader, string symbols, string timeframe, int count, string adjustment)
    {
        var asked = ReadSymbols(symbols, timeframe);
        if (adjustment is not ("raw" or "all")) throw new RequestRefused(400, "Adjustment is raw or all.");
        if (count < 1 || (long)count * asked.Length > MostCandles) throw new RequestRefused(400, $"Ask for at most {MostCandles} candles at once.");
        if (timeframe == "1d") logger.LogInformation("{Reader} read the last {Count} daily candles of {Stocks} stocks for live use.", reader.Name, count, asked.Length);
        return new
        {
            timeframe, adjustment, stocks = asked.ToDictionary(stock => stock.Symbol, stock => new
            {
                read_until = stock.Read?.Until,
                late = collector.IsLate(stock.Read),
                bars = Newest(stock.Symbol, stock.Read, timeframe, count, adjustment == "all")?.Select(candle => CandleAnswer.From(candle, reader, adjustment))
                    ?? throw new RequestRefused(503, $"{stock.Symbol} is still being loaded.")
            })
        };
    }

    /// <summary>The indicators of the newest finished candle; a stock without them is still being loaded.</summary>
    internal object ReadIndicators(Reader reader, string symbols, string timeframe)
    {
        var asked = ReadSymbols(symbols, timeframe);
        return new { reader = reader.Name, timeframe, stocks = asked.ToDictionary(stock => stock.Symbol, stock => indicators.Find(stock.Symbol, timeframe)) };
    }

    /// <summary>The volume before the open against the last 20 trading days, for stocks of the reader's screens.</summary>
    internal BeforeOpenAnswer ReadBeforeOpen(Reader reader, string symbols)
    {
        RequireStarted();
        // A stock that is not collected yet gets no values; it must not take the values of all others away.
        var stocks = collector.Stocks();
        var asked = symbols.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(StockName.ToStored).Where(StockName.IsStock).Distinct(StringComparer.Ordinal).ToArray();
        logger.LogDebug("{Reader} read the volume before the open of {Stocks} stocks.", reader.Name, asked.Length);
        return early.Read(asked.Select(symbol => (symbol, stocks.GetValueOrDefault(symbol))));
    }

    /// <summary>What is missing in a stock's minutes, and why.</summary>
    internal object FindGaps(Reader reader, string symbol, DateOnly from, DateOnly to)
    {
        RequireStarted();
        var stock = StockName.Read(symbol);
        return new { reader = reader.Name, symbol = stock, timeframe = "1m", gaps = gaps.Find(stock, from, to) };
    }

    /// <summary>
    /// Every new row after a number, then new ones as they arrive. A reader that was away for more than a day is told to read the
    /// finished files and the latest candles first. "late" names the stocks that are behind and is sent whenever that list changes.
    /// </summary>
    internal IAsyncEnumerable<SseItem<string>> StreamAsync(Reader reader, long? after, CancellationToken cancellationToken)
    {
        // Checked before the first message, so that a refusal still gets its own status.
        RequireStarted();
        return SendAsync(reader, after, cancellationToken);
    }

    // Produces the messages of one stream until its reader leaves.
    private async IAsyncEnumerable<SseItem<string>> SendAsync(Reader reader, long? after, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var handled = after ?? store.LastSequence;
        if (store.ReceivedAfter(handled) is { } missed && clock.GetUtcNow() - missed > TooFarBehind)
        {
            handled = store.LastSequence;
            yield return Item("behind", new { continue_after = handled, reason = "The first candle you missed is more than a day old. Read the finished files and the latest candles first." }, handled);
        }

        string[] late = [];
        while (!cancellationToken.IsCancellationRequested)
        {
            var last = store.LastSequence;
            var page = last > handled ? store.ReadAfter(handled, StreamPage) : [];
            // Downloaded history is not sent. Everything up to the last number was looked at, so its rows are not read again.
            handled = Math.Max(page.Count == StreamPage ? handled : Math.Max(handled, last), page.Count > 0 ? page[^1].Sequence!.Value : 0);
            foreach (var candle in page) yield return Item("bar", CandleAnswer.From(candle, reader, "raw"), candle.Sequence!.Value);
            var now = collector.Stocks().Where(stock => collector.IsLate(stock.Value)).Select(stock => stock.Key).ToArray();
            if (!now.SequenceEqual(late)) yield return Item("late", new { symbols = late = now, reason = now.Length == 0 ? "All stocks are read again." : collector.Problem ?? "The stocks are being read again." }, handled);
            if (page.Count < StreamPage) await Task.Delay(StreamCheck, clock, cancellationToken);
        }
    }

    // The newest candles of one length, or null while they are not read yet.
    private Candle[]? Newest(string symbol, Coverage? read, string timeframe, int count, bool adjusted)
    {
        if (timeframe == "1d") return candles.ReadDays(symbol, adjusted)?.TakeLast(count).ToArray();
        // So many minutes with trades fill at least the asked number of longer candles; one more covers the unfinished one.
        if (read is null || candles.ReadMinutes(symbol, read, StartOfDay(store.StartOfLast(symbol, (count + 1) * RecentCandles.MinutesOf(timeframe)) ?? read.From), adjusted) is not { } minutes) return null;
        return candles.Build(minutes, timeframe, read).TakeLast(count).ToArray();
    }

    // A longer candle must be built from all its minutes, so reading starts with the day.
    private static DateTimeOffset StartOfDay(DateTimeOffset time) => TradingDays.At(ExchangeDays.NewYorkDay(time), TimeOnly.MinValue);

    // Reads the asked stocks. Only registered ones are answered, because only those are collected.
    private (string Symbol, Coverage? Read)[] ReadSymbols(string symbols, string timeframe)
    {
        RequireStarted();
        if (!RecentCandles.Timeframes.Contains(timeframe)) throw new RequestRefused(400, $"Timeframe is one of {String.Join(", ", RecentCandles.Timeframes)}.");
        var stocks = collector.Stocks();
        return symbols.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(StockName.Read).Distinct(StringComparer.Ordinal)
            .Select(symbol => stocks.TryGetValue(symbol, out var read) ? (symbol, read) : throw new RequestRefused(404, $"{symbol} is not registered or Alpaca does not accept it.")).ToArray();
    }

    // Nothing can be answered before the journal and the exchange calendar were read.
    private void RequireStarted()
    {
        if (!store.IsOpen || !days.IsLoaded) throw new RequestRefused(503, collector.Problem ?? "The service is starting.");
    }

    // One message of the stream, numbered so that a reader can continue after it.
    private static SseItem<string> Item(string name, object data, long number) => new(JsonSerializer.Serialize(data, CandleFiles.Json), name) { EventId = $"{number}" };
}
