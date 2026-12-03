using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Tests;

public sealed class IncrementalVolumeEvidenceTests
{
    [Theory]
    [InlineData("1m")]
    [InlineData("5m")]
    [InlineData("15m")]
    [InlineData("1d")]
    public void EachCloseAndProductionBatchMatchFrozenFullHistoryReference(string timeframe)
    {
        var profile = Profile();
        var bars = Fixtures(timeframe);
        var reference = new FrozenVolumeEvidenceReference(profile).Compute(bars);
        var state = new IncrementalVolumeEvidenceState(profile);
        var actual = bars.Select(state.Append).ToArray();
        for (var i = 0; i < bars.Count; i++)
        {
            AssertEvidence(reference, i, actual[i]);
        }
        var snapshots = new IndicatorEngine(profile).Compute(bars);
        for (var i = 0; i < bars.Count; i++)
        {
            Assert.Equal(reference.CumulativeRelativeVolume[i], snapshots[i].RelativeVolume);
            Assert.Equal(reference.SlotRelativeVolume[i], snapshots[i].SlotRelativeVolume);
            Assert.Equal(reference.CumulativeMedianVolume[i], snapshots[i].CumulativeSameTimeMedianVolume);
            Assert.Equal(reference.SlotMedianVolume[i], snapshots[i].SlotMedianVolume);
            Assert.Equal(reference.CumulativeSampleCount[i], snapshots[i].RelativeVolumeSampleCount);
            Assert.Equal(reference.SlotSampleCount[i], snapshots[i].SlotRelativeVolumeSampleCount);
            Assert.Equal(reference.Cohort[i], snapshots[i].RelativeVolumeCohort);
        }
    }

    [Fact]
    public void SplitWarmupBatchesKeepTheSameExactSessionWindow()
    {
        var profile = Profile();
        var bars = Fixtures("5m");
        var reference = new FrozenVolumeEvidenceReference(profile).Compute(bars);
        foreach (var batchSize in new[] { 1, 3, 17, 101 })
        {
            var state = new IndicatorEngine(profile).CreateVolumeEvidenceState();
            var offset = 0;
            foreach (var batch in bars.Chunk(batchSize))
            {
                foreach (var bar in batch)
                {
                    AssertEvidence(reference, offset++, state.Append(bar));
                }
            }
        }
    }

    [Fact]
    public void MissingCalendarRefusesEntireBaselineLikeFrozenReference()
    {
        var complete = Profile();
        var schedules = complete.SessionSchedules.ToDictionary(pair => pair.Key, pair => pair.Value);
        schedules.Remove(new DateOnly(2026, 3, 10));
        var profile = new MarketEvidenceProfile("unknown-calendar", 5, 2, "America/New_York", schedules,
            allowStandardWeekdayFallback: false);
        var bars = Fixtures("5m");
        var expected = new FrozenVolumeEvidenceReference(profile).Compute(bars);
        var state = new IncrementalVolumeEvidenceState(profile);
        for (var i = 0; i < bars.Count; i++) AssertEvidence(expected, i, state.Append(bars[i]));
    }

    [Fact]
    public void HistoricalSamplesRetainTheContributorsAndCoverageReceiptTimes()
    {
        var profile = new MarketEvidenceProfile("provenance", 2, 2, "America/New_York");
        var state = new IncrementalVolumeEvidenceState(profile);
        VolumeEvidence? last = null;
        for (var day = 2; day <= 4; day++)
        {
            var start = new DateTimeOffset(2026, 3, day, 14, 30, 0, TimeSpan.Zero);
            state.Append(Bar(start, "5m", 10m * day, start.AddMinutes(5)));
            last = state.Append(Bar(start.AddMinutes(5), "5m", 20m * day, start.AddMinutes(10)));
        }
        Assert.NotNull(last);
        Assert.Equal(75m, last.CumulativeMedianVolume);
        Assert.Equal(50m, last.SlotMedianVolume);
        var sample = Assert.Single(last.CumulativeSamples, sample => sample.TradeDate == new DateOnly(2026, 3, 2));
        Assert.Equal(60m, sample.Volume);
        Assert.Equal(2, sample.ContributorCount);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero), sample.FirstBarTimestamp);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 14, 35, 0, TimeSpan.Zero), sample.LastBarTimestamp);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 14, 40, 0, TimeSpan.Zero), sample.KnownAtUtc);
        Assert.Equal(sample.KnownAtUtc, sample.CoverageKnownAtUtc);
        Assert.Equal(sample.KnownAtUtc, sample.CoverageVerifiedThroughUtc);
        Assert.All(last.SlotSamples, sample => Assert.Equal(1, sample.ContributorCount));
    }

    [Fact]
    public void ZeroMedianRemainsVisibleWhileRatiosAreUnavailable()
    {
        var profile = new MarketEvidenceProfile("zero", 2, 2, "America/New_York");
        var state = new IncrementalVolumeEvidenceState(profile);
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        state.Append(Bar(start, "5m", 0m, start.AddMinutes(5)));
        state.Append(Bar(start.AddDays(1), "5m", 0m, start.AddDays(1).AddMinutes(5)));
        var actual = state.Append(Bar(start.AddDays(2), "5m", 100m, start.AddDays(2).AddMinutes(5)));
        Assert.Equal(0m, actual.CumulativeMedianVolume);
        Assert.Equal(0m, actual.SlotMedianVolume);
        Assert.Equal(2, actual.CumulativeSampleCount);
        Assert.Equal(2, actual.SlotSampleCount);
        Assert.Null(actual.CumulativeRelativeVolume);
        Assert.Null(actual.SlotRelativeVolume);
    }

    [Fact]
    public void RetainedStateIsBoundedBySessionsAndSlotsRatherThanReplayLength()
    {
        var profile = new MarketEvidenceProfile("bounded", 5, 2, "America/New_York");
        var state = new IncrementalVolumeEvidenceState(profile);
        for (var day = 0; day < 800; day++)
        {
            var date = new DateTimeOffset(2024, 1, 1, 15, 0, 0, TimeSpan.Zero).AddDays(day);
            state.Append(Bar(date, "5m", day, date.AddMinutes(5)));
            Assert.InRange(state.RetainedSessionCount, 0, 6);
            Assert.InRange(state.RetainedSlotCount, 0, 6);
        }
    }

    [Fact]
    public void ReplacementOfLatestSlotMatchesFrozenReferenceAndOlderRevisionsRequireReplay()
    {
        var profile = Profile();
        var bars = Fixtures("5m").Take(40).ToList();
        var state = new IncrementalVolumeEvidenceState(profile);
        foreach (var bar in bars) state.Append(bar);
        var replacement = bars[^1] with { Volume = 999m, KnownAtUtc = bars[^1].Timestamp.AddMinutes(6) };
        bars.Add(replacement);
        var expected = new FrozenVolumeEvidenceReference(profile).Compute(bars);
        AssertEvidence(expected, bars.Count - 1, state.Append(replacement));
        Assert.Throws<InvalidOperationException>(() => state.Append(bars[0]));
        Assert.Throws<ArgumentException>(() => state.Append(replacement with { Ticker = "OTHER" }));
        Assert.Throws<ArgumentException>(() => state.Append(replacement with { Timeframe = "15m" }));
    }

    [Theory]
    [InlineData("feed")]
    [InlineData("adjustment")]
    public void MixedSourcesSuppressNewEvidenceAndBatchPreflightSuppressesAllEvidence(string field)
    {
        var profile = Profile();
        var bars = Fixtures("5m").Take(80).ToArray();
        var state = new IncrementalVolumeEvidenceState(profile);
        foreach (var bar in bars[..^1]) state.Append(bar);
        bars[^1] = field == "feed" ? bars[^1] with { DataFeed = "iex" } : bars[^1] with { AdjustmentPolicy = "raw" };
        var last = state.Append(bars[^1]);
        Assert.Null(last.CumulativeRelativeVolume);
        Assert.Null(last.SlotRelativeVolume);
        Assert.Empty(last.CumulativeSamples);
        Assert.Equal(field == "feed" ? "mixed_feed" : "mixed_adjustment_policy", last.Reliability);
        Assert.All(new IndicatorEngine(profile).Compute(bars), snapshot =>
        {
            Assert.Null(snapshot.RelativeVolume);
            Assert.Null(snapshot.SlotRelativeVolume);
            Assert.Equal(0, snapshot.RelativeVolumeSampleCount);
        });
    }

    private static void AssertEvidence(FrozenVolumeEvidenceReference.VolumeEvidenceSeries expected, int i, VolumeEvidence actual)
    {
        Assert.Equal(expected.CumulativeRelativeVolume[i], actual.CumulativeRelativeVolume);
        Assert.Equal(expected.SlotRelativeVolume[i], actual.SlotRelativeVolume);
        Assert.Equal(expected.CumulativeMedianVolume[i], actual.CumulativeMedianVolume);
        Assert.Equal(expected.SlotMedianVolume[i], actual.SlotMedianVolume);
        Assert.Equal(expected.CumulativeSampleCount[i], actual.CumulativeSampleCount);
        Assert.Equal(expected.SlotSampleCount[i], actual.SlotSampleCount);
        Assert.Equal(expected.Cohort[i], actual.Cohort);
        Assert.Equal(actual.CumulativeSampleCount, actual.CumulativeSamples.Count);
        Assert.Equal(actual.SlotSampleCount, actual.SlotSamples.Count);
    }

    private static MarketEvidenceProfile Profile()
    {
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var date = new DateOnly(2026, 2, 1); date <= new DateOnly(2026, 4, 5); date = date.AddDays(1))
        {
            schedules[date] = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                ? MarketSessionSchedule.Closed(date) : MarketSessionSchedule.RegularDay(date);
        }
        var early = new DateOnly(2026, 3, 12);
        schedules[early] = new(early, true, new(9, 30), new(13, 0));
        schedules[new DateOnly(2026, 3, 17)] = MarketSessionSchedule.Closed(new(2026, 3, 17));
        return new("frozen-parity", 5, 2, "America/New_York", schedules, allowStandardWeekdayFallback: false);
    }

    // Includes the DST transition, an early close, a holiday, absent intervals, no coverage,
    // zero volume, all four intraday cohorts, and an omitted entire trading session.
    private static IReadOnlyList<OhlcvBar> Fixtures(string timeframe)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var result = new List<OhlcvBar>();
        var clocks = timeframe == "1d" ? new[] { new TimeOnly(0, 0) } :
            new[] { new TimeOnly(1, 0), new(4, 0), new(4, 5), new(9, 30), new(9, 35), new(12, 55), new(13, 0), new(16, 0), new(16, 5), new(20, 0) };
        for (var date = new DateOnly(2026, 3, 2); date <= new DateOnly(2026, 3, 30); date = date.AddDays(1))
        {
            if (date.Day == 11) continue;
            foreach (var clock in clocks)
            {
                if (date.Day % 4 == 0 && clock == new TimeOnly(9, 35)) continue;
                var local = date.ToDateTime(clock, DateTimeKind.Unspecified);
                var timestamp = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
                var coverage = timeframe == "1d" ? timestamp.AddDays(1) : timestamp.AddMinutes(15);
                var volume = date.Day % 7 == 0 ? 0m : (date.Day * 31 + clock.Minute + clock.Hour) % 97;
                result.Add(Bar(timestamp, timeframe, volume, coverage) with
                {
                    CoverageVerifiedThroughUtc = date.Day % 6 == 0 ? null : coverage
                });
            }
        }
        return result;
    }

    private static OhlcvBar Bar(DateTimeOffset timestamp, string timeframe, decimal volume, DateTimeOffset coverage) =>
        new("PARITY", timestamp, timeframe, 10m, 11m, 9m, 10m, volume, "sip", "all", coverage, coverage);
}
