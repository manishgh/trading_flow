using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

// Strategies that are entered by a stop order for the next day only (execution.next_day_stop_order). The candidate states the order; whether it fills, and
// how the position is closed, is decided day by day in ChronologicalBacktestExecutionCoordinator.NextDayStop.cs.
public sealed partial class BacktestRunner
{
    /// <summary>Refuses the run settings under which a stop order for the next day has no defined meaning: only the plain daily replay fills it, and it keeps positions open at the end.</summary>
    private void RequireNextDayStopSupport(BacktestRunConfig run, StrategyDefinition strategy)
    {
        if (strategy.Execution.NextDayStopOrder is null) return;
        if (run.Engine.ExecutionReplayPolicyId is not null || run.Engine.PrecommittedLiquidationSourceUtc is not null || IsDecisionHour(strategy))
            throw new NotSupportedException($"{strategy.StrategyName} enters by a stop order for the next day. Only the plain daily replay fills it: remove execution_replay_policy_id, the fixed closing date or the decision-hour timing.");
        // Two positions in one stock could each be closed by the other one's orders.
        if (!run.Portfolio.PreventOverlappingTickerPositions)
            throw new NotSupportedException($"{strategy.StrategyName} enters by a stop order for the next day and needs prevent_overlapping_ticker_positions: true.");
    }

    /// <summary>The averages after each day's close, by the start of the following candle, so that a session can only use what was known before it.</summary>
    internal static IReadOnlyDictionary<DateTimeOffset, EveningAverages> EveningAveragesBySession(StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars, IReadOnlyList<IndicatorSnapshot> snapshots)
    {
        var averages = new Dictionary<DateTimeOffset, EveningAverages>(Math.Max(0, bars.Count - 1));
        for (var i = 1; i < bars.Count; i++)
            averages[bars[i].Timestamp.ToUniversalTime()] = new(snapshots[i - 1].Ema10, snapshots[i - 1].Sma10, strategy.ExitRules.ResolveVolatilityUnit(snapshots[i - 1]));
        return averages;
    }

    /// <summary>
    /// The order for the next session: entry at the order's price, stop from the decision's plan, no prediction of a fill or an exit. Null when the plan has
    /// no usable stop. Nothing of the entry day is read except that it exists.
    /// </summary>
    private static (BacktestCandidateTrade Candidate, int ExitIndex)? CreateNextDayStopCandidate(string candidateId, BacktestRunConfig run, StrategyDefinition strategy,
        TradeSignal signal, StrategyOrderPlan plan, IReadOnlyList<OhlcvBar> bars, int entryIndex, IReadOnlyDictionary<DateTimeOffset, EveningAverages> averages, ExecutionAuditor auditor)
    {
        var isShort = plan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
        var entry = plan.TriggerReferencePrice;
        var distance = isShort ? plan.InitialStopPrice - entry : entry - plan.InitialStopPrice;
        if (entryIndex < 1 || entry <= 0m || plan.InitialStopPrice <= 0m || distance <= 0m) return null;
        auditor.LogEvent(signal.Ticker, strategy.StrategyName, signal.Timestamp, ExecutionState.SignalGenerated,
            FormattableString.Invariant($"{(isShort ? "SHORT" : "LONG")} signal: stop order at {entry} for the next session only, stop {plan.InitialStopPrice}"), candidateId);
        var candidate = BuildOpenCandidate(run, candidateId, strategy, signal, isShort ? "short" : "long", bars[entryIndex].Timestamp, entry,
            plan.InitialStopPrice, 0m, distance, bars[entryIndex - 1].Volume);
        return (candidate with { PlanningReferencePrice = candidate.EntryPrice, NextDayStop = new(strategy.Execution.NextDayStopOrder!, averages) }, entryIndex);
    }

    /// <summary>
    /// Whether the SEC's Rule 201 would limit the short sale when the price reaches the order, so that no fill can be counted on. Only for strategies that
    /// follow the rule (execution.enforce_sec_rule_201); an opening below the limit is checked separately.
    /// </summary>
    private static bool IsNextDayShortSaleLimited(StrategyDefinition strategy, StrategyOrderPlan plan, OhlcvBar signalDay) =>
        strategy.Execution is { NextDayStopOrder: not null, EnforceSecRule201: true } && plan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) && NextDayStopOrderRules.IsShortSaleLimited(plan.TriggerReferencePrice, signalDay.Close);
}
