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
            entryRules.UsePreviousSessionCloseNewsWindow ||
            entryRules.VetoContradictoryGuidance ||
            !string.IsNullOrWhiteSpace(entryRules.AllowedCatalystCategories) ||
            entryRules.SetupType.Contains("catalyst", StringComparison.OrdinalIgnoreCase) ||
            entryRules.SetupType.Contains("news_", StringComparison.OrdinalIgnoreCase);
        var shortSideUsesNews =
            entryRules.EnableShort &&
            (entryRules.MaxShortNewsSentiment is not null ||
             entryRules.VetoShortNewsSentimentAtOrAbove is not null ||
             entryRules.MinShortCatalystDropPct is not null ||
             entryRules.ShortSetupType.Contains("catalyst", StringComparison.OrdinalIgnoreCase) ||
             entryRules.ShortSetupType.Contains("news_", StringComparison.OrdinalIgnoreCase));

        return longSideUsesNews || shortSideUsesNews;
    }

    /// <summary>Whether an entry depends on news. The assumed delay of old news is no rule of its own: a strategy may use it only for its way out.</summary>
    public static bool EntryNeedsNews(StrategyDefinition strategy) =>
        UsesNews(strategy with { EntryRules = strategy.EntryRules with { CatalystReceiptDelayMinutes = null } });

    /// <summary>
    /// Includes the entire fresh-news veto interval and, when previous-session-close news windowing is enabled,
    /// the shared 120h holiday/daily-bar lookback plus 24h intraday cutoff slack (144h) and receipt delay so
    /// wall-clock-anchored Desk evidence loading covers a Friday 13:00 early close + 3-day holiday evaluated Wednesday afternoon.
    /// </summary>
    public static decimal RequiredNewsLookbackHours(StrategyDefinition strategy)
    {
        var rules = strategy.EntryRules;
        var baseHours = Math.Max(rules.MaxNewsAgeHours, rules.VetoFreshNewsHours ?? 0m);
        if (!rules.UsePreviousSessionCloseNewsWindow)
        {
            return baseHours;
        }

        var delayHours = Math.Max(0, rules.CatalystReceiptDelayMinutes ?? 0) / 60m;
        var previousSessionHours =
            (decimal)(StrategySubscriptionPlan.PreviousSessionCloseLookbackHours +
                      StrategySubscriptionPlan.PreviousSessionCloseIntradayCutoffSlackHours) +
            delayHours;
        return Math.Max(baseHours, previousSessionHours);
    }
}
