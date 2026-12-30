namespace TradingFlow.Domain.Research;

/// <summary>Flows the verified research cutoff through nested preparation and parallel catalog reads in one execution.</summary>
public static class ResearchObservationBoundary
{
    private static readonly AsyncLocal<DateTimeOffset?> ActiveCutoff = new();

    public static DateTimeOffset? Current => ActiveCutoff.Value;

    /// <summary>Protects the earlier cutoff when a nested preparation uses a narrower development window.</summary>
    public static IDisposable Enter(DateTimeOffset? cutoff)
    {
        var previous = ActiveCutoff.Value;
        if (cutoff is not null && (previous is null || cutoff < previous)) ActiveCutoff.Value = cutoff;
        return new Scope(previous);
    }

    private sealed class Scope(DateTimeOffset? previous) : IDisposable
    {
        /// <summary>Restores the caller's observation boundary even when execution fails or is cancelled.</summary>
        public void Dispose() => ActiveCutoff.Value = previous;
    }
}
