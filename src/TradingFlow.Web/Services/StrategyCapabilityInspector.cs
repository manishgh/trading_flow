using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Web.Services;

internal static class StrategyCapabilityInspector
{
    /// <summary>Detects declared news entry requirements, including a veto that needs proof that recent news is absent.</summary>
    public static bool UsesNews(StrategyDefinition strategy)
    {
        var entryRules = strategy.EntryRules;
        var longSideUsesNews =
            entryRules.RequirePositiveNews ||
            entryRules.MinNewsSentiment is not null ||
            entryRules.VetoNewsSentimentBelow is not null ||
            entryRules.VetoFreshNewsHours is not null ||
            entryRules.MinCatalystPriceMovePct is not null ||
            entryRules.MaxCatalystPriceMovePct is not null ||
            entryRules.CatalystReceiptDelayMinutes is not null ||
            entryRules.SetupType.Contains("catalyst", StringComparison.OrdinalIgnoreCase) ||
            entryRules.SetupType.Contains("news_", StringComparison.OrdinalIgnoreCase);
        var shortSideUsesNews =
            entryRules.EnableShort &&
            (entryRules.MaxShortNewsSentiment is not null ||
             entryRules.MinShortCatalystDropPct is not null ||
             entryRules.ShortSetupType.Contains("catalyst", StringComparison.OrdinalIgnoreCase) ||
             entryRules.ShortSetupType.Contains("news_", StringComparison.OrdinalIgnoreCase));

        return longSideUsesNews || shortSideUsesNews;
    }

    /// <summary>Whether an entry depends on news. The assumed delay of old news is no rule of its own: a strategy may use it only for its way out.</summary>
    public static bool EntryNeedsNews(StrategyDefinition strategy) =>
        UsesNews(strategy with { EntryRules = strategy.EntryRules with { CatalystReceiptDelayMinutes = null } });

    /// <summary>How many hours of news an entry of this strategy looks back, the whole interval of the fresh-news veto included.</summary>
    public static decimal RequiredNewsLookbackHours(StrategyDefinition strategy) =>
        Math.Max(strategy.EntryRules.MaxNewsAgeHours, strategy.EntryRules.VetoFreshNewsHours ?? 0m);
}
