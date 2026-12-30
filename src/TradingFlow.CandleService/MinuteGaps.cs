namespace TradingFlow.CandleService;

/// <summary>A period without candles, the end not included, with exactly one reason.</summary>
public sealed record MinuteGap(DateTimeOffset From, DateTimeOffset Until, string Reason);

/// <summary>
/// Explains every missing minute of a stock in the collected hours. "No trades" is only said about minutes for which
/// Alpaca gave a complete answer without a candle.
/// </summary>
public sealed class MinuteGaps(MinuteStore store, MinuteCollector collector, StockRequests alpaca, TradingDays days, DailyPrices prices, TimeProvider clock)
{
    private const int MostDays = 31;

    /// <summary>Lists the gaps of at most 31 days, oldest first. Neighbouring minutes with the same reason are one gap.</summary>
    public IReadOnlyList<MinuteGap> Find(string symbol, DateOnly from, DateOnly until)
    {
        if (from > until || until.DayNumber - from.DayNumber >= MostDays) throw new RequestRefused(400, $"Give a period of at most {MostDays} days.");
        if (from < days.All[0].Day || until > days.All[^1].Day) throw new RequestRefused(400, $"Give days between {days.All[0].Day:yyyy-MM-dd} and {days.All[^1].Day:yyyy-MM-dd}.");
        var read = store.Coverage.GetValueOrDefault(symbol);
        var notRead = ReasonNotRead(symbol, read);
        var gaps = new List<MinuteGap>();
        var trading = days.All.ToDictionary(day => day.Day);
        for (var day = from; day <= until; day = day.AddDays(1))
            if (trading.TryGetValue(day, out var open)) AddDay(gaps, symbol, open, read, notRead);
            else Add(gaps, new(TradingDays.At(day, TimeOnly.MinValue), TradingDays.At(day.AddDays(1), TimeOnly.MinValue), "Market closed"));
        return gaps;
    }

    // Goes through the minutes of one trading day that have ended.
    private void AddDay(List<MinuteGap> gaps, string symbol, TradingDay day, Coverage? read, string notRead)
    {
        var end = days.NewestEnd(clock.GetUtcNow()) is var newest && newest < day.End ? newest : day.End;
        var present = store.Read(symbol, day.Start, day.End).Select(candle => candle.Start).ToHashSet();
        var empty = present.Count == 0 ? ReasonForEmptyDay(symbol, day) : "No trades";
        for (var minute = day.Start; minute < end; minute = minute.AddMinutes(1))
            if (!present.Contains(minute))
                Add(gaps, new(minute, minute.AddMinutes(1), read is null || minute < read.From || minute >= read.Until ? notRead
                    : minute.AddMinutes(1) == read.Until && read.Until < day.End ? "Not confirmed yet: the next read asks again" : empty));
    }

    // A whole day without minutes is compared with the daily candles, which are read separately.
    private string ReasonForEmptyDay(string symbol, TradingDay day)
    {
        if (prices.Find(symbol)?.Raw is not { Count: > 0 } candles) return "No trades";
        if (candles.Any(candle => ExchangeDays.NewYorkDay(candle.Start) == day.Day && candle.Volume > 0)) return "Missing at Alpaca: its daily candle shows trades";
        return ExchangeDays.NewYorkDay(candles[0].Start) > day.Day ? "Not listed yet, by its first daily candle" : "No trades";
    }

    // Why minutes outside the read period are missing.
    private string ReasonNotRead(string symbol, Coverage? read) => alpaca.IsRefused(symbol) ? "Request failed: Alpaca does not accept this stock"
        : !store.Symbols.Contains(symbol) ? "Not requested" : (collector.IsCurrent(read) ? collector.Problem : collector.LoadProblem) is { } problem ? $"Request failed: {problem}" : "Not read yet";

    // Joins a minute to the gap before it when it continues it.
    private static void Add(List<MinuteGap> gaps, MinuteGap gap)
    {
        if (gaps.Count > 0 && gaps[^1].Until == gap.From && gaps[^1].Reason == gap.Reason) gaps[^1] = gaps[^1] with { Until = gap.Until };
        else gaps.Add(gap);
    }
}
