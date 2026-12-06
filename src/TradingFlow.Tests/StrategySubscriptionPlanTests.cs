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

    // All 15 active catalog variants declare exact indicator masks, parity guards, catalyst windows, and admission profile keys.
    [Fact]
    public void FeatureSets_AllFifteenActiveVariantsEnforceParityGuardsAndProfileKeys()
    {
        var root = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        var active = catalog.GetSnapshot().ExecutableArtifacts
            .Where(artifact => !artifact.Identity.SemanticVersion.Contains("-gate-", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(15, active.Length);

        var runtimes = active.Select(artifact => new AuthorizedRuntimeStrategy(
            artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile)).ToArray();
        var plan = StrategySubscriptionPlan.Create(runtimes);
        var byKey = runtimes.Zip(plan.Consumers).ToDictionary(
            pair => $"{pair.First.Identity.StrategyId}@{pair.First.Identity.SemanticVersion}",
            pair => pair.Second,
            StringComparer.Ordinal);

        // Parity Guard 4: ORB 1.2.0 needs FiveMinuteRvol only; ORB 2.0.0 & 2.1.0 need zero 5m technicals and zero 5m snapshots.
        var orb12 = byKey["technical.opening-range-breakout@1.2.0"];
        Assert.Equal(IndicatorFeatureFlags.FiveMinuteRvol, orb12.Features.Flags);
        Assert.True(orb12.Features.RequiresFiveMinuteSnapshots);
        Assert.Equal(TimeSpan.Zero, orb12.Features.MaxCatalystLookback);

        foreach (var version in new[] { "2.0.0", "2.1.0" })
        {
            var orbRecipe = byKey[$"technical.opening-range-breakout@{version}"];
            Assert.Equal(IndicatorFeatureFlags.None, orbRecipe.Features.Flags);
            Assert.False(orbRecipe.Features.RequiresFiveMinuteSnapshots);
            Assert.Equal(TimeSpan.Zero, orbRecipe.Features.MaxCatalystLookback);
        }

        // Parity Guards 1 & 2: every swing variant keeps Atr14 + DailyRvol and never requires 5m snapshots.
        var swingEntries = byKey.Where(pair => !pair.Key.StartsWith("technical.opening-range-breakout@", StringComparison.Ordinal)).ToArray();
        Assert.Equal(12, swingEntries.Length);
        foreach (var (_, sub) in swingEntries)
        {
            Assert.True(sub.Features.Flags.HasFlag(IndicatorFeatureFlags.Atr14));
            Assert.True(sub.Features.Flags.HasFlag(IndicatorFeatureFlags.DailyRvol));
            Assert.False(sub.Features.RequiresFiveMinuteSnapshots);
        }

        // Parity Guard 1 (MTR-14 treatments): EMA21 1.1.0 variants keep BOTH Atr14 (entry bands) and Mtr14 (stops/targets).
        foreach (var id in new[] { "technical.ema21-trend-pullback@1.1.0", "technical.ema21-rejection-short@1.1.0" })
        {
            var mtr = byKey[id];
            Assert.Equal(IndicatorFeatureFlags.Atr14 | IndicatorFeatureFlags.Mtr14 | IndicatorFeatureFlags.DailyRvol |
                IndicatorFeatureFlags.Ema21 | IndicatorFeatureFlags.Sma50, mtr.Features.Flags);
        }

        // Parity Guard 3: Bollinger Squeeze Breakout 1.0.0 omits YAML ADR%/ADV and requests Bollinger20 + Atr14 + DailyRvol.
        var bsb = byKey["technical.bollinger-squeeze-breakout@1.0.0"];
        Assert.Null(bsb.Strategy.EntryRules.MinAverageRangePct);
        Assert.Null(bsb.Strategy.EntryRules.MinAverageDollarVolume);
        Assert.Equal(IndicatorFeatureFlags.Atr14 | IndicatorFeatureFlags.DailyRvol | IndicatorFeatureFlags.Bollinger20, bsb.Features.Flags);

        // News ORB & Rubber Band declare non-zero catalyst windows; v2 previous-session-close window allocates >= 120h and MTR-14.
        Assert.True(byKey["technical.news-orb-swing@1.0.0"].Features.MaxCatalystLookback > TimeSpan.FromHours(40));
        Assert.True(byKey["technical.news-orb-breakdown@1.0.0"].Features.MaxCatalystLookback > TimeSpan.FromHours(40));
        Assert.True(byKey["technical.news-orb-swing@2.0.0"].Features.MaxCatalystLookback >= TimeSpan.FromHours(120));
        Assert.True(byKey["technical.news-orb-breakdown@2.0.0"].Features.MaxCatalystLookback >= TimeSpan.FromHours(120));
        Assert.True(byKey["technical.news-orb-swing@2.0.0"].Features.Flags.HasFlag(IndicatorFeatureFlags.Atr14 | IndicatorFeatureFlags.Mtr14 | IndicatorFeatureFlags.DailyRvol));
        Assert.True(byKey["technical.news-orb-breakdown@2.0.0"].Features.Flags.HasFlag(IndicatorFeatureFlags.Atr14 | IndicatorFeatureFlags.Mtr14 | IndicatorFeatureFlags.DailyRvol));
        Assert.True(byKey["technical.rubber-band-reclaim@1.0.0"].Features.MaxCatalystLookback >= TimeSpan.FromHours(72));
        Assert.Equal(TimeSpan.Zero, byKey["technical.parabolic-exhaustion-short@1.0.0"].Features.MaxCatalystLookback);

        // Admission profile DerivedIndicatorProfileVersion (2.4.0 vs 2.5.0) produces distinct indicator keys.
        Assert.NotEqual(
            byKey["technical.bollinger-squeeze-breakout@1.0.0"].GetIndicatorKey("1d"),
            byKey["technical.ema21-trend-pullback@1.0.0"].GetIndicatorKey("1d"));
    }

    // Generic config-driven strategies declare exact flags for SMA stacks, RSI-2/SMA200, technical factors, VWAP targets,
    // execution confirmation, and non-5m intraday RVOL without strategy-name branching.
    [Fact]
    public void ResolveFeatureSet_CoversGenericRulesConfirmationTechnicalFactorsAndNon5mIntradayRvol()
    {
        var seed = Seed();

        var smaStack = seed with { EntryRules = seed.EntryRules with { TrendFilter = "sma_stack_10_20_50" } };
        var smaStackFlags = StrategySubscriptionPlan.ResolveFeatureSet(smaStack).Flags;
        Assert.True(smaStackFlags.HasFlag(IndicatorFeatureFlags.Sma10 | IndicatorFeatureFlags.Sma20 | IndicatorFeatureFlags.Sma50));
        Assert.False(smaStackFlags.HasFlag(IndicatorFeatureFlags.Ema50));

        var rsi2 = seed with { EntryRules = seed.EntryRules with { SetupType = "rsi2_oversold", MaxReversionRsi2 = 10m } };
        Assert.True(StrategySubscriptionPlan.ResolveFeatureSet(rsi2).Flags.HasFlag(IndicatorFeatureFlags.Rsi2 | IndicatorFeatureFlags.Sma200));

        var atrDist = seed with { EntryRules = seed.EntryRules with { TechnicalFactor = new(TechnicalFactorRules.AtrDistance, 20, MaxValue: 2m) } };
        Assert.True(StrategySubscriptionPlan.ResolveFeatureSet(atrDist).Flags.HasFlag(IndicatorFeatureFlags.Sma20));

        var squeezeFactor = seed with { EntryRules = seed.EntryRules with { TechnicalFactor = new(TechnicalFactorRules.Squeeze, 20, MaxValue: 0.2m) } };
        Assert.True(StrategySubscriptionPlan.ResolveFeatureSet(squeezeFactor).Flags.HasFlag(IndicatorFeatureFlags.Bollinger20));

        var vwapTarget = seed with { ExitRules = seed.ExitRules with { ProfitTargetMode = "vwap" } };
        Assert.True(StrategySubscriptionPlan.ResolveFeatureSet(vwapTarget).Flags.HasFlag(IndicatorFeatureFlags.Vwap));

        var confirmed = seed with
        {
            Execution = seed.Execution with
            {
                Timeframe = "5m",
                Confirmation = new ExecutionConfirmationRules(true, 3, "none", "ema10_above_ema20", "macd_positive")
            }
        };
        var confirmedFlags = StrategySubscriptionPlan.ResolveFeatureSet(confirmed).Flags;
        Assert.True(confirmedFlags.HasFlag(IndicatorFeatureFlags.DailyRvol | IndicatorFeatureFlags.FiveMinuteRvol |
            IndicatorFeatureFlags.Ema10 | IndicatorFeatureFlags.Ema20 | IndicatorFeatureFlags.Macd));

        var hourlyIntraday = seed with
        {
            Timeframe = "1h",
            Research = new("intraday", 30),
            Execution = seed.Execution with { Timeframe = "1h" },
            EntryRules = seed.EntryRules with { MinVolumeSpike = 1.5m }
        };
        Assert.True(StrategySubscriptionPlan.ResolveFeatureSet(hourlyIntraday).Flags.HasFlag(IndicatorFeatureFlags.FiveMinuteRvol));
    }

    // Timeframe-scoped feature resolution isolates secondary confluence and execution-confirmation flags from primary daily projections.
    [Fact]
    public void ResolveFeatureFlagsForTimeframe_IsolatesConfluenceAndConfirmationFromPrimaryTimeframe()
    {
        var dailyOnly = Seed() with { Confluence = new(false, "1h", 20, "none") };
        var withHourlyConfluence = dailyOnly with { Confluence = new(true, "1h", 20, "none") };

        var dailyFlagsWithoutConfluence = StrategySubscriptionPlan.ResolveFeatureFlagsForTimeframe(dailyOnly, "1d");
        var dailyFlagsWithConfluence = StrategySubscriptionPlan.ResolveFeatureFlagsForTimeframe(withHourlyConfluence, "1d");
        var hourlyConfluenceFlags = StrategySubscriptionPlan.ResolveFeatureFlagsForTimeframe(withHourlyConfluence, "1h");

        Assert.Equal(dailyFlagsWithoutConfluence, dailyFlagsWithConfluence);
        Assert.Equal(IndicatorFeatureFlags.Macd | IndicatorFeatureFlags.Ema20, hourlyConfluenceFlags);

        var sameFrameConfluence = dailyOnly with { Confluence = new(true, "1d", 50, "not_bearish") };
        var sameFrameFlags = StrategySubscriptionPlan.ResolveFeatureFlagsForTimeframe(sameFrameConfluence, "1d");
        Assert.True(sameFrameFlags.HasFlag(IndicatorFeatureFlags.Macd | IndicatorFeatureFlags.Ema50));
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
