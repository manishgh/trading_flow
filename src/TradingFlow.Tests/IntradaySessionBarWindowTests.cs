using TradingFlow.Backtesting;
using TradingFlow.Data.Candles;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Tests;

public sealed class IntradaySessionBarWindowTests
{
    // Increasing history changes logical session count, never the number of retained candle sessions.
    [Theory]
    [InlineData(8)]
    [InlineData(80)]
    public void SessionReads_PreserveRegularBarsAndBoundTheDeclaredLookback(int sessionCount)
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        var expected = new Dictionary<DateOnly, OhlcvBar[]>();
        var date = new DateOnly(2026, 1, 2);
        for (var index = 0; index < sessionCount; index++, date = date.AddDays(1))
        {
            var session = MarketSessionSchedule.RegularDay(date);
            schedules.Add(date, session);
            var open = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(session.RegularOpen), zone), TimeSpan.Zero);
            var rows = Enumerable.Range(0, 78).Select(slot => new OhlcvBar("AMD", open.AddMinutes(slot * 5), "5m",
                10m, 12m, 9m, 11m, 100m, "sip", "raw", open.AddMinutes((slot + 1) * 5))).ToArray();
            expected.Add(date, rows);
            foreach (var bar in rows) fixture.Store.Add(bar, default);
            fixture.Store.Add(rows[0] with { Timestamp = open.AddMinutes(-5) }, default);
            fixture.Store.Add(rows[^1] with { Timestamp = open.AddMinutes(390) }, default);
        }
        var view = new IntradaySessionBarWindow(fixture.Store.OpenSeries("AMD", "5m", default), schedules, zone, 3);
        Assert.Equal(sessionCount, view.Count);
        foreach (var day in view.Keys) Assert.Equal(expected[day], view[day]);
        Assert.Equal(3 * 78, view.PeakRetainedBars);
        foreach (var day in view.Keys.Reverse()) Assert.Equal(expected[day], view[day]);
        Assert.Equal(3 * 78, view.PeakRetainedBars);
    }
}
