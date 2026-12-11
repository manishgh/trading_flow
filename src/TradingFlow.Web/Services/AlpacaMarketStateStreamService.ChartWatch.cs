using TradingFlow.Alpaca;
using TradingFlow.Web.Services.Charts;

namespace TradingFlow.Web.Services;

/// <summary>
/// Bounded live SIP bar/trade membership for actively viewed intraday charts.
/// Shares the single fenced Alpaca SIP socket via a dedicated scope with a short linger window so
/// switching between Desk stocks does not churn upstream subscriptions or starve execution scopes.
/// </summary>
public sealed partial class AlpacaMarketStateStreamService : IChartLiveSubscriptions
{
    private static readonly Guid ChartWatchScope =
        Guid.Parse("d49a6e82-51f4-4c6f-9b0a-3a9f74e8c215");
    private static readonly TimeSpan ChartWatchLinger = TimeSpan.FromMinutes(2);
    internal const int MaximumChartWatchSymbols = 12;

    private readonly Dictionary<Guid, string> chartWatches = [];
    private readonly Dictionary<string, DateTimeOffset> chartWatchLinger = new(StringComparer.OrdinalIgnoreCase);

    public async Task AcquireChartWatchAsync(Guid watchId, string symbol, CancellationToken cancellationToken)
    {
        // Alpaca's SIP WebSocket expects provider share-class notation (e.g. BRK.B) on subscribe/ack.
        var providerSymbol = AlpacaSymbolMapper.ToProviderSymbol(Normalize(symbol));
        await scopeGate.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow();
            var dirty = PruneExpiredChartLingerCore(now);

            if (chartWatches.TryGetValue(watchId, out var existing))
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(existing, providerSymbol))
                {
                    if (dirty) SyncChartWatchScopeCore();
                    return;
                }

                chartWatches.Remove(watchId);
                if (!IsHeldByOtherChartWatchCore(existing))
                {
                    chartWatchLinger[existing] = now + ChartWatchLinger;
                }
                dirty = true;
            }

            if (TryAdmitChartWatchCore(providerSymbol, ref dirty))
            {
                if (chartWatchLinger.Remove(providerSymbol))
                {
                    dirty = true;
                }
                chartWatches[watchId] = providerSymbol;
                dirty = true;
            }

            if (dirty)
            {
                SyncChartWatchScopeCore();
            }
        }
        finally
        {
            scopeGate.Release();
        }
    }

    public async Task ReleaseChartWatchAsync(Guid watchId, CancellationToken cancellationToken)
    {
        await scopeGate.WaitAsync(cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow();
            var dirty = PruneExpiredChartLingerCore(now);

            if (chartWatches.Remove(watchId, out var released))
            {
                if (!IsHeldByOtherChartWatchCore(released))
                {
                    chartWatchLinger[released] = now + ChartWatchLinger;
                }
                dirty = true;
            }

            if (dirty)
            {
                SyncChartWatchScopeCore();
            }
        }
        finally
        {
            scopeGate.Release();
        }
    }

    // Called from the lease-renewal timer so unviewed chart symbols are cleanly unsubscribed once linger expires.
    internal async Task PruneExpiredChartWatchesAsync(CancellationToken cancellationToken)
    {
        await scopeGate.WaitAsync(cancellationToken);
        try
        {
            if (PruneExpiredChartLingerCore(timeProvider.GetUtcNow()))
            {
                SyncChartWatchScopeCore();
            }
        }
        finally
        {
            scopeGate.Release();
        }
    }

    // Called under scopeGate. Counts only chart-exclusive symbols against MaximumChartWatchSymbols so execution-owned
    // symbols never consume chart watch capacity.
    private bool TryAdmitChartWatchCore(string providerSymbol, ref bool dirty)
    {
        var chartUnion = BuildChartWatchUnionCore();
        if (chartUnion.Contains(providerSymbol) || IsInNonChartScopeCore(providerSymbol))
        {
            return true;
        }

        var exclusiveCount = chartUnion.Count(symbol => !IsInNonChartScopeCore(symbol));
        while (exclusiveCount >= MaximumChartWatchSymbols)
        {
            var evictable = chartWatchLinger
                .Where(pair => !IsInNonChartScopeCore(pair.Key))
                .OrderBy(pair => pair.Value)
                .FirstOrDefault();
            if (String.IsNullOrEmpty(evictable.Key))
            {
                return false;
            }

            chartWatchLinger.Remove(evictable.Key);
            exclusiveCount--;
            dirty = true;
        }

        return true;
    }

    // Called under scopeGate. Matches either provider (BRK.B) or canonical (BRK-B) form in non-chart scopes.
    private bool IsInNonChartScopeCore(string providerSymbol)
    {
        var canonical = AlpacaSymbolMapper.ToCanonicalSymbol(providerSymbol);
        return symbolsByScope.Any(pair => pair.Key != ChartWatchScope &&
            (pair.Value.Contains(providerSymbol) || pair.Value.Contains(canonical)));
    }

    // Called under scopeGate.
    private bool IsHeldByOtherChartWatchCore(string symbol) =>
        chartWatches.Values.Any(active => StringComparer.OrdinalIgnoreCase.Equals(active, symbol));

    // Called under scopeGate.
    private bool PruneExpiredChartLingerCore(DateTimeOffset now)
    {
        var expired = chartWatchLinger.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray();
        foreach (var symbol in expired)
        {
            chartWatchLinger.Remove(symbol);
        }

        return expired.Length > 0;
    }

    // Called under scopeGate.
    private HashSet<string> BuildChartWatchUnionCore()
    {
        var union = new HashSet<string>(chartWatches.Values, StringComparer.OrdinalIgnoreCase);
        union.UnionWith(chartWatchLinger.Keys);
        return union;
    }

    // Called under scopeGate.
    private void SyncChartWatchScopeCore()
    {
        var desired = BuildChartWatchUnionCore();
        if (desired.Count == 0)
        {
            var before = UnionSymbols();
            if (symbolsByScope.Remove(ChartWatchScope) && !before.SetEquals(UnionSymbols()))
            {
                subscriptionChanges.Writer.TryWrite(true);
            }
            return;
        }

        _ = ApplyScope(ChartWatchScope, desired);
    }
}
