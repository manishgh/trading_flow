using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

namespace TradingFlow.Backtesting;

/// <summary>Flows accepted diagnostic facts through the normal runner and retains proof that its real preparation completed.</summary>
public sealed class RetrospectiveWishlistExecution : IDisposable
{
    private static readonly AsyncLocal<RetrospectiveWishlistExecution?> Active = new();
    private readonly RetrospectiveWishlistExecution? previous;
    private PreparedMarketDataSummary? verified;
    public static RetrospectiveWishlistExecution? Current => Active.Value;
    public RetrospectiveWishlistAdmission Admission { get; }

    /// <summary>Enters only after the registry verifies an exact worker binding.</summary>
    private RetrospectiveWishlistExecution(RetrospectiveWishlistAdmission admission)
    { previous = Active.Value; Admission = admission; Active.Value = this; }

    /// <summary>Leaves the ordinary frozen/replay path unchanged when no retrospective authority is present.</summary>
    public static RetrospectiveWishlistExecution? Enter(RetrospectiveWishlistAdmission? admission) => admission is null ? null : new(admission);

    /// <summary>Records the real preparation service's verified leased snapshot; summaries alone cannot authorize simulation.</summary>
    internal void RecordVerifiedPreparation(PreparedMarketDataHandle handle)
    {
        var summary = handle.Summary;
        _ = ResearchStartIdentity.RequireSha256(summary.SnapshotSha256);
        if (summary.EndUtc > Admission.ObservationCutoffUtc || summary.StartUtc >= summary.EndUtc)
            throw new InvalidDataException("Prepared retrospective data exceeds the approved observation cutoff or has an empty range.");
        if (verified is not null && verified.SnapshotSha256 != summary.SnapshotSha256)
            throw new InvalidDataException("The retrospective execution changed its verified snapshot.");
        verified = summary;
    }

    /// <summary>Requires real preparation and exact result identity before returning the durable retrospective warning.</summary>
    public RetrospectiveWishlistProvenance RequireResult(PreparedMarketDataSummary? summary)
    {
        if (verified is null || summary is null || verified.SnapshotSha256 != summary.SnapshotSha256)
            throw new InvalidDataException("Retrospective wishlist simulation requires the real hash-verified prepared market-data snapshot.");
        return new(Admission.PlanSha256, Admission.ReviewReference, Admission.ObservationCutoffUtc, Admission.UniverseSnapshotId,
            verified.SnapshotSha256, "Retrospective wishlist membership; market datasets were not frozen at plan admission. Prepared source bytes and receipts were verified before simulation. Research only; no historical membership or trading approval.");
    }

    /// <summary>Restores any enclosing execution after success, failure or cancellation.</summary>
    public void Dispose() => Active.Value = previous;
}
