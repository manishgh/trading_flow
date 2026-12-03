using TradingFlow.Domain.Market;

internal sealed record SwingFixture(OhlcvBar[] Daily, IndicatorSnapshot[] Snapshots, OhlcvBar[] Fine,
    CatalystEvent[] News, Dictionary<DateOnly, MarketSessionSchedule> Calendar);

// Explicit synthetic indicator inputs adapted from the published positive/negative rule fixtures.
// They are NOT represented as indicators calculated from these raw candles.
internal static class SwingFixtures
{
    internal static readonly string[] StrategyFiles = ["bollinger-squeeze-breakout.bt-v1.yaml", "ema21-trend-pullback.bt-v1.yaml",
        "ema21-trend-pullback-mtr14.bt-v1.yaml", "rubber-band-reclaim.bt-v1.yaml", "news-orb-swing.bt-v1.yaml",
        "bollinger-squeeze-breakdown.bt-v1.yaml", "news-orb-breakdown.bt-v1.yaml", "ema21-rejection-short.bt-v1.yaml",
        "ema21-rejection-short-mtr14.bt-v1.yaml", "parabolic-exhaustion-short.bt-v1.yaml"];
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    internal static DateTimeOffset Utc(DateOnly day, TimeOnly time) => new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time), Zone));
    internal static DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, Zone).DateTime);

    internal static SwingFixture Create(string file, bool negative = false)
    {
        var days = new List<DateOnly>();
        for (var day = new DateOnly(2026, 1, 5); days.Count < 90; day = day.AddDays(1))
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days.Add(day);
        var shortSide = file.Contains("short", StringComparison.Ordinal) || file.Contains("breakdown", StringComparison.Ordinal);
        var bars = days.Select(day => Bar(day, 105, 109, 104, 107, 1_000_000)).ToArray();
        var snaps = bars.Select((bar, i) => Snapshot(bar, shortSide ? (i < 70 ? 155 : 150) : (i < 70 ? 95 : 100),
            shortSide ? 140 : 105)).ToArray();
        var fine = new List<OhlcvBar>(); var news = new List<CatalystEvent>();
        var calendar = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var day = days[0].AddDays(-200); day <= days[^1].AddDays(12); day = day.AddDays(1))
            calendar[day] = new(day, day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday), new(9, 30), new(16, 0));
        if (file.StartsWith("ema21-trend", StringComparison.Ordinal))
        {
            bars[^2] = Bar(days[^2], 106.5m, 107, 105.4m, 105.8m, 600_000);
            snaps[^2] = snaps[^2] with { RelativeVolume = .6m };
            bars[^1] = Bar(days[^1], 106, 109, 105.5m, negative ? 106.5m : 108.5m, 1_000_000);
        }
        else if (file.StartsWith("rubber", StringComparison.Ordinal))
        {
            bars[^2] = Bar(days[^2], 104, 105, 100.5m, 101, 1_000_000);
            snaps[^2] = snaps[^2] with { BollingerLower = 103, Rsi2 = negative ? 25 : 5 };
            bars[^1] = Bar(days[^1], 102.5m, 107, 102, 106, 1_000_000);
        }
        else if (file.StartsWith("ema21-rejection", StringComparison.Ordinal))
        {
            for (var i = 0; i < bars.Length; i++) bars[i] = Bar(days[i], 136, 139, 133, 136, 1_000_000);
            bars[^2] = Bar(days[^2], 139.3m, 140.2m, 138.7m, 139.7m, 600_000);
            snaps[^2] = snaps[^2] with { RelativeVolume = negative ? 1.1m : .6m };
            bars[^1] = Bar(days[^1], 139.7m, 140, 137, 137.2m, 1_200_000);
        }
        else if (file.StartsWith("parabolic", StringComparison.Ordinal))
        {
            for (var i = 0; i < bars.Length; i++) { bars[i] = Bar(days[i], 100, 102, 98, 100, 1_000_000); snaps[i] = snaps[i] with { Ema21 = 100, Ema20 = 100 }; }
            bars[^2] = Bar(days[^2], negative ? 118 : 109.5m, 120, 108, negative ? 110 : 109, 2_000_000);
            bars[^1] = Bar(days[^1], 108.2m, 108.4m, 106.7m, 107, 1_500_000);
        }
        else if (file.StartsWith("bollinger", StringComparison.Ordinal))
        {
            for (var i = 0; i < bars.Length; i++)
            {
                bars[i] = Bar(days[i], 100, 103, 97, 100, 1_000_000);
                var width = 20m - i / 5m;
                snaps[i] = snaps[i] with { BollingerMiddle = 100, BollingerUpper = 100 + width / 2, BollingerLower = 100 - width / 2 };
            }
            bars[^1] = shortSide ? Bar(days[^1], 98, 98, 95, negative ? 97.5m : 95.1m, 2_500_000)
                : Bar(days[^1], 102, 107, 102, negative ? 103 : 106.9m, 2_500_000);
        }
        else if (file.StartsWith("news-orb", StringComparison.Ordinal))
        {
            for (var i = 0; i < bars.Length; i++) bars[i] = Bar(days[i], 100, 102, 98, 100, 1_000_000);
            bars[^1] = shortSide ? Bar(days[^1], 95, 95.5m, 91, 91.5m, 3_000_000) : Bar(days[^1], 102, 108, 101.5m, 107, 3_000_000);
            foreach (var day in days)
            {
                var signal = day == days[^1];
                for (var slot = 0; slot < 6; slot++)
                {
                    var at = Utc(day, new(9, 30)).AddMinutes(slot * 5);
                    fine.Add(!signal ? new("SYNTH", at, "5m", 100, 102, 99, 101, 20_000, "sip", "raw") : shortSide
                        ? new("SYNTH", at, "5m", 95 - slot * .4m, 95.2m - slot * .4m, 94.7m - slot * .4m, 94.8m - slot * .4m, 50_000, "sip", "raw")
                        : new("SYNTH", at, "5m", 102, 105, 101.5m, 104, 50_000, "sip", "raw"));
                }
                if (signal) fine.Add(shortSide ? new("SYNTH", Utc(day, new(15, 0)), "5m", 92, 92.2m, 91, 91.5m, 200_000, "sip", "raw")
                    : new("SYNTH", Utc(day, new(15, 0)), "5m", 104, 107, 103.5m, 106.5m, 200_000, "sip", "raw"));
            }
            if (!negative) news.Add(Story(days[^1], shortSide));
        }
        for (var i = 0; i < bars.Length; i++) snaps[i] = snaps[i] with { Timestamp = bars[i].Timestamp, CurrentPrice = bars[i].Close, CurrentVolume = bars[i].Volume };
        return new(bars, snaps, fine.ToArray(), news.ToArray(), calendar);
    }

    internal static CatalystEvent Story(DateOnly day, bool negative) => new("SYNTH", Utc(day, new(8, 30)),
        negative ? CatalystType.AnalystDowngrade : CatalystType.EarningsRelease,
        negative ? "SYNTH analyst downgrades to Sell and cuts guidance" : "SYNTH beats earnings and raises guidance", negative ? -.6m : .7m,
        Provider: "synthetic_fixture", ExternalId: negative ? "negative-earnings" : "positive-earnings", ReceivedAt: Utc(day, new(8, 31)),
        UpdatedAt: Utc(day, new(8, 30)), DecisionAvailableAt: Utc(day, new(8, 31)), ClassificationVersion: "synthetic-fixture-v1",
        AvailabilityEvidence: "synthetic_fixture_clock", DecisionAvailabilityEvidence: "synthetic_fixture_clock");
    private static OhlcvBar Bar(DateOnly day, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
        new("SYNTH", Utc(day, TimeOnly.MinValue), "1d", open, high, low, close, volume, "sip", "raw");
    private static IndicatorSnapshot Snapshot(OhlcvBar bar, decimal sma, decimal ema) => new(bar.Ticker, bar.Timestamp, bar.Timeframe,
        bar.Close, bar.Volume, Vwap: 100, Rsi: 50, Atr: 2, Ema20: ema, Ema50: sma, Ema200: 100,
        BollingerMiddle: 108, BollingerUpper: 113, BollingerLower: 103, RelativeVolume: 2.5m,
        MacdLine: 0, MacdSignal: 0, MacdHistogram: 0, Sma50: sma, Rsi2: 50, Ema21: ema, Mtr14: 1.5m,
        DataFeed: "sip", AdjustmentPolicy: "raw", MarketEvidenceReliability: "verified_same_feed",
        RelativeVolumeSampleCount: 20);
}
