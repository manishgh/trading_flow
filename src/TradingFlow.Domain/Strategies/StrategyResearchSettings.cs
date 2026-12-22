namespace TradingFlow.Domain.Strategies;

/// <summary>Explicit strategy horizon and completed exchange-session history; legacy metadata is bound to an exact content identity.</summary>
public sealed record StrategyResearchSettings(string Horizon, int WarmupSessions, string? LegacyContentSha256 = null)
{
    // Reject ambiguous labels and unsupported history lengths before selecting or preparing a strategy.
    public void Validate(StrategyDefinition strategy)
    {
        if (Horizon is not ("swing" or "intraday"))
            throw new InvalidDataException("Strategy research.horizon must explicitly be swing or intraday.");
        if (WarmupSessions is < 1 or > 5000)
            throw new InvalidDataException("Strategy research.warmup_sessions must be between 1 and 5000 completed sessions.");
        strategy.Dependencies?.Validate();
        if (Horizon == "intraday" && strategy.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An intraday strategy needs a sub-daily decision timeframe.");
        var minimum = StrategyWarmupRequirements.MinimumSessions(strategy);
        if (WarmupSessions < minimum)
            throw new InvalidDataException($"Strategy warmup {WarmupSessions} sessions is below its indicator/regime requirement of {minimum} completed sessions.");
    }
}

/// <summary>Minimum completed observations required by shared strategy rules, independent of adapter or execution mode.</summary>
public static class StrategyWarmupRequirements
{
    // Preserve established recursive seeds for historical identities; new canonical declarations can choose a supported shorter seed.
    public static int MinimumSessions(StrategyDefinition strategy)
    {
        if (StrategyHorizonResolver.Resolve(strategy) == "day")
        {
            var sessions = strategy.Dependencies?.RelativeVolumeLookbackSessions ?? 20;
            // Daily ATR over N true ranges requires N + 1 completed daily closes.
            if (strategy.EntryRules.OpeningRangeBreakout is { } orb)
                sessions = Math.Max(sessions, Math.Max(orb.VolumeLookbackSessions ?? 20, checked((orb.AtrSessions ?? 14) + 1)));
            if (strategy.EntryRules.RequirePriceAboveSma200Daily) sessions = Math.Max(sessions, 200);
            if (strategy.EntryRules.RequirePriceAboveSma50Daily) sessions = Math.Max(sessions, 50);
            if (strategy.Regime is { IsActive: true } dailyRegime) sessions = Math.Max(sessions, checked(dailyRegime.RequiredCloses + 1));
            return sessions;
        }
        var minimum = Math.Max(IndicatorSessions(strategy), strategy.Dependencies?.RelativeVolumeLookbackSessions ?? 20);
        if (strategy.Dependencies?.IndicatorWarmupBars is { } bars) minimum = Math.Max(minimum, bars);
        if (strategy.Regime is { IsActive: true } regime) minimum = Math.Max(minimum, checked(regime.RequiredCloses + 1));
        if (strategy.Research is null) minimum = Math.Max(minimum, 260);
        return minimum;
    }

    // Shared daily dependency window, including the history behind the earliest ranked Bollinger width and prior-close trend observations.
    public static int IndicatorSessions(StrategyDefinition strategy)
    {
        var rules = strategy.EntryRules;
        return new[]
        {
            rules.RequirePriceAboveSma200 || rules.RequirePriceAboveSma200Daily || rules.RequirePriceBelowSma200ForShort || rules.Sma200RisingLookbackBars > 0
                ? checked(200 + Math.Max(0, rules.Sma200RisingLookbackBars)) : 0,
            rules.RequirePriceAboveSma50 || rules.RequirePullbackLowAboveSma50 || rules.RequireSma20AboveSma50 ||
                rules.Sma50RisingLookbackBars > 0 || rules.RequirePriceBelowSma50ForShort || rules.Sma50FallingLookbackBars > 0 ||
                strategy.ExitRules.ExitOnCloseBelowSma50
                ? checked(50 + Math.Max(Math.Max(rules.Sma50RisingLookbackBars, rules.Sma50FallingLookbackBars), Math.Max(0, rules.PullbackLookbackBars))) : 0,
            // The 50-day floor exit also reads the mean volume of the 50 sessions before the current one.
            strategy.ExitRules.ExitOnCloseBelowSma50 ? 51 : 0,
            rules.RequirePriceAboveEma50 || rules.RequireEma20AboveEma50 || rules.TrendFilter.Contains("50", StringComparison.OrdinalIgnoreCase) ? 50 : 0,
            rules.MacdFilter != "none" || rules.RequireMacdHistogramPositive || rules.EnableShort && rules.RequireMacdBearishForShort ? 35 : 0,
            rules.PullbackLookbackBars > 0 ? checked(21 + rules.PullbackLookbackBars) : 0,
            rules.BollingerSqueezeLookbackBars > 0 ? checked(rules.BollingerSqueezeLookbackBars + 20) : 0,
            rules.EnableLowerBollingerStretch ? checked(20 + Math.Max(0, rules.ReversionStretchLookbackBars)) : 0,
            rules.OpeningRangeMinutes > 0 ? 21 : 0,
            rules.VcpContraction is { } vcp ? checked(Math.Max(vcp.BaseLookbackBars, 50) + 1) : 0,
            rules.OneilBase is { } oneil ? oneil.RequiredHistoryBars : 0,
            strategy.Confluence.Enabled ? strategy.Confluence.EmaPeriod : 0,
            rules.TechnicalFactor?.RequiredCompletedBars ?? 0,
            rules.RequireLogPriceRising ? rules.LogPriceLookbackBars : 0,
            rules.RequireLogVolumeRising ? rules.LogVolumeLookbackBars : 0,
            rules.RequireVolumeSmaRising ? checked(rules.VolumeSmaPeriod + rules.VolumeSmaRisingLookbackBars) : 0,
            rules.RequireAdxRising || rules.MinAdx is not null ? checked(28 + Math.Max(0, rules.AdxRisingLookbackBars)) : 0,
            rules.RequirePriceAboveAnchoredVwap || rules.RequirePriceBelowAnchoredVwapForShort ? rules.AnchoredVwapLookbackBars : 0,
            rules.RequirePriceBelowShortAnchoredVwap ? rules.ShortAnchoredVwapLookbackBars : 0,
            rules.RecentHighLookbackBars, rules.RecentLowLookbackBars,
            20
        }.Max();
    }
}
