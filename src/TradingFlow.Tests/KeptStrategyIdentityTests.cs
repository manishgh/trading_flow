using System.Text;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Tests;

/// <summary>
/// Pins every strategy of the desk to its recorded identity, so removing other strategies or their code can never silently
/// change what a kept version is.
/// </summary>
public sealed class KeptStrategyIdentityTests
{
    // The content hash of every strategy in the catalog; a change of any rule needs a new version.
    [Theory]
    [InlineData("technical.bollinger-squeeze-breakout", "1.2.0", "d4a3d0e13f1eb0fb40432495c6da95eab217b9e928ee81803e7c5a5b2d63b8ea")]
    [InlineData("technical.bollinger-squeeze-breakdown", "1.0.0", "2f72d5dff08f71c823c887999cb763f70dfee95eddde13885ca59c8977a205e5")]
    [InlineData("technical.bollinger-squeeze-breakdown", "1.1.0", "018659a9aa1444337e41356b39037a4f6e3550952d4bc6549d4f9961b7bfd4b7")]
    [InlineData("technical.rubber-band-reclaim", "2.0.0", "b43a0d0f01de6ec3c1b8f6d1bfbdccb0b7f206462b238ed3ac9bb5d6e0f0a5df")]
    [InlineData("technical.ema21-trend-pullback", "3.1.0", "d69853290d13cf0d7b1a4bd2456e88af83e2746d43a088eb4442051b29a18de5")]
    [InlineData("technical.minervini-vcp", "1.0.0", "895f2d20fa04da13628277b165f15473a5e2c60a7cd5a5072a35cd60b1deb9db")]
    [InlineData("technical.minervini-vcp", "1.1.0", "d538fd0e7e2ab4be7fa5c04d4fc151030d519e5708c45e205007bf859762744e")]
    [InlineData("technical.minervini-vcp", "1.2.0", "066b3ca75f303caaca74c72f4702cc0a4c6cebd958eada53912a7229ac86491f")]
    [InlineData("technical.oneil-canslim", "1.0.0", "dba047bb8e2d7e855edc514b8555e52299609d64a057cbbef521d70cc4d907a3")]
    [InlineData("technical.oneil-canslim", "1.1.0", "4dbeafa0835ff7ea180f3f7676ea7b7930e3daa354aa64480c04d9aad907f913")]
    [InlineData("technical.oneil-canslim", "1.2.0", "2052132dc326227bfb1e08852e92af3193402b8bb77987ed4515666acbb3b277")]
    // 1.0.0 as the signal record of 30 December 2026 names it.
    [InlineData("technical.calm-breakout", "1.0.0", "cf7f0f019610282f473364987061b937552725dcf3f8cd0e2ecb719a693941d4")]
    [InlineData("technical.calm-breakout", "1.1.0", "6eaa8c12da72dc8535bb6d2b9597f86ba2147792294be494fe556da5265ada90")]
    [InlineData("technical.parabolic-short", "1.0.0", "d48aefacab71600cb15e64ff9d49d2b001affa52c4118f9a78a06c70f7519922")]
    [InlineData("technical.parabolic-short", "1.1.0", "7c58317c666447f501d85e6ee990837b4b70cab901d92a368951fcfcb7f87a12")]
    [InlineData("technical.opening-range-breakout", "1.2.0", "bc73189a1c26ae2741402c2ad84a3a3e88aec709d43253590f7c7fb3c6fdbcc4")]
    public void KeptStrategies_KeepTheirExactRules(string id, string version, string expectedHash)
    {
        var artifact = Assert.Single(CreateCatalog().GetSnapshot().ExecutableArtifacts,
            item => item.Identity.StrategyId == id && item.Identity.SemanticVersion == version);
        Assert.True(expectedHash == artifact.Identity.ContentSha256, $"{id}@{version} now has the content hash {artifact.Identity.ContentSha256}.");
    }

    // Optional lineage survives ordinary artifact serialization, and further derivation binds to its immediate source.
    [Fact]
    public void Lineage_RoundTripsAndFurtherDerivationUsesExactSourceIdentity()
    {
        var catalog = TestStrategies.Catalog();
        var artifacts = catalog.GetSelectable(StrategySelectionMode.Backtest);
        var derivedSource = Assert.Single(artifacts, artifact => artifact.Identity.StrategyId == "swing.test-daily-dip" && artifact.Identity.SemanticVersion == "1.1.0");
        var replay = EvidenceCanonicalJson.Deserialize<StrategyArtifact>(EvidenceCanonicalJson.SerializeToUtf8Bytes(derivedSource));
        Assert.Equal(derivedSource, replay);
        var derived = catalog.CreateDerivedArtifact(derivedSource, derivedSource.ResolvedStrategy, "1.1.1-research");
        Assert.Equal(derivedSource.Identity, derived.DerivedFromIdentity);
        Assert.Equal(derivedSource.Identity.ContentSha256, derived.DerivedFromContentSha256);
        var original = Assert.Single(artifacts, artifact => artifact.Identity.StrategyId == "swing.test-daily-dip" && artifact.Identity.SemanticVersion == "1.0.0");
        Assert.Equal(original.Identity, derivedSource.DerivedFromIdentity);
        Assert.DoesNotContain("derivedFromIdentity", Encoding.UTF8.GetString(
            EvidenceCanonicalJson.SerializeToUtf8Bytes(original)), StringComparison.Ordinal);
    }

    // Every run writes a snapshot of each strategy and checks it against the catalog identity before starting, so the
    // snapshot writer must keep every setting of every catalog strategy (ORB 2.1.0 runs failed at start on 11 November
    // 2026 because two settings were dropped).
    [Fact]
    public void EveryCatalogStrategy_SurvivesTheRunSnapshotRoundTrip()
    {
        var reader = new SimpleYamlReader();
        foreach (var artifact in AllArtifacts())
        {
            var path = Path.Combine(Path.GetTempPath(), "tf-snapshot-roundtrip-" + Guid.NewGuid().ToString("N") + ".yaml");
            try
            {
                File.WriteAllText(path, TradingFlow.Web.Services.RunConfigWriter.SerializeStrategyYaml(artifact.ResolvedStrategy));
                // Catalog labels live outside canonical strategy YAML; every persisted rule must still survive exactly.
                Assert.Equivalent(artifact.ResolvedStrategy with { CatalogResearch = null }, reader.ReadStrategy(path), strict: true);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    // Resolve only repository-owned configuration; tests never query providers or start a portfolio run.
    private static StrategyArtifactCatalog CreateCatalog()
    {
        var root = TestRepository.FindRoot();
        return new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), new SimpleYamlReader());
    }

    // The operator and test catalogs share the opening-range identity; test each exact artifact once.
    private static IReadOnlyList<StrategyArtifact> AllArtifacts() =>
        CreateCatalog().GetSnapshot().ExecutableArtifacts.Concat(TestStrategies.Catalog().GetSnapshot().ExecutableArtifacts)
            .DistinctBy(artifact => artifact.Identity).ToArray();
}
