using System.Text;
using System.Text.Json;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;

namespace TradingFlow.Web.Services;

/// <summary>Requires coordinator approval in the operator journal before a native worker can consume a retry intent.</summary>
public sealed class GuardedBacktestRetryLaunchJournal(IApplicationEventRepository events)
{
    private const string Approved = "backtest.retry.launch-approved";

    /// <summary>Records the single launch produced under the coordinator's chain and worker locks.</summary>
    public async Task ApproveAsync(GuardedBacktestRetryLaunch launch, CancellationToken token)
    {
        var stream = Stream(launch.AuthorizationId);
        if ((await events.ListAsync(stream, 0, 1, token)).Count != 0)
            throw new InvalidDataException("The operator retry authorization was already used to prepare a launch.");
        await events.AppendAsync(stream, Approved, DateTimeOffset.UtcNow,
            Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(launch)), token);
    }

    /// <summary>Records the exact batch command before the coordinator asks the native guard to start it.</summary>
    public async Task ApproveBatchLaunchAsync(GuardedBacktestBatchLaunch launch, CancellationToken token)
    {
        var stream = BatchStream(launch.ManifestSha256);
        if ((await events.ListAsync(stream, 0, 1, token)).Count != 0)
            throw new InvalidDataException("The saved-plan coordinator already issued this batch launch.");
        await events.AppendAsync(stream, "backtest.batch.launch-approved", DateTimeOffset.UtcNow,
            Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(launch)), token);
    }

    /// <summary>Requires the actual authorized native process for fresh, recovery and reconciliation invocations.</summary>
    internal async Task RequireAuthorizedBatchLaunchAsync(string path, string manifestSha256, int processId, CancellationToken token)
    {
        var approvals = await events.ListAsync(BatchStream(manifestSha256), 0, 2, token);
        if (approvals.Count != 1 || approvals[0].EventType != "backtest.batch.launch-approved")
            throw new InvalidDataException("The batch launch was not issued by the saved-plan coordinator.");
        var approval = approvals[0];
        var launch = EvidenceCanonicalJson.Deserialize<GuardedBacktestBatchLaunch>(Encoding.UTF8.GetBytes(approval.PayloadJson));
        if (launch.ManifestSha256 != manifestSha256 || !SamePath(launch.ManifestPath, path))
            throw new InvalidDataException("The native batch does not match the saved-plan coordinator's launch.");
        RequireNativeStartup(launch.StatusPath, GuardedBacktestBatchManifest.WorkerArgumentsSha256(launch.WorkerPath, path, manifestSha256),
            approval.OccurredAtUtc, processId);
    }

    /// <summary>Records the batch command authorized for this exact retry, consuming the same one-use stream as a single-job retry.</summary>
    public async Task ApproveBatchAsync(GuardedBacktestBatchRetryLaunch launch, CancellationToken token)
    {
        var stream = Stream(launch.AuthorizationId);
        if ((await events.ListAsync(stream, 0, 1, token)).Count != 0)
            throw new InvalidDataException("The operator retry authorization was already used to prepare a launch.");
        await events.AppendAsync(stream, "backtest.retry.batch-launch-approved", DateTimeOffset.UtcNow,
            Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(launch)), token);
    }

    /// <summary>Checks the exact manifest, coordinator approval and supervisor startup before a batch can replace this lease.</summary>
    internal async Task RequireAuthorizedBatchWorkerAsync(GuardedBacktestRetryAuthorization authorization, string path,
        string manifestSha256, int processId, CancellationToken token)
    {
        var approvals = await events.ListAsync(Stream(authorization.AuthorizationId), 0, 2, token);
        if (approvals.Count != 1 || approvals[0].EventType != "backtest.retry.batch-launch-approved")
            throw new InvalidDataException("The batch retry was not issued by the saved-plan coordinator.");
        var approval = approvals[0];
        var launch = EvidenceCanonicalJson.Deserialize<GuardedBacktestBatchRetryLaunch>(Encoding.UTF8.GetBytes(approval.PayloadJson));
        if (launch.AuthorizationId != authorization.AuthorizationId || launch.JobId != authorization.JobId ||
            launch.ManifestSha256 != manifestSha256 || !SamePath(launch.ManifestPath, path))
            throw new InvalidDataException("The native batch does not match the saved-plan coordinator's retry launch.");
        RequireNativeStartup(launch.StatusPath, GuardedBacktestBatchManifest.WorkerArgumentsSha256(launch.WorkerPath, path, manifestSha256),
            approval.OccurredAtUtc, processId);
    }

    /// <summary>Checks the persisted coordinator decision and native startup receipt before any economic work or lease claim.</summary>
    internal async Task RequireAuthorizedWorkerAsync(GuardedBacktestRetryAuthorization authorization, string intentPath,
        string intentSha256, int processId, CancellationToken token)
    {
        var approvals = await events.ListAsync(Stream(authorization.AuthorizationId), 0, 2, token);
        if (approvals.Count != 1 || approvals[0].EventType != Approved)
            throw new InvalidDataException("The retry was not issued by the saved-plan coordinator.");
        var approval = approvals[0];
        var launch = EvidenceCanonicalJson.Deserialize<GuardedBacktestRetryLaunch>(Encoding.UTF8.GetBytes(approval.PayloadJson));
        if (launch.AuthorizationId != authorization.AuthorizationId || launch.JobId != authorization.JobId ||
            launch.IntentSha256 != intentSha256 || !SamePath(launch.IntentPath, intentPath))
            throw new InvalidDataException("The native worker does not match the saved-plan coordinator's retry launch.");
        var expected = GuardedBacktestRetryLaunch.WorkerArgumentsSha256(
            launch.WorkerPath, launch.JobId, launch.IntentPath, launch.IntentSha256);
        RequireNativeStartup(launch.StatusPath, expected, approval.OccurredAtUtc, processId);
    }

    /// <summary>Matches this worker only to a successful preflight and suspended assignment for its exact native command.</summary>
    private static void RequireNativeStartup(string statusPath, string expected, DateTimeOffset issuedAt, int processId)
    {
        using var status = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(status);
        var preflightOk = false;
        // The supervisor flushes both required records before resuming the child. Stop at assignment so a later
        // progress record being appended concurrently cannot invalidate the already complete startup evidence.
        while (reader.ReadLine() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var record = document.RootElement;
            if (record.GetProperty("atUtc").GetDateTimeOffset() < issuedAt ||
                record.GetProperty("argumentsSha256").GetString() != expected)
                throw new InvalidDataException("The supervisor startup record belongs to a different launch.");
            var state = record.GetProperty("state").GetString();
            if (state == "preflight")
            {
                var sample = record.GetProperty("sample");
                var total = sample.GetProperty("TotalPhysicalBytes").GetUInt64();
                var available = sample.GetProperty("AvailablePhysicalBytes").GetUInt64();
                preflightOk = total > 0 && available <= total && (decimal)(total - available) * 100 < (decimal)total * 90;
            }
            if (state == "assigned_suspended" && preflightOk && record.GetProperty("workerProcessId").GetInt32() == processId)
                return;
        }
        throw new InvalidDataException("The reviewed native supervisor did not record successful preflight and suspended assignment for this worker.");
    }

    /// <summary>Compares Windows paths after normalizing only their syntactic components.</summary>
    private static bool SamePath(string first, string second) =>
        String.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    /// <summary>Uses the exact manifest identity as the independent batch launch authorization stream.</summary>
    private static string BatchStream(string manifestSha256)
    {
        if (!GuardedBacktestBatchManifest.IsSha256(manifestSha256))
            throw new InvalidDataException("A guarded batch launch needs the exact manifest SHA-256.");
        return "backtest-batch:" + manifestSha256;
    }

    /// <summary>Names an independent, append-only authorization stream for each manual launch.</summary>
    private static string Stream(Guid id) => "backtest-retry:" + id.ToString("N");
}
