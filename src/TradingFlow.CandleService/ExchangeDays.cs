using System.Collections;

namespace TradingFlow.CandleService;

/// <summary>The days the US exchanges were open and when they closed, from TradingFlow's stored exchange calendar.</summary>
public sealed class ExchangeDays(IReadOnlyDictionary<DateOnly, DateTimeOffset> closeByDay)
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private readonly DateOnly[] days = closeByDay.Keys.Order().ToArray();

    public DateOnly LastDay => days[^1];

    /// <summary>The real close, including half days; a day without trading is an error in the data that asks for it.</summary>
    public DateTimeOffset CloseOf(DateOnly day) => closeByDay.TryGetValue(day, out var close)
        ? close : throw new InvalidDataException($"The exchange was not open on {day:yyyy-MM-dd}.");

    /// <summary>The open days in a period, both ends included.</summary>
    public IEnumerable<DateOnly> Between(DateOnly from, DateOnly until) => days.Where(day => day >= from && day <= until);

    /// <summary>The same days with later ones added; days already known keep their close.</summary>
    public ExchangeDays Extend(IEnumerable<(DateOnly Day, DateTimeOffset Close)> later) =>
        new(closeByDay.Concat(later.Where(day => day.Day > LastDay).Select(day => KeyValuePair.Create(day.Day, day.Close))).ToDictionary());

    /// <summary>The New York calendar day a moment falls on.</summary>
    public static DateOnly NewYorkDay(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, NewYork).DateTime);
}

/// <summary>Which days of one year have at least one candle: one bit per day.</summary>
public sealed class YearDays
{
    private readonly BitArray bits;

    public YearDays() => bits = new(366);

    public YearDays(byte[] stored) => bits = new(stored) { Length = 366 };

    /// <summary>Marks a day.</summary>
    public void Add(DateOnly day) => bits[day.DayOfYear - 1] = true;

    /// <summary>Whether the day was marked.</summary>
    public bool Contains(DateOnly day) => bits[day.DayOfYear - 1];

    /// <summary>The form kept in the database.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[46];
        bits.CopyTo(bytes, 0);
        return bytes;
    }
}
