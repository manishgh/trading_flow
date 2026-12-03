using System.Text;
using Moq;
using TradingFlow.Application.Jobs;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;

namespace TradingFlow.Tests;

public sealed partial class SavedPlanDiagnosticAdmissionTests
{
    private static readonly DateTimeOffset From = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Code = ResearchStartIdentity.HashText("diagnostic test binaries");
    private static readonly string Plan = ResearchStartIdentity.HashText("exact immutable synthetic saved plan");

    /// <summary>A separate exact opt-in registers real trials but retains unfrozen facts, original refusal history and worker/result requirements.</summary>
    [Fact]
    public async Task RetrospectiveWishlist_RequiresExactOptInAndKeepsHonestWorkerAndOutcomeFacts()
    {
        using var owner = new TemporaryFolder();
        var original = RetrospectiveRequest("retrospective-refusal");
        var refused = await Registry(owner, Approval()).ReserveStartAsync(original, default);
        Assert.Equal(ResearchStartState.Refused, refused.State);
        var registry = Registry(owner, Approval() with { AllowRetrospectiveWishlist = true });
        Assert.Equal(ResearchStartState.Refused, (await registry.ReserveStartAsync(original, default)).State);
        var request = RetrospectiveRequest("retrospective-new-key");
        var accepted = await registry.ReserveStartAsync(request, default);
        Assert.True(accepted.Binding.RetrospectiveWishlist);
        Assert.True(accepted.Binding.SavedPlanDiagnostic);
        Assert.False(accepted.Binding.DiagnosticReplay);
        Assert.All(accepted.Binding.Request.Variants, variant => Assert.False(variant.DatasetEvidenceFrozen));
        var job = Assert.Single(await JobsAsync(owner, request));
        await registry.FreezeQueueJobsAsync(request.StartId, [job], default);
        var worker = await registry.RequireQueueAdmissionAsync(job, Code, default);
        Assert.Equal(Cutoff, worker.ObservationCutoffUtc);
        Assert.Equal(Plan, worker.RetrospectiveWishlist!.PlanSha256);
        Assert.Equal(request.Executions.Keys, worker.RetrospectiveWishlist.ExecutionIds);
        await registry.RecordExecutionResultAsync(request.StartId, new(job.Id.ToString("N"), "cancelled", Cutoff), default);
        var ledger = await registry.ReadLedgerAsync(default);
        Assert.Equal("false", Assert.Single(ledger.Trials).Trial.Formulas["dataset_evidence_frozen"]);
        var recorded = Assert.Single(ledger.Starts.Single(entry => entry.Start.Binding.Request.StartId == request.StartId).Executions);
        Assert.True(recorded.RetrospectiveWishlist);
        var retry = await Registry(owner).ReserveStartAsync(request, default);
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(accepted.Binding), EvidenceCanonicalJson.ComputeSha256(retry.Binding));
        Assert.Single(ledger.Trials);
    }

    /// <summary>Explicit retrospective permission cannot be reused for another hash, cutoff, route or silently frozen input representation.</summary>
    [Theory]
    [InlineData("hash")]
    [InlineData("cutoff")]
    [InlineData("snapshot")]
    [InlineData("frozen")]
    [InlineData("route")]
    public async Task RetrospectiveWishlist_RejectsChangedScope(string change)
    {
        using var owner = new TemporaryFolder();
        var request = RetrospectiveRequest("retrospective-" + change);
        var review = Approval() with { AllowRetrospectiveWishlist = true };
        request = change switch
        {
            "hash" => request with { RequestSha256 = Code },
            "route" => request with { StartId = ResearchStartIdentity.StartId("web-backtest", "direct") },
            "snapshot" => request with { Variants = [request.Variants[0] with { DatasetIds = ["discovery-snapshot:not-an-id"] }] },
            "frozen" => request with { Variants = [request.Variants[0] with { DatasetEvidenceFrozen = true }] },
            _ => request
        };
        if (change == "cutoff") review = review with { ObservationCutoffUtc = Cutoff.AddTicks(1) };
        var registry = Registry(owner, review);
        Assert.Equal(ResearchStartState.Refused, (await registry.ReserveStartAsync(request, default)).State);
        Assert.Empty((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Original review records keep their exact canonical bytes when the new opt-in is absent.</summary>
    [Fact]
    public void RetrospectiveOptIn_DefaultDoesNotChangeLegacyReviewHash()
    {
        var review = Approval();
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(new { review.PlanSha256, review.ReviewReference, review.ObservationCutoffUtc }),
            EvidenceCanonicalJson.ComputeSha256(review));
    }

    /// <summary>The registry does not accept a completed retrospective result that omits its source/membership proof.</summary>
    [Fact]
    public async Task RetrospectiveResult_RequiresBoundProvenanceBeforeCanonicalPublication()
    {
        using var owner = new TemporaryFolder();
        var request = RetrospectiveRequest("result-proof");
        var registry = Registry(owner, Approval() with { AllowRetrospectiveWishlist = true });
        await registry.ReserveStartAsync(request, default);
        var job = Assert.Single(await JobsAsync(owner, request));
        await registry.FreezeQueueJobsAsync(request.StartId, [job], default);
        job.Status = "completed";
        job.ResultReference = Path.Combine(owner.Path, "unproved-result.json");
        await File.WriteAllTextAsync(job.ResultReference, "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.RecordQueueResultAsync(job, null, default));
        var ledger = await registry.ReadLedgerAsync(default);
        Assert.Empty(Assert.Single(ledger.Starts).Executions);
        Assert.Empty(Assert.Single(ledger.Trials).Results);
    }

    /// <summary>The existing deployment file loader discovers the new grant without accepting a public request mode.</summary>
    [Fact]
    public async Task DeploymentReviewFile_LoadsExactSavedPlanApproval()
    {
        using var owner = new TemporaryFolder();
        var reviewsPath = Path.Combine(owner.Path, "reviews.json");
        await File.WriteAllBytesAsync(reviewsPath, EvidenceCanonicalJson.SerializeToUtf8Bytes(new ResearchAdmissionReviews([], [], [Approval()])));
        var registry = SqliteResearchTrialRegistry.OpenLocal(owner.Path, Path.Combine(owner.Path, "registry.db"), reviewsPath);
        var start = await registry.ReserveStartAsync(Request("deployment-file"), default);
        Assert.Equal(ResearchStartState.Pending, start.State);
        Assert.True(start.Binding.SavedPlanDiagnostic);
        Assert.Single(start.Binding.Trials);
    }

    /// <summary>First-run diagnostics allocate actual family attempts, fence workers, and label terminal trial/result evidence.</summary>
    [Fact]
    public async Task ExactApproval_RegistersRealTrialsAndLabelsCanonicalOutcomes()
    {
        using var owner = new TemporaryFolder();
        var request = Request("approved", variants: 2);
        var registry = Registry(owner, Approval());
        var admitted = await registry.ReserveStartAsync(request, default);
        Assert.Equal(ResearchStartState.Pending, admitted.State);
        Assert.True(admitted.Binding.SavedPlanDiagnostic);
        Assert.False(admitted.Binding.DiagnosticReplay);
        Assert.Equal(Cutoff, admitted.Binding.ProtectedObservationStartUtc);
        Assert.Equal(new[] { 1, 2 }, admitted.Binding.Trials.Select(trial => trial.FamilyOrdinal));
        var jobs = await JobsAsync(owner, request);
        await registry.FreezeQueueJobsAsync(request.StartId, jobs, default);
        foreach (var job in jobs)
        {
            Assert.Equal(Cutoff, await registry.RequireQueueJobAsync(job, Code, default));
            var resultPath = Path.Combine(owner.Path, job.Id.ToString("N") + "-result.json");
            await File.WriteAllTextAsync(resultPath, "synthetic diagnostic result");
            job.Status = "completed";
            job.ResultReference = resultPath;
            job.FinishedAt = Cutoff.AddMinutes(1);
            await registry.RecordQueueResultAsync(job, null, default);
            await registry.RecordQueueResultAsync(job, null, default);
        }
        var ledger = await Registry(owner).ReadLedgerAsync(default);
        Assert.Equal(2, ledger.Trials.Count);
        Assert.All(ledger.Trials, trial => {
            Assert.Equal("true", trial.Trial.Formulas["research_only_diagnostic"]);
            Assert.Equal("synthetic exact-plan approval", trial.Trial.Formulas["diagnostic_review_reference"]);
            Assert.Equal(ResearchHoldoutState.Unopened, trial.Trial.HoldoutState);
            Assert.Null(trial.HoldoutState);
            var result = Assert.Single(trial.Results);
            Assert.Equal(1m, result.Metrics["research_only_diagnostic"]);
            Assert.False(result.Metrics.ContainsKey("passed"));
        });
        Assert.All(Assert.Single(ledger.Starts).Executions, outcome => Assert.True(outcome.SavedPlanDiagnostic));
        Assert.Equal(2, ledger.Starts[0].Executions.Count);
    }

    /// <summary>A request label cannot expand exact deployment permission to another plan, route, kind or observation window.</summary>
    [Theory]
    [InlineData("different-plan")]
    [InlineData("direct-start")]
    [InlineData("optimization")]
    [InlineData("signal-study")]
    [InlineData("unfrozen-inputs")]
    [InlineData("empty-datasets")]
    [InlineData("empty-partitions")]
    [InlineData("holdout")]
    [InlineData("embargo")]
    [InlineData("past-cutoff")]
    [InlineData("non-utc-cutoff")]
    [InlineData("future-cutoff")]
    [InlineData("empty-review")]
    [InlineData("unbounded-cutoff")]
    [InlineData("no-approval")]
    public async Task ChangedOrUnapprovedRequest_IsRefusedWithoutTrials(string change)
    {
        using var owner = new TemporaryFolder();
        var request = Request(change);
        var approval = Approval();
        var variant = request.Variants[0];
        request = change switch
        {
            "different-plan" => request with { RequestSha256 = ResearchStartIdentity.HashText("changed saved plan") },
            "direct-start" => request with { StartId = ResearchStartIdentity.StartId("web-backtest", change) },
            "optimization" => request with { Kind = ResearchStartKind.Optimization },
            "signal-study" => request with { Kind = ResearchStartKind.SignalStudy },
            "unfrozen-inputs" => request with { Variants = [variant with { DatasetEvidenceFrozen = false }] },
            "empty-datasets" => request with { Variants = [variant with { DatasetIds = [] }] },
            "empty-partitions" => request with { Variants = [variant with { Partitions = [] }] },
            "holdout" or "embargo" => request with { Variants = [variant with {
                Partitions = [new(change, From, Cutoff, TimeSpan.Zero)] }] },
            "past-cutoff" => request with { Variants = [variant with {
                Partitions = [new("development", From, Cutoff.AddTicks(1), TimeSpan.Zero)] }] },
            _ => request
        };
        approval = change switch
        {
            "non-utc-cutoff" => approval with { ObservationCutoffUtc = Cutoff.ToOffset(TimeSpan.FromHours(1)) },
            "future-cutoff" => approval with { ObservationCutoffUtc = DateTimeOffset.UtcNow.AddYears(1) },
            "empty-review" => approval with { ReviewReference = " " },
            "unbounded-cutoff" => approval with { ObservationCutoffUtc = default },
            _ => approval
        };
        var registry = Registry(owner, change == "no-approval" ? null : approval);
        var refused = await registry.ReserveStartAsync(request, default);
        Assert.Equal(ResearchStartState.Refused, refused.State);
        Assert.False(refused.Binding.SavedPlanDiagnostic);
        Assert.False(refused.Binding.DiagnosticReplay);
        Assert.Empty(refused.Binding.Trials);
        Assert.Null(refused.Binding.ProtectedObservationStartUtc);
        Assert.Empty((await registry.ReadLedgerAsync(default)).Trials);
        Assert.Empty(await registry.ReadQueueJobsAsync(request.StartId, default));
    }

    /// <summary>Adding permission never rewrites a refusal; only a fresh key reserves the one allowed run.</summary>
    [Fact]
    public async Task OldRefusalSurvivesAndFreshKeyConsumesApprovalOnce()
    {
        using var owner = new TemporaryFolder();
        var refusedRequest = Request("old-refusal");
        var old = await Registry(owner).ReserveStartAsync(refusedRequest, default);
        var registry = Registry(owner, Approval());
        var refusedRetry = await registry.ReserveStartAsync(refusedRequest, default);
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(old.Binding), EvidenceCanonicalJson.ComputeSha256(refusedRetry.Binding));
        Assert.Equal(ResearchStartState.Refused, refusedRetry.State);
        var fresh = Request("fresh-key");
        var admitted = await registry.ReserveStartAsync(fresh, default);
        Assert.Equal(ResearchStartState.Pending, admitted.State);
        await registry.SetStartStateAsync(fresh.StartId, ResearchStartState.Interrupted, "synthetic interruption", default);
        var retry = await Registry(owner).ReserveStartAsync(fresh, default);
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(admitted.Binding), EvidenceCanonicalJson.ComputeSha256(retry.Binding));
        Assert.Equal(Cutoff, retry.Binding.ProtectedObservationStartUtc);
        var repeated = await registry.ReserveStartAsync(Request("another-fresh-key"), default);
        Assert.Equal(ResearchStartState.Refused, repeated.State);
        Assert.Contains(fresh.StartId, repeated.Reason!, StringComparison.Ordinal);
        Assert.Single((await registry.ReadLedgerAsync(default)).Trials);
        await Assert.ThrowsAsync<IdempotencyKeyConflictException>(() => registry.ReserveStartAsync(
            fresh with { CodeSha256 = Plan }, default));
    }

    /// <summary>The immediate reservation transaction prevents distinct concurrent keys from spending one approval twice.</summary>
    [Fact]
    public async Task ConcurrentFreshKeys_ReserveOnlyOneTrial()
    {
        using var owner = new TemporaryFolder();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(index => Task.Run(() =>
            Registry(owner, Approval()).ReserveStartAsync(Request("concurrent-" + index), default))));
        var accepted = Assert.Single(attempts, start => start.State == ResearchStartState.Pending);
        Assert.All(attempts.Where(start => start.State == ResearchStartState.Refused), start =>
            Assert.Contains(accepted.Binding.Request.StartId, start.Reason!, StringComparison.Ordinal));
        Assert.Equal(5, attempts.Count(start => start.State == ResearchStartState.Refused));
        Assert.Single((await Registry(owner).ReadLedgerAsync(default)).Trials);
    }

    /// <summary>An enqueue timeout keeps the exact prepared job and cutoff; retry cannot prepare or enqueue a second job.</summary>
    [Fact]
    public async Task QueueRetry_RecoversOneJobAndKeepsWorkerAndInputChecks()
    {
        using var owner = new TemporaryFolder();
        var request = Request("queue-retry");
        var registry = Registry(owner, Approval());
        var job = Assert.Single(await JobsAsync(owner, request));
        PersistedJob? enqueued = null;
        var jobs = new Mock<IDurableJobRepository>();
        jobs.Setup(value => value.GetJobAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => enqueued);
        jobs.Setup(value => value.TryEnqueueAsync(It.IsAny<PersistedJob>(), 1, It.IsAny<CancellationToken>()))
            .Returns<PersistedJob, int, CancellationToken>((candidate, _, _) => {
                enqueued = candidate;
                throw new TimeoutException("Synthetic failure after committing one job.");
            });
        var queue = new ResearchQueue(registry, jobs.Object, Code);
        await Assert.ThrowsAsync<TimeoutException>(() => queue.AdmitAsync(request, 1, (_, _) => {
            Assert.Equal(Cutoff, ResearchObservationBoundary.Current);
            return Task.FromResult<IReadOnlyList<PersistedJob>>([job]);
        }, default));
        var recovered = await new ResearchQueue(Registry(owner), jobs.Object, Code).AdmitAsync(request, 1,
            (_, _) => throw new InvalidOperationException("A retry must reuse the frozen inputs."), default);
        Assert.Equal(job.RequestJson, Assert.Single(recovered).RequestJson);
        jobs.Verify(value => value.TryEnqueueAsync(It.IsAny<PersistedJob>(), 1, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(Cutoff, await registry.RequireQueueJobAsync(job, Code, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.RequireQueueJobAsync(job, Plan, default));
        var changed = new PersistedJob { Id = job.Id, JobType = job.JobType, ConfigPath = job.ConfigPath,
            RequestJson = "changed", CreatedAt = job.CreatedAt };
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.RequireQueueJobAsync(changed, Code, default));
        Assert.Single(await registry.ReadQueueJobsAsync(request.StartId, default));
        Assert.Single((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>New optional labels are absent from legacy canonical bytes, so existing registry hashes still reconstruct exactly.</summary>
    [Fact]
    public async Task LegacyCanonicalRecords_OmitNewLabelsAndRemainReadable()
    {
        using var owner = new TemporaryFolder();
        var registry = Registry(owner);
        var request = Request("legacy-study") with { Kind = ResearchStartKind.SignalStudy };
        var start = await registry.ReserveStartAsync(request, default);
        var binding = start.Binding;
        var oldBinding = EvidenceCanonicalJson.SerializeToUtf8Bytes(new {
            binding.Request, binding.Trials, binding.ReviewEvidence, binding.DiagnosticReplay, binding.ProtectedObservationStartUtc });
        Assert.Equal(oldBinding, EvidenceCanonicalJson.SerializeToUtf8Bytes(binding));
        Assert.Equal(oldBinding, EvidenceCanonicalJson.SerializeToUtf8Bytes(EvidenceCanonicalJson.Deserialize<ResearchStartBinding>(oldBinding)));
        var outcome = new ResearchExecutionResult(request.Executions.Keys.Single(), "cancelled", Cutoff, Detail: "synthetic legacy cancellation");
        var oldOutcome = EvidenceCanonicalJson.SerializeToUtf8Bytes(new {
            outcome.ExecutionId, outcome.State, outcome.AtUtc, outcome.ArtifactReference, outcome.ArtifactSha256, outcome.Detail, outcome.Publication });
        Assert.Equal(oldOutcome, EvidenceCanonicalJson.SerializeToUtf8Bytes(outcome));
        await registry.RecordExecutionResultAsync(request.StartId, outcome, default);
        var ledger = await Registry(owner).ReadLedgerAsync(default);
        Assert.False(Assert.Single(ledger.Starts).Start.Binding.SavedPlanDiagnostic);
        Assert.Equal(oldOutcome, EvidenceCanonicalJson.SerializeToUtf8Bytes(Assert.Single(ledger.Starts[0].Executions)));
        var legacyReviews = "{\"signalStudies\":[],\"diagnosticReplays\":[]}";
        Assert.Equal(legacyReviews, Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(
            EvidenceCanonicalJson.Deserialize<ResearchAdmissionReviews>(Encoding.UTF8.GetBytes(legacyReviews)))));
    }

    /// <summary>Opens only the fixture-owned registry with optional deployment permission for its synthetic saved plan.</summary>
    private static SqliteResearchTrialRegistry Registry(TemporaryFolder owner, ReviewedSavedPlanDiagnostic? approval = null) =>
        new(new(Path.Combine(owner.Path, "registry.db"), ResearchTrialRegistryOpenMode.OpenOrCreate),
            approval is null ? null : new([], [], [approval]));

    /// <summary>Authorizes the exact synthetic plan and exclusive historical cutoff without claiming earlier successful results.</summary>
    private static ReviewedSavedPlanDiagnostic Approval() => new(Plan, "synthetic exact-plan approval", Cutoff);

    /// <summary>Declares the truthful discovery-only facts that the ordinary workflow produces for a saved wishlist.</summary>
    private static FrozenResearchStart RetrospectiveRequest(string key)
    {
        var request = Request(key);
        return request with { Variants = [request.Variants[0] with {
            DatasetEvidenceFrozen = false, DatasetIds = ["discovery-snapshot:123456781234123412341234567890ab"],
            Formulas = new Dictionary<string, string> { ["price_basis"] = "unverified" } }] };
    }

    /// <summary>Uses the production saved-plan retry namespace and a deterministic one-job-per-variant execution matrix.</summary>
    private static FrozenResearchStart Request(string key, int variants = 1)
    {
        var selected = Enumerable.Range(0, variants).Select(index => new FrozenResearchVariant("v" + index, "synthetic-family",
            "Synthetic diagnostic hypothesis", ResearchStartIdentity.HashText("rule-" + index), ["frozen-synthetic-dataset"],
            new Dictionary<string, string> { ["clock"] = "UTC" }, new Dictionary<string, string> { ["basis"] = "frozen" },
            new Dictionary<string, decimal> { ["threshold"] = 1m }, new Dictionary<string, string> { ["cost"] = "synthetic 10 bps" },
            [new("development", From, Cutoff, TimeSpan.Zero)], "completed_executions", ["missing required evidence"])).ToArray();
        return new(ResearchStartIdentity.StartId("saved-plan", key), ResearchStartKind.Portfolio, Plan, Code, selected,
            selected.ToDictionary(variant => ResearchQueue.WorkflowJobId(key + ":" + variant.VariantKey).ToString("N"), variant => new[] { variant.VariantKey }));
    }

    /// <summary>Captures disposable synthetic input bytes for the existing durable queue verification path.</summary>
    private static async Task<IReadOnlyList<PersistedJob>> JobsAsync(TemporaryFolder owner, FrozenResearchStart request)
    {
        var jobs = new List<PersistedJob>();
        foreach (var execution in request.Executions)
        {
            var path = Path.Combine(owner.Path, execution.Key + ".yaml");
            await File.WriteAllTextAsync(path, "frozen synthetic diagnostic input");
            jobs.Add(new() { Id = Guid.ParseExact(execution.Key, "N"), JobType = "backtest", ConfigPath = path,
                RequestJson = DurableFileJobRequest.Capture([path]).Serialize(), CreatedAt = From });
        }
        return jobs;
    }
}
