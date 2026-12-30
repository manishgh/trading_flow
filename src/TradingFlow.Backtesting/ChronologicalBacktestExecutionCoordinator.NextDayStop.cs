using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Risk;

namespace TradingFlow.Backtesting;

// Positions that are entered by a stop order for one day (execution.next_day_stop_order). The entry order lives for its session only. Afterwards three exit
// orders are placed anew before each session from the averages of the evening before: the protective stop for everything that is open, a limit order for
// one half and a limit order for the rest. They are independent orders, so a filled half leaves the other two working.
internal sealed partial class ChronologicalBacktestExecutionCoordinator
{
    // The entry order of a plan. A next-day stop works during its one session: on a daily candle that is exactly one slice, so an order that is not reached, or
    // the part of it that the day's volume did not allow, ends with the slice.
    private SimulatedOrderCommand EntryCommand(ExecutionTracker tracker)
    {
        var candidate = tracker.Plan.Candidate;
        var isOneSlice = candidate.ExecutionReplay is not null || candidate.NextDayStop is not null;
        return new SimulatedOrderCommand(
            ExecutionCommandKind.Submit,
            tracker.EntryClientOrderId,
            candidate.Ticker,
            tracker.IsShort ? SimulatedOrderSide.Sell : SimulatedOrderSide.Buy,
            candidate.NextDayStop is null ? SimulatedOrderType.Market : SimulatedOrderType.Stop,
            tracker.Plan.RequestedQuantity,
            candidate.EntryTimestamp.ToUniversalTime(),
            _nextCommandSequence++,
            IsRiskReducing: false,
            isOneSlice ? SimulatedTimeInForce.ImmediateOrCancel : SimulatedTimeInForce.Day,
            StopPrice: candidate.NextDayStop is null ? null : candidate.EntryPrice,
            FixedFeeGroupId: $"entry-fee-{tracker.Identity}");
    }

    // Places or moves the exit orders of an open position before a session, and right after the entry on the day of the entry. A target lies beyond the entry, so its
    // price comes after it. The stop price of that day may have come before the entry; IsEntryDayStopPlaced decides whether it counts.
    private void AddNextDayStopExits(DateTimeOffset timestamp, ExecutionTracker tracker, NextDayStopPlan plan, ICollection<SimulatedOrderCommand> commands, OhlcvBar? entryDay = null)
    {
        var session = entryDay is not null ? tracker.Plan.Candidate.EntryTimestamp : timestamp;
        var open = tracker.EntryFilledQuantity - tracker.ExitFilledQuantity;
        var side = tracker.IsShort ? SimulatedOrderSide.Buy : SimulatedOrderSide.Sell;
        var evening = plan.Averages.TryGetValue(session.ToUniversalTime(), out var known) ? known
            : throw new InvalidDataException($"The averages before the session of {session:O} are missing for {tracker.Plan.Candidate.Ticker}.");
        if (entryDay is null || IsEntryDayStopPlaced(tracker, entryDay))
            UpsertProtectiveOrder(tracker, ProtectiveOrderKind.Stop, timestamp, side, SimulatedOrderType.Stop, open, stopPrice: MoveNextDayStop(tracker, plan.Rules, evening.Ema10), commands: commands);
        if (evening.Atr is not { } atr || plan.Rules.Targets(evening.Ema10, evening.Sma10, atr) is not { } targets) return;

        var half = plan.Rules.HalfAt is null ? 0 : Math.Min(open, Math.Max(0, (tracker.EntryFilledQuantity + 1) / 2 - tracker.HalfFilledQuantity));
        if (half > 0)
            UpsertProtectiveOrder(tracker, ProtectiveOrderKind.Half, timestamp, side, SimulatedOrderType.Limit, half, limitPrice: ToTick(targets.First), commands: commands);
        if (open > half)
            UpsertProtectiveOrder(tracker, ProtectiveOrderKind.Target, timestamp, side, SimulatedOrderType.Limit, open - half, limitPrice: ToTick(targets.Last), commands: commands);
    }

    // Whether a stop price on the day of the entry counts: always when it surely came after the entry (the day opened beyond the order or closed beyond the stop), otherwise
    // by the setting check_protective_stops_on_fill_day, because the daily candle does not tell which price came first.
    private static bool IsEntryDayStopPlaced(ExecutionTracker tracker, OhlcvBar day)
    {
        var candidate = tracker.Plan.Candidate;
        return tracker.Plan.Strategy.ExitRules.CheckProtectiveStopsOnFillDay ||
            (tracker.IsShort ? day.Open <= candidate.EntryPrice || day.Close >= candidate.StopLossPrice : day.Open >= candidate.EntryPrice || day.Close <= candidate.StopLossPrice);
    }

    // The stop for the coming session. Once a completed day of the holding has reached the gain that the rules name (in multiples of the planned risk), it follows
    // the evening's 10-day exponential average; it never moves back.
    private static decimal MoveNextDayStop(ExecutionTracker tracker, NextDayStopOrderRules rules, decimal? eveningEma10)
    {
        var candidate = tracker.Plan.Candidate;
        if (rules.TrailEma10AfterR is { } gain && eveningEma10 is { } average && tracker.HighestHigh >= candidate.EntryPrice + gain * candidate.StopDistance)
            tracker.ActiveProtectiveStopPrice = Math.Max(tracker.ActiveProtectiveStopPrice, ToTick(average));
        return tracker.ActiveProtectiveStopPrice;
    }

    // After a slice: remembers the highest price of each held day, ends the entry orders that were not reached (their simulator event already states the reason)
    // and cancels what still works for a closed position. The three exit orders are independent, so the simulator does not do that itself.
    private void CloseNextDayStopSlice(string symbol, IReadOnlyCollection<ExecutionTracker> trackers, ExecutionTimelineBar bar)
    {
        var submitted = trackers.Where(item => item.EntrySubmitted && item.Plan.Candidate.NextDayStop is not null).ToArray();
        foreach (var tracker in submitted.Where(item => !item.IsTerminal))
        {
            tracker.HighestHigh = Math.Max(tracker.HighestHigh, bar.Bar.High);
            tracker.IsTerminal = tracker.EntryFilledQuantity == 0;
        }
        CancelAtSliceEnd(symbol, bar, submitted, submitted.Where(item => item.IsTerminal).SelectMany(item => _state.WorkingOrders.Where(order => item.OwnsOrder(order.Key))).Select(order => order.Value).ToArray());
    }

    // The price from which the entry day is replayed for a stop that exists only since the entry: never better than the order's own price, because the opening
    // price came before a stop order was reached.
    private static decimal FillDayOpen(IReadOnlyCollection<ExecutionTracker> filled, decimal open)
    {
        foreach (var candidate in filled.Select(item => item.Plan.Candidate).Where(item => item.NextDayStop is not null))
            open = candidate.Direction == "short" ? Math.Min(open, candidate.EntryPrice) : Math.Max(open, candidate.EntryPrice);
        return open;
    }

    // Prices of orders are whole cents.
    private static decimal ToTick(decimal price) => Math.Round(price / NextDayStopOrderRules.Tick) * NextDayStopOrderRules.Tick;
}
