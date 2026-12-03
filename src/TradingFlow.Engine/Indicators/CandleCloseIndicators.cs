using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>One verified symbol/timeframe/profile stream. Windows and recursive seeds survive input batch boundaries.</summary>
public sealed class CandleCloseIndicators(MarketEvidenceProfile profile, MarketSourceBasis? sourceBasis = null)
{
    private readonly IncrementalVolumeEvidenceState volume = new(profile, sourceBasis);
    private readonly TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(profile.ExchangeTimeZone);
    private readonly CloseWindow closes = new();
    private readonly PriceRangeIndicators ranges = new();
    private readonly Ema ema5 = new(5), ema10 = new(10), ema20 = new(20), ema21 = new(21), ema50 = new(50), ema200 = new(200);
    private readonly Ema fast = new(12), slow = new(26), signal = new(9);
    private readonly Rsi rsi14 = new(14), rsi2 = new(2);
    private OhlcvBar? prior;
    private DateOnly? volumeDate;
    private decimal priceVolume, sessionVolume;
    private double obv;

    // Updates the canonical bundle only when its completed candle is delivered. No prefix or source list is retained.
    public IndicatorSnapshot Append(OhlcvBar bar)
    {
        if (prior is not null && (bar.Timestamp <= prior.Timestamp ||
            !String.Equals(bar.Ticker, prior.Ticker, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(bar.Timeframe, prior.Timeframe, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A close calculator requires one ordered, single-version symbol/timeframe series.");
        var evidence = volume.Append(bar);
        var close = (double)bar.Close;
        closes.Add(close);
        var fastValue = fast.Add(close);
        var slowValue = slow.Add(close);
        var macd = fastValue - slowValue;
        var macdSignal = macd.HasValue ? signal.Add(macd.Value) : null;
        var middle = closes.Average(20);
        var width = closes.TwoDeviations(middle);
        double? longRsi = null, shortRsi = null;
        if (prior is not null)
        {
            var change = close - (double)prior.Close;
            longRsi = rsi14.Add(change);
            shortRsi = rsi2.Add(change);
            obv += Math.Sign(change) * (double)bar.Volume;
            ranges.Add(bar, prior);
        }
        prior = bar;
        var snapshot = new IndicatorSnapshot(bar.Ticker, bar.Timestamp, bar.Timeframe, bar.Close, bar.Volume,
            UpdateVwap(bar), D(longRsi), D(ranges.Atr), D(ema20.Add(close)), D(ema50.Add(close)), D(ema200.Add(close)),
            D(middle), D(middle + width), D(middle - width), null, D(macd), D(macdSignal), D(macd - macdSignal),
            Sma5: D(closes.Average(5)), Sma10: D(closes.Average(10)), Sma20: D(middle), Sma50: D(closes.Average(50)),
            Sma150: D(closes.Average(150)), Sma200: D(closes.Average(200)), Ema5: D(ema5.Add(close)), Ema10: D(ema10.Add(close)),
            Ema21: D(ema21.Add(close)), Adx: D(ranges.Adx), Rsi2: D(shortRsi), Obv: D(obv), Mtr14: ranges.Median, MaxTr14: ranges.Maximum);
        return evidence.ApplyTo(snapshot);
    }

    // Session VWAP resets on the same exchange date as the reference series.
    private decimal? UpdateVwap(OhlcvBar bar)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, zone).DateTime);
        if (date != volumeDate) { volumeDate = date; priceVolume = 0; sessionVolume = 0; }
        priceVolume += ((bar.High + bar.Low + bar.Close) / 3m) * bar.Volume;
        sessionVolume += bar.Volume;
        return sessionVolume > 0 ? priceVolume / sessionVolume : null;
    }

    // Decimal conversion matches IndicatorEngine after each library double result is complete.
    private static decimal? D(double? value) => value.HasValue && double.IsFinite(value.Value) ? Convert.ToDecimal(value.Value) : null;

    private sealed class Ema(int period)
    {
        private readonly double factor = 2d / (period + 1);
        private int count;
        private double value;
        // Seed once with the chronological simple average, then continue the pinned library recurrence.
        public double? Add(double close)
        {
            if (count == period) return value = value + factor * (close - value);
            value += close;
            if (++count < period) return null;
            return value /= period;
        }
    }

    private sealed class Rsi(int period)
    {
        private int count;
        private double gains, losses;
        // Wilder smoothing starts after exactly period close-to-close observations.
        public double? Add(double change)
        {
            var gain = Math.Max(0, change);
            var loss = Math.Max(0, -change);
            if (count < period)
            {
                gains += gain; losses += loss;
                if (++count < period) return null;
                gains /= period; losses /= period;
            }
            else
            {
                gains = (gains * (period - 1) + gain) / period;
                losses = (losses * (period - 1) + loss) / period;
            }
            return losses > 0 ? 100 - 100 / (1 + gains / losses) : 100;
        }
    }

    private sealed class CloseWindow
    {
        private readonly double[] values = new double[200];
        private int next, count;
        // All configured simple averages and the Bollinger bands share the longest window.
        public void Add(double close)
        {
            values[next] = close;
            next = (next + 1) % values.Length;
            count = Math.Min(count + 1, values.Length);
        }

        // Sum oldest first to reproduce the pinned batch library's floating-point rounding.
        public double? Average(int period)
        {
            if (count < period) return null;
            double sum = 0;
            for (var i = period; i > 0; i--) sum += values[(next + values.Length - i) % values.Length];
            return sum / period;
        }

        // Population deviation for the completed 20-bar window.
        public double? TwoDeviations(double? mean)
        {
            if (!mean.HasValue) return null;
            double sum = 0;
            for (var i = 20; i > 0; i--)
            {
                var difference = values[(next + values.Length - i) % values.Length] - mean.Value;
                sum += difference * difference;
            }
            return 2 * Math.Sqrt(sum / 20);
        }
    }
}
