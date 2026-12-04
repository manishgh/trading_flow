using TradingFlow.Domain.Jobs;

namespace TradingFlow.SavedPlanChain;

/// <summary>Performs one bounded reconciliation; only ordinary admission can create work and infrastructure errors remain retryable.</summary>
public sealed class ChainTickRunner(IChainWorkflow workflow)
{
    /// <summary>Checks every frozen identity, waits for published predecessor completion, and submits at most one successor.</summary>
    public async Task<ChainTickResult> TickAsync(ChainManifest manifest, ChainState state, CancellationToken token = default)
    {
        if (state.ManifestSha256 != ChainJson.Hash(manifest))
            return new(state with { Status = "stopped", Detail = "The chain state does not match this immutable manifest." }, Outcome: "stopped");
        if (state.Status is "complete" or "stopped") return new(state, Outcome: state.Status);
        try
        {
            ValidateManifest(manifest, state);
            if (manifest.After?.ReadStatus() == "active")
                return new(state with { Detail = "Waiting for every predecessor plan to publish." });
            await workflow.ValidateEnvironmentAsync(manifest, token);
            var bindings = state.Bindings?.ToDictionary() ?? new Dictionary<string, string>();
            var inspections = new List<ChainPlanInspection>();
            foreach (var plan in manifest.Plans)
            {
                var inspection = await workflow.InspectAsync(plan, token);
                VerifyInspection(manifest, plan, inspection, bindings);
                inspections.Add(inspection);
            }
            state = state with { Bindings = bindings };
            var index = inspections.FindIndex(inspection => !Completed(inspection));
            if (index < 0) return new(state with { Status = "complete", CurrentPlanIndex = manifest.Plans.Count, Detail = "Every exact execution and its research outcome completed." }, Outcome: "complete");
            if (state.CurrentPlanIndex > index) throw new InvalidDataException("An earlier completed plan no longer has its exact completed jobs and outcomes.");
            if (inspections.Skip(index + 1).Any(inspection => inspection.StartState is not null || inspection.Jobs.Count != 0))
                throw new InvalidDataException("A successor already reserved work before its predecessor completed.");
            state = state with { CurrentPlanIndex = index };
            var current = inspections[index];
            if (current.Jobs.Count != 0)
            {
                if (manifest.Worker is not null)
                    return await ExecuteNextAsync(manifest, state, manifest.Plans[index], current, bindings, token);
                return new(state with { Detail = "Waiting for all exact jobs and published research outcomes of plan " + manifest.Plans[index].PlanId + "." });
            }
            if (index == 0 && manifest.After is null && manifest.Plans[index].StartKey is null)
                throw new InvalidDataException("The registered baseline has no durable jobs.");
            if (!await workflow.HasCapacityAsync(manifest.Plans[index].Executions.Count, token))
                return new(state with { Detail = "Waiting for backtest queue capacity." });
            try
            {
                await workflow.StartAsync(manifest.Plans[index], token);
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("queue is full", StringComparison.OrdinalIgnoreCase) ||
                exception.Message.Contains("queue budget", StringComparison.OrdinalIgnoreCase))
            {
                return new(state with { Detail = "Waiting for backtest queue capacity; the original retry key is retained." });
            }
            var submitted = await workflow.InspectAsync(manifest.Plans[index], token);
            VerifyInspection(manifest, manifest.Plans[index], submitted, bindings);
            if (submitted.Jobs.Count != manifest.Plans[index].Executions.Count)
                throw new InvalidDataException("Normal admission did not retain the entire exact execution matrix.");
            return new(state with { Bindings = bindings, Detail = "Submitted saved plan " + manifest.Plans[index].PlanId + "." }, manifest.Plans[index].PlanId, "submitted");
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            return new(state with { Status = "stopped", Detail = exception.Message }, Outcome: "stopped");
        }
    }

    /// <summary>Retries only the first unpublished exact book, reactivating the chain only after verified publication.</summary>
    public async Task<ChainTickResult> RetryAsync(ChainManifest manifest, ChainState state,
        GuardedBacktestRetryAuthorization authorization, CancellationToken token = default)
    {
        if (manifest.Worker is null || state.Status is not ("active" or "stopped") ||
            authorization.ManifestSha256 != state.ManifestSha256)
            throw new InvalidDataException("Retry requires the exact active or stopped guarded chain named by the operator.");
        ValidateManifest(manifest, state with { Status = "active" });
        authorization.RequireIdentity(authorization.JobId, manifest.CodeSha256);
        if (manifest.After is { } predecessor && predecessor.ReadStatus() != "complete")
            throw new InvalidDataException("The predecessor chain still has unpublished work.");
        await workflow.ValidateEnvironmentAsync(manifest, token);
        var bindings = state.Bindings?.ToDictionary() ?? new Dictionary<string, string>();
        var inspections = new List<ChainPlanInspection>();
        foreach (var plan in manifest.Plans)
        {
            var inspection = await workflow.InspectAsync(plan, token);
            VerifyInspection(manifest, plan, inspection, bindings);
            inspections.Add(inspection);
        }
        var index = inspections.FindIndex(inspection => !Completed(inspection));
        if (index < 0 || state.CurrentPlanIndex > index ||
            inspections.Skip(index + 1).Any(inspection => inspection.StartState is not null || inspection.Jobs.Count != 0))
            throw new InvalidDataException("The retry would violate the chain's frozen publication order.");
        var current = inspections[index];
        var currentPlan = manifest.Plans[index];
        RequireRetryOrder(currentPlan, current, authorization.JobId);
        var exit = await workflow.ExecuteRetryAsync(currentPlan, authorization, token);
        if (exit != 0)
            return new(state with { Status = "stopped", CurrentPlanIndex = index, Bindings = bindings,
                Detail = $"Guarded retry for {authorization.JobId} exited {exit}. The reviewed authorization and attempt evidence were retained." },
                Outcome: "stopped");
        var published = await workflow.InspectAsync(currentPlan, token);
        VerifyInspection(manifest, currentPlan, published, bindings);
        if (published.Jobs.Single(job => job.JobId == authorization.JobId).Status != "completed" ||
            !(published.Outcomes ?? []).Any(outcome => outcome.JobId == authorization.JobId && outcome.Status == "completed"))
            throw new InvalidDataException("The guarded retry exited successfully without both durable completion and research publication.");
        return new(state with { Status = "active", CurrentPlanIndex = index, Bindings = bindings,
            Detail = $"Completed and published the manually retried book {authorization.JobId}." }, Outcome: "executed");
    }

    /// <summary>Authorizes the next ordered guarded books or reconciles existing results without admitting new work.</summary>
    public async Task<ChainTickResult> BatchAsync(ChainManifest manifest, ChainState state, ChainBatchSelection selection,
        CancellationToken token = default)
    {
        if (manifest.Worker is null || state.Status is not ("active" or "stopped" or "complete") ||
            selection.ManifestSha256 != state.ManifestSha256 || !GuardedBacktestBatchManifest.IsSha256(selection.SnapshotSha256) ||
            selection.Books is not { Count: > 0 } || selection.Books.Any(book => book is null || book.JobId == Guid.Empty) ||
            selection.Books.Select(book => book.JobId).Distinct().Count() != selection.Books.Count)
            throw new InvalidDataException("A guarded batch requires distinct books, the exact chain state and a pinned candle snapshot.");
        if (state.Status == "complete" && state.CurrentPlanIndex != manifest.Plans.Count)
            throw new InvalidDataException("The completed chain receipt has an invalid plan index.");
        ValidateManifest(manifest, state with
        {
            Status = "active",
            CurrentPlanIndex = state.Status == "complete" ? manifest.Plans.Count - 1 : state.CurrentPlanIndex
        });
        if (manifest.After is { } predecessor && predecessor.ReadStatus() != "complete")
            throw new InvalidDataException("The predecessor chain still has unpublished work.");

        await workflow.ValidateEnvironmentAsync(manifest, token);
        var bindings = state.Bindings?.ToDictionary() ?? new Dictionary<string, string>();
        var inspected = await InspectBatchPlansAsync(manifest, bindings, token);
        var index = Array.FindIndex(inspected, inspection => !Completed(inspection));
        if (index >= 0 && state.CurrentPlanIndex > index)
            throw new InvalidDataException("An earlier completed plan no longer has its exact completed jobs and outcomes.");
        RequireBatchOrder(manifest, state, selection, inspected);
        var exit = await workflow.ExecuteBatchAsync(manifest, selection, token);
        if (exit != 0)
            return new(state with { Status = "stopped", Bindings = bindings,
                Detail = $"Guarded batch exited {exit}. The reviewed selection and attempt evidence were retained." }, Outcome: "stopped");

        var published = await InspectBatchPlansAsync(manifest, bindings, token);
        var allJobs = published.SelectMany(item => item.Jobs).ToDictionary(job => job.JobId);
        var allOutcomes = published.SelectMany(item => item.Outcomes ?? []).ToDictionary(job => job.JobId);
        if (selection.Books.Any(book => allJobs.GetValueOrDefault(book.JobId)?.Status != "completed" ||
                allOutcomes.GetValueOrDefault(book.JobId)?.Status != "completed"))
            throw new InvalidDataException("The guarded batch exited successfully without both durable completion and research publication for every selected book.");
        var remaining = Array.FindIndex(published, inspection => !Completed(inspection));
        var mayResume = state.Status != "stopped" || selection.Books.Any(book => book.Retry is not null);
        return remaining < 0
            ? new(state with { Status = "complete", CurrentPlanIndex = manifest.Plans.Count, Bindings = bindings,
                  Detail = "Every exact execution and its research outcome completed." }, Outcome: "complete")
            : new(state with { Status = mayResume ? "active" : "stopped", CurrentPlanIndex = remaining, Bindings = bindings,
                  Detail = $"Completed and published {selection.Books.Count} guarded books." }, Outcome: "executed");
    }

    /// <summary>Verifies exact research and binding identities using the same inspection as a scheduler tick.</summary>
    private async Task<ChainPlanInspection[]> InspectBatchPlansAsync(ChainManifest manifest, Dictionary<string, string> bindings,
        CancellationToken token)
    {
        var inspections = new List<ChainPlanInspection>();
        foreach (var plan in manifest.Plans)
        {
            var inspection = await workflow.InspectAsync(plan, token);
            VerifyInspection(manifest, plan, inspection, bindings);
            inspections.Add(inspection);
        }
        return inspections.ToArray();
    }

    /// <summary>Preserves the frozen order while accepting reviewed expired leases and completed-result reconciliation.</summary>
    private static void RequireBatchOrder(ChainManifest manifest, ChainState state, ChainBatchSelection selection,
        ChainPlanInspection[] inspected)
    {
        var jobs = inspected.Where(plan => plan.StartState == "Admitted" && plan.BindingSha256 is not null)
            .SelectMany(plan => plan.Jobs).ToDictionary(job => job.JobId);
        var outcomes = inspected.SelectMany(plan => plan.Outcomes ?? []).ToDictionary(book => book.JobId);
        if (selection.Books.Any(book => !jobs.ContainsKey(book.JobId) ||
            (book.Retry is not null && (jobs[book.JobId].Status != "running" || outcomes.ContainsKey(book.JobId))) ||
            (book.Retry is null && jobs[book.JobId].Status is not ("queued" or "completed")) ||
            (jobs[book.JobId].Status == "queued" && outcomes.ContainsKey(book.JobId))))
            throw new InvalidDataException("A batch may select only fresh admitted jobs, their exact reviewed lost leases, or durable completions.");

        foreach (var book in selection.Books.Where(book => book.Retry is not null))
        {
            book.Retry!.RequireIdentity(book.JobId, manifest.CodeSha256);
            if (book.Retry.ManifestSha256 != selection.ManifestSha256 || book.Retry.CandleSnapshotSha256 != selection.SnapshotSha256)
                throw new InvalidDataException("A retry authorization does not cover this saved chain and prepared snapshot.");
        }
        if (state.Status == "stopped" && selection.Books.All(book => book.Retry is null) &&
            selection.Books.Any(book => jobs[book.JobId].Status != "completed"))
            throw new InvalidDataException("A stopped chain requires an explicit expired-lease authorization before starting more books.");

        // Published books may be rechecked. Any work or pending publication must consume the next exact prefix.
        var pending = manifest.Plans.SelectMany(plan => plan.Executions).Where(book =>
            jobs.GetValueOrDefault(book.JobId)?.Status != "completed" || outcomes.GetValueOrDefault(book.JobId)?.Status != "completed");
        var selected = selection.Books.Where(book =>
            jobs[book.JobId].Status != "completed" || outcomes.GetValueOrDefault(book.JobId)?.Status != "completed").ToArray();
        if (!pending.Take(selected.Length).Select(book => book.JobId).SequenceEqual(selected.Select(book => book.JobId)))
            throw new InvalidDataException("The batch would skip an earlier unpublished execution in the frozen chain.");
    }

    /// <summary>Requires completed earlier books, the exact lost job, and unstarted later books in the current plan.</summary>
    private static void RequireRetryOrder(ChainPlan plan, ChainPlanInspection inspection, Guid jobId)
    {
        if (inspection.StartState != "Admitted" || inspection.BindingSha256 is null ||
            plan.Executions.All(execution => execution.JobId != jobId))
            throw new InvalidDataException("The requested retry is outside the current admitted plan.");
        var jobs = inspection.Jobs.ToDictionary(job => job.JobId);
        var outcomes = (inspection.Outcomes ?? []).ToDictionary(outcome => outcome.JobId);
        var remaining = plan.Executions.SkipWhile(execution => execution.JobId != jobId).ToArray();
        if (jobs[jobId].Status != "running" || outcomes.ContainsKey(jobId) ||
            plan.Executions.Take(plan.Executions.Count - remaining.Length).Any(execution =>
                jobs[execution.JobId].Status != "completed" || outcomes.GetValueOrDefault(execution.JobId)?.Status != "completed") ||
            remaining.Skip(1).Any(execution => jobs[execution.JobId].Status != "queued" || outcomes.ContainsKey(execution.JobId)))
            throw new InvalidDataException("Only the lost first unpublished book in the frozen execution order can be retried.");
    }

    /// <summary>Runs at most one queued book and waits for both its durable completion and canonical publication before advancing.</summary>
    private async Task<ChainTickResult> ExecuteNextAsync(ChainManifest manifest, ChainState state, ChainPlan plan,
        ChainPlanInspection inspection, Dictionary<string, string> bindings, CancellationToken token)
    {
        if (inspection.StartState != "Admitted" || inspection.BindingSha256 is null)
            throw new InvalidDataException("A guarded worker requires the complete ordinary admitted binding.");
        var running = inspection.Jobs.Where(job => job.Status == "running").ToArray();
        if (running.Length > 1)
            throw new InvalidDataException("Multiple guarded books report running in the same plan.");
        if (running.Length == 1)
        {
            if (running[0].LeaseExpiresAtUtc is not { } lease || lease <= DateTimeOffset.UtcNow)
                throw new InvalidDataException($"Guarded book {running[0].JobId} lost its lease. Inspect its attempt and supervisor stop record before taking further action.");
            return new(state with { Detail = "Waiting for the exact running book; no second worker will start." });
        }
        var jobs = inspection.Jobs.ToDictionary(job => job.JobId);
        var outcomes = (inspection.Outcomes ?? []).ToDictionary(outcome => outcome.JobId);
        foreach (var execution in plan.Executions)
        {
            var job = jobs[execution.JobId];
            if (job.Status == "completed")
            {
                if (!outcomes.TryGetValue(job.JobId, out var published) || published.Status != "completed")
                    return new(state with { Detail = "Waiting for canonical publication of completed book " + job.JobId + "." });
                continue;
            }
            if (job.Status != "queued" || outcomes.ContainsKey(job.JobId))
                throw new InvalidDataException("A guarded book is not a fresh queued execution.");
            if (plan.Executions.SkipWhile(item => item.JobId != job.JobId).Skip(1)
                .Any(item => jobs[item.JobId].Status != "queued" || outcomes.ContainsKey(item.JobId)))
                throw new InvalidDataException("A later book already ran outside the frozen sequential execution order.");
            var exit = await workflow.ExecuteAsync(plan, job.JobId, token);
            if (exit != 0)
                return new(state with { Status = "stopped", Detail = $"Guarded book {job.JobId} exited {exit}; no automatic retry or successor is permitted." }, Outcome: "stopped");
            var completed = await workflow.InspectAsync(plan, token);
            VerifyInspection(manifest, plan, completed, bindings);
            if (completed.Jobs.Single(item => item.JobId == job.JobId).Status != "completed" ||
                !(completed.Outcomes ?? []).Any(item => item.JobId == job.JobId && item.Status == "completed"))
                throw new InvalidDataException("The guard exited successfully without both durable completion and canonical research publication.");
            return new(state with { Bindings = bindings, Detail = "Completed and published guarded book " + job.JobId + "." }, Outcome: "executed");
        }
        return new(state with { Detail = "Waiting for the plan completion receipt." });
    }

    /// <summary>Rejects altered state or duplicate plans while retaining one registered baseline followed by a positive number of successors.</summary>
    public static void ValidateManifest(ChainManifest manifest, ChainState state)
    {
        ChainJson.RequireHash(manifest.CodeSha256);
        if (state.ManifestSha256 != ChainJson.Hash(manifest) || state.Status != "active" || state.CurrentPlanIndex < 0 || state.CurrentPlanIndex >= manifest.Plans.Count)
            throw new InvalidDataException("The chain state does not match this immutable manifest.");
        if (manifest.Plans.Count < 2 || manifest.Plans.Select(plan => plan.PlanId).Distinct().Count() != manifest.Plans.Count ||
            manifest.Plans.Select(plan => plan.StartId).Distinct(StringComparer.Ordinal).Count() != manifest.Plans.Count ||
            (manifest.After is null && manifest.Plans[0].BindingSha256 is null && String.IsNullOrWhiteSpace(manifest.Plans[0].StartKey)))
            throw new InvalidDataException("A chain needs an exact registered baseline or an explicit ordinary admission retry key and at least one distinct successor.");
        foreach (var (plan, index) in manifest.Plans.Select((plan, index) => (plan, index)))
        {
            ChainJson.RequireHash(plan.PlanSha256);
            ChainJson.RequireHash(plan.FrozenRequestSha256);
            if (plan.BindingSha256 is not null) ChainJson.RequireHash(plan.BindingSha256);
            if (plan.PlanId <= 0 || !plan.StartId.StartsWith("saved-plan-", StringComparison.Ordinal) ||
                plan.ObservationCutoffUtc.Offset != TimeSpan.Zero || plan.ObservationCutoffUtc == default ||
                plan.Executions.Count is < 1 or > 16 || plan.Executions.Select(item => item.JobId).Distinct().Count() != plan.Executions.Count ||
                plan.Executions.Any(item => item.JobId == Guid.Empty || item.VariantKeys.Count == 0) ||
                ((index > 0 || manifest.After is not null || plan.BindingSha256 is null) && (String.IsNullOrWhiteSpace(plan.StartKey) || plan.StartKey.Length > 100)))
                throw new InvalidDataException("A plan lacks its exact saved-plan identity, bounded cutoff or complete execution matrix.");
        }
    }

    /// <summary>Matches the entire matrix and binding, and fails closed on changed input identities or terminal unsuccessful outcomes.</summary>
    private static void VerifyInspection(ChainManifest manifest, ChainPlan plan, ChainPlanInspection actual, Dictionary<string, string> bindings)
    {
        if (actual.PlanSha256 != plan.PlanSha256 || actual.StartId != plan.StartId || actual.FrozenRequestSha256 != plan.FrozenRequestSha256 ||
            actual.CodeSha256 != manifest.CodeSha256 || actual.ObservationCutoffUtc != plan.ObservationCutoffUtc || !SameExecutions(plan.Executions, actual.Executions))
            throw new InvalidDataException("The frozen plan, code, observation cutoff or complete execution identity changed for plan " + plan.PlanId + ".");
        var expectedBinding = plan.BindingSha256 ?? bindings.GetValueOrDefault(plan.StartId);
        if (expectedBinding is not null && actual.BindingSha256 != expectedBinding)
            throw new InvalidDataException("The registered research binding changed or disappeared for plan " + plan.PlanId + ".");
        if (actual.BindingSha256 is not null) bindings[plan.StartId] = actual.BindingSha256;
        if (actual.StartState == "Refused" || actual.Jobs.Concat(actual.Outcomes ?? []).Any(item => item.Status is "failed" or "cancelled" or "interrupted"))
            throw new InvalidDataException("Plan " + plan.PlanId + " has a refused, failed, cancelled or interrupted execution; successors will not start.");
        var ids = plan.Executions.Select(item => item.JobId).ToHashSet();
        if (actual.StartState == "Admitted" && actual.Jobs.Count != ids.Count)
            throw new InvalidDataException("An admitted plan lost durable jobs; the chain will not prepare replacements.");
        if (actual.Jobs.Select(item => item.JobId).Distinct().Count() != actual.Jobs.Count || actual.Jobs.Any(item => !ids.Contains(item.JobId)) ||
            (actual.Jobs.Count != 0 && actual.Jobs.Count != ids.Count) || (actual.Outcomes ?? []).Any(item => !ids.Contains(item.JobId)) ||
            (actual.Outcomes ?? []).Select(item => item.JobId).Distinct().Count() != (actual.Outcomes?.Count ?? 0) ||
            actual.Jobs.Any(item => item.Status is not ("queued" or "running" or "completed")))
            throw new InvalidDataException("Durable jobs or outcomes differ from the complete intended execution set.");
    }

    /// <summary>Requires both queue completion and the registry's published terminal outcome for every exact execution.</summary>
    private static bool Completed(ChainPlanInspection inspection) => inspection.StartState == "Admitted" && inspection.BindingSha256 is not null &&
        inspection.Jobs.Count == inspection.Executions.Count &&
        inspection.Jobs.All(item => item.Status == "completed") && inspection.Outcomes is { } outcomes &&
        outcomes.Count == inspection.Executions.Count && outcomes.All(item => item.Status == "completed");

    /// <summary>Compares exact execution and variant membership independently from dictionary enumeration order.</summary>
    private static bool SameExecutions(IReadOnlyList<ChainExecution> expected, IReadOnlyList<ChainExecution> actual) =>
        expected.Count == actual.Count && expected.All(item => actual.Count(candidate => candidate.JobId == item.JobId &&
            candidate.VariantKeys.Order(StringComparer.Ordinal).SequenceEqual(item.VariantKeys.Order(StringComparer.Ordinal))) == 1);
}
