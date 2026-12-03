using TradingFlow.Domain.Market;
using TradingFlow.Engine.Market;
using System.Collections;

namespace TradingFlow.Backtesting;

public static class CatalystSnapshotAttacher
{
    // Use the last article actually available at this close; stable equal-clock ties follow the existing source order.
    internal static IndicatorSnapshot WithLatest(IndicatorSnapshot snapshot, CatalystEvent? latest)
        => latest is not null && latest.Timestamp >= snapshot.Timestamp.AddDays(-3)
            ? snapshot with { Catalyst = latest } : snapshot;

    public static void AttachToSnapshots(
        IList<IndicatorSnapshot> snapshots,
        IReadOnlyList<CatalystEvent> catalysts,
        CancellationToken cancellationToken)
    {
        if (snapshots.Count == 0 || catalysts.Count == 0)
        {
            return;
        }

        var orderedCatalysts = catalysts
            .OrderBy(catalyst => catalyst.DecisionAvailableAt ?? catalyst.Timestamp)
            .ToArray();
        var catalystIndex = 0;
        CatalystEvent? latestCatalyst = null;

        for (var snapshotIndex = 0; snapshotIndex < snapshots.Count; snapshotIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = snapshots[snapshotIndex];
            var snapshotEndTime = snapshot.Timestamp.Add(TimeframeParser.Parse(snapshot.Timeframe));

            while (catalystIndex < orderedCatalysts.Length &&
                   (orderedCatalysts[catalystIndex].DecisionAvailableAt ?? orderedCatalysts[catalystIndex].Timestamp) <= snapshotEndTime)
            {
                latestCatalyst = orderedCatalysts[catalystIndex];
                catalystIndex++;
            }

            snapshots[snapshotIndex] = WithLatest(snapshot, latestCatalyst);
        }
    }
}

/// <summary>Shares one news lookup across books. Snapshot views keep the original disk windows and enrich only requested bars.</summary>
internal sealed class HistoricalCatalystView(Func<DateTimeOffset, CatalystEvent?> latestAt)
{
    // Return a random-access projection without loading the underlying indicator history.
    internal IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> Attach(
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> series, CancellationToken token) =>
        series.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<IndicatorSnapshot>)
            new View(pair.Value, TimeframeParser.Parse(pair.Key), latestAt, token), StringComparer.OrdinalIgnoreCase);

    private sealed class View(IReadOnlyList<IndicatorSnapshot> original, TimeSpan interval,
        Func<DateTimeOffset, CatalystEvent?> latestAt, CancellationToken token) : IReadOnlyList<IndicatorSnapshot>
    {
        public int Count => original.Count;
        public IndicatorSnapshot this[int index] => Enrich(original[index]);

        // Keep the original close cutoff, including when a later release or revision was received during the interval.
        private IndicatorSnapshot Enrich(IndicatorSnapshot snapshot)
        {
            token.ThrowIfCancellationRequested();
            return CatalystSnapshotAttacher.WithLatest(snapshot, latestAt(snapshot.Timestamp.Add(interval)));
        }

        // Delegate sequential reads to the backing series so its bounded streaming cursor remains effective.
        public IEnumerator<IndicatorSnapshot> GetEnumerator()
        {
            foreach (var snapshot in original) yield return Enrich(snapshot);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
