using TradingFlow.Engine.Configuration;

namespace TradingFlow.Tests;

/// <summary>
/// A small test-owned repository with the layout of the real one (configs/strategy-catalog.json, configs/backtest/strategies
/// and a run profile). Its neutral daily strategies let tests exercise the shared engine without depending on a strategy of
/// the desk; the opening-range file is the kept version. Checked-in fixtures are source.
/// </summary>
internal static class TestStrategies
{
    /// <summary>The fixture repository root.</summary>
    public static string Root => Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Tests", "Fixtures", "TestStrategies");

    /// <summary>The fixture's lifecycle catalog with its admission profiles.</summary>
    public static string CatalogPath => Path.Combine(Root, "configs", "strategy-catalog.json");

    /// <summary>A test strategy file by name.</summary>
    public static string Strategy(string fileName) => Path.Combine(Root, "configs", "backtest", "strategies", fileName);

    /// <summary>A test run profile by name.</summary>
    public static string Profile(string fileName) => Path.Combine(Root, "configs", "backtest", fileName);

    /// <summary>The fixture catalog, which validates and identifies the files exactly as the real catalog does.</summary>
    public static StrategyArtifactCatalog Catalog(SimpleYamlReader? reader = null) =>
        new(Root, CatalogPath, reader ?? new SimpleYamlReader());
}
