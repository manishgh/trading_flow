using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class StrategySubscriptionPlanTests
{
    // Mixed consumers retain independent decision clocks and calculation settings while sharing the native candle union.
    [Fact]
    public void MixedConsumers_UnionNativeFramesAndSeparateCompleteCalculationKeys()
    {
        var daily = Seed() with { Research = new("swing", 300), Dependencies = new(300, 30, 20) };
        var hourly = daily with { StrategyId = "generic.hourly", Timeframe = "1h", Research = new("intraday", 40),
            Execution = daily.Execution with { Timeframe = "5m" }, Dependencies = new(300, 40, 25),
            Confluence = daily.Confluence with { Enabled = true, Timeframe = "15m" } };
        var plan = StrategySubscriptionPlan.Create([daily, hourly]);
        Assert.Equal(["5m", "15m", "1h", "1d"], plan.NativeTimeframes);
        Assert.Equal("swing", plan.Consumers[0].Horizon);
        Assert.Equal("day", plan.Consumers[1].Horizon);
        Assert.NotEqual(plan.Consumers[0].GetIndicatorKey("1d"), plan.Consumers[1].GetIndicatorKey("1d"));
        var sameSettings = StrategySubscriptionPlan.Create([hourly with { Dependencies = daily.Dependencies }]).Consumers[0];
        Assert.Equal(plan.Consumers[0].GetIndicatorKey("1d"), sameSettings.GetIndicatorKey("1d"));
        var raw = StrategySubscriptionPlan.Create([daily], operationalRules:
            MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" }).Consumers[0];
        Assert.NotEqual(plan.Consumers[0].IndicatorKey, raw.IndicatorKey);
        Assert.Equal(plan.NativeTimeframes, RunConfigWriter.ResolveDownloadTimeframes(Profile() with { Intervals = [] }, [daily, hourly]));
    }

    // New generic intraday declarations pass the ordinary YAML reader without an opening-range-specific family.
    [Fact]
    public void OptionalDeclarations_RoundTripAndPreserveAbsentCanonicalFields()
    {
        var legacy = Seed();
        Assert.DoesNotContain("Dependencies", JsonSerializer.Serialize(legacy), StringComparison.Ordinal);
        var strategy = legacy with { Timeframe = "1h", Research = new("intraday", 30),
            Execution = legacy.Execution with { Timeframe = "5m" }, Dependencies = new(120, 30, 20) };
        var path = Path.Combine(Path.GetTempPath(), "tf-subscriptions-" + Guid.NewGuid().ToString("N") + ".yaml");
        try
        {
            File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(strategy));
            Assert.Equal(strategy, new SimpleYamlReader().ReadStrategy(path));
            File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(strategy).Replace(
                "relative_volume_minimum_valid_samples: 20", "relative_volume_minimum_valid_samples: 31", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => new SimpleYamlReader().ReadStrategy(path));
        }
        finally { File.Delete(path); }
    }

    // Session-slot history and indicator bars are independent units; early-close sessions contribute only their real bar capacity.
    [Fact]
    public void CalendarResolution_ComposesIntradayBarsAndSessionHistory()
    {
        var seed = Seed();
        var strategy = seed with { Timeframe = "1h", Research = new("intraday", 20), Dependencies = new(260),
            Execution = seed.Execution with { Timeframe = "1h" }, Confluence = seed.Confluence with { Enabled = false } };
        var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var calendar = Calendar(new(2026, 1, 1), new(2026, 11, 10));
        var run = Profile() with { TimeWindow = new("fixed", 10, start, start.AddDays(8), 0) };
        var resolved = BacktestWarmupResolver.ResolveCalendar(run, [strategy], start, start.AddDays(8), calendar);
        Assert.Equal(65, resolved.Engine.Warmup!.EffectiveSessions); // 09:30-13:00 supplies four completed hourly bars.
        Assert.Equal(260, resolved.Engine.IndicatorWarmupBars);
        Assert.Throws<InvalidOperationException>(() => BacktestWarmupResolver.ResolveCalendar(run with {
            TimeWindow = run.TimeWindow with { WarmupSessions = 20 } }, [strategy], start, start.AddDays(8), calendar));
    }

    // Test fixtures use the strict normal parser and fixed source files, never operator data or providers.
    private static StrategyDefinition Seed()
    {
        var source = new SimpleYamlReader().ReadStrategy(Path.Combine(TestRepository.FindRoot(),
            "configs", "backtest", "strategies", "bollinger-squeeze-breakout.bt-v1.yaml"));
        return source with { Regime = null, Execution = source.Execution with { OpeningGapPolicy = null },
            EntryRules = source.EntryRules with { SetupType = "momentum", BollingerSqueezeLookbackBars = 0,
                MaxBollingerWidthPercentile = null } };
    }

    // The ordinary saved profile supplies stable execution defaults for each declaration test.
    private static BacktestRunConfig Profile() => new SimpleYamlReader().ReadBacktestRun(Path.Combine(TestRepository.FindRoot(),
        "configs", "backtest", "swing-backtest-profile.yaml"));

    // Every explicit date has metadata, including closed weekends and shortened regular sessions.
    private static Dictionary<DateOnly, MarketSessionSchedule> Calendar(DateOnly from, DateOnly through)
    {
        var result = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var date = from; date <= through; date = date.AddDays(1))
            result.Add(date, date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                ? MarketSessionSchedule.Closed(date) : new(date, true, new(9, 30), new(13, 0)));
        return result;
    }
}
