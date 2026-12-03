using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;

namespace TradingFlow.Tests;

public sealed class VerifiedIndicatorProjectionCacheTests
{
    // A single source lock serializes overlapping profile sets; profile files can be probed and released one at a time.
    [Fact]
    public async Task SourceGroup_SecondProducerObservesFirstPublishedProfileBeforeCalculatingMissingProfile()
    {
        using var fixture = new CacheFixture();
        using var first = await VerifiedIndicatorProjectionCache.AcquireSourceAsync(fixture.Root, "canonical-source", default);
        var waiting = VerifiedIndicatorProjectionCache.AcquireSourceAsync(fixture.Root, "canonical-source", default);
        Assert.False(waiting.IsCompleted);
        Assert.Null(await VerifiedIndicatorProjectionCache.TryOpenAsync(fixture.Root, "daily-profile", default));
        using (var publication = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "daily-profile", default))
        {
            using var writer = new IndicatorSnapshotSpool(publication.StagingPath!);
            writer.CreateSeries().Append(Snapshot(1));
            writer.CompleteWrites();
            using var published = await publication.PublishAsync(writer, default);
        }
        first.Dispose();
        using var second = await waiting;
        using var hit = await VerifiedIndicatorProjectionCache.TryOpenAsync(fixture.Root, "daily-profile", default);
        Assert.NotNull(hit);
        Assert.Equal(Snapshot(1), Assert.Single(hit.ReadPublishedSeries([1])[0]));
        Assert.Null(await VerifiedIndicatorProjectionCache.TryOpenAsync(fixture.Root, "hourly-profile", default));
        Assert.Single(Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories));
    }

    // Exact input identities reuse committed rows with bounded read windows, while changed identities require a fresh calculation.
    [Fact]
    public async Task Cache_ReusesSealedProjectionAndSeparatesEveryManifestChange()
    {
        using var fixture = new CacheFixture();
        using (var build = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "verified-input-a", default))
        {
            Assert.Null(build.Existing);
            using var writer = new IndicatorSnapshotSpool(build.StagingPath!);
            var series = writer.CreateSeries();
            writer.CreateSeries();
            for (var index = 0; index < 2200; index++) series.Append(Snapshot(index));
            writer.CompleteWrites();
            using var published = await build.PublishAsync(writer, default);
            Assert.Equal(Snapshot(2199), published.ReadPublishedSeries([2200, 0])[0][2199]);
        }
        using (var hit = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "verified-input-a", default))
        using (var reader = hit.Existing!)
        {
            Assert.Null(hit.StagingPath);
            var restored = reader.ReadPublishedSeries([2200, 0]);
            Assert.Equal(Enumerable.Range(0, 2200).Select(Snapshot), restored[0]);
            Assert.Empty(restored[1]);
            Assert.InRange(reader.PeakCachedSnapshots, 1, IndicatorSnapshotSpool.WindowSize * IndicatorSnapshotSpool.MaximumCachedWindows);
            Assert.Throws<InvalidOperationException>(() => reader.CreateSeries());
        }
        using var miss = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "verified-input-b", default);
        Assert.Null(miss.Existing);
        Assert.NotNull(miss.StagingPath);
    }

    // An abandoned private build remains unreadable; concurrent producers wait and then borrow the first completed calculation.
    [Fact]
    public async Task Cache_ExcludesAbandonedStagesAndSerializesProducers()
    {
        using var fixture = new CacheFixture();
        using (var abandoned = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "same-input", default))
        using (var writer = new IndicatorSnapshotSpool(abandoned.StagingPath!)) writer.CreateSeries().Append(Snapshot(0));
        using var first = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "same-input", default);
        Assert.Null(first.Existing);
        var waiting = VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "same-input", default);
        Assert.False(waiting.IsCompleted);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "same-input", cancelled.Token));
        using var writer2 = new IndicatorSnapshotSpool(first.StagingPath!);
        writer2.CreateSeries().Append(Snapshot(2));
        writer2.CompleteWrites();
        using var published = await first.PublishAsync(writer2, default);
        first.Dispose();
        using var second = await waiting;
        using var reader = second.Existing!;
        Assert.NotNull(reader);
        Assert.Equal(Snapshot(2), Assert.Single(reader.ReadPublishedSeries([1])[0]));
        Assert.Single(Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories));
    }

    // A hash-only sidecar cannot authorize a file whose embedded calculation manifest was substituted.
    [Fact]
    public async Task Cache_RejectsChangedBytesAndEmbeddedManifestEvenWithRewrittenSidecarHash()
    {
        using var fixture = new CacheFixture();
        using (var build = await VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "original", default))
        {
            using var writer = new IndicatorSnapshotSpool(build.StagingPath!);
            writer.CreateSeries().Append(Snapshot(0));
            writer.CompleteWrites();
            using var published = await build.PublishAsync(writer, default);
        }
        var sealPath = Assert.Single(Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories));
        var path = Path.Combine(Path.GetDirectoryName(sealPath)!, "snapshots.sqlite");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE projection_manifest SET content='substituted'";
            command.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "original", default));
        string sha;
        using (var data = File.OpenRead(path)) sha = Convert.ToHexStringLower(SHA256.HashData(data));
        await File.WriteAllTextAsync(sealPath, JsonSerializer.Serialize(new { SchemaVersion = 1, Manifest = "original", Sha256 = sha }));
        await Assert.ThrowsAsync<InvalidDataException>(() => VerifiedIndicatorProjectionCache.AcquireAsync(fixture.Root, "original", default));
    }

    private static IndicatorSnapshot Snapshot(int index) => new("SYNTH", DateTimeOffset.UnixEpoch.AddDays(index), "1d", 10 + index,
        1000, Vwap: null, Rsi: null, Atr: null, Ema20: null, Ema50: null, Ema200: null, BollingerMiddle: null,
        BollingerUpper: null, BollingerLower: null, RelativeVolume: null, MacdLine: null, MacdSignal: null, MacdHistogram: null);

    private sealed class CacheFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "tf-projection-test-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
