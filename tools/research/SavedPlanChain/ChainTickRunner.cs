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
                return new(state with { Detail = "Waiting for all exact jobs and published research outcomes of plan " + manifest.Plans[index].PlanId + "." });
            if (index == 0 && manifest.After is null) throw new InvalidDataException("The registered baseline has no durable jobs.");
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

    /// <summary>Rejects altered state or duplicate plans while retaining one registered baseline followed by a positive number of successors.</summary>
    public static void ValidateManifest(ChainManifest manifest, ChainState state)
    {
        ChainJson.RequireHash(manifest.CodeSha256);
        if (state.ManifestSha256 != ChainJson.Hash(manifest) || state.Status != "active" || state.CurrentPlanIndex < 0 || state.CurrentPlanIndex >= manifest.Plans.Count)
            throw new InvalidDataException("The chain state does not match this immutable manifest.");
        if (manifest.Plans.Count < 2 || manifest.Plans.Select(plan => plan.PlanId).Distinct().Count() != manifest.Plans.Count ||
            manifest.Plans.Select(plan => plan.StartId).Distinct(StringComparer.Ordinal).Count() != manifest.Plans.Count ||
            (manifest.After is null && manifest.Plans[0].BindingSha256 is null))
            throw new InvalidDataException("A chain needs one exact registered baseline and at least one distinct successor.");
        foreach (var (plan, index) in manifest.Plans.Select((plan, index) => (plan, index)))
        {
            ChainJson.RequireHash(plan.PlanSha256);
            ChainJson.RequireHash(plan.FrozenRequestSha256);
            if (plan.BindingSha256 is not null) ChainJson.RequireHash(plan.BindingSha256);
            if (plan.PlanId <= 0 || !plan.StartId.StartsWith("saved-plan-", StringComparison.Ordinal) ||
                plan.ObservationCutoffUtc.Offset != TimeSpan.Zero || plan.ObservationCutoffUtc == default ||
                plan.Executions.Count is < 1 or > 16 || plan.Executions.Select(item => item.JobId).Distinct().Count() != plan.Executions.Count ||
                plan.Executions.Any(item => item.JobId == Guid.Empty || item.VariantKeys.Count == 0) ||
                ((index > 0 || manifest.After is not null) && (String.IsNullOrWhiteSpace(plan.StartKey) || plan.StartKey.Length > 100)))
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
