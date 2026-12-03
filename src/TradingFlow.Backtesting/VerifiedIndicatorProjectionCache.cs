using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingFlow.Backtesting;

/// <summary>Publishes immutable calculations only; private portfolios, candidates and economic admission never enter this store.</summary>
internal sealed class VerifiedIndicatorProjectionCache : IDisposable
{
    private readonly string published, manifest;
    private readonly FileStream ownership;
    internal string? StagingPath { get; }
    internal IndicatorSnapshotSpool? Existing { get; }

    private VerifiedIndicatorProjectionCache(string published, string manifest, FileStream ownership,
        string? stagingPath, IndicatorSnapshotSpool? existing)
    { this.published = published; this.manifest = manifest; this.ownership = ownership; StagingPath = stagingPath; Existing = existing; }

    // FileShare.None serializes cooperating processes, and a crashed producer automatically releases its OS lock.
    internal static async Task<VerifiedIndicatorProjectionCache> AcquireAsync(string root, string manifest, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest)));
        var ownership = await AcquireOwnershipAsync(Path.Combine(root, key + ".lock"), token);
        try
        {
            var published = Path.Combine(root, key);
            if (Directory.Exists(published))
                return new(published, manifest, ownership, null, await OpenAsync(published, manifest, token));
            var staging = Path.Combine(root, ".pending-" + key + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            return new(published, manifest, ownership, Path.Combine(staging, "snapshots.sqlite"), null);
        }
        catch { ownership.Dispose(); throw; }
    }

    // Every producer takes one source lock before any profile lock, and releases it before visiting another source.
    internal static async Task<FileStream> AcquireSourceAsync(string root, string sourceManifest, CancellationToken token)
    {
        var directory = Path.Combine(root, "_source-locks");
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceManifest)));
        return await AcquireOwnershipAsync(Path.Combine(directory, key + ".lock"), token);
    }

    // Atomic publication makes probing safe; the source lock prevents duplicate calculation across partially overlapping requests.
    internal static Task<IndicatorSnapshotSpool?> TryOpenAsync(string root, string manifest, CancellationToken token)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest)));
        return TryOpenCoreAsync(Path.Combine(root, key), manifest, token);
    }

    private static async Task<IndicatorSnapshotSpool?> TryOpenCoreAsync(string directory, string manifest, CancellationToken token) =>
        Directory.Exists(directory) ? await OpenAsync(directory, manifest, token) : null;

    private static async Task<FileStream> AcquireOwnershipAsync(string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
            { await Task.Delay(50, token); }
        }
    }

    // An interrupted build leaves only a private pending directory; publication exposes the complete sealed directory in one rename.
    internal async Task<IndicatorSnapshotSpool> PublishAsync(IndicatorSnapshotSpool writer, CancellationToken token)
    {
        if (StagingPath is null) throw new InvalidOperationException("An existing projection cannot be published again.");
        writer.SealManifest(manifest);
        writer.Dispose();
        using (var data = new FileStream(StagingPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) data.Flush(true);
        string sha;
        using (var data = File.OpenRead(StagingPath)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(data, token));
        var seal = JsonSerializer.SerializeToUtf8Bytes(new Seal(1, manifest, sha));
        var directory = Path.GetDirectoryName(StagingPath)!;
        using (var output = new FileStream(Path.Combine(directory, "seal.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { await output.WriteAsync(seal, token); output.Flush(true); }
        token.ThrowIfCancellationRequested();
        Directory.Move(directory, published);
        return await OpenAsync(published, manifest, token);
    }

    // Read leases prevent replacement during verification and remain held for the consumer's bounded SQLite reads.
    private static async Task<IndicatorSnapshotSpool> OpenAsync(string directory, string manifest, CancellationToken token)
    {
        var sealPath = Path.Combine(directory, "seal.json");
        if (new FileInfo(sealPath).Length > 16 * 1024 * 1024) throw new InvalidDataException("Indicator projection seal exceeds its metadata budget.");
        var seal = JsonSerializer.Deserialize<Seal>(await File.ReadAllBytesAsync(sealPath, token));
        if (seal is null || seal.SchemaVersion != 1 || seal.Manifest != manifest)
            throw new InvalidDataException("Indicator projection seal differs from the requested verified inputs.");
        var path = Path.Combine(directory, "snapshots.sqlite");
        using var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(lease, token)) != seal.Sha256)
            throw new InvalidDataException("Published indicator projection file bytes changed after sealing.");
        return IndicatorSnapshotSpool.OpenPublished(path, manifest);
    }

    // Retain pending artifacts for normal audit retention; releasing the lock cannot turn them into cache hits.
    public void Dispose() => ownership.Dispose();
    private sealed record Seal(int SchemaVersion, string Manifest, string Sha256);
}
