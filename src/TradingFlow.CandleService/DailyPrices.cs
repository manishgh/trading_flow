using System.Collections.Concurrent;

namespace TradingFlow.CandleService;

/// <summary>
/// The daily candles of one stock, as traded and as adjusted by Alpaca for splits and dividends until now. Kept in memory only,
/// because adjusted prices change backwards with every new dividend.
/// </summary>
public sealed record StockDays(IReadOnlyList<Candle> Raw, IReadOnlyList<Candle> Adjusted)
{
    private readonly (DateOnly Day, double Price, double Volume)[] factors = Raw.Join(Adjusted, raw => raw.Start, adjusted => adjusted.Start,
        (raw, adjusted) => (ExchangeDays.NewYorkDay(raw.Start), adjusted.Close / raw.Close, raw.Volume == 0 ? 1 : (double)adjusted.Volume / raw.Volume)).ToArray();

    /// <summary>
    /// Gives a candle of any length the adjustment of its day. A day after the newest finished one is as traded.
    /// The factor comes from two rounded closing prices, so a price can differ from Alpaca's own by about 0.01%.
    /// </summary>
    public Candle Adjust(Candle candle)
    {
        var day = ExchangeDays.NewYorkDay(candle.Start);
        var at = Array.BinarySearch(factors, (day, 0, 0), Comparer<(DateOnly Day, double, double)>.Create((one, other) => one.Day.CompareTo(other.Day)));
        var (_, price, volume) = at >= 0 ? factors[at] : ~at < factors.Length ? factors[~at] : (day, 1, 1);
        return price == 1 && volume == 1 ? candle : candle with
        {
            Open = candle.Open * price, High = candle.High * price, Low = candle.Low * price, Close = candle.Close * price,
            AveragePrice = candle.AveragePrice * price, Volume = (long)Math.Round(candle.Volume * volume)
        };
    }
}

/// <summary>Keeps the daily candles of the registered stocks for live calculations and asks for them again every hour.</summary>
public sealed class DailyPrices(StockRequests alpaca, TradingDays days, TimeProvider clock)
{
    private const int StocksPerRequest = 100;
    private static readonly TimeSpan ReadAgainAfter = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, (StockDays Days, DateTimeOffset ReadUtc)> stocks = new(StringComparer.Ordinal);

    /// <summary>A stock's daily candles, or null until they were read.</summary>
    public StockDays? Find(string symbol) => stocks.TryGetValue(symbol, out var found) ? found.Days : null;

    /// <summary>When a stock's daily candles were read; a new time means its calculations must be repeated.</summary>
    public DateTimeOffset? ReadUtc(string symbol) => stocks.TryGetValue(symbol, out var found) ? found.ReadUtc : null;

    /// <summary>Reads the stocks that are new or older than an hour and forgets the ones no longer registered.</summary>
    public async Task RefreshAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
    {
        foreach (var gone in stocks.Keys.Except(symbols, StringComparer.Ordinal)) stocks.TryRemove(gone, out _);
        var now = clock.GetUtcNow();
        var finished = days.All.Where(day => day.Close + DailyCollector.AfterClose <= now).ToDictionary(day => day.Day);
        foreach (var group in symbols.Where(symbol => ReadUtc(symbol) is not { } read || now - read >= ReadAgainAfter).Chunk(StocksPerRequest))
        {
            var raw = await ReadAsync(group, "raw", finished, cancellationToken);
            var adjusted = await ReadAsync(group, "all", finished, cancellationToken);
            foreach (var symbol in group) stocks[symbol] = (new(KeepReceived(raw[symbol], Find(symbol)?.Raw), KeepReceived(adjusted[symbol], Find(symbol)?.Adjusted)), now);
        }
    }

    // A candle that did not change since it was read before keeps the time it was first received.
    private static Candle[] KeepReceived(IEnumerable<Candle> candles, IReadOnlyList<Candle>? before)
    {
        var known = (before ?? []).ToDictionary(candle => candle.Start);
        return candles.Select(candle => known.TryGetValue(candle.Start, out var same) && same.HasSameValues(candle) ? same : candle).ToArray();
    }

    // Reads one price series; a day that has not finished is left out.
    private async Task<ILookup<string, Candle>> ReadAsync(string[] symbols, string adjustment, Dictionary<DateOnly, TradingDay> finished, CancellationToken cancellationToken)
    {
        var last = finished.Values.MaxBy(day => day.Day)!;
        var (bars, received) = await alpaca.ReadAsync(symbols, "1d", adjustment, days.All[0].Start.AddHours(-4), last.Start, cancellationToken);
        return bars.Where(bar => finished.ContainsKey(ExchangeDays.NewYorkDay(bar.StartUtc)))
            .Select(bar => DailyCollector.ToCandle(bar, finished[ExchangeDays.NewYorkDay(bar.StartUtc)], received)).ToLookup(candle => candle.Symbol, StringComparer.Ordinal);
    }
}
