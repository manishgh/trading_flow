using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;

namespace TradingFlow.Tests;

public sealed class IndicatorSnapshotSpoolTests
{
    // Publishing or borrowing a group copies committed payload bytes while the book's shared projection is still being appended.
    [Fact]
    public void ProjectionCopy_PreservesRowsAcrossOpenAppendPhasesAndRejectsWrongCounts()
    {
        using var source = new OwnedSpool();
        using var target = new OwnedSpool();
        var original = source.Store.CreateSeries();
        for (var index = 0; index < 1031; index++) original.Append(Snapshot(2, index));
        var restored = target.Store.CreateSeries();
        target.Store.CopySeriesFrom(source.Store, original.Id, restored, original.Count, default);
        original.Append(Snapshot(2, 1031));
        target.Store.CompleteWrites();
        source.Store.CompleteWrites();
        Assert.Equal(1031, restored.Count);
        Assert.Equal(Enumerable.Range(0, 1031).Select(index => Snapshot(2, index)), restored);
        Assert.Equal(1032, original.Count);
        using var wrong = new OwnedSpool();
        Assert.Throws<InvalidDataException>(() => wrong.Store.CopySeriesFrom(source.Store, original.Id,
            wrong.Store.CreateSeries(), 1031, default));
    }

    // Independent profile projections preserve append order and all evidence fields across committed batches and evicted pages.
    [Fact]
    public void Projections_PreserveExactSnapshotsWithOneBoundedSharedCache()
    {
        using var fixture = new OwnedSpool();
        var series = Enumerable.Range(0, 10).Select(_ => fixture.Store.CreateSeries()).ToArray();
        for (var index = 0; index < 1031; index++)
            for (var profile = 0; profile < series.Length; profile++) series[profile].Append(Snapshot(profile, index));
        fixture.Store.CompleteWrites();
        for (var profile = 0; profile < series.Length; profile++)
        {
            Assert.Equal(1031, series[profile].Count);
            Assert.Equal(Enumerable.Range(0, 1031).Select(index => Snapshot(profile, index)), series[profile]);
        }
        for (var profile = series.Length - 1; profile >= 0; profile--)
            foreach (var index in new[] { 0, 1024, 255, 513, 1030, 256 })
                Assert.Equal(Snapshot(profile, index), series[profile][index]);
        Assert.InRange(fixture.Store.PeakCachedSnapshots, 1,
            IndicatorSnapshotSpool.WindowSize * IndicatorSnapshotSpool.MaximumCachedWindows);
        Assert.Throws<ArgumentOutOfRangeException>(() => series[0][-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => series[0][1031]);
    }

    // An incomplete page cannot be cached before the immutable read phase, and borrowed lists expire with their owning run.
    [Fact]
    public void ProjectionLifetime_EnforcesAppendReadBoundaryCancellationAndDisposal()
    {
        using var fixture = new OwnedSpool();
        var series = fixture.Store.CreateSeries();
        var empty = fixture.Store.CreateSeries();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => series.Append(Snapshot(0, 0), canceled.Token));
        Assert.Empty(series);
        series.Append(Snapshot(0, 0));
        Assert.Throws<InvalidOperationException>(() => series[0]);
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Store.CompleteWrites(canceled.Token));
        fixture.Store.CompleteWrites();
        Assert.Equal(Snapshot(0, 0), Assert.Single(series));
        Assert.Empty(empty);
        Assert.Throws<InvalidOperationException>(() => series.Append(Snapshot(0, 1)));
        Assert.Throws<InvalidOperationException>(() => fixture.Store.CreateSeries());
        fixture.Store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => series[0]);
        Assert.True(File.Exists(fixture.Path));
    }

    // Real decimal, timestamp, nested-catalyst and volume provenance values round-trip without reducing the snapshot contract.
    private static IndicatorSnapshot Snapshot(int profile, int index)
    {
        var timestamp = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero).AddMinutes(index * 5);
        return new("AMD", timestamp, "5m", 123.4567890123456789012345678m, index,
            11m, 12m, 13m, 14m, 15m, 16m, 17m, 18m, 19m, profile + 1m, 20m, 21m, 22m,
            Catalyst: new("AMD", timestamp.ToOffset(TimeSpan.FromHours(-5)), CatalystType.NewsReport,
                "Synthetic fixture", .25m, ReceivedAt: timestamp.AddMinutes(1)),
            Sma5: 5m, Sma10: 10m, Sma20: 20m, Sma50: 50m, Sma150: 150m, Sma200: 200m,
            SlotRelativeVolume: 2.5m, SlotMedianVolume: 40m, CumulativeSameTimeMedianVolume: 80m,
            RelativeVolumeSampleCount: 25, SlotRelativeVolumeSampleCount: 24,
            Ema5: 5m, Ema10: 10m, Ema21: 21m, Adx: 28m, Obv: 123456m, Rsi2: 6m,
            MarketEvidenceProfileVersion: "fixture-profile-" + profile, RelativeVolumeCohort: "regular",
            RelativeVolumeMinimumSamples: 20, DataFeed: "sip", AdjustmentPolicy: "raw",
            MarketEvidenceReliability: "verified_same_feed", Mtr14: 1.2m, MaxTr14: 2.3m,
            AvailableAtUtc: timestamp.AddMinutes(9));
    }

    private sealed class OwnedSpool : IDisposable
    {
        private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tf-indicator-test-" + Guid.NewGuid().ToString("N"));
        internal string Path { get; }
        internal IndicatorSnapshotSpool Store { get; }
        // Every fixture file is a new synthetic projection outside operator data.
        internal OwnedSpool() { Path = System.IO.Path.Combine(root, "snapshots.sqlite"); Store = new(Path); }
        // Close all readers before deleting this exact fixture-owned directory.
        public void Dispose() { Store.Dispose(); Directory.Delete(root, recursive: true); }
    }
}
