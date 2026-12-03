using TradingFlow.Data.Candles;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Tests;

public sealed class RollingCandleSeriesStoreTests
{
    // Timestamp search uses only the existing canonical/ordinal indexes, including gaps, offsets and the exclusive series end.
    [Fact]
    public void IndexedTimestampLookup_SeeksMetadataWithoutDeserializingSkippedBars()
    {
        using var fixture = new OwnedStore();
        for (var index = 0; index < 1000; index++) fixture.Store.Add(Bar("AAA", index * 2), default);
        var series = Assert.IsAssignableFrom<IIndexedCandleSeries>(fixture.Store.OpenSeries("AAA", "5m", default));
        var start = Bar("AAA", 0).Timestamp;
        Assert.Equal(0, series.LowerBoundTimestamp(start.AddDays(-1)));
        Assert.Equal(500, series.LowerBoundTimestamp(start.AddMinutes(4995)));
        Assert.Equal(500, series.LowerBoundTimestamp(start.AddMinutes(5000).ToOffset(TimeSpan.FromHours(2))));
        Assert.Equal(1000, series.LowerBoundTimestamp(start.AddMinutes(10000)));
        Assert.False(series.TryGetBar(start.AddMinutes(5), out _));
        Assert.Equal(0, fixture.Store.DeserializedBarCount);
        Assert.True(series.TryGetBar(start.AddMinutes(5000), out var bar));
        Assert.Equal(Bar("AAA", 1000), bar);
        Assert.Equal(1, fixture.Store.DeserializedBarCount);
    }

    // Source and derived series expose their exact clamped clocks without deserializing any OHLC payload for replay barriers.
    [Theory]
    [InlineData("5m", 5)]
    [InlineData("1h", 60)]
    [InlineData("1d", 1440)]
    public void AvailabilityCursor_UsesOnlyTimestampMetadataAndClampsDelayedDependencies(string frame, int minutes)
    {
        using var fixture = new OwnedStore();
        var origin = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var expected = new List<DateTimeOffset>();
        var previous = DateTimeOffset.MinValue;
        for (var index = 0; index < 100; index++)
        {
            var bar = Bar("AAA", index) with { Timeframe = frame, Timestamp = origin.AddMinutes(index * minutes),
                KnownAtUtc = index % 11 == 0 ? origin.AddMinutes((index + 4) * minutes) : null };
            fixture.Store.Add(bar, default);
            var completed = bar.Timestamp.AddMinutes(minutes);
            var at = bar.KnownAtUtc is { } known && known > completed ? known : completed;
            previous = previous > at ? previous : at;
            expected.Add(previous);
        }
        var source = fixture.Store.OpenSeries("AAA", frame, default);
        var metadata = Assert.IsAssignableFrom<ICandleAvailabilitySeries>(source);
        Assert.Equal(expected, metadata.ReadAvailability(default));
        Assert.Equal(0, fixture.Store.DeserializedBarCount);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => metadata.ReadAvailability(cancelled.Token).ToArray());
        Assert.Equal(0, fixture.Store.DeserializedBarCount);
    }

    // Unordered source events become a timestamp-ordered indexed view without retaining the source history in the read cache.
    [Fact]
    public void IndexedSeries_SortsAndBoundsWindowsAcrossManySymbols()
    {
        using var fixture = new OwnedStore();
        for (var ticker = 0; ticker < 20; ticker++)
            for (var index = 2048; index >= 0; index--)
                Assert.Equal(RollingCandleAddResult.Added, fixture.Store.Add(Bar($"T{ticker}", index), default));
        var series = Enumerable.Range(0, 20).Select(ticker => fixture.Store.OpenSeries($"T{ticker}", "5m", default)).ToArray();
        Assert.All(series, values => Assert.IsAssignableFrom<IWindowedCandleSeries>(values));
        for (var ticker = 0; ticker < series.Length; ticker++)
            for (var index = 0; index < 2049; index++)
                Assert.Equal(Bar($"T{ticker}", index), series[ticker][index]);
        for (var ticker = 0; ticker < series.Length; ticker++) Assert.Equal(Bar($"T{ticker}", 1024), series[ticker][1024]);
        Assert.True(fixture.Store.PeakCachedBars <= RollingCandleSeriesStore.WindowSize * RollingCandleSeriesStore.MaximumCachedWindows);
        Assert.Equal(2049, series[0].Count);
        Assert.Equal(Bar("T0", 2048), series[0][^1]);
    }

    // Retry equality follows OhlcvBar's existing record equality, including equal instants with differing provenance offsets.
    [Fact]
    public void Admission_DeduplicatesEqualRowsAndReportsConflictingRevisions()
    {
        using var fixture = new OwnedStore();
        var bar = Bar("AMD", 0) with { KnownAtUtc = DateTimeOffset.Parse("2026-01-01T00:05:00Z") };
        Assert.Equal(RollingCandleAddResult.Added, fixture.Store.Add(bar, default));
        Assert.Equal(RollingCandleAddResult.Duplicate, fixture.Store.Add(bar with { KnownAtUtc = bar.KnownAtUtc.Value.ToOffset(TimeSpan.FromHours(2)) }, default));
        Assert.Equal(RollingCandleAddResult.Conflict, fixture.Store.Add(bar with { Volume = bar.Volume + 1m }, default));
        Assert.Equal(bar, Assert.Single(fixture.Store.OpenSeries("AMD", "5m", default)));
    }

    // Parallel normalized pipeline events share one transactional admission gate and cannot create duplicate source identities.
    [Fact]
    public void ConcurrentAdmission_RetainsOneCanonicalRowPerTimestamp()
    {
        using var fixture = new OwnedStore();
        Parallel.For(0, 4096, index => fixture.Store.Add(Bar("AMD", index % 1024), default));
        var series = fixture.Store.OpenSeries("AMD", "5m", default);
        Assert.Equal(1024, series.Count);
        Assert.Equal(Enumerable.Range(0, 1024).Select(index => Bar("AMD", index)), series);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Add(Bar("AMD", 1024), default));
    }

    // Cancellation does not expose incomplete input, and expired source views cannot keep reading a disposed workspace.
    [Fact]
    public void SourceLifetime_PreservesCancellationAndRejectsReadsAfterDispose()
    {
        using var fixture = new OwnedStore();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Store.Add(Bar("AMD", 0), canceled.Token));
        fixture.Store.Add(Bar("AMD", 0), default);
        Assert.ThrowsAny<OperationCanceledException>(() => fixture.Store.OpenSeries("AMD", "5m", canceled.Token));
        var series = fixture.Store.OpenSeries("AMD", "5m", default);
        fixture.Store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => series[0]);
    }

    // Deterministic synthetic prices and evidence stamps avoid provider or economic execution in source-store tests.
    internal static OhlcvBar Bar(string ticker, int index) => new(ticker,
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(index * 5), "5m", 10m, 12m, 9m, 11m, 100m,
        "sip", "raw");

    internal sealed class OwnedStore : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "tf-rolling-candle-test-" + Guid.NewGuid().ToString("N"));
        internal RollingCandleSeriesStore Store { get; }
        // Own a new synthetic source projection and nothing from an operator data root.
        internal OwnedStore() { Directory.CreateDirectory(Root); Store = new(Path.Combine(Root, "source.sqlite")); }
        // Dispose every source lease before removing this fixture's generated files.
        public void Dispose() { Store.Dispose(); Directory.Delete(Root, recursive: true); }
    }
}
