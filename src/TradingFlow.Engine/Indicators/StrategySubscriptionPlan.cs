using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>Declarative bitmask of technical and relative-volume indicators required by a strategy.</summary>
[Flags]
public enum IndicatorFeatureFlags : ulong
{
    None = 0,
    Sma5 = 1UL << 0, Sma10 = 1UL << 1, Sma20 = 1UL << 2, Sma50 = 1UL << 3, Sma150 = 1UL << 4, Sma200 = 1UL << 5,
    Ema5 = 1UL << 6, Ema10 = 1UL << 7, Ema20 = 1UL << 8, Ema21 = 1UL << 9, Ema50 = 1UL << 10, Ema200 = 1UL << 11,
    Rsi14 = 1UL << 12, Rsi2 = 1UL << 13,
    Atr14 = 1UL << 14, Mtr14 = 1UL << 15, MaxTr14 = 1UL << 16, Adx14 = 1UL << 17,
    Obv = 1UL << 18, Macd = 1UL << 19, Bollinger20 = 1UL << 20, Vwap = 1UL << 21,
    DailyRvol = 1UL << 22, FiveMinuteRvol = 1UL << 23,
    All = (1UL << 24) - 1
}

/// <summary>Declarative feature mask, bounded lookback bar depth (null when full history is required), catalyst window, and 5m snapshot requirement.</summary>
public sealed record IndicatorFeatureSet(
    IndicatorFeatureFlags Flags,
    int? RequiredLookbackBars,
    TimeSpan MaxCatalystLookback,
    bool RequiresFiveMinuteSnapshots);

/// <summary>A consumer's clocks and history, independent of how other consumers share its source candles.</summary>
public sealed record StrategySubscription(StrategyDefinition Strategy, string Horizon, string DecisionTimeframe,
    string ExecutionTimeframe, string IndicatorKey, int RequiredIndicatorBars, int RequiredCompletedSessions,
    int RelativeVolumeLookbackSessions, int RelativeVolumeMinimumValidSamples,
    IReadOnlyList<string> NativeTimeframes, IndicatorFeatureSet Features)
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
    private const string DefaultDerivedIndicatorProfileVersion = "1.0.0";

    /// <summary>
    /// Shared catalyst lookback hours for <c>use_previous_session_close_news_window</c>: 96h covering a 3-day holiday
    /// weekend plus 24h daily-bar alignment slack (= 120h). Wall-clock-anchored Desk callers add
    /// <see cref="PreviousSessionCloseIntradayCutoffSlackHours"/> on top.
    /// </summary>
    public const double PreviousSessionCloseLookbackHours = 120d;

    /// <summary>
    /// Additional 24h intraday cutoff slack for wall-clock-anchored callers (e.g., Desk evidence loading evaluating
    /// Wednesday afternoon after a Friday 13:00 early close and 3-day holiday weekend).
    /// </summary>
    public const double PreviousSessionCloseIntradayCutoffSlackHours = 24d;

    // Resolve each strategy without using a family name; execution mode decides when the resulting subscriptions are consumed.
    public static StrategySubscriptionPlan Create(IReadOnlyCollection<StrategyDefinition> strategies,
        int indicatorWarmupBars = 260, MarketEvidenceOperationalRules? operationalRules = null,
        string? derivedIndicatorProfileVersion = null)
    {
        // A zero run-wide bar override is valid for an intraday profile with a completed-session lookback.
        if (indicatorWarmupBars < 0) throw new ArgumentOutOfRangeException(nameof(indicatorWarmupBars));
        var rules = operationalRules ?? MarketEvidenceOperationalRules.Production;
        var profileVersion = String.IsNullOrWhiteSpace(derivedIndicatorProfileVersion)
            ? DefaultDerivedIndicatorProfileVersion
            : derivedIndicatorProfileVersion.Trim();
        var consumers = strategies.Select(strategy => Resolve(strategy, indicatorWarmupBars, rules, profileVersion)).ToArray();
        return new(consumers, OrderedTimeframes(consumers.SelectMany(consumer => consumer.NativeTimeframes)));
    }

    // Resolve admitted runtime strategies using each strategy's own admission profile indicator version so distinct derived indicator profiles never collide.
    public static StrategySubscriptionPlan Create(IReadOnlyCollection<AuthorizedRuntimeStrategy> strategies,
        int indicatorWarmupBars = 260, MarketEvidenceOperationalRules? operationalRules = null)
    {
        if (indicatorWarmupBars < 0) throw new ArgumentOutOfRangeException(nameof(indicatorWarmupBars));
        var rules = operationalRules ?? MarketEvidenceOperationalRules.Production;
        var consumers = strategies.Select(runtime => Resolve(runtime.Definition, indicatorWarmupBars, rules,
            runtime.AdmissionProfile.Indicators.DerivedIndicatorProfileVersion)).ToArray();
        return new(consumers, OrderedTimeframes(consumers.SelectMany(consumer => consumer.NativeTimeframes)));
    }

    // Compute the bitwise union of indicator features across a group of subscriptions sharing one calculation stream.
    public static IndicatorFeatureFlags CombineFlags(IEnumerable<StrategySubscription> subscriptions)
    {
        var combined = IndicatorFeatureFlags.None;
        foreach (var subscription in subscriptions)
        {
            combined |= subscription.Features.Flags;
        }
        return combined;
    }

    // Declaratively resolve indicator flags, bounded lookback depth, catalyst window, and 5m snapshot dependency from strategy rules without family-name branching.
    public static IndicatorFeatureSet ResolveFeatureSet(StrategyDefinition strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        var rules = strategy.EntryRules;
        var exit = strategy.ExitRules;

        if (rules.OpeningRangeBreakout is { } orb)
        {
            var lookbackSessions = Math.Max(orb.VolumeLookbackSessions ?? 20, checked((orb.AtrSessions ?? 14) + 1));
            var orbLookbackBars = Math.Max(3, checked((lookbackSessions + 1) * 78));
            if (orb.IsPublishedRecipe)
            {
                return new IndicatorFeatureSet(
                    IndicatorFeatureFlags.None,
                    orbLookbackBars,
                    TimeSpan.Zero,
                    RequiresFiveMinuteSnapshots: false);
            }

            return new IndicatorFeatureSet(
                IndicatorFeatureFlags.FiveMinuteRvol,
                orbLookbackBars,
                TimeSpan.Zero,
                RequiresFiveMinuteSnapshots: true);
        }

        var horizon = StrategyHorizonResolver.Resolve(strategy);
        var usesShort = AllowsShortEntries(strategy);
        // Parity Guard 1: SignalGenerator unconditionally requires Atr != null, and EMA21 1.1.0 pullback/rejection zones still use Wilder ATR(14).
        var flags = IndicatorFeatureFlags.Atr14;

        // Parity Guard 2: DynamicSlippageModel reads daily snapshot RelativeVolume on swing strategies even without an RVOL entry gate.
        if (horizon == "swing" || TimeframeParser.IsDailyOrHigher(strategy.Timeframe))
        {
            flags |= IndicatorFeatureFlags.DailyRvol;
        }

        if (!TimeframeParser.IsDailyOrHigher(strategy.Timeframe) && UsesRelativeVolumeRule(strategy))
        {
            // CandleCloseIndicators gates non-daily RVOL accumulators via FiveMinuteRvol for all intraday timeframes (5m, 15m, 1h, 65m).
            flags |= IndicatorFeatureFlags.FiveMinuteRvol;
        }

        if (strategy.Execution.Confirmation?.Enabled == true && !TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe))
        {
            flags |= IndicatorFeatureFlags.FiveMinuteRvol;
        }

        flags |= ResolveEntryIndicatorFlags(rules, usesShort);
        flags |= ResolveExitIndicatorFlags(exit);
        flags |= ResolveConfluenceIndicatorFlags(strategy.Confluence);
        flags |= ResolveExecutionConfirmationFlags(strategy.Execution.Confirmation);

        var requiresFiveMinuteSnapshots =
            strategy.Timeframe.Equals("5m", StringComparison.OrdinalIgnoreCase) ||
            strategy.Execution.Timeframe.Equals("5m", StringComparison.OrdinalIgnoreCase) ||
            (strategy.Confluence.Enabled && strategy.Confluence.Timeframe.Equals("5m", StringComparison.OrdinalIgnoreCase));

        return new IndicatorFeatureSet(
            flags,
            ResolveRequiredLookbackBars(strategy),
            ResolveMaxCatalystLookback(strategy),
            requiresFiveMinuteSnapshots);
    }

    // Declaratively resolves the indicator flags required on a specific timeframe so secondary confluence or
    // execution-confirmation timeframes do not pollute primary-timeframe projection cache keys.
    public static IndicatorFeatureFlags ResolveFeatureFlagsForTimeframe(StrategyDefinition strategy, string timeframe)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (string.IsNullOrWhiteSpace(timeframe)) throw new ArgumentException("Timeframe is required.", nameof(timeframe));

        var normalized = timeframe.Trim();
        var isDailyOrHigher = TimeframeParser.IsDailyOrHigher(normalized);
        var rules = strategy.EntryRules;
        var exit = strategy.ExitRules;

        if (rules.OpeningRangeBreakout is { } orb)
        {
            return !orb.IsPublishedRecipe && !isDailyOrHigher
                ? IndicatorFeatureFlags.FiveMinuteRvol
                : IndicatorFeatureFlags.None;
        }

        var horizon = StrategyHorizonResolver.Resolve(strategy);
        var usesShort = AllowsShortEntries(strategy);
        var isDecision = normalized.Equals(strategy.Timeframe.Trim(), StringComparison.OrdinalIgnoreCase);
        var isExecution = normalized.Equals(strategy.Execution.Timeframe.Trim(), StringComparison.OrdinalIgnoreCase);
        var isConfluence = strategy.Confluence.Enabled &&
            normalized.Equals(strategy.Confluence.Timeframe.Trim(), StringComparison.OrdinalIgnoreCase);

        var flags = IndicatorFeatureFlags.None;

        if (isDecision)
        {
            // Parity Guard 1: SignalGenerator unconditionally requires Atr != null, and EMA21 pullback/rejection zones use Wilder ATR(14).
            flags |= IndicatorFeatureFlags.Atr14;
            // Parity Guard 2: DynamicSlippageModel reads daily snapshot RelativeVolume on swing strategies even without an RVOL entry gate.
            if (isDailyOrHigher && (horizon == "swing" || TimeframeParser.IsDailyOrHigher(strategy.Timeframe)))
            {
                flags |= IndicatorFeatureFlags.DailyRvol;
            }
            else if (!isDailyOrHigher && UsesRelativeVolumeRule(strategy))
            {
                // CandleCloseIndicators gates non-daily RVOL accumulators via FiveMinuteRvol for all intraday timeframes (5m, 15m, 1h, 65m).
                flags |= IndicatorFeatureFlags.FiveMinuteRvol;
            }

            flags |= ResolveEntryIndicatorFlags(rules, usesShort);
            // SignalGenerator also reads exit volatility/VWAP indicators (e.g. Mtr14, VWAP initial stop) on the decision snapshot.
            flags |= ResolveExitIndicatorFlags(exit);
        }

        if (isExecution)
        {
            flags |= IndicatorFeatureFlags.Atr14;
            if (isDailyOrHigher && (horizon == "swing" || TimeframeParser.IsDailyOrHigher(strategy.Timeframe)))
            {
                flags |= IndicatorFeatureFlags.DailyRvol;
            }
            else if (!isDailyOrHigher && (strategy.Execution.Confirmation?.Enabled == true || UsesRelativeVolumeRule(strategy)))
            {
                flags |= IndicatorFeatureFlags.FiveMinuteRvol;
            }

            flags |= ResolveExitIndicatorFlags(exit);
            flags |= ResolveExecutionConfirmationFlags(strategy.Execution.Confirmation);
        }

        if (isConfluence)
        {
            flags |= ResolveConfluenceIndicatorFlags(strategy.Confluence);
        }

        if (isDailyOrHigher)
        {
            if (rules.RequirePriceAboveSma50Daily) flags |= IndicatorFeatureFlags.Sma50;
            if (rules.RequirePriceAboveSma200Daily) flags |= IndicatorFeatureFlags.Sma200;
        }
        if (normalized.Equals("65m", StringComparison.OrdinalIgnoreCase) && rules.RequirePriceAboveEma5_65m)
        {
            flags |= IndicatorFeatureFlags.Ema5;
        }

        return flags;
    }

    // Keep all calculation-affecting settings in the key; calendars and candle provenance remain isolated by run data identity.
    private static StrategySubscription Resolve(StrategyDefinition strategy, int indicatorWarmupBars,
        MarketEvidenceOperationalRules operationalRules, string derivedIndicatorProfileVersion)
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
        var features = ResolveFeatureSet(strategy);
        var settings = JsonSerializer.Serialize(new
        {
            StandardLibrary = "Skender.Stock.Indicators", StandardLibraryVersion = "2.7.1",
            DerivedIndicatorProfileVersion = derivedIndicatorProfileVersion,
            strategy.Session.ExchangeTimezone, strategy.Session.IsContinuousMarket, strategy.Session.UseExtendedHours,
            RelativeVolumeProfileVersion = MarketEvidenceProfile.ProductionVersion,
            RelativeVolumeLookbackSessions = lookback, RelativeVolumeMinimumValidSamples = samples,
            OperationalRules = operationalRules
        });
        var key = "indicators:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings))).ToLowerInvariant() + ":" + strategy.Timeframe.Trim().ToLowerInvariant();
        return new(strategy, horizon, strategy.Timeframe, strategy.Execution.Timeframe, key, bars,
            StrategyWarmupRequirements.MinimumSessions(strategy), lookback, samples, native, features);
    }

    // Determine whether short entry rules are active for a strategy definition.
    private static bool AllowsShortEntries(StrategyDefinition strategy) =>
        strategy.EntryRules.EnableShort &&
        (strategy.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ||
         strategy.Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
         strategy.Direction.Equals("both", StringComparison.OrdinalIgnoreCase));

    // Determine whether a non-swing strategy explicitly reads relative volume in entry, ranking, or execution confirmation rules.
    private static bool UsesRelativeVolumeRule(StrategyDefinition strategy) =>
        strategy.EntryRules.MinVolumeSpike > 0m ||
        strategy.EntryRules.RejectWeakCloseOnHighRelativeVolume ||
        strategy.EntryRules.MaxPullbackRelativeVolume is not null ||
        strategy.EntryRules.PortfolioRankMode.Trim().Equals(
            TradingFlow.Engine.Strategies.PortfolioCandidateRanker.RelativeVolumeDescending,
            StringComparison.OrdinalIgnoreCase) ||
        strategy.Execution.Confirmation?.Enabled == true;

    // Collect every indicator flag consumed by entry setup, filter, and stretch rules.
    private static IndicatorFeatureFlags ResolveEntryIndicatorFlags(EntryRules rules, bool usesShort)
    {
        var flags = IndicatorFeatureFlags.None;

        flags |= ResolveSmaPeriodFlag(rules.CloseAboveSmaPeriod);
        flags |= ResolveSmaPeriodFlag(rules.CloseBelowSmaPeriod);

        if (rules.RequirePriceAboveSma10 || rules.RequireSma10AboveSma20 ||
            rules.TrendFilter.Equals("sma10_above_sma20", StringComparison.OrdinalIgnoreCase) ||
            rules.TrendFilter.Equals("sma_stack_10_20_50", StringComparison.OrdinalIgnoreCase))
        {
            flags |= IndicatorFeatureFlags.Sma10;
        }
        if (rules.RequirePriceAboveSma20 || rules.RequireSma10AboveSma20 || rules.RequireSma20AboveSma50 ||
            rules.TrendFilter.Equals("sma10_above_sma20", StringComparison.OrdinalIgnoreCase) ||
            rules.TrendFilter.Equals("sma_stack_10_20_50", StringComparison.OrdinalIgnoreCase) ||
            rules.TechnicalFactor?.Metric == TechnicalFactorRules.AtrDistance)
        {
            flags |= IndicatorFeatureFlags.Sma20;
        }
        if (rules.RequirePriceAboveSma50 || rules.RequirePriceAboveSma50Daily || rules.RequireSma20AboveSma50 ||
            rules.RequireSma50AboveSma150 || rules.Sma50RisingLookbackBars > 0 ||
            rules.RequirePullbackLowAboveSma50 ||
            rules.TrendFilter.Equals("sma_stack_10_20_50", StringComparison.OrdinalIgnoreCase) ||
            (usesShort && (rules.RequirePriceBelowSma50ForShort || rules.Sma50FallingLookbackBars > 0 || rules.RequireBounceHighBelowSma50)))
        {
            flags |= IndicatorFeatureFlags.Sma50;
        }
        if (rules.RequirePriceAboveSma150 || rules.RequireSma50AboveSma150 || rules.RequireSma150AboveSma200) flags |= IndicatorFeatureFlags.Sma150;
        if (rules.RequirePriceAboveSma200 || rules.RequirePriceAboveSma200Daily || rules.RequireSma150AboveSma200 ||
            rules.Sma200RisingLookbackBars > 0 ||
            rules.SetupType.Equals("rsi2_oversold", StringComparison.OrdinalIgnoreCase) ||
            (usesShort && rules.RequirePriceBelowSma200ForShort))
        {
            flags |= IndicatorFeatureFlags.Sma200;
        }

        if (rules.RequirePriceAboveEma5_65m) flags |= IndicatorFeatureFlags.Ema5;
        if (rules.RequirePriceAboveEma10 || rules.RequireEma10AboveEma20) flags |= IndicatorFeatureFlags.Ema10;
        if (rules.RequirePriceAboveEma20 || rules.RequireEma20AboveEma50 || rules.RequireEma10AboveEma20 ||
            rules.TrendFilter.Contains("ema20", StringComparison.OrdinalIgnoreCase))
        {
            flags |= IndicatorFeatureFlags.Ema20;
        }
        if (rules.SetupType.Equals("ema21_pullback_reclaim", StringComparison.OrdinalIgnoreCase) ||
            (usesShort && (rules.ShortSetupType.Equals("ema21_rejection_breakdown", StringComparison.OrdinalIgnoreCase) ||
                rules.ShortSetupType.Equals("parabolic_shooting_star_breakdown", StringComparison.OrdinalIgnoreCase))) ||
            rules.PullbackLookbackBars > 0 || rules.MaxEma21PullbackAtr is not null || rules.MinParabolicAtrAboveEma21 is not null)
        {
            flags |= IndicatorFeatureFlags.Ema21;
        }
        if (rules.RequirePriceAboveEma50 || rules.RequireEma20AboveEma50 ||
            (rules.TrendFilter.Contains("50", StringComparison.OrdinalIgnoreCase) &&
             !rules.TrendFilter.Contains("sma", StringComparison.OrdinalIgnoreCase)))
        {
            flags |= IndicatorFeatureFlags.Ema50;
        }
        if (rules.TrendFilter.Contains("200", StringComparison.OrdinalIgnoreCase) &&
            !rules.TrendFilter.Contains("sma", StringComparison.OrdinalIgnoreCase))
        {
            flags |= IndicatorFeatureFlags.Ema200;
        }

        var rankMode = rules.PortfolioRankMode.Trim();
        if (rules.MinEntryRsi > 0m || rules.MaxEntryRsi < 100m ||
            rankMode.Equals(TradingFlow.Engine.Strategies.PortfolioCandidateRanker.Rsi14Descending, StringComparison.OrdinalIgnoreCase) ||
            rankMode.Equals(TradingFlow.Engine.Strategies.PortfolioCandidateRanker.Rsi14Ascending, StringComparison.OrdinalIgnoreCase) ||
            (usesShort && (rules.MinShortEntryRsi is not null || rules.MaxShortEntryRsi is not null)))
        {
            flags |= IndicatorFeatureFlags.Rsi14;
        }
        if (rules.MaxReversionRsi2 is not null ||
            rules.SetupType.Equals("rsi2_oversold", StringComparison.OrdinalIgnoreCase) ||
            rankMode.Equals(TradingFlow.Engine.Strategies.PortfolioCandidateRanker.Rsi2Ascending, StringComparison.OrdinalIgnoreCase) ||
            rankMode.Equals(TradingFlow.Engine.Strategies.PortfolioCandidateRanker.Rsi2Descending, StringComparison.OrdinalIgnoreCase) ||
            (usesShort && (rules.MinShortReversionRsi2 is not null ||
                rules.ShortSetupType.Equals("rsi2_overbought", StringComparison.OrdinalIgnoreCase))))
        {
            flags |= IndicatorFeatureFlags.Rsi2;
        }

        if (rules.MinAdx is not null || rules.RequireAdxRising) flags |= IndicatorFeatureFlags.Adx14;
        if (rules.RequireObvRising || rules.MinObvChange is not null) flags |= IndicatorFeatureFlags.Obv;
        if (rules.RequireMacdHistogramPositive || (usesShort && rules.RequireMacdBearishForShort) ||
            !rules.MacdFilter.Equals("none", StringComparison.OrdinalIgnoreCase) || rules.MaxMacdHistogram is not null)
        {
            flags |= IndicatorFeatureFlags.Macd;
        }
        if (rules.RequirePriceAboveBollingerMiddle || rules.EnableLowerBollingerStretch ||
            rules.BollingerSqueezeLookbackBars > 0 || rules.MaxBollingerWidthPercentile is not null ||
            rules.TechnicalFactor?.Metric == TechnicalFactorRules.Squeeze ||
            rules.SetupType.Equals("bollinger_squeeze_breakout", StringComparison.OrdinalIgnoreCase) ||
            (usesShort && rules.ShortSetupType.Equals("bollinger_squeeze_breakdown", StringComparison.OrdinalIgnoreCase)))
        {
            flags |= IndicatorFeatureFlags.Bollinger20;
        }
        if (rules.RequirePriceAboveVwap || (usesShort && rules.RequirePriceBelowVwapForShort) ||
            rules.TrendFilter.Equals("vwap", StringComparison.OrdinalIgnoreCase) || rules.MaxVwapExtensionAtr is not null)
        {
            flags |= IndicatorFeatureFlags.Vwap;
        }

        return flags;
    }

    // Collect every indicator flag consumed by stop, target, trailing, and technical exit rules.
    private static IndicatorFeatureFlags ResolveExitIndicatorFlags(ExitRules exit)
    {
        var flags = IndicatorFeatureFlags.None;
        if (exit.UsesMtr14) flags |= IndicatorFeatureFlags.Mtr14;
        if (exit.InitialStopMode.Contains("maxtr", StringComparison.OrdinalIgnoreCase)) flags |= IndicatorFeatureFlags.MaxTr14;
        if (exit.ExitOnCloseAboveSma5 || exit.ExitOnCloseBelowSma5) flags |= IndicatorFeatureFlags.Sma5;
        if (exit.ExitOnSma10NearSma20 || exit.ExitOnSma10CrossBelowSma20 || exit.ExitShortOnSma10CrossAboveSma20)
            flags |= IndicatorFeatureFlags.Sma10 | IndicatorFeatureFlags.Sma20;
        if (exit.ExitOnEma10CrossBelowEma20) flags |= IndicatorFeatureFlags.Ema10 | IndicatorFeatureFlags.Ema20;
        if (exit.ExitOnCloseBelowEma20 || exit.RequireConfirmedEma20Exit) flags |= IndicatorFeatureFlags.Ema20;
        if (exit.ExitOnCloseBelowVwap || exit.EnableConfirmedVwapExit || exit.RequireBelowVwapForLogFadeExit ||
            exit.InitialStopMode.Contains("vwap", StringComparison.OrdinalIgnoreCase) ||
            exit.ProfitTargetMode.Contains("vwap", StringComparison.OrdinalIgnoreCase))
        {
            flags |= IndicatorFeatureFlags.Vwap;
        }
        if (exit.ExitOnMacdHistogramNegative) flags |= IndicatorFeatureFlags.Macd;
        if (exit.ExitOnRsi2Above is not null) flags |= IndicatorFeatureFlags.Rsi2;
        if (exit.ProfitTargetMode.Contains("bollinger", StringComparison.OrdinalIgnoreCase) ||
            exit.InitialStopMode.Contains("bollinger", StringComparison.OrdinalIgnoreCase))
        {
            flags |= IndicatorFeatureFlags.Bollinger20;
        }
        return flags;
    }

    // Collect indicator flags consumed by lower-timeframe execution confirmation price, trend, and momentum filters.
    private static IndicatorFeatureFlags ResolveExecutionConfirmationFlags(ExecutionConfirmationRules? confirmation)
    {
        if (confirmation is null || !confirmation.Enabled) return IndicatorFeatureFlags.None;
        var flags = IndicatorFeatureFlags.None;
        if (confirmation.PriceFilter.Contains("vwap", StringComparison.OrdinalIgnoreCase)) flags |= IndicatorFeatureFlags.Vwap;
        if (confirmation.PriceFilter.Contains("ema20", StringComparison.OrdinalIgnoreCase)) flags |= IndicatorFeatureFlags.Ema20;
        if (confirmation.TrendFilter.Contains("ema10", StringComparison.OrdinalIgnoreCase)) flags |= IndicatorFeatureFlags.Ema10;
        if (confirmation.TrendFilter.Contains("ema20", StringComparison.OrdinalIgnoreCase)) flags |= IndicatorFeatureFlags.Ema20;
        if (confirmation.TrendFilter.Equals("vwap", StringComparison.OrdinalIgnoreCase)) flags |= IndicatorFeatureFlags.Vwap;
        if (!String.IsNullOrWhiteSpace(confirmation.MomentumFilter) &&
            !confirmation.MomentumFilter.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            flags |= IndicatorFeatureFlags.Macd;
        }
        return flags;
    }

    // Collect indicator flags required by secondary-timeframe confluence rules when enabled.
    private static IndicatorFeatureFlags ResolveConfluenceIndicatorFlags(ConfluenceRules confluence)
    {
        if (!confluence.Enabled) return IndicatorFeatureFlags.None;
        var flags = IndicatorFeatureFlags.Macd;
        flags |= confluence.EmaPeriod switch
        {
            20 => IndicatorFeatureFlags.Ema20,
            50 => IndicatorFeatureFlags.Ema50,
            200 => IndicatorFeatureFlags.Ema200,
            _ => IndicatorFeatureFlags.None
        };
        return flags;
    }

    // Map a configured close-vs-SMA period directly to its IndicatorFeatureFlags bit.
    private static IndicatorFeatureFlags ResolveSmaPeriodFlag(int? period) => period switch
    {
        5 => IndicatorFeatureFlags.Sma5,
        10 => IndicatorFeatureFlags.Sma10,
        20 => IndicatorFeatureFlags.Sma20,
        50 => IndicatorFeatureFlags.Sma50,
        150 => IndicatorFeatureFlags.Sma150,
        200 => IndicatorFeatureFlags.Sma200,
        _ => IndicatorFeatureFlags.None
    };

    // Resolve the bounded tail bar count needed by SignalGenerator/evaluators once indicators are already precomputed in snapshots.
    // Returns null when DrawdownQualification gates on MinimumMaturedEpisodes so full history reaches StrategyDecisionKernel without truncation.
    private static int? ResolveRequiredLookbackBars(StrategyDefinition strategy)
    {
        var rules = strategy.EntryRules;
        if (rules.DrawdownQualification is { MinimumMaturedEpisodes: > 0 } drawdown &&
            drawdown.Mode.Equals("gate", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var usesShort = AllowsShortEntries(strategy);
        var maxBars = 25; // Covers index-1, 20-bar ADR/ADV, and short setup lookbacks.
        maxBars = Math.Max(maxBars, checked(rules.Sma200RisingLookbackBars + 1));
        maxBars = Math.Max(maxBars, checked(rules.Sma50RisingLookbackBars + 1));
        if (usesShort) maxBars = Math.Max(maxBars, checked(rules.Sma50FallingLookbackBars + 1));
        if (rules.MinBreakoutVolumeVs50DayAverage is not null) maxBars = Math.Max(maxBars, 51);
        if (rules.BollingerSqueezeLookbackBars > 0) maxBars = Math.Max(maxBars, checked(rules.BollingerSqueezeLookbackBars + 20));
        if (rules.PullbackLookbackBars > 0) maxBars = Math.Max(maxBars, checked(rules.PullbackLookbackBars + 2));
        if (rules.RecentHighLookbackBars > 0) maxBars = Math.Max(maxBars, checked(rules.RecentHighLookbackBars + 2));
        if (rules.RecentLowLookbackBars > 0) maxBars = Math.Max(maxBars, checked(rules.RecentLowLookbackBars + 2));
        if (rules.VolatilityContractionLookbackBars > 0) maxBars = Math.Max(maxBars, checked(rules.VolatilityContractionLookbackBars + 2));
        if (rules.EnableLowerBollingerStretch || rules.MaxReversionRsi2 is not null || rules.MinConsecutiveDownClosesForStretch > 0 ||
            (usesShort && rules.MinShortReversionRsi2 is not null))
            maxBars = Math.Max(maxBars, checked(Math.Max(1, rules.ReversionStretchLookbackBars) + Math.Max(0, rules.MinConsecutiveDownClosesForStretch) + 2));
        if (rules.MinPriceVs52WeekLowPct is not null || rules.MaxPriceVs52WeekHighPct is not null ||
            rules.PortfolioRankMode.Trim().Equals(TradingFlow.Engine.Strategies.PortfolioCandidateRanker.CloseVs52WeekHighDescending, StringComparison.OrdinalIgnoreCase))
            maxBars = Math.Max(maxBars, 252);
        // Always cover volume-SMA trend and prior-entry gain lookbacks because SignalGenerator computes both unconditionally for audit parity.
        maxBars = Math.Max(maxBars, checked(Math.Max(1, rules.VolumeSmaPeriod) + Math.Max(1, rules.VolumeSmaRisingLookbackBars) + 1));
        if (rules.RequireAdxRising) maxBars = Math.Max(maxBars, checked(Math.Max(1, rules.AdxRisingLookbackBars) + 1));
        if (rules.RequireObvRising || rules.MinObvChange is not null) maxBars = Math.Max(maxBars, checked(Math.Max(1, rules.ObvRisingLookbackBars) + 1));
        maxBars = Math.Max(maxBars, checked(Math.Max(1, rules.PriorEntryGainLookbackBars) + 1));
        if (rules.RequireLogPriceRising || rules.RejectFallingPriceRisingVolume) maxBars = Math.Max(maxBars, rules.LogPriceLookbackBars);
        if (rules.RequireLogVolumeRising || rules.RejectFallingPriceRisingVolume) maxBars = Math.Max(maxBars, rules.LogVolumeLookbackBars);
        if (!rules.AnchoredVwapMode.Equals("none", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace(rules.AnchorType))
            maxBars = Math.Max(maxBars, rules.AnchoredVwapLookbackBars);
        if (!rules.ShortAnchoredVwapMode.Equals("none", StringComparison.OrdinalIgnoreCase))
            maxBars = Math.Max(maxBars, rules.ShortAnchoredVwapLookbackBars);
        if (rules.TechnicalFactor is { } factor)
            maxBars = Math.Max(maxBars, factor.RequiredCompletedBars);
        return maxBars;
    }

    // Resolve the maximum catalyst lookback window required for point-in-time news filtering and historical veto attachment.
    private static TimeSpan ResolveMaxCatalystLookback(StrategyDefinition strategy)
    {
        var rules = strategy.EntryRules;
        var hours = 0d;
        var delayHours = Math.Max(0, rules.CatalystReceiptDelayMinutes ?? 0) / 60d;
        if (rules.AllowedCatalystCategories is not null)
        {
            // Cover openingRangeEndUtc - MaxNewsAgeHours relative to daily bar end plus conservative receipt delay.
            hours = Math.Max(hours, (double)rules.MaxNewsAgeHours + 24d + delayHours);
        }
        if (rules.UsePreviousSessionCloseNewsWindow)
        {
            // Cover weekend and 3-day holiday spans (up to 96h) plus 24h daily-bar slack (= 120h) and receipt delay so
            // Friday AMC releases are always retained on Monday or post-holiday Tuesday windows.
            hours = Math.Max(hours, PreviousSessionCloseLookbackHours + delayHours);
        }
        if (rules.VetoFreshNewsHours is { } vetoFreshHours)
        {
            // Preserve the configured fresh-news veto window, HistoricalCatalystView's 3-day attachment window, plus 24h daily-bar slack.
            hours = Math.Max(hours, Math.Max((double)vetoFreshHours, 72d) + 24d);
        }
        if (rules.RequirePositiveNews || rules.VetoNewsSentimentBelow is not null ||
            rules.VetoShortNewsSentimentAtOrAbove is not null || rules.MaxCatalystConfirmationBars is not null)
        {
            hours = Math.Max(hours, Math.Max((double)rules.MaxNewsAgeHours, 72d) + 24d);
        }
        if (strategy.ExitRules.ExitOnAdverseNewsReversal)
        {
            hours = Math.Max(hours, Math.Max((double)strategy.ExitRules.EffectiveAdverseNewsLookbackHours, 72d) + 24d);
        }
        return hours <= 0d ? TimeSpan.Zero : TimeSpan.FromHours(hours);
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
