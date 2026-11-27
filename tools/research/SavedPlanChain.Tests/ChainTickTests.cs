using TradingFlow.SavedPlanChain;
using Xunit;

namespace TradingFlow.SavedPlanChain.Tests;

public sealed class ChainTickTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 10, 31, 4, 0, 0, TimeSpan.Zero);
    private static readonly string Code = new('a', 64);
    private static readonly string Binding = new('b', 64);

    // Use separate execution IDs per portfolio, including the last portfolio in each plan.
    private static ChainPlan MakePlan(int number)
    {
        var jobs = Enumerable.Range(1, 10).Select(i =>
            new ChainExecution(Guid.Parse($"{number:x8}-0000-0000-0000-{i:x12}"), [$"variant-{i}"])).ToArray();
        return new(number, new string((char)('0' + number), 64), $"saved-plan-{number}",
            new string((char)('c' + number), 64), Cutoff, jobs,
            number == 1 ? null : $"stable-plan-{number}", number == 1 ? Binding : null);
    }

    // Supply three reviewed synthetic plans. The adapter never opens an operator file.
    private static ChainManifest MakeManifest() => new(Code,
        new("bin", "repo", "data", "cache", "registry", "reviews"), [MakePlan(1), MakePlan(2), MakePlan(3)]);

    private sealed class FakeWorkflow : IChainWorkflow
    {
        public Dictionary<long, ChainPlanInspection> Observed { get; } = [];
        public List<string?> SubmittedKeys { get; } = [];
        public bool Capacity { get; set; } = true;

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
