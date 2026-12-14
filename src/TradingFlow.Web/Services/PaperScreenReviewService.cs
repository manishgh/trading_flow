using TradingFlow.Application.Candidates;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Web.Services;

/// <summary>Reviews the nightly proof without changing the original discovery receipt.</summary>
public sealed class PaperScreenReviewService(IAfterCloseScreenVerifier verifier, TimeProvider clock) : IPaperScreenReviewProvider
{
    /// <summary>Reports the verified intersection or the concrete reason the selected strategy cannot start.</summary>
    public async Task<PaperStrategyScreenReview> ReviewAsync(
        StrategyReference strategy, IReadOnlyList<string> permittedSymbols, CancellationToken cancellationToken)
    {
        var exact = ToIdentity(strategy);
        var evidence = await verifier.LoadAsync(clock.GetUtcNow(), nextSessionForReview: true, cancellationToken);
        var reference = PaperScreenEntry.GetReference(evidence, exact, out var profile, out var refusal);
        var screen = evidence.Screen;
        string[] eligible = reference is null ? [] : profile!.VerifiedMembers.Select(member => member.Ticker)
            .Intersect(permittedSymbols, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        return new(strategy, reference is null ? "unavailable" : profile!.IsVerifiedEmpty ? "verified_empty" : "verified",
            refusal, reference?.RunId, screen?.SourceSessionDate ?? evidence.SourceSessionDate,
            screen?.TargetSessionDate ?? evidence.TargetSessionDate, profile?.ProfileId,
            reference?.ProfileHash, reference?.MembershipHash, reference?.FinvizPayloadSha256, reference?.EvidenceHash,
            screen?.CapturedAtUtc, screen?.Evidence?.FinvizRequestedAtUtc, screen?.Evidence?.FinvizReceivedAtUtc,
            screen?.CompletedAtUtc, screen?.FinvizTotalRows, profile?.FinvizPreFilterCount,
            reference is null ? null : profile!.AlpacaVerifiedCount, eligible);
    }

    /// <summary>Compares a durable proof to the newly resolved session just before queuing the reviewed command.</summary>
    public async Task RequireCurrentAsync(
        StrategyReference strategy, PaperStrategyScreenReview? review, CancellationToken cancellationToken,
        string? symbol = null, bool nextSessionForReview = true)
    {
        var evidence = await verifier.LoadAsync(clock.GetUtcNow(), nextSessionForReview, cancellationToken);
        var refusal = PaperScreenEntry.Check(evidence, ToReference(review), ToIdentity(strategy), symbol, out var detail);
        if (refusal is not null)
            throw new InvalidOperationException(detail);
    }

    /// <summary>Restores an exact identity only from a review that supplied every captured fingerprint.</summary>
    public static PaperScreenReference? ToReference(PaperStrategyScreenReview? review) =>
        review is
        {
            Status: "verified" or "verified_empty",
            ScreenRunId: { } runId, SourceSessionDate: { } source, TargetSessionDate: { } target,
            ProfileId: { } profile, ProfileHash: { } profileHash, MembershipHash: { } membership,
            FinvizPayloadSha256: { } finvizHash, EvidenceHash: { } evidenceHash
        }
            ? new(runId, source, target, ToIdentity(review.Strategy), profile, profileHash, membership, finvizHash, evidenceHash)
            : null;

    /// <summary>Uses the shared canonical strategy identity constructor for reviewed API requests.</summary>
    private static StrategyArtifactIdentity ToIdentity(StrategyReference strategy)
    {
        try
        {
            return new(strategy.StrategyId, strategy.SemanticVersion, strategy.ContentSha256);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException("The selected paper strategy needs an exact ID, version and content hash.", exception);
        }
    }
}
