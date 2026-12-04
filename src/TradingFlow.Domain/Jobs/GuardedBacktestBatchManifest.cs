using System.Security.Cryptography;
using System.Text.Json;

namespace TradingFlow.Domain.Jobs;

/// <summary>Names one previously admitted book and any explicitly reviewed replacement lease.</summary>
public sealed record GuardedBacktestBatchBook(Guid JobId, string StartId, string FrozenRequestSha256,
    GuardedBacktestRetryIntent? Retry = null, bool ReconcileCompleted = false);

/// <summary>Freezes the installed code and prepared candles, and the ordered books allowed in a worker.</summary>
public sealed record GuardedBacktestBatchManifest(int SchemaVersion, string CodeSha256,
    string SnapshotSha256, IReadOnlyList<GuardedBacktestBatchBook> Books)
{
    /// <summary>Rejects malformed manifests before reading or mutating the queue.</summary>
    public void RequireIdentity(string codeSha256)
    {
        if (SchemaVersion != 1 || CodeSha256 != codeSha256 || !IsSha256(CodeSha256) ||
            !IsSha256(SnapshotSha256) || Books is not { Count: > 0 } ||
            Books.Any(book => book is null || book.JobId == Guid.Empty || !IsSha256(book.FrozenRequestSha256) ||
                book.ReconcileCompleted && book.Retry is not null ||
                book.StartId is not { Length: > 0 and <= 100 } ||
                book.StartId.Any(character => !Char.IsAsciiLetterOrDigit(character) && character != '-')) ||
            Books.Select(book => book.JobId).Distinct().Count() != Books.Count)
            throw new InvalidDataException("A guarded batch must identify the installed code, one prepared snapshot and distinct admitted books.");
    }

    /// <summary>Uses the native supervisor's digest for the exact manifest-pinned worker invocation.</summary>
    public static string WorkerArgumentsSha256(string workerPath, string path, string manifestSha256) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Executable = Path.GetFullPath(workerPath),
            Arguments = new[] { "--run-backtest-batch", path, "--manifest-sha256", manifestSha256 }
        })));

    /// <summary>Requires the same lower-case SHA-256 representation used by the guarded launch proofs.</summary>
    public static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Char.IsAsciiHexDigitLower);
}

/// <summary>Names the native launch authorized for a pinned saved-plan batch.</summary>
public sealed record GuardedBacktestBatchLaunch(string ManifestPath, string ManifestSha256, string WorkerPath, string StatusPath);

/// <summary>Proves the saved-plan coordinator issued this authorization for the exact native batch launch.</summary>
public sealed record GuardedBacktestBatchRetryLaunch(Guid AuthorizationId, Guid JobId, string ManifestPath, string ManifestSha256,
    string WorkerPath, string StatusPath);
