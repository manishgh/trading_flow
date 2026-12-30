using TradingFlow.Domain.Earnings;
using TradingFlow.Engine.Indicators;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Engine.Earnings;

/// <summary>Finds the next known earnings date for one decision, the same way for paper trading, the desk's checks and the chart's marks.</summary>
public static class EarningsContextResolver
{
    /// <summary>
    /// Returns the distance to the next earnings date known at the decision, or null when the strategy has no earnings rule. Without a readable
    /// calendar the schedule counts as unavailable, and the strategy then refuses the entry. A failed read is thrown to the caller.
    /// </summary>
    /// <param name="isLive">True for a decision made now, which may use rows seen until now; false for a past day, which uses rows seen until its close.</param>
    public static StrategyEarningsContext? Resolve(StrategyDefinition strategy, string ticker, DateTimeOffset setupBarTimestamp, DateTimeOffset asOfUtc,
        IEarningsScheduleLookup? lookup, IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules, bool isLive)
    {
        if (!EarningsProximityCalculator.StrategyUsesEarningsRules(strategy)) return null;
        if (lookup is null) return new(null, null, null, ScheduleUnavailable: true);
        var (decisionDate, knownUntil) = EarningsProximityCalculator.ResolveEntryDecisionClock(strategy, setupBarTimestamp, asOfUtc, schedules, isLive);
        var lastDate = EarningsProximityCalculator.ResolveLookupEndDate(decisionDate, strategy.EntryRules.ExcludeDaysBeforeEarnings, strategy.ExitRules.ExitBeforeEarningsClose);
        if (!lookup.IsCompleteThrough(lastDate)) return new(null, null, null, ScheduleUnavailable: true);
        var events = lookup.GetKnownUpcomingEarnings(ticker, knownUntil, decisionDate, lastDate);
        var next = EarningsProximityCalculator.FindNearestKnownUpcoming(decisionDate, knownUntil, events, schedules);
        return new(next?.TradingSessionsAway, next?.ReportDateExchange, next?.ReleaseWindow, ScheduleUnavailable: false);
    }

    /// <summary>
    /// Reads the earnings dates of these stocks once, from a first day until as far after the last decision as the strategy's rules look. Without an earnings
    /// rule, or with a calendar that cannot be read at once, the given calendar comes back unread. A failed read is thrown to the caller.
    /// </summary>
    public static async Task<IEarningsScheduleLookup?> ReadDatesAsync(StrategyDefinition strategy, IReadOnlyCollection<string> tickers, DateOnly from, DateOnly lastDecision,
        IEarningsScheduleLookup? lookup, CancellationToken cancellationToken)
    {
        if (!EarningsProximityCalculator.StrategyUsesEarningsRules(strategy) || lookup is not IPollEarningsSchedulePrefetcher reader) return lookup;
        var last = EarningsProximityCalculator.ResolveLookupEndDate(lastDecision, strategy.EntryRules.ExcludeDaysBeforeEarnings, strategy.ExitRules.ExitBeforeEarningsClose);
        return await reader.PrefetchAsync(tickers, from, last, cancellationToken);
    }
}
