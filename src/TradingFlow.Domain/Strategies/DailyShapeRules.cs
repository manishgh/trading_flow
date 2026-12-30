namespace TradingFlow.Domain.Strategies;

/// <summary>
/// Optional rules about one finished day and its last weeks: volume in shares, distance from the 10-day average, rising closes, the day's range
/// and the distance from the 20-day high. A rule that is null is off. All limits are inclusive, and the day itself is part of every 20-day value.
/// </summary>
public sealed record DailyShapeRules(
    decimal? MinAverageVolume = null,
    decimal? MinVolumeVsAverage = null,
    string ExtensionFrom = DailyShapeRules.Close,
    decimal? MinExtensionAtr = null,
    decimal? MaxExtensionAtr = null,
    int? MinRisingCloses = null,
    decimal? MaxRangeAtr = null,
    decimal? MinCloseVsHighPct = null)
{
    /// <summary>The distance from the average is measured from the day's close.</summary>
    public const string Close = "close";
    /// <summary>The distance from the average is measured from the day's highest price.</summary>
    public const string High = "high";
    /// <summary>The days of the average volume and of the highest price.</summary>
    public const int Days = 20;

    /// <summary>Whether the 10-day average is needed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesExtension => MinExtensionAtr is not null || MaxExtensionAtr is not null;

    /// <summary>Refuses limits that cannot be meant, and a block without any rule.</summary>
    public void Validate(StrategyDefinition strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (!strategy.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("entry_rules.daily_shape needs a strategy on daily candles.");
        if (ExtensionFrom is not (Close or High)) throw new InvalidOperationException($"entry_rules.daily_shape.extension_from must be {Close} or {High}.");
        if (MinAverageVolume is <= 0m || MinVolumeVsAverage is <= 0m || MaxRangeAtr is <= 0m || MinCloseVsHighPct is <= 0m or > 100m || MinRisingCloses is < 1 or >= Days ||
            MinExtensionAtr >= MaxExtensionAtr)
            throw new InvalidOperationException("entry_rules.daily_shape has a limit outside its possible range.");
        if (MinAverageVolume is null && MinVolumeVsAverage is null && !UsesExtension && MinRisingCloses is null && MaxRangeAtr is null && MinCloseVsHighPct is null)
            throw new InvalidOperationException("entry_rules.daily_shape has no rule.");
    }
}

/// <summary>The measured values for <see cref="DailyShapeRules"/>; a value is null when there are not enough days for it.</summary>
public sealed record DailyShape(decimal? AverageVolume, decimal? VolumeVsAverage, decimal? ExtensionAtr, int RisingCloses, decimal? RangeAtr, decimal? CloseVsHighPct);
