using TradingFlow.Engine.Regime;

namespace TradingFlow.Engine.Abstractions;

/// <summary>
/// Live source of published daily VIX closes (paper trading and the Desk read FRED's latest file, and Cboe's for days FRED does not have yet). A failed read throws;
/// callers refuse the entry as <see cref="VixRegime.LookupFailedReason"/>. Backtests never use this: they read the frozen copy
/// published with their research screen.
/// </summary>
public interface IVixCloseSource
{
    /// <summary>The published closes as currently known, including the most recent sessions.</summary>
    Task<VixCloseSeries> LoadLatestAsync(CancellationToken cancellationToken);

    /// <summary>The published closes since <paramref name="from"/>, for checks of earlier days. A source without history returns what it has.</summary>
    Task<VixCloseSeries> LoadSinceAsync(DateOnly from, CancellationToken cancellationToken) => LoadLatestAsync(cancellationToken);
}
