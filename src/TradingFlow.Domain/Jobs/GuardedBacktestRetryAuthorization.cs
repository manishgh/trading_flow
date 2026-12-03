using System.Security.Cryptography;
using System.Text.Json;

namespace TradingFlow.Domain.Jobs;

/// <summary>Names one operator decision, the exact lost lease, selected inputs, and retained supervisor evidence.</summary>
public sealed record GuardedBacktestRetryAuthorization(
    int SchemaVersion,
    Guid AuthorizationId,
    Guid JobId,
    string CodeSha256,
    string ManifestSha256,
    ExpiredBacktestLease PriorLease,
    string CandleSnapshotSha256,
    string PriorAttemptId,
    string PriorStatusSha256,
    string ArchivedStopRecordPath,
    string ArchivedStopRecordSha256,
    string Reason)
{
    /// <summary>Refuses incomplete review details and binds the decision to one immutable job and compatible executable.</summary>
    public void RequireIdentity(Guid id, string codeSha256)
    {
        if (SchemaVersion != 1 || AuthorizationId == Guid.Empty || JobId == Guid.Empty || JobId != id ||
            CodeSha256 != codeSha256 || PriorLease is null || PriorLease.Token == Guid.Empty ||
            PriorLease.AttemptCount is <= 0 or int.MaxValue || PriorLease.ExpiresAtUtcTicks <= 0 ||
            String.IsNullOrWhiteSpace(PriorLease.Owner) || String.IsNullOrWhiteSpace(Reason) || Reason.Length > 2000 ||
            !Path.IsPathFullyQualified(ArchivedStopRecordPath ?? String.Empty) ||
            !IsHash(CodeSha256) || !IsHash(ManifestSha256) || !IsHash(CandleSnapshotSha256) ||
            !IsHash(PriorAttemptId) || !IsHash(PriorStatusSha256) || !IsHash(ArchivedStopRecordSha256))
            throw new InvalidDataException("Retry requires an explicit authorization for the exact saved job, code, lost lease, and retained evidence.");
    }

    /// <summary>Requires a full lower-case digest for decisions that bind exact bytes.</summary>
    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(Char.IsAsciiHexDigitLower);
}

/// <summary>Preserves the queue's prior progress and ownership before the new guarded worker can change them.</summary>
public sealed record GuardedBacktestRetryIntent(GuardedBacktestRetryAuthorization Authorization, PersistedJob PreviousJob);

/// <summary>Authoritative coordinator receipt for exactly one native supervisor launch and its pinned intent.</summary>
public sealed record GuardedBacktestRetryLaunch(Guid AuthorizationId, Guid JobId, string IntentPath, string IntentSha256,
    string WorkerPath, string StatusPath)
{
    /// <summary>Uses the native supervisor's exact executable and argv digest for fresh or retried workers.</summary>
    public static string WorkerArgumentsSha256(string workerPath, Guid jobId, string? intentPath = null, string? intentSha256 = null)
    {
        string[] arguments = ["--run-backtest-job", jobId.ToString("D")];
        if (intentPath is not null)
            arguments = [.. arguments, "--retry-intent", intentPath, "--retry-intent-sha256",
                intentSha256 ?? throw new ArgumentNullException(nameof(intentSha256))];
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { Executable = Path.GetFullPath(workerPath), Arguments = arguments })));
    }
}
