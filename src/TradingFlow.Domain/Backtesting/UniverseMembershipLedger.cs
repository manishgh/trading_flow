using System.Collections.ObjectModel;

namespace TradingFlow.Domain.Backtesting;

/// <summary>
/// Immutable point-in-time ledger containing provider snapshots and every daily membership
/// decision derived from them. A missing or dangling snapshot is rejected at construction.
/// </summary>
public sealed class UniverseMembershipLedger
{
    private readonly IReadOnlyDictionary<UniverseSnapshotReference, UniverseProviderSnapshot> snapshotsByReference;

    public UniverseMembershipLedger(
        IEnumerable<UniverseProviderSnapshot> snapshots,
        IEnumerable<UniverseMembershipDecision> decisions)
    {
        var snapshotArray = (snapshots ?? throw new ArgumentNullException(nameof(snapshots))).ToArray();
        var snapshotMap = new Dictionary<UniverseSnapshotReference, UniverseProviderSnapshot>();
        foreach (var snapshot in snapshotArray)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (!snapshotMap.TryAdd(snapshot.Reference, snapshot))
            {
                throw new ArgumentException(
                    $"Duplicate universe snapshot '{snapshot.Reference.ProviderName}' for {snapshot.Reference.EffectiveSessionDate}.",
                    nameof(snapshots));
            }
        }

        var decisionArray = (decisions ?? throw new ArgumentNullException(nameof(decisions))).ToArray();
        var decisionKeys = new HashSet<(DateOnly SessionDate, string Symbol)>();
        foreach (var decision in decisionArray)
        {
            ArgumentNullException.ThrowIfNull(decision);
            if (!snapshotMap.ContainsKey(decision.SourceSnapshot))
            {
                throw new ArgumentException(
                    $"Membership decision for {decision.Security.Symbol} references an unknown provider snapshot.",
                    nameof(decisions));
            }

            var key = (decision.SessionDate, decision.Security.Symbol.ToUpperInvariant());
            if (!decisionKeys.Add(key))
            {
                throw new ArgumentException(
                    $"Duplicate membership decision for {decision.Security.Symbol} on {decision.SessionDate}.",
                    nameof(decisions));
            }
        }

        Snapshots = new ReadOnlyCollection<UniverseProviderSnapshot>(snapshotArray);
        Decisions = new ReadOnlyCollection<UniverseMembershipDecision>(decisionArray);
        snapshotsByReference = new ReadOnlyDictionary<UniverseSnapshotReference, UniverseProviderSnapshot>(snapshotMap);
    }

    public IReadOnlyList<UniverseProviderSnapshot> Snapshots { get; }

    public IReadOnlyList<UniverseMembershipDecision> Decisions { get; }

    public bool TryGetSnapshot(
        UniverseSnapshotReference reference,
        out UniverseProviderSnapshot snapshot) =>
        snapshotsByReference.TryGetValue(reference, out snapshot!);

    public IReadOnlyList<UniverseMembershipDecision> GetSessionDecisions(DateOnly sessionDate) =>
        Decisions
            .Where(decision => decision.SessionDate == sessionDate)
            .OrderBy(decision => decision.Rank ?? int.MaxValue)
            .ThenBy(decision => decision.Security.Symbol, StringComparer.Ordinal)
            .ToArray();
}
