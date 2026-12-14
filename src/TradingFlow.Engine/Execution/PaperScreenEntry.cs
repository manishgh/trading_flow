using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Engine.Execution;

/// <summary>Immutable identity reviewed for one strategy and trading session.</summary>
public sealed record PaperScreenReference(
    Guid RunId,
    DateOnly SourceSessionDate,
    DateOnly TargetSessionDate,
    StrategyArtifactIdentity Strategy,
    string ProfileId,
    string ProfileHash,
    string MembershipHash,
    string FinvizPayloadSha256,
    string EvidenceHash);

/// <summary>Applies the same reviewed screen comparison throughout paper entry admission.</summary>
public static class PaperScreenEntry
{
    public const string Unavailable = "strategy_screen_unavailable_for_session";
    public const string NotEligible = "strategy_screen_not_eligible";
    public const string ReviewRequired = "strategy_screen_review_required";

    /// <summary>Builds a review identity only from the profile verified for these exact strategy bytes.</summary>
    public static PaperScreenReference? GetReference(
        VerifiedAfterCloseScreen? evidence, StrategyArtifactIdentity strategy, out ProfileScreenOutcome? profile, out string? refusal)
    {
        profile = null;
        refusal = evidence?.RefusalReason;
        if (evidence?.Screen is not
            { SourceSessionDate: { } source, FinvizPayloadSha256: { } finvizHash, EvidenceHash: { } evidenceHash } screen ||
            !evidence.TryGetProfile(strategy, out profile, out refusal) ||
            profile is not { ProfileHash: { } profileHash, MembershipHash: { } membershipHash })
        {
            refusal ??= "A new entry requires a verified after-close profile for this strategy and trading session.";
            return null;
        }

        return new(screen.RunId, source, screen.TargetSessionDate, strategy,
            profile.ProfileId, profileHash, membershipHash, finvizHash, evidenceHash);
    }

    /// <summary>Rejects missing, changed or nonmember evidence without matching by strategy name alone.</summary>
    public static string? Check(
        VerifiedAfterCloseScreen? evidence, PaperScreenReference? reviewed,
        StrategyArtifactIdentity strategy, string? symbol, out string? detail)
    {
        var current = GetReference(evidence, strategy, out var profile, out detail);
        if (current is null)
            return Unavailable;
        if (reviewed != current)
        {
            detail = $"Review the verified {current.ProfileId} screen for the New York session {current.TargetSessionDate:yyyy-MM-dd} before submitting new entries.";
            return ReviewRequired;
        }
        if (symbol is not null && !profile!.VerifiedMembers.Any(member => String.Equals(member.Ticker, symbol, StringComparison.OrdinalIgnoreCase)))
        {
            detail = $"{symbol} did not qualify for {current.ProfileId} on the New York session {current.TargetSessionDate:yyyy-MM-dd}.";
            return NotEligible;
        }
        return null;
    }
}
