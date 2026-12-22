namespace TradingFlow.Domain.Market;

public sealed record IndicatorSnapshot(
    string Ticker,
    DateTimeOffset Timestamp,
    string Timeframe,
    decimal CurrentPrice,
    decimal CurrentVolume,
    decimal? Vwap,
    decimal? Rsi,
    decimal? Atr,
    decimal? Ema20,
    decimal? Ema50,
    decimal? Ema200,
    decimal? BollingerMiddle,
    decimal? BollingerUpper,
    decimal? BollingerLower,
    decimal? RelativeVolume,
    decimal? MacdLine,
    decimal? MacdSignal,
    decimal? MacdHistogram,
    CatalystEvent? Catalyst = null,
    decimal? Sma10 = null,
    decimal? Sma20 = null,
    decimal? Sma50 = null,
    decimal? SlotRelativeVolume = null,
    decimal? Ema10 = null,
    decimal? SlotMedianVolume = null,
    decimal? CumulativeSameTimeMedianVolume = null,
    int RelativeVolumeSampleCount = 0,
    decimal? Sma150 = null,
    decimal? Sma200 = null,
    decimal? Ema5 = null,
    decimal? Adx = null,
    decimal? Obv = null,
    // Short-period RSI (Connors RSI(2)) for the mean-reversion archetype's oversold stretch gate.
    decimal? Rsi2 = null,
    int SlotRelativeVolumeSampleCount = 0,
    string? MarketEvidenceProfileVersion = null,
    string? RelativeVolumeCohort = null,
    int RelativeVolumeMinimumSamples = 0,
    string? DataFeed = null,
    string? AdjustmentPolicy = null,
    string? MarketEvidenceReliability = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? Sma5 = null,
    // 21-session EMA (used by 21-EMA trend pullback / rejection and parabolic exhaustion setups); omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? Ema21 = null,
    // Median of the 14 completed True Ranges ending on this bar (Experiment V2-01 volatility unit); null until 14 completed True Ranges exist.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? Mtr14 = null,
    // Maximum of those 14 completed True Ranges, used to classify gap-inflated setups (MaxTr14 > 3 * Mtr14).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? MaxTr14 = null,
    // A later receipt can delay the entire dependent prefix beyond the normal candle close.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AvailableAtUtc = null,
    // Mean volume of the 50 completed bars before this one (this bar excluded); null until 50 earlier bars exist.
    // Used by the 50-day-average floor exit's heavy-volume test.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? AverageVolume50 = null);
