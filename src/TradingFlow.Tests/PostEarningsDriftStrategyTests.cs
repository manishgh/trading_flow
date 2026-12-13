using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Tests;

public sealed class PostEarningsDriftStrategyTests
{
    [Fact]
    public void PostEarningsDriftV1_LoadsWithStrictEarningsOnlyPeadRulesAndRemainsResearchOnly()
    {
        var root = TestRepository.FindRoot();
        var catalog = new StrategyArtifactCatalog(
            root,
            Path.Combine(root, "configs", "strategy-catalog.json"),
            new SimpleYamlReader());

        var artifact = Assert.Single(catalog.GetSnapshot().ExecutableArtifacts, item =>
            item.Identity.StrategyId == "technical.post-earnings-drift" &&
            item.Identity.SemanticVersion == "1.0.0");

        Assert.Equal(StrategyArtifactDisposition.Research, artifact.Disposition);
        Assert.Equal(StrategyLifecycleState.Research, artifact.EffectiveLifecycle);
        Assert.Contains("PF 0.71", catalog.GetDisabledReason(artifact));
        Assert.DoesNotContain(catalog.GetSelectable(StrategySelectionMode.Backtest), item => item.Identity == artifact.Identity);
        Assert.DoesNotContain(catalog.GetSelectable(StrategySelectionMode.RunPaperShadow), item => item.Identity == artifact.Identity);
        Assert.DoesNotContain(catalog.GetSelectable(StrategySelectionMode.RunPaperExperiment), item => item.Identity == artifact.Identity);
        Assert.DoesNotContain(catalog.GetSelectable(StrategySelectionMode.RunLive), item => item.Identity == artifact.Identity);

        var strategy = artifact.ResolvedStrategy;
        Assert.Equal("1d", strategy.Timeframe);
        Assert.Equal("long", strategy.Direction);
        Assert.Equal("news_orb_swing", strategy.EntryRules.SetupType);
        Assert.Equal("earnings", strategy.EntryRules.AllowedCatalystCategories);
        Assert.True(strategy.EntryRules.UsePreviousSessionCloseNewsWindow);
        Assert.True(strategy.EntryRules.VetoContradictoryGuidance);
        Assert.Equal(-0.15m, strategy.EntryRules.VetoNewsSentimentBelow);
        Assert.Equal(5, strategy.EntryRules.CatalystReceiptDelayMinutes);
        Assert.Equal(15, strategy.EntryRules.OpeningRangeMinutes);
        Assert.Equal(1.5m, strategy.EntryRules.MinOpeningRelativeVolume);
        Assert.Equal(0.50m, strategy.EntryRules.MinGapUpAtr);
        Assert.Equal(0.60m, strategy.EntryRules.MinCloseLocationValue);
        Assert.True(strategy.EntryRules.RequireDailyCloseAboveOpeningRangeHigh);
        Assert.True(strategy.EntryRules.RequireDailyCloseAboveSessionVwap);
        Assert.Equal("close_vs_52w_high_descending", strategy.EntryRules.PortfolioRankMode);

        Assert.Equal(1.5m, strategy.ExitRules.StopAtrMultiple);
        Assert.Equal("mtr14", strategy.ExitRules.VolatilityUnit);
        Assert.Equal(3.0m, strategy.ExitRules.TargetRMultiple);
        Assert.Equal(10, strategy.ExitRules.MaxHoldBars);
        Assert.True(strategy.ExitRules.CheckProtectiveStopsOnFillDay);

        Assert.Equal(0.50m, strategy.Execution.MaxChaseOpenGapR);
        Assert.Equal(0.35m, strategy.Execution.MaxAdverseOpenGapR);
        Assert.Equal("keep_and_exit_next_open", strategy.Execution.OpeningGapPolicy);
    }
}
