using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;

namespace TradingFlow.Domain.Strategies;

/// <summary>Identifies technical strategy artifacts that require a dated stock screen for historical entries.</summary>
public static class HistoricalStrategyScreen
{
    public const string MissingScreenMessage =
        "Technical backtests require a dated research screen or frozen daily eligibility rules. Choose one before starting from a stock list.";

    /// <summary>Uses catalog authorization when present and also checks raw YAML aliases and research permutations.</summary>
    public static bool RequiresHistoricalScreen(this StrategyDefinition strategy, StrategyArtifactIdentity? identity = null) =>
        (identity is not null && StrategyArtifactIdentity.IsTechnicalStrategyId(identity.StrategyId)) ||
        StrategyArtifactIdentity.IsTechnicalStrategyId(strategy.StrategyId);

    /// <summary>Checks that the filter uses prior sessions and any opening-volume rank is known before entry.</summary>
    public static void RequireDailyRules(DailyScreenRules daily, DailyRankingRules? ranking, bool intradayStrategy, string? replayPolicy)
    {
        daily.Validate();
        ranking?.Validate();
        var priorSessionFilter = (daily.PriceBasis == DailyScreenPriceBasis.PriorClose && daily.MinPrice > 0m) ||
            daily.MinAverageShareVolume is > 0m || daily.MinAverageDollarVolume is > 0m || daily.MinAtr is > 0m ||
            daily.MinAverageRangePercent is > 0m || daily.MaxAverageRangePercent is not null || daily.MinHistorySessions > 1 ||
            daily.RequirePriceAboveSma200 || daily.RequireStage2Template;
        if (!priorSessionFilter)
            throw new InvalidDataException("Technical research requires a filter on completed earlier sessions, such as a prior-close minimum or an average-volume requirement.");
        var intradayReplay = ExecutionReplayPolicy.IsIntradayCandle(replayPolicy);
        if (intradayStrategy)
        {
            if (!intradayReplay || ranking is null)
                throw new InvalidDataException("Intraday technical research requires a daily eligibility filter and ranking after the first five minutes have completed.");
            return;
        }
        if (intradayReplay || ranking is not null || daily.PriceBasis != DailyScreenPriceBasis.PriorClose)
            throw new InvalidDataException("Swing technical research requires prior-close eligibility known before the decision. Remove session-open prices and opening-volume ranking.");
    }
}
