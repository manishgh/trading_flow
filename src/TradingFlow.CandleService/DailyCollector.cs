using TradingFlow.Alpaca;

namespace TradingFlow.CandleService;

/// <summary>
/// Collects the daily candles of every known US stock 30 minutes after the close, one file for each day. The three trading days
/// before are read again; what is missing or changed there is added to the new file, and the earlier files stay as they are.
/// </summary>
public sealed class DailyCollector(
    StockRequests alpaca, CandleCatalogue catalogue, MinuteStore store, TradingDays days, CandleServiceSettings settings, TimeProvider clock,
    ILogger<DailyCollector> logger) : BackgroundService
{
    /// <summary>When a finished daily candle is asked for.</summary>
    public static readonly TimeSpan AfterClose = TimeSpan.FromMinutes(30);

    private const int StocksPerRequest = 200;
    private const int DaysReadAgain = 3;
    // After a long pause the rest follows a minute later, so few candles are in memory at once.
    private const int MostDaysAtOnce = 10;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
    // A candle that arrives later than this did not come on its own evening.
    private static readonly TimeSpan SameEvening = TimeSpan.FromHours(12);

    private string Folder => Path.Combine(settings.ServiceRoot, "1d", "year");

    /// <summary>Why the last read failed, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>The newest day with a file, or null.</summary>
    public DateOnly? Newest => days.IsLoaded ? days.All.LastOrDefault(day => File.Exists(PathOf(day)))?.Day : null;

    /// <summary>Checks every minute whether a day is missing. A failure is repeated after five minutes and never leaves half a file.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (alpaca.IsConfigured && days.IsLoaded && store.IsOpen) await CollectAsync(stoppingToken);
                Problem = null;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                Problem = StockRequests.Describe(error);
                logger.LogWarning(error, "Collecting daily candles failed: {Problem}", Problem);
            }

            await Task.Delay(Problem is null ? CheckInterval : RetryInterval, clock, stoppingToken);
        }
    }

    /// <summary>Writes a file for every finished trading day after the copied history that has none, oldest first.</summary>
    internal async Task CollectAsync(CancellationToken cancellationToken)
    {
        var after = settings.HistoryCut.Periods.Select(period => period.Until).DefaultIfEmpty(DateOnly.MinValue).Max();
        var missing = days.All.Where(day => day.Day > after && day.Close + AfterClose <= clock.GetUtcNow() && !File.Exists(PathOf(day))).Take(MostDaysAtOnce).ToArray();
        if (missing.Length == 0 || !IsStockListComplete()) return;
        var stocks = ListStocks(missing[^1].Day);
        if (stocks.Length == 0) return;
        var first = days.All.Where(day => day.Day < missing[0].Day).TakeLast(DaysReadAgain).FirstOrDefault() ?? missing[0];
        var asked = days.All.Where(day => day.Day >= first.Day && day.Day <= missing[^1].Day).ToDictionary(day => day.Day);
        var candles = await ReadAsync(stocks, asked, cancellationToken);
        foreach (var day in missing) await WriteAsync(day, candles, cancellationToken);
    }

    private IEnumerable<SourceSettings> DailySources => settings.Series.Where(series => series is { Timeframe: "1d", Adjustment: "raw" }).SelectMany(series => series.Sources);

    // Whether all stored daily files were gone through. Before that the list misses stocks, and a finished file is never written again.
    private bool IsStockListComplete() => DailySources.Where(source => source.Kind != "collected").All(catalogue.IsFinished);

    // Every stock with a daily candle this year or last year, and every registered one. A name that is gone simply has no candles.
    private string[] ListStocks(DateOnly day)
    {
        return catalogue.ListStocks(day.Year - 1, DailySources.Select(source => source.Name).ToArray()).Select(StockName.ToStored).Union(store.Symbols).Order(StringComparer.Ordinal).ToArray();
    }

    // Reads all stocks for the period. One failed request fails the whole read, so a file always has every stock.
    private async Task<ILookup<DateOnly, Candle>> ReadAsync(string[] stocks, Dictionary<DateOnly, TradingDay> asked, CancellationToken cancellationToken)
    {
        var candles = new List<Candle>();
        foreach (var group in stocks.Chunk(StocksPerRequest))
        {
            var (bars, received) = await alpaca.ReadAsync(group, "1d", "raw", asked.Values.Min(day => day.Start).AddHours(-4), asked.Values.Max(day => day.Start), cancellationToken);
            candles.AddRange(bars.Where(bar => asked.ContainsKey(ExchangeDays.NewYorkDay(bar.StartUtc)))
                .Select(bar => ToCandle(bar, asked[ExchangeDays.NewYorkDay(bar.StartUtc)], received)));
        }

        return candles.ToLookup(candle => ExchangeDays.NewYorkDay(candle.Start));
    }

    // Writes one day together with what is new or different on the days before it.
    private async Task WriteAsync(TradingDay day, ILookup<DateOnly, Candle> candles, CancellationToken cancellationToken)
    {
        if (!candles[day.Day].Any()) throw new InvalidDataException($"Alpaca has no daily candles for {day.Day:yyyy-MM-dd} yet.");
        var before = days.All.Where(other => other.Day < day.Day).TakeLast(DaysReadAgain).ToArray();
        var stored = new Dictionary<(string Symbol, DateTimeOffset Start), Candle>();
        foreach (var other in before.Where(other => File.Exists(PathOf(other))))
            foreach (var candle in await CandleParquet.ReadAsync(PathOf(other), cancellationToken)) stored[(candle.Symbol, candle.Start)] = candle;
        var changed = before.Where(other => File.Exists(PathOf(other))).SelectMany(other => candles[other.Day])
            .Select(candle => (Candle: candle, Stored: stored.GetValueOrDefault((candle.Symbol, candle.Start))))
            .Where(pair => pair.Stored is null || !pair.Stored.HasSameValues(pair.Candle))
            .Select(pair => pair.Stored is null ? pair.Candle : pair.Candle with { Arrival = Arrival.Correction }).ToArray();
        IReadOnlyList<Candle> rows = [.. changed.Concat(candles[day.Day]).OrderBy(candle => candle.Symbol, StringComparer.Ordinal).ThenBy(candle => candle.Start)];
        await CandleParquet.WriteAsync(PathOf(day), new[] { rows }.ToAsyncEnumerable(), cancellationToken);
        logger.LogInformation("Wrote {Rows} daily candles for {Day}; {Changed} of them add to or correct the days before.", rows.Count, day.Day, changed.Length);
    }

    /// <summary>Gives a daily candle the real exchange close as its end.</summary>
    internal static Candle ToCandle(AlpacaBar bar, TradingDay day, DateTimeOffset received) => new(bar.Symbol, "1d", bar.StartUtc, day.Close, received,
        bar.Open, bar.High, bar.Low, bar.Close, bar.Volume, bar.Vwap, bar.TradeCount, received - day.Close <= SameEvening ? Arrival.Live : Arrival.Refill);

    private string PathOf(TradingDay day) => Path.Combine(Folder, $"{day.Day.Year}", $"{day.Day:yyyy-MM-dd}.parquet");
}
