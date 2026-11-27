using System.Security.Cryptography;
using System.Text.Json;

namespace TradingFlow.SavedPlanChain;

public sealed record ChainRoots(string InstalledBin, string RepositoryRoot, string DataRoot, string CacheRoot, string RegistryPath, string ReviewsPath);
public sealed record ChainExecution(Guid JobId, IReadOnlyList<string> VariantKeys);
public sealed record ChainJobStatus(Guid JobId, string Status);
public sealed record ChainPlan(long PlanId, string PlanSha256, string StartId, string FrozenRequestSha256,
    DateTimeOffset ObservationCutoffUtc, IReadOnlyList<ChainExecution> Executions, string? StartKey = null, string? BindingSha256 = null);
public sealed record ChainManifest(string CodeSha256, ChainRoots Roots, IReadOnlyList<ChainPlan> Plans);
public sealed record ChainState(string ManifestSha256, int CurrentPlanIndex = 0, string Status = "active", string? Detail = null,
    IReadOnlyDictionary<string, string>? Bindings = null);
public sealed record ChainPlanInspection(string PlanSha256, string StartId, string FrozenRequestSha256, string CodeSha256,
    DateTimeOffset ObservationCutoffUtc, IReadOnlyList<ChainExecution> Executions, IReadOnlyList<ChainJobStatus> Jobs,
    string? StartState = null, string? BindingSha256 = null, IReadOnlyList<ChainJobStatus>? Outcomes = null);
public sealed record ChainTickResult(ChainState State, long? SubmittedPlanId = null, string Outcome = "waiting");
public sealed record ChainSeedPlan(long PlanId, string PlanSha256, string? StartKey = null, string? StartId = null, string? BindingSha256 = null);
public sealed record ChainSeed(string CodeSha256, ChainRoots Roots, DateTimeOffset ObservationCutoffUtc,
    ChainSeedPlan Baseline, IReadOnlyList<ChainSeedPlan> Successors);

public interface IChainWorkflow
{
    Task ValidateEnvironmentAsync(ChainManifest manifest, CancellationToken token);
    Task<ChainPlanInspection> InspectAsync(ChainPlan plan, CancellationToken token);
    Task<bool> HasCapacityAsync(int requiredJobs, CancellationToken token);
    Task StartAsync(ChainPlan plan, CancellationToken token);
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
