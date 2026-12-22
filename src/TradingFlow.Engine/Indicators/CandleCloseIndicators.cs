using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>One verified symbol/timeframe/profile stream. Windows and recursive seeds survive input batch boundaries.</summary>
public sealed class CandleCloseIndicators
{
    private const IndicatorFeatureFlags CloseWindowFlags =
        IndicatorFeatureFlags.Sma5 | IndicatorFeatureFlags.Sma10 | IndicatorFeatureFlags.Sma20 |
        IndicatorFeatureFlags.Sma50 | IndicatorFeatureFlags.Sma150 | IndicatorFeatureFlags.Sma200 |
        IndicatorFeatureFlags.Bollinger20;
    private const IndicatorFeatureFlags RangeFlags =
        IndicatorFeatureFlags.Atr14 | IndicatorFeatureFlags.Mtr14 |
        IndicatorFeatureFlags.MaxTr14 | IndicatorFeatureFlags.Adx14;

    private readonly MarketEvidenceProfile profile;
    private readonly MarketSourceBasis? sourceBasis;
    private readonly IndicatorFeatureFlags enabled;
    private readonly TimeZoneInfo? zone;
    private readonly CloseWindow? closes;
    private readonly PriceRangeIndicators? ranges;
    private readonly Ema? ema5, ema10, ema20, ema21, ema50, ema200;
    private readonly Ema? fast, slow, signal;
    private readonly Rsi? rsi14, rsi2;
    private IncrementalVolumeEvidenceState? volume;
    private readonly Queue<decimal>? priorVolumes;
    private decimal priorVolumeSum;
    private bool volumeChecked;
    private OhlcvBar? prior;
    private DateOnly? volumeDate;
    private decimal priceVolume, sessionVolume;
    private double obv;
    private string? dataFeed;
    private string? adjustmentPolicy;
    private bool mixedFeed;
    private bool mixedAdjustment;

    // Allocates only the accumulators required by enabledFeatures while preserving exact batch parity for every enabled output.
    public CandleCloseIndicators(
        MarketEvidenceProfile profile,
        MarketSourceBasis? sourceBasis = null,
        IndicatorFeatureFlags enabledFeatures = IndicatorFeatureFlags.All)
    {
        ArgumentNullException.ThrowIfNull(profile);
        this.profile = profile;
        this.sourceBasis = sourceBasis;
        enabled = enabledFeatures;
        dataFeed = sourceBasis?.DataFeed;
        adjustmentPolicy = sourceBasis?.AdjustmentPolicy;
        mixedFeed = sourceBasis?.HasMixedFeeds ?? false;
        mixedAdjustment = sourceBasis?.HasMixedAdjustments ?? false;
        if (Has(IndicatorFeatureFlags.Vwap))
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(profile.ExchangeTimeZone);
        }
        var closeCapacity = ResolveCloseWindowCapacity(enabledFeatures);
        if (closeCapacity > 0) closes = new CloseWindow(closeCapacity);
        if (Has(IndicatorFeatureFlags.AverageVolume50)) priorVolumes = new Queue<decimal>(51);
        if ((enabledFeatures & RangeFlags) != 0) ranges = new PriceRangeIndicators();
        if (Has(IndicatorFeatureFlags.Ema5)) ema5 = new Ema(5);
        if (Has(IndicatorFeatureFlags.Ema10)) ema10 = new Ema(10);
        if (Has(IndicatorFeatureFlags.Ema20)) ema20 = new Ema(20);
        if (Has(IndicatorFeatureFlags.Ema21)) ema21 = new Ema(21);
        if (Has(IndicatorFeatureFlags.Ema50)) ema50 = new Ema(50);
        if (Has(IndicatorFeatureFlags.Ema200)) ema200 = new Ema(200);
        if (Has(IndicatorFeatureFlags.Macd))
        {
            fast = new Ema(12);
            slow = new Ema(26);
            signal = new Ema(9);
        }
        if (Has(IndicatorFeatureFlags.Rsi14)) rsi14 = new Rsi(14);
        if (Has(IndicatorFeatureFlags.Rsi2)) rsi2 = new Rsi(2);
    }

    // Updates only enabled indicators when a completed candle is delivered. No prefix or source list is retained.
    public IndicatorSnapshot Append(OhlcvBar bar)
    {
        if (prior is not null && (bar.Timestamp <= prior.Timestamp ||
            !String.Equals(bar.Ticker, prior.Ticker, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(bar.Timeframe, prior.Timeframe, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A close calculator requires one ordered, single-version symbol/timeframe series.");

        if (!volumeChecked)
        {
            volumeChecked = true;
            var needVolume = IsDailyTimeframe(bar.Timeframe)
                ? Has(IndicatorFeatureFlags.DailyRvol)
                : Has(IndicatorFeatureFlags.FiveMinuteRvol);
            if (needVolume) volume = new IncrementalVolumeEvidenceState(profile, sourceBasis);
        }

        var evidence = volume?.Append(bar);
        var close = (double)bar.Close;
        closes?.Add(close);

        double? macd = null, macdSignal = null;
        if (fast is not null)
        {
            var fastValue = fast.Add(close);
            var slowValue = slow!.Add(close);
            macd = fastValue - slowValue;
            macdSignal = macd.HasValue ? signal!.Add(macd.Value) : null;
        }

        var needBollinger = Has(IndicatorFeatureFlags.Bollinger20);
        var needSma20 = Has(IndicatorFeatureFlags.Sma20);
        var middle = (needBollinger || needSma20) ? closes!.Average(20) : null;
        var width = needBollinger ? closes!.TwoDeviations(middle) : null;

        double? longRsi = null, shortRsi = null;
        if (prior is not null)
        {
            var change = close - (double)prior.Close;
            if (rsi14 is not null) longRsi = rsi14.Add(change);
            if (rsi2 is not null) shortRsi = rsi2.Add(change);
            if (Has(IndicatorFeatureFlags.Obv)) obv += Math.Sign(change) * (double)bar.Volume;
            ranges?.Add(bar, prior);
        }
        prior = bar;

        var averageVolume50 = AdvancePriorVolumeAverage(bar.Volume);
        var snapshot = new IndicatorSnapshot(
            bar.Ticker,
            bar.Timestamp,
            bar.Timeframe,
            bar.Close,
            bar.Volume,
            zone is not null ? UpdateVwap(bar) : null,
            D(longRsi),
            Has(IndicatorFeatureFlags.Atr14) ? D(ranges!.Atr) : null,
            ema20 is not null ? D(ema20.Add(close)) : null,
            ema50 is not null ? D(ema50.Add(close)) : null,
            ema200 is not null ? D(ema200.Add(close)) : null,
            needBollinger ? D(middle) : null,
            needBollinger ? D(middle + width) : null,
            needBollinger ? D(middle - width) : null,
            null,
            D(macd),
            D(macdSignal),
            D(macd - macdSignal),
            Sma5: Has(IndicatorFeatureFlags.Sma5) ? D(closes!.Average(5)) : null,
            Sma10: Has(IndicatorFeatureFlags.Sma10) ? D(closes!.Average(10)) : null,
            Sma20: needSma20 ? D(middle) : null,
            Sma50: Has(IndicatorFeatureFlags.Sma50) ? D(closes!.Average(50)) : null,
            Sma150: Has(IndicatorFeatureFlags.Sma150) ? D(closes!.Average(150)) : null,
            Sma200: Has(IndicatorFeatureFlags.Sma200) ? D(closes!.Average(200)) : null,
            Ema5: ema5 is not null ? D(ema5.Add(close)) : null,
            Ema10: ema10 is not null ? D(ema10.Add(close)) : null,
            Ema21: ema21 is not null ? D(ema21.Add(close)) : null,
            Adx: Has(IndicatorFeatureFlags.Adx14) ? D(ranges!.Adx) : null,
            Rsi2: D(shortRsi),
            Obv: Has(IndicatorFeatureFlags.Obv) ? D(obv) : null,
            Mtr14: Has(IndicatorFeatureFlags.Mtr14) ? ranges!.Median : null,
            MaxTr14: Has(IndicatorFeatureFlags.MaxTr14) ? ranges!.Maximum : null,
            AverageVolume50: averageVolume50);

        return evidence is not null ? evidence.ApplyTo(snapshot) : ApplyMetadataOnly(snapshot, bar);
    }

    // Returns the mean volume of the 50 bars before this one (null until 50 exist), then adds this bar's volume to the
    // window. Matches IndicatorEngine.ComputePriorAverageVolume50 exactly.
    private decimal? AdvancePriorVolumeAverage(decimal currentVolume)
    {
        if (priorVolumes is null)
        {
            return null;
        }

        decimal? average = priorVolumes.Count == 50 ? priorVolumeSum / 50m : null;
        priorVolumes.Enqueue(currentVolume);
        priorVolumeSum += currentVolume;
        if (priorVolumes.Count > 50)
        {
            priorVolumeSum -= priorVolumes.Dequeue();
        }

        return average;
    }

    // Check whether a specific feature flag is active on this indicator calculator instance.
    private bool Has(IndicatorFeatureFlags flag) => (enabled & flag) != 0;

    // Populate source-basis reliability metadata identically to IncrementalVolumeEvidenceState when RVOL tracking is disabled.
    private IndicatorSnapshot ApplyMetadataOnly(IndicatorSnapshot snapshot, OhlcvBar bar)
    {
        var feed = NormalizeSource(bar.DataFeed);
        var adjustment = NormalizeSource(bar.AdjustmentPolicy);
        mixedFeed |= dataFeed is not null && dataFeed != feed;
        mixedAdjustment |= adjustmentPolicy is not null && adjustmentPolicy != adjustment;
        dataFeed ??= feed;
        adjustmentPolicy ??= adjustment;
        return snapshot with
        {
            MarketEvidenceProfileVersion = profile.Version,
            RelativeVolumeMinimumSamples = profile.MinimumValidSamples,
            DataFeed = mixedFeed ? "mixed" : dataFeed,
            AdjustmentPolicy = mixedAdjustment ? "mixed" : adjustmentPolicy,
            MarketEvidenceReliability = ResolveReliability()
        };
    }

    // Match IncrementalVolumeEvidenceState's exact reliability classification without storing session volume buckets.
    private string ResolveReliability() => ResolveReliability(profile, dataFeed, adjustmentPolicy, mixedFeed, mixedAdjustment);

    // Produces a metadata-only IndicatorSnapshot (preserving propagated receipt watermarks) without running numeric indicator state.
    public static IndicatorSnapshot CreateMetadataSnapshot(
        OhlcvBar bar,
        MarketEvidenceProfile profile,
        MarketSourceBasis? sourceBasis,
        DateTimeOffset availableAtUtc)
    {
        ArgumentNullException.ThrowIfNull(bar);
        ArgumentNullException.ThrowIfNull(profile);
        var feed = sourceBasis?.DataFeed ?? NormalizeSource(bar.DataFeed);
        var adjustment = sourceBasis?.AdjustmentPolicy ?? NormalizeSource(bar.AdjustmentPolicy);
        var hasMixedFeed = sourceBasis?.HasMixedFeeds ?? false;
        var hasMixedAdjustment = sourceBasis?.HasMixedAdjustments ?? false;
        var completed = bar.Timestamp.Add(Market.TimeframeParser.Parse(bar.Timeframe));
        return new IndicatorSnapshot(
            bar.Ticker,
            bar.Timestamp,
            bar.Timeframe,
            bar.Close,
            bar.Volume,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            MarketEvidenceProfileVersion: profile.Version,
            RelativeVolumeMinimumSamples: profile.MinimumValidSamples,
            DataFeed: hasMixedFeed ? "mixed" : feed,
            AdjustmentPolicy: hasMixedAdjustment ? "mixed" : adjustment,
            MarketEvidenceReliability: ResolveReliability(profile, feed, adjustment, hasMixedFeed, hasMixedAdjustment),
            AvailableAtUtc: availableAtUtc > completed ? availableAtUtc : null);
    }

    // Classifies source-basis reliability identically to IncrementalVolumeEvidenceState from normalized feed and adjustment labels.
    private static string ResolveReliability(
        MarketEvidenceProfile profile,
        string? feed,
        string? adjustment,
        bool hasMixedFeed,
        bool hasMixedAdjustment)
    {
        if (hasMixedFeed) return "mixed_feed";
        if (feed == "unspecified") return "feed_unspecified";
        if (!String.Equals(feed, profile.OperationalRules.RequiredDataFeed, StringComparison.OrdinalIgnoreCase))
            return "unexpected_feed";
        if (hasMixedAdjustment) return "mixed_adjustment_policy";
        if (adjustment == "unspecified") return "adjustment_policy_unspecified";
        return String.Equals(adjustment, profile.OperationalRules.RequiredAdjustmentPolicy, StringComparison.OrdinalIgnoreCase)
            ? "verified_same_feed" : "unexpected_adjustment_policy";
    }

    // Normalize optional feed/adjustment labels to match IncrementalVolumeEvidenceState.
    private static string NormalizeSource(string? value) =>
        String.IsNullOrWhiteSpace(value) ? "unspecified" : value.Trim().ToLowerInvariant();

    // Distinguish daily/higher bars from intraday bars when selecting DailyRvol vs FiveMinuteRvol.
    private static bool IsDailyTimeframe(string timeframe) =>
        timeframe.EndsWith("d", StringComparison.OrdinalIgnoreCase) ||
        timeframe.EndsWith("w", StringComparison.OrdinalIgnoreCase) ||
        timeframe.EndsWith("mo", StringComparison.OrdinalIgnoreCase);

    // Allocate the smallest close ring buffer required by the enabled SMA/Bollinger features.
    private static int ResolveCloseWindowCapacity(IndicatorFeatureFlags flags)
    {
        if ((flags & CloseWindowFlags) == 0) return 0;
        if ((flags & IndicatorFeatureFlags.Sma200) != 0) return 200;
        if ((flags & IndicatorFeatureFlags.Sma150) != 0) return 150;
        if ((flags & IndicatorFeatureFlags.Sma50) != 0) return 50;
        if ((flags & (IndicatorFeatureFlags.Sma20 | IndicatorFeatureFlags.Bollinger20)) != 0) return 20;
        if ((flags & IndicatorFeatureFlags.Sma10) != 0) return 10;
        return 5;
    }

    // Session VWAP resets on the same exchange date as the reference series.
    private decimal? UpdateVwap(OhlcvBar bar)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, zone!).DateTime);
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

    private sealed class CloseWindow(int capacity)
    {
        private readonly double[] values = new double[capacity];
        private int next, count;
        // All configured simple averages and the Bollinger bands share the longest enabled window.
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
