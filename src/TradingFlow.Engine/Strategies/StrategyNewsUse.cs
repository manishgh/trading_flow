using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Strategies;

/// <summary>Tells which strategies read news, so that runs load news only for them and never switch it off silently.</summary>
public static class StrategyNewsUse
{
    // Disabling the optional strict provider must never silently weaken a selected recipe's declared news conditions.
    public static bool HasStrictNewsRequirements(EntryRules rules) =>
        UsesMaxNewsAge(rules) ||
        rules.VetoFreshNewsHours is not null;

    /// <summary>
    /// True when <paramref name="strategy"/> requires strict news/catalyst evidence for either entry rules
    /// or adverse-news reversal exits. Prevents silently running news-dependent exits with <c>news.enabled: false</c>.
    /// </summary>
    public static bool HasStrictNewsRequirements(StrategyDefinition strategy) =>
        HasStrictNewsRequirements(strategy.EntryRules) ||
        strategy.ExitRules.ExitOnAdverseNewsReversal;

    /// <summary>
    /// True when <paramref name="rules"/> actively evaluates <see cref="EntryRules.MaxNewsAgeHours"/> (positive/sentiment/move catalyst filters, receipt delay, or catalyst-based setup/anchor rules), as opposed to
    /// leaving the field at its unused record default while only applying <see cref="EntryRules.VetoFreshNewsHours"/>.
    /// </summary>
    public static bool UsesMaxNewsAge(EntryRules rules) =>
        rules.RequirePositiveNews ||
        rules.MinNewsSentiment is not null ||
        rules.VetoNewsSentimentBelow is not null ||
        rules.MaxShortNewsSentiment is not null ||
        rules.MinCatalystPriceMovePct is not null ||
        rules.MaxCatalystPriceMovePct is not null ||
        rules.MinShortCatalystDropPct is not null ||
        rules.MaxCatalystConfirmationBars is not null ||
        rules.CatalystReceiptDelayMinutes is not null ||
        rules.SetupType.Equals("catalyst_drift", StringComparison.OrdinalIgnoreCase) ||
        rules.AnchoredVwapMode.Equals("catalyst", StringComparison.OrdinalIgnoreCase) ||
        rules.ShortAnchoredVwapMode.Equals("catalyst", StringComparison.OrdinalIgnoreCase) ||
        String.Equals(rules.AnchorType, "catalyst", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="strategy"/> reads strict catalysts, news sentiment/vetoes or catalyst setups.
    /// Pure price/volume strategies return <see langword="false"/> so backtests skip
    /// unnecessary live news and sentiment queries.
    /// </summary>
    public static bool StrategyUsesNews(StrategyDefinition strategy)
    {
        var rules = strategy.EntryRules;
        return HasStrictNewsRequirements(strategy) ||
               rules.SetupType.Contains("catalyst", StringComparison.OrdinalIgnoreCase) ||
               (rules.EnableShort && rules.ShortSetupType.Contains("catalyst", StringComparison.OrdinalIgnoreCase));
    }
}
