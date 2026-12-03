using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;
using TradingFlow.SavedPlanChain;
using System.Text.Json;
using Xunit;

namespace TradingFlow.SavedPlanChain.Tests;

public sealed partial class ChainTickTests
{
    /// <summary>Enables a fake worker; these state-machine tests never open paths or launch a process.</summary>
    private static ChainManifest GuardedManifest() => MakeManifest() with
        { Worker = new("synthetic guard", Code, "synthetic worker", "synthetic cwd", "synthetic attempts") };

    /// <summary>Starts a fully admitted synthetic ten-book matrix with no economics run yet.</summary>
    private static FakeWorkflow QueuedBaseline(ChainManifest manifest)
    {
        var workflow = new FakeWorkflow();
        var plan = manifest.Plans[0];
        workflow.Observed[plan.PlanId] = FakeWorkflow.Snapshot(plan, "Admitted") with
            { Jobs = plan.Executions.Select(item => new ChainJobStatus(item.JobId, "queued")).ToArray(), Outcomes = [] };
        return workflow;
    }

    /// <summary>One scheduler invocation executes one book, and the next resumes the same account-independent book order.</summary>
    [Fact]
    public async Task GuardedTickExecutesOnlyOneExactBookThenWaitsForNextTick()
    {
        var manifest = GuardedManifest();
        var workflow = QueuedBaseline(manifest);
        var first = await Tick(manifest, workflow);
        Assert.Equal("executed", first.Outcome);
        Assert.Equal(manifest.Plans[0].Executions.Take(1).Select(item => item.JobId), workflow.Executed);
        var second = await Tick(manifest, workflow, first.State);
        Assert.Equal("executed", second.Outcome);
        Assert.Equal(manifest.Plans[0].Executions.Take(2).Select(item => item.JobId), workflow.Executed);
        Assert.Empty(workflow.SubmittedKeys);
    }

    /// <summary>A memory stop, cancellation, worker failure or supervisor refusal prevents every later book and successor.</summary>
    [Theory]
    [InlineData(137)]
    [InlineData(130)]
    [InlineData(1)]
    [InlineData(125)]
    public async Task GuardedFailureStopsWithoutRetry(int exitCode)
    {
        var manifest = GuardedManifest();
        var workflow = QueuedBaseline(manifest);
        workflow.WorkerExitCode = exitCode;
        var stopped = await Tick(manifest, workflow);
        Assert.Equal("stopped", stopped.State.Status);
        Assert.Single(workflow.Executed);
        Assert.Equal("stopped", (await Tick(manifest, workflow, stopped.State)).Outcome);
        Assert.Single(workflow.Executed);
        Assert.Empty(workflow.SubmittedKeys);
    }

    /// <summary>A zero exit cannot substitute for the actual published result, and an already running book never causes a second launch.</summary>
    [Fact]
    public async Task GuardedZeroWithoutPublicationStopsAndRunningBookWaits()
    {
        var manifest = GuardedManifest();
        var workflow = QueuedBaseline(manifest);
        workflow.PublishWorkerResult = false;
        Assert.Equal("stopped", (await Tick(manifest, workflow)).Outcome);
        var running = QueuedBaseline(manifest);
        running.Observed[1] = running.Observed[1] with { Jobs = running.Observed[1].Jobs.Select((job, index) =>
            index == 0 ? job with { Status = "running", LeaseExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5) } : job).ToArray() };
        Assert.Equal("waiting", (await Tick(manifest, running)).Outcome);
        Assert.Empty(running.Executed);
        running.Observed[1] = running.Observed[1] with { Jobs = running.Observed[1].Jobs.Select(job =>
            job with { LeaseExpiresAtUtc = DateTimeOffset.UnixEpoch }).ToArray() };
        Assert.Equal("stopped", (await Tick(manifest, running)).Outcome);
        Assert.Empty(running.Executed);
    }

    /// <summary>A later finished book cannot silently reverse the immutable execution order.</summary>
    [Fact]
    public async Task OutOfOrderCompletionStopsBeforeAnyWorkerLaunch()
    {
        var manifest = GuardedManifest();
        var workflow = QueuedBaseline(manifest);
        var last = manifest.Plans[0].Executions[^1].JobId;
        workflow.Observed[1] = workflow.Observed[1] with
        {
            Jobs = workflow.Observed[1].Jobs.Select(job => job.JobId == last ? job with { Status = "completed" } : job).ToArray(),
            Outcomes = [new(last, "completed")]
        };
        Assert.Equal("stopped", (await Tick(manifest, workflow)).Outcome);
        Assert.Empty(workflow.Executed);
    }

    /// <summary>Only a separate operator authorization can resume the stopped chain, and only the lost book is executed.</summary>
    [Fact]
    public async Task GuardedRetryReactivatesOnlyAfterTheNextBookPublishes()
    {
        var manifest = GuardedManifest();
        var workflow = QueuedBaseline(manifest);
        var plan = manifest.Plans[0];
        var first = plan.Executions[0].JobId;
        var current = workflow.Observed[plan.PlanId];
        workflow.Observed[plan.PlanId] = current with { Jobs = [new(first, "running", DateTimeOffset.UnixEpoch), .. current.Jobs.Skip(1)] };
        var stopped = await Tick(manifest, workflow);
        Assert.Equal("stopped", stopped.Outcome);
        Assert.Empty(workflow.Executed);
        var authorization = TestRetryAuthorization(manifest, first);
        var runner = new ChainTickRunner(workflow);
        var wrong = authorization with { CodeSha256 = new string('f', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => runner.RetryAsync(manifest, stopped.State, wrong));
        await Assert.ThrowsAsync<InvalidDataException>(() => runner.RetryAsync(manifest, stopped.State, authorization with { JobId = plan.Executions[1].JobId }));
        Assert.Empty(workflow.RetryAuthorizations);
        var retried = await runner.RetryAsync(manifest, stopped.State, authorization);
        Assert.Equal("active", retried.State.Status);
        Assert.Equal("executed", retried.Outcome);
        Assert.Equal(first, Assert.Single(workflow.Executed));
        Assert.Equal(authorization, Assert.Single(workflow.RetryAuthorizations));
        Assert.Empty(workflow.SubmittedKeys);
        await Assert.ThrowsAsync<InvalidDataException>(() => runner.RetryAsync(manifest, retried.State, authorization));
    }

    /// <summary>Preflight failure cannot advance a stopped plan, and a normal process exit cannot replace ledger publication.</summary>
    [Theory]
    [InlineData(137)]
    [InlineData(0)]
    public async Task GuardedRetryWithoutPublicationDoesNotResumeTheChain(int guardExit)
    {
        var manifest = GuardedManifest();
        var workflow = QueuedBaseline(manifest);
        var plan = manifest.Plans[0];
        var first = plan.Executions[0].JobId;
        var current = workflow.Observed[plan.PlanId];
        workflow.Observed[plan.PlanId] = current with { Jobs = [new(first, "running", DateTimeOffset.UnixEpoch), .. current.Jobs.Skip(1)] };
        workflow.WorkerExitCode = guardExit;
        workflow.PublishWorkerResult = false;
        var state = new ChainState(ChainJson.Hash(manifest), Status: "stopped");
        var runner = new ChainTickRunner(workflow);
        var authorization = TestRetryAuthorization(manifest, first);
        if (guardExit == 0)
            await Assert.ThrowsAsync<InvalidDataException>(() => runner.RetryAsync(manifest, state, authorization));
        else
            Assert.Equal("stopped", (await runner.RetryAsync(manifest, state, authorization)).State.Status);
        Assert.Single(workflow.RetryAuthorizations);
        Assert.Empty(workflow.SubmittedKeys);
    }

    /// <summary>Supplies exact synthetic review values for chain tests that never launch or inspect operational processes.</summary>
    private static GuardedBacktestRetryAuthorization TestRetryAuthorization(ChainManifest manifest, Guid id) =>
        new(1, Guid.NewGuid(), id, Code, ChainJson.Hash(manifest), new(Guid.NewGuid(), 1, "test-owner", DateTimeOffset.UnixEpoch.UtcTicks),
            new string('b', 64), new string('c', 64), new string('d', 64), Path.GetFullPath("archived-stop.json"),
            new string('e', 64), "Synthetic review");

    /// <summary>A previous stop for any other worker must fail even when the approval correctly hashes its archive.</summary>
    [Fact]
    public void GuardedRetry_RequiresArchivedStopFromTheSamePriorAttempt()
    {
        var root = Directory.CreateTempSubdirectory("tf-retained-retry-");
        try
        {
            var manifest = GuardedManifest();
            var plan = manifest.Plans[0];
            var jobId = plan.Executions[0].JobId;
            const int oldPid = 456;
            var worker = manifest.Worker! with { AttemptsRoot = root.FullName, WorkerPath = Path.Combine(root.FullName, "TradingFlow.Web.exe") };
            var roots = manifest.Roots with { DataRoot = root.FullName };
            var codeSha256 = manifest.CodeSha256;
            var id = ChainJson.Hash(new { codeSha256, plan.StartId, plan.FrozenRequestSha256, jobId });
            var outputDirectory = root.CreateSubdirectory(id).FullName;
            var startedAt = DateTimeOffset.UtcNow.AddMinutes(-4);
            var stoppedAtUtc = startedAt.AddMinutes(2);
            File.WriteAllBytes(outputDirectory + ".intent.json", JsonSerializer.SerializeToUtf8Bytes(
                new { codeSha256, plan.StartId, plan.FrozenRequestSha256, jobId, worker, outputDirectory, intendedAtUtc = startedAt }, ChainJson.Options));
            File.WriteAllBytes(outputDirectory + ".exit.json", JsonSerializer.SerializeToUtf8Bytes(
                new { jobId, guardExitCode = 137, finishedAtUtc = stoppedAtUtc.AddSeconds(2), outputDirectory }, ChainJson.Options));
            var argumentsSha256 = GuardedBacktestRetryLaunch.WorkerArgumentsSha256(worker.WorkerPath, jobId);
            var outcome = new { Reason = "process_commit_limit", SupervisorExitCode = 137, WorkerProcessId = oldPid };
            var status = Path.Combine(outputDirectory, "status.jsonl");
            File.WriteAllLines(status,
            [
                JsonSerializer.Serialize(new { atUtc = startedAt.AddSeconds(1), state = "running", workerProcessId = oldPid, argumentsSha256 }),
                JsonSerializer.Serialize(new { atUtc = stoppedAtUtc.AddSeconds(1), state = "terminal", workerProcessId = oldPid,
                    argumentsSha256, reason = outcome.Reason, detail = new { outcome } }),
            ]);
            var archive = Path.Combine(root.FullName, "reviewed-stop.json");
            File.WriteAllBytes(archive, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, stoppedAtUtc, outcome }));
            var authorization = TestRetryAuthorization(manifest, jobId) with
            {
                PriorAttemptId = id,
                PriorStatusSha256 = ResearchStartIdentity.HashFile(status),
                ArchivedStopRecordPath = archive,
                ArchivedStopRecordSha256 = ResearchStartIdentity.HashFile(archive),
            };
            GuardedChainWorker.RequirePriorEvidence(worker, roots, plan, authorization, oldPid);
            File.WriteAllBytes(archive, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, stoppedAtUtc,
                outcome = new { outcome.Reason, outcome.SupervisorExitCode, WorkerProcessId = oldPid + 1 } }));
            var other = authorization with { ArchivedStopRecordSha256 = ResearchStartIdentity.HashFile(archive) };
            Assert.Throws<InvalidDataException>(() => GuardedChainWorker.RequirePriorEvidence(worker, roots, plan, other, oldPid));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>A completely fresh baseline uses ordinary saved-plan admission with its explicit stable key.</summary>
    [Fact]
    public async Task FreshBaselineAdmitsNormallyBeforeAnyExecution()
    {
        var original = GuardedManifest();
        var manifest = original with { Plans = [original.Plans[0] with { StartKey = "fresh reviewed baseline", BindingSha256 = null }, .. original.Plans.Skip(1)] };
        var workflow = new FakeWorkflow();
        Assert.Equal("submitted", (await Tick(manifest, workflow)).Outcome);
        Assert.Single(workflow.SubmittedKeys);
        Assert.Empty(workflow.Executed);
    }

    [Fact]
    public void OnlyAnUnownedSupervisorStopPreventsPlanAdmission()
    {
        var root = Directory.CreateTempSubdirectory("tradingflow-stop-test-");
        try
        {
            var roots = new ChainRoots(root.FullName, root.FullName, root.FullName, root.FullName, "unused", "unused");
            GuardedChainWorker.RequireNoAbandonedStop(roots);
            var folder = root.CreateSubdirectory("research");
            var path = Path.Combine(folder.FullName, "worker-memory.stop.json");
            using (var supervisor = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
                GuardedChainWorker.RequireNoAbandonedStop(roots);
            Assert.Throws<InvalidDataException>(() => GuardedChainWorker.RequireNoAbandonedStop(roots));
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void GuardValidationRejectsChangedManagedSupervisorBeforeCreatingIntent()
    {
        var root = Directory.CreateTempSubdirectory("tradingflow-guard-binding-");
        try
        {
            var guard = Path.Combine(root.FullName, "TradingFlow.ResearchWorkerGuard.exe");
            var assembly = Path.ChangeExtension(guard, ".dll");
            var site = Path.Combine(root.FullName, "TradingFlow.Web.exe");
            foreach (var path in new[] { guard, assembly, site, Path.Combine(root.FullName, "TradingFlow.slnx") })
                File.WriteAllText(path, "fixture");
            var hash = TradingFlow.Domain.Research.ResearchStartIdentity.HashFile(guard);
            var worker = new ChainWorker(guard, hash, site, root.FullName, root.FullName, hash);
            var roots = new ChainRoots(root.FullName, root.FullName, root.FullName, root.FullName,
                Path.Combine(root.FullName, "trials.db"), Path.Combine(root.FullName, "reviews.json"));
            GuardedChainWorker.Validate(worker, roots);
            File.AppendAllText(assembly, "changed");
            Assert.Throws<InvalidDataException>(() => GuardedChainWorker.Validate(worker, roots));
            Assert.Empty(root.GetFiles("*.intent.json"));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Paths containing spaces stay individual argv entries and the worker receives only one exact job ID.</summary>
    [Fact]
    public void GuardArgumentsPinLatchAndWorkerWithoutShellExpansion()
    {
        var worker = new ChainWorker(@"C:\guard path\guard.exe", Code, @"C:\site path\TradingFlow.Web.exe", @"C:\site path", @"C:\attempt path");
        var roots = new ChainRoots(@"C:\site path", "repo", @"V:\operator data", "cache", "registry", "reviews");
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var info = GuardedChainWorker.StartInfo(worker, roots, id, @"C:\attempt path\one");
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(roots.DataRoot, info.Environment["TRADINGFLOW_DATA_ROOT"]);
        Assert.Equal(roots.CacheRoot, info.Environment["TRADINGFLOW_CACHE_ROOT"]);
        Assert.Equal(roots.RegistryPath, info.Environment["Research__RegistryPath"]);
        Assert.Equal(roots.ReviewsPath, info.Environment["Research__ReviewsPath"]);
        Assert.Equal("false", info.Environment["TRADINGFLOW_UI_TEST_MODE"]);
        Assert.Equal(new[] { "run", "--output-directory", @"C:\attempt path\one", "--stop-latch",
            Path.Combine(roots.DataRoot, "research", "worker-memory.stop.json"), "--working-directory", worker.WorkingDirectory,
            "--", worker.WorkerPath, "--run-backtest-job", id.ToString("D") }, info.ArgumentList);
    }
}
