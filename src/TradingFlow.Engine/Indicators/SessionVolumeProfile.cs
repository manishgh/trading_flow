using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>
/// The volume traded in each price row of one session, estimated from its one-minute candles, for display only.
/// Rows start at <paramref name="LowestPrice"/>, are <paramref name="RowSize"/> high and rise in price.
/// <paramref name="BuyVolumes"/> is the part of each row that counts as buying; the rest counts as selling.
/// The value area runs from row <paramref name="FirstValueRow"/> to <paramref name="LastValueRow"/> and holds 70% of the volume around the point of control.
/// </summary>
public sealed record SessionVolumeProfile(decimal LowestPrice, decimal RowSize, IReadOnlyList<decimal> Volumes,
    IReadOnlyList<decimal> BuyVolumes, decimal PointOfControl, int FirstValueRow, int LastValueRow)
{
    private const int TargetRows = 24;
    private const decimal ValueAreaShare = 0.7m;

    /// <summary>
    /// Spreads each candle's volume evenly between its low and high, because a candle does not say at which prices it traded.
    /// Returns null when nothing traded.
    /// </summary>
    public static SessionVolumeProfile? Read(IReadOnlyList<OhlcvBar> minutes)
    {
        var traded = minutes.Where(bar => bar.Volume > 0).ToArray();
        if (traded.Length == 0) return null;
        var low = traded.Min(bar => bar.Low);
        var high = traded.Max(bar => bar.High);
        var size = SizeRows(low, high);
        // Rows are centred on whole price steps, so that the point of control is a price that can trade.
        var lowest = (Math.Floor(low / size + 0.5m) - 0.5m) * size;
        var volumes = new decimal[(int)Math.Floor((high - lowest) / size) + 1];
        var buys = new decimal[volumes.Length];
        foreach (var bar in traded)
        {
            Spread(bar, bar.Volume, lowest, size, volumes);
            Spread(bar, bar.Volume * BuyShare(bar), lowest, size, buys);
        }
        var fullest = FindFullestRow(volumes, ((low + high) / 2 - lowest) / size - 0.5m);
        var (first, last) = FindValueArea(volumes, fullest);
        return new(lowest, size, volumes, buys, lowest + (fullest + 0.5m) * size, first, last);
    }

    // At most about 24 rows, never finer than the price step of the stock (a cent, or a hundredth of a cent below one dollar).
    private static decimal SizeRows(decimal low, decimal high)
    {
        var step = low < 1 ? 0.0001m : 0.01m;
        return Math.Max(step, Math.Ceiling((high - low) / TargetRows / step) * step);
    }

    // A candle does not name buyers and sellers: a rising minute counts as buying, a falling one as selling, an unchanged one as half each.
    private static decimal BuyShare(OhlcvBar bar) => bar.Close > bar.Open ? 1m : bar.Close < bar.Open ? 0m : 0.5m;

    // Adds the given volume of one candle to the rows it crossed, each by the share of the candle's height that lies in the row.
    private static void Spread(OhlcvBar bar, decimal volume, decimal lowest, decimal size, decimal[] volumes)
    {
        var first = (int)Math.Floor((bar.Low - lowest) / size);
        var last = (int)Math.Floor((bar.High - lowest) / size);
        if (first == last)
        {
            volumes[first] += volume;
            return;
        }
        for (var row = first; row <= last; row++)
        {
            var bottom = lowest + row * size;
            var height = Math.Min(bar.High, bottom + size) - Math.Max(bar.Low, bottom);
            volumes[row] += volume * height / (bar.High - bar.Low);
        }
    }

    // The row with the most volume, whose middle is the point of control; of equal rows the one nearest to the middle of the session's range.
    private static int FindFullestRow(decimal[] volumes, decimal middle)
    {
        var most = volumes.Max();
        return Enumerable.Range(0, volumes.Length).Where(row => volumes[row] == most).MinBy(row => Math.Abs(row - middle));
    }

    // Grows from the fullest row to whichever neighbour holds more volume until 70% of the session's volume is inside.
    private static (int First, int Last) FindValueArea(decimal[] volumes, int fullest)
    {
        var (first, last) = (fullest, fullest);
        var inside = volumes[fullest];
        var target = volumes.Sum() * ValueAreaShare;
        while (inside < target && (first > 0 || last < volumes.Length - 1))
        {
            var below = first > 0 ? volumes[first - 1] : -1;
            var above = last < volumes.Length - 1 ? volumes[last + 1] : -1;
            inside += Math.Max(below, above);
            if (above >= below) last++;
            else first--;
        }
        return (first, last);
    }
}
