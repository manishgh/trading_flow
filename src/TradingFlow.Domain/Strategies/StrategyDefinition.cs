namespace TradingFlow.Domain.Strategies;

public sealed record StrategyDefinition(
    string StrategyId,
    string StrategyName,
    string Source,
    int Version,
    string Timeframe,
    string Direction,
    EntryRules EntryRules,
    ConfluenceRules Confluence,
    ExitRules ExitRules,
    ExecutionRules Execution,
    SessionRules Session,
    RegimeRules? Regime = null)
{
    // New declarations are canonical; absent fields preserve every historical strategy identity.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StrategyResearchSettings? Research { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StrategyDependencySettings? Dependencies { get; init; }

    // Exact catalog metadata supplies labels and conservative history without rewriting historical strategy documents.
    [System.Text.Json.Serialization.JsonIgnore]
    public StrategyResearchSettings? CatalogResearch { get; init; }

    // True when this strategy can open short positions: short entries are enabled and the direction is short,
    // long_short or both. A method rather than a property so strategy identity serialization stays unchanged.
    public bool AllowsShortEntries() =>
        EntryRules.EnableShort &&
        (Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ||
         Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
         Direction.Equals("both", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Market-regime gate. A strategy only takes new
/// entries on days the benchmark passes the rule (e.g. SPY above its 50/200-day SMA). Evaluated
/// no-lookahead: a day's regime uses only benchmark bars dated before that day. Null/inactive
/// means the strategy is always eligible, preserving legacy behavior.
/// </summary>
public sealed record RegimeRules(
    string BenchmarkSymbol,
    string Rule,
    int SmaPeriod,
    // 0 = off. Otherwise the average must also be higher than it was this many sessions earlier (a rising average).
    // Omitted from serialized definitions when off, so existing strategies keep their recorded content.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int SmaRisingLookbackBars = 0,
    // Home-market fund for Nasdaq-listed stocks (option A of the 18 Nov 2026 design: "QQQ"). When set, a stock listed on
    // Nasdaq also needs this fund to pass the same rule; other listings need only the benchmark. Omitted when unset.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NasdaqListingBenchmark = null,
    // VIX sizing (checkpoint 3 of the 18 Nov 2026 design), long strategies only. The VIX close of the session before the
    // entry (the same session whose benchmark close the regime rule reads) decides: below VixFullRiskBelow full per-trade
    // risk; from VixFullRiskBelow to VixNoLongsAbove (both included) the per-trade risk times VixReducedRiskScale; above
    // VixNoLongsAbove no new entry. All four are set together or not at all; omitted when unset so other strategies keep
    // their recorded content.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? VixSeries = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? VixFullRiskBelow = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? VixNoLongsAbove = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? VixReducedRiskScale = null,
    // Bearish regime (Checkpoint 7 of the 19 Nov 2026 design): 0 = off. Otherwise the average must also be lower than it
    // was this many sessions earlier (a falling average) alongside Close < SMA. Omitted when off so existing hashes stay exact.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int SmaFallingLookbackBars = 0,
    // Short VIX sizing (Checkpoint 7, direction: short only): below VixNoShortsBelow no new short entry; between
    // VixNoShortsBelow and VixShortFullRiskAbove (inclusive) per-trade risk times VixReducedRiskScale; above
    // VixShortFullRiskAbove full per-trade risk. Omitted when unset so existing strategies keep their content hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? VixNoShortsBelow = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? VixShortFullRiskAbove = null,
    // Fast tape check: require benchmark prior close strictly above its 21-session EMA (or below for bearish rules). Omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireBenchmarkAboveEma21 = false,
    // Causal T-1 market-breadth floor (% of liquid US stocks closing above SMA50 from market-breadth.csv). Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinMarketBreadthAboveSma50Pct = null,
    // O'Neil / Minervini Market Gate (M) Traffic Light parameters (used when Rule == MarketTrafficLight). Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] MarketGateRules? MarketGate = null)
{
    /// <summary>Alpaca's exchange code for a Nasdaq listing, as in its asset records and the security master.</summary>
    public const string NasdaqExchange = "NASDAQ";

    /// <summary>The only VIX series supported: FRED's daily CBOE Volatility Index close.</summary>
    public const string FredVixSeries = "VIXCLS";

    public const string PriceAboveSma = "price_above_sma";
    public const string PriceBelowFallingSma = "price_below_falling_sma";
    public const string MarketTrafficLight = "market_traffic_light";
    public const string Off = "off";

    /// <summary>True when this regime rule uses the reversed bearish rule (<see cref="PriceBelowFallingSma"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBearishRule => Rule.Equals(PriceBelowFallingSma, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when this regime rule uses the O'Neil / Minervini Market Gate (M) Traffic Light rule.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMarketTrafficLightRule => Rule.Equals(MarketTrafficLight, StringComparison.OrdinalIgnoreCase);

    /// <summary>Effective Market Gate parameters (defaults when <see cref="MarketGate"/> is null on a traffic-light rule).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MarketGateRules EffectiveMarketGate => MarketGate ?? MarketGateRules.Default;

    /// <summary>The active SMA slope lookback sessions (falling lookback for bearish rules, rising lookback for bullish rules).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int SlopeLookbackBars => IsBearishRule ? SmaFallingLookbackBars : SmaRisingLookbackBars;

    /// <summary>True when long VIX sizing thresholds are configured.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesLongVix => !String.IsNullOrWhiteSpace(VixSeries) && VixFullRiskBelow is not null && VixNoLongsAbove is not null;

    /// <summary>True when short VIX sizing thresholds are configured.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesShortVix => !String.IsNullOrWhiteSpace(VixSeries) && VixNoShortsBelow is not null && VixShortFullRiskAbove is not null;

    /// <summary>True when the previous session's VIX close also sizes or refuses new entries.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesVix => !String.IsNullOrWhiteSpace(VixSeries);

    /// <summary>True when the stock's own listing market also has to pass the rule.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesNasdaqHomeMarket => !String.IsNullOrWhiteSpace(NasdaqListingBenchmark);

    /// <summary>True when causal T-1 market breadth (% of liquid stocks above SMA50) gates new entries.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesMarketBreadth => MinMarketBreadthAboveSma50Pct is not null;

    /// <summary>Completed daily closes one decision needs: the average's window plus the earlier average or distribution-day history.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int RequiredCloses => IsMarketTrafficLightRule
        ? EffectiveMarketGate.RequiredCloses(SmaPeriod, SlopeLookbackBars, RequireBenchmarkAboveEma21)
        : Math.Max(SmaPeriod + Math.Max(0, SlopeLookbackBars), RequireBenchmarkAboveEma21 ? 21 : 0);

    /// <summary>
    /// The rule part of a regime evidence key ("SPY:50", or "SPY:50:rising20" with a rising average, or
    /// "SPY:50:below:falling20" for a bearish falling average), so two strategies with different rules on the same fund
    /// never share a recorded result. Keys of existing bullish rules are unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EvidenceRule =>
        (IsMarketTrafficLightRule
            ? FormattableString.Invariant($"{BenchmarkSymbol}:{SmaPeriod}:trafficlight:{EffectiveMarketGate.DistributionWindowSessions}:{EffectiveMarketGate.DistributionMinDropPct}:{EffectiveMarketGate.DistributionRallyExpirePct}:{EffectiveMarketGate.YellowMinDistributionDays}:{EffectiveMarketGate.RedMinDistributionDays}:{EffectiveMarketGate.YellowRiskScale}:{EffectiveMarketGate.EnableFollowThroughDay}:{EffectiveMarketGate.FtdMinRallyDay}:{EffectiveMarketGate.FtdMinGainPct}:{EffectiveMarketGate.RallyLookbackSessions}:{SlopeLookbackBars}:{RequireBenchmarkAboveEma21}")
            : IsBearishRule
                ? (SmaFallingLookbackBars > 0
                    ? $"{BenchmarkSymbol}:{SmaPeriod}:below:falling{SmaFallingLookbackBars}"
                    : $"{BenchmarkSymbol}:{SmaPeriod}:below")
                : (SmaRisingLookbackBars > 0
                    ? $"{BenchmarkSymbol}:{SmaPeriod}:rising{SmaRisingLookbackBars}"
                    : $"{BenchmarkSymbol}:{SmaPeriod}")) +
        (RequireBenchmarkAboveEma21 ? ":ema21" : "") +
        (UsesNasdaqHomeMarket ? $":nasdaq{NasdaqListingBenchmark}" : "") +
        (MinMarketBreadthAboveSma50Pct is { } minBreadth
            ? FormattableString.Invariant($":breadth50>={minBreadth}")
            : "") +
        (UsesShortVix
            ? FormattableString.Invariant($":vixshort{VixSeries}:{VixNoShortsBelow}:{VixShortFullRiskAbove}:{VixReducedRiskScale}")
            : UsesVix
                ? FormattableString.Invariant($":vix{VixSeries}:{VixFullRiskBelow}:{VixNoLongsAbove}:{VixReducedRiskScale}")
                : "");

    // An explicitly configured traffic-light gate must still refuse entries when its settings are invalid.
    public bool IsActive => IsMarketTrafficLightRule ||
        !string.IsNullOrWhiteSpace(BenchmarkSymbol) &&
        (Rule.Equals(PriceAboveSma, StringComparison.OrdinalIgnoreCase) || IsBearishRule) &&
        SmaPeriod > 0;

    /// <summary>
    /// Checks all regime invariants (rule name, rising/falling SMA look-back, home-market symbol, and long/short VIX
    /// sizing completeness, bounds, mutual exclusion, and direction compatibility). Throws
    /// <see cref="InvalidOperationException"/> with a concrete explanation when any setting is inconsistent.
    /// </summary>
    public void Validate(string? direction = null)
    {
        if (!String.IsNullOrWhiteSpace(BenchmarkSymbol) &&
            !String.IsNullOrWhiteSpace(Rule) &&
            !Rule.Equals(PriceAboveSma, StringComparison.OrdinalIgnoreCase) &&
            !Rule.Equals(PriceBelowFallingSma, StringComparison.OrdinalIgnoreCase) &&
            !Rule.Equals(MarketTrafficLight, StringComparison.OrdinalIgnoreCase) &&
            !Rule.Equals(Off, StringComparison.OrdinalIgnoreCase) &&
            !Rule.Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unsupported regime.rule '{Rule}'; expected {PriceAboveSma}, {PriceBelowFallingSma}, {MarketTrafficLight}, {Off}, or none.");
        if (MarketGate is not null && !IsMarketTrafficLightRule)
            throw new InvalidOperationException($"regime.market_gate requires regime.rule '{MarketTrafficLight}'.");
        if (IsMarketTrafficLightRule)
        {
            if (String.IsNullOrWhiteSpace(BenchmarkSymbol) || SmaPeriod <= 0)
                throw new InvalidOperationException($"regime.rule '{MarketTrafficLight}' requires a benchmark and a strictly positive regime.sma_period.");
            if (direction is not null && direction.Equals("short", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"regime.rule '{MarketTrafficLight}' applies to long or long_short strategies, not short-only strategies.");
            EffectiveMarketGate.Validate();
        }
        if (SmaRisingLookbackBars < 0)
            throw new InvalidOperationException("regime.sma_rising_lookback_bars must be zero or positive.");
        if (SmaFallingLookbackBars < 0)
            throw new InvalidOperationException("regime.sma_falling_lookback_bars must be zero or positive.");
        if (IsBearishRule && SmaRisingLookbackBars > 0)
            throw new InvalidOperationException("regime.sma_rising_lookback_bars cannot be used with regime.rule price_below_falling_sma; use regime.sma_falling_lookback_bars.");
        if (!IsBearishRule && SmaFallingLookbackBars > 0)
            throw new InvalidOperationException("regime.sma_falling_lookback_bars requires regime.rule price_below_falling_sma.");
        if (NasdaqListingBenchmark is not null &&
            (String.IsNullOrWhiteSpace(NasdaqListingBenchmark) ||
             NasdaqListingBenchmark.Trim().Equals(BenchmarkSymbol?.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("regime.nasdaq_listing_benchmark must name a fund other than regime.benchmark, for example QQQ.");
        if (MinMarketBreadthAboveSma50Pct is <= 0m or > 100m)
            throw new InvalidOperationException("regime.min_market_breadth_pct_above_sma50 must be strictly positive and at most 100.");
        if (!IsActive && (RequireBenchmarkAboveEma21 || MinMarketBreadthAboveSma50Pct is not null))
            throw new InvalidOperationException("regime.require_benchmark_above_ema21 and regime.min_market_breadth_pct_above_sma50 require an active benchmark regime rule.");

        var hasSeries = !String.IsNullOrWhiteSpace(VixSeries);
        var hasLongVix = VixFullRiskBelow is not null || VixNoLongsAbove is not null;
        var hasShortVix = VixNoShortsBelow is not null || VixShortFullRiskAbove is not null;
        var hasAnyVix = hasSeries || hasLongVix || hasShortVix || VixReducedRiskScale is not null;
        if (!hasAnyVix) return;

        if (hasLongVix && hasShortVix)
            throw new InvalidOperationException("Cannot mix long VIX sizing (vix_full_risk_below, vix_no_new_longs_above) with short VIX sizing (vix_no_new_shorts_below, vix_short_full_risk_above).");

        if (!hasSeries || VixReducedRiskScale is null)
            throw new InvalidOperationException("VIX sizing requires regime.vix_series and regime.vix_reduced_risk_scale alongside either long or short VIX thresholds.");

        var normalizedSeries = VixSeries!.Trim().ToUpperInvariant();
        if (normalizedSeries != FredVixSeries)
            throw new InvalidOperationException($"regime.vix_series must be {FredVixSeries} (FRED's daily VIX close); got '{VixSeries}'.");
        if (VixReducedRiskScale <= 0m || VixReducedRiskScale >= 1m)
            throw new InvalidOperationException("regime.vix_reduced_risk_scale must be above 0 and below 1 (for example 0.5 for half risk).");

        if (hasShortVix)
        {
            if (VixNoShortsBelow is null || VixShortFullRiskAbove is null)
                throw new InvalidOperationException("Short VIX sizing needs all of regime.vix_series, regime.vix_no_new_shorts_below, " +
                    "regime.vix_short_full_risk_above and regime.vix_reduced_risk_scale.");
            if (VixNoShortsBelow <= 0m || VixShortFullRiskAbove < VixNoShortsBelow)
                throw new InvalidOperationException("regime.vix_no_new_shorts_below must be positive and no higher than regime.vix_short_full_risk_above.");
            if (direction is not null && !direction.Equals("short", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Short VIX sizing (vix_no_new_shorts_below / vix_short_full_risk_above) requires direction: short.");
            return;
        }

        if (VixFullRiskBelow is null || VixNoLongsAbove is null)
            throw new InvalidOperationException("VIX sizing needs all of regime.vix_series, regime.vix_full_risk_below, " +
                "regime.vix_no_new_longs_above and regime.vix_reduced_risk_scale.");
        if (VixFullRiskBelow <= 0m || VixNoLongsAbove < VixFullRiskBelow)
            throw new InvalidOperationException("regime.vix_full_risk_below must be positive and no higher than regime.vix_no_new_longs_above.");
        if (direction is not null && !direction.Equals("long", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Long VIX sizing (vix_full_risk_below / vix_no_new_longs_above) requires direction: long.");
    }
}

public sealed record EntryRules(
    string SetupType,
    decimal MinVolumeSpike,
    decimal MinEntryRsi,
    decimal MaxEntryRsi,
    string TrendFilter,
    string MacdFilter,
    bool RequirePriceAboveBollingerMiddle,
    bool RequireMacdHistogramPositive,
    bool RequirePriceAboveVwap,
    bool RequirePriceAboveEma20,
    bool RequirePriceAboveEma50,
    bool RequireEma20AboveEma50,
    decimal? MaxVwapExtensionAtr,
    int RecentHighLookbackBars,
    int VolatilityContractionLookbackBars,
    bool RequireLogPriceRising = false,
    bool RequireLogVolumeRising = false,
    int LogPriceLookbackBars = 12,
    int LogVolumeLookbackBars = 12,
    decimal MinLogPriceSlope = 0m,
    decimal MinLogVolumeSlope = 0m,
    decimal? MinLogPriceR2 = null,
    decimal? MinLogVolumeR2 = null,
    bool RejectFallingPriceRisingVolume = false,
    decimal RedVolumeMaxPriceSlope = -0.0001m,
    decimal RedVolumeMinVolumeSlope = 0.003m,
    decimal? MinCloseLocationValue = null,
    bool RejectWeakCloseOnHighRelativeVolume = false,
    decimal WeakCloseMaxLocationValue = 0.40m,
    decimal WeakCloseMinRelativeVolume = 1.0m,
    bool RequirePositiveNews = false,
    decimal? MinNewsSentiment = null,
    decimal? VetoNewsSentimentBelow = null,
    decimal MaxNewsAgeHours = 72m,
    decimal? MinCatalystPriceMovePct = null,
    decimal? MaxCatalystPriceMovePct = null,
    bool EnableShort = false,
    string ShortSetupType = "catalyst_vwap_breakdown",
    decimal? MaxShortNewsSentiment = null,
    decimal? MinShortCatalystDropPct = null,
    decimal? MaxShortEntryRsi = null,
    decimal? MinShortEntryRsi = null,
    decimal? MaxShortCloseLocationValue = null,
    bool RequirePriceBelowVwapForShort = true,
    bool RequireMacdBearishForShort = true,
    bool EnableEntryBarConfirmation = false,
    decimal MinEntryBarCloseLocationValue = 0.55m,
    bool RejectEntryBarCloseLocationBelowMinimum = false,
    bool RejectEntryBarBreaksSignalMidpoint = false,
    bool RequirePriceAboveSma10 = false,
    bool RequirePriceAboveSma20 = false,
    bool RequirePriceAboveSma50 = false,
    bool RequireSma10AboveSma20 = false,
    bool RequireSma20AboveSma50 = false,
    string AnchoredVwapMode = "none",
    int AnchoredVwapLookbackBars = 20,
    bool RequirePriceAboveAnchoredVwap = false,
    bool RequirePriceBelowAnchoredVwapForShort = false,
    decimal? MaxAnchoredVwapExtensionAtr = null,
    string ShortAnchoredVwapMode = "none",
    int ShortAnchoredVwapLookbackBars = 20,
    bool RequirePriceBelowShortAnchoredVwap = false,
    decimal? MaxShortAnchoredVwapExtensionAtr = null,
    int StepPriorMoveLookbackBars = 60,
    int StepConsolidationMinBars = 10,
    int StepConsolidationMaxBars = 40,
    decimal MinStepPriorMovePct = 30m,
    decimal MinStepPriorDeclinePct = 20m,
    decimal MaxStepBaseDepthPct = 35m,
    decimal? MaxStepBaseVolumeRatio = null,
    decimal? MinStepBreakoutVolumeRatio = null,
    bool RequireStepHigherLows = false,
    bool RequireStepLowerHighsForShort = false,
    bool RequireStepBollingerContraction = false,
    decimal StepBollingerWidthRatioMax = 0.85m,
    int ReclaimLookbackBars = 20,
    decimal MinReclaimPullbackDepthPct = 8m,
    decimal MaxReclaimPullbackDepthPct = 35m,
    bool RequireReclaimLowAboveSma50 = true,
    bool RequireReclaimCloseAboveSma10 = true,
    bool RequireReclaimCloseAboveSma20 = true,
    int RolloverLookbackBars = 20,
    decimal MinRolloverAdvancePct = 12m,
    decimal MinRolloverDropFromHighPct = 3m,
    decimal MaxRolloverDropFromHighPct = 25m,
    bool RequireRolloverCloseBelowSma10 = true,
    bool RequireRolloverCloseBelowSma20 = true,
    bool RequireRolloverCloseBelowSma50 = false,
    int RolloverConsecutiveLowerCloseBars = 1,
    bool RequireRolloverCloseBelowPriorLow = false,
    bool RequirePriceAboveEma10 = false,
    bool RequireEma10AboveEma20 = false,
    decimal? MinGapUpPct = null,
    string? AnchorType = null,
    decimal? AvwapProximityPct = null,
    bool RequirePullbackVolumeDryup = false,
    bool RequirePriceAboveSma50Daily = false,
    bool RequirePriceAboveSma200Daily = false,
    bool RequirePriceAboveSma150 = false,
    bool RequirePriceAboveSma200 = false,
    bool RequireSma50AboveSma150 = false,
    bool RequireSma150AboveSma200 = false,
    decimal? MinPriceVs52WeekLowPct = null,
    decimal? MaxPriceVs52WeekHighPct = null,
    int? MinContractions = null,
    int? MaxContractions = null,
    bool RequireVolatilityHalvingLeftToRight = false,
    bool RequireVolumeDryUpPreBreakout = false,
    decimal? MinBreakoutVolumeRatio = null,
    bool RequirePriceAboveEma5_65m = false,
    decimal? MinBounceVolumeRatio = null,
    bool RequireVolumeSmaRising = false,
    int VolumeSmaPeriod = 5,
    int VolumeSmaRisingLookbackBars = 3,
    decimal? MinVolumeSmaRisePct = null,
    RelativeVolumeMeasure MinVolumeSpikeSource = RelativeVolumeMeasure.CumulativeSameTime,
    string VolumeConfirmationMode = "hard_gate",
    decimal? MinVolumeLiquidityFloor = null,
    int? MaxCatalystConfirmationBars = null,
    decimal? GapVariantMinPct = null,
    decimal? MinAdx = null,
    bool RequireAdxRising = false,
    int AdxRisingLookbackBars = 3,
    bool RequireObvRising = false,
    int ObvRisingLookbackBars = 3,
    decimal? MinObvChange = null,
    decimal? MaxMacdHistogram = null,
    int PriorEntryGainLookbackBars = 5,
    decimal? MaxPriorEntryGainPct = null,
    // Archetype C mean-reversion (doctrine §6C): a stretch is any of >=N consecutive down closes,
    // RSI(2) below MaxReversionRsi2, or a close below the lower Bollinger band, occurring within the
    // lookback before today's reclaim of the prior-day high. VetoFreshNewsHours vetoes the entry when
    // ANY catalyst is fresher than that many hours (Chan's no-news condition — the reversion edge).
    int ReversionStretchLookbackBars = 5,
    int MinConsecutiveDownClosesForStretch = 0,
    decimal? MaxReversionRsi2 = null,
    bool EnableLowerBollingerStretch = false,
    decimal? VetoFreshNewsHours = null,
    int VcpPivotStrengthBars = 2,
    decimal VcpMaximumDepthRatioToPrevious = 0.90m,
    decimal VcpMinimumLowRisePct = 0m,
    decimal VcpMaximumContractionToAdvanceVolumeRatio = 0.70m,
    bool VcpRequireProgressiveContractionVolume = true,
    decimal VcpMaximumVolumeRatioToPreviousContraction = 1m,
    int VcpMinimumVolumeReferenceBars = 1,
    decimal VcpBreakoutBufferPct = 0m,
    string PortfolioRankMode = "none",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Sma200RisingLookbackBars = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinBreakoutVolumeVs50DayAverage = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TechnicalFactorRules? TechnicalFactor = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireOrderedReclaimPullback = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DrawdownQualificationRules? DrawdownQualification = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? HistoricalNewsDiagnostic = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] OpeningRangeBreakoutRules? OpeningRangeBreakout = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinCloseBelowSmaPct = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? CloseBelowSmaPeriod = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinShortReversionRsi2 = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequirePriceBelowSma200ForShort = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinCloseAboveSmaPct = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? CloseAboveSmaPeriod = null,
    // Sessions on which new entries may be decided (DecisionSchedules); null decides on every completed session.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DecisionSchedule = null,
    // Bollinger squeeze breakout setup: sessions whose band widths rank the previous session's width (0 = off) and the
    // highest rank (0-1, share of those widths at or below it) that still counts as a squeeze.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int BollingerSqueezeLookbackBars = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxBollingerWidthPercentile = null,
    // Strategy-owned ADR% (by AverageRangeMethod below) and 20-session average dollar volume floor,
    // shared across backtests, paper trading and the Desk. Omitted from serialized definitions when unset.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinAverageRangePct = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinAverageDollarVolume = null,
    // Rising SMA(50) trend filter: SMA(50) on bar D must exceed SMA(50) this many completed sessions earlier (0 = off).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Sma50RisingLookbackBars = 0,
    // 21-EMA trend pullback reclaim setup: lookback window (1..N sessions before D), ATR proximity band around EMA(21),
    // maximum relative volume on the pullback bar (dry-up), and whether bar lows from pullback through trigger stay >= SMA(50).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int PullbackLookbackBars = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxEma21PullbackAtr = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxPullbackRelativeVolume = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequirePullbackLowAboveSma50 = false,
    // Rubber-band reclaim: when true, mean_reversion_reclaim requires a prior stretch bar satisfying BOTH Close < BollingerLower
    // AND Rsi2 < MaxReversionRsi2 (instead of the default OR stretch logic).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireCombinedBollingerAndRsi2Stretch = false,
    // ATR-normalized opening gap threshold: (Open_D - Close_{D-1}) / ATR(14)_{D-1} >= MinGapUpAtr.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinGapUpAtr = null,
    // Daily sub-session opening-range confirmation derived from completed regular-session 5-minute bars of session D
    // (0 = disabled). Shared by long Swing ORB (news_orb_swing) and Checkpoint 8's short mirror (news_orb_breakdown).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int OpeningRangeMinutes = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinOpeningRelativeVolume = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireDailyCloseAboveOpeningRangeHigh = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireDailyCloseAboveSessionVwap = false,
    // Frozen conservative historical news contract: receipt delay added to max(created, updated, observed) and
    // comma-separated allowed Tier-1 catalyst categories (earnings, guidance, fda, contract, upgrade, downgrade).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? CatalystReceiptDelayMinutes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? AllowedCatalystCategories = null,
    // Short mirror setup fields (Checkpoint 8 of the 19 Nov 2026 design). All default/null so existing hashes are unchanged.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int RecentLowLookbackBars = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MinGapDownAtr = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireOpeningStayedAtOrBelowVwap = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireDailyCloseBelowOpeningRangeLow = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireDailyCloseBelowSessionVwap = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? VetoShortNewsSentimentAtOrAbove = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequirePriceBelowSma50ForShort = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Sma50FallingLookbackBars = 0,
    // How ADR% is measured (AverageRangeMethods). Null is latest_close, the original formula; omitted when unset so every
    // existing strategy keeps its content hash. A new strategy version may choose per_day.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? AverageRangeMethod = null,
    // Extends the Tier-1 daily news lookback start backward to the previous trading session's regular close (e.g., Friday
    // close for Monday or Tuesday after a Monday holiday) when earlier than the fixed hour window. Omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool UsePreviousSessionCloseNewsWindow = false,
    // Vetoes Tier-1 news entries when any eligible catalyst in the window contains an asserted contradictory forward-guidance
    // cue (negative guidance cue for longs; positive guidance cue for shorts), even when FinBERT scores neutral/aligned. Omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool VetoContradictoryGuidance = false,
    // Pre-earnings entry blackout: blocks new long and short entries when a known upcoming earnings report is at or within
    // this many NY trading sessions (0 = same session, 1 = next session, etc.). Omitted when null to preserve existing hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? ExcludeDaysBeforeEarnings = null,
    // Clean Minervini VCP progressive volatility/volume contraction breakout rules (setup_type: vcp_contraction_breakout). Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] VcpContractionRules? VcpContraction = null,
    // William O'Neil CAN SLIM base breakout rules (setup_type: oneil_base_breakout: Cup-with-Handle, Saucer, Double Bottom "W", Flat Base). Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] OneilBaseBreakoutRules? OneilBase = null,
    // Volume in shares, distance from the 10-day average, rising closes, day range and distance from the 20-day high. Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DailyShapeRules? DailyShape = null);

/// <summary>O'Neil / Minervini Market Gate (M) traffic-light state evaluated causally from completed benchmark daily bars.</summary>
public enum MarketTrafficLightState
{
    Green,
    Yellow,
    Red
}

/// <summary>Causal O'Neil / Minervini Market Gate (M) distribution-day, Follow-Through Day (FTD), and risk-scaling rules.</summary>
public sealed record MarketGateRules(
    int DistributionWindowSessions = 25,
    decimal DistributionMinDropPct = 0.20m,
    decimal DistributionRallyExpirePct = 5.0m,
    int YellowMinDistributionDays = 4,
    int RedMinDistributionDays = 6,
    decimal YellowRiskScale = 0.50m,
    bool EnableFollowThroughDay = true,
    int FtdMinRallyDay = 4,
    decimal FtdMinGainPct = 1.25m,
    int RallyLookbackSessions = 60)
{
    public static MarketGateRules Default { get; } = new();

    /// <summary>
    /// The fixed trailing window of completed sessions every traffic-light snapshot is computed from, on every path:
    /// the trend average's warm-up plus the declared rally / distribution-day lookback. Snapshots never look further
    /// back, so the answer does not depend on how much history a caller loaded; fewer sessions fail closed.
    /// </summary>
    public int RequiredCloses(int smaPeriod, int slopeLookback, bool requireAboveEma21) =>
        Math.Max(smaPeriod + Math.Max(0, slopeLookback), requireAboveEma21 ? 21 : 0) +
        Math.Max(RallyLookbackSessions, DistributionWindowSessions);

    /// <summary>Validates that all distribution-day, FTD, and risk-scale parameters are positive and ordered consistently.</summary>
    public void Validate()
    {
        if (DistributionWindowSessions is < 5 or > 100 ||
            DistributionMinDropPct is <= 0m or > 5m ||
            DistributionRallyExpirePct is <= 0m or > 25m ||
            YellowMinDistributionDays < 1 ||
            RedMinDistributionDays <= YellowMinDistributionDays ||
            RedMinDistributionDays > DistributionWindowSessions ||
            YellowRiskScale is <= 0m or >= 1m ||
            FtdMinRallyDay is < 2 or > 20 ||
            FtdMinGainPct is <= 0m or > 10m ||
            RallyLookbackSessions is < 20 or > 250)
        {
            throw new InvalidOperationException("Invalid regime.market_gate parameters.");
        }
    }
}

/// <summary>Point-in-time Market Gate (M) observation for a single benchmark index on one decision date.</summary>
public sealed record MarketTrafficLightSnapshot(
    string BenchmarkSymbol,
    DateOnly AsOfSession,
    MarketTrafficLightState Light,
    int ActiveDistributionDays,
    bool AboveSma,
    bool HasActiveFollowThroughDay,
    int RallyAttemptDay,
    decimal RiskScale);

/// <summary>
/// Clean, strictly causal Minervini VCP contraction breakout rules: bounded base depth, progressive range contraction
/// into a tight pivot window, dry-up volume inside the tight pivot, breakout close above the pivot high, and a structural
/// contraction-low stop distance cap. Optional v2 fields are omitted when unset so v1 content hashes remain unchanged.
/// </summary>
public sealed record VcpContractionRules(
    int BaseLookbackBars = 65,
    int TightWindowBars = 8,
    decimal MaxBaseDepthPct = 35m,
    decimal MaxTightRangePct = 10m,
    decimal MaxContractionRatio = 0.60m,
    decimal MaxDryUpVolumeRatio = 0.85m,
    decimal MaxStopPct = 8m,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxAtrContractionRatio = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxVduVolumeRatio5Vs50 = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireProgressiveContractions = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? MaxHeavyRedPauseBars = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? HeavyRedVolumeRatio = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxPivotExtensionPct = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool UseBreakoutBarLowStopFloor = false,
    // Minimum one-day drop for a heavy red bar (or a close in the bar's bottom quarter); null uses the plan's 2.5%.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? HeavyRedMinDropPct = null)
{
    public const string SetupType = "vcp_contraction_breakout";

    /// <summary>Validates that all VCP v1 and optional v2 contraction bounds are positive and internally consistent.</summary>
    public void Validate()
    {
        if (BaseLookbackBars < 20 || TightWindowBars < 3 || TightWindowBars >= BaseLookbackBars / 2 ||
            MaxBaseDepthPct is <= 0m or > 60m ||
            MaxTightRangePct <= 0m || MaxTightRangePct >= MaxBaseDepthPct ||
            MaxContractionRatio is <= 0m or >= 1m ||
            MaxDryUpVolumeRatio is <= 0m or > 2m ||
            MaxStopPct is <= 0m or > 8m ||
            MaxAtrContractionRatio is <= 0m or > 1.5m ||
            MaxVduVolumeRatio5Vs50 is <= 0m or > 1.5m ||
            MaxHeavyRedPauseBars is < 0 ||
            (HeavyRedVolumeRatio is not null && (MaxHeavyRedPauseBars is null || HeavyRedVolumeRatio <= 0m || HeavyRedVolumeRatio > 5m)) ||
            (HeavyRedMinDropPct is not null && (MaxHeavyRedPauseBars is null || HeavyRedMinDropPct <= 0m || HeavyRedMinDropPct > 20m)) ||
            MaxPivotExtensionPct is <= 0m or > 20m)
            throw new InvalidOperationException("Invalid entry_rules.vcp_contraction parameters.");
    }
}

/// <summary>
/// Strictly causal William O'Neil CAN SLIM base breakout rules supporting Flat Base, Cup-with-Handle,
/// Saucer-with-Handle, and Double Bottom ("W" middle-peak pivot), plus upper-half handle enforcement,
/// heavy-red-pause veto, max pivot extension anti-chase cap, and 7%-8% hard stop safety cap.
/// </summary>
public sealed record OneilBaseBreakoutRules(
    int PriorUptrendLookbackBars = 65,
    decimal MinPriorUptrendPct = 30m,
    int FlatBaseMinBars = 25,
    int FlatBaseMaxBars = 65,
    decimal FlatBaseMaxDepthPct = 15m,
    int CupMinBars = 35,
    int CupMaxBars = 130,
    decimal SaucerMinDepthPct = 10m,
    decimal CupMinDepthPct = 12m,
    decimal CupMaxDepthPct = 33m,
    int HandleMinBars = 5,
    int HandleMaxBars = 20,
    decimal HandleMaxDepthPct = 12m,
    decimal MaxHandleVolumeRatio = 0.85m,
    decimal DoubleBottomMaxDepthPct = 33m,
    decimal DoubleBottomLowsTolerancePct = 3m,
    int? MaxHeavyRedPauseBars = 0,
    decimal HeavyRedVolumeRatio = 1.5m,
    decimal MaxPivotExtensionPct = 5.0m,
    decimal MaxStopPct = 8.0m,
    bool EnableFlatBase = true,
    bool EnableCupWithHandle = true,
    bool EnableDoubleBottom = true,
    int DoubleBottomMaxBars = 100,
    int DoubleBottomMinLowSpacingBars = 10,
    decimal HeavyRedMinDropPct = 2.5m)
{
    public const string SetupType = "oneil_base_breakout";

    /// <summary>
    /// Completed daily bars one breakout decision needs, including the breakout bar: the longest enabled base search
    /// plus the prior-uptrend lookback before it. The detector refuses with fewer, and the warm-up loads this many.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int RequiredHistoryBars => checked(
        Math.Max(Math.Max(EnableCupWithHandle ? CupMaxBars : 0, EnableFlatBase ? FlatBaseMaxBars : 0),
            EnableDoubleBottom ? DoubleBottomMaxBars : 0) +
        PriorUptrendLookbackBars + 1);

    /// <summary>Validates that all O'Neil base geometry, handle, extension, and stop caps are positive and ordered.</summary>
    public void Validate()
    {
        if ((!EnableFlatBase && !EnableCupWithHandle && !EnableDoubleBottom) ||
            PriorUptrendLookbackBars < 15 ||
            MinPriorUptrendPct is < 0m or > 200m ||
            FlatBaseMinBars < 10 || FlatBaseMaxBars < FlatBaseMinBars ||
            FlatBaseMaxDepthPct is <= 0m or > 25m ||
            CupMinBars < 20 || CupMaxBars < CupMinBars || CupMaxBars > 325 ||
            SaucerMinDepthPct <= 0m || CupMinDepthPct < SaucerMinDepthPct || CupMaxDepthPct <= CupMinDepthPct || CupMaxDepthPct > 60m ||
            HandleMinBars < 3 || HandleMaxBars < HandleMinBars || HandleMaxBars >= CupMinBars ||
            HandleMaxDepthPct is <= 0m or > 25m ||
            MaxHandleVolumeRatio is <= 0m or > 2m ||
            DoubleBottomMaxDepthPct is <= 10m or > 60m || DoubleBottomMaxDepthPct <= CupMinDepthPct ||
            DoubleBottomLowsTolerancePct is < 0m or > 10m ||
            DoubleBottomMaxBars < CupMinBars || DoubleBottomMaxBars > 325 ||
            DoubleBottomMinLowSpacingBars is < 5 or > 100 ||
            MaxHeavyRedPauseBars is < 0 ||
            HeavyRedVolumeRatio is <= 0m or > 5m ||
            HeavyRedMinDropPct is <= 0m or > 20m ||
            MaxPivotExtensionPct is <= 0m or > 20m ||
            MaxStopPct is <= 0m or > 8m)
        {
            throw new InvalidOperationException("Invalid entry_rules.oneil_base parameters.");
        }
    }
}

/// <summary>The supported ways to measure a strategy's 20-session average daily range percentage (ADR%).</summary>
public static class AverageRangeMethods
{
    /// <summary>Mean(high − low) ÷ the latest close. The default, and the daily screen's formula.</summary>
    public const string LatestClose = "latest_close";

    /// <summary>Mean of each day's own high ÷ low − 1, so a price trend over the window does not distort the result.</summary>
    public const string PerDay = "per_day";

    /// <summary>True for the two supported method names.</summary>
    public static bool IsKnown(string method) => method is LatestClose or PerDay;
}

public sealed record ExitRules(
    decimal StopAtrMultiple,
    decimal TargetRMultiple,
    decimal MaxHoldHours,
    bool EnableAtrTrailingStop,
    decimal TrailingStopAtrMultiple,
    decimal TrailingActivationR,
    bool ExitOnCloseBelowEma20,
    bool ExitOnCloseBelowVwap,
    bool ExitOnMacdHistogramNegative,
    int MinHoldBarsBeforeTechnicalExit,
    bool ExitOnLogPriceFade = false,
    int ExitLogPriceLookbackBars = 6,
    int ExitLogVolumeLookbackBars = 6,
    decimal MaxExitLogPriceSlope = -0.0001m,
    decimal MinExitLogVolumeSlope = 0.003m,
    bool RequireRisingVolumeForLogFadeExit = false,
    bool RequireBelowVwapForLogFadeExit = false,
    bool EnableConfirmedVwapExit = false,
    int ConfirmedVwapExitBars = 2,
    decimal ConfirmedVwapExitAtrBuffer = 0m,
    decimal? DisableConfirmedVwapExitAfterR = null,
    bool ExitOnSma10NearSma20 = false,
    decimal Sma10NearSma20Pct = 0.25m,
    bool ExitOnSma10CrossBelowSma20 = false,
    bool ExitShortOnSma10CrossAboveSma20 = false,
    bool ExitOnEma10CrossBelowEma20 = false,
    bool AllowSameBarStopTarget = true,
    string InitialStopMode = "atr",
    string ProfitTargetMode = "r_multiple",
    decimal StopTickBuffer = 0.01m,
    // Doctrine §6A L5: require two consecutive closes below EMA20 before the EMA20 loss exit fires,
    // instead of a single-touch exit that shakes out trend riders on one-bar dips. Default false
    // preserves the existing single-close behaviour for every other strategy.
    bool RequireConfirmedEma20Exit = false,
    int? MaxHoldBars = null,
    decimal? ExitOnRsi2Above = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ExitOnCloseAboveSma5 = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ExitOnCloseBelowSma5 = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool CheckExitsFromFillDay = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ContinuationProtectionRules? ContinuationProtection = null,
    // Close the position, at the next open, when the entry rule's technical factor is at or below this value on a completed bar.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? ExitOnEntryFactorAtOrBelow = null,
    // Sessions on which that factor exit is checked (DecisionSchedules); null checks every completed session.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? EntryFactorExitSchedule = null,
    // On each session of the entry decision schedule, close the position at the next open when the run's research list does
    // not name it for that next session (a fund that dropped out of a ranked list, such as the rotation's top 3).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ExitWhenOffList = false,
    // Volatility unit for initial stop sizing: null or "atr14" uses Wilder ATR(14); "mtr14" uses median of 14 True Ranges
    // (Experiment V2-01). Omitted from serialized definitions when unset so existing strategies keep their content hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? VolatilityUnit = null,
    // Closes open positions before the earnings announcement overnight gap (pre_earnings_exit). Omitted when false to preserve existing hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ExitBeforeEarningsClose = false,
    // Checks initial protective stops intraday on the fill day (Day D+1) in daily backtests to match live bracket protection.
    // Omitted when false to preserve existing baselines and strategy content hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool CheckProtectiveStopsOnFillDay = false,
    // Enables continuous/completed-bar exit when a fresh post-entry adverse news catalyst is confirmed by real price reversal.
    // Omitted when false/null to preserve existing strategy content hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ExitOnAdverseNewsReversal = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? AdverseNewsExitSentimentThreshold = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? AdverseNewsExitLookbackHours = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? AdverseNewsReversalMode = null,
    // Institutional 10-week (50-SMA) floor exit (PDF Figure 6): exits when Close < SMA(50) on volume >= Sma50ExitMinVolumeVs50DayAverage
    // times the mean volume of the prior 50 sessions,
    // or on 2 consecutive closes below SMA(50) when RequireConfirmedSma50Exit is true. Omitted when false/null to preserve existing hashes.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ExitOnCloseBelowSma50 = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RequireConfirmedSma50Exit = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? Sma50ExitMinVolumeVs50DayAverage = null,
    // Stale-trade no-progress exit: closes laggards after StaleTradeMaxHoldBars only if unrealized profit at close is < StaleTradeMinProfitR,
    // allowing true trend leaders to compound beyond 30+ bars. Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? StaleTradeMaxHoldBars = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? StaleTradeMinProfitR = null,
    // Breakeven / profit-protect ratchet: moves stop to entry + BreakevenOffsetR * 1R once peak unrealized profit reaches BreakevenActivationR.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? BreakevenActivationR = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? BreakevenOffsetR = null)
{
    /// <summary>Published rules such as Connors RSI-2 place no protective stop; long-only research backtests size by position notional instead.</summary>
    public const string NoStop = "none";

    /// <summary>No profit-target order; the position leaves only through its technical, time or session exits.</summary>
    public const string NoProfitTarget = "none";

    /// <summary>Wilder ATR(14) initial stop volatility unit (default when <see cref="VolatilityUnit"/> is null).</summary>
    public const string Atr14VolatilityUnit = "atr14";

    /// <summary>Median of 14 completed True Ranges initial stop volatility unit (Experiment V2-01).</summary>
    public const string Mtr14VolatilityUnit = "mtr14";

    /// <summary>Default adverse-news reversal confirmation mode: price below entry or prior bar low (mirrored for shorts).</summary>
    public const string PriceBelowEntryOrPriorLowMode = "price_below_entry_or_prior_low";

    /// <summary>Intraday adverse-news reversal confirmation mode: price below both entry and session VWAP (mirrored for shorts).</summary>
    public const string PriceBelowVwapAndEntryMode = "price_below_vwap_and_entry";

    /// <summary>Default FinBERT sentiment threshold for long adverse-news exits when enabled without an explicit override.</summary>
    public const decimal DefaultAdverseNewsSentimentThreshold = -0.55m;

    /// <summary>Default fresh-news lookback window (hours) for post-entry adverse-news exits.</summary>
    public const decimal DefaultAdverseNewsLookbackHours = 24m;

    /// <summary>True when the strategy places a protective stop order.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasProtectiveStop => !InitialStopMode.Equals(NoStop, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the strategy places a profit-target order.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasProfitTarget => !ProfitTargetMode.Equals(NoProfitTarget, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when initial stop sizing uses MTR-14 instead of Wilder ATR(14).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesMtr14 => VolatilityUnit is not null && VolatilityUnit.Equals(Mtr14VolatilityUnit, StringComparison.OrdinalIgnoreCase);

    /// <summary>Effective FinBERT long sentiment cutoff (&lt;= 0) for adverse-news reversal exits; shorts use its positive mirror.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal EffectiveAdverseNewsSentimentThreshold => AdverseNewsExitSentimentThreshold ?? DefaultAdverseNewsSentimentThreshold;

    /// <summary>Effective post-entry fresh-news lookback window in hours for adverse-news reversal exits.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal EffectiveAdverseNewsLookbackHours => AdverseNewsExitLookbackHours ?? DefaultAdverseNewsLookbackHours;

    /// <summary>Effective normalized price-confirmation mode for adverse-news reversal exits.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveAdverseNewsReversalMode =>
        String.IsNullOrWhiteSpace(AdverseNewsReversalMode)
            ? PriceBelowEntryOrPriorLowMode
            : AdverseNewsReversalMode.Trim().ToLowerInvariant();

    /// <summary>
    /// Returns the indicator volatility unit configured for this strategy's stops and trailing stops
    /// (<c>Mtr14</c> when <see cref="UsesMtr14"/> is true, otherwise Wilder <c>Atr</c>).
    /// </summary>
    public decimal? ResolveVolatilityUnit(TradingFlow.Domain.Market.IndicatorSnapshot snapshot) =>
        UsesMtr14 ? snapshot.Mtr14 : snapshot.Atr;

    /// <summary>Validates <see cref="VolatilityUnit"/> when explicitly specified (must be "atr14" or "mtr14").</summary>
    public void ValidateVolatilityUnit()
    {
        if (VolatilityUnit is null) return;
        var normalized = VolatilityUnit.Trim();
        if (!normalized.Equals(Atr14VolatilityUnit, StringComparison.OrdinalIgnoreCase) &&
            !normalized.Equals(Mtr14VolatilityUnit, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"exit_rules.volatility_unit must be '{Atr14VolatilityUnit}' or '{Mtr14VolatilityUnit}'; got '{VolatilityUnit}'.");
        }
    }

    /// <summary>
    /// Validates optional adverse-news reversal exit thresholds and confirmation mode. Throws <see cref="InvalidOperationException"/>
    /// when a parameter is out of range or supplied while <see cref="ExitOnAdverseNewsReversal"/> is disabled.
    /// </summary>
    public void ValidateAdverseNewsReversal()
    {
        var hasSubOptions = AdverseNewsExitSentimentThreshold is not null ||
            AdverseNewsExitLookbackHours is not null ||
            !String.IsNullOrWhiteSpace(AdverseNewsReversalMode);
        if (!ExitOnAdverseNewsReversal)
        {
            if (hasSubOptions)
            {
                throw new InvalidOperationException(
                    "adverse_news_exit_sentiment_threshold, adverse_news_exit_lookback_hours, and adverse_news_reversal_mode require exit_rules.exit_on_adverse_news_reversal: true.");
            }

            return;
        }

        var threshold = EffectiveAdverseNewsSentimentThreshold;
        if (threshold is < -1m or >= 0m)
        {
            throw new InvalidOperationException(
                $"exit_rules.adverse_news_exit_sentiment_threshold must be in [-1.0, 0.0) (e.g. -0.55); got {threshold}.");
        }

        var lookback = EffectiveAdverseNewsLookbackHours;
        if (lookback <= 0m || lookback > 168m)
        {
            throw new InvalidOperationException(
                $"exit_rules.adverse_news_exit_lookback_hours must be > 0 and <= 168; got {lookback}.");
        }

        var mode = EffectiveAdverseNewsReversalMode;
        if (!mode.Equals(PriceBelowEntryOrPriorLowMode, StringComparison.OrdinalIgnoreCase) &&
            !mode.Equals(PriceBelowVwapAndEntryMode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"exit_rules.adverse_news_reversal_mode must be '{PriceBelowEntryOrPriorLowMode}' or '{PriceBelowVwapAndEntryMode}'; got '{AdverseNewsReversalMode}'.");
        }
    }

    /// <summary>
    /// Validates optional institutional 50-SMA floor, stale-trade no-progress, and breakeven ratchet exit parameters.
    /// Throws <see cref="InvalidOperationException"/> when dependent thresholds are missing or out of range.
    /// </summary>
    public void ValidateWinnerHoldExits(bool allowsShortEntries)
    {
        // The 50-day-average floor exit is evaluated on long positions only; any strategy that can enter short would
        // silently ignore it on those trades, so it is refused there.
        if (allowsShortEntries && ExitOnCloseBelowSma50)
        {
            throw new InvalidOperationException(
                "exit_rules.exit_on_close_below_sma50 applies to long positions only and is not allowed on a strategy that can enter short.");
        }

        if (!ExitOnCloseBelowSma50 && (RequireConfirmedSma50Exit || Sma50ExitMinVolumeVs50DayAverage is not null))
        {
            throw new InvalidOperationException(
                "require_confirmed_sma50_exit and sma50_exit_min_volume_vs_50_day_average require exit_rules.exit_on_close_below_sma50: true.");
        }

        if (Sma50ExitMinVolumeVs50DayAverage is <= 0m or > 10m)
        {
            throw new InvalidOperationException("exit_rules.sma50_exit_min_volume_vs_50_day_average must be in (0, 10].");
        }

        if ((StaleTradeMaxHoldBars is null) != (StaleTradeMinProfitR is null))
        {
            throw new InvalidOperationException(
                "exit_rules.stale_trade_max_hold_bars and exit_rules.stale_trade_min_profit_r must be configured together.");
        }

        if (StaleTradeMaxHoldBars is < 1 or > 500)
        {
            throw new InvalidOperationException("exit_rules.stale_trade_max_hold_bars must be between 1 and 500.");
        }

        if (StaleTradeMinProfitR is < -5m or > 20m)
        {
            throw new InvalidOperationException("exit_rules.stale_trade_min_profit_r must be between -5.0 and 20.0.");
        }

        if (BreakevenOffsetR is not null && BreakevenActivationR is null)
        {
            throw new InvalidOperationException("exit_rules.breakeven_offset_r requires exit_rules.breakeven_activation_r.");
        }

        if (BreakevenActivationR is <= 0m or > 20m)
        {
            throw new InvalidOperationException("exit_rules.breakeven_activation_r must be in (0, 20].");
        }

        if (BreakevenOffsetR is < 0m or >= 5m ||
            (BreakevenActivationR is { } actR && (BreakevenOffsetR ?? 0.05m) >= actR))
        {
            throw new InvalidOperationException(
                "exit_rules.breakeven_offset_r (or its default 0.05R) must be >= 0 and strictly less than breakeven_activation_r.");
        }
    }
}

public sealed record ConfluenceRules(
    bool Enabled,
    string Timeframe,
    int EmaPeriod,
    string MacdFilter);


public sealed record ExecutionRules(
    string Timeframe,
    decimal SlippageBps,
    ExecutionConfirmationRules? Confirmation = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? OpeningGapPolicy = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    EntryWindowRules? EntryWindow = null,
    // Annualized short-borrow cost charged in backtest portfolio accounting (entryNotional * aprPct / 100 * max(1, daysHeld) / 365).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? ShortBorrowAprPct = null,
    // SEC Rule 201 short-sale circuit breaker: refuses next-open short entry when bar D's low or D+1 open drops >= 10% from prior close.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool EnforceSecRule201 = false,
    // Optional opening-gap entry guard thresholds expressed in multiples of planned 1R (|planningPrice - initialStopPrice|).
    // Omitted when null so existing strategy content hashes and legacy behavior remain unchanged.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxChaseOpenGapR = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxAdverseOpenGapR = null,
    // Entry by a stop order on the next day with its own targets; the daily backtest applies it, paper and live refuse it. Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] NextDayStopOrderRules? NextDayStopOrder = null)
{
    /// <summary>Validates optional opening-gap entry guard thresholds (must be strictly positive when specified).</summary>
    public void ValidateOpeningGapGuards()
    {
        if (MaxChaseOpenGapR is <= 0m)
        {
            throw new InvalidOperationException(
                $"execution.max_chase_open_gap_r must be strictly positive when specified; got {MaxChaseOpenGapR}.");
        }

        if (MaxAdverseOpenGapR is <= 0m)
        {
            throw new InvalidOperationException(
                $"execution.max_adverse_open_gap_r must be strictly positive when specified; got {MaxAdverseOpenGapR}.");
        }
    }
    /// <summary>Plan from the prior close, keep a trade that opens beyond its stop, and exit it at the next eligible open.</summary>
    public const string KeepAndExitNextOpen = "keep_and_exit_next_open";

    /// <summary>Admission timing for daily strategies that keep opening gaps; otherwise identical to the next-slice market-exit timing.</summary>
    public const string KeptGapTimingPolicy = "prior-close-plan-next-open-fill-kept-gap-exits-v4";

    /// <summary>
    /// The same kept-gap timing on as-traded (unadjusted) Alpaca SIP daily bars, for whole-market research screens whose
    /// stock-days with a split in the look-back are left out. Accepts raw bars only; adjusted bars stay with the policy above.
    /// </summary>
    public const string KeptGapAsTradedTimingPolicy = "prior-close-plan-next-open-fill-kept-gap-exits-as-traded-v1";

    /// <summary>
    /// Decision-hour timing on as-traded bars (approved 12 November 2026): each session's daily rules are evaluated on the
    /// prior completed daily closes plus the 15:00 New York hourly close standing in for that day's close, and entries and
    /// exits fill in the 15:00-16:00 hourly bar (on a half day, the last hourly bar before the early close). Implemented for
    /// backtests (BacktestRunner.DecisionHour.cs); the paper/live runner does not yet decide at the decision hour.
    /// </summary>
    public const string DecisionHourAsTradedTimingPolicy = "decision-hour-close-last-hour-fill-as-traded-v1";

    /// <summary>The bar timeframe decision-hour orders fill on and their stops and targets are checked on.</summary>
    public const string DecisionHourFillTimeframe = "1h";

    /// <summary>
    /// True for the timings that read as-traded (unadjusted) daily bars in whole-market research screens: their holdings are
    /// closed before a split's ex-date and their screens must leave out stock-days with a split in the look-back.
    /// </summary>
    public static bool IsAsTradedResearchTiming(string policy) =>
        policy is KeptGapAsTradedTimingPolicy or DecisionHourAsTradedTimingPolicy or OpeningRangeBreakoutRules.AsTradedExecutionTimingPolicy;

    public ExecutionConfirmationRules EffectiveConfirmation =>
        Confirmation ?? ExecutionConfirmationRules.Disabled;

    public bool KeepsOpeningGaps() => OpeningGapPolicy == KeepAndExitNextOpen;
}

/// <summary>Explicit, immutable command deadline; never an implied permission to trade a strategy.</summary>
public sealed record EntryWindowRules(string Policy, int Version, int GraceSeconds)
{
    public const string NextRegularOpen = "next_regular_open_window";

    // Reject unknown versions and non-daily/extended setups instead of silently choosing another clock.
    public void Validate(StrategyDefinition strategy)
    {
        if (Policy != NextRegularOpen || Version != 1 || GraceSeconds <= 0 || GraceSeconds > 86400 ||
            strategy.Timeframe != "1d" || strategy.Session.IsContinuousMarket || strategy.Session.UseExtendedHours)
            throw new InvalidOperationException("Entry window requires next_regular_open_window version 1, a positive grace of at most one day and a regular-session daily setup.");
    }
}

/// <summary>
/// Defines the completed execution-timeframe evidence required after a setup
/// becomes available. A confirming bar is evidence only; backtests fill on the
/// next eligible bar and live trading can route only after this bar has closed.
/// </summary>
public sealed record ExecutionConfirmationRules(
    bool Enabled,
    int MaxBarsAfterSetup,
    string PriceFilter,
    string TrendFilter,
    string MomentumFilter,
    decimal? MinCloseLocationValue = null,
    decimal? MaxCloseLocationValue = null)
{
    public static ExecutionConfirmationRules Disabled { get; } =
        new(false, 0, "none", "none", "none");

    public const string NoFilter = "none";
    public const string CloseAboveSetupClose = "close_above_setup_close";
    public const string CloseBelowSetupClose = "close_below_setup_close";
    public const string CloseAbovePreviousHigh = "close_above_previous_high";
    public const string CloseBelowPreviousLow = "close_below_previous_low";
    public const string Ema10AboveEma20 = "ema10_above_ema20";
    public const string Ema10BelowEma20 = "ema10_below_ema20";
    public const string MacdHistogramPositive = "macd_histogram_positive";
    public const string MacdHistogramNegative = "macd_histogram_negative";
}

public sealed record SessionRules(
    string ExchangeTimezone,
    int QuietMinutesAfterOpen,
    int CloseBufferMinutes,
    int FridayCloseBufferMinutes,
    bool IsContinuousMarket = false,
    bool UseExtendedHours = false);
