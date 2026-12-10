using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Models;

namespace TradingFlow.Web.Services;

/// <summary>One strategy catalog entry projected with its lineage, live authorization grants, and paper sleeve references.</summary>
public sealed record StrategyCatalogRow(
    string StrategyId,
    string SemanticVersion,
    string DisplayName,
    string Direction,
    string Horizon,
    string Timeframe,
    string ExecutionTimeframe,
    string SourcePath,
    string RelativeSourcePath,
    string ContentSha256,
    string AdmissionProfile,
    string ExecutionTimingPolicy,
    string? ParentIdentity,
    bool IsDisabled,
    string? DisabledReason,
    bool HasPaperSleeveConfig,
    IReadOnlyList<string> PaperSleeveNames,
    IReadOnlyList<string> ActiveAuthorizations,
    string LifecycleBadge,
    string FilterCategory);

/// <summary>Read-only projection of an on-disk paper profile YAML (such as <c>configs/paper/swing-core-paper-v1.yaml</c>).</summary>
public sealed record PaperSleeveConfigSummary(
    string FileName,
    string RunName,
    bool DryRun,
    bool AllowLiveOrders,
    decimal StartingCapital,
    decimal AccountRiskBudgetPct,
    decimal MaxPositionNotionalPct,
    int MaxConcurrentPositions,
    decimal CashReservePct,
    int? MaxNewEntriesPerSession,
    IReadOnlyList<string> ReferencedStrategyPaths);

/// <summary>Complete read-only catalog projection rendered by <c>/Strategies</c> and <c>/Paper</c>.</summary>
public sealed record StrategyCatalogView(
    int TotalActiveCount,
    int PaperReadyCount,
    int AuthorizedCount,
    int DisabledCount,
    IReadOnlyList<StrategyCatalogRow> Strategies,
    IReadOnlyList<PaperSleeveConfigSummary> PaperSleeves);

/// <summary>
/// Read-only projection service joining <see cref="StrategyArtifactCatalog"/>, active authorization grants from
/// <see cref="IStrategyAuthorizationPolicy"/>, and on-disk paper sleeve profiles under <c>configs/paper/*.yaml</c>.
/// Keeps catalog/lifecycle composition out of Razor pages.
/// </summary>
public sealed class StrategyCatalogViewService(
    ProjectPaths paths,
    StrategyArtifactCatalog strategyArtifacts,
    IStrategyAuthorizationPolicy authorizationPolicy,
    ConfigCatalogService configCatalog)
{
    /// <summary>Builds the current catalog projection including active grants and on-disk paper sleeve previews.</summary>
    public async Task<StrategyCatalogView> ReadAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = strategyArtifacts.GetSnapshot();
        var activeGrants = await authorizationPolicy.GetActiveGrantsAsync(cancellationToken);
        var grantsByIdentity = activeGrants
            .GroupBy(grant => IdentityKey(grant.Identity), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group
                    .Select(grant => FormatAuthorization(grant.Authorization))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(label => label, StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);

        var paperSleeves = ReadPaperSleeveConfigs();
        var sleeveNamesByStrategyPath = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sleeve in paperSleeves)
        {
            foreach (var strategyPath in sleeve.ReferencedStrategyPaths)
            {
                var fullPath = Path.GetFullPath(strategyPath);
                if (!sleeveNamesByStrategyPath.TryGetValue(fullPath, out var names))
                {
                    names = [];
                    sleeveNamesByStrategyPath[fullPath] = names;
                }

                if (!names.Contains(sleeve.RunName, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(sleeve.RunName);
                }
            }
        }

        var rows = new List<StrategyCatalogRow>();
        foreach (var artifact in snapshot.ExecutableArtifacts)
        {
            var def = artifact.ResolvedStrategy;
            var fullSourcePath = strategyArtifacts.ResolveSourcePath(artifact);
            var disabledReason = strategyArtifacts.GetDisabledReason(artifact);
            var isDisabled = disabledReason is not null;
            var identityKey = IdentityKey(artifact.Identity);
            var grants = grantsByIdentity.GetValueOrDefault(identityKey) ?? [];
            var sleeves = sleeveNamesByStrategyPath.TryGetValue(fullSourcePath, out var matchedSleeves)
                ? (IReadOnlyList<string>)matchedSleeves.ToArray()
                : [];
            var hasPaperSleeve = sleeves.Count > 0;

            var lifecycleBadge = isDisabled
                ? "DISABLED"
                : grants.Count > 0
                    ? grants[0].ToUpperInvariant()
                    : hasPaperSleeve
                        ? "PAPER-READY"
                        : "RESEARCH";

            var filterCategory = isDisabled
                ? "disabled"
                : grants.Count > 0 || hasPaperSleeve
                    ? "paper_ready"
                    : "active";

            var horizon = (def.Research ?? def.CatalogResearch)?.Horizon
                ?? (StrategyHorizonResolver.Resolve(def) == "day" ? "intraday" : "swing");
            var parentText = artifact.DerivedFromIdentity is { } parent
                ? $"{parent.StrategyId}@{parent.SemanticVersion}"
                : null;

            rows.Add(new StrategyCatalogRow(
                artifact.Identity.StrategyId,
                artifact.Identity.SemanticVersion,
                def.StrategyName,
                def.Direction.ToString().ToLowerInvariant(),
                horizon,
                def.Timeframe,
                def.Execution.Timeframe,
                fullSourcePath,
                Path.GetRelativePath(paths.RepositoryRoot, fullSourcePath).Replace('\\', '/'),
                artifact.Identity.ContentSha256,
                $"{artifact.AdmissionProfile.ProfileId} {artifact.AdmissionProfile.ProfileVersion}",
                artifact.AdmissionProfile.ExecutionTimingPolicy,
                parentText,
                isDisabled,
                disabledReason,
                hasPaperSleeve,
                sleeves,
                grants,
                lifecycleBadge,
                filterCategory));
        }

        var ordered = rows
            .OrderBy(row => row.IsDisabled ? 2 : row.ActiveAuthorizations.Count > 0 ? 0 : row.HasPaperSleeveConfig ? 0 : 1)
            .ThenBy(row => row.StrategyId, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(row => row.SemanticVersion, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new StrategyCatalogView(
            TotalActiveCount: ordered.Count(row => !row.IsDisabled),
            PaperReadyCount: ordered.Count(row => !row.IsDisabled && (row.HasPaperSleeveConfig || row.ActiveAuthorizations.Count > 0)),
            AuthorizedCount: ordered.Count(row => !row.IsDisabled && row.ActiveAuthorizations.Count > 0),
            DisabledCount: ordered.Count(row => row.IsDisabled),
            Strategies: ordered,
            PaperSleeves: paperSleeves);
    }

    // Reads on-disk paper profile configs so operators can inspect draft/dry-run sleeves (like swing-core-paper-v1.yaml) transparently.
    public IReadOnlyList<PaperSleeveConfigSummary> ReadPaperSleeveConfigs()
    {
        return configCatalog.GetPaperConfigs()
            .Select(summary => new PaperSleeveConfigSummary(
                summary.FileName,
                summary.Config.RunName,
                summary.Config.Execution.DryRun,
                summary.Config.Execution.AllowLiveOrders,
                summary.Config.Portfolio.StartingCapital,
                summary.Config.Portfolio.AccountRiskBudgetPct,
                summary.Config.Portfolio.MaxPositionNotionalPct,
                summary.Config.Portfolio.MaxConcurrentPositions,
                summary.Config.Portfolio.CashReservePct,
                summary.Config.Portfolio.MaxNewEntriesPerSession,
                summary.Config.Strategies))
            .OrderByDescending(sleeve => sleeve.ReferencedStrategyPaths.Count > 0)
            .ThenBy(sleeve => sleeve.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // Formats a stable key matching StrategyArtifactIdentity across catalog and grant records.
    private static string IdentityKey(StrategyArtifactIdentity identity) =>
        $"{identity.StrategyId}|{identity.SemanticVersion}|{identity.ContentSha256}";

    // Maps execution authorization enums to concise operator-facing status labels.
    private static string FormatAuthorization(StrategyExecutionAuthorization authorization) => authorization switch
    {
        StrategyExecutionAuthorization.PaperExperiment => "Paper Experiment",
        StrategyExecutionAuthorization.PaperShadow => "Paper Shadow",
        StrategyExecutionAuthorization.Validated => "Validated",
        _ => authorization.ToString()
    };
}
