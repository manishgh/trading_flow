using TradingFlow.Engine.Indicators;

namespace TradingFlow.Research.Signals;

/// <summary>One finished regular trading day of a stock or fund with its daily candle and its 15-minute candles.</summary>
public sealed record StudyDay(PriceCandle Day, IReadOnlyList<PriceCandle> Quarters);

/// <summary>A stock whose alerts are measured, beside its fund. Days start early enough for the averages.</summary>
public sealed record StudyStock(string Symbol, IReadOnlyList<StudyDay> Stock, IReadOnlyList<StudyDay> Fund);

/// <summary>What followed a moment. Null means that the price reached neither side in time.</summary>
public sealed record TurnOutcome(string Symbol, bool IsLong, string Rule, DateTimeOffset At, bool? IsRight);

/// <summary>One rule in one month: how often it was right, beside random days of the same stocks.</summary>
/// <param name="PerStock">Alerts for each watched position in the month, long and short counted apart.</param>
public sealed record TurnMonth(DateOnly Month, string Rule, int Alerts, double PercentRight, double PercentRightAtRandom, double PerStock);

/// <summary>The verdict on a rule over the whole period.</summary>
/// <param name="LeastDifference">How many points better than random it is at least, allowing for chance.</param>
/// <param name="PerStockAndMonth">Alerts for one held position in a month, for the side with more of them.</param>
public sealed record TurnVerdict(string Rule, int Alerts, double PercentRight, double PercentRightAtRandom, double LeastDifference, double PerStockAndMonth, string Verdict);

/// <summary>
/// Measures the alerts about held stocks on past candles with the same rules the desk uses. Every stock is held long and short, with a new position after a fixed number of
/// trading days. An alert was right when the stock, compared with its fund, moved one normal daily move further against the position before it moved one back, within ten trading days.
/// It says how useful a warning is, not what a trade would have earned.
/// </summary>
public static class PriceTurnStudy
{
    /// <summary>Days before the measured period that the averages need to settle.</summary>
    public const int SettleDays = 150;
    /// <summary>Trading days after an alert in which it is judged.</summary>
    public const int JudgeDays = 10;
    // The limits of the approved design. Fewer alerts than this prove nothing.
    private const int FewestAlerts = 100;
    private const double LeastBetter = 5d;
    private const double MostPerMonth = 2d;
    private const int RandomPerAlert = 20;

    /// <summary>All alerts of a stock from a day on, long and short, each with the same time of day on random other days of that month. The caller gives days until ten after the last measured one.</summary>
    /// <param name="holdDays">Trading days after which a position is replaced by a new one.</param>
    public static (IReadOnlyList<TurnOutcome> Alerts, IReadOnlyList<TurnOutcome> Random) Measure(StudyStock item, DateOnly from, DateOnly until, int holdDays, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(holdDays, 1);
        var alerts = new List<TurnOutcome>();
        var random = new List<TurnOutcome>();
        var funds = item.Fund.ToDictionary(day => DayOf(day.Day));
        var first = Math.Max(SettleDays, FirstIndex(item.Stock, from));
        foreach (var isLong in new[] { true, false })
        {
            // The same numbers at every run, and others for each stock and side.
            var dice = new Random(item.Symbol.Aggregate(isLong ? 17 : 19, (sum, letter) => unchecked(sum * 31 + letter)));
            for (var opened = first; opened < item.Stock.Count && DayOf(item.Stock[opened].Day) <= until; opened += holdDays)
                foreach (var (turn, day) in FindTurns(item, funds, opened, Math.Min(opened + holdDays, item.Stock.Count), until, isLong, cancellationToken))
                {
                    if (Judge(item, funds, day, turn.SeenAtUtc, isLong) is not { } outcome) continue;
                    alerts.Add(outcome with { Rule = turn.Rule });
                    // Not on the day itself, because what happened before the alert is the reason for it.
                    var others = Enumerable.Range(first, item.Stock.Count - first).Where(index => index != day && MonthOf(item.Stock[index].Day.Start) == MonthOf(turn.SeenAtUtc)).ToArray();
                    for (var i = 0; others.Length > 0 && i < RandomPerAlert; i++)
                        if (others[dice.Next(others.Length)] is var index && MomentOn(item.Stock[index], turn.SeenAtUtc) is { } moment && Judge(item, funds, index, moment, isLong) is { } other)
                            random.Add(other with { Rule = turn.Rule });
                }
        }

        return (alerts, random);
    }

    /// <summary>The monthly table, newest rules and months apart.</summary>
    public static IReadOnlyList<TurnMonth> ByMonth(IReadOnlyCollection<TurnOutcome> alerts, IReadOnlyCollection<TurnOutcome> random, int stocks)
    {
        var chance = random.ToLookup(outcome => (MonthOf(outcome.At), outcome.Rule));
        return alerts.GroupBy(outcome => (Month: MonthOf(outcome.At), outcome.Rule)).OrderBy(group => group.Key.Month).ThenBy(group => group.Key.Rule, StringComparer.Ordinal)
            .Select(group => new TurnMonth(group.Key.Month, group.Key.Rule, group.Count(), PercentRight(group), PercentRight(chance[group.Key]), group.Count() / (2d * stocks))).ToArray();
    }

    /// <summary>One verdict for each rule against the limits of the approved design.</summary>
    /// <param name="months">Length of the measured period.</param>
    public static IReadOnlyList<TurnVerdict> Judge(IReadOnlyCollection<TurnOutcome> alerts, IReadOnlyCollection<TurnOutcome> random, int stocks, double months)
    {
        var chance = random.ToLookup(outcome => outcome.Rule);
        return alerts.GroupBy(outcome => outcome.Rule).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group =>
        {
            var (count, right, expected) = (group.Count(), PercentRight(group), PercentRight(chance[group.Key]));
            var least = right - expected - 1.96d * ErrorOf([.. group], right);
            // A position is either long or short, so the side with more alerts decides.
            var perMonth = group.GroupBy(outcome => outcome.IsLong).Max(side => side.Count()) / (stocks * months);
            var verdict = count < FewestAlerts ? "not proven: fewer than 100 alerts" : right - expected < LeastBetter ? "drop: not 5 points better than random days"
                : perMonth > MostPerMonth ? "drop: too many alerts" : least <= 0d ? "not proven: the difference can be chance" : "keep";
            return new TurnVerdict(group.Key, count, right, expected, least, perMonth, verdict);
        }).ToArray();
    }

    // The uncertainty of a percentage. Alerts of one week share the market's moves and most of the days in which they are judged, so each week counts as one observation.
    private static double ErrorOf(TurnOutcome[] outcomes, double percent) =>
        Math.Sqrt(outcomes.GroupBy(outcome => DayOf(outcome.At).DayNumber / 7).Sum(week => Math.Pow(week.Sum(outcome => (outcome.IsRight == true ? 100d : 0d) - percent), 2d))) / outcomes.Length;

    // The end of the candle at the same time of another day, or its last one when that day ended earlier. Null for a day without candles.
    private static DateTimeOffset? MomentOn(StudyDay day, DateTimeOffset at)
    {
        var time = TimeZoneInfo.ConvertTime(at, PriceTurns.NewYork).TimeOfDay;
        return (day.Quarters.FirstOrDefault(candle => TimeZoneInfo.ConvertTime(candle.End, PriceTurns.NewYork).TimeOfDay >= time) ?? day.Quarters.LastOrDefault())?.End;
    }

    // Follows one position candle by candle, as the desk does.
    private static IEnumerable<(PriceTurn Turn, int Day)> FindTurns(StudyStock item, IReadOnlyDictionary<DateOnly, StudyDay> funds, int opened, int end, DateOnly until, bool isLong, CancellationToken cancellationToken)
    {
        if (item.Stock[opened].Quarters.Count == 0) yield break;
        PositionStart start = new(item.Stock[opened].Quarters[0].Start, item.Stock[opened].Quarters[0].Open);
        var open = new List<PriceTurn>();
        for (var day = opened; day < end && DayOf(item.Stock[day].Day) <= until; day++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var today = item.Stock[day];
            if (today.Quarters.Count == 0) continue;
            var before = Before(item.Stock, day);
            var firstDay = day == opened ? [] : item.Stock[opened].Quarters;
            var fundToday = funds.GetValueOrDefault(DayOf(today.Day));
            var fundBefore = funds.GetValueOrDefault(DayOf(item.Stock[day - 1].Day));
            for (var count = 1; count <= today.Quarters.Count + 1; count++)
            {
                // After the last 15-minute candle the daily one is finished too.
                var isOver = count > today.Quarters.Count;
                PriceHistory stock = new(isOver ? [.. before, today.Day] : before, [.. firstDay, .. today.Quarters.Take(count)]);
                PriceHistory? fund = fundToday is null || fundBefore is null ? null : new([fundBefore.Day], fundToday.Quarters.Where(candle => candle.End <= stock.Quarters[^1].End).ToArray());
                var (ended, fresh) = PriceTurns.Update(open, isLong, start, stock, fund);
                open.RemoveAll(ended.Contains);
                open.AddRange(fresh);
                foreach (var turn in fresh) yield return (turn, day);
            }
        }
    }

    // Whether the stock lost or gained one normal move first, compared with its fund. Null when the moment cannot be judged.
    private static TurnOutcome? Judge(StudyStock item, IReadOnlyDictionary<DateOnly, StudyDay> funds, int day, DateTimeOffset at, bool isLong)
    {
        if (day + JudgeDays >= item.Stock.Count || PriceTurns.NormalMove(Before(item.Stock, day)) is not { } move || move <= 0m) return null;
        if (PricesAt(item.Stock[day], funds, at) is not { } start) return null;
        for (var next = day; next <= day + JudgeDays; next++)
        {
            if (!funds.TryGetValue(DayOf(item.Stock[next].Day), out var fundDay)) return null;
            var fundQuarters = fundDay.Quarters.ToDictionary(candle => candle.Start, candle => candle.Close);
            foreach (var candle in item.Stock[next].Quarters.Where(candle => candle.Start >= at))
            {
                if (!fundQuarters.TryGetValue(candle.Start, out var fund)) continue;
                var gain = (candle.Close / start.Stock - fund / start.Fund) * start.Stock * (isLong ? 1m : -1m);
                if (Math.Abs(gain) >= move) return new(item.Symbol, isLong, "", at, gain < 0m);
            }
        }

        return new(item.Symbol, isLong, "", at, null);
    }

    // The closes of the stock and its fund at a moment.
    private static (decimal Stock, decimal Fund)? PricesAt(StudyDay stock, IReadOnlyDictionary<DateOnly, StudyDay> funds, DateTimeOffset at) =>
        stock.Quarters.LastOrDefault(candle => candle.End <= at) is { Close: > 0m } own && funds.TryGetValue(DayOf(stock.Day), out var fund) && fund.Quarters.LastOrDefault(candle => candle.End <= at) is { Close: > 0m } other
            ? (own.Close, other.Close) : null;

    // The daily candles before a day, as many as the desk needs for a settled average.
    private static PriceCandle[] Before(IReadOnlyList<StudyDay> days, int day) => Enumerable.Range(Math.Max(0, day - SettleDays), Math.Min(day, SettleDays)).Select(index => days[index].Day).ToArray();

    private static int FirstIndex(IReadOnlyList<StudyDay> days, DateOnly from) => days.TakeWhile(day => DayOf(day.Day) < from).Count();

    // A moment that reached neither side counts as not right.
    private static double PercentRight(IEnumerable<TurnOutcome> outcomes) => outcomes.ToArray() is { Length: > 0 } all ? 100d * all.Count(outcome => outcome.IsRight == true) / all.Length : 0d;

    private static DateOnly DayOf(PriceCandle candle) => DayOf(candle.Start);

    private static DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, PriceTurns.NewYork).DateTime);

    private static DateOnly MonthOf(DateTimeOffset moment) => DayOf(moment) is var day ? new(day.Year, day.Month, 1) : default;
}
