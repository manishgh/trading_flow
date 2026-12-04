using TradingFlow.Domain.Jobs;
using TradingFlow.SavedPlanChain;
using Xunit;

namespace TradingFlow.SavedPlanChain.Tests;

public sealed partial class ChainTickTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 10, 31, 4, 0, 0, TimeSpan.Zero);
    private static readonly string Code = new('a', 64);
    private static readonly string Binding = new('b', 64);

    // Use separate execution IDs per portfolio, including the last portfolio in each plan.
    private static ChainPlan MakePlan(int number)
    {
        var jobs = Enumerable.Range(1, 10).Select(i =>
            new ChainExecution(Guid.Parse($"{number:x8}-0000-0000-0000-{i:x12}"), [$"variant-{i}"])).ToArray();
        return new(number, ChainJson.Hash("synthetic-plan-" + number), $"saved-plan-{number}",
            ChainJson.Hash("synthetic-request-" + number), Cutoff, jobs,
            number == 1 ? null : $"stable-plan-{number}", number == 1 ? Binding : null);
    }

    // Supply reviewed synthetic plans of the requested chain length without opening operator files.
    private static ChainManifest MakeManifest(int plans = 3) => new(Code,
        new("bin", "repo", "data", "cache", "registry", "reviews"), Enumerable.Range(1, plans).Select(MakePlan).ToArray());

    private sealed class FakeWorkflow : IChainWorkflow
    {
        public Dictionary<long, ChainPlanInspection> Observed { get; } = [];
        public List<string?> SubmittedKeys { get; } = [];
        public bool Capacity { get; set; } = true;
        public List<Guid> Executed { get; } = [];
        public List<GuardedBacktestRetryAuthorization> RetryAuthorizations { get; } = [];
        public int WorkerExitCode { get; set; }
        public bool PublishWorkerResult { get; set; } = true;

        /// <summary>Completes only the requested synthetic book and independently controls canonical publication.</summary>
        public Task<int> ExecuteAsync(ChainPlan plan, Guid jobId, CancellationToken token)
        {
            Executed.Add(jobId);
            if (WorkerExitCode != 0) return Task.FromResult(WorkerExitCode);
            var current = Observed[plan.PlanId];
            Observed[plan.PlanId] = current with
            {
                Jobs = current.Jobs.Select(job => job.JobId == jobId ? job with { Status = "completed" } : job).ToArray(),
                Outcomes = PublishWorkerResult ? [.. current.Outcomes ?? [], new(jobId, "completed")] : current.Outcomes
            };
            return Task.FromResult(0);
        }

        /// <summary>Completes only the selected books and exposes native failure or withheld research outcomes to reconciliation.</summary>
        public async Task<int> ExecuteBatchAsync(ChainManifest chain, ChainBatchSelection selection, CancellationToken token)
        {
            foreach (var book in selection.Books)
            {
                var plan = chain.Plans.Single(plan => plan.Executions.Any(item => item.JobId == book.JobId));
                if (Observed[plan.PlanId].Outcomes?.Any(item => item.JobId == book.JobId && item.Status == "completed") == true)
                    continue;
                if (book.Retry is not null) RetryAuthorizations.Add(book.Retry);
                var exit = await ExecuteAsync(plan, book.JobId, token);
                if (exit != 0) return exit;
            }
            return 0;
        }

        /// <summary>Records the explicit retry separately from normal scheduler work.</summary>
        public Task<int> ExecuteRetryAsync(ChainPlan plan, GuardedBacktestRetryAuthorization authorization, CancellationToken token)
        {
            RetryAuthorizations.Add(authorization);
            return ExecuteAsync(plan, authorization.JobId, token);
        }

        // Produce a snapshot with each queue job and each ledger result independently controllable.
        public static ChainPlanInspection Snapshot(ChainPlan plan, string? state)
        {
            var statuses = plan.Executions.Select(e => new ChainJobStatus(e.JobId, "completed")).ToArray();
            return new(plan.PlanSha256, plan.StartId, plan.FrozenRequestSha256, Code, plan.ObservationCutoffUtc,
                plan.Executions, state is null ? [] : statuses, state, state is null ? null : Binding,
                state is null ? [] : statuses);
        }

        // Keep deployment checks isolated from the state-machine tests.
        public Task ValidateEnvironmentAsync(ChainManifest manifest, CancellationToken token) => Task.CompletedTask;

        // Return a fresh unsubmitted inspection until normal admission records the stable key.
        public Task<ChainPlanInspection> InspectAsync(ChainPlan plan, CancellationToken token) =>
            Task.FromResult(Observed.GetValueOrDefault(plan.PlanId) ?? Snapshot(plan, null));

        // Expose queue backpressure independently of predecessor completion.
        public Task<bool> HasCapacityAsync(int requiredJobs, CancellationToken token) => Task.FromResult(Capacity);

        // Simulate the durable queue commit happening before the caller can save its receipt.
        public Task StartAsync(ChainPlan plan, CancellationToken token)
        {
            SubmittedKeys.Add(plan.StartKey);
            var admitted = Snapshot(plan, "Admitted");
            Observed.Add(plan.PlanId, admitted with
            {
                Jobs = admitted.Jobs.Select(j => j with { Status = "queued" }).ToArray(),
                Outcomes = []
            });
            return Task.CompletedTask;
        }
    }

    // Drive one scheduler invocation with a brand-new state object by default.
    private static Task<ChainTickResult> Tick(ChainManifest manifest, FakeWorkflow flow, ChainState? state = null) =>
        new ChainTickRunner(flow).TickAsync(manifest, state ?? new ChainState(ChainJson.Hash(manifest)));

    [Fact]
    public async Task LastRunningPortfolioPreventsNextBatch()
    {
        var manifest = MakeManifest();
        var flow = new FakeWorkflow();
        var baseline = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        flow.Observed[1] = baseline with
        {
            Jobs = [.. baseline.Jobs.SkipLast(1), baseline.Jobs[^1] with { Status = "running" }],
            Outcomes = baseline.Outcomes!.SkipLast(1).ToArray()
        };
        var result = await Tick(manifest, flow);
        Assert.Equal("active", result.State.Status);
        Assert.Empty(flow.SubmittedKeys);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("interrupted")]
    public async Task FailedPredecessorPermanentlyStopsSuccessors(string status)
    {
        var manifest = MakeManifest();
        var flow = new FakeWorkflow();
        var baseline = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        flow.Observed[1] = baseline with { Jobs = [.. baseline.Jobs.SkipLast(1), baseline.Jobs[^1] with { Status = status }] };
        var stopped = await Tick(manifest, flow);
        Assert.Equal("stopped", stopped.State.Status);
        var restarted = await Tick(manifest, flow, stopped.State);
        Assert.Equal("stopped", restarted.State.Status);
        Assert.Empty(flow.SubmittedKeys);
    }

    [Fact]
    public async Task MissingLedgerOutcomeWaitsForPublication()
    {
        var manifest = MakeManifest();
        var flow = new FakeWorkflow();
        var baseline = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        flow.Observed[1] = baseline with { Outcomes = baseline.Outcomes!.SkipLast(1).ToArray() };
        Assert.Equal("active", (await Tick(manifest, flow)).State.Status);
        Assert.Empty(flow.SubmittedKeys);
    }

    [Fact]
    public async Task LostAdmissionReceiptRecoversOriginalJobsAndOrdersAllBatches()
    {
        var manifest = MakeManifest();
        var flow = new FakeWorkflow { Capacity = false };
        flow.Observed[1] = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        var waiting = await Tick(manifest, flow);
        Assert.Equal("active", waiting.State.Status);
        Assert.Empty(flow.SubmittedKeys);
        flow.Capacity = true;
        await Tick(manifest, flow, waiting.State);
        Assert.Equal(["stable-plan-2"], flow.SubmittedKeys);
        var recovered = await Tick(manifest, flow, waiting.State);
        Assert.Equal(["stable-plan-2"], flow.SubmittedKeys);
        flow.Observed[2] = FakeWorkflow.Snapshot(manifest.Plans[1], "Admitted");
        var last = await Tick(manifest, flow, recovered.State);
        Assert.Equal(["stable-plan-2", "stable-plan-3"], flow.SubmittedKeys);
        flow.Observed[3] = FakeWorkflow.Snapshot(manifest.Plans[2], "Admitted");
        var done = await Tick(manifest, flow, last.State);
        Assert.Equal("complete", done.State.Status);
        Assert.Equal("complete", (await Tick(manifest, flow, done.State)).State.Status);
        Assert.Equal(2, flow.SubmittedKeys.Count);
    }

    /// <summary>Extends the existing sequence to six exact plans while keeping one submission per tick and stable crash recovery keys.</summary>
    [Fact]
    public async Task SixPlans_KeepSequentialAdmissionAndNeverReplaySuccessors()
    {
        var manifest = MakeManifest(6);
        var tailCutoff = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
        manifest = manifest with { Plans = manifest.Plans.Select((plan, index) => index >= 3
            ? plan with { ObservationCutoffUtc = tailCutoff } : plan).ToArray() };
        var flow = new FakeWorkflow();
        flow.Observed[1] = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        var state = new ChainState(ChainJson.Hash(manifest));
        for (var index = 1; index < manifest.Plans.Count; index++)
        {
            var beforeSubmission = state;
            var submitted = await Tick(manifest, flow, state);
            Assert.Equal("submitted", submitted.Outcome);
            Assert.Equal(manifest.Plans[index].PlanId, submitted.SubmittedPlanId);
            Assert.Equal(index, flow.SubmittedKeys.Count);
            var recovered = await Tick(manifest, flow, beforeSubmission);
            Assert.Equal("waiting", recovered.Outcome);
            Assert.Equal(index, flow.SubmittedKeys.Count);
            var current = manifest.Plans[index];
            var completed = FakeWorkflow.Snapshot(current, "Admitted");
            flow.Observed[current.PlanId] = completed with { Outcomes = completed.Outcomes!.SkipLast(1).ToArray() };
            Assert.Equal("waiting", (await Tick(manifest, flow, recovered.State)).Outcome);
            Assert.Equal(index, flow.SubmittedKeys.Count);
            flow.Observed[current.PlanId] = completed;
            state = recovered.State;
        }
        var finished = await Tick(manifest, flow, state);
        Assert.Equal("complete", finished.Outcome);
        Assert.Equal(6, finished.State.CurrentPlanIndex);
        Assert.Equal(Enumerable.Range(2, 5).Select(number => "stable-plan-" + number), flow.SubmittedKeys);
        Assert.Equal("complete", (await Tick(manifest, flow, finished.State)).Outcome);
        Assert.Equal(5, flow.SubmittedKeys.Count);
    }

    /// <summary>Preserves legacy three-plan manifests and permits a positive successor count without a second chain workflow.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    public void Manifest_AcceptsPositiveSuccessorCounts(int plans)
    {
        var manifest = MakeManifest(plans);
        ChainTickRunner.ValidateManifest(manifest, new(ChainJson.Hash(manifest)));
    }

    /// <summary>A baseline alone is not a chain and cannot silently become a completed scheduling request.</summary>
    [Fact]
    public void Manifest_RejectsMissingSuccessors()
    {
        var manifest = MakeManifest(1);
        Assert.Throws<InvalidDataException>(() => ChainTickRunner.ValidateManifest(manifest, new(ChainJson.Hash(manifest))));
    }

    /// <summary>A changed cutoff on an October successor stops the entire chain before any normal admission call.</summary>
    [Fact]
    public async Task SixPlans_ChangedTailCutoffStopsBeforeAdmission()
    {
        var manifest = MakeManifest(6);
        var flow = new FakeWorkflow();
        var tail = FakeWorkflow.Snapshot(manifest.Plans[3], null);
        flow.Observed[4] = tail with { ObservationCutoffUtc = Cutoff.AddDays(1) };
        flow.Observed[1] = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        Assert.Equal("stopped", (await Tick(manifest, flow)).Outcome);
        Assert.Empty(flow.SubmittedKeys);
    }

    /// <summary>Old seed entries retain their JSON hash and shared cutoff; new entries may explicitly pin a different UTC cutoff.</summary>
    [Fact]
    public void SeedPlan_PerPlanCutoffPreservesLegacyFallbackAndSerialization()
    {
        var legacy = new ChainSeedPlan(4, Code, "stable-tail-key");
        Assert.Equal(Cutoff, legacy.ResolveObservationCutoff(Cutoff));
        Assert.Equal(ChainJson.Hash(new { legacy.PlanId, legacy.PlanSha256, legacy.StartKey, legacy.StartId, legacy.BindingSha256 }), ChainJson.Hash(legacy));
        var octoberCutoff = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
        var tailored = legacy with { ObservationCutoffUtc = octoberCutoff };
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tailored, ChainJson.Options);
        var reopened = System.Text.Json.JsonSerializer.Deserialize<ChainSeedPlan>(json, ChainJson.Options)!;
        Assert.Equal(octoberCutoff, reopened.ResolveObservationCutoff(Cutoff));
        Assert.Throws<InvalidDataException>(() => (tailored with { ObservationCutoffUtc = octoberCutoff.ToOffset(TimeSpan.FromHours(1)) }).ResolveObservationCutoff(Cutoff));
        Assert.Throws<InvalidDataException>(() => legacy.ResolveObservationCutoff(default));
    }

    /// <summary>Wishlist membership is insufficient to arm a diagnostic; the preflight identifies its saved plan without granting anything.</summary>
    [Fact]
    public void DiagnosticPreflight_RefusesUnfrozenWishlistVariants()
    {
        var refused = Assert.Throws<InvalidDataException>(() => ChainAdmissionPreflight.RequireFrozenInputs(456, [true, false]));
        Assert.Contains("456", refused.Message, StringComparison.Ordinal);
        Assert.Contains("inactive seed", refused.Message, StringComparison.Ordinal);
        Assert.Contains("no start was reserved", refused.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => ChainAdmissionPreflight.RequireFrozenInputs(456, []));
        ChainAdmissionPreflight.RequireFrozenInputs(456, [true, true]);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("code")]
    [InlineData("cutoff")]
    [InlineData("binding")]
    [InlineData("foreign")]
    [InlineData("missing")]
    [InlineData("duplicate-outcome")]
    public async Task ChangedBaselineEvidenceStopsTheChain(string change)
    {
        var manifest = MakeManifest();
        var flow = new FakeWorkflow();
        var baseline = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        flow.Observed[1] = change switch
        {
            "hash" => baseline with { PlanSha256 = new string('e', 64) },
            "code" => baseline with { CodeSha256 = new string('f', 64) },
            "cutoff" => baseline with { ObservationCutoffUtc = Cutoff.AddTicks(1) },
            "binding" => baseline with { BindingSha256 = new string('d', 64) },
            "foreign" => baseline with { Jobs = [.. baseline.Jobs.SkipLast(1), new(Guid.NewGuid(), "completed")] },
            "duplicate-outcome" => baseline with { Outcomes = [.. baseline.Outcomes!.SkipLast(1), baseline.Outcomes![0]] },
            _ => baseline with { Jobs = baseline.Jobs.SkipLast(1).ToArray() }
        };
        Assert.Equal("stopped", (await Tick(manifest, flow)).State.Status);
        Assert.Empty(flow.SubmittedKeys);
    }

    [Fact]
    public async Task VanishedSuccessorJobsNeverRunAgain()
    {
        var manifest = MakeManifest();
        var flow = new FakeWorkflow();
        flow.Observed[1] = FakeWorkflow.Snapshot(manifest.Plans[0], "Admitted");
        flow.Observed[2] = FakeWorkflow.Snapshot(manifest.Plans[1], "Admitted") with { Jobs = [] };
        var result = await Tick(manifest, flow);
        Assert.Equal("stopped", result.State.Status);
        Assert.Empty(flow.SubmittedKeys);
    }

    [Fact]
    public async Task DeferredReleaseRequiresCompletedPinnedPredecessorAndRecoversFirstStart()
    {
        var folder = Directory.CreateTempSubdirectory("chain-handoff-");
        try
        {
            var path = Path.Combine(folder.FullName, "before.json");
            var before = MakeManifest();
            ChainStateStore.Create(path, before);
            var hash = ChainJson.Hash(before);
            var original = MakeManifest();
            var after = original with
            {
                Plans = [original.Plans[0] with { StartKey = "first-after-release", BindingSha256 = null }, .. original.Plans.Skip(1)],
                After = new(path, hash)
            };
            var flow = new FakeWorkflow();
            ChainStateStore.Save(path, new(hash));
            Assert.Equal("waiting", (await Tick(after, flow)).Outcome);
            ChainStateStore.Save(path, new(hash, Status: "stopped", Detail: "failed job"));
            Assert.Equal("stopped", (await Tick(after, flow)).Outcome);
            ChainStateStore.Save(path, new(hash, 3, "complete"));
            Assert.Equal("stopped", (await Tick(after, flow)).Outcome);
            Assert.Empty(flow.SubmittedKeys);
            ChainStateStore.Save(path, new(hash, 3, "complete", Bindings: before.Plans.ToDictionary(p => p.StartId, _ => Binding)));
            Assert.Equal("submitted", (await Tick(after, flow)).Outcome);
            Assert.Equal("waiting", (await Tick(after, flow)).Outcome);
            Assert.Equal(["first-after-release"], flow.SubmittedKeys);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExclusiveProcessLockAndAtomicStateSurviveRestart()
    {
        var directory = Directory.CreateTempSubdirectory("saved-plan-chain-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "synthetic-chain.json");
            var manifest = MakeManifest();
            using (ChainStateStore.Lock(path))
            {
                Assert.Throws<IOException>(() => ChainStateStore.Lock(path).Dispose());
                ChainStateStore.Create(path, manifest);
                Assert.Throws<IOException>(() => ChainStateStore.Create(path, manifest));
                ChainStateStore.Save(path, new(ChainJson.Hash(manifest)));
                ChainStateStore.Save(path, new(ChainJson.Hash(manifest), 1, Detail: "second batch admitted"));
            }
            using var secondOwner = ChainStateStore.Lock(path);
            Assert.Equal(ChainJson.Hash(manifest), ChainJson.Hash(ChainStateStore.Read<ChainManifest>(path)));
            Assert.Equal(1, ChainStateStore.Read<ChainState>(path + ".state.json").CurrentPlanIndex);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
