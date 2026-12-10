using System;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using Xunit;

namespace TradingFlow.Tests;

public sealed class TechnicalExecutionEngineTests
{
    [Fact]
    public void GetTechnicalExitReason_WhenLogPriceFadesWithRisingVolume_ReturnsLogFadeExit()
    {
        var strategy = CreateStrategy();
        var snapshot = new IndicatorSnapshot(
            "TEST",
            DateTimeOffset.UtcNow,
            "5m",
            CurrentPrice: 10m,
            CurrentVolume: 1000m,
            Vwap: 9m,
            Rsi: 55m,
            Atr: 0.2m,
            Ema20: 9m,
            Ema50: 8m,
            Ema200: 7m,
            BollingerMiddle: 9m,
            BollingerUpper: 11m,
            BollingerLower: 8m,
            RelativeVolume: 1.2m,
            MacdLine: 0.1m,
            MacdSignal: 0.05m,
            MacdHistogram: 0.01m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy,
            snapshot,
            barsHeld: 6,
            priceLogSlope: -0.0002m,
            volumeLogSlope: 0.004m);

        Assert.Equal("technical_exit_log_price_fade", reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenBelowVwapIsRequired_DoesNotExitOnHealthyPullbackAboveVwap()
    {
        var strategy = CreateStrategy(requireBelowVwap: true);
        var snapshot = CreateSnapshot(currentPrice: 10m, vwap: 9m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy,
            snapshot,
            barsHeld: 6,
            priceLogSlope: -0.0002m,
            volumeLogSlope: 0.004m);

        Assert.Null(reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenBelowVwapIsRequired_ExitsAfterStructureBreak()
    {
        var strategy = CreateStrategy(requireBelowVwap: true);
        var snapshot = CreateSnapshot(currentPrice: 10m, vwap: 11m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy,
            snapshot,
            barsHeld: 6,
            priceLogSlope: -0.0002m,
            volumeLogSlope: 0.004m);

        Assert.Equal("technical_exit_log_price_fade", reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenSma10NearSma20_ReturnsNearExit()
    {
        var strategy = CreateStrategy(exitOnSmaNear: true, smaNearPct: 0.50m);
        var snapshot = CreateSnapshot(currentPrice: 10m, vwap: 9m) with
        {
            Sma10 = 10.02m,
            Sma20 = 10.00m
        };

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(strategy, snapshot, barsHeld: 6);

        Assert.Equal("technical_exit_sma10_near_sma20", reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenSma10CrossesBelowSma20_ReturnsCrossExit()
    {
        var strategy = CreateStrategy(exitOnSmaCrossDown: true);
        var previous = CreateSnapshot(currentPrice: 11m, vwap: 9m) with
        {
            Sma10 = 10.10m,
            Sma20 = 10.00m
        };
        var current = CreateSnapshot(currentPrice: 9.9m, vwap: 9m) with
        {
            Sma10 = 9.95m,
            Sma20 = 10.00m
        };

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy,
            current,
            barsHeld: 6,
            previousSnapshot: previous);

        Assert.Equal("technical_exit_sma10_cross_below_sma20", reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenSma10AlreadyBelowSma20_DoesNotReturnCrossExit()
    {
        var strategy = CreateStrategy(exitOnSmaCrossDown: true);
        var previous = CreateSnapshot(currentPrice: 9.8m, vwap: 9m) with
        {
            Sma10 = 9.90m,
            Sma20 = 10.00m
        };
        var current = CreateSnapshot(currentPrice: 9.7m, vwap: 9m) with
        {
            Sma10 = 9.80m,
            Sma20 = 10.00m
        };

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy,
            current,
            barsHeld: 6,
            previousSnapshot: previous);

        Assert.Null(reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenConfirmedVwapExitIsEnabled_DoesNotExitOnSingleVwapLoss()
    {
        var strategy = CreateStrategy(exitOnCloseBelowVwap: true, enableConfirmedVwapExit: true);
        var snapshot = CreateSnapshot(currentPrice: 9.95m, vwap: 10m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(strategy, snapshot, barsHeld: 6);

        Assert.Null(reason);
    }

    [Fact]
    public void ShouldExitLongOnConfirmedVwapFailure_WhenConsecutiveBufferedFailures_ReturnsTrue()
    {
        var strategy = CreateStrategy(enableConfirmedVwapExit: true);
        var snapshots = new[]
        {
            CreateSnapshot(currentPrice: 10.20m, vwap: 10.00m) with { Atr = 1.0m },
            CreateSnapshot(currentPrice: 9.80m, vwap: 10.00m) with { Atr = 1.0m },
            CreateSnapshot(currentPrice: 9.82m, vwap: 10.00m) with { Atr = 1.0m }
        };

        var shouldExit = new TechnicalExecutionEngine().ShouldExitLongOnConfirmedVwapFailure(
            strategy,
            snapshots,
            index: 2,
            entryIndex: 0,
            entryPrice: 10.0m,
            stopDistance: 1.0m,
            highestHighSinceEntry: 10.5m,
            barsHeld: 6);

        Assert.True(shouldExit);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenEma10CrossesBelowEma20_ReturnsStructuralExit()
    {
        var strategy = CreateStrategy(exitOnEmaCrossDown: true);
        var previous = CreateSnapshot(currentPrice: 10.4m, vwap: 9m) with
        {
            Ema10 = 10.20m,
            Ema20 = 10.00m
        };
        var current = CreateSnapshot(currentPrice: 9.8m, vwap: 9m) with
        {
            Ema10 = 9.95m,
            Ema20 = 10.00m
        };

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy,
            current,
            barsHeld: 6,
            previousSnapshot: previous);

        Assert.Equal("technical_exit_ema10_cross_below_ema20", reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenRsi2RecoversAboveConfiguredLevel_ReturnsRecoveryExit()
    {
        var strategy = CreateStrategy() with
        {
            ExitRules = CreateStrategy().ExitRules with { ExitOnRsi2Above = 70m }
        };
        var snapshot = CreateSnapshot(currentPrice: 10m, vwap: 9m) with { Rsi2 = 74m };

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(strategy, snapshot, barsHeld: 6);

        Assert.Equal("technical_exit_rsi2_recovered", reason);
    }

    [Fact]
    public void EvaluateBarForExit_WhenTradingBarLimitReached_UsesBarsInsteadOfCalendarHours()
    {
        var strategy = CreateStrategy() with
        {
            ExitRules = CreateStrategy().ExitRules with
            {
                MaxHoldBars = 5,
                MaxHoldHours = 10_000m,
                ExitOnLogPriceFade = false,
                ExitOnMacdHistogramNegative = false
            }
        };
        var snapshot = CreateSnapshot(currentPrice: 10m, vwap: 9m);
        var bar = new OhlcvBar("TEST", DateTimeOffset.UtcNow, "1d", 10m, 10.2m, 9.8m, 10m, 1000m);
        var stop = 8m;
        var highWatermark = 10m;

        var result = new TechnicalExecutionEngine().EvaluateBarForExit(
            strategy,
            bar,
            snapshot,
            entryPrice: 10m,
            initialStopLossPrice: 8m,
            takeProfitPrice: 20m,
            entryTimestamp: bar.Timestamp.AddDays(-10),
            stopDistance: 2m,
            barsHeld: 5,
            ref stop,
            ref highWatermark);

        Assert.Equal("max_hold_bars", result.ExitReason);
        Assert.Equal(10m, result.ExitPrice);
    }

    [Fact]
    public void EvaluateShortBarForExit_ChecksTrailingStopTargetAndLowestLowWatermark()
    {
        var strategy = CreateStrategy() with
        {
            ExitRules = CreateStrategy().ExitRules with
            {
                EnableAtrTrailingStop = true,
                TrailingActivationR = 1.0m,
                TrailingStopAtrMultiple = 1.0m,
                MaxHoldHours = 10_000m,
                ExitOnLogPriceFade = false,
                ExitOnMacdHistogramNegative = false
            }
        };
        var engine = new TechnicalExecutionEngine();
        var snapshot = CreateSnapshot(currentPrice: 9.2m, vwap: 10m) with { Atr = 0.5m };
        var openBar = new OhlcvBar("TEST", DateTimeOffset.UtcNow, "1d", 9.4m, 9.5m, 8.8m, 9.2m, 1000m);
        var stop = 11m;
        var lowestLow = 9.0m; // profitR = (10 - 9) / 1 = 1.0R -> trailingStop = 9.0 + 0.5 = 9.5 (tightens stop from 11 to 9.5)

        var stopped = engine.EvaluateShortBarForExit(
            strategy,
            openBar,
            snapshot,
            entryPrice: 10m,
            initialStopLossPrice: 11m,
            takeProfitPrice: 7m,
            entryTimestamp: openBar.Timestamp.AddDays(-1),
            stopDistance: 1m,
            barsHeld: 2,
            ref stop,
            ref lowestLow);

        Assert.Equal(9.5m, stop);
        Assert.Equal("trailing_stop", stopped.ExitReason);
        Assert.Equal(9.5m, stopped.ExitPrice);

        // When price stays below the stop and above take-profit, lowestLow updates downward.
        var holdingBar = new OhlcvBar("TEST", DateTimeOffset.UtcNow, "1d", 9.3m, 9.4m, 8.7m, 9.0m, 1000m);
        var holdStop = 11m;
        var holdLowest = 9.0m;
        var held = engine.EvaluateShortBarForExit(
            strategy,
            holdingBar,
            snapshot,
            entryPrice: 10m,
            initialStopLossPrice: 11m,
            takeProfitPrice: 7m,
            entryTimestamp: holdingBar.Timestamp.AddDays(-1),
            stopDistance: 1m,
            barsHeld: 2,
            ref holdStop,
            ref holdLowest);

        Assert.Null(held.ExitReason);
        Assert.Equal(8.7m, holdLowest);
    }

    [Fact]
    public void ShouldExitShortOnConfirmedVwapReclaim_WhenConsecutiveBufferedReclaims_ReturnsTrue()
    {
        var strategy = CreateStrategy(enableConfirmedVwapExit: true);
        var snapshots = new[]
        {
            CreateSnapshot(currentPrice: 9.80m, vwap: 10.00m) with { Atr = 1.0m },
            CreateSnapshot(currentPrice: 10.20m, vwap: 10.00m) with { Atr = 1.0m },
            CreateSnapshot(currentPrice: 10.18m, vwap: 10.00m) with { Atr = 1.0m }
        };

        var shouldExit = new TechnicalExecutionEngine().ShouldExitShortOnConfirmedVwapReclaim(
            strategy,
            snapshots,
            index: 2,
            entryIndex: 0,
            entryPrice: 10.0m,
            stopDistance: 1.0m,
            lowestLowSinceEntry: 9.5m,
            barsHeld: 6);

        Assert.True(shouldExit);
    }

    private static IndicatorSnapshot CreateSnapshot(decimal currentPrice, decimal vwap)
    {
        return new IndicatorSnapshot(
            "TEST",
            DateTimeOffset.UtcNow,
            "5m",
            CurrentPrice: currentPrice,
            CurrentVolume: 1000m,
            Vwap: vwap,
            Rsi: 55m,
            Atr: 0.2m,
            Ema20: 9m,
            Ema50: 8m,
            Ema200: 7m,
            BollingerMiddle: 9m,
            BollingerUpper: 11m,
            BollingerLower: 8m,
            RelativeVolume: 1.2m,
            MacdLine: 0.1m,
            MacdSignal: 0.05m,
            MacdHistogram: 0.01m);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenConfirmedEma20Required_DoesNotExitOnSingleCloseBelowEma20()
    {
        var strategy = CreateStrategy(exitOnCloseBelowEma20: true, requireConfirmedEma20Exit: true);
        // Current bar closes below EMA20, but the prior bar closed above its EMA20 -> only one close -> hold.
        var current = Ema20Snapshot(currentPrice: 9.5m, ema20: 10m);
        var previous = Ema20Snapshot(currentPrice: 10.5m, ema20: 10m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy, current, barsHeld: 6, previousSnapshot: previous);

        Assert.Null(reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenConfirmedEma20Required_ExitsOnTwoConsecutiveClosesBelowEma20()
    {
        var strategy = CreateStrategy(exitOnCloseBelowEma20: true, requireConfirmedEma20Exit: true);
        var current = Ema20Snapshot(currentPrice: 9.4m, ema20: 10m);
        var previous = Ema20Snapshot(currentPrice: 9.6m, ema20: 10m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy, current, barsHeld: 6, previousSnapshot: previous);

        Assert.Equal("technical_exit_below_ema20", reason);
    }

    [Fact]
    public void GetTechnicalExitReason_WhenConfirmedEma20NotRequired_ExitsOnSingleCloseBelowEma20()
    {
        var strategy = CreateStrategy(exitOnCloseBelowEma20: true, requireConfirmedEma20Exit: false);
        var current = Ema20Snapshot(currentPrice: 9.5m, ema20: 10m);

        var reason = new TechnicalExecutionEngine().GetTechnicalExitReason(
            strategy, current, barsHeld: 6);

        Assert.Equal("technical_exit_below_ema20", reason);
    }

    private static StrategyDefinition CreateStrategy(
        bool requireBelowVwap = false,
        bool exitOnSmaNear = false,
        decimal smaNearPct = 0.25m,
        bool exitOnSmaCrossDown = false,
        bool exitOnCloseBelowVwap = false,
        bool enableConfirmedVwapExit = false,
        bool exitOnEmaCrossDown = false,
        bool exitOnCloseBelowEma20 = false,
        bool requireConfirmedEma20Exit = false)
    {
        return new StrategyDefinition(
            "test",
            "Test",
            "test",
            1,
            "5m",
            "long",
            EntryRules: null!,
            Confluence: null!,
            ExitRules: new ExitRules(
                StopAtrMultiple: 2.0m,
                TargetRMultiple: 3.0m,
                MaxHoldHours: 6.5m,
                EnableAtrTrailingStop: true,
                TrailingStopAtrMultiple: 2.0m,
                TrailingActivationR: 1.0m,
                ExitOnCloseBelowEma20: exitOnCloseBelowEma20,
                ExitOnCloseBelowVwap: exitOnCloseBelowVwap,
                ExitOnMacdHistogramNegative: true,
                MinHoldBarsBeforeTechnicalExit: 6,
                ExitOnLogPriceFade: true,
                ExitLogPriceLookbackBars: 6,
                ExitLogVolumeLookbackBars: 6,
                MaxExitLogPriceSlope: -0.0001m,
                MinExitLogVolumeSlope: 0.003m,
                RequireRisingVolumeForLogFadeExit: true,
                RequireBelowVwapForLogFadeExit: requireBelowVwap,
                EnableConfirmedVwapExit: enableConfirmedVwapExit,
                ConfirmedVwapExitBars: 2,
                ConfirmedVwapExitAtrBuffer: 0.10m,
                ExitOnSma10NearSma20: exitOnSmaNear,
                Sma10NearSma20Pct: smaNearPct,
                ExitOnSma10CrossBelowSma20: exitOnSmaCrossDown,
                ExitOnEma10CrossBelowEma20: exitOnEmaCrossDown,
                RequireConfirmedEma20Exit: requireConfirmedEma20Exit),
            Execution: null!,
            Session: null!);
    }

    private static IndicatorSnapshot Ema20Snapshot(decimal currentPrice, decimal ema20)
    {
        return new IndicatorSnapshot(
            "TEST",
            DateTimeOffset.UtcNow,
            "1d",
            CurrentPrice: currentPrice,
            CurrentVolume: 1000m,
            Vwap: currentPrice,
            Rsi: 55m,
            Atr: 0.2m,
            Ema20: ema20,
            Ema50: ema20 - 1m,
            Ema200: ema20 - 2m,
            BollingerMiddle: ema20,
            BollingerUpper: ema20 + 2m,
            BollingerLower: ema20 - 2m,
            RelativeVolume: 1.2m,
            MacdLine: 0.1m,
            MacdSignal: 0.05m,
            MacdHistogram: 0.01m);
    }
}
