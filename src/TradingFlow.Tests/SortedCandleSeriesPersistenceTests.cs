using System.Text.Json;
using TradingFlow.Data.Candles;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Tests;

public sealed class SortedCandleSeriesPersistenceTests
{
    private static readonly CandleStoreContext Context = new("paper", "sorted-series-test", "alpaca-sip");
    private static readonly DateTimeOffset MidnightBoundary = new(2026, 11, 4, 23, 59, 0, TimeSpan.Zero);

    // UTC-day slicing must preserve existing rows, equal-timestamp revisions, offsets and serialized evidence bytes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BorrowedSortedSeries_MatchesGenericCandleBytesAndArchiveClosure(bool fenced)
    {
        IReadOnlyList<OhlcvBar>[] series =
        [
            [],
            [
                CreateBar(" amd ", MidnightBoundary.ToOffset(TimeSpan.FromHours(2)), 10m),
                CreateBar(" amd ", MidnightBoundary, 11m) with { KnownAtUtc = MidnightBoundary.AddMinutes(3) },
                CreateBar(" amd ", MidnightBoundary.AddMinutes(1).ToOffset(TimeSpan.FromHours(-5)), 12m),
                CreateBar(" amd ", MidnightBoundary.AddDays(1).AddMinutes(1), 13m)
            ],
            [
                CreateBar("BETA", MidnightBoundary, 20m),
                CreateBar("BETA", MidnightBoundary.AddDays(1), 21m)
            ]
        ];

        await AssertGenericParityAsync(series, fenced, expectedFileCount: 5);
    }

    // The public view must fall back to stable generic grouping for aliases, disorder or mixed ticker/timeframe series.
    [Theory]
    [InlineData("sanitized", false)]
    [InlineData("sanitized", true)]
    [InlineData("normalized", false)]
    [InlineData("normalized", true)]
    [InlineData("unsorted", false)]
    [InlineData("unsorted", true)]
    [InlineData("mixed", false)]
    [InlineData("mixed", true)]
    public async Task BorrowedGeneralInput_MatchesGenericCollisionAndOrderingBehavior(string input, bool fenced)
    {
        var original = CreateBar("AMD", MidnightBoundary, 10m);
        IReadOnlyList<OhlcvBar>[] series = input switch
        {
            "sanitized" =>
            [
                [original with { Ticker = "A/B" }],
                [original with { Ticker = "A\\B", Close = 11m }]
            ],
            "normalized" =>
            [
                [original],
                [original with { Ticker = " amd ", Close = 11m }]
            ],
            "unsorted" => [[original with { Timestamp = MidnightBoundary.AddMinutes(1) }, original]],
            "mixed" => [[original, original with { Ticker = "BETA" }, original with { Timeframe = "5M" }]],
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };

        await AssertGenericParityAsync(series, fenced, input == "mixed" ? 3 : input == "unsorted" ? 2 : 1,
            seedExistingRow: false);
    }

    // A failed file cannot close a multi-file intent or publish its list as fully durable.
    [Fact]
    public async Task BorrowedMultiFileFailure_RetainsOneCompleteIntentWithoutPublishingManifest()
    {
        using var owned = new OwnedCandleRoot();
        var blockedPath = Path.Combine(owned.Path, "paper", "sorted-series-test", "alpaca-sip", "provider", "1m", "blocked", "2026-11-04.jsonl");
        Directory.CreateDirectory(blockedPath);
        var store = new LocalFileCandleStore(owned.Path);
        var series = Enumerable.Range(0, 12)
            .Select(index => (IReadOnlyList<OhlcvBar>)new[] { CreateBar($"T{index:00}", MidnightBoundary, index + 10m) })
            .Append([CreateBar("BLOCKED", MidnightBoundary, 99m)]);

        await Assert.ThrowsAnyAsync<IOException>(() => store.UpsertBarsAsync(
            new CandleStoreWriteRequest(Context, "provider", new SortedCandleSeriesCollection(series)), default));

        var intentPath = Assert.Single(Directory.GetFiles(Path.Combine(owned.Path, "_archive-preparing"), "*.json"));
        using var intent = JsonDocument.Parse(await File.ReadAllTextAsync(intentPath));
        var files = intent.RootElement.GetProperty("files").EnumerateArray().Select(value => value.GetString()!).ToArray();
        Assert.Equal(13, files.Length);
        Assert.Equal(files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase), files);
        Assert.Contains(Path.GetRelativePath(owned.Path, blockedPath), files);
        Assert.False(Directory.Exists(Path.Combine(owned.Path, "_archive-pending")));
        Assert.Empty(Directory.GetFiles(owned.Path, "*.tmp", SearchOption.AllDirectories));
    }

    // A borrowed stream batch must still be rejected before any candle or archive write when its fence is stale or absent.
    [Fact]
    public async Task BorrowedStreamBatch_PreservesFenceRejectionAndExistingBytes()
    {
        using var owned = new OwnedCandleRoot();
        var store = new LocalFileCandleStore(owned.Path);
        var bars = new SortedCandleSeriesCollection([[CreateBar("AMD", MidnightBoundary, 10m)]]);
        await store.UpsertBarsAsync(new CandleStoreWriteRequest(Context, "stream", bars, 8), default);
        var before = ReadCandleFiles(owned.Path);
        var manifestsBefore = Directory.GetFiles(Path.Combine(owned.Path, "_archive-pending"), "*.json")
            .ToDictionary(path => path, File.ReadAllText);

        await Assert.ThrowsAsync<StaleCandleStoreWriteException>(() => store.UpsertBarsAsync(
            new CandleStoreWriteRequest(Context, "stream", bars, 7), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertBarsAsync(
            new CandleStoreWriteRequest(Context, "stream", bars), default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.UpsertBarsAsync(
            new CandleStoreWriteRequest(Context, "stream", bars, 0), default));

        AssertCandleFilesEqual(before, ReadCandleFiles(owned.Path));
        Assert.All(manifestsBefore, pair => Assert.Equal(pair.Value, File.ReadAllText(pair.Key)));
        Assert.Empty(Directory.GetFiles(Path.Combine(owned.Path, "_archive-preparing"), "*.json"));
    }

    // Cancellation must propagate through both ordinary and fenced requests without making candles consumer-visible.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BorrowedBatch_PreCanceledWrite_DoesNotPublishCandlesOrArchive(bool fenced)
    {
        using var owned = new OwnedCandleRoot();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var store = new LocalFileCandleStore(owned.Path);
        var bars = new SortedCandleSeriesCollection([[CreateBar("AMD", MidnightBoundary, 10m)]]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.UpsertBarsAsync(
            new CandleStoreWriteRequest(Context, fenced ? "stream" : "provider", bars, fenced ? 8 : null), canceled.Token));

        Assert.Empty(ReadCandleFiles(owned.Path));
        Assert.False(Directory.Exists(Path.Combine(owned.Path, "_archive-pending")));
        Assert.Empty(Directory.GetFiles(owned.Path, "*.tmp", SearchOption.AllDirectories));
    }

    // Compare actual outputs of the old generic input contract with the borrowed view, including archive file ordering.
    private static async Task AssertGenericParityAsync(
        IReadOnlyList<OhlcvBar>[] series,
        bool fenced,
        int expectedFileCount,
        bool seedExistingRow = true)
    {
        using var owned = new OwnedCandleRoot();
        var genericRoot = Path.Combine(owned.Path, "generic");
        var borrowedRoot = Path.Combine(owned.Path, "borrowed");
        var source = fenced ? "stream" : "provider";
        var generic = new LocalFileCandleStore(genericRoot);
        var borrowed = new LocalFileCandleStore(borrowedRoot);
        if (seedExistingRow)
        {
            var seed = new CandleStoreWriteRequest(Context, source,
                [CreateBar(" amd ", MidnightBoundary.AddMinutes(-1), 9m)], fenced ? 8 : null);
            await generic.UpsertBarsAsync(seed, default);
            await borrowed.UpsertBarsAsync(seed, default);
        }

        await generic.UpsertBarsAsync(new CandleStoreWriteRequest(Context, source,
            series.SelectMany(bars => bars).ToArray(), fenced ? 8 : null), default);
        await borrowed.UpsertBarsAsync(new CandleStoreWriteRequest(Context, source,
            new SortedCandleSeriesCollection(series), fenced ? 8 : null), default);

        var expected = ReadCandleFiles(genericRoot);
        Assert.Equal(expectedFileCount, expected.Count);
        AssertCandleFilesEqual(expected, ReadCandleFiles(borrowedRoot));
        AssertArchiveClosure(genericRoot, expected.Keys, seedExistingRow ? 2 : 1);
        AssertArchiveClosure(borrowedRoot, expected.Keys, seedExistingRow ? 2 : 1);
    }

    // Inspect only owned candle outputs; lock and intent identifiers are intentionally nondeterministic.
    private static Dictionary<string, byte[]> ReadCandleFiles(string root) =>
        Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes, StringComparer.Ordinal);

    // Require the same physical files and exact JSONL bytes, preserving revision precedence and provenance representation.
    private static void AssertCandleFilesEqual(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        Assert.All(expected, pair => Assert.Equal(pair.Value, actual[pair.Key]));
    }

    // Successful batches leave no preparing intent and expose every durable candle path in sorted archive lists.
    private static void AssertArchiveClosure(string root, IEnumerable<string> expectedFiles, int expectedIntentCount)
    {
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "_archive-preparing"), "*.json"));
        var allFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var intentCount = 0;
        foreach (var path in Directory.GetFiles(Path.Combine(root, "_archive-pending"), "*.json"))
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(path));
            intentCount += manifest.RootElement.GetProperty("committedIntentIds").GetArrayLength();
            var files = manifest.RootElement.GetProperty("files").EnumerateArray().Select(value => value.GetString()!).ToArray();
            Assert.Equal(files.OrderBy(value => value, StringComparer.OrdinalIgnoreCase), files);
            Assert.Equal(files.Length, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            allFiles.UnionWith(files);
        }

        Assert.Equal(expectedFiles.Order(StringComparer.Ordinal), allFiles.Order(StringComparer.Ordinal));
        Assert.Equal(expectedIntentCount, intentCount);
    }

    // Use deterministic non-default provenance so byte parity covers evidence metadata as well as prices.
    private static OhlcvBar CreateBar(string ticker, DateTimeOffset timestamp, decimal close) =>
        new(ticker, timestamp, "1M", close - 1m, close + 1m, close - 2m, close, 100m,
            "sip", "all", timestamp.AddMinutes(1).ToOffset(TimeSpan.FromHours(2)),
            timestamp.AddDays(1).ToOffset(TimeSpan.FromHours(-5)));

    private sealed class OwnedCandleRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "trading-flow-sorted-candle-tests", Guid.NewGuid().ToString("N"));

        // Own one isolated synthetic-data directory, never an operator candle root.
        public OwnedCandleRoot() => Directory.CreateDirectory(Path);

        // Remove only this fixture's synthetic files after all awaited writes have finished.
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
