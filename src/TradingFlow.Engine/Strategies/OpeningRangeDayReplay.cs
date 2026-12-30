using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Risk;

namespace TradingFlow.Engine.Strategies;

/// <summary>A breakout of the day and what the strategy's own exit rules made of it. Prices are candle prices without costs.</summary>
/// <param name="EntryPrice">The opening price of the candle after the breakout; null while that candle is not finished.</param>
/// <param name="ExitAtUtc">When the trade ended; null while it would still run.</param>
/// <param name="ExitReason">"stop", "target", "end of day", or "no candle to enter at" when the trade never began.</param>
public sealed record OpeningRangeTrade(IntradayBreakoutSignal Signal, decimal? EntryPrice = null, DateTimeOffset? ExitAtUtc = null, decimal? ExitPrice = null, string? ExitReason = null);

/// <summary>What the finished candles of one day show.</summary>
/// <param name="Last">The rules at the newest finished candle.</param>
/// <param name="NeedsReturn">True after a trade until a candle closes inside the opening range again; until then no second breakout counts.</param>
/// <param name="LastInTime">The rules at the newest candle at which an entry was still possible, so a gap in the candles stays known after that time; null before 09:45 New York.</param>
public sealed record OpeningRangeDay(IReadOnlyList<OpeningRangeTrade> Trades, IntradayBreakoutEvaluation Last, bool NeedsReturn, IntradayBreakoutEvaluation? LastInTime);

/// <summary>
/// Goes through one day's finished five-minute candles with the opening-range rules. The breakouts come from <see cref="OpeningRangeBreakoutEvaluator"/>,
/// the stop and target steps from <see cref="ContinuationProtectionPolicy"/>. A second breakout counts only after the first trade ended and a later candle
/// closed inside the opening range again, so the exits have to be followed too. It places no orders.
/// </summary>
public static class OpeningRangeDayReplay
{
    private static readonly TimeSpan Candle = TimeSpan.FromMinutes(5);
    private static readonly OpeningRangeBreakoutEvaluator Evaluator = new();

    /// <summary>Replays the day.</summary>
    /// <param name="candles">All regular-session candles of the previous and the current trading day, oldest first, without unfinished ones.</param>
    /// <param name="snapshots">The indicator values of the same candles; only the one that ends the opening range is read.</param>
    /// <param name="open">The open of the current day.</param>
    /// <param name="costPerShare">Buying and selling costs of one share, which the raised stop must cover.</param>
    public static OpeningRangeDay Replay(StrategyDefinition strategy, IReadOnlyList<OhlcvBar> candles, IReadOnlyList<IndicatorSnapshot> snapshots, IntradayBreakoutContext context,
        DateTimeOffset open, decimal costPerShare)
    {
        var rules = strategy.EntryRules.OpeningRangeBreakout ?? throw new InvalidOperationException("The strategy has no opening-range rules.");
        if (rules.PolicyId != OpeningRangeBreakoutRules.CompletedBreakoutPolicyId)
            throw new InvalidOperationException("Only the opening-range rules that enter at the next candle's open can be replayed.");
        var bars = candles.ToArray();
        var trades = new List<OpeningRangeTrade>();
        var last = new IntradayBreakoutEvaluation(null, "outside_opening_range_entry_window");
        IntradayBreakoutEvaluation? lastInTime = null;
        Position? position = null;
        DateTimeOffset? endedAt = null, returnedAt = null;
        for (var index = 0; index < bars.Length; index++)
        {
            var candle = bars[index];
            if (candle.Timestamp < open) continue;
            if (position is not null)
            {
                trades[^1] = position.Follow(candle);
                if (trades[^1].ExitAtUtc is { } exit) (position, endedAt, returnedAt) = (null, exit, null);
            }

            // The candle in which the trade ended does not count as the return, unless the trade had already ended at its open.
            if (position is null && endedAt is { } ended && candle.Timestamp >= ended && IsInside(trades[^1].Signal, candle.Close)) returnedAt = candle.Timestamp + Candle;
            var isAllowed = position is null && (trades.Count == 0 || trades.Count < rules.MaxFilledParentTradesPerSession && returnedAt is { } returned && candle.Timestamp >= returned);
            // The rules are read only where they can decide something, and at the newest candle for the display.
            if (!isAllowed && index < bars.Length - 1) continue;
            last = Evaluator.Evaluate(strategy, new ArraySegment<OhlcvBar>(bars, 0, index + 1), snapshots, context, candle.Timestamp + Candle);
            if (last.RejectionReason != "outside_opening_range_entry_window") lastInTime = last;
            if (!isAllowed || last.Signal is not { } signal) continue;
            trades.Add(new(signal));
            position = new(signal, strategy.ExitRules, candle.Ticker, costPerShare);
        }

        return new(trades, last, trades.Count > 0 && position is null && returnedAt is null, lastInTime);
    }

    private static bool IsInside(IntradayBreakoutSignal signal, decimal close) => close >= signal.OpeningRangeLow && close <= signal.OpeningRangeHigh;

    /// <summary>One running trade: entered at an open, watched candle by candle.</summary>
    private sealed class Position(IntradayBreakoutSignal signal, ExitRules exits, string symbol, decimal costPerShare)
    {
        private readonly bool isLong = signal.Direction == "long";
        private OpeningRangeTrade trade = new(signal);
        private ContinuationProtectionState? protection;
        // Lines changed at a candle's close are not yet in force for the very next opening price.
        private (decimal Stop, decimal Target)? linesAtOpen;

        /// <summary>Applies one finished candle: first its opening price, then stop before target, then the new lines from its close.</summary>
        public OpeningRangeTrade Follow(OhlcvBar candle)
        {
            // Without the candle to enter at there was no trade.
            if (candle.Timestamp >= signal.SessionDeadlineUtc && protection is null) return trade = trade with { ExitAtUtc = candle.Timestamp, ExitReason = "no candle to enter at" };
            if (candle.Timestamp >= signal.SessionDeadlineUtc) return Exit(candle.Timestamp, candle.Open, DescribeLastOpen(candle.Open));
            if (protection is null && Enter(candle) is { } refused) return refused;
            var (openStop, openTarget) = linesAtOpen ?? (protection!.StopPrice, protection.TargetPrice);
            linesAtOpen = null;
            if (IsBeyondStop(candle.Open, openStop)) return Exit(candle.Timestamp, candle.Open, "stop");
            if (IsBeyondTarget(candle.Open, openTarget)) return Exit(candle.Timestamp, candle.Open, "target");
            var end = candle.Timestamp + Candle;
            if (IsBeyondStop(isLong ? candle.Low : candle.High, protection!.StopPrice))
                return Exit(end, isLong ? Math.Min(candle.Open, protection.StopPrice) : Math.Max(candle.Open, protection.StopPrice), "stop");
            if (IsBeyondTarget(isLong ? candle.High : candle.Low, protection.TargetPrice)) return Exit(end, protection.TargetPrice, "target");
            var before = (protection.StopPrice, protection.TargetPrice);
            var update = ContinuationProtectionPolicy.Evaluate(protection, candle, end, isPositionOpen: true, end);
            protection = update.State;
            if (update.LevelsChanged) linesAtOpen = before;
            return trade;
        }

        // Buys or sells at the open. An open beyond the stop leaves no risk to measure, so the trade ends there at once.
        private OpeningRangeTrade? Enter(OhlcvBar candle)
        {
            trade = trade with { EntryPrice = candle.Open };
            if (IsBeyondStop(candle.Open, signal.InitialStopPrice)) return Exit(candle.Timestamp, candle.Open, "stop");
            protection = ContinuationProtectionPolicy.Create(symbol, isLong ? PlannedOrderSide.Long : PlannedOrderSide.Short, candle.Timestamp, candle.Open, signal.InitialStopPrice, costPerShare,
                signal.TickSize, exits.ContinuationProtection ?? throw new InvalidOperationException("The strategy has no rule for raising the stop."), exits.TargetRMultiple);
            return null;
        }

        // At the last open of the day the position is closed at any price; the word says whether a line had been passed.
        private string DescribeLastOpen(decimal open)
        {
            var (stop, target) = linesAtOpen ?? (protection!.StopPrice, protection.TargetPrice);
            return IsBeyondStop(open, stop) ? "stop" : IsBeyondTarget(open, target) ? "target" : "end of day";
        }

        private bool IsBeyondStop(decimal price, decimal stop) => isLong ? price <= stop : price >= stop;

        private bool IsBeyondTarget(decimal price, decimal target) => isLong ? price >= target : price <= target;

        private OpeningRangeTrade Exit(DateTimeOffset at, decimal price, string reason) => trade = trade with { ExitAtUtc = at, ExitPrice = price, ExitReason = reason };
    }
}
