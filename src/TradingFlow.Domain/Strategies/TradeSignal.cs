using TradingFlow.Domain.Market;

namespace TradingFlow.Domain.Strategies;

public sealed record TradeSignal(
    string Ticker,
    DateTimeOffset Timestamp,
    string Timeframe,
    decimal CurrentPrice,
    decimal CurrentVolume,
    decimal CurrentRsi,
    decimal CurrentAtr,
    bool IsAboveVwap,
    bool IsVwapPullback,
    bool IsVwapReclaim,
    bool IsVwapRejection,
    bool IsEma20Pullback,
    bool IsRecentHighBreakout,
    bool IsRecentLowBreakdown,
    bool IsVolatilityContraction,
    bool IsPriceAboveEma20,
    bool IsPriceAboveEma50,
    bool IsEma20AboveEma50,
    decimal? VwapExtensionAtr,
    bool IsAboveBollingerMiddle,
    bool IsMacdHistogramPositive,
    bool IsMacdNotBearish,
    decimal? PriceLogSlope = null,
    decimal? PriceLogR2 = null,
    decimal? VolumeLogSlope = null,
    decimal? VolumeLogR2 = null,
    decimal? CloseLocationValue = null,
    CatalystEvent? Catalyst = null,
    decimal? CatalystAgeHours = null,
    decimal? CatalystPriceMovePct = null,
    decimal? SignalBarMidpoint = null,
    decimal? BollingerPosition = null,
    decimal? BollingerWidthPct = null,
    bool IsPriceAboveSma10 = false,
    bool IsPriceAboveSma20 = false,
    bool IsPriceAboveSma50 = false,
    bool IsSma10AboveSma20 = false,
    bool IsSma20AboveSma50 = false,
    decimal? AnchoredVwap = null,
    decimal? AnchoredVwapExtensionAtr = null,
    bool IsAboveAnchoredVwap = false,
    bool IsBelowAnchoredVwap = false,
    decimal? ShortAnchoredVwap = null,
    decimal? ShortAnchoredVwapExtensionAtr = null,
    bool IsBelowShortAnchoredVwap = false,
    bool IsPriceAboveEma10 = false,
    bool IsEma10AboveEma20 = false,
    decimal? GapUpPct = null,
    decimal? PriceVs52WeekLowPct = null,
    decimal? PriceVs52WeekHighPct = null,
    bool IsPriceAboveSma150 = false,
    bool IsPriceAboveSma200 = false,
    bool IsSma50AboveSma150 = false,
    bool IsSma150AboveSma200 = false,
    bool IsPriceAboveEma5 = false,
    decimal? SlotRelativeVolume = null,
    bool IsVolumeSmaRising = false,
    decimal? VolumeSma = null,
    decimal? PreviousVolumeSma = null,
    decimal? VolumeSmaRisePct = null,
    int? CatalystAgeBars = null,
    decimal? CurrentAdx = null,
    decimal? PreviousAdx = null,
    bool IsAdxRising = false,
    decimal? CurrentObv = null,
    decimal? PreviousObv = null,
    bool IsObvRising = false,
    decimal? ObvChange = null,
    decimal? MacdHistogram = null,
    decimal? PriorEntryGainPct = null,
    // Archetype C (mean reversion in uptrend): a recent oversold "stretch" resolved by today's first
    // close back above the prior day's high. StretchLow feeds the swing-low stop.
    bool IsMeanReversionReclaim = false,
    decimal? ReversionStretchLow = null,
    decimal? CurrentRsi2 = null,
    decimal? SetupStructuralStopPrice = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsSma200Rising = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? BreakoutVolumeVs50DayAverage = null,
    // Rank (0-1) of the previous session's Bollinger band width among the strategy's look-back widths; null when not requested.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? PriorBollingerWidthPercentile = null,
    // Strategy-owned 20-session ADR% and average dollar volume (populated when configured on EntryRules); omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? AverageRangePct = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? AverageDollarVolume = null,
    // True when SMA(50) on bar D exceeds SMA(50) Sma50RisingLookbackBars sessions earlier; omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsSma50Rising = false,
    // True when setup_type ema21_pullback_reclaim triggered on bar D; omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsEma21PullbackReclaim = false,
    // Concrete reason when ema21_pullback_reclaim did not trigger, for audit diagnostics; omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Ema21PullbackRejectionDetail = null,
    // True when setup_type vcp_contraction_breakout triggered on bar D; omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsVcpContractionBreakout = false,
    // Concrete reason when vcp_contraction_breakout did not trigger, for audit diagnostics; omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? VcpContractionRejectionDetail = null,
    // Median of the 14 completed True Ranges ending on bar D (populated when ExitRules uses mtr14); omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? CurrentMtr14 = null,
    // ATR-normalized opening gap (Open_D - Close_{D-1}) / ATR(14)_{D-1}; omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? GapUpAtr = null,
    // Daily sub-session 5-minute opening-range confirmation evidence (populated when EntryRules.OpeningRangeMinutes > 0).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? OpeningRangeHigh = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? OpeningRangeLow = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? OpeningVolume = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? OpeningRelativeVolume = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? SessionVwap = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? OpeningStayedAtOrBelowVwap = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OpeningRangeRejectionDetail = null,
    // Tier-1 catalyst window evaluation outcome (populated when EntryRules.AllowedCatalystCategories is configured).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? MatchedCatalystCategory = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CatalystCategoryRejectionDetail = null,
    // SEC Rule 201 short-sale circuit breaker: true when bar D's low dropped >= 10% from prior close (active through D+1).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsSecRule201Triggered = false,
    // ATR-normalized opening gap down (Close_{D-1} - Open_D) / ATR(14)_{D-1}; omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? GapDownAtr = null,
    // True when Close_D < SMA(50)_D (populated when RequirePriceBelowSma50ForShort is true); omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsPriceBelowSma50 = false,
    // True when SMA(50)_D < SMA(50)_{D - Sma50FallingLookbackBars}; omitted when false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsSma50Falling = false,
    // Resolved entry relative volume (cumulative or slot per MinVolumeSpikeSource) for shared portfolio candidate ranking; omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? RelativeVolume = null,
    // Point-in-time upcoming earnings proximity context (populated when strategy configures earnings rules); omitted when null/false.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? UpcomingEarningsDaysAway = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateOnly? UpcomingEarningsReportDate = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TradingFlow.Domain.Earnings.EarningsReleaseWindow? UpcomingEarningsReleaseWindow = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool EarningsScheduleUnavailable = false,
    // O'Neil CAN SLIM base breakout audit fields and VCP/O'Neil pivot metadata; omitted when false/null. VCP breakout signals (v1 included) now carry the pivot fields; they are audit evidence only and change no decision.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool IsOneilBaseBreakout = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OneilBasePattern = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OneilBaseRejectionDetail = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? SetupPivotPrice = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? SetupPivotExtensionPct = null,
    // Measured values for EntryRules.DailyShape; omitted when the strategy does not use them.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DailyShape? DailyShape = null);
