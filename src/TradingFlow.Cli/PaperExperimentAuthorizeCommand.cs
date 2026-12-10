using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Cli;

/// <summary>
/// Registers an enabled canonical strategy as an immutable paper-experiment artifact and grants durable
/// <see cref="StrategyExecutionAuthorization.PaperExperiment"/> authority in <c>strategy-authorizations.db</c>.
/// </summary>
public static class PaperExperimentAuthorizeCommand
{
    public const string Name = "paper-experiment-authorize";

    private static readonly JsonSerializerOptions OutputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    /// <summary>
    /// Parses CLI arguments, registers the immutable experiment artifact under <c>&lt;dataRoot&gt;/strategy-artifacts/paper-experiments</c>,
    /// and records an idempotent accepted paper-experiment authorization decision in <c>strategy-authorizations.db</c>.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        CancellationToken cancellationToken = default)
    {
        var options = Parse(args);
        var repoRoot = Path.GetFullPath(options.GetValueOrDefault("--repo-root") ?? Directory.GetCurrentDirectory());
        var dataRoot = Path.GetFullPath(
            options.GetValueOrDefault("--data-root")
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_DATA_ROOT")
            ?? Path.Combine(repoRoot, "data"));
        var strategyId = Require(options, "--strategy-id");
        var semanticVersion = Require(options, "--version");
        var actor = Require(options, "--actor");
        var reason = Require(options, "--reason");
        var explicitDecisionId = options.GetValueOrDefault("--decision-id");

        var catalogPath = Path.Combine(repoRoot, "configs", "strategy-catalog.json");
        var reader = new SimpleYamlReader();
        var strategyCatalog = new StrategyArtifactCatalog(repoRoot, catalogPath, reader);
        var source = strategyCatalog.GetSnapshot().ExecutableArtifacts
            .SingleOrDefault(artifact =>
                artifact.Identity.StrategyId.Equals(strategyId, StringComparison.Ordinal) &&
                artifact.Identity.SemanticVersion.Equals(semanticVersion, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException(
                $"Enabled strategy '{strategyId}@{semanticVersion}' was not found in '{catalogPath}'.");
        strategyCatalog.RequireEnabled(source);

        var sourcePath = strategyCatalog.ResolveSourcePath(source);
        var sourceYaml = await File.ReadAllTextAsync(sourcePath, cancellationToken);
        var experimentsRoot = Path.Combine(dataRoot, "strategy-artifacts", "paper-experiments");
        var experimentStore = new StrategyExperimentArtifactStore(
            experimentsRoot,
            strategyCatalog,
            reader,
            AtomicFileArtifactWriter.Instance);

        var registered = experimentStore.Register(
            source,
            source.ResolvedStrategy,
            semanticVersion,
            actor,
            new Dictionary<string, string>(StringComparer.Ordinal),
            sourceYaml);

        var evidenceRoot = Path.Combine(dataRoot, "research", "evidence");
        var evidenceCatalogPath = Path.Combine(evidenceRoot, "catalog.db");
        var evidenceObjectRoot = Path.Combine(evidenceRoot, "objects");
        var promotionRegistryPath = Path.Combine(evidenceRoot, "strategy-authorizations.db");

        var artifactStore = new FileSystemImmutableArtifactStore(new ImmutableArtifactStoreOptions(evidenceObjectRoot));
        var evidenceCatalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(
                evidenceCatalogPath,
                File.Exists(evidenceCatalogPath)
                    ? EvidenceCatalogOpenMode.ReadOnly
                    : EvidenceCatalogOpenMode.BootstrapNew),
            artifactStore);
        var promotionRegistry = new SqliteStrategyPromotionRegistry(
            new StrategyPromotionRegistryOptions(
                promotionRegistryPath,
                File.Exists(promotionRegistryPath)
                    ? StrategyPromotionRegistryOpenMode.OpenExisting
                    : StrategyPromotionRegistryOpenMode.BootstrapNew),
            evidenceCatalog,
            evidenceCatalog,
            artifactStore,
            new DenyAllPromotionPrincipalAuthorizer(),
            experimentStore);

        var decisionId = String.IsNullOrWhiteSpace(explicitDecisionId)
            ? BuildDeterministicDecisionId(registered.Identity)
            : explicitDecisionId.Trim();

        var existingGrant = (await promotionRegistry.GetActiveGrantsAsync(cancellationToken))
            .FirstOrDefault(grant =>
                grant.Authorization == StrategyExecutionAuthorization.PaperExperiment &&
                grant.Identity == registered.Identity);

        var alreadyAuthorized = existingGrant is not null;
        if (!alreadyAuthorized)
        {
            await promotionRegistry.GrantPaperExperimentAsync(
                registered.Identity,
                decisionId,
                actor,
                DateTimeOffset.UtcNow,
                reason,
                cancellationToken);
        }
        else
        {
            decisionId = existingGrant!.GrantDecisionId;
        }

        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            strategyId = registered.Identity.StrategyId,
            semanticVersion = registered.Identity.SemanticVersion,
            contentSha256 = registered.Identity.ContentSha256,
            artifactPath = registered.SourcePath,
            decisionId,
            alreadyAuthorized,
            actor,
            promotionRegistryPath
        }, OutputJsonOptions));
        return 0;
    }

    // Derives a stable decision ID from the exact strategy identity so repeated invocations converge cleanly.
    private static string BuildDeterministicDecisionId(StrategyArtifactIdentity identity)
    {
        var payload = $"{identity.StrategyId}@{identity.SemanticVersion}/{identity.ContentSha256}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        return $"paper-experiment-grant-{hash[..32]}";
    }

    // Parses strictly paired --option value CLI arguments and rejects unknown or duplicate flags.
    private static Dictionary<string, string> Parse(string[] args)
    {
        if (args.Length == 0 || args.Length % 2 != 0)
        {
            throw new ArgumentException(
                $"Usage: TradingFlow.Cli {Name} --strategy-id <id> --version <semver> --actor <email> --reason <text> [--repo-root <dir>] [--data-root <dir>] [--decision-id <id>].");
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--repo-root",
            "--data-root",
            "--strategy-id",
            "--version",
            "--actor",
            "--reason",
            "--decision-id"
        };
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i += 2)
        {
            var key = args[i];
            var value = args[i + 1];
            if (!allowed.Contains(key))
            {
                throw new ArgumentException($"Unrecognized option '{key}' for '{Name}'.");
            }

            if (String.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"Option '{key}' requires a non-empty value.");
            }

            if (!options.TryAdd(key, value))
            {
                throw new ArgumentException($"Option '{key}' was specified more than once.");
            }
        }

        return options;
    }

    // Returns a required trimmed CLI option value or throws ArgumentException when missing.
    private static string Require(IReadOnlyDictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && !String.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new ArgumentException($"Missing required option '{key}' for '{Name}'.");
}
