using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;

namespace TradingFlow.Application.Jobs;

/// <summary>Turns a plan's requested per-day eligibility into the shared daily screen rules the backtest engine applies.</summary>
public static class BacktestEligibility
{
    /// <summary>
    /// Maps and checks the requested rules; null means the plan trades its fixed stock list every day. Daily entries fill at
    /// the session open, so rules may not compare that same open or rank by volume known only at 09:35 New York.
    /// </summary>
    public static DailyScreenRules? ToRules(BacktestEligibilityRules? requested)
    {
        if (requested is null) return null;
        try
        {
            var rules = new DailyScreenRules(requested.MinPrice, DailyScreenRules.ParsePriceBasis(requested.PriceBasis),
                requested.AverageSessions, requested.MinAverageVolume, requested.MinAverageDollarVolume, requested.AtrPeriod,
                requested.MinAtr, requested.MinHistorySessions, requested.MinAverageRangePct);
            rules.Validate();
            rules.RequireKnownBeforeEntry();
            if (requested.Ranking is not null)
                throw new ArgumentException(DailyRankingRules.KnownAfterDailyEntryMessage);
            return rules;
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException("Daily eligibility rules are invalid: " + exception.Message, exception);
        }
    }
}
