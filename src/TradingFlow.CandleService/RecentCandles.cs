using TradingFlow.Domain.Market;

namespace TradingFlow.CandleService;

/// <summary>
/// The recent candles of the registered stocks in every length, as traded or adjusted. Five-minute, 15-minute and one-hour candles are
/// built from the minutes with TradingFlow's own resampler, and only when their whole period was read.
/// </summary>
public sealed class RecentCandles(MinuteStore store, TradingDays days, DailyPrices prices)
{
    /// <summary>The candle lengths that are offered.</summary>
    public static readonly string[] Timeframes = ["1m", "5m", "15m", "1h", "1d"];

    /// <summary>How many minutes a candle shorter than a day has.</summary>
    public static int MinutesOf(string timeframe) => timeframe switch { "1m" => 1, "5m" => 5, "15m" => 15, "1h" => 60, _ => throw new ArgumentOutOfRangeException(nameof(timeframe)) };

    /// <summary>A stock's finished daily candles, or null until they were read.</summary>
    public IReadOnlyList<Candle>? ReadDays(string symbol, bool adjusted) => prices.Find(symbol) is { } found ? adjusted ? found.Adjusted : found.Raw : null;

    /// <summary>A stock's minutes since a moment, or null while adjusted ones are asked for and the daily candles are not read yet.</summary>
    public IReadOnlyList<Candle>? ReadMinutes(string symbol, Coverage read, DateTimeOffset from, bool adjusted)
    {
        var minutes = store.Read(symbol, from, read.Until);
        return !adjusted ? minutes : prices.Find(symbol) is { } found ? minutes.Select(found.Adjust).ToArray() : null;
    }

    /// <summary>
    /// Builds longer candles from minutes. A minute without a candle inside the read period had no trades, so it does not make the longer
    /// one incomplete. A built candle was received with its last minute. It is a correction when one of its minutes is, and late when one of its minutes was. It has no average price.
    /// </summary>
    public IReadOnlyList<Candle> Build(IReadOnlyList<Candle> minutes, string timeframe, Coverage read)
    {
        if (timeframe == "1m") return minutes;
        var arrivals = new Dictionary<DateTimeOffset, string>();
        foreach (var minute in minutes.Where(minute => minute.Arrival != Arrival.Live))
        {
            var start = days.Resampler.GetBucketWindow(minute.Start, timeframe).StartUtc;
            if (minute.Arrival == Arrival.Correction || !arrivals.ContainsKey(start)) arrivals[start] = minute.Arrival == Arrival.Correction ? Arrival.Correction : Arrival.Refill;
        }

        return days.Resampler.ResampleAuthoritativeSparseHistory(ToBars(minutes, read, "raw"), timeframe, read.Until).Select(bar => new Candle(
            bar.Ticker, timeframe, bar.Timestamp, days.Resampler.GetBucketWindow(bar.Timestamp, timeframe).EndUtc, bar.KnownAtUtc!.Value,
            (double)bar.Open, (double)bar.High, (double)bar.Low, (double)bar.Close, (long)bar.Volume, null, null,
            arrivals.GetValueOrDefault(bar.Timestamp, Arrival.Live))).ToArray();
    }

    /// <summary>The form TradingFlow's calculations take.</summary>
    public static OhlcvBar[] ToBars(IReadOnlyList<Candle> candles, Coverage read, string adjustment) => candles.Select(candle => new OhlcvBar(
        candle.Symbol, candle.Start, candle.Timeframe, (decimal)candle.Open, (decimal)candle.High, (decimal)candle.Low, (decimal)candle.Close,
        candle.Volume, "sip", adjustment, candle.Received, read.Until)).ToArray();
}
