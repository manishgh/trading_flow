using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingFlow.Domain.Jobs;

namespace TradingFlow.SavedPlanChain;

public sealed record ChainRoots(string InstalledBin, string RepositoryRoot, string DataRoot, string CacheRoot, string RegistryPath, string ReviewsPath);
public sealed record ChainExecution(Guid JobId, IReadOnlyList<string> VariantKeys);
public sealed record ChainJobStatus(Guid JobId, string Status, DateTimeOffset? LeaseExpiresAtUtc = null);
public sealed record ChainPlan(long PlanId, string PlanSha256, string StartId, string FrozenRequestSha256,
    DateTimeOffset ObservationCutoffUtc, IReadOnlyList<ChainExecution> Executions, string? StartKey = null, string? BindingSha256 = null);
public sealed record ChainPredecessor(string ManifestPath, string ManifestSha256)
{
    /// <summary>The previous release owns its completion receipt and has bound every published plan by then.</summary>
    public string ReadStatus()
    {
        ChainJson.RequireHash(ManifestSha256);
        if (!Path.IsPathFullyQualified(ManifestPath)) throw new InvalidDataException("The predecessor manifest needs an absolute path.");
        var manifest = ChainStateStore.Read<ChainManifest>(ManifestPath);
        var state = ChainStateStore.Read<ChainState>(ManifestPath + ".state.json");
        if (ChainJson.Hash(manifest) != ManifestSha256 || state.ManifestSha256 != ManifestSha256)
            throw new InvalidDataException("The predecessor manifest or its state changed identity.");
        if (state.Status == "active") return "active";
        if (state.Status == "stopped") throw new InvalidDataException("The predecessor stopped: " + state.Detail);
        if (state.Status != "complete" || state.CurrentPlanIndex != manifest.Plans.Count || state.Bindings is null)
            throw new InvalidDataException("The predecessor completion receipt is incomplete.");
        foreach (var plan in manifest.Plans)
        {
            if (!state.Bindings.TryGetValue(plan.StartId, out var hash) || (plan.BindingSha256 is not null && plan.BindingSha256 != hash))
                throw new InvalidDataException("Missing or changed predecessor research binding.");
            ChainJson.RequireHash(hash);
        }
        return "complete";
    }
}
/// <summary>Immutable opt-in for one guarded explicit-job worker using the same deployment as ordinary admission.</summary>
public sealed record ChainWorker(string GuardPath, string GuardSha256, string WorkerPath, string WorkingDirectory, string AttemptsRoot,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GuardAssemblySha256 = null);
public sealed record ChainManifest(string CodeSha256, ChainRoots Roots, IReadOnlyList<ChainPlan> Plans,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChainPredecessor? After = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChainWorker? Worker = null);
public sealed record ChainState(string ManifestSha256, int CurrentPlanIndex = 0, string Status = "active", string? Detail = null,
    IReadOnlyDictionary<string, string>? Bindings = null);
public sealed record ChainPlanInspection(string PlanSha256, string StartId, string FrozenRequestSha256, string CodeSha256,
    DateTimeOffset ObservationCutoffUtc, IReadOnlyList<ChainExecution> Executions, IReadOnlyList<ChainJobStatus> Jobs,
    string? StartState = null, string? BindingSha256 = null, IReadOnlyList<ChainJobStatus>? Outcomes = null);
public sealed record ChainTickResult(ChainState State, long? SubmittedPlanId = null, string Outcome = "waiting");
public sealed record ChainSeedPlan(long PlanId, string PlanSha256, string? StartKey = null, string? StartId = null, string? BindingSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ObservationCutoffUtc = null)
{
    /// <summary>Keeps existing seeds' shared cutoff while allowing an exact saved plan to pin its own exclusive UTC boundary.</summary>
    public DateTimeOffset ResolveObservationCutoff(DateTimeOffset fallback)
    {
        var cutoff = ObservationCutoffUtc ?? fallback;
        if (cutoff == default || cutoff.Offset != TimeSpan.Zero)
            throw new InvalidDataException($"Saved plan {PlanId} needs an explicit non-default UTC observation cutoff.");
        return cutoff;
    }
}
public sealed record ChainSeed(string CodeSha256, ChainRoots Roots, DateTimeOffset ObservationCutoffUtc,
    ChainSeedPlan Baseline, IReadOnlyList<ChainSeedPlan> Successors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChainPredecessor? After = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChainWorker? Worker = null);

/// <summary>Operator selection of already admitted jobs, including each explicit expired-owner decision.</summary>
public sealed record ChainBatchSelection(string ManifestSha256, string SnapshotSha256, IReadOnlyList<ChainBatchBook> Books);
public sealed record ChainBatchBook(Guid JobId, GuardedBacktestRetryAuthorization? Retry = null);

public interface IChainWorkflow
{
    Task ValidateEnvironmentAsync(ChainManifest manifest, CancellationToken token);
    Task<ChainPlanInspection> InspectAsync(ChainPlan plan, CancellationToken token);
    Task<bool> HasCapacityAsync(int requiredJobs, CancellationToken token);
    Task StartAsync(ChainPlan plan, CancellationToken token);
    /// <summary>Old chains remain admission-only; worker-enabled manifests require an explicit guarded implementation.</summary>
    Task<int> ExecuteAsync(ChainPlan plan, Guid jobId, CancellationToken token) =>
        throw new InvalidOperationException("This workflow does not support guarded explicit-job execution.");
    /// <summary>Launches an explicitly selected batch of already admitted books under one native worker.</summary>
    Task<int> ExecuteBatchAsync(ChainManifest chain, ChainBatchSelection selection, CancellationToken token) =>
        throw new InvalidOperationException("This workflow does not support guarded batch execution.");
    /// <summary>Manual retry has its own authorization and never uses fresh admission or scheduler ticks.</summary>
    Task<int> ExecuteRetryAsync(ChainPlan plan, GuardedBacktestRetryAuthorization authorization, CancellationToken token) =>
        throw new InvalidOperationException("This workflow does not support explicit guarded backtest retry.");
}

public static class ChainAdmissionPreflight
{
    /// <summary>Refuses an inevitably inadmissible diagnostic before publishing a manifest; this never grants admission.</summary>
    public static void RequireFrozenInputs(long planId, IReadOnlyList<bool> frozenVariants)
    {
        if (frozenVariants.Count == 0 || frozenVariants.Any(frozen => !frozen))
            throw new InvalidDataException($"Saved plan {planId} cannot be armed for a diagnostic run: its variants lack exact frozen market inputs. " +
                "A saved wishlist preserves its stocks and cohorts but does not freeze market datasets. Keep this plan as an inactive seed entry until ordinary admission prerequisites are satisfied; no start was reserved.");
    }
}

public static class ChainJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Hashes the manifest's exact logical choices, independently from pretty-printing or file paths.</summary>
    public static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value,
        new JsonSerializerOptions(JsonSerializerDefaults.Web))));

    /// <summary>Requires an actual lower-case SHA-256 rather than accepting a display label as an identity.</summary>
    public static void RequireHash(string hash)
    {
        if (hash.Length != 64 || hash.Any(character => !Char.IsAsciiHexDigitLower(character)))
            throw new InvalidDataException("A chain identity must be a lower-case SHA-256.");
    }
}
