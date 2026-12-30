using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;

namespace TradingFlow.CandleService;

/// <summary>One trading day: candles are collected from 04:00 New York time until trading after hours ends, four hours after the close: 20:00, or 17:00 on half days.</summary>
public sealed record TradingDay(DateOnly Day, DateTimeOffset Start, DateTimeOffset Close, DateTimeOffset End);

/// <summary>
/// Alpaca's exchange calendar for the days that are collected, read once a day, and the indicator tools that use the same calendar.
/// This is the service's only request to Alpaca's trading address; it reads dates and nothing else.
/// </summary>
public sealed class TradingDays(IMarketSessionScheduleProvider calendar, TimeProvider clock)
{
    /// <summary>How far back daily candles are read for live calculations; the same 560 days as TradingFlow's site.</summary>
    public const int DaysBack = 560;

    private const int DaysAhead = 10;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private volatile Loaded? loaded;

    /// <summary>The calendar as read on one day.</summary>
    private sealed record Loaded(DateOnly ReadOn, TradingDay[] Days, BarResampler Resampler, IndicatorEngine Indicators);

    /// <summary>Whether the calendar could be read yet.</summary>
    public bool IsLoaded => loaded is not null;

    /// <summary>Builds longer candles from minutes by the exchange's sessions.</summary>
    public BarResampler Resampler => Current.Resampler;

    /// <summary>TradingFlow's own indicator calculation.</summary>
    public IndicatorEngine Indicators => Current.Indicators;

    /// <summary>All loaded trading days, oldest first.</summary>
    public IReadOnlyList<TradingDay> All => Current.Days;

    private Loaded Current => loaded ?? throw new InvalidOperationException("The exchange calendar has not been read yet.");

    /// <summary>Reads the calendar when it was not read today. An older copy stays in use when the request fails.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var today = ExchangeDays.NewYorkDay(clock.GetUtcNow());
        if (loaded?.ReadOn == today) return;
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> days;
        try
        {
            days = await calendar.LoadMarketSessionSchedulesAsync(today.AddDays(-DaysBack), today.AddDays(DaysAhead), cancellationToken);
        }
        catch (Exception) when (loaded is not null && loaded.ReadOn.AddDays(DaysAhead) > today && !cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var profile = MarketEvidenceProfile.ProductionDefault.WithSessionSchedules(days);
        loaded = new(today, days.Values.Where(day => day.IsTradingDay).OrderBy(day => day.TradeDate)
            .Select(day => new TradingDay(day.TradeDate, At(day.TradeDate, new(4, 0)), At(day.TradeDate, day.RegularClose), At(day.TradeDate, day.RegularClose).AddHours(4))).ToArray(),
            new(profile), new(profile));
    }

    /// <summary>The newest trading day that has started.</summary>
    public TradingDay Latest(DateTimeOffset now) => All.Last(day => day.Start <= now);

    /// <summary>Whether a moment lies in the collected hours of a trading day.</summary>
    public bool IsCollected(DateTimeOffset start) => All.LastOrDefault(day => day.Start <= start) is { } day && start < day.End;

    /// <summary>The trading day before another one.</summary>
    public TradingDay Before(TradingDay day) => All.Last(other => other.Day < day.Day);

    /// <summary>The end of the newest minute that can be complete: now, rounded down, or the end of the last trading day.</summary>
    public DateTimeOffset NewestEnd(DateTimeOffset now)
    {
        var day = Latest(now);
        var minute = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        return minute < day.End ? minute : day.End;
    }

    /// <summary>A New York wall-clock time as UTC, with the clock change of that day.</summary>
    public static DateTimeOffset At(DateOnly day, TimeOnly time) => new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time), NewYork));
}
