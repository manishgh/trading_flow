using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Tests;

/// <summary>Runs that name something only the removed same-day backtest supported are refused before any market data is read.</summary>
public sealed class BacktestRunnerRefusalTests
{
    /// <summary>Each unsupported choice stops the run with its own reason instead of being ignored by the daily replay.</summary>
    [Theory]
    [InlineData("same_day_policy", "same-day (opening-range) backtest was removed")]
    [InlineData("same_day_strategy", "same-day (opening-range) backtest was removed")]
    [InlineData("commission_per_share", "commission_per_share")]
    [InlineData("max_gross_exposure", "max_gross_exposure_pct")]
    [InlineData("opening_volume_ranking", "09:35 New York")]
    public async Task UnsupportedChoice_IsRefusedBeforeMarketData(string choice, string reason)
    {
        using var folder = new TemporaryFolder();
        var reader = new SimpleYamlReader();
        var root = TestRepository.FindRoot();
        var run = reader.ReadBacktestRun(Path.Combine(root, "configs", "backtest", "swing-backtest-profile.yaml"));
        var strategy = StrategyDecisionKernelTests.CreateRequest().Strategy with { StrategyId = "fixture.refusal" };
        run = run with
        {
            Tickers = ["ABC"], RawRoot = Path.Combine(folder.Path, "raw"), NormalizedRoot = Path.Combine(folder.Path, "normalized"),
            ResultsRoot = Path.Combine(folder.Path, "results"),
            TimeWindow = new("fixed", 1, new(2026, 10, 1, 4, 0, 0, TimeSpan.Zero), new(2026, 10, 2, 4, 0, 0, TimeSpan.Zero), 1),
            Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode, SelectedSourceTickers = ["ABC"] }
        };
        (run, strategy) = choice switch
        {
            "same_day_policy" => (run with { Engine = run.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.IntradayRthFiveMinuteV1 } }, strategy),
            "same_day_strategy" => (run, reader.ReadStrategy(RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml")) with { StrategyId = "fixture.refusal" }),
            "commission_per_share" => (run with { Portfolio = run.Portfolio with { CommissionPerShare = 0.0035m } }, strategy),
            "max_gross_exposure" => (run with { Portfolio = run.Portfolio with { MaxGrossExposurePct = 400m } }, strategy),
            _ => (run with { Universe = run.Universe! with { DailyEligibility = new(5m, DailyScreenPriceBasis.PriorClose, 14, MinHistorySessions: 14),
                DailyRanking = new() } }, strategy)
        };
        var runner = new BacktestRunner(reader, RetiredStrategyFixtures.Catalog(reader),
            marketDataProviderFactory: _ => throw new InvalidDataException("Market data was requested."));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(run, [strategy], DateTimeOffset.UtcNow,
            Path.Combine(folder.Path, "result.json"), default));

        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }
}
