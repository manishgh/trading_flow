using TradingFlow.Data.Candles;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    private readonly List<RollingCandleSeriesStore> ownedRollingInputs = new();
    internal bool UseReferenceExecutionInputs { get; init; }
    internal bool CompactIntradayAudit { get; init; }
    internal bool UseDiskIndicatorProjectionCache { get; init; } = true;
    internal BacktestReplayMetrics? ReplayMetrics { get; init; }

    // Admit canonical candles once on disk for every native signal, execution and resampling consumer.
    private IRollingCandleSeriesStore? CreateRollingExecutionInputs()
    {
        if (UseReferenceExecutionInputs || _transientArtifactRoot is null)
            return null;
        var store = new RollingCandleSeriesStore(Path.Combine(_transientArtifactRoot, "candles", "rolling-input-" + Guid.NewGuid().ToString("N") + ".sqlite"));
        ownedRollingInputs.Add(store);
        return store;
    }

    // Release bounded read windows and owned SQLite handles only after all warmup, strategy and portfolio consumers finish.
    internal void ReleaseRollingExecutionInputs()
    {
        foreach (var store in ownedRollingInputs) store.Dispose();
        ownedRollingInputs.Clear();
        foreach (var store in ownedIndicatorProjections) store.Dispose();
        ownedIndicatorProjections.Clear();
        preparedStrategySnapshots.Clear();
    }
}
