using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class BacktestExecutionProfileResolverTests
{
    /// <summary>Automatic selection leaves all existing swing assumptions unchanged.</summary>
    [Fact]
    public void SwingProfile_PreservesExistingSettings()
    {
        var profile = Profile();
        var strategy = new SimpleYamlReader().ReadStrategy(RetiredStrategyFixtures.Strategy("swing-connors-rsi2-sma5-risk-managed.bt-v7.yaml"));
        Assert.Equal(profile, BacktestExecutionProfileResolver.Resolve(profile, [strategy]));
        Assert.Throws<InvalidOperationException>(() => BacktestExecutionProfileResolver.Resolve(profile, [strategy, DayStrategy()]));
        Assert.Throws<InvalidOperationException>(() => BacktestExecutionProfileResolver.Resolve(profile, [strategy], ExecutionReplayPolicy.IntradayRthFiveMinuteV1));
    }

    /// <summary>The same-day backtest was removed: its strategies and replay policies are refused with that reason.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(ExecutionReplayPolicy.DailyRthFiveMinuteV1)]
    [InlineData(ExecutionReplayPolicy.IntradayRthFiveMinuteStopMarketV1)]
    public void SameDayStrategy_IsRefusedWithTheRemovalReason(string? policy)
    {
        var error = Assert.Throws<InvalidOperationException>(() => BacktestExecutionProfileResolver.Resolve(Profile(), [DayStrategy()], policy));
        Assert.Equal(ExecutionReplayPolicy.RemovedIntradayReplayMessage, error.Message);
    }

    /// <summary>Reads only the immutable source-controlled profile; no provider requests or generated files are used.</summary>
    private static BacktestRunConfig Profile() => new SimpleYamlReader().ReadBacktestRun(
        Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml"));

    /// <summary>Reads one retired same-day recipe to prove it is refused.</summary>
    private static StrategyDefinition DayStrategy() => new SimpleYamlReader().ReadStrategy(
        RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml"));
}
