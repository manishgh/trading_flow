using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

// Trade simulation and exit engine for BacktestRunner: entry candidate creation (long/short),
// bar-by-bar exit evaluation, risk/stop sizing, slippage application, and structural helpers.
// Split into a partial file for readability; behavior is identical to the inline version.
public sealed partial class BacktestRunner
{
    private static bool AllowsLong(StrategyDefinition strategy)
    {
        return strategy.Direction.Equals("long", StringComparison.OrdinalIgnoreCase) ||
            strategy.Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
            strategy.Direction.Equals("both", StringComparison.OrdinalIgnoreCase);
    }

    private static string ChoosePrimaryRejection(string longRejection, string shortRejection)
    {
        if (!longRejection.StartsWith("direction_", StringComparison.OrdinalIgnoreCase))
        {
            return longRejection;
        }

        if (!shortRejection.StartsWith("direction_", StringComparison.OrdinalIgnoreCase))
        {
            return shortRejection;
        }

        return longRejection;
    }

    // Resolves the stop-context snapshot index safely for full-series snapshots, bounded-tail slices,
    // and direct characterization tests that construct an in-bounds StopContextIndex with a synthetic timestamp.
    internal static int ResolveStopContextSnapshotIndex(IReadOnlyList<IndicatorSnapshot> snapshots, StrategyOrderPlan plan)
    {
        var index = plan.StopContextIndex;
        if (index >= 0 && index < snapshots.Count &&
            (plan.StopContextTimestampUtc == default || snapshots[index].Timestamp == plan.StopContextTimestampUtc))
        {
            return index;
        }

        if (plan.StopContextTimestampUtc != default)
        {
            for (var i = snapshots.Count - 1; i >= 0; i--)
            {
                if (snapshots[i].Timestamp == plan.StopContextTimestampUtc)
                {
                    return i;
                }
            }
        }

        return index >= 0 && index < snapshots.Count ? index : -1;
    }

    // Replay a long candidate using the existing order precedence and collect evidence only for the chosen completed close.
    private (BacktestCandidateTrade Candidate, int ExitIndex)? CreateCandidate(
        string candidateId,
        BacktestRunConfig run,
        StrategyDefinition strategy,
        TradeSignal signal,
        StrategyOrderPlan canonicalOrderPlan,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        TradingFlow.Engine.Execution.ExecutionAuditor auditor,
        CancellationToken cancellationToken,
        int? plannedEntryIndex = null,
        TradingFlow.Engine.Abstractions.UniverseMembership? membership = null,
        IReadOnlyCollection<CatalystEvent>? tickerCatalysts = null)
    {
        var signalCloseTimestamp = signal.Timestamp.Add(ParseTimeframe(strategy.Timeframe));
        var entryIndex = plannedEntryIndex ?? FindFirstBarIndexAtOrAfter(bars, signalCloseTimestamp);
        if (entryIndex >= bars.Count)
        {
            return null;
        }

        var stopContextIndex = ResolveStopContextSnapshotIndex(snapshots, canonicalOrderPlan);
        if (stopContextIndex < 0 ||
            stopContextIndex >= entryIndex ||
            stopContextIndex >= snapshots.Count)
        {
            return null;
        }

        var entryBar = bars[entryIndex];
        var stopContextSnapshot = snapshots[stopContextIndex];
        var relativeVolume = stopContextSnapshot.RelativeVolume ?? 1.0m;
        if (canonicalOrderPlan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase))
        {
            return CreateShortCandidate(
                candidateId,
                run,
                strategy,
                signal,
                canonicalOrderPlan,
                entryIndex,
                stopContextIndex,
                bars,
                snapshots,
                auditor,
                relativeVolume,
                cancellationToken,
                tickerCatalysts);
        }

        // Approximate trade amount based on portfolio config
        RequireProgressExitPreconditions(run, strategy);
        RequireFillCapPreconditions(run, strategy);
        var approximateTradeAmount = run.Portfolio.StartingCapital / run.Portfolio.MaxConcurrentPositions;
        var entryPrice = TechnicalExecutionEngine.UsesOriginalRiskForProgress(strategy)
            ? ResolveProgressEntryFillPrice(strategy, isShort: false, entryBar.Open)
            : TradingFlow.Engine.Risk.DynamicSlippageModel.ApplyLongSlippage(entryBar.Open, relativeVolume, strategy.Execution.SlippageBps, approximateTradeAmount);

        var initialStopLossPrice = canonicalOrderPlan.InitialStopPrice;
        // The open is unknown when the decision is made, so a kept-gap plan uses only the prior close.
        var planningPrice = strategy.Execution.KeepsOpeningGaps() ? bars[entryIndex - 1].Close : entryPrice;
        var stopDistance = planningPrice - initialStopLossPrice;
        if ((strategy.ExitRules.HasProtectiveStop && initialStopLossPrice <= 0m) || stopDistance <= 0m)
        {
            return null;
        }

        var currentStopLossPrice = initialStopLossPrice;
        var takeProfitPrice = ResolveTakeProfitPrice(
            canonicalOrderPlan,
            planningPrice,
            stopDistance);
        if (strategy.ExitRules.HasProfitTarget && takeProfitPrice <= planningPrice)
        {
            return null;
        }
        var entryTimestamp = entryBar.Timestamp;
        var highestHighSinceEntry = Math.Max(entryPrice, entryBar.High);

        // Opt-in conservative fill-day stop check (stop-only, matching live bracket protection active immediately after open fill).
        // Evaluated before the exit-horizon guard so a final-bar stop-out aligns with ChronologicalBacktestExecutionCoordinator.
        if (strategy.ExitRules.CheckProtectiveStopsOnFillDay &&
            strategy.ExitRules.HasProtectiveStop &&
            !(strategy.Execution.KeepsOpeningGaps() && entryBar.Open <= initialStopLossPrice) &&
            entryBar.Low <= initialStopLossPrice)
        {
            var slippedFillDayStop = ApplyLongExitSlippage(initialStopLossPrice, snapshots[entryIndex].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, TradingFlow.Engine.Execution.ExecutionState.SignalGenerated, $"LONG signal generated at {signal.CurrentPrice}", candidateId);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, entryTimestamp, TradingFlow.Engine.Execution.ExecutionState.OrderFilled, $"Simulated fill at {entryPrice} (Stop: {initialStopLossPrice}, TP: {takeProfitPrice})", candidateId);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, entryBar.Timestamp, ExecutionState.PositionClosed, $"Fill-day exit via stop_loss at {slippedFillDayStop}", candidateId);
            return (BuildCandidate(candidateId, strategy, signal, "long", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice,
                entryBar.Timestamp, initialStopLossPrice, "stop_loss", stopDistance, bars[entryIndex - 1].Volume), entryIndex);
        }

        // The entry is filled from this completed bar. Protective orders become
        // known at its close and can first participate in the next eligible bar.
        var exitStartIndex = FindNextValidExecutionBarIndex(bars, entryIndex + 1, strategy);
        if (exitStartIndex >= bars.Count)
        {
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, ExecutionState.SignalGenerated,
                "Completed signal retained without an executable exit horizon", candidateId);
            return (BuildOpenCandidate(run, candidateId, strategy, signal, "long", entryTimestamp,
                entryPrice, initialStopLossPrice, takeProfitPrice, stopDistance, bars[entryIndex - 1].Volume), entryIndex);
        }

        auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, TradingFlow.Engine.Execution.ExecutionState.SignalGenerated, $"LONG signal generated at {signal.CurrentPrice}", candidateId);
        auditor.LogEvent(signal.Ticker, strategy.StrategyName, entryTimestamp, TradingFlow.Engine.Execution.ExecutionState.OrderFilled, $"Simulated fill at {entryPrice} (Stop: {initialStopLossPrice}, TP: {takeProfitPrice})", candidateId);

        if (strategy.Execution.KeepsOpeningGaps() && entryBar.Open <= initialStopLossPrice)
        {
            var gapExitBar = bars[exitStartIndex];
            var gapExitPrice = ApplyLongExitSlippage(gapExitBar.Open, snapshots[exitStartIndex].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, gapExitBar.Timestamp, ExecutionState.PositionClosed, $"Exit via {GapThroughStopExitReason} at {gapExitPrice}", candidateId);
            return (BuildCandidate(candidateId, strategy, signal, "long", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice,
                gapExitBar.Timestamp, gapExitPrice, GapThroughStopExitReason, stopDistance, bars[entryIndex - 1].Volume), exitStartIndex);
        }

        // Check pre-earnings and adverse-news reversal exits on the completed fill bar close when the main loop starts at entryIndex + 1,
        // so a position entered on D-2 open before D BMO or hit by bad news on fill day schedules its next-open exit immediately.
        if (!strategy.ExitRules.CheckExitsFromFillDay &&
            TryBuildFillBarScheduledExit(
                run,
                candidateId,
                strategy,
                signal,
                isShort: false,
                entryTimestamp,
                entryPrice,
                initialStopLossPrice,
                takeProfitPrice,
                stopDistance,
                relativeVolume,
                approximateTradeAmount,
                bars,
                snapshots,
                entryIndex,
                exitStartIndex,
                tickerCatalysts,
                auditor) is { } longFillBarExit)
        {
            return longFillBarExit;
        }

        var technicalEngine = new TradingFlow.Engine.Execution.TechnicalExecutionEngine();
        var progressDistance = TechnicalExecutionEngine.ResolveProgressRiskDistance(strategy, false, entryPrice,
            initialStopLossPrice, stopDistance);
        // A kept gap through the initial stop is handled by the resting stop; disable progress exits when actual fill risk is non-positive.
        strategy = TechnicalExecutionEngine.WithoutProgressRulesUnlessRiskPositive(strategy, progressDistance);

        BacktestPendingExitDecision? pendingExit = null;
        var eligibleBarsHeld = 1;
        for (var i = FirstExitCheckIndex(strategy, entryIndex, exitStartIndex); i < bars.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bar = bars[i];
            // This boundary is frozen before prices are read; never choose it from the final observed stock bar.
            if (i > entryIndex && run.Engine.PrecommittedLiquidationSourceUtc == bar.Timestamp)
            {
                auditor.LogEvent(signal.Ticker,strategy.StrategyName,bar.Timestamp,ExecutionState.PositionClosed,
                    "Exit via scheduled_study_exit at precommitted session open",candidateId);
                return (BuildCandidate(candidateId,strategy,signal,"long",entryTimestamp,entryPrice,
                    initialStopLossPrice,takeProfitPrice,bar.Timestamp,bar.Open,"scheduled_study_exit",
                    stopDistance,bars[entryIndex-1].Volume),i);
            }
            if (!_sessionClock.ValidateExecutionWindow(
                    bar.Timestamp,
                    strategy.Execution.Timeframe,
                    strategy.Session))
            {
                continue;
            }

            var barsHeld = eligibleBarsHeld;
            eligibleBarsHeld++;
            var exitPriceLogTrend = strategy.ExitRules.ExitOnLogPriceFade
                ? TradingFlow.Engine.Execution.TechnicalExecutionEngine.ComputeLogTrend(
                    bars,
                    i,
                    strategy.ExitRules.ExitLogPriceLookbackBars,
                    x => x.Close,
                    addOne: false)
                : null;
            var exitVolumeLogTrend = strategy.ExitRules.ExitOnLogPriceFade &&
                strategy.ExitRules.RequireRisingVolumeForLogFadeExit
                ? TradingFlow.Engine.Execution.TechnicalExecutionEngine.ComputeLogTrend(
                    bars,
                    i,
                    strategy.ExitRules.ExitLogVolumeLookbackBars,
                    x => x.Volume,
                    addOne: true)
                : null;
            var previousEligibleIndex = FindPreviousValidExecutionBarIndex(bars, i - 1, strategy);
            if (previousEligibleIndex >= entryIndex)
            {
                RequireTimelyProgressEvidence(strategy, bars[previousEligibleIndex], snapshots[previousEligibleIndex], bar, candidateSessionSchedules);
                currentStopLossPrice = technicalEngine.CalculateEffectiveStopLoss(
                    strategy,
                    snapshots[previousEligibleIndex],
                    entryPrice,
                    progressDistance,
                    initialStopLossPrice,
                    currentStopLossPrice,
                    highestHighSinceEntry);
            }
            if (strategy.ExitRules.HasProtectiveStop && bar.Low <= currentStopLossPrice)
            {
                var stopExitReason = currentStopLossPrice > initialStopLossPrice ? "trailing_stop" : "stop_loss";
                var slippedStopPrice = ApplyLongExitSlippage(currentStopLossPrice, snapshots[i].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
                auditor.LogEvent(signal.Ticker, strategy.StrategyName, bar.Timestamp, TradingFlow.Engine.Execution.ExecutionState.PositionClosed, $"Exit via {stopExitReason} at {slippedStopPrice}", candidateId);
                return (BuildCandidate(candidateId, strategy, signal, "long", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice, bar.Timestamp, currentStopLossPrice, stopExitReason, stopDistance, bars[entryIndex - 1].Volume), i);
            }

            if (strategy.ExitRules.HasProfitTarget && bar.High >= takeProfitPrice)
            {
                var slippedTakeProfit = ApplyLongExitSlippage(takeProfitPrice, snapshots[i].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
                auditor.LogEvent(signal.Ticker, strategy.StrategyName, bar.Timestamp, TradingFlow.Engine.Execution.ExecutionState.PositionClosed, $"Exit via take_profit at {slippedTakeProfit}", candidateId);
                return (BuildCandidate(candidateId, strategy, signal, "long", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice, bar.Timestamp, takeProfitPrice, "take_profit", stopDistance, bars[entryIndex - 1].Volume), i);
            }

            var confirmedVwapFailure = technicalEngine.ShouldExitLongOnConfirmedVwapFailure(strategy, snapshots, i,
                entryIndex, entryPrice, stopDistance, Math.Max(highestHighSinceEntry, bar.High), barsHeld);
            var strategyWithoutTrailing = strategy with
            {
                ExitRules = strategy.ExitRules with { EnableAtrTrailingStop = false, BreakevenActivationR = null, BreakevenOffsetR = null }
            };
            var previousSnapshot = previousEligibleIndex >= 0 ? snapshots[previousEligibleIndex] : null;
            var (exitPrice, exitReason) = confirmedVwapFailure
                ? ((decimal?)bar.Close, "confirmed_vwap_failure")
                : technicalEngine.EvaluateBarForExit(
                strategyWithoutTrailing,
                bar,
                snapshots[i],
                entryPrice,
                initialStopLossPrice,
                takeProfitPrice,
                entryTimestamp,
                progressDistance,
                barsHeld,
                ref currentStopLossPrice,
                ref highestHighSinceEntry,
                exitPriceLogTrend?.Slope,
                exitVolumeLogTrend?.Slope,
                previousSnapshot);
            // The entry-factor, off-list, and pre-earnings exits are completed-close exits filled at the next open.
            if (exitReason is null && EntryFactorExitReason(strategy, bars, snapshots, i) is { } factorExit)
                (exitPrice, exitReason) = (bar.Close, factorExit);
            if (exitReason is null && OffListExitReasonAt(strategy, bars, i, membership) is { } offList)
                (exitPrice, exitReason) = (bar.Close, offList);
            if (exitReason is null && GetBacktestPreEarningsExitReason(strategy, signal.Ticker, bar) is { } preEarningsExit)
                (exitPrice, exitReason) = (bar.Close, preEarningsExit);
            if (exitReason is null && GetBacktestAdverseNewsReversalExitReason(
                    strategy,
                    isShort: false,
                    entryPrice,
                    entryTimestamp,
                    bar,
                    i > 0 ? bars[i - 1] : null,
                    snapshots[i],
                    tickerCatalysts) is { } adverseNewsExit)
                (exitPrice, exitReason) = (bar.Close, adverseNewsExit);

            if (exitPrice.HasValue && exitReason is not null)
            {
                var finalized = TryFinalizeCompletedBarExit(
                    new CandidateReplayContext(
                        run,
                        candidateId,
                        strategy,
                        signal,
                        IsShort: false,
                        entryTimestamp,
                        entryPrice,
                        initialStopLossPrice,
                        takeProfitPrice,
                        stopDistance,
                        relativeVolume,
                        approximateTradeAmount,
                        bars,
                        snapshots,
                        entryIndex,
                        technicalEngine,
                        membership,
                        auditor),
                    i,
                    exitPrice.Value,
                    exitReason,
                    confirmedVwapFailure,
                    barsHeld,
                    previousSnapshot,
                    exitPriceLogTrend?.Slope,
                    exitVolumeLogTrend?.Slope,
                    ref pendingExit);
                if (finalized is not null)
                {
                    return finalized;
                }
            }
        }

        return (BuildOpenCandidate(run, candidateId, strategy, signal, "long", entryTimestamp,
            entryPrice, initialStopLossPrice, takeProfitPrice, stopDistance, bars[entryIndex - 1].Volume)
            with { PendingExitDecision = pendingExit }, bars.Count - 1);
    }

    // Replay one short from its next-open fill to its first stop, target, technical or time exit; mirror of the long builder.
    // Without a protective stop the risk unit is the planning price and only the strategy's own exits close the position.
    private (BacktestCandidateTrade Candidate, int ExitIndex)? CreateShortCandidate(
        string candidateId,
        BacktestRunConfig run,
        StrategyDefinition strategy,
        TradeSignal signal,
        StrategyOrderPlan canonicalOrderPlan,
        int entryIndex,
        int stopContextIndex,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        TradingFlow.Engine.Execution.ExecutionAuditor auditor,
        decimal relativeVolume,
        CancellationToken cancellationToken,
        IReadOnlyCollection<CatalystEvent>? tickerCatalysts = null)
    {
        var entryBar = bars[entryIndex];
        RequireProgressExitPreconditions(run, strategy);
        RequireFillCapPreconditions(run, strategy);
        var approximateTradeAmount = run.Portfolio.StartingCapital / run.Portfolio.MaxConcurrentPositions;
        var entryPrice = TechnicalExecutionEngine.UsesOriginalRiskForProgress(strategy)
            ? ResolveProgressEntryFillPrice(strategy, isShort: true, entryBar.Open)
            : ApplyShortEntrySlippage(entryBar.Open, relativeVolume, strategy, approximateTradeAmount);
        var initialStopLossPrice = canonicalOrderPlan.InitialStopPrice;
        var planningPrice = strategy.Execution.KeepsOpeningGaps() ? bars[entryIndex - 1].Close : entryPrice;
        // Without a protective stop the risk unit is the planning price, mirroring the long side.
        var stopDistance = strategy.ExitRules.HasProtectiveStop ? initialStopLossPrice - planningPrice : planningPrice;
        if ((strategy.ExitRules.HasProtectiveStop && initialStopLossPrice <= 0m) || stopDistance <= 0m)
        {
            return null;
        }

        var currentStopLossPrice = initialStopLossPrice;
        var takeProfitPrice = ResolveTakeProfitPrice(
            canonicalOrderPlan,
            planningPrice,
            stopDistance);
        if (strategy.ExitRules.HasProfitTarget && (takeProfitPrice <= 0 || takeProfitPrice >= planningPrice))
        {
            return null;
        }

        var entryTimestamp = entryBar.Timestamp;
        var lowestLowSinceEntry = Math.Min(entryPrice, entryBar.Low);

        // Opt-in conservative fill-day stop check for shorts (stop-only, matching live bracket protection active immediately after open fill).
        // Evaluated before the exit-horizon guard so a final-bar stop-out aligns with ChronologicalBacktestExecutionCoordinator.
        if (strategy.ExitRules.CheckProtectiveStopsOnFillDay &&
            strategy.ExitRules.HasProtectiveStop &&
            !(strategy.Execution.KeepsOpeningGaps() && entryBar.Open >= initialStopLossPrice) &&
            entryBar.High >= initialStopLossPrice)
        {
            var slippedFillDayStop = ApplyShortExitSlippage(initialStopLossPrice, snapshots[entryIndex].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, TradingFlow.Engine.Execution.ExecutionState.SignalGenerated, $"SHORT signal generated at {signal.CurrentPrice}", candidateId);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, entryTimestamp, TradingFlow.Engine.Execution.ExecutionState.OrderFilled, $"Simulated short fill at {entryPrice} (Stop: {initialStopLossPrice}, TP: {takeProfitPrice})", candidateId);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, entryBar.Timestamp, ExecutionState.PositionClosed, $"Short fill-day exit via stop_loss at {slippedFillDayStop}", candidateId);
            return (BuildCandidate(candidateId, strategy, signal, "short", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice,
                entryBar.Timestamp, initialStopLossPrice, "stop_loss", stopDistance, bars[entryIndex - 1].Volume), entryIndex);
        }

        var exitStartIndex = FindNextValidExecutionBarIndex(bars, entryIndex + 1, strategy);
        if (exitStartIndex >= bars.Count)
        {
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, ExecutionState.SignalGenerated,
                "Completed short signal retained without an executable exit horizon", candidateId);
            return (BuildOpenCandidate(run, candidateId, strategy, signal, "short", entryTimestamp,
                entryPrice, initialStopLossPrice, takeProfitPrice, stopDistance, bars[entryIndex - 1].Volume), entryIndex);
        }

        auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, TradingFlow.Engine.Execution.ExecutionState.SignalGenerated, $"SHORT signal generated at {signal.CurrentPrice}", candidateId);
        auditor.LogEvent(signal.Ticker, strategy.StrategyName, entryTimestamp, TradingFlow.Engine.Execution.ExecutionState.OrderFilled, $"Simulated short fill at {entryPrice} (Stop: {initialStopLossPrice}, TP: {takeProfitPrice})", candidateId);

        if (strategy.Execution.KeepsOpeningGaps() && strategy.ExitRules.HasProtectiveStop && entryBar.Open >= initialStopLossPrice)
        {
            var gapExitBar = bars[exitStartIndex];
            var gapExitPrice = ApplyShortExitSlippage(gapExitBar.Open, snapshots[exitStartIndex].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
            auditor.LogEvent(signal.Ticker, strategy.StrategyName, gapExitBar.Timestamp, ExecutionState.PositionClosed, $"Exit via {GapThroughStopExitReason} at {gapExitPrice}", candidateId);
            return (BuildCandidate(candidateId, strategy, signal, "short", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice,
                gapExitBar.Timestamp, gapExitPrice, GapThroughStopExitReason, stopDistance, bars[entryIndex - 1].Volume), exitStartIndex);
        }

        // Check pre-earnings and adverse-news reversal exits on the completed fill bar close when the main loop starts at entryIndex + 1,
        // so a short entered on D-2 open before D BMO or hit by adverse news on fill day schedules its next-open cover immediately.
        if (!strategy.ExitRules.CheckExitsFromFillDay &&
            TryBuildFillBarScheduledExit(
                run,
                candidateId,
                strategy,
                signal,
                isShort: true,
                entryTimestamp,
                entryPrice,
                initialStopLossPrice,
                takeProfitPrice,
                stopDistance,
                relativeVolume,
                approximateTradeAmount,
                bars,
                snapshots,
                entryIndex,
                exitStartIndex,
                tickerCatalysts,
                auditor) is { } shortFillBarExit)
        {
            return shortFillBarExit;
        }

        var technicalEngine = new TradingFlow.Engine.Execution.TechnicalExecutionEngine();
        var progressDistance = TechnicalExecutionEngine.ResolveProgressRiskDistance(strategy, true, entryPrice,
            initialStopLossPrice, stopDistance);
        // A kept gap through the initial stop is handled by the resting stop; disable progress exits when actual fill risk is non-positive.
        strategy = TechnicalExecutionEngine.WithoutProgressRulesUnlessRiskPositive(strategy, progressDistance);

        BacktestPendingExitDecision? pendingExit = null;
        var eligibleBarsHeld = 1;
        for (var i = FirstExitCheckIndex(strategy, entryIndex, exitStartIndex); i < bars.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bar = bars[i];
            // This boundary is frozen before prices are read; never choose it from the final observed stock bar.
            if (i > entryIndex && run.Engine.PrecommittedLiquidationSourceUtc == bar.Timestamp)
            {
                auditor.LogEvent(signal.Ticker,strategy.StrategyName,bar.Timestamp,ExecutionState.PositionClosed,
                    "Exit via scheduled_study_exit at precommitted session open",candidateId);
                return (BuildCandidate(candidateId,strategy,signal,"short",entryTimestamp,entryPrice,
                    initialStopLossPrice,takeProfitPrice,bar.Timestamp,bar.Open,"scheduled_study_exit",
                    stopDistance,bars[entryIndex-1].Volume),i);
            }
            if (!_sessionClock.ValidateExecutionWindow(
                    bar.Timestamp,
                    strategy.Execution.Timeframe,
                    strategy.Session))
            {
                continue;
            }

            var barsHeld = eligibleBarsHeld;
            eligibleBarsHeld++;
            var previousEligibleIndex = FindPreviousValidExecutionBarIndex(bars, i - 1, strategy);
            if (previousEligibleIndex >= entryIndex)
            {
                RequireTimelyProgressEvidence(strategy, bars[previousEligibleIndex], snapshots[previousEligibleIndex], bar, candidateSessionSchedules);
                currentStopLossPrice = technicalEngine.CalculateEffectiveShortStopLoss(
                    strategy,
                    snapshots[previousEligibleIndex],
                    entryPrice,
                    progressDistance,
                    initialStopLossPrice,
                    currentStopLossPrice,
                    lowestLowSinceEntry);
            }

            if (strategy.ExitRules.HasProtectiveStop && bar.High >= currentStopLossPrice)
            {
                var stopExitReason = currentStopLossPrice < initialStopLossPrice ? "trailing_stop" : "stop_loss";
                var slippedStopPrice = ApplyShortExitSlippage(currentStopLossPrice, snapshots[i].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
                auditor.LogEvent(signal.Ticker, strategy.StrategyName, bar.Timestamp, TradingFlow.Engine.Execution.ExecutionState.PositionClosed, $"Short exit via {stopExitReason} at {slippedStopPrice}", candidateId);
                return (BuildCandidate(candidateId, strategy, signal, "short", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice, bar.Timestamp, currentStopLossPrice, stopExitReason, stopDistance, bars[entryIndex - 1].Volume), i);
            }

            if (strategy.ExitRules.HasProfitTarget && bar.Low <= takeProfitPrice)
            {
                var slippedTakeProfit = ApplyShortExitSlippage(takeProfitPrice, snapshots[i].RelativeVolume ?? relativeVolume, strategy, approximateTradeAmount);
                auditor.LogEvent(signal.Ticker, strategy.StrategyName, bar.Timestamp, TradingFlow.Engine.Execution.ExecutionState.PositionClosed, $"Short exit via take_profit at {slippedTakeProfit}", candidateId);
                return (BuildCandidate(candidateId, strategy, signal, "short", entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice, bar.Timestamp, takeProfitPrice, "take_profit", stopDistance, bars[entryIndex - 1].Volume), i);
            }

            var confirmedVwapReclaim = technicalEngine.ShouldExitShortOnConfirmedVwapReclaim(strategy, snapshots, i, entryIndex,
                entryPrice, stopDistance, Math.Min(lowestLowSinceEntry, bar.Low), barsHeld);
            var strategyWithoutTrailing = strategy with
            {
                ExitRules = strategy.ExitRules with { EnableAtrTrailingStop = false, BreakevenActivationR = null, BreakevenOffsetR = null }
            };
            var previousSnapshot = previousEligibleIndex >= 0 ? snapshots[previousEligibleIndex] : null;
            var (exitPrice, exitReason) = confirmedVwapReclaim
                ? ((decimal?)bar.Close, "confirmed_vwap_reclaim")
                : technicalEngine.EvaluateShortBarForExit(
                strategyWithoutTrailing,
                bar,
                snapshots[i],
                entryPrice,
                initialStopLossPrice,
                takeProfitPrice,
                entryTimestamp,
                progressDistance,
                barsHeld,
                ref currentStopLossPrice,
                ref lowestLowSinceEntry,
                previousSnapshot);
            if (exitReason is null && GetBacktestPreEarningsExitReason(strategy, signal.Ticker, bar) is { } shortPreEarningsExit)
            {
                (exitPrice, exitReason) = (bar.Close, shortPreEarningsExit);
            }
            if (exitReason is null && GetBacktestAdverseNewsReversalExitReason(
                    strategy,
                    isShort: true,
                    entryPrice,
                    entryTimestamp,
                    bar,
                    i > 0 ? bars[i - 1] : null,
                    snapshots[i],
                    tickerCatalysts) is { } shortAdverseNewsExit)
            {
                (exitPrice, exitReason) = (bar.Close, shortAdverseNewsExit);
            }

            if (exitPrice.HasValue && exitReason is not null)
            {
                var finalized = TryFinalizeCompletedBarExit(
                    new CandidateReplayContext(
                        run,
                        candidateId,
                        strategy,
                        signal,
                        IsShort: true,
                        entryTimestamp,
                        entryPrice,
                        initialStopLossPrice,
                        takeProfitPrice,
                        stopDistance,
                        relativeVolume,
                        approximateTradeAmount,
                        bars,
                        snapshots,
                        entryIndex,
                        technicalEngine,
                        Membership: null,
                        auditor),
                    i,
                    exitPrice.Value,
                    exitReason,
                    confirmedVwapReclaim,
                    barsHeld,
                    previousSnapshot,
                    exitPriceLogSlope: null,
                    exitVolumeLogSlope: null,
                    ref pendingExit);
                if (finalized is not null)
                {
                    return finalized;
                }
            }
        }

        return (BuildOpenCandidate(run, candidateId, strategy, signal, "short", entryTimestamp,
            entryPrice, initialStopLossPrice, takeProfitPrice, stopDistance, bars[entryIndex - 1].Volume)
            with { PendingExitDecision = pendingExit }, bars.Count - 1);
    }

    // Immutable per-candidate replay state shared across exit finalization helpers to prevent positional parameter mixups.
    private readonly record struct CandidateReplayContext(
        BacktestRunConfig Run,
        string CandidateId,
        StrategyDefinition Strategy,
        TradeSignal Signal,
        bool IsShort,
        DateTimeOffset EntryTimestamp,
        decimal EntryPrice,
        decimal InitialStopLossPrice,
        decimal TakeProfitPrice,
        decimal StopDistance,
        decimal RelativeVolume,
        decimal ApproximateTradeAmount,
        IReadOnlyList<OhlcvBar> Bars,
        IReadOnlyList<IndicatorSnapshot> Snapshots,
        int EntryIndex,
        TechnicalExecutionEngine TechnicalEngine,
        TradingFlow.Engine.Abstractions.UniverseMembership? Membership,
        ExecutionAuditor Auditor);

    // Finalizes a completed-bar exit for either long or short replay: non-price exits record causal evidence and fill at the
    // next executable session open (or store a pending decision when no next bar exists), while price-triggered exits close
    // on the current bar. Returns null only when a scheduled exit falls beyond the loaded bar horizon.
    private (BacktestCandidateTrade Candidate, int ExitIndex)? TryFinalizeCompletedBarExit(
        CandidateReplayContext context,
        int barIndex,
        decimal exitPrice,
        string exitReason,
        bool confirmedVwapExit,
        int barsHeld,
        IndicatorSnapshot? previousSnapshot,
        decimal? exitPriceLogSlope,
        decimal? exitVolumeLogSlope,
        ref BacktestPendingExitDecision? pendingExit)
    {
        var bar = context.Bars[barIndex];
        var direction = context.IsShort ? "short" : "long";
        var auditPrefix = context.IsShort ? "Short exit via" : "Exit via";
        var entryBarVolume = context.Bars[context.EntryIndex - 1].Volume;

        if (!IsPriceTriggeredExitReason(exitReason))
        {
            var observations = CollectCompletedExitObservations(
                context,
                barIndex,
                barsHeld,
                previousSnapshot,
                confirmedVwapExit,
                exitPriceLogSlope,
                exitVolumeLogSlope,
                exitReason);
            var evidence = BacktestDecisionTiming.DescribeCompletedExit(bar, context.Strategy, observations, candidateSessionSchedules);
            var nextExitIndex = FindNextValidExecutionBarIndex(context.Bars, barIndex + 1, context.Strategy);
            if (nextExitIndex >= context.Bars.Count)
            {
                pendingExit ??= PendingExitDecision(context.Run, exitReason, evidence);
                return null;
            }

            var nextBar = context.Bars[nextExitIndex];
            RequireTimelyProgressEvidence(context.Strategy, bar, context.Snapshots[barIndex], nextBar, candidateSessionSchedules);
            var nextRelativeVolume = context.Run.Engine.PrecommittedLiquidationSourceUtc == nextBar.Timestamp
                ? context.Snapshots[barIndex].RelativeVolume ?? context.RelativeVolume
                : context.Snapshots[nextExitIndex].RelativeVolume ?? context.RelativeVolume;
            var nextExitPrice = context.IsShort
                ? ApplyShortExitSlippage(nextBar.Open, nextRelativeVolume, context.Strategy, context.ApproximateTradeAmount)
                : ApplyLongExitSlippage(nextBar.Open, nextRelativeVolume, context.Strategy, context.ApproximateTradeAmount);
            context.Auditor.LogEvent(
                context.Signal.Ticker,
                context.Strategy.StrategyName,
                nextBar.Timestamp,
                ExecutionState.PositionClosed,
                $"{auditPrefix} {exitReason} at {nextExitPrice}",
                context.CandidateId);
            return (BuildCandidate(
                context.CandidateId,
                context.Strategy,
                context.Signal,
                direction,
                context.EntryTimestamp,
                context.EntryPrice,
                context.InitialStopLossPrice,
                context.TakeProfitPrice,
                nextBar.Timestamp,
                nextExitPrice,
                exitReason,
                context.StopDistance,
                entryBarVolume) with { ExitEvidence = evidence }, nextExitIndex);
        }

        var barRelativeVolume = context.Snapshots[barIndex].RelativeVolume ?? context.RelativeVolume;
        var slippedExitPrice = context.IsShort
            ? ApplyShortExitSlippage(exitPrice, barRelativeVolume, context.Strategy, context.ApproximateTradeAmount)
            : ApplyLongExitSlippage(exitPrice, barRelativeVolume, context.Strategy, context.ApproximateTradeAmount);
        context.Auditor.LogEvent(
            context.Signal.Ticker,
            context.Strategy.StrategyName,
            bar.Timestamp,
            ExecutionState.PositionClosed,
            $"{auditPrefix} {exitReason} at {slippedExitPrice}",
            context.CandidateId);
        return (BuildCandidate(
            context.CandidateId,
            context.Strategy,
            context.Signal,
            direction,
            context.EntryTimestamp,
            context.EntryPrice,
            context.InitialStopLossPrice,
            context.TakeProfitPrice,
            bar.Timestamp,
            exitPrice,
            exitReason,
            context.StopDistance,
            entryBarVolume), barIndex);
    }

    // Gathers all true completed-bar exit predicates in evaluation precedence so causal exit evidence records every
    // simultaneous scheduled condition (VWAP confirmation, technical/time rules, entry-factor/off-list, pre-earnings, news).
    private List<BacktestExitCondition> CollectCompletedExitObservations(
        CandidateReplayContext context,
        int barIndex,
        int barsHeld,
        IndicatorSnapshot? previousSnapshot,
        bool confirmedVwapExit,
        decimal? exitPriceLogSlope,
        decimal? exitVolumeLogSlope,
        string exitReason)
    {
        var observations = new List<BacktestExitCondition>();
        var progressDistance = TechnicalExecutionEngine.ResolveProgressRiskDistance(context.Strategy, context.IsShort,
            context.EntryPrice, context.InitialStopLossPrice, context.StopDistance);
        if (context.IsShort)
        {
            if (confirmedVwapExit) observations.Add(BacktestExitCondition.ConfirmedVwapReclaim);
            TechnicalExecutionEngine.GetShortTechnicalOrTimeExitReason(
                context.Strategy,
                context.Snapshots[barIndex],
                barsHeld,
                context.Bars[barIndex].Timestamp,
                context.EntryTimestamp,
                previousSnapshot,
                observations,
                context.EntryPrice,
                progressDistance);
        }
        else
        {
            if (confirmedVwapExit) observations.Add(BacktestExitCondition.ConfirmedVwapFailure);
            context.TechnicalEngine.GetTechnicalOrTimeExitReason(
                context.Strategy,
                context.Snapshots[barIndex],
                barsHeld,
                context.Bars[barIndex].Timestamp,
                context.EntryTimestamp,
                exitPriceLogSlope,
                exitVolumeLogSlope,
                previousSnapshot,
                observations,
                context.EntryPrice,
                progressDistance);
            ObserveLongScheduledExits(context.Strategy, context.Bars, context.Snapshots, barIndex, context.Membership, exitReason, observations);
        }

        if (exitReason == TechnicalExecutionEngine.PreEarningsExitReason)
        {
            observations.Add(BacktestExitCondition.PreEarningsExit);
            RecordBacktestPreEarningsExit();
        }
        else if (exitReason == TechnicalExecutionEngine.AdverseNewsReversalExitReason)
        {
            observations.Add(BacktestExitCondition.AdverseNewsReversalExit);
        }

        return observations;
    }

    private static bool IsPriceTriggeredExitReason(string exitReason) =>
        exitReason.Equals("take_profit", StringComparison.OrdinalIgnoreCase) ||
        exitReason.Equals("trailing_stop", StringComparison.OrdinalIgnoreCase) ||
        exitReason.StartsWith("stop_loss", StringComparison.OrdinalIgnoreCase);

    private static decimal ApplyLongExitSlippage(
        decimal price,
        decimal relativeVolume,
        StrategyDefinition strategy,
        decimal approximateTradeAmount)
    {
        return TradingFlow.Engine.Risk.DynamicSlippageModel.ApplyLongExitSlippage(
            price,
            relativeVolume,
            strategy.Execution.SlippageBps,
            approximateTradeAmount);
    }

    private static decimal ApplyShortEntrySlippage(
        decimal price,
        decimal relativeVolume,
        StrategyDefinition strategy,
        decimal approximateTradeAmount)
    {
        return TradingFlow.Engine.Risk.DynamicSlippageModel.ApplyShortEntrySlippage(
            price,
            relativeVolume,
            strategy.Execution.SlippageBps,
            approximateTradeAmount);
    }

    private static decimal ApplyShortExitSlippage(
        decimal price,
        decimal relativeVolume,
        StrategyDefinition strategy,
        decimal approximateTradeAmount)
    {
        return TradingFlow.Engine.Risk.DynamicSlippageModel.ApplyShortExitSlippage(
            price,
            relativeVolume,
            strategy.Execution.SlippageBps,
            approximateTradeAmount);
    }

    // Preserves the exact synthetic fill used by new progress rules so the portfolio can verify its actual entry basis.
    private static BacktestCandidateTrade BuildCandidate(
        string candidateId,
        StrategyDefinition strategy,
        TradeSignal signal,
        string direction,
        DateTimeOffset entryTimestamp,
        decimal entryPrice,
        decimal stopLossPrice,
        decimal takeProfitPrice,
        DateTimeOffset? exitTimestamp,
        decimal? exitPrice,
        string exitReason,
        decimal stopDistance,
        decimal entryBarVolume)
    {
        return new BacktestCandidateTrade(
            signal.Ticker,
            strategy.StrategyName,
            direction,
            entryTimestamp,
            TechnicalExecutionEngine.UsesOriginalRiskForProgress(strategy) ? entryPrice : Decimal.Round(entryPrice, 4),
            Decimal.Round(stopLossPrice, 4),
            Decimal.Round(takeProfitPrice, 4),
            exitTimestamp,
            exitPrice is { } price ? Decimal.Round(price, 4) : null,
            exitReason,
            Decimal.Round(stopDistance, 4),
            entryBarVolume,
            ResolvePortfolioSelectionScore(strategy, signal),
            ResolveInitialStopKind(strategy),
            strategy.StrategyId,
            candidateId)
        {
            PlanningReferencePrice = ResolvePlanningReferencePrice(strategy, direction, stopLossPrice, stopDistance)
        };
    }

    // Recover the prior-close planning price that kept-gap strategies size from. With a stop it is the stop shifted back by the
    // stop distance; without one the candidate builders set the risk unit to the planning price itself (stop price 0), so
    // shifting from 0 would give a negative price for a short. Strategies that do not keep gaps plan from the fill.
    private static decimal? ResolvePlanningReferencePrice(StrategyDefinition strategy, string direction, decimal stopLossPrice, decimal stopDistance)
    {
        if (!strategy.Execution.KeepsOpeningGaps()) return null;
        if (!strategy.ExitRules.HasProtectiveStop) return Decimal.Round(stopDistance, 4);
        return Decimal.Round(direction == "long" ? stopLossPrice + stopDistance : stopLossPrice - stopDistance, 4);
    }

    // First bar whose completed close is checked for exits. With check_exits_from_fill_day (daily rules without a stop) it is the
    // fill bar itself: the position was filled at its open, so its close is a later, known price, and a hit fills at the next open.
    // Otherwise exits start at the next eligible bar, after the protective orders placed at the fill bar's close exist.
    private static int FirstExitCheckIndex(StrategyDefinition strategy, int entryIndex, int exitStartIndex) =>
        strategy.ExitRules.CheckExitsFromFillDay ? entryIndex : exitStartIndex;

    private const string GapThroughStopExitReason = "gap_fill_through_structural_stop";

    // Preserve an unfinished hypothesis without manufacturing an executable exit or weakening a required liquidation.
    private static BacktestCandidateTrade BuildOpenCandidate(BacktestRunConfig run, string candidateId,
        StrategyDefinition strategy, TradeSignal signal, string direction, DateTimeOffset entryTimestamp,
        decimal entryPrice, decimal stopPrice, decimal targetPrice, decimal distance, decimal volume)
    {
        if (run.Engine.PrecommittedLiquidationSourceUtc is not null)
            throw new InvalidOperationException("Required precommitted liquidation has no executable source slice.");
        return BuildCandidate(candidateId, strategy, signal, direction, entryTimestamp, entryPrice,
            stopPrice, targetPrice, null, null, "open_at_study_end", distance, volume);
    }

    // Retain a pending intention only when its source was available by the frozen study cutoff.
    private static BacktestPendingExitDecision? PendingExitDecision(BacktestRunConfig run, string reason,
        BacktestExitEvidence evidence) =>
        run.TimeWindow.End is { } cutoff && evidence.AvailableAtUtc > cutoff
            ? null
            : new(evidence.AvailableAtUtc, reason) { ExitEvidence = evidence };

    private static string ResolveInitialStopKind(StrategyDefinition strategy) =>
        NormalizeRuleName(strategy.ExitRules.InitialStopMode) switch
        {
            "atr" => "atr",
            ExitRules.NoStop => ExitRules.NoStop,
            _ => "structural"
        };

    // Delegates candidate selection scoring to the shared PortfolioCandidateRanker used identically by backtest and live/paper.
    private static decimal ResolvePortfolioSelectionScore(
        StrategyDefinition strategy,
        TradeSignal signal) =>
        PortfolioCandidateRanker.ResolveSelectionScore(strategy, signal);

    private static decimal ResolveTakeProfitPrice(
        StrategyOrderPlan orderPlan,
        decimal entryPrice,
        decimal stopDistance)
    {
        var mode = NormalizeRuleName(orderPlan.ProfitTargetMode);
        // No target order: 0 is never a valid long target and every target check is skipped for this mode.
        if (mode == ExitRules.NoProfitTarget) return 0m;
        if (mode == "vwap" && orderPlan.ProfitTargetReferencePrice is { } vwap)
        {
            return vwap;
        }

        return orderPlan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase)
            ? entryPrice - (stopDistance * orderPlan.TargetRMultiple)
            : entryPrice + (stopDistance * orderPlan.TargetRMultiple);
    }

    // Shared helper evaluating fill-day completed-bar pre-earnings and adverse-news reversal exits for long and short candidates.
    private (BacktestCandidateTrade Candidate, int ExitIndex)? TryBuildFillBarScheduledExit(
        BacktestRunConfig run,
        string candidateId,
        StrategyDefinition strategy,
        TradeSignal signal,
        bool isShort,
        DateTimeOffset entryTimestamp,
        decimal entryPrice,
        decimal initialStopLossPrice,
        decimal takeProfitPrice,
        decimal stopDistance,
        decimal relativeVolume,
        decimal approximateTradeAmount,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int entryIndex,
        int exitStartIndex,
        IReadOnlyCollection<CatalystEvent>? tickerCatalysts,
        ExecutionAuditor auditor)
    {
        var entryBar = bars[entryIndex];
        var scheduledExit = GetBacktestPreEarningsExitReason(strategy, signal.Ticker, entryBar);
        BacktestExitCondition? condition = scheduledExit is not null
            ? BacktestExitCondition.PreEarningsExit
            : null;
        if (scheduledExit is null &&
            GetBacktestAdverseNewsReversalExitReason(
                strategy,
                isShort,
                entryPrice,
                entryTimestamp,
                entryBar,
                entryIndex > 0 ? bars[entryIndex - 1] : null,
                snapshots[entryIndex],
                tickerCatalysts) is { } newsExit)
        {
            scheduledExit = newsExit;
            condition = BacktestExitCondition.AdverseNewsReversalExit;
        }

        if (scheduledExit is null || condition is null)
        {
            return null;
        }

        if (condition == BacktestExitCondition.PreEarningsExit)
        {
            RecordBacktestPreEarningsExit();
        }

        var entryExitEvidence = BacktestDecisionTiming.DescribeCompletedExit(
            entryBar, strategy, [condition.Value], candidateSessionSchedules);
        var nextExitBar = bars[exitStartIndex];
        var nextRelativeVolume = run.Engine.PrecommittedLiquidationSourceUtc == nextExitBar.Timestamp
            ? snapshots[entryIndex].RelativeVolume ?? relativeVolume
            : snapshots[exitStartIndex].RelativeVolume ?? relativeVolume;
        var nextExitPrice = isShort
            ? ApplyShortExitSlippage(nextExitBar.Open, nextRelativeVolume, strategy, approximateTradeAmount)
            : ApplyLongExitSlippage(nextExitBar.Open, nextRelativeVolume, strategy, approximateTradeAmount);
        var direction = isShort ? "short" : "long";
        auditor.LogEvent(signal.Ticker, strategy.StrategyName, nextExitBar.Timestamp, ExecutionState.PositionClosed,
            $"{(isShort ? "Short e" : "E")}xit via {scheduledExit} at {nextExitPrice}", candidateId);
        return (BuildCandidate(candidateId, strategy, signal, direction, entryTimestamp, entryPrice, initialStopLossPrice, takeProfitPrice,
            nextExitBar.Timestamp, nextExitPrice, scheduledExit, stopDistance, bars[entryIndex - 1].Volume)
            with { ExitEvidence = entryExitEvidence }, exitStartIndex);
    }

    // Evaluates optional opening-gap chase/adverse entry guards against TriggerReferencePrice (falling back to prior close)
    // and planned 1R, then the setup's pivot-extension and stop-width caps against the same opening price; under
    // DailyRthFiveMinuteV1 resolves the 09:30 NY 5m opening print to match actual fine execution fills.
    private string? GetBacktestOpeningGapRejection(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        StrategyOrderPlan canonicalOrderPlan,
        decimal? setupPivotPrice,
        IReadOnlyList<OhlcvBar> executionBars,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> barsByTimeframe,
        int plannedEntryIndex)
    {
        if (strategy.Execution.MaxChaseOpenGapR is null && strategy.Execution.MaxAdverseOpenGapR is null &&
            !OpeningGapEntryGuard.HasFillCaps(strategy))
        {
            return null;
        }

        if (plannedEntryIndex < 1 || plannedEntryIndex >= executionBars.Count)
        {
            return null;
        }

        var isShort = canonicalOrderPlan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
        var planningPrice = canonicalOrderPlan.TriggerReferencePrice > 0m
            ? canonicalOrderPlan.TriggerReferencePrice
            : executionBars[plannedEntryIndex - 1].Close;
        var initialStop = canonicalOrderPlan.InitialStopPrice;
        var stopDistance = strategy.ExitRules.HasProtectiveStop
            ? (isShort ? initialStop - planningPrice : planningPrice - initialStop)
            : planningPrice;

        var openPrice = executionBars[plannedEntryIndex].Open;
        if (run.Engine.ExecutionReplayPolicyId == ExecutionReplayPolicy.DailyRthFiveMinuteV1 &&
            candidateSessionSchedules is { } schedules &&
            barsByTimeframe.TryGetValue(ExecutionReplayPolicy.Timeframe, out var fine))
        {
            var entryOpen = FineExecutionTiming.SessionOpen(
                executionBars[plannedEntryIndex].Timestamp,
                strategy.Session.ExchangeTimezone,
                schedules);
            if (FindUniqueSliceAt(fine, entryOpen) is { } opening && opening.Open > 0m)
            {
                openPrice = opening.Open;
            }
        }

        return OpeningGapEntryGuard.GetRejectionReason(
                strategy.Execution,
                isShort,
                planningPrice,
                openPrice,
                stopDistance) ??
            // The caps are checked on the modeled fill: the open plus the fixed slippage the simulator applies.
            OpeningGapEntryGuard.GetFillCapRejectionReason(strategy, isShort, setupPivotPrice,
                ResolveProgressEntryFillPrice(strategy, isShort, openPrice), initialStop);
    }

    // Resolves the economic entry UTC timestamp for a backtest bar: for non-continuous daily bars stamped at 00:00 exchange
    // time, returns the actual session open (e.g., 09:30 America/New_York) so pre-market news before the fill is never treated as post-entry.
    internal static DateTimeOffset ResolveBacktestEntryTimestampUtc(
        StrategyDefinition strategy,
        DateTimeOffset entryBarTimestamp,
        IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Indicators.MarketSessionSchedule>? schedules)
    {
        if (!TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe) || strategy.Session.IsContinuousMarket)
        {
            return entryBarTimestamp.ToUniversalTime();
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(strategy.Session.ExchangeTimezone);
        var local = TimeZoneInfo.ConvertTime(entryBarTimestamp, zone).DateTime;
        var date = DateOnly.FromDateTime(local);
        if (schedules is not null &&
            schedules.TryGetValue(date, out var session) &&
            session.IsTradingDay)
        {
            var localOpen = DateTime.SpecifyKind(date.ToDateTime(session.RegularOpen), DateTimeKind.Unspecified);
            return new DateTimeOffset(localOpen, zone.GetUtcOffset(localOpen)).ToUniversalTime();
        }

        // Fallback to standard 09:30 exchange open when authoritative schedule is absent (isolated unit tests).
        var defaultOpen = DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(9, 30)), DateTimeKind.Unspecified);
        return new DateTimeOffset(defaultOpen, zone.GetUtcOffset(defaultOpen)).ToUniversalTime();
    }

    // Evaluates the shared adverse-news + confirmed price reversal exit on a completed backtest bar using strictly causal
    // post-entry catalysts. Short-circuits on price reversal BEFORE querying SQLite ReadWindow to avoid unnecessary I/O,
    // and honors the explicit frozen historical receipt-delay contract when strategy.EntryRules.CatalystReceiptDelayMinutes is set.
    internal static string? EvaluateBacktestAdverseNewsReversalExit(
        StrategyDefinition strategy,
        bool isShort,
        decimal entryPrice,
        DateTimeOffset entryBarTimestamp,
        OhlcvBar bar,
        OhlcvBar? priorBar,
        IndicatorSnapshot snapshot,
        IReadOnlyCollection<CatalystEvent>? tickerCatalysts,
        IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Indicators.MarketSessionSchedule>? schedules)
    {
        if (!strategy.ExitRules.ExitOnAdverseNewsReversal)
        {
            return null;
        }

        // Fast-path price check BEFORE querying SQLite ReadWindow or copying catalyst collections.
        if (!TechnicalExecutionEngine.IsAdverseNewsPriceReversalConfirmed(
                strategy.ExitRules.EffectiveAdverseNewsReversalMode,
                isShort,
                entryPrice,
                bar.Close,
                priorBar?.Low,
                priorBar?.High,
                snapshot.Vwap))
        {
            return null;
        }

        var decisionUtc = TradingFlow.Engine.Earnings.EarningsProximityCalculator.ResolveDecisionCloseUtc(
            bar,
            strategy.Execution.Timeframe,
            strategy.Session.ExchangeTimezone,
            schedules,
            strategy.Session.IsContinuousMarket);
        var entryOpenUtc = ResolveBacktestEntryTimestampUtc(strategy, entryBarTimestamp, schedules);
        var lookbackStart = decisionUtc.AddHours(-(double)strategy.ExitRules.EffectiveAdverseNewsLookbackHours);
        var windowStart = entryOpenUtc > lookbackStart ? entryOpenUtc : lookbackStart;

        IReadOnlyList<CatalystEvent>? catalystsForBar = tickerCatalysts is BacktestCatalystHistory.Series series
            ? series.ReadWindow(windowStart, decisionUtc)
            : tickerCatalysts is IReadOnlyList<CatalystEvent> { Count: > 0 } list
                ? list
                : tickerCatalysts is { Count: > 0 } collection
                    ? [.. collection]
                    : snapshot.Catalyst is { } single
                        ? [single]
                        : null;

        var usesHistoricalReceiptDelayContract = strategy.EntryRules.CatalystReceiptDelayMinutes is not null;
        var receiptDelayMinutes = strategy.EntryRules.CatalystReceiptDelayMinutes ?? 0;

        return TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy,
            isShort,
            entryPrice,
            entryOpenUtc,
            bar.Close,
            priorBar?.Low,
            priorBar?.High,
            snapshot.Vwap,
            decisionUtc,
            catalystsForBar,
            receiptDelayMinutes,
            usesHistoricalReceiptDelayContract);
    }

    // Instance wrapper forwarding candidateSessionSchedules to the shared backtest adverse-news reversal exit evaluator.
    private string? GetBacktestAdverseNewsReversalExitReason(
        StrategyDefinition strategy,
        bool isShort,
        decimal entryPrice,
        DateTimeOffset entryTimestamp,
        OhlcvBar bar,
        OhlcvBar? priorBar,
        IndicatorSnapshot snapshot,
        IReadOnlyCollection<CatalystEvent>? tickerCatalysts)
    {
        return EvaluateBacktestAdverseNewsReversalExit(
            strategy,
            isShort,
            entryPrice,
            entryTimestamp,
            bar,
            priorBar,
            snapshot,
            tickerCatalysts,
            candidateSessionSchedules);
    }

    private static string NormalizeRuleName(string? value)
    {
        return String.IsNullOrWhiteSpace(value)
            ? String.Empty
            : value.Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant();
    }

    private int FindPreviousValidExecutionBarIndex(
        IReadOnlyList<OhlcvBar> bars,
        int startIndex,
        StrategyDefinition strategy)
    {
        for (var index = Math.Min(startIndex, bars.Count - 1);
             index >= 0;
             index--)
        {
            if (_sessionClock.ValidateExecutionWindow(
                    bars[index].Timestamp,
                    strategy.Execution.Timeframe,
                    strategy.Session))
            {
                return index;
            }
        }

        return -1;
    }
}
