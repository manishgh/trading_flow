namespace TradingFlow.CandleService;

/// <summary>
/// Turns the journal into finished files. After 20:00 New York time the whole day is asked for again, missing and changed candles are
/// added to the journal, and one file is written with every row of the day. Days that a stock is not in, because no list had it, go into a
/// file of its own.
/// </summary>
public sealed class FinishedDays(StockRequests alpaca, MinuteStore store, TradingDays days, CandleServiceSettings settings, TimeProvider clock, ILogger<FinishedDays> logger)
{
    private const int StocksPerRequest = 100;
    private static readonly TimeSpan AfterEnd = TimeSpan.FromMinutes(5);
    // The day whose file is being written; a stock that comes back meanwhile is treated as if the file were finished.
    private DateOnly? writing;
    private readonly HashSet<string> withoutTrades = new(StringComparer.Ordinal);

    private string Folder => Path.Combine(settings.ServiceRoot, "1m");

    /// <summary>The newest trading day, or the day after it when its file is already written.</summary>
    public DateOnly FirstUnfinishedDay(DateTimeOffset now)
    {
        var latest = days.Latest(now).Day;
        return File.Exists(PathOf(latest)) ? latest.AddDays(1) : latest;
    }

    /// <summary>Whether a finished day after the stock's last read does not have it, because no list had the stock then.</summary>
    public bool IsLeftOut(Coverage read, DateTimeOffset now) => FirstMissed(read, now) is not null;

    /// <summary>
    /// Plans the file for the days a returning stock missed. When its earlier file was never written, the new one starts there, so no day is lost.
    /// </summary>
    public Coverage Return(string symbol, Coverage read, DateTimeOffset now) => FirstMissed(read, now) is not { } missed ? read : read with
    {
        HistoryDay = LastHistoryDay(read) is { } last && !File.Exists(HistoryPathOf(symbol, read)) && ReadHistory(symbol, read, last).Count > 0 ? read.HistoryDay : missed.Day,
        AddedDay = FirstUnfinishedDay(now)
    };

    /// <summary>The newest finished day, or null.</summary>
    public DateOnly? Newest => days.IsLoaded ? days.All.LastOrDefault(day => File.Exists(PathOf(day.Day)))?.Day : null;

    /// <summary>Writes the next missing file. Returns false when none is due or a stock is still being loaded for it.</summary>
    internal async Task<bool> WriteNextAsync(CancellationToken cancellationToken)
    {
        var coverage = store.Coverage;
        if (coverage.Count == 0) return false;
        foreach (var (symbol, read) in coverage)
            if (await WriteHistoryAsync(symbol, read, cancellationToken)) return true;

        var firstDay = coverage.Values.Min(read => read.AddedDay);
        foreach (var due in days.All.Where(day => day.Day >= firstDay && day.End + AfterEnd <= clock.GetUtcNow() && !File.Exists(PathOf(day.Day))))
            try
            {
                writing = due.Day;
                if (await WriteDayAsync(due, cancellationToken)) return true;
            }
            finally
            {
                writing = null;
            }

        return false;
    }

    // Writes a stock's own days once they are completely read.
    private async Task<bool> WriteHistoryAsync(string symbol, Coverage read, CancellationToken cancellationToken)
    {
        if (LastHistoryDay(read) is not { } last || read.Until < last.End) return false;
        var path = HistoryPathOf(symbol, read);
        if (withoutTrades.Contains(path) || File.Exists(path)) return false;
        var candles = ReadHistory(symbol, read, last);
        if (candles.Count == 0)
        {
            withoutTrades.Add(path);
            return false;
        }

        await CandleParquet.WriteAsync(path, new[] { candles }.ToAsyncEnumerable(), cancellationToken);
        return true;
    }

    // Asks for the whole day again and writes its file. Every stock that was collected on that day is in it.
    private async Task<bool> WriteDayAsync(TradingDay day, CancellationToken cancellationToken)
    {
        if (StocksOf(day) is not { Length: > 0 } symbols) return false;
        var changed = 0;
        foreach (var group in symbols.Chunk(StocksPerRequest))
        {
            var (bars, received) = await alpaca.ReadAsync(group, "1m", "raw", day.Start, day.End.AddMinutes(-1), cancellationToken);
            changed += store.Save(bars.Select(bar => MinuteCollector.ToCandle(bar, received, Arrival.Refill)), new Dictionary<string, Coverage>());
        }

        // A stock that was read up to this day in the meantime belongs in the file too.
        if (StocksOf(day)?.SequenceEqual(symbols) != true) return false;
        var rows = await CandleParquet.WriteAsync(PathOf(day.Day), ReadGroups(symbols, day).ToAsyncEnumerable(), cancellationToken);
        logger.LogInformation("Finished {Day}: {Rows} rows for {Stocks} stocks; the evening read added or corrected {Changed}.", day.Day, rows, symbols.Length, changed);
        return true;
    }

    // The stocks that were collected on a day, or null while one of them is still being read. A stock Alpaca refused since then keeps its rows.
    private string[]? StocksOf(TradingDay day)
    {
        var collected = store.Coverage.Where(stock => stock.Value.AddedDay <= day.Day).ToArray();
        var registered = store.Symbols.Where(symbol => !alpaca.IsRefused(symbol)).ToHashSet(StringComparer.Ordinal);
        if (collected.Any(stock => stock.Value.Until < day.End && registered.Contains(stock.Key))) return null;
        return collected.Where(stock => stock.Value.Until > day.Start).Select(stock => stock.Key).Order(StringComparer.Ordinal).ToArray();
    }

    // The day's rows from the journal, one group of stocks at a time, sorted by stock and time.
    private IEnumerable<IReadOnlyList<Candle>> ReadGroups(string[] symbols, TradingDay day) =>
        symbols.Chunk(StocksPerRequest).Select(group => group.SelectMany(symbol => store.Read(symbol, day.Start, day.End, allVersions: true)).ToArray());

    // The first finished day that began after a stock's last read.
    private TradingDay? FirstMissed(Coverage read, DateTimeOffset now) => days.All.FirstOrDefault(day => day.Start >= read.Until && day.Start <= now && (day.Day == writing || File.Exists(PathOf(day.Day))));

    // The last day of a stock's own file, or null when it needs none.
    private TradingDay? LastHistoryDay(Coverage read) => days.All.LastOrDefault(day => day.Day >= read.HistoryDay && day.Day < read.AddedDay);

    // The rows of a stock's own days.
    private IReadOnlyList<Candle> ReadHistory(string symbol, Coverage read, TradingDay last) =>
        store.Read(symbol, TradingDays.At(read.HistoryDay, TimeOnly.MinValue), last.End, allVersions: true);

    private string HistoryPathOf(string symbol, Coverage read) =>
        Path.Combine(Folder, "history", $"{symbol}_{read.HistoryDay:yyyy-MM-dd}_{read.AddedDay.AddDays(-1):yyyy-MM-dd}.parquet");

    private string PathOf(DateOnly day) => Path.Combine(Folder, "day", $"{day.Year}", $"{day:yyyy-MM-dd}.parquet");
}
