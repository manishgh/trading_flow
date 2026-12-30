using System.Collections.Concurrent;
using TradingFlow.Domain.Market;

namespace TradingFlow.CandleService;

/// <summary>
/// Compares the volume before the open with the same minutes of the last 20 trading days. The normal volume of each stock is worked out once
/// a day, because the earlier days no longer change.
/// </summary>
public sealed class BeforeTheOpen(MinuteStore store, MinuteCollector collector, TradingDays days, DailyPrices prices, TimeProvider clock)
{
    private const int NormalDays = 20;
    private const int ShownDays = 5;
    private static readonly TimeOnly RegularOpen = new(9, 30);
    private readonly ConcurrentDictionary<string, NormalEarlyVolume> normal = new(StringComparer.Ordinal);

    /// <summary>The volume traded on average until each minute of the early session; entry 0 is before the first one.</summary>
    private sealed record NormalEarlyVolume(DateOnly Day, double OldestPrice, decimal[] UntilMinute, int Sessions);

    /// <summary>The answer for some collected stocks; one without its history yet gets no values.</summary>
    public BeforeOpenAnswer Read(IEnumerable<(string Symbol, Coverage? Read)> stocks)
    {
        var today = days.Latest(clock.GetUtcNow());
        return new(today.Day, TradingDays.At(today.Day, RegularOpen), stocks.ToDictionary(stock => stock.Symbol, stock => ReadStock(stock.Symbol, stock.Read, today)));
    }

    // One stock, or null while its daily candles or its minutes are not read yet.
    private StockBeforeOpen? ReadStock(string symbol, Coverage? read, TradingDay today)
    {
        if (!collector.IsCurrent(read) || prices.Find(symbol) is not { } daily) return null;
        var open = TradingDays.At(today.Day, RegularOpen);
        var until = read!.Until < open ? read.Until : open;
        var average = FindNormal(symbol, read, daily, today);
        var minutes = Math.Clamp((int)(until - today.Start).TotalMinutes, 0, average.UntilMinute.Length - 1);
        return new(read.Until, collector.IsLate(read), store.Read(symbol, today.Start, until).Sum(minute => minute.Volume),
            average.Sessions == 0 ? null : average.UntilMinute[minutes], average.Sessions, ReadDays(daily, today), MedianVolume(daily.Adjusted.SkipLast(1).TakeLast(NormalDays)));
    }

    // The last finished days, or none when the candle of the newest one is missing: news would then be dated by the wrong day.
    private FinishedDay[] ReadDays(StockDays daily, TradingDay today) =>
        daily.Adjusted.LastOrDefault() is { } newest && ExchangeDays.NewYorkDay(newest.Start) >= days.Before(today).Day ? daily.Adjusted.TakeLast(ShownDays).Select(ToDay).ToArray() : [];

    // The middle volume of some days, so that a day with news does not make the next ones look quiet; null without any day.
    private static decimal? MedianVolume(IEnumerable<Candle> candles)
    {
        var volumes = candles.Select(candle => (decimal)candle.Volume).Order().ToArray();
        return volumes.Length == 0 ? null : (volumes[(volumes.Length - 1) / 2] + volumes[volumes.Length / 2]) / 2m;
    }

    // The averages of the days before today, from memory within a day. A new split or dividend changes the oldest adjusted price, and then they are made again.
    private NormalEarlyVolume FindNormal(string symbol, Coverage read, StockDays daily, TradingDay today)
    {
        var oldestPrice = daily.Adjusted.FirstOrDefault()?.Close ?? 0;
        if (normal.TryGetValue(symbol, out var known) && known.Day == today.Day && known.OldestPrice == oldestPrice) return known;
        // A day before the listing has no daily candle; counted as a day without trades it would make the average too small.
        var listed = daily.Raw.Select(day => ExchangeDays.NewYorkDay(day.Start)).ToHashSet();
        var sessions = days.All.Where(day => day.Day < today.Day && day.Start >= read.From && listed.Contains(day.Day)).TakeLast(NormalDays).ToArray();
        var sums = new decimal[(int)(TradingDays.At(today.Day, RegularOpen) - today.Start).TotalMinutes + 1];
        foreach (var (session, minutes) in sessions.Zip(store.Read(symbol, sessions.Select(session => (session.Start, TradingDays.At(session.Day, RegularOpen))))))
            foreach (var minute in minutes)
                sums[(int)(minute.Start - session.Start).TotalMinutes + 1] += daily.Adjust(minute).Volume;
        for (var minute = 1; minute < sums.Length; minute++) sums[minute] += sums[minute - 1];
        return normal[symbol] = new(today.Day, oldestPrice, sums.Select(sum => sessions.Length == 0 ? 0 : sum / sessions.Length).ToArray(), sessions.Length);
    }

    // A daily candle with the moment its regular session closed.
    private FinishedDay ToDay(Candle candle)
    {
        var day = ExchangeDays.NewYorkDay(candle.Start);
        return new(day, days.All.Single(other => other.Day == day).Close, (decimal)candle.Close, candle.Volume);
    }
}
