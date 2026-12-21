using TradingFlow.Data.Evidence.Screens;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

/// <summary>
/// Focused tests for Phase 1 strategy-specific causal screening (ADR% cap, SMA200, Minervini Stage-2 template,
/// weighted RS, broad-market breadth), fast SPY EMA21 + breadth regime gates, clean VCP contraction breakout setup,
/// structural swing-low stop resolution, and strategy YAML round-trip / hash preservation.
/// </summary>
public sealed class Stage2AndMinerviniVcpTests
{
    [Fact]
    public void DailyScreen_EnforcesMaxAdrCap_Sma200_AndStage2TemplateCausally()
    {
        // Build 260 steadily rising sessions (Stage-2 uptrend) with ~2% daily range (ADR <= 4.5%).
        var steadyBars = BuildLinearBars("LEAD", startPrice: 50m, dailyStep: 0.40m, rangePct: 0.02m, count: 260, volume: 1_500_000m);
        // Build 260 volatile sessions (~8% daily range) to verify MaxAverageRangePercent rejects high-beta names.
        var volatileBars = BuildLinearBars("BETA", startPrice: 50m, dailyStep: 0.40m, rangePct: 0.08m, count: 260, volume: 1_500_000m);
        // Build 260 declining sessions to verify SMA200 and Stage-2 reject downtrends.
        var fallingBars = BuildLinearBars("WEAK", startPrice: 160m, dailyStep: -0.35m, rangePct: 0.02m, count: 260, volume: 1_500_000m);

        var stableRules = new DailyScreenRules(
            MinPrice: 15m,
            PriceBasis: DailyScreenPriceBasis.PriorClose,
            AverageLookbackSessions: 20,
            MinAverageDollarVolume: 20_000_000m,
            MinHistorySessions: 200,
            MinAverageRangePercent: 1.2m,
            MaxAverageRangePercent: 4.5m,
            RequirePriceAboveSma200: true);

        Assert.True(DailyScreen.Evaluate("LEAD", steadyBars, null, stableRules).Eligible);
        var betaResult = DailyScreen.Evaluate("BETA", volatileBars, null, stableRules);
        Assert.False(betaResult.Eligible);
        Assert.Contains("range", betaResult.Rejection ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var weakResult = DailyScreen.Evaluate("WEAK", fallingBars, null, stableRules);
        Assert.False(weakResult.Eligible);
        Assert.Equal("WEAK: price_not_above_sma200", weakResult.Rejection);

        var stage2Rules = new DailyScreenRules(
            MinPrice: 10m,
            PriceBasis: DailyScreenPriceBasis.PriorClose,
            AverageLookbackSessions: 20,
            MinAverageDollarVolume: 20_000_000m,
            MinHistorySessions: 200,
            MaxAverageRangePercent: 8.0m,
            RequireStage2Template: true);

        Assert.True(DailyScreen.Evaluate("LEAD", steadyBars, null, stage2Rules).Eligible);
        var weakStage2 = DailyScreen.Evaluate("WEAK", fallingBars, null, stage2Rules);
        Assert.False(weakStage2.Eligible);
        Assert.Equal("WEAK: stage2_trend_template_failed", weakStage2.Rejection);

        // Fewer than 220 bars cannot evaluate 20-day rising SMA200 -> fail closed (excludes recent IPOs).
        Assert.False(DailyScreen.IsStage2Template(steadyBars.Take(210).ToArray()));
    }

    [Fact]
    public void MinerviniWeightedRs_ComputesExactFourQuarterWeightedFormulaWithoutLookahead()
    {
        // Build 260 bars where index 255 is decision day D; prior close is index 254 (close = 200).
        // Closes at 254-63, 254-126, 254-189, 254-252 are 160, 140, 125, 100 respectively.
        var bars = new OhlcvBar[260];
        var day = new DateOnly(2025, 1, 2);
        for (var i = 0; i < bars.Length; i++)
        {
            var close = i switch
            {
                254 => 200m,
                254 - 63 => 160m,
                254 - 126 => 140m,
                254 - 189 => 125m,
                254 - 252 => 100m,
                // Put a huge future jump on decision day 255 to prove index 255 is NEVER read!
                255 => 9999m,
                _ => 150m
            };
            bars[i] = MakeBar("RS", day.AddDays(i), close, close * 1.01m, close * 0.99m, close, 1_000_000m);
        }

        var score = ResearchDailyScreenPublisher.MinerviniWeightedRs(bars, Array.Empty<ShareSplit>(), index: 255);

        Assert.NotNull(score);
        var expected = 0.40m * (200m / 160m - 1m)
            + 0.20m * (200m / 140m - 1m)
            + 0.20m * (200m / 125m - 1m)
            + 0.20m * (200m / 100m - 1m);
        Assert.Equal(expected, score!.Value, precision: 8);
    }

    [Fact]
    public void RegimeCalendar_EnforcesBenchmarkEma21AndCausalBreadthFailClosed()
    {
        // Build 86 daily SPY bars: steady uptrend for 80 bars (100 -> 179), then a 6-bar pullback to 166
        // that drops close BELOW EMA(21) (~171) while staying ABOVE rising SMA(50) (~155).
        var bars = new List<OhlcvBar>();
        var day = new DateOnly(2023, 1, 2);
        for (var i = 0; i < 80; i++)
        {
            var close = 100m + i * 1.0m;
            bars.Add(MakeBar("SPY", day.AddDays(i), close, close + 0.5m, close - 0.5m, close, 50_000_000m));
        }

        for (var i = 80; i < 86; i++)
        {
            var close = 166m;
            bars.Add(MakeBar("SPY", day.AddDays(i), close, close + 0.5m, close - 0.5m, close, 50_000_000m));
        }

        var pullbackDecisionDay = day.AddDays(85);
        var decisionUtc = new DateTimeOffset(pullbackDecisionDay.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero);

        var smaOnly = RegimeCalendarBuilder.Build(bars, smaPeriod: 50, risingLookback: 20, requireAboveEma21: false);
        var smaPlusEma21 = RegimeCalendarBuilder.Build(bars, smaPeriod: 50, risingLookback: 20, requireAboveEma21: true);

        Assert.Null(smaOnly.EntryDecisionFor(decisionUtc, "AAPL").Rejection);
        Assert.Equal(RegimeCalendar.MarketOffReason, smaPlusEma21.EntryDecisionFor(decisionUtc, "AAPL").Rejection);

        // Attach causal market breadth and verify >= 50% passes, < 50% blocks, missing fails closed.
        var breadthDayPass = day.AddDays(75);
        var breadthDayFail = day.AddDays(76);
        var breadthDayMissing = day.AddDays(77);
        var breadth = new Dictionary<DateOnly, MarketBreadthObservation>
        {
            [breadthDayPass] = new(breadthDayPass, 3000, 1800, 60.0m, 450, 15.0m),
            [breadthDayFail] = new(breadthDayFail, 3000, 1200, 40.0m, 200, 6.67m)
        };
        var withBreadth = smaOnly.WithMarketBreadth(50m, breadth);

        Assert.Null(withBreadth.EntryDecisionFor(new DateTimeOffset(breadthDayPass.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero), "AAPL").Rejection);
        var failDecision = withBreadth.EntryDecisionFor(new DateTimeOffset(breadthDayFail.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero), "AAPL");
        Assert.Equal(RegimeCalendar.MarketBreadthOffReason, failDecision.Rejection);

        var missingDecision = withBreadth.EntryDecisionFor(new DateTimeOffset(breadthDayMissing.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero), "AAPL");
        Assert.Equal(RegimeCalendar.MarketBreadthUnknownReason, missingDecision.Rejection);

        // Verify shared live/paper + Desk RegimeGateService.Evaluate enforces EMA21 and fails closed on missing breadth.
        var ema21Rule = new RegimeRules("SPY", RegimeRules.PriceAboveSma, 50, 20, RequireBenchmarkAboveEma21: true);
        Assert.Equal(RegimeCalendar.MarketOffReason, RegimeGateService.Evaluate(ema21Rule, bars, decisionUtc).Rejection);
        var breadthRule = new RegimeRules("SPY", RegimeRules.PriceAboveSma, 50, 20, MinMarketBreadthAboveSma50Pct: 50m);
        var passUtc = new DateTimeOffset(breadthDayPass.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero);
        Assert.Equal(RegimeCalendar.MarketBreadthUnknownReason, RegimeGateService.Evaluate(breadthRule, bars, passUtc).Rejection);
        Assert.Null(RegimeGateService.Evaluate(breadthRule, bars, passUtc, marketBreadth: breadth).Rejection);
        Assert.Equal(RegimeCalendar.MarketBreadthOffReason, RegimeGateService.Evaluate(breadthRule, bars, new DateTimeOffset(breadthDayFail.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero), marketBreadth: breadth).Rejection);
    }

    [Fact]
    public void MinerviniVcp_DetectsCleanContractionBreakout_RejectsViolations_AndResolvesSwingLowStop()
    {
        var repoRoot = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var strategy = reader.ReadStrategy(Path.Combine(repoRoot, "configs", "backtest", "strategies", "minervini-vcp.bt-v1.yaml"));
        var indicators = new IndicatorEngine();
        var generator = new SignalGenerator();
        var evaluator = new BasicStrategyEvaluator();
        var stopResolver = new StrategyInitialStopResolver();

        // Valid VCP: Stage-2 advance, 15% outer base, 4% tight 8-bar pivot (ratio 0.267 <= 0.60), dry-up volume 0.50x <= 0.85,
        // breakout close 102.50 > 100.00 (stop distance 6.34% <= 8%), breakout vol 2.0M >= 1.4x vol50.
        var bars = BuildVcpTestSeries(tightLow: 96m, tightHigh: 100m, tightVolume: 500_000m, breakoutClose: 102.5m, breakoutVolume: 2_000_000m);
        var breakoutIndex = bars.Count - 1;
        var snapshots = indicators.Compute(bars);
        var signal = generator.CreateTradeSignal(strategy, bars, snapshots, breakoutIndex);

        Assert.NotNull(signal);
        Assert.True(signal!.IsVcpContractionBreakout);
        Assert.Null(signal.VcpContractionRejectionDetail);
        Assert.Equal(96m, signal.SetupStructuralStopPrice);
        Assert.Null(evaluator.GetLongEntryRejection(strategy, signal, signal.RelativeVolume ?? 2.0m));

        var stopResolution = stopResolver.Resolve(new StrategyInitialStopRequest(
            Strategy: strategy,
            Signal: signal,
            Side: PlannedOrderSide.Long,
            EntryPrice: 102.50m,
            StopContextIndex: breakoutIndex,
            ExecutionBars: bars,
            ExecutionSnapshots: snapshots));
        Assert.True(stopResolution.IsResolved);
        Assert.Equal(96m - strategy.ExitRules.StopTickBuffer, stopResolution.StopPrice);

        // Wet volume in tight pivot (> 0.85x 50d avg) must fail closed.
        var wetBars = BuildVcpTestSeries(tightLow: 96m, tightHigh: 100m, tightVolume: 1_200_000m, breakoutClose: 102.5m, breakoutVolume: 2_000_000m);
        var wetSignal = generator.CreateTradeSignal(strategy, wetBars, indicators.Compute(wetBars), breakoutIndex);
        Assert.NotNull(wetSignal);
        Assert.False(wetSignal!.IsVcpContractionBreakout);
        Assert.Equal("tight_volume_not_dried_up", wetSignal.VcpContractionRejectionDetail);

        // Stop wider than 8% (tightLow = 91, breakoutClose = 102.5 -> 11.2% > 8%) must fail closed.
        var wideStopBars = BuildVcpTestSeries(tightLow: 91m, tightHigh: 100m, tightVolume: 500_000m, breakoutClose: 102.5m, breakoutVolume: 2_000_000m);
        var wideStopSignal = generator.CreateTradeSignal(strategy, wideStopBars, indicators.Compute(wideStopBars), breakoutIndex);
        Assert.NotNull(wideStopSignal);
        Assert.False(wideStopSignal!.IsVcpContractionBreakout);
        Assert.Equal("contraction_stop_exceeds_maximum", wideStopSignal.VcpContractionRejectionDetail);

        // Breakout close not above tightHigh must fail closed.
        var noBreakoutBars = BuildVcpTestSeries(tightLow: 96m, tightHigh: 100m, tightVolume: 500_000m, breakoutClose: 99.5m, breakoutVolume: 2_000_000m);
        var noBreakoutSignal = generator.CreateTradeSignal(strategy, noBreakoutBars, indicators.Compute(noBreakoutBars), breakoutIndex);
        Assert.NotNull(noBreakoutSignal);
        Assert.False(noBreakoutSignal!.IsVcpContractionBreakout);
        Assert.Equal("close_not_above_pivot_high", noBreakoutSignal.VcpContractionRejectionDetail);
    }

    [Fact]
    public void NewStrategies_RoundTripThroughRunConfigWriter_AndPreserveExistingStrategyHashes()
    {
        var repoRoot = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(
            repoRoot,
            Path.Combine(repoRoot, "configs", "strategy-catalog.json"),
            reader);
        var artifacts = catalog.GetSnapshot().ExecutableArtifacts;

        var vcpArtifact = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.minervini-vcp" && a.Identity.SemanticVersion == "1.0.0");

        Assert.NotNull(vcpArtifact.ResolvedStrategy.EntryRules.VcpContraction);
        Assert.Equal(65, vcpArtifact.ResolvedStrategy.EntryRules.VcpContraction!.BaseLookbackBars);
        Assert.Equal(8, vcpArtifact.ResolvedStrategy.EntryRules.VcpContraction!.TightWindowBars);
        Assert.Equal(8m, vcpArtifact.ResolvedStrategy.EntryRules.VcpContraction!.MaxStopPct);

        // Existing kept strategies MUST retain their exact legacy SHA-256 content hashes (no accidental field emission).
        var bbShort = Assert.Single(artifacts, a => a.Identity.StrategyId == "technical.bollinger-squeeze-breakdown" && a.Identity.SemanticVersion == "1.0.0");
        Assert.Equal("2f72d5dff08f71c823c887999cb763f70dfee95eddde13885ca59c8977a205e5", bbShort.Identity.ContentSha256);

        // Verify RunConfigWriter emits and SimpleYamlReader round-trips Minervini VCP and Regime EMA21/breadth fields identically.
        var regimeProbe = vcpArtifact.ResolvedStrategy with
        {
            Regime = vcpArtifact.ResolvedStrategy.Regime! with
            {
                RequireBenchmarkAboveEma21 = true,
                MinMarketBreadthAboveSma50Pct = 50m
            }
        };
        var tempDir = Path.Combine(Path.GetTempPath(), "tf-vcp-roundtrip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (var strategy in new[] { vcpArtifact.ResolvedStrategy, regimeProbe })
            {
                var yaml = RunConfigWriter.SerializeStrategyYaml(strategy);
                var path = Path.Combine(tempDir, $"{Guid.NewGuid():N}.yaml");
                File.WriteAllText(path, yaml);
                var reloaded = reader.ReadStrategy(path);
                Assert.Equal(strategy.EntryRules.VcpContraction, reloaded.EntryRules.VcpContraction);
                Assert.Equal(strategy.Regime?.RequireBenchmarkAboveEma21, reloaded.Regime?.RequireBenchmarkAboveEma21);
                Assert.Equal(strategy.Regime?.MinMarketBreadthAboveSma50Pct, reloaded.Regime?.MinMarketBreadthAboveSma50Pct);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // Builds a synthetic linear daily series for deterministic Stage-2 and ADR% screening tests.
    private static OhlcvBar[] BuildLinearBars(string ticker, decimal startPrice, decimal dailyStep, decimal rangePct, int count, decimal volume)
    {
        var bars = new OhlcvBar[count];
        var day = new DateOnly(2024, 1, 2);
        for (var i = 0; i < count; i++)
        {
            var close = Math.Max(1m, startPrice + i * dailyStep);
            var halfRange = close * (rangePct / 2m);
            bars[i] = MakeBar(ticker, day.AddDays(i), close, close + halfRange, Math.Max(0.5m, close - halfRange), close, volume);
        }

        return bars;
    }

    // Builds a 260-bar Stage-2 advance + 57-bar outer base + 8-bar tight VCP pivot + breakout bar.
    private static List<OhlcvBar> BuildVcpTestSeries(
        decimal tightLow,
        decimal tightHigh,
        decimal tightVolume,
        decimal breakoutClose,
        decimal breakoutVolume)
    {
        var bars = new List<OhlcvBar>(260);
        var day = new DateOnly(2024, 1, 2);
        for (var i = 0; i < 194; i++)
        {
            var close = 50m + i * (50m / 194m);
            bars.Add(MakeBar("VCP", day.AddDays(i), close, close + 1.2m, close - 1.2m, close, 1_000_000m));
        }

        for (var i = 194; i < 251; i++)
        {
            var low = i == 210 ? 85m : 92m;
            var high = i == 195 ? 100m : 98m;
            var close = 96m;
            bars.Add(MakeBar("VCP", day.AddDays(i), close, high, low, close, 1_000_000m));
        }

        for (var i = 251; i < 259; i++)
        {
            var close = (tightLow + tightHigh) / 2m;
            bars.Add(MakeBar("VCP", day.AddDays(i), close, tightHigh, tightLow, close, tightVolume));
        }

        var breakoutHigh = breakoutClose + 0.5m;
        var breakoutLow = tightHigh - 0.5m;
        bars.Add(MakeBar("VCP", day.AddDays(259), tightHigh, breakoutHigh, breakoutLow, breakoutClose, breakoutVolume));
        return bars;
    }

    // Helper creating one daily OHLCV bar on a UTC date.
    private static OhlcvBar MakeBar(string ticker, DateOnly day, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
        new(ticker, new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "1d", open, high, low, close, volume);
}
