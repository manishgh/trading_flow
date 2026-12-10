using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Tests;

public sealed class CandleCloseFanoutTests
{
    // Metadata streams retain exact source instants and same-instant barriers, including repeated propagated receipt times.
    [Fact]
    public async Task MetadataClock_MergesSelectedStreamsOnceAndDisposesReaders()
    {
        var origin = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var reads = new HashSet<string>();
        var disposed = 0;
        var observed = new List<int>();
        await CandleCloseFanout.RunAvailabilityClocksAsync([new("B", "5m", Instants("B", [5, 15])),
            new("A", "5m", Instants("A", [10, 10, 20]))],
            (at, _) => { observed.Add((int)(at - origin).TotalMinutes); return ValueTask.CompletedTask; }, null, default);
        Assert.Equal([5, 10, 15, 20], observed);
        Assert.Equal(2, disposed);

        // Stand in for an owned timestamp cursor that must be opened only once and disposed by the availability merge.
        IEnumerable<DateTimeOffset> Instants(string identity, int[] offsets)
        {
            Assert.True(reads.Add(identity));
            try { foreach (var offset in offsets) yield return origin.AddMinutes(offset); }
            finally { disposed++; }
        }
    }

    // Golden values use the existing pinned library across seeds, session resets, identical prices and batch boundaries.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCompletedSnapshotEqualsBatchReference(bool flatStart)
    {
        var profile = new MarketEvidenceProfile("fixture", 4, 2, "America/New_York");
        var bars = Enumerable.Range(0, 640).Select(i =>
        {
            var price = flatStart && i < 40 ? 100m : 100m + ((i * 7919) % 97) * 0.01731m;
            var spread = flatStart && i < 40 ? 0m : 0.19m + (i % 7) * 0.02m;
            return new OhlcvBar("AAA", DateTimeOffset.Parse("2026-01-05T14:30:00Z").AddDays(i / 78)
                .AddMinutes(5 * (i % 78)), "5m", price, price + spread, price - spread, price, 100 + i, "sip", "raw");
        }).ToArray();
        var expected = new IndicatorEngine(profile).Compute(bars);
        var incremental = new CandleCloseIndicators(profile);
        int index = 0;
        foreach (var batch in bars.Chunk(31))
            foreach (var bar in batch)
                Assert.Equal(expected[index++], incremental.Append(bar));
    }

    // Multiple subscribers share the same projection object and see all symbols before a portfolio clock advances.
    [Fact]
    public async Task MergesSingleUseSourcesAndAwaitsAllConsumers()
    {
        var time = DateTimeOffset.UnixEpoch;
        var reads = new HashSet<string>();
        var first = new List<CandleFanoutFrame>();
        var second = new List<CandleFanoutFrame>();
        var clocks = new List<int>();
        var calculations = 0;
        IEnumerable<OhlcvBar> Source(string ticker)
        {
            Assert.True(reads.Add(ticker));
            for (var i = 0; i < 3; i++)
                yield return new(ticker, time.AddMinutes(5 * i), "5m", 1, 1, 1, 1, 10);
        }
        await CandleCloseFanout.RunAsync([new("B", "5m", Source("B")), new("A", "5m", Source("A"))],
            [new("5m", "same", (frame, _) => { first.Add(frame); return ValueTask.CompletedTask; }),
             new("5m", "same", async (frame, _) => { await Task.Yield(); second.Add(frame); })],
            (_, _) => { calculations++; return null; }, bar => bar.Timestamp.AddMinutes(5),
            (_, _) => { clocks.Add(second.Count); return ValueTask.CompletedTask; }, default);
        Assert.Equal(6, calculations);
        Assert.Equal(new[] { 2, 4, 6 }, clocks);
        Assert.Equal(new[] { "A", "B", "A", "B", "A", "B" }, first.Select(f => f.Candle.Ticker));
        Assert.All(first.Zip(second), pair => Assert.Same(pair.First, pair.Second));
    }

    // Every enabled indicator flag matches the full IndicatorEngine bit-for-bit across all 17 active curated strategy masks while disabled outputs remain null.
    [Fact]
    public void FeatureMaskSubsets_MatchBatchIndicatorEngineBitForBitAcrossAllActiveVariants()
    {
        var root = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        var active = catalog.GetSnapshot().ExecutableArtifacts
            .Where(artifact => !artifact.Identity.SemanticVersion.Contains("-gate-", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(17, active.Length);

        var schedules = BuildSchedules(new DateOnly(2025, 1, 1), new DateOnly(2026, 6, 30));
        var profile = new MarketEvidenceProfile(MarketEvidenceProfile.ProductionVersion, 20, 10, "America/New_York", schedules,
            MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
        var dailyBars = BuildDailySeries(schedules, 260);
        var fiveMinBars = BuildFiveMinuteSeries(schedules, 25);
        var expectedDaily = new IndicatorEngine(profile).Compute(dailyBars);
        var expectedFiveMin = new IndicatorEngine(profile).Compute(fiveMinBars);

        foreach (var artifact in active)
        {
            var featureSet = StrategySubscriptionPlan.ResolveFeatureSet(artifact.ResolvedStrategy);
            var isDaily = artifact.ResolvedStrategy.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase);
            var bars = isDaily ? dailyBars : fiveMinBars;
            var expected = isDaily ? expectedDaily : expectedFiveMin;
            var calc = new CandleCloseIndicators(profile, enabledFeatures: featureSet.Flags);

            for (var i = 0; i < bars.Length; i++)
            {
                var actual = calc.Append(bars[i]);
                var gold = expected[i];
                Assert.Equal(gold.DataFeed, actual.DataFeed);
                Assert.Equal(gold.AdjustmentPolicy, actual.AdjustmentPolicy);
                Assert.Equal(gold.MarketEvidenceReliability, actual.MarketEvidenceReliability);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Atr14, gold.Atr, actual.Atr);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Mtr14, gold.Mtr14, actual.Mtr14);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.MaxTr14, gold.MaxTr14, actual.MaxTr14);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Adx14, gold.Adx, actual.Adx);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Sma5, gold.Sma5, actual.Sma5);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Sma10, gold.Sma10, actual.Sma10);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Sma20, gold.Sma20, actual.Sma20);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Sma50, gold.Sma50, actual.Sma50);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Sma150, gold.Sma150, actual.Sma150);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Sma200, gold.Sma200, actual.Sma200);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Ema5, gold.Ema5, actual.Ema5);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Ema10, gold.Ema10, actual.Ema10);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Ema20, gold.Ema20, actual.Ema20);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Ema21, gold.Ema21, actual.Ema21);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Ema50, gold.Ema50, actual.Ema50);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Ema200, gold.Ema200, actual.Ema200);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Rsi14, gold.Rsi, actual.Rsi);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Rsi2, gold.Rsi2, actual.Rsi2);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Obv, gold.Obv, actual.Obv);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Macd, gold.MacdLine, actual.MacdLine);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Macd, gold.MacdSignal, actual.MacdSignal);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Macd, gold.MacdHistogram, actual.MacdHistogram);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Bollinger20, gold.BollingerMiddle, actual.BollingerMiddle);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Bollinger20, gold.BollingerUpper, actual.BollingerUpper);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Bollinger20, gold.BollingerLower, actual.BollingerLower);
                AssertFeatureEquality(featureSet.Flags, IndicatorFeatureFlags.Vwap, gold.Vwap, actual.Vwap);

                var rvolFlag = isDaily ? IndicatorFeatureFlags.DailyRvol : IndicatorFeatureFlags.FiveMinuteRvol;
                AssertFeatureEquality(featureSet.Flags, rvolFlag, gold.RelativeVolume, actual.RelativeVolume);
                AssertFeatureEquality(featureSet.Flags, rvolFlag, gold.SlotRelativeVolume, actual.SlotRelativeVolume);
                if (i == bars.Length - 1 && (featureSet.Flags & rvolFlag) != 0)
                {
                    Assert.NotNull(actual.RelativeVolume);
                }
            }
        }
    }

    // Worked 10:05 NY 5-minute RVOL verification: cumulative vs slot, missing prior slot carry-forward, zero day-D leakage, half-day post-13:00 null, and late KnownAtUtc.
    [Fact]
    public void FiveMinuteRvolAt1005Ny_PreservesCumulativeVsSlotMissingCarryForwardHalfDayAndReceiptTiming()
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var schedules = BuildSchedules(new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 28));
        // Make session 2 (2026-01-05) a half-day closing at 13:00 NY.
        var halfDay = new DateOnly(2026, 1, 5);
        schedules[halfDay] = new MarketSessionSchedule(halfDay, true, new TimeOnly(9, 30), new TimeOnly(13, 0));

        var tradingDays = schedules.Values.Where(s => s.IsTradingDay && s.TradeDate >= new DateOnly(2026, 1, 2))
            .OrderBy(s => s.TradeDate).Take(5).ToArray();
        var rawRules = MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" };
        var profile = new MarketEvidenceProfile(MarketEvidenceProfile.ProductionVersion, 4, 3, "America/New_York", schedules, rawRules);
        var state = new IncrementalVolumeEvidenceState(profile);
        var indicator = new CandleCloseIndicators(profile, enabledFeatures: IndicatorFeatureFlags.FiveMinuteRvol);

        DateTimeOffset NyUtc(DateOnly date, int hour, int minute)
        {
            var local = date.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
            return new DateTimeOffset(local, ny.GetUtcOffset(local)).ToUniversalTime();
        }

        // Feed 4 prior sessions: session 0..3. Session 2 omits the 10:00 bar (missing prior slot carry-forward test)
        // and session 3 has a delayed KnownAtUtc receipt on its 10:00 bar.
        var lateReceiptUtc = NyUtc(tradingDays[3].TradeDate, 10, 12);
        for (var s = 0; s < 4; s++)
        {
            var day = tradingDays[s].TradeDate;
            var coverage = NyUtc(day, 16, 0);
            for (var m = 0; m < 7; m++) // 09:30, 09:35, ..., 10:00 (closes at 10:05)
            {
                if (s == 2 && m == 6) continue; // Missing 10:00 slot on session 2; cumulative carries forward 09:30..09:55!
                var ts = NyUtc(day, 9, 30).AddMinutes(m * 5);
                var vol = (s + 1) * 100m; // Prior sessions: 100, 200, 300 (6 bars = 1800 cum), 400 (7 bars = 2800 cum)
                var knownAt = (s == 3 && m == 6) ? lateReceiptUtc : ts.AddMinutes(5);
                var bar = new OhlcvBar("TEST", ts, "5m", 100m, 101m, 99m, 100m, vol, "sip", "raw",
                    KnownAtUtc: knownAt, CoverageVerifiedThroughUtc: coverage);
                state.Append(bar);
                indicator.Append(bar);
            }
        }

        // Now feed Day D (session 4) bars from 09:30 through 10:00 (closing at 10:05 NY).
        var dayD = tradingDays[4].TradeDate;
        var dayDCoverage = NyUtc(dayD, 16, 0);
        VolumeEvidence? evidence1005 = null;
        IndicatorSnapshot? snap1005 = null;
        for (var m = 0; m < 7; m++)
        {
            var ts = NyUtc(dayD, 9, 30).AddMinutes(m * 5);
            var vol = m == 6 ? 600m : 1000m; // Huge Day-D volume (6600 cumulative, 600 slot) must NOT leak into prior baseline.
            var bar = new OhlcvBar("TEST", ts, "5m", 100m, 101m, 99m, 100m, vol, "sip", "raw",
                KnownAtUtc: ts.AddMinutes(5), CoverageVerifiedThroughUtc: dayDCoverage);
            evidence1005 = state.Append(bar);
            snap1005 = indicator.Append(bar);
        }

        // Prior cumulative volumes through 10:05 across 4 prior sessions: [700, 1400, 1800 (carried forward from 09:55), 2800].
        // Median of [700, 1400, 1800, 2800] = (1400 + 1800) / 2 = 1600. Day D cumulative = 6*1000 + 600 = 6600 -> 6600 / 1600 = 4.125.
        Assert.NotNull(evidence1005);
        Assert.Equal(4, evidence1005!.CumulativeSampleCount);
        Assert.Equal(1600m, evidence1005.CumulativeMedianVolume);
        Assert.Equal(6600m / 1600m, evidence1005.CumulativeRelativeVolume);

        // Prior single-slot 10:00 volumes across sessions that printed 10:00: [100, 200, 400] (session 2 omitted -> 3 samples).
        // Median of [100, 200, 400] = 200. Day D slot = 600 -> 600 / 200 = 3.0.
        Assert.Equal(3, evidence1005.SlotSampleCount);
        Assert.Equal(200m, evidence1005.SlotMedianVolume);
        Assert.Equal(3m, evidence1005.SlotRelativeVolume);

        // Late receipt KnownAtUtc on session 3's 10:00 bar is preserved on its baseline sample.
        var session3Sample = Assert.Single(evidence1005.CumulativeSamples, s => s.TradeDate == tradingDays[3].TradeDate);
        Assert.Equal(lateReceiptUtc, session3Sample.KnownAtUtc);

        // CandleCloseIndicators exposes cumulative RVOL on RelativeVolume and single-slot RVOL on SlotRelativeVolume.
        Assert.Equal(evidence1005.CumulativeRelativeVolume, snap1005!.RelativeVolume);
        Assert.Equal(evidence1005.SlotRelativeVolume, snap1005.SlotRelativeVolume);
        Assert.Null(snap1005.Atr); // Disabled features stay null.

        // Half-day post-13:00 NY regular bar on Day D has only 3 prior regular sessions at 13:05 (halfDay closed at 13:00),
        // and with MinimumValidSamples = 4 (new profile) returns null cleanly.
        var strictHalfDayProfile = new MarketEvidenceProfile(MarketEvidenceProfile.ProductionVersion, 4, 4, "America/New_York", schedules, rawRules);
        var halfDayState = new IncrementalVolumeEvidenceState(strictHalfDayProfile);
        for (var s = 0; s < 4; s++)
        {
            var day = tradingDays[s].TradeDate;
            var ts = NyUtc(day, 13, 5);
            halfDayState.Append(new OhlcvBar("TEST", ts, "5m", 100m, 101m, 99m, 100m, 500m, "sip", "raw",
                KnownAtUtc: ts.AddMinutes(5), CoverageVerifiedThroughUtc: NyUtc(day, 16, 0)));
        }
        var post1300DayD = halfDayState.Append(new OhlcvBar("TEST", NyUtc(dayD, 13, 5), "5m", 100m, 101m, 99m, 100m, 500m, "sip", "raw",
            KnownAtUtc: NyUtc(dayD, 13, 10), CoverageVerifiedThroughUtc: dayDCoverage));
        Assert.Equal(3, post1300DayD.CumulativeSampleCount);
        Assert.Null(post1300DayD.CumulativeRelativeVolume);
    }

    // Verifies enabled features equal the batch reference bit-for-bit while disabled features remain null.
    private static void AssertFeatureEquality(IndicatorFeatureFlags mask, IndicatorFeatureFlags flag, decimal? expected, decimal? actual)
    {
        if ((mask & flag) != 0)
        {
            Assert.Equal(expected, actual);
        }
        else
        {
            Assert.Null(actual);
        }
    }

    // Builds an explicit weekday exchange schedule dictionary for deterministic RVOL tests.
    private static Dictionary<DateOnly, MarketSessionSchedule> BuildSchedules(DateOnly from, DateOnly through)
    {
        var result = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var date = from; date <= through; date = date.AddDays(1))
        {
            var open = date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            result.Add(date, open
                ? new MarketSessionSchedule(date, true, new TimeOnly(9, 30), new TimeOnly(16, 0))
                : MarketSessionSchedule.Closed(date));
        }
        return result;
    }

    // Generates deterministic daily bars aligned to trading dates with verified source metadata.
    private static OhlcvBar[] BuildDailySeries(Dictionary<DateOnly, MarketSessionSchedule> schedules, int count)
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        return schedules.Values.Where(s => s.IsTradingDay).OrderBy(s => s.TradeDate).Take(count)
            .Select((schedule, i) =>
            {
                var local = schedule.TradeDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
                var ts = new DateTimeOffset(local, ny.GetUtcOffset(local)).ToUniversalTime();
                var close = 100m + ((i * 7919) % 97) * 0.09m;
                var spread = 0.5m + (i % 7) * 0.15m;
                return new OhlcvBar("AAA", ts, "1d", close - 0.1m, close + spread, close - spread, close, 1_000_000m + (i * 10_000m),
                    "sip", "raw", KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
            }).ToArray();
    }

    // Generates deterministic 5-minute regular-session bars across trading dates with verified source metadata.
    private static OhlcvBar[] BuildFiveMinuteSeries(Dictionary<DateOnly, MarketSessionSchedule> schedules, int sessions)
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var bars = new List<OhlcvBar>(sessions * 12);
        var idx = 0;
        foreach (var schedule in schedules.Values.Where(s => s.IsTradingDay).OrderBy(s => s.TradeDate).Take(sessions))
        {
            var openLocal = schedule.TradeDate.ToDateTime(new TimeOnly(9, 30), DateTimeKind.Unspecified);
            var openUtc = new DateTimeOffset(openLocal, ny.GetUtcOffset(openLocal)).ToUniversalTime();
            var coverage = openUtc.AddHours(6.5);
            for (var slot = 0; slot < 12; slot++)
            {
                var ts = openUtc.AddMinutes(slot * 5);
                var close = 50m + ((idx * 3571) % 73) * 0.05m;
                var spread = 0.12m + (idx % 5) * 0.03m;
                bars.Add(new OhlcvBar("AAA", ts, "5m", close - 0.05m, close + spread, close - spread, close, 50_000m + (idx * 500m),
                    "sip", "raw", KnownAtUtc: ts.AddMinutes(5), CoverageVerifiedThroughUtc: coverage));
                idx++;
            }
        }
        return bars.ToArray();
    }
}
