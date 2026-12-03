using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TradingFlow.Data.Csv;
using TradingFlow.Domain.Backtesting;

namespace TradingFlow.Backtesting;

public sealed partial class PreparedMarketDataService
{
    /// <summary>Inspects only the existing request and snapshot metadata without selecting or reading candle payloads.</summary>
    public static async Task<PreparedMarketDataBinding> ReadCommittedBindingAsync(
        PreparedMarketDataRequestReference reference, string snapshotPath, string snapshotSha256, CancellationToken token)
    {
        using var files = new PreparedMarketDataFileSet();
        var request = await ReadVerifiedRequestAsync(reference, files, token);
        var (_, binding) = await ReadCommittedSnapshotAsync(request, reference, snapshotPath, snapshotSha256, files, token);
        return binding;
    }

    /// <summary>Reopens an already committed comparison, collecting a fresh metrics snapshot for this handle.</summary>
    public Task<PreparedMarketDataHandle> OpenCommittedAsync(PreparedMarketDataRequestReference reference,
        PreparedMarketDataBinding binding, CancellationToken token) =>
        OpenCommittedAsync(reference, binding, new BacktestReplayMetrics(), token);

    /// <summary>Verifies and leases the exact reviewed comparison once without preparation locks, writes or provider fallback.</summary>
    public async Task<PreparedMarketDataHandle> OpenCommittedAsync(PreparedMarketDataRequestReference reference,
        PreparedMarketDataBinding binding, BacktestReplayMetrics metrics, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var files = CreateFileSet(metrics);
        try
        {
            var request = await ReadVerifiedRequestAsync(reference, files, token);
            var (selection, actual) = await ReadCommittedSnapshotAsync(request, reference, binding.SnapshotPath,
                binding.SnapshotSha256, files, token);
            if (JsonSerializer.Serialize(actual, Json) != JsonSerializer.Serialize(binding, Json))
                throw new InvalidDataException("Prepared replay binding changed after its preview.");
            var queries = BuildQueries(request, committed: true);
            RequireSelection(selection, binding.RequestSha256, queries);
            var handle = await OpenHandleAsync(request, queries, selection, binding, files, metrics, token);
            metrics.RecordStageTicks("prepared_open", Stopwatch.GetTimestamp() - started);
            return handle;
        }
        catch { files.Dispose(); throw; }
    }

    /// <summary>Enforces the original snapshot location and reviewed digest before returning its one deserialized selection.</summary>
    private static async Task<(PreparedMarketDataSelection Selection, PreparedMarketDataBinding Binding)> ReadCommittedSnapshotAsync(
        PreparedMarketDataRequest request, PreparedMarketDataRequestReference reference, string snapshotPath,
        string snapshotSha256, PreparedMarketDataFileSet files, CancellationToken token)
    {
        var expectedPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reference.Path))!,
            "_prepared-" + Hash(Encoding.UTF8.GetBytes(request.ComparisonId)), "snapshot.json");
        if (!Path.IsPathFullyQualified(snapshotPath) ||
            !Path.GetFullPath(snapshotPath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Replay must use the original comparison's existing snapshot path.");
        var (selection, actualHash) = await ReadSnapshotAsync(files, snapshotPath, snapshotSha256 ?? String.Empty,
            "Replay snapshot differs from its exact reviewed SHA-256.", "Prepared replay snapshot is empty.", token);
        var requestHash = reference.Sha256.ToLowerInvariant();
        if (selection.SchemaVersion != 1 || selection.RequestSha256 != requestHash || selection.Parts.Count == 0)
            throw new InvalidDataException("Prepared replay snapshot does not belong to the original request.");
        return (selection, new(requestHash, expectedPath, actualHash, Summary(selection, actualHash)));
    }

    /// <summary>Reads snapshot metadata from the lease after checking an expected digest when one is already recorded.</summary>
    private static async Task<(PreparedMarketDataSelection Selection, string Sha256)> ReadSnapshotAsync(
        PreparedMarketDataFileSet files, string path, string? expectedHash, string mismatch, string empty, CancellationToken token)
    {
        var file = await files.AcquireAsync(path, expectedHash, null, mismatch, token);
        var sha256 = file.Sha256.ToLowerInvariant();
        if (expectedHash is not null && !sha256.Equals(expectedHash, StringComparison.Ordinal))
            throw new InvalidDataException(mismatch);
        using var stream = files.OpenRead(path);
        var selection = await JsonSerializer.DeserializeAsync<PreparedMarketDataSelection>(stream, Json, token)
            ?? throw new InvalidDataException(empty);
        return (selection, sha256);
    }

    /// <summary>Counts real lease opens and SHA-256 operations as they occur.</summary>
    private static PreparedMarketDataFileSet CreateFileSet(BacktestReplayMetrics metrics) =>
        new(metrics.RecordSourceFileOpen, metrics.RecordSourceFileHash);
}
