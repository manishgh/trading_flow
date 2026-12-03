using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class GuardedBacktestRetryTests
{
    /// <summary>A locally fabricated intent cannot substitute for the coordinator's durable approval or the exact worker PID.</summary>
    [Fact]
    public async Task GuardedRetry_RequiresCoordinatorApprovalAndMatchingNativePreflight()
    {
        await using var database = new CandidateWorkflowTestDatabase();
        await database.InitializeAsync();
        var fixture = Directory.CreateTempSubdirectory("tf-retry-launch-");
        try
        {
            var authorization = Authorization(fixture.FullName);
            var journal = new GuardedBacktestRetryLaunchJournal(database.Workflows);
            var launch = new GuardedBacktestRetryLaunch(authorization.AuthorizationId, authorization.JobId,
                Path.Combine(fixture.FullName, "attempt.intent.json"), new string('b', 64),
                Path.Combine(fixture.FullName, "TradingFlow.Web.exe"), Path.Combine(fixture.FullName, "status.jsonl"));
            const int pid = 123;
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedWorkerAsync(authorization,
                launch.IntentPath, launch.IntentSha256, pid, default));
            await journal.ApproveAsync(launch, default);
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.ApproveAsync(launch, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedWorkerAsync(authorization,
                launch.IntentPath, new string('c', 64), pid, default));
            WriteNativeStartup(launch, pid, 10);
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedWorkerAsync(authorization,
                launch.IntentPath, launch.IntentSha256, pid, default));
            WriteNativeStartup(launch, pid, 11);
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedWorkerAsync(authorization,
                launch.IntentPath, launch.IntentSha256, pid + 1, default));
            await journal.RequireAuthorizedWorkerAsync(authorization, launch.IntentPath, launch.IntentSha256, pid, default);
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Batch retry proof must bind the native batch argv and cannot be consumed as a single-job authorization.</summary>
    [Fact]
    public async Task GuardedBatchRetry_RequiresExactSavedApprovalAndNativeBatchCommand()
    {
        await using var database = new CandidateWorkflowTestDatabase();
        await database.InitializeAsync();
        var fixture = Directory.CreateTempSubdirectory("tf-batch-retry-launch-");
        try
        {
            var authorization = Authorization(fixture.FullName);
            var journal = new GuardedBacktestRetryLaunchJournal(database.Workflows);
            var launch = new GuardedBacktestBatchRetryLaunch(authorization.AuthorizationId, authorization.JobId,
                Path.Combine(fixture.FullName, "batch.intent.json"), new string('b', 64),
                Path.Combine(fixture.FullName, "TradingFlow.Web.exe"), Path.Combine(fixture.FullName, "status.jsonl"));
            const int pid = 123;
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedBatchWorkerAsync(authorization,
                launch.ManifestPath, launch.ManifestSha256, pid, default));
            await journal.ApproveBatchAsync(launch, default);
            var single = new GuardedBacktestRetryLaunch(authorization.AuthorizationId, authorization.JobId, launch.ManifestPath,
                launch.ManifestSha256, launch.WorkerPath, launch.StatusPath);
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.ApproveAsync(single, default));
            WriteNativeStartup(single, pid, 11);
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedBatchWorkerAsync(authorization,
                launch.ManifestPath, launch.ManifestSha256, pid, default));
            var hash = GuardedBacktestBatchManifest.WorkerArgumentsSha256(launch.WorkerPath, launch.ManifestPath, launch.ManifestSha256);
            WriteNativeStartup(launch.StatusPath, hash, pid, 11);
            await journal.RequireAuthorizedBatchWorkerAsync(authorization, launch.ManifestPath, launch.ManifestSha256, pid, default);
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.RequireAuthorizedBatchWorkerAsync(authorization, launch.ManifestPath,
                launch.ManifestSha256, pid + 1, default));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Rejects configured ancillary observations whose historical selections the candle receipt cannot prove.</summary>
    [Fact]
    public void GuardedRetry_RefusesUnfrozenSupplementaryInputs()
    {
        var run = new BacktestRunConfig("test", "backtest",
            new("test", 1, 1, 1, 30, true, ExecutionReplayPolicyId: ExecutionReplayPolicy.DailyRthFiveMinuteV1),
            null!, [], "evidence_catalog", [], "raw", "normalized", "results", "cache_only", null!, null!,
            new(new("sip"), new("catalog", "objects", "ranked", "daily", "calendar", ["5m"], ["1m"])),
            null!, null!, null!, new(false, "unused", 0, 0), new(false, "unused", []), null!, [],
            new("ranked", [], 0, 0, 1, null, null, RankedMembership: new("screen.json", new string('d', 64))));
        var admission = new ResearchWorkerAdmission(DateTimeOffset.UtcNow);
        var files = new DurableFileJobRequest(1, DateTimeOffset.UtcNow, []);
        GuardedBacktestRetryChecks.RequireFrozenInputs(run, admission, files);
        Assert.Throws<InvalidDataException>(() => GuardedBacktestRetryChecks.RequireFrozenInputs(run with { Provider = "alpaca" }, admission, files));
        Assert.Throws<InvalidDataException>(() => GuardedBacktestRetryChecks.RequireFrozenInputs(run with { News = run.News with { Enabled = true } }, admission, files));
        Assert.Throws<InvalidDataException>(() => GuardedBacktestRetryChecks.RequireFrozenInputs(run with
        {
            Engine = run.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.IntradayRthFiveMinuteV1 }
        }, admission, files));
        Assert.Throws<InvalidDataException>(() => GuardedBacktestRetryChecks.RequireFrozenInputs(run with
        {
            Engine = run.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthSipPortfolioV1 }
        }, admission, files));
    }

    /// <summary>Builds a synthetic decision whose contents are never used to launch a process.</summary>
    private static GuardedBacktestRetryAuthorization Authorization(string root) =>
        new(1, Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), new string('a', 64),
            new(Guid.NewGuid(), 1, "previous", DateTimeOffset.UnixEpoch.UtcTicks), new string('a', 64), new string('a', 64),
            new string('a', 64), Path.Combine(root, "stop-record.json"), new string('a', 64), "Synthetic only");

    /// <summary>Writes the native guard's startup receipt shape with an explicit available-memory sample.</summary>
    private static void WriteNativeStartup(GuardedBacktestRetryLaunch launch, int pid, ulong available)
    {
        var hash = GuardedBacktestRetryLaunch.WorkerArgumentsSha256(launch.WorkerPath, launch.JobId, launch.IntentPath, launch.IntentSha256);
        WriteNativeStartup(launch.StatusPath, hash, pid, available);
    }

    /// <summary>Retains the exact command digest, process and preflight memory inputs in the native receipt format.</summary>
    private static void WriteNativeStartup(string path, string hash, int pid, ulong available)
    {
        File.WriteAllLines(path,
        [
            JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, argumentsSha256 = hash, state = "preflight",
                sample = new { TotalPhysicalBytes = 100UL, AvailablePhysicalBytes = available } }),
            JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, argumentsSha256 = hash, state = "assigned_suspended", workerProcessId = pid }),
        ]);
    }
}
