using System.Text;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;

namespace TradingFlow.Backtesting;

public sealed partial class PreparedMarketDataService
{
    /// <summary>Inspects only an existing request and snapshot's metadata; it never creates selections or reads candle payloads.</summary>
    public static async Task<PreparedMarketDataBinding> ReadCommittedBindingAsync(
        PreparedMarketDataRequestReference reference, string snapshotPath, string snapshotSha256, CancellationToken token)
    {
        var request = await ReadVerifiedRequestAsync(reference, token);
        var expectedPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reference.Path))!,
            "_prepared-" + Hash(Encoding.UTF8.GetBytes(request.ComparisonId)), "snapshot.json");
        if (!Path.IsPathFullyQualified(snapshotPath) ||
            !Path.GetFullPath(snapshotPath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Replay must use the original comparison's existing snapshot path.");
        var bytes = await File.ReadAllBytesAsync(snapshotPath, token);
        var actualHash = Hash(bytes);
        if (!actualHash.Equals(snapshotSha256, StringComparison.Ordinal))
            throw new InvalidDataException("Replay snapshot differs from its exact reviewed SHA-256.");
        var selection = JsonSerializer.Deserialize<PreparedMarketDataSelection>(bytes, Json)
            ?? throw new InvalidDataException("Prepared replay snapshot is empty.");
        if (selection.SchemaVersion != 1 || selection.RequestSha256 != reference.Sha256.ToLowerInvariant() || selection.Parts.Count == 0)
            throw new InvalidDataException("Prepared replay snapshot does not belong to the original request.");
        return new(reference.Sha256.ToLowerInvariant(), expectedPath, actualHash, Summary(selection, actualHash));
    }

    /// <summary>Verifies and leases an already selected comparison once, without preparation locks, publication or provider fallback.</summary>
    public async Task<PreparedMarketDataHandle> OpenCommittedAsync(PreparedMarketDataRequestReference reference,
        PreparedMarketDataBinding binding, CancellationToken token)
    {
        var actual = await ReadCommittedBindingAsync(reference, binding.SnapshotPath, binding.SnapshotSha256, token);
        if (JsonSerializer.Serialize(actual, Json) != JsonSerializer.Serialize(binding, Json))
            throw new InvalidDataException("Prepared replay binding changed after its preview.");
        var request = await ReadVerifiedRequestAsync(reference, token);
        var queries = BuildQueries(request, committed: true);
        return await OpenHandleAsync(request, queries, binding, reference.Path, token);
    }
}
