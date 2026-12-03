using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>A consumer's clocks and history, independent of how other consumers share its source candles.</summary>
public sealed record StrategySubscription(StrategyDefinition Strategy, string Horizon, string DecisionTimeframe,
    string ExecutionTimeframe, string IndicatorKey, int RequiredIndicatorBars, int RequiredCompletedSessions,
    int RelativeVolumeLookbackSessions, int RelativeVolumeMinimumValidSamples,
    IReadOnlyList<string> NativeTimeframes)
{
    public IReadOnlyList<string> IndicatorTimeframes => new[] { DecisionTimeframe, ExecutionTimeframe }
        .Concat(Strategy.Confluence.Enabled ? new[] { Strategy.Confluence.Timeframe } : Array.Empty<string>())
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(TimeframeParser.Parse).ToArray();

    // A calculation on a secondary frame can share state with an identical primary-frame consumer.
    public string GetIndicatorKey(string timeframe) => IndicatorKey[..IndicatorKey.LastIndexOf(':')] + ":" + timeframe.Trim().ToLowerInvariant();

    // Bind the consumer's immutable calculation settings to this run's authoritative exchange calendar.
    public MarketEvidenceProfile CreateEvidenceProfile(IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules,
        MarketEvidenceOperationalRules? operationalRules = null) => new(MarketEvidenceProfile.ProductionVersion,
        RelativeVolumeLookbackSessions, RelativeVolumeMinimumValidSamples, Strategy.Session.ExchangeTimezone,
        schedules, operationalRules, allowStandardWeekdayFallback: false);
}

/// <summary>Declarative union of consumers: source bars share a clock, calculation states share only identical settings.</summary>
public sealed record StrategySubscriptionPlan(IReadOnlyList<StrategySubscription> Consumers,
    IReadOnlyList<string> NativeTimeframes)
{
    // Resolve each strategy without using a family name; execution mode decides when the resulting subscriptions are consumed.
    public static StrategySubscriptionPlan Create(IReadOnlyCollection<StrategyDefinition> strategies,
        int indicatorWarmupBars = 260, MarketEvidenceOperationalRules? operationalRules = null)
    {
        // A zero run-wide bar override is valid for an intraday profile with a completed-session lookback.
        if (indicatorWarmupBars < 0) throw new ArgumentOutOfRangeException(nameof(indicatorWarmupBars));
        var consumers = strategies.Select(strategy => Resolve(strategy, indicatorWarmupBars,
            operationalRules ?? MarketEvidenceOperationalRules.Production)).ToArray();
        return new(consumers, OrderedTimeframes(consumers.SelectMany(consumer => consumer.NativeTimeframes)));
    }

    // Keep all calculation-affecting settings in the key; calendars and candle provenance remain isolated by run data identity.
    private static StrategySubscription Resolve(StrategyDefinition strategy, int indicatorWarmupBars,
        MarketEvidenceOperationalRules operationalRules)
    {
        strategy.Dependencies?.Validate();
        (strategy.Research ?? strategy.CatalogResearch)?.Validate(strategy);
        operationalRules.Validate();
        var horizon = StrategyHorizonResolver.Resolve(strategy);
        var lookback = strategy.Dependencies?.RelativeVolumeLookbackSessions ?? MarketEvidenceProfile.DefaultLookbackSessions;
        var samples = strategy.Dependencies?.RelativeVolumeMinimumValidSamples ?? MarketEvidenceProfile.DefaultMinimumValidSamples;
        var timeframes = new List<string> { strategy.Timeframe, strategy.Execution.Timeframe };
        if (strategy.Confluence.Enabled) timeframes.Add(strategy.Confluence.Timeframe);
        if (strategy.EntryRules.OpeningRangeMinutes > 0) timeframes.Add("5m");
        if (strategy.EntryRules.RequirePriceAboveEma5_65m) timeframes.Add("65m");
        if (strategy.EntryRules.OpeningRangeBreakout is { ExitAtSessionClose: true } || strategy.EntryRules.RequirePriceAboveSma50Daily || strategy.EntryRules.RequirePriceAboveSma200Daily ||
            strategy.Regime is { IsActive: true }) timeframes.Add("1d");
        var native = OrderedTimeframes(timeframes);
        var bars = DecisionWarmupBars(strategy, indicatorWarmupBars);
        var settings = JsonSerializer.Serialize(new
        {
            StandardLibrary = "Skender.Stock.Indicators", StandardLibraryVersion = "2.7.1",
            DerivedIndicatorProfileVersion = "1.0.0",
            strategy.Session.ExchangeTimezone, strategy.Session.IsContinuousMarket, strategy.Session.UseExtendedHours,
            RelativeVolumeProfileVersion = MarketEvidenceProfile.ProductionVersion,
            RelativeVolumeLookbackSessions = lookback, RelativeVolumeMinimumValidSamples = samples,
            OperationalRules = operationalRules
        });
        var key = "indicators:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings))).ToLowerInvariant() + ":" + strategy.Timeframe.Trim().ToLowerInvariant();
        return new(strategy, horizon, strategy.Timeframe, strategy.Execution.Timeframe, key, bars,
            StrategyWarmupRequirements.MinimumSessions(strategy), lookback, samples, native);
    }

    // A declared bar count belongs to this consumer; the saved run provides the historical default.
    public static int DecisionWarmupBars(StrategyDefinition strategy, int runDefault)
    {
        // Preserve the explicit bar gate on existing frozen runs; each evaluator still checks its required indicator values.
        if (strategy.Research is null && strategy.Dependencies is null)
            return Math.Max(runDefault, strategy.EntryRules.TechnicalFactor?.RequiredCompletedBars ?? 0);
        var requested = strategy.Dependencies?.IndicatorWarmupBars ??
            (StrategyHorizonResolver.Resolve(strategy) == "swing" ? strategy.Research?.WarmupSessions : null) ?? runDefault;
        return Math.Max(StrategyWarmupRequirements.IndicatorSessions(strategy), requested);
    }

    // Sort the union once and reject nonpositive clocks before a provider sees the request.
    private static IReadOnlyList<string> OrderedTimeframes(IEnumerable<string> timeframes) => timeframes
        .Select(timeframe => timeframe.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal)
        .OrderBy(timeframe => TimeframeParser.Parse(timeframe) > TimeSpan.Zero ? TimeframeParser.Parse(timeframe)
            : throw new InvalidDataException($"Strategy timeframe '{timeframe}' must be positive."))
        .ThenBy(timeframe => timeframe, StringComparer.Ordinal).ToArray();
}
