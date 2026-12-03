namespace TradingFlow.Domain.Strategies;

/// <summary>Optional calculation history settings; absence preserves historical canonical strategy documents.</summary>
public sealed record StrategyDependencySettings(int? IndicatorWarmupBars = null,
    int RelativeVolumeLookbackSessions = 20, int RelativeVolumeMinimumValidSamples = 20)
{
    // Refuse invalid history before constructing a shared calculation state or reading market data.
    public void Validate()
    {
        if (IndicatorWarmupBars is < 1 or > 100000 || RelativeVolumeLookbackSessions is < 1 or > 5000 ||
            RelativeVolumeMinimumValidSamples < 1 || RelativeVolumeMinimumValidSamples > RelativeVolumeLookbackSessions)
            throw new InvalidDataException("Strategy dependencies require positive indicator bars (at most 100000), RVOL sessions (at most 5000), and minimum samples no greater than the RVOL lookback.");
    }
}
