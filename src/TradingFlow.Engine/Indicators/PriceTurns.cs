using System.Globalization;
using Skender.Stock.Indicators;

namespace TradingFlow.Engine.Indicators;

/// <summary>A finished candle from the candle service, adjusted for splits and dividends.</summary>
public sealed record PriceCandle(DateTimeOffset Start, DateTimeOffset End, decimal Open, decimal High, decimal Low, decimal Close);

/// <summary>Finished candles of a stock or fund, oldest first: daily ones and the newest 15-minute ones, with those of the day of the purchase in front when they are known.</summary>
public sealed record PriceHistory(IReadOnlyList<PriceCandle> Days, IReadOnlyList<PriceCandle> Quarters);

/// <summary>When a position was opened and at which average price.</summary>
public sealed record PositionStart(DateTimeOffset OpenedAtUtc, decimal Price);

/// <summary>One sign that the price of a held stock turned against the position.</summary>
/// <param name="Rule">"break", "trend" or "giveback".</param>
/// <param name="Anchor">What the sign is about: the day, or the best price. It stays the same as long as it is about the same thing.</param>
/// <param name="Level">The price the stock has to get back beyond before the same rule may speak again.</param>
public sealed record PriceTurn(string Rule, string Anchor, decimal Level, DateTimeOffset SeenAtUtc, string Text);

/// <summary>
/// The three rules the user approved on 30 December 2026, for a bought stock and, mirrored, for one sold short: a break of yesterday's range that holds while the stock
/// does worse than its sector, the first clear daily close beyond the 21-day average, and gains given back by three normal daily moves. A normal daily move
/// is the average daily range over 22 days. The limits are judgement and not measured yet. They only inform: no order code reads them.
/// </summary>
public static class PriceTurns
{
    public const string Break = "break";
    public const string Trend = "trend";
    public const string GiveBack = "giveback";
    private const int AverageDays = 21;
    private const int MoveDays = 22;
    private const decimal ClearlyBeyond = 0.25m;
    private const decimal ClearlyWeaker = 0.5m;
    private const decimal GivenBack = 3m;
    public static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeSpan Open = new(9, 30, 0);
    private static readonly TimeSpan Close = new(16, 0, 0);
    private static readonly TimeSpan EarlyClose = new(13, 0, 0);
    // The first half hour swings too much.
    private static readonly TimeSpan FirstClose = new(10, 0, 0);

    /// <summary>All signs that hold now. A stock without enough days, or a position whose start is not known, gets only the rules that can be calculated.</summary>
    /// <param name="stock">Well over 22 days, so that the average has settled, and the whole newest day in 15-minute candles.</param>
    /// <param name="fund">The fund of its sector, or null while it cannot be read; the break rule then stays silent.</param>
    public static IReadOnlyList<PriceTurn> Find(bool isLong, PositionStart? start, PriceHistory stock, PriceHistory? fund)
    {
        // Prices of a short position are looked at upside down, so every rule is written once, for a bought stock.
        var side = isLong ? 1m : -1m;
        var today = Newest(stock.Quarters);
        var before = today.Length == 0 ? [] : stock.Days.Where(day => DayOf(day.Start) < DayOf(today[0].Start)).ToArray();
        var moves = MovesOf(before);
        PriceTurn?[] turns =
        [
            FindTrend(side, start, stock.Days),
            moves.Length > 0 && moves[^1] is { } move && fund is not null ? FindBreak(side, move, before[^1], today, fund) : null,
            moves.Length > 0 && start is not null ? FindGiveBack(side, start, before, moves, today, Regular(stock.Quarters)) : null
        ];
        return turns.OfType<PriceTurn>().ToArray();
    }

    /// <summary>
    /// Compares the open signs of a position with its newest candles: which ended because the price recovered or the position is a newer one, and which are new. A rule
    /// with an open sign stays silent, and an ended sign does not come back.
    /// </summary>
    public static (IReadOnlyList<PriceTurn> Ended, IReadOnlyList<PriceTurn> Fresh) Update(IReadOnlyCollection<PriceTurn> open, bool isLong, PositionStart? start, PriceHistory stock, PriceHistory? fund)
    {
        var ended = open.Where(turn => start?.OpenedAtUtc > turn.SeenAtUtc || IsOver(turn, isLong, stock)).ToArray();
        var fresh = Find(isLong, start, stock, fund).Where(turn => !open.Any(other => other.Rule == turn.Rule && (!ended.Contains(other) || other.Anchor == turn.Anchor))).ToArray();
        return (ended, fresh);
    }

    /// <summary>Whether the price recovered since a sign was seen, so that the same rule may speak again.</summary>
    public static bool IsOver(PriceTurn turn, bool isLong, PriceHistory stock)
    {
        var side = isLong ? 1m : -1m;
        if (turn.Rule == GiveBack)
            // The daily candle of the day itself also covers the time before the sign, and even before the purchase.
            return stock.Days.Where(day => day.Start > turn.SeenAtUtc).Concat(Regular(stock.Quarters)).Any(candle => candle.End > turn.SeenAtUtc && side * Best(side, candle) > side * turn.Level);
        var later = stock.Days.Where(day => day.End > turn.SeenAtUtc).ToArray();
        if (turn.Rule == Break) return later.Any(day => side * day.Close > side * turn.Level);
        var averages = AveragesOf(stock.Days);
        return stock.Days.Zip(averages).Any(day => day.First.End > turn.SeenAtUtc && day.Second is { } average && side * day.First.Close >= side * average);
    }

    // Two finished 15-minute closes in a row, after 10:00, clearly below yesterday's low, while the stock lost clearly more than its fund since yesterday's close.
    private static PriceTurn? FindBreak(decimal side, decimal move, PriceCandle yesterday, PriceCandle[] today, PriceHistory fund)
    {
        var level = side > 0 ? yesterday.Low : yesterday.High;
        var last = today.Where(candle => TimeOf(candle.End) > FirstClose).TakeLast(2).ToArray();
        if (last.Length < 2 || last.Any(candle => side * (candle.Close - level) > -ClearlyBeyond * move)) return null;
        var fundNow = fund.Quarters.FirstOrDefault(candle => candle.Start == last[1].Start)?.Close;
        var fundBefore = fund.Days.FirstOrDefault(day => DayOf(day.Start) == DayOf(yesterday.Start))?.Close;
        if (fundNow is null || fundBefore is not > 0m || yesterday.Close <= 0m) return null;
        var difference = (last[1].Close / yesterday.Close - fundNow.Value / fundBefore.Value) * yesterday.Close;
        return side * difference > -ClearlyWeaker * move ? null : new(Break, Text(DayOf(last[1].Start)), level, last[1].End,
            $"Price {Text(last[1].Close)}, {(side > 0 ? "below yesterday's low" : "above yesterday's high")}, {Text(level)}, for half an hour and {(side > 0 ? "weaker" : "stronger")} than its sector");
    }

    // The first close clearly on the wrong side of the average since it was last on the right side. It says the same on the days after. When that was before the purchase, the trend was known then.
    private static PriceTurn? FindTrend(decimal side, PositionStart? start, IReadOnlyList<PriceCandle> days)
    {
        var averages = AveragesOf(days);
        var moves = MovesOf(days);
        PriceTurn? found = null;
        for (var i = days.Count - 1; i >= 0; i--)
        {
            if (averages[i] is not { } average || moves[i] is not { } move || side * days[i].Close >= side * average) break;
            if (side * (days[i].Close - average) <= -ClearlyBeyond * move)
                found = new(Trend, Text(DayOf(days[i].Start)), average, days[i].End, $"Daily close {Text(days[i].Close)}, clearly {(side > 0 ? "below" : "above")} the 21-day average, {Text(average)}, for the first time");
        }

        return found?.SeenAtUtc <= start?.OpenedAtUtc ? null : found;
    }

    // Two 15-minute closes in a row more than three normal daily moves from the best price since the position was opened. The limit never moves back.
    private static PriceTurn? FindGiveBack(decimal side, PositionStart start, PriceCandle[] before, decimal?[] moves, PriceCandle[] today, IEnumerable<PriceCandle> quarters)
    {
        var opened = DayOf(start.OpenedAtUtc);
        var best = start.Price;
        decimal? limit = null;
        for (var i = 0; i < before.Length; i++)
        {
            if (DayOf(before[i].Start) is var day && day < opened) continue;
            Follow(day > opened ? Best(side, before[i]) : BestOfFirstDay(before[i].Close), moves[i]);
        }

        var since = today.Where(candle => candle.Start >= start.OpenedAtUtc).ToArray();
        foreach (var candle in since) Follow(Best(side, candle), moves[^1]);
        var last = since.TakeLast(2).ToArray();
        return last.Length < 2 || limit is not { } final || last.Any(candle => side * candle.Close >= side * final) ? null : new(GiveBack, Text(best), best, last[1].End,
            $"Price {Text(last[1].Close)}, more than 3 normal daily moves {(side > 0 ? "below the highest" : "above the lowest")} price since you {(side > 0 ? "bought" : "sold short")}, {Text(best)}");

        // The best price after the purchase on its day. Without the 15-minute candles of that day only its close is known to come later.
        decimal BestOfFirstDay(decimal close) => quarters.Where(candle => candle.Start >= start.OpenedAtUtc && DayOf(candle.Start) == opened).Select(candle => side * Best(side, candle)).Append(side * close).Max() * side;

        // Takes a better price over, and tightens the limit.
        void Follow(decimal price, decimal? move)
        {
            if (side * price > side * best) best = price;
            if (move is not { } known) return;
            var candidate = best - side * GivenBack * known;
            if (limit is null || side * candidate > side * limit.Value) limit = candidate;
        }
    }

    // The regular 15-minute candles of the newest day that has any.
    private static PriceCandle[] Newest(IReadOnlyList<PriceCandle> quarters) => Regular(quarters).ToArray() is { Length: > 0 } regular ? regular.Where(candle => DayOf(candle.Start) == DayOf(regular[^1].Start)).ToArray() : [];

    private static IEnumerable<PriceCandle> Regular(IReadOnlyList<PriceCandle> quarters) => quarters.Where(candle => IsRegular(candle.Start));

    /// <summary>Whether a moment lies in the regular trading of its day. On the three half days of a year it ends at 13:00. Holidays have no candles and are not looked at.</summary>
    public static bool IsRegular(DateTimeOffset moment) => TimeOf(moment) is var time && time >= Open && time < (IsHalfDay(DayOf(moment)) ? EarlyClose : Close);

    // The day before Independence Day, the Friday after Thanksgiving and Christmas Eve.
    private static bool IsHalfDay(DateOnly day) => day switch
    {
        { Month: 7, Day: 3 } => day.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Thursday,
        { Month: 11, DayOfWeek: DayOfWeek.Friday } => day.Day is >= 23 and <= 29,
        { Month: 12, Day: 24 } => day.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Thursday,
        _ => false
    };

    private static decimal Best(decimal side, PriceCandle candle) => side > 0 ? candle.High : candle.Low;

    // The 21-day average at each day; null while there are too few days.
    private static decimal?[] AveragesOf(IReadOnlyList<PriceCandle> days) => days.Count <= AverageDays ? new decimal?[days.Count] : Quotes(days).GetEma(AverageDays).Select(result => (decimal?)result.Ema).ToArray();

    /// <summary>The normal daily move after the last of some days, or null while there are too few.</summary>
    public static decimal? NormalMove(IReadOnlyList<PriceCandle> days) => MovesOf(days).LastOrDefault();

    // The normal daily move at each day; null while there are too few days.
    private static decimal?[] MovesOf(IReadOnlyList<PriceCandle> days) => days.Count <= MoveDays ? new decimal?[days.Count] : Quotes(days).GetAtr(MoveDays).Select(result => (decimal?)result.Atr).ToArray();

    // The candles in the form of the indicator library.
    private static IReadOnlyList<Quote> Quotes(IReadOnlyList<PriceCandle> days) =>
        days.Select(day => new Quote { Date = day.Start.UtcDateTime, Open = day.Open, High = day.High, Low = day.Low, Close = day.Close }).ToArray();

    // The New York calendar day of a moment.
    private static DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, NewYork).DateTime);

    private static TimeSpan TimeOf(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, NewYork).TimeOfDay;

    private static string Text(decimal price) => price.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Text(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
