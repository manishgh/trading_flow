using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services.Charts;

namespace TradingFlow.Tests;

/// <summary>Checks the VWAP, volume profile and point of control that every chart shows, with values worked out by hand.</summary>
public sealed class SessionVolumeTests
{
    private static readonly DateOnly First = new(2026, 11, 25);
    private static readonly DateOnly Second = new(2026, 11, 27);
    private static readonly ChartBarProjector Calendar = new(new Dictionary<DateOnly, MarketSessionSchedule>
    {
        [First] = MarketSessionSchedule.RegularDay(First),
        [Second] = new(Second, true, new TimeOnly(9, 30), new TimeOnly(13, 0))
    });

    // A candle's volume is shared by the height it covers in each row; a candle at one price fills one row.
    [Fact]
    public void Profile_SpreadsEachCandleEvenlyBetweenItsLowAndHigh()
    {
        var profile = SessionVolumeProfile.Read([Minute(First, 0, 100m, 100.24m, 240), Minute(First, 1, 100.10m, 100.10m, 50)])!;

        Assert.Equal((99.995m, 0.01m, 25), (profile.LowestPrice, profile.RowSize, profile.Volumes.Count));
        Assert.Equal(5m, profile.Volumes[0]);
        Assert.Equal(10m, profile.Volumes[1]);
        Assert.Equal(60m, profile.Volumes[10]);
        Assert.Equal(5m, profile.Volumes[24]);
        Assert.Equal(290m, profile.Volumes.Sum());
        Assert.Equal(100.10m, profile.PointOfControl);
    }

    // Rising minutes count as buying, falling ones as selling and unchanged ones as half each; the row total stays the same.
    [Fact]
    public void Profile_SplitsEachRowIntoBuyingAndSelling()
    {
        var profile = SessionVolumeProfile.Read([
            Minute(First, 0, 100m, 100.24m, 240),
            Minute(First, 1, 100m, 100.24m, 48) with { Open = 100.24m, Close = 100m },
            Minute(First, 2, 100.10m, 100.10m, 50)])!;

        Assert.Equal((12m, 10m), (profile.Volumes[1], profile.BuyVolumes[1]));
        Assert.Equal((62m, 35m), (profile.Volumes[10], profile.BuyVolumes[10]));
        Assert.Equal((338m, 265m), (profile.Volumes.Sum(), profile.BuyVolumes.Sum()));
    }

    // A wide range gets taller rows, a share below one dollar gets finer ones, and no volume gives no profile.
    [Fact]
    public void Profile_ChoosesRowsFromTheRange()
    {
        var wide = SessionVolumeProfile.Read([Minute(First, 0, 100m, 124m, 2_400)])!;
        Assert.Equal((1m, 25), (wide.RowSize, wide.Volumes.Count));
        Assert.Equal(2_400m, wide.Volumes.Sum());
        Assert.Equal(0.0001m, SessionVolumeProfile.Read([Minute(First, 0, 0.5m, 0.5m, 10)])!.RowSize);
        Assert.Null(SessionVolumeProfile.Read([Minute(First, 0, 100m, 101m, 0)]));
        Assert.Null(SessionVolumeProfile.Read([]));
    }

    // Of two equally full rows the one nearer to the middle of the range is the point of control.
    [Fact]
    public void Profile_PrefersTheMiddleWhenRowsAreEquallyFull()
    {
        var profile = SessionVolumeProfile.Read(
            [Minute(First, 0, 100m, 100m, 90), Minute(First, 1, 100.10m, 100.10m, 90), Minute(First, 2, 100.24m, 100.24m, 10)])!;
        Assert.Equal(100.10m, profile.PointOfControl);
    }

    // The value area grows from the fullest row towards the fuller neighbour: 100 + 50 of 190 shares pass 70%.
    [Fact]
    public void Profile_FindsTheRowsWithMostOfTheVolume()
    {
        decimal[] volumes = [10, 20, 100, 50, 10];
        var profile = SessionVolumeProfile.Read(volumes.Select((volume, row) => Minute(First, row, 100m + row / 100m, 100m + row / 100m, volume)).ToArray())!;
        Assert.Equal((100.02m, 2, 3), (profile.PointOfControl, profile.FirstValueRow, profile.LastValueRow));
        var single = SessionVolumeProfile.Read([Minute(First, 0, 100m, 100m, 10)])!;
        Assert.Equal((0, 0), (single.FirstValueRow, single.LastValueRow));
    }

    // Each session starts again at 9:30, ignores candles outside regular hours and knows its own half-day close.
    [Fact]
    public void Sessions_StartAgainAtTheOpenAndCountRegularHoursOnly()
    {
        var bars = Enumerable.Range(0, 390).Select(offset => Minute(First, offset, 100m, 100m, 10))
            .Concat(Enumerable.Range(0, 210).Select(offset => Minute(Second, offset, 200m, 200m, 10)))
            .Append(Minute(First, -1, 900m, 900m, 1_000_000)).Append(Minute(Second, 210, 900m, 900m, 1_000_000)).ToArray();

        var sessions = Read(bars, "15m", extended: true, Second, minutes: 240);

        Assert.Equal([(First, 100m, true), (Second, 200m, true)], sessions.Select(item => (item.SessionDate, item.Vwap, item.IsComplete)));
        Assert.Equal([3_900L, 2_100L], sessions.Select(item => item.RowVolumes.Sum()));
        Assert.Equal(26, sessions[0].VwapMinutes.Count);
        Assert.Equal((15, 390, 210), (sessions[0].VwapMinutes[0], sessions[0].VwapMinutes[^1], sessions[1].VwapMinutes[^1]));
    }

    // The line holds the running value at each candle's close: (100*10 + 103*20) / 30 = 102 after the second minute.
    [Fact]
    public void Vwap_IsTheRunningAverageAtEachCandleClose()
    {
        var session = Assert.Single(Read([Minute(First, 0, 100m, 100m, 10), Minute(First, 1, 103m, 103m, 20)], "1m", false, First, 2));

        Assert.Equal([1, 2], session.VwapMinutes);
        Assert.Equal([100m, 102m], session.VwapPrices);
        Assert.Equal((102m, false, session.OpenUtc.AddMinutes(2)), (session.Vwap, session.IsComplete, session.ThroughUtc));
    }

    // Nothing after an unknown minute is counted, and without the first minute there is no value to show.
    [Fact]
    public void Sessions_StopAtTheFirstUnknownMinute()
    {
        var session = Assert.Single(Read([Minute(First, 0, 100m, 100m, 10), Minute(First, 2, 500m, 500m, 90)], "1m", false, First, 3));
        Assert.Equal((100m, 10L, session.OpenUtc.AddMinutes(1)), (session.Vwap, session.RowVolumes.Sum(), session.ThroughUtc));
        Assert.Equal([1], session.VwapMinutes);

        Assert.Empty(Read([Minute(First, 1, 100m, 100m, 10)], "1m", false, First, 3));
    }

    // A proved minute without trades changes nothing, a price-basis break ends the session's values, and a few shares still give a profile.
    [Fact]
    public void Sessions_PassQuietMinutesAndStopAtAPriceBreak()
    {
        OhlcvBar[] bars = [Minute(First, 0, 10m, 10.48m, 6), Minute(First, 2, 10m, 10.48m, 6), Minute(First, 3, 5m, 5m, 900)];
        var open = bars[0].Timestamp;
        var session = Assert.Single(Read(bars, "1m", false, First, 4, quiet: open.AddMinutes(1), priceBreak: open.AddMinutes(3)));

        Assert.Equal((10.24m, open.AddMinutes(3)), (session.PointOfControl, session.ThroughUtc));
        Assert.All(session.RowVolumes, volume => Assert.InRange(volume, 1, 1));
        Assert.Equal(session.VwapPrices[0], session.VwapPrices[^1]);
    }

    // Projects candles like a chart page that ends the given minutes after the open of the day, then reads their sessions.
    private static IReadOnlyList<ChartSessionVolume> Read(OhlcvBar[] bars, string interval, bool extended, DateOnly day, int minutes,
        DateTimeOffset? quiet = null, DateTimeOffset? priceBreak = null)
    {
        var source = bars.ToDictionary(bar => bar.Timestamp, bar => new ChartSourceBar(bar, "fixture", null, bar.Timestamp.AddMinutes(1)));
        var merged = new MergedChartSource(source, quiet is { } still ? new Dictionary<DateTimeOffset, DateTimeOffset> { [still] = still.AddMinutes(1) } : [],
            priceBreak is { } point ? [point] : new HashSet<DateTimeOffset>());
        var end = Calendar.Regular(day)!.StartUtc.AddMinutes(minutes);
        var visible = Calendar.Intraday(source, merged.Quiet, merged.BasisBreaks, interval, extended, end, end);
        return ChartSessionVolumes.Read(Calendar, merged, visible, end, end);
    }

    // One minute candle, the given minutes after 9:30 New York.
    private static OhlcvBar Minute(DateOnly day, int offset, decimal low, decimal high, decimal volume)
    {
        var start = ChartBarProjector.At(day, new TimeOnly(9, 30)).AddMinutes(offset);
        return new("TEST", start, "1m", low, high, low, high, volume, KnownAtUtc: start.AddMinutes(1), DataFeed: "sip", AdjustmentPolicy: "all");
    }
}
