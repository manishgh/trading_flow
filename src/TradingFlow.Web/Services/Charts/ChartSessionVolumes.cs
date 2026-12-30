using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Web.Services.Charts;

/// <summary>Calculates the VWAP line, volume profile and point of control that every chart shows. Display only.</summary>
internal static class ChartSessionVolumes
{
    // One result for each regular session with visible candles, oldest first.
    public static IReadOnlyList<ChartSessionVolume> Read(ChartBarProjector calendar, MergedChartSource source,
        IReadOnlyList<ChartCompletedBar> visible, DateTimeOffset cutoff, DateTimeOffset asOf) =>
        visible.Where(bar => bar.Segment == "regular").GroupBy(bar => bar.SessionDate)
            .Select(session => ReadSession(session.Key, calendar.Regular(session.Key), source, session, cutoff, asOf))
            .OfType<ChartSessionVolume>().ToArray();

    // Uses the minutes from the open up to the first one that is unknown; without a covered open or any volume there is no result.
    private static ChartSessionVolume? ReadSession(DateOnly date, ChartTimeRange? hours, MergedChartSource source,
        IEnumerable<ChartCompletedBar> candles, DateTimeOffset cutoff, DateTimeOffset asOf)
    {
        if (hours is null) return null;
        var minutes = ChartRegularSessionStudies.Read(hours, cutoff, asOf, source.Bars, source.Quiet, source.BasisBreaks, true);
        if (SessionVolumeProfile.Read(minutes.Bars) is not { } profile || minutes.Vwap![^1] is not { } latest) return null;
        var line = candles.Select(candle => (int)(candle.EndUtc - hours.StartUtc).TotalMinutes)
            .Where(minute => minute <= minutes.Vwap.Length && minutes.Vwap[minute - 1] is not null).ToArray();
        var through = hours.StartUtc.AddMinutes(minutes.Vwap.Length);
        return new(date, hours.StartUtc, through, through == hours.EndUtc, Round(latest), Round(profile.PointOfControl),
            Math.Round(profile.LowestPrice, 5), profile.RowSize, RoundUp(profile.Volumes), RoundUp(profile.BuyVolumes), profile.FirstValueRow, profile.LastValueRow,
            line, line.Select(minute => Round(minutes.Vwap[minute - 1]!.Value)).ToArray());
    }

    // Whole shares, rounded up so that a few shares spread over many rows do not become an empty profile.
    private static long[] RoundUp(IReadOnlyList<decimal> volumes) => volumes.Select(volume => (long)Math.Ceiling(volume)).ToArray();

    // Four decimals keep prices below one dollar exact enough and the response small.
    private static decimal Round(decimal price) => Math.Round(price, 4);
}
