using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

// Decision-hour candidates (long and short): the entry fills on the decision session's last-hour bar; afterwards the hourly
// bars are walked in time order, checking the stop and target on each (stop first when both fall in one bar), and each later
// session's decision runs at its decision time, so a technical or time exit fills on that session's last-hour bar.
public sealed partial class BacktestRunner
{
    /// <summary>The per-stock evidence an exit walk reads: the decided sessions, the hourly bars and the completed daily snapshots.</summary>
    private sealed record DecisionHourExitContext(StrategyDefinition Strategy, IReadOnlyList<DecisionHourSession> Sessions,
        IReadOnlyList<OhlcvBar> HourlyBars, IReadOnlyList<IndicatorSnapshot> DailySnapshots);

    // Refuses exit policies that decision-hour replay cannot faithfully reproduce against actual fills.
    internal static void ValidateDecisionHourExitPolicy(BacktestRunConfig run, StrategyDefinition strategy)
    {
        if (strategy.ExitRules.ExitOnAdverseNewsReversal)
        {
            throw new InvalidOperationException(
                $"Strategy '{strategy.StrategyName}' enables exit_on_adverse_news_reversal, which is not yet supported in decision-hour backtest replay.");
        }
        if (strategy.ExitRules.BreakevenActivationR is not null)
            throw new NotSupportedException("Decision-hour replay does not yet update resting protection from a completed daily breakeven watermark.");
        if (OpeningGapEntryGuard.HasFillCaps(strategy))
            throw new NotSupportedException("Decision-hour replay does not check pivot-extension and stop caps at the last-hour fill.");
        RequireProgressExitPreconditions(run, strategy);
    }

    /// <summary>
    /// Builds the candidate of a decision triggered on session <paramref name="entrySession"/>: fill on its last-hour bar at
    /// the open plus slippage, stop distance and target planned from the decision price, then the first exit of the walk, or an
    /// open candidate when none occurs before the data ends. Returns null when the stop or target is invalid.
    /// </summary>
    private BacktestCandidateTrade? CreateDecisionHourCandidate(string candidateId, BacktestRunConfig run, DecisionHourExitContext context,
        int entrySession, TradeSignal signal, StrategyOrderPlan orderPlan, ExecutionAuditor auditor)
    {
        var strategy = context.Strategy;
        ValidateDecisionHourExitPolicy(run, strategy);
        var session = context.Sessions[entrySession];
        var fillBar = session.Decision!.LastHourBar;
        var isShort = orderPlan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
        var direction = isShort ? "short" : "long";
        var approximateTradeAmount = run.Portfolio.StartingCapital / run.Portfolio.MaxConcurrentPositions;
        var relativeVolume = session.Snapshot!.RelativeVolume ?? 1.0m;
        var entryPrice = TechnicalExecutionEngine.UsesOriginalRiskForProgress(strategy)
            ? ResolveProgressEntryFillPrice(strategy, isShort, fillBar.Open)
            : isShort
                ? ApplyShortEntrySlippage(fillBar.Open, relativeVolume, strategy, approximateTradeAmount)
                : DynamicSlippageModel.ApplyLongSlippage(fillBar.Open, relativeVolume, strategy.Execution.SlippageBps, approximateTradeAmount);
        var (stop, stopDistance, target) = DecisionHourProtection(strategy, orderPlan, isShort);
        if (stopDistance is null) return null;

        auditor.LogEvent(signal.Ticker, strategy.StrategyName, session.DecisionTimeUtc, ExecutionState.SignalGenerated,
            $"{direction.ToUpperInvariant()} decision-hour signal at {signal.CurrentPrice}", candidateId);
        auditor.LogEvent(signal.Ticker, strategy.StrategyName, fillBar.Timestamp, ExecutionState.OrderFilled,
            $"Simulated last-hour fill at {entryPrice} (Stop: {stop}, TP: {target})", candidateId);
        var progressDistance = TechnicalExecutionEngine.ResolveProgressRiskDistance(strategy, isShort, entryPrice, stop, stopDistance.Value);
        // A fill at or through the stop has no positive original risk: the resting stop handles it, as on the daily paths.
        var exitContext = context with
        {
            Strategy = TechnicalExecutionEngine.WithoutProgressRulesUnlessRiskPositive(strategy, progressDistance)
        };
        var exit = FindDecisionHourExit(exitContext, entrySession, isShort, stop, target, relativeVolume, approximateTradeAmount,
            entryPrice, progressDistance);
        var volume = session.Decision.ProvisionalDailyBar.Volume;
        if (exit is null)
            return BuildOpenCandidate(run, candidateId, strategy, signal, direction, fillBar.Timestamp, entryPrice, stop, target,
                stopDistance.Value, volume) with { FillTimeframe = ExecutionRules.DecisionHourFillTimeframe };
        auditor.LogEvent(signal.Ticker, strategy.StrategyName, exit.At, ExecutionState.PositionClosed,
            $"Exit via {exit.Reason} at {exit.Price}", candidateId);
        return BuildCandidate(candidateId, strategy, signal, direction, fillBar.Timestamp, entryPrice, stop, target, exit.At,
            exit.Price, exit.Reason, stopDistance.Value, volume) with { FillTimeframe = ExecutionRules.DecisionHourFillTimeframe };
    }

    /// <summary>
    /// The protective prices planned from the decision price (the plan's trigger reference): the stop, the risk unit (the
    /// decision price itself without a stop, as in the daily builders) and the target; a null distance marks an invalid plan.
    /// </summary>
    private static (decimal Stop, decimal? Distance, decimal Target) DecisionHourProtection(StrategyDefinition strategy,
        StrategyOrderPlan orderPlan, bool isShort)
    {
        var planningPrice = orderPlan.TriggerReferencePrice;
        var stop = orderPlan.InitialStopPrice;
        var distance = !strategy.ExitRules.HasProtectiveStop ? planningPrice : isShort ? stop - planningPrice : planningPrice - stop;
        if ((strategy.ExitRules.HasProtectiveStop && stop <= 0m) || distance <= 0m) return (stop, null, 0m);
        var target = ResolveTakeProfitPrice(orderPlan, planningPrice, distance);
        var invalidTarget = isShort ? target <= 0m || target >= planningPrice : target <= planningPrice;
        return strategy.ExitRules.HasProfitTarget && invalidTarget ? (stop, null, target) : (stop, distance, target);
    }

    /// <summary>
    /// Walks the hourly bars after the entry fill in time order. Before each bar, every later session whose decision time has
    /// come is decided (a technical or time exit returns that session's last-hour bar, filled at its open less slippage); then
    /// the bar is checked against the stop and target. Returns null when nothing exits before the data ends.
    /// </summary>
    private DecisionHourExit? FindDecisionHourExit(DecisionHourExitContext context, int entrySession, bool isShort, decimal stop,
        decimal target, decimal relativeVolume, decimal approximateTradeAmount, decimal entryPrice, decimal progressDistance)
    {
        var entry = context.Sessions[entrySession];
        var fillBar = entry.Decision!.LastHourBar;
        // The fill bar's range after the fill can already reach the stop or target (stop first); known at the bar's end.
        if (ProtectiveExitOn(context.Strategy, fillBar, isShort, stop, target) is { } onFillBar)
            return onFillBar with { At = fillBar.Timestamp.AddHours(1) };
        var next = entrySession + 1;
        var barsHeld = 0;
        foreach (var bar in ExitSlicesAfter(context, entrySession, fillBar.Timestamp))
        {
            for (; next < context.Sessions.Count && context.Sessions[next].DecisionTimeUtc <= bar.Timestamp; next++)
            {
                // Every held session counts towards the bar limit, also one without a decision (missing hourly bars), so
                // the limit is never silently extended; its exit then fills at the next session that can decide.
                barsHeld++;
                if (context.Sessions[next] is not { Decision: { } decision, Snapshot: { } snapshot } session) continue;
                var entryClock = TechnicalExecutionEngine.UsesOriginalRiskForProgress(context.Strategy)
                    ? fillBar.Timestamp : entry.DecisionTimeUtc;
                var reason = DecisionHourExitReason(context, session, snapshot, isShort, barsHeld, entryClock,
                    entryPrice, progressDistance);
                if (reason is null) continue;
                var lastHour = decision.LastHourBar;
                var price = isShort
                    ? ApplyShortExitSlippage(lastHour.Open, snapshot.RelativeVolume ?? relativeVolume, context.Strategy, approximateTradeAmount)
                    : ApplyLongExitSlippage(lastHour.Open, snapshot.RelativeVolume ?? relativeVolume, context.Strategy, approximateTradeAmount);
                return new(lastHour, price, reason, lastHour.Timestamp);
            }
            if (ProtectiveExitOn(context.Strategy, bar, isShort, stop, target) is { } protective) return protective;
        }
        return null;
    }

    /// <summary>
    /// The slices resting orders are checked on after the entry fill, in time order: each later session's unresolved window
    /// (09:30 to its first hourly bar, or the whole session without hourly bars) and every hourly bar after the fill bar.
    /// </summary>
    private static IEnumerable<OhlcvBar> ExitSlicesAfter(DecisionHourExitContext context, int entrySession, DateTimeOffset fillTime) =>
        context.Sessions.Skip(entrySession + 1).Where(session => session.Window is not null).Select(session => session.Window!.Bar)
            .Concat(context.HourlyBars.Where(bar => bar.Timestamp > fillTime)).OrderBy(bar => bar.Timestamp);

    /// <summary>
    /// The technical or time exit a later session's decision reads from its provisional snapshot (shared exit rules: the long
    /// rules of TechnicalExecutionEngine, the short mirror of the daily builder), with the prior completed daily snapshot as the
    /// previous observation; null keeps the position.
    /// </summary>
    private static string? DecisionHourExitReason(DecisionHourExitContext context, DecisionHourSession session, IndicatorSnapshot snapshot,
        bool isShort, int barsHeld, DateTimeOffset entryDecisionTime, decimal entryPrice, decimal progressDistance)
    {
        var previous = session.DailyIndex > 0 ? context.DailySnapshots[session.DailyIndex - 1] : null;
        return isShort
            ? TechnicalExecutionEngine.GetShortTechnicalOrTimeExitReason(context.Strategy, snapshot, barsHeld, session.DecisionTimeUtc,
                entryDecisionTime, previous, entryPrice: entryPrice, stopDistance: progressDistance)
            : new TechnicalExecutionEngine().GetTechnicalOrTimeExitReason(context.Strategy, snapshot, barsHeld, session.DecisionTimeUtc,
                entryDecisionTime, previousSnapshot: previous, entryPrice: entryPrice, stopDistance: progressDistance);
    }

    /// <summary>
    /// The stop or target a completed hourly bar touches, stop first when both are touched (the worst case, as the shared
    /// simulator fills them); a bar opening through a level fills at its open. Prices are estimates; the execution coordinator decides the actual fills.
    /// </summary>
    private static DecisionHourExit? ProtectiveExitOn(StrategyDefinition strategy, OhlcvBar bar, bool isShort, decimal stop, decimal target)
    {
        if (strategy.ExitRules.HasProtectiveStop && (isShort ? bar.High >= stop : bar.Low <= stop))
            return new(bar, isShort ? Math.Max(stop, bar.Open) : Math.Min(stop, bar.Open), "stop_loss", bar.Timestamp);
        if (strategy.ExitRules.HasProfitTarget && (isShort ? bar.Low <= target : bar.High >= target))
            return new(bar, isShort ? Math.Min(target, bar.Open) : Math.Max(target, bar.Open), "take_profit", bar.Timestamp);
        return null;
    }
}
