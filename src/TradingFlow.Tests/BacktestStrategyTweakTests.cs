using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class BacktestStrategyTweakTests
{
    [Fact]
    public async Task RegisterBacktestTweak_CreatesImmutableResearchOnlyVariantSelectableOnlyInBacktest()
    {
        var root = TestRepository.FindRoot();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"tf-backtest-tweak-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var reader = new SimpleYamlReader();
            var sourceCatalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
            var experimentStore = new StrategyExperimentArtifactStore(
                Path.Combine(tempRoot, "experiments"),
                sourceCatalog,
                reader,
                AtomicFileArtifactWriter.Instance);
            var immutableStore = new FileSystemImmutableArtifactStore(
                new ImmutableArtifactStoreOptions(Path.Combine(tempRoot, "objects")));
            var evidenceCatalog = new SqliteEvidenceCatalog(
                new EvidenceCatalogOptions(Path.Combine(tempRoot, "evidence.db"), EvidenceCatalogOpenMode.BootstrapNew),
                immutableStore);
            var registry = new SqliteStrategyPromotionRegistry(
                new StrategyPromotionRegistryOptions(Path.Combine(tempRoot, "auth.db"), StrategyPromotionRegistryOpenMode.BootstrapNew),
                evidenceCatalog,
                evidenceCatalog,
                immutableStore,
                new DenyAllPromotionPrincipalAuthorizer(),
                experimentStore);
            var paths = new ProjectPaths(root, tempRoot, Path.Combine(tempRoot, "cache"));
            var writer = new RunConfigWriter(paths, reader, AtomicFileArtifactWriter.Instance, sourceCatalog, experimentStore, registry);
            var configCatalog = new ConfigCatalogService(paths, reader, sourceCatalog, experimentStore, registry);

            var sourcePath = "configs/backtest/strategies/bollinger-squeeze-breakout.bt-v1.2-3r.yaml";
            var tweaked = writer.RegisterBacktestTweak(
                sourcePath,
                stopAtrMultiple: 1.5m,
                targetRMultiple: 2.5m,
                maxHoldBars: 12,
                enableAtrTrailingStop: true,
                trailingStopAtrMultiple: 1.75m,
                slippageBps: 8.0m,
                actor: "tester");

            Assert.Equal("technical.bollinger-squeeze-breakout", tweaked.Identity.StrategyId);
            Assert.StartsWith("1.2.0-tweak.", tweaked.Identity.SemanticVersion, StringComparison.Ordinal);
            Assert.Equal(StrategyLifecycleState.Research, tweaked.EffectiveLifecycle);
            Assert.Equal(1.5m, tweaked.ResolvedStrategy.ExitRules.StopAtrMultiple);
            Assert.Equal(2.5m, tweaked.ResolvedStrategy.ExitRules.TargetRMultiple);
            Assert.Equal(12, tweaked.ResolvedStrategy.ExitRules.MaxHoldBars);
            Assert.True(tweaked.ResolvedStrategy.ExitRules.EnableAtrTrailingStop);
            Assert.Equal(1.75m, tweaked.ResolvedStrategy.ExitRules.TrailingStopAtrMultiple);
            Assert.Equal(8.0m, tweaked.ResolvedStrategy.Execution.SlippageBps);

            // Idempotent re-registration with identical tweaks returns the exact same identity.
            var replay = writer.RegisterBacktestTweak(sourcePath, 1.5m, 2.5m, 12, true, 1.75m, 8.0m, "tester");
            Assert.Equal(tweaked.Identity, replay.Identity);

            // Selectable in Backtest, strictly excluded from Paper/Live.
            var backtestChoices = await configCatalog.GetStrategiesAsync(StrategySelectionMode.Backtest);
            Assert.Contains(backtestChoices, c => c.Identity == tweaked.Identity);
            Assert.DoesNotContain(await configCatalog.GetStrategiesAsync(StrategySelectionMode.RunPaperExperiment), c => c.Identity == tweaked.Identity);
            Assert.DoesNotContain(await configCatalog.GetStrategiesAsync(StrategySelectionMode.RunPaperShadow), c => c.Identity == tweaked.Identity);
            Assert.DoesNotContain(await configCatalog.GetStrategiesAsync(StrategySelectionMode.RunLive), c => c.Identity == tweaked.Identity);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
            }
        }
    }
}
