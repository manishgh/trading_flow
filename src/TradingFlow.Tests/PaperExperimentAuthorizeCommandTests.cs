using System.Text.Json;
using TradingFlow.Cli;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

/// <summary>
/// Focused tests verifying <see cref="PaperExperimentAuthorizeCommand"/> registers immutable experiment artifacts,
/// records idempotent PaperExperiment grants in strategy-authorizations.db, and exposes them in ConfigCatalogService.
/// </summary>
public sealed class PaperExperimentAuthorizeCommandTests
{
    /// <summary>
    /// Authorizing an enabled canonical strategy registers its immutable experiment artifact, creates an active
    /// PaperExperiment grant, makes it selectable in RunPaperExperiment mode, and succeeds idempotently on repeat calls.
    /// </summary>
    [Fact]
    public async Task RunAsync_AuthorizesBollingerCoreAndIsIdempotent()
    {
        var repoRoot = TestRepository.FindRoot();
        var tempDataRoot = Path.Combine(Path.GetTempPath(), $"tf-paper-auth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDataRoot);
        try
        {
            var args = new[]
            {
                "--repo-root", repoRoot,
                "--data-root", tempDataRoot,
                "--strategy-id", "technical.bollinger-squeeze-breakout",
                "--version", "1.2.0",
                "--actor", "operator@example.com",
                "--reason", "Unit test paper-experiment authorization"
            };

            using var firstOut = new StringWriter();
            var rc1 = await PaperExperimentAuthorizeCommand.RunAsync(args, firstOut);
            Assert.Equal(0, rc1);
            using var firstDoc = JsonDocument.Parse(firstOut.ToString());
            Assert.False(firstDoc.RootElement.GetProperty("alreadyAuthorized").GetBoolean());
            var decisionId = firstDoc.RootElement.GetProperty("decisionId").GetString();
            Assert.StartsWith("paper-experiment-grant-", decisionId, StringComparison.Ordinal);

            // Second call converges cleanly without throwing duplicate grant error.
            using var secondOut = new StringWriter();
            var rc2 = await PaperExperimentAuthorizeCommand.RunAsync(args, secondOut);
            Assert.Equal(0, rc2);
            using var secondDoc = JsonDocument.Parse(secondOut.ToString());
            Assert.True(secondDoc.RootElement.GetProperty("alreadyAuthorized").GetBoolean());
            Assert.Equal(decisionId, secondDoc.RootElement.GetProperty("decisionId").GetString());

            // Verify ConfigCatalogService now offers the strategy in RunPaperExperiment mode.
            var reader = new SimpleYamlReader();
            var strategyCatalog = new StrategyArtifactCatalog(
                repoRoot,
                Path.Combine(repoRoot, "configs", "strategy-catalog.json"),
                reader);
            var experimentStore = new StrategyExperimentArtifactStore(
                Path.Combine(tempDataRoot, "strategy-artifacts", "paper-experiments"),
                strategyCatalog,
                reader,
                AtomicFileArtifactWriter.Instance);
            var evidenceRoot = Path.Combine(tempDataRoot, "research", "evidence");
            var artifactStore = new FileSystemImmutableArtifactStore(
                new ImmutableArtifactStoreOptions(Path.Combine(evidenceRoot, "objects")));
            var evidenceCatalog = new SqliteEvidenceCatalog(
                new EvidenceCatalogOptions(Path.Combine(evidenceRoot, "catalog.db"), EvidenceCatalogOpenMode.BootstrapNew),
                artifactStore);
            var promotionRegistry = new SqliteStrategyPromotionRegistry(
                new StrategyPromotionRegistryOptions(
                    Path.Combine(evidenceRoot, "strategy-authorizations.db"),
                    StrategyPromotionRegistryOpenMode.OpenExisting),
                evidenceCatalog,
                evidenceCatalog,
                artifactStore,
                new DenyAllPromotionPrincipalAuthorizer(),
                experimentStore);
            var paths = new ProjectPaths(repoRoot, tempDataRoot, Path.Combine(tempDataRoot, "cache"));
            var configCatalog = new ConfigCatalogService(paths, reader, strategyCatalog, experimentStore, promotionRegistry);

            var selectable = await configCatalog.GetStrategiesAsync(StrategySelectionMode.RunPaperExperiment);
            var option = Assert.Single(selectable);
            Assert.Equal("technical.bollinger-squeeze-breakout", option.Identity.StrategyId);
            Assert.Equal("1.2.0", option.Identity.SemanticVersion);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDataRoot, recursive: true);
        }
    }
}
