using TradingFlow.Engine.Indicators;

namespace TradingFlow.Engine.Strategies;

/// <summary>Reads New York session dates and the next trading session from an authoritative exchange calendar.</summary>
public static class ExchangeSessionCalendar
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // The New York trading date of a bar that starts at this instant.
    public static DateOnly SessionDate(DateTimeOffset barStart) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(barStart, NewYork).DateTime);

    /// <summary>
    /// The first trading day after <paramref name="session"/>. Every calendar date in between must be present, so a gap in the
    /// calendar is reported as missing evidence instead of being read as a month boundary. Looks at most 14 days ahead.
    /// </summary>
    public static DateOnly NextTradingSession(IReadOnlyDictionary<DateOnly, MarketSessionSchedule> calendar, DateOnly session)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        for (var date = session.AddDays(1); date <= session.AddDays(14); date = date.AddDays(1))
        {
            if (!calendar.TryGetValue(date, out var schedule))
                throw new InvalidDataException($"The exchange calendar has no entry for {date:yyyy-MM-dd}, so the session after {session:yyyy-MM-dd} is unknown.");
            if (schedule.IsTradingDay) return date;
        }
        throw new InvalidDataException($"The exchange calendar shows no trading session within 14 days after {session:yyyy-MM-dd}.");
    }

    /// <summary>
    /// The newest <paramref name="count"/> trading days whose daily bar was complete at this instant, oldest first. A calendar
    /// that does not cover every date in between is refused, so a missing session is never mistaken for a holiday.
    /// </summary>
    public static IReadOnlyList<DateOnly> ExpectedCompletedSessions(IReadOnlyDictionary<DateOnly, MarketSessionSchedule> calendar,
        DateTimeOffset asOfUtc, int count)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(asOfUtc, NewYork).DateTime);
        DateTimeOffset Receipt(DateOnly date)
        {
            var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, NewYork.GetUtcOffset(local)).ToUniversalTime().AddDays(1);
        }
        var dates = calendar.Where(pair => pair.Value.IsTradingDay && Receipt(pair.Key) <= asOfUtc)
            .Select(pair => pair.Key).Order().TakeLast(count).ToArray();
        if (dates.Length != count || Enumerable.Range(0, today.DayNumber - dates[0].DayNumber + 1)
            .Any(offset => !calendar.ContainsKey(dates[0].AddDays(offset))))
            throw new InvalidDataException("Authoritative benchmark calendar coverage is incomplete.");
        return dates;
    }
}
