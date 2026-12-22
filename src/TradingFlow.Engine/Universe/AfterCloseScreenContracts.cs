using System.Globalization;
using System.Text.Json.Serialization;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Universe;

/// <summary>One profile's outcome inside a sealed after-close strategy screen snapshot.</summary>
public sealed record ProfileScreenOutcome(
    string ProfileId,
    IReadOnlyList<string> Strategies,
    int FinvizPreFilterCount,
    int AlpacaVerifiedCount,
    IReadOnlyList<RankedScreenCandidate> VerifiedMembers,
    string Status = "succeeded",
    string? FailureReason = null,
    string? ProfileHash = null,
    IReadOnlyList<StrategyArtifactIdentity>? StrategyIdentities = null,
    string? MembershipHash = null,
    bool RetryableFailure = false)
{
    /// <summary>True when this profile completed verification without input or baseline failures.</summary>
    public bool IsUsable => Status == "succeeded" && MembershipHash is not null;

    /// <summary>True when all inputs were valid and verified, and zero stocks qualified for this profile.</summary>
    public bool IsVerifiedEmpty => IsUsable && AlpacaVerifiedCount == 0;

    /// <summary>True for a display-only watchlist outcome, which has no strategy bindings and never supplies trades.</summary>
    public bool IsWatchlist => Strategies.Count == 0;

    // Hashes canonical ticker, rank and score so SQLite decimal representation does not affect membership proof.
    public static string ComputeMembershipHash(IReadOnlyList<RankedScreenCandidate> members) =>
        EvidenceCanonicalJson.ComputeSha256(members.OrderBy(member => member.Rank).Select(member => new
        {
            member.Ticker,
            member.Rank,
            Score = member.Score.ToString("G29", CultureInfo.InvariantCulture)
        }).ToArray());
}

/// <summary>Clocks and provider fingerprints for one successfully inspected after-close capture.</summary>
public sealed record AfterCloseScreenEvidence(
    DateTimeOffset SourceCloseUtc,
    DateTimeOffset TargetOpenUtc,
    DateTimeOffset FinvizRequestedAtUtc,
    DateTimeOffset FinvizReceivedAtUtc,
    string FinvizQueryHash,
    string AlpacaProvider,
    string AlpacaFeed,
    string AlpacaAdjustment,
    IReadOnlyList<AfterCloseProviderPage> AlpacaPages);

/// <summary>One archived SIP page, including HTTP responses preceding provider retries.</summary>
public sealed record AfterCloseProviderPage(
    string ArchiveRef, string PayloadSha256, DateTimeOffset RequestedAtUtc, DateTimeOffset ReceivedAtUtc, int HttpStatus);

/// <summary>
/// Durable after-close strategy screen snapshot targeting one upcoming New York trading session.
/// Stores source/target sessions, completion clock, broad-market T-1 breadth, and per-strategy Alpaca-verified
/// candidate lists so LiveRunner enforces exact per-strategy membership isolation and fail-closed gating.
/// </summary>
public sealed record SealedAfterCloseScreen(
    Guid RunId,
    DateOnly TargetSessionDate,
    DateTimeOffset CapturedAtUtc,
    string Status,
    string? FailureReason,
    string? FinvizArchiveRef,
    string? FinvizPayloadSha256,
    int FinvizTotalRows,
    MarketBreadthObservation? Breadth,
    IReadOnlyList<ProfileScreenOutcome> Profiles,
    DateOnly? SourceSessionDate = null,
    DateTimeOffset? CompletedAtUtc = null,
    AfterCloseScreenEvidence? Evidence = null,
    string? EvidenceHash = null,
    string? RejectedEvidenceReason = null)
{
    /// <summary>True when at least one profile can be evaluated (full "succeeded" or "partial" snapshot).</summary>
    public bool IsUsable => EvidenceHash is not null && RejectedEvidenceReason is null &&
        Status is "succeeded" or "partial" && Profiles.Any(profile => profile.IsUsable);

    /// <summary>
    /// True only when all profiles succeeded after <paramref name="sourceSessionDate"/> closed and target
    /// <paramref name="targetSessionDate"/>, so premature, partial, or failed captures never suppress a fresh post-close run.
    /// </summary>
    public bool IsPostCloseFor(DateOnly sourceSessionDate, DateOnly targetSessionDate) =>
        IsUsable && Status == "succeeded" &&
        Profiles.Count > 0 &&
        Profiles.All(p => p.IsUsable) &&
        SourceSessionDate == sourceSessionDate &&
        TargetSessionDate == targetSessionDate;

    /// <summary>Finds the unique profile outcome bound to the exact strategy ID and version for display.</summary>
    public bool TryGetProfileForStrategy(
        string strategyId,
        string? semanticVersion,
        out ProfileScreenOutcome? profile)
    {
        profile = StrategyScreeningCatalog.MatchByStrategy(
            Profiles, p => p.Strategies, strategyId, semanticVersion);
        return profile is not null;
    }

    /// <summary>
    /// Resolves the stored symbol set by exact strategy version. Execution also needs the content and calendar checks.
    /// Returns false when the snapshot failed, no profile is bound, or the bound profile failed verification.
    /// </summary>
    public bool TryGetEligibleTickersForStrategy(
        string strategyId,
        string? semanticVersion,
        out IReadOnlySet<string> tickers)
    {
        tickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsUsable || GetEvidenceRejection() is not null) return false;
        if (!TryGetProfileForStrategy(strategyId, semanticVersion, out var match) || match is not { IsUsable: true })
        {
            return false;
        }

        tickers = match.VerifiedMembers.Select(m => m.Ticker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>
    /// Returns the profiles that decide this screen's status: the strategy profiles, or every profile when a catalog
    /// has no strategy profile. Display-only watchlists can then neither make a working strategy screen look partial
    /// nor make a screen whose strategy profiles all failed look usable.
    /// </summary>
    public IReadOnlyList<ProfileScreenOutcome> StatusProfiles() => StatusProfilesOf(Profiles);

    /// <summary>Selects the status-deciding profiles from a capture's outcomes; see <see cref="StatusProfiles"/>.</summary>
    public static IReadOnlyList<ProfileScreenOutcome> StatusProfilesOf(IReadOnlyList<ProfileScreenOutcome> profiles) =>
        profiles.Any(profile => !profile.IsWatchlist) ? profiles.Where(profile => !profile.IsWatchlist).ToArray() : profiles;

    /// <summary>Returns the deduplicated sorted union of Alpaca-verified tickers across usable strategy profiles only.</summary>
    public IReadOnlyList<string> AllVerifiedTickers() =>
        (IsUsable ? Profiles : []).Where(p => p.IsUsable && !p.IsWatchlist)
            .SelectMany(p => p.VerifiedMembers.Select(m => m.Ticker))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

    // Includes capture identity, evidence clocks, exact strategy bindings and per-profile membership fingerprints in one seal.
    public string ComputeEvidenceHash() => EvidenceCanonicalJson.ComputeSha256(new
    {
        RunId, SourceSessionDate, TargetSessionDate, CapturedAtUtc, CompletedAtUtc,
        Status, FailureReason, FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, Breadth, Evidence,
        Profiles = Profiles.Select(profile => new
        {
            profile.ProfileId, profile.Strategies, profile.StrategyIdentities, profile.FinvizPreFilterCount,
            profile.AlpacaVerifiedCount, profile.Status, profile.FailureReason, profile.ProfileHash, profile.MembershipHash,
            profile.RetryableFailure
        }).OrderBy(profile => profile.ProfileId, StringComparer.Ordinal).ToArray()
    });

    // Rejects legacy or internally inconsistent evidence; caller separately compares authoritative session bounds and current profile hashes.
    public string? GetEvidenceRejection()
    {
        if (RejectedEvidenceReason is not null) return RejectedEvidenceReason;
        if (Evidence is not { } evidence || !IsSha256(EvidenceHash))
            return "This screen predates verified capture evidence or has no capture fingerprint.";
        if (RunId == Guid.Empty || SourceSessionDate is null || SourceSessionDate >= TargetSessionDate ||
            CompletedAtUtc is not { } completed || evidence.SourceCloseUtc.AddMinutes(15) > CapturedAtUtc ||
            CapturedAtUtc > evidence.FinvizRequestedAtUtc || evidence.FinvizRequestedAtUtc > evidence.FinvizReceivedAtUtc ||
            evidence.FinvizReceivedAtUtc > completed || completed >= evidence.TargetOpenUtc ||
            !IsSha256(FinvizPayloadSha256) || String.IsNullOrWhiteSpace(FinvizArchiveRef) || FinvizTotalRows <= 0 ||
            !IsSha256(evidence.FinvizQueryHash) || evidence.AlpacaProvider != "alpaca_historical_bars_v2" ||
            evidence.AlpacaFeed != "sip" || evidence.AlpacaAdjustment != "raw" ||
            evidence.AlpacaPages is null || evidence.AlpacaPages.Any(page =>
                page is null || String.IsNullOrWhiteSpace(page.ArchiveRef) || !IsSha256(page.PayloadSha256) ||
                page.RequestedAtUtc < evidence.FinvizReceivedAtUtc || page.ReceivedAtUtc < page.RequestedAtUtc ||
                page.ReceivedAtUtc > completed || page.HttpStatus is < 100 or > 599))
            return "The screen has missing or inconsistent capture clocks or provider evidence.";

        var profileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var successfulPages = evidence.AlpacaPages.Count(page => page.HttpStatus == 200);
        foreach (var profile in Profiles)
        {
            // Watchlist profiles legitimately store an empty binding list; the current-catalog review checks the purpose.
            if (String.IsNullOrWhiteSpace(profile.ProfileId) || !profileIds.Add(profile.ProfileId) ||
                profile.Strategies is null ||
                profile.Strategies.Any(binding => !StrategyScreeningCatalog.TryParseBinding(binding, out _, out _) || !bindings.Add(binding)) ||
                !IsSha256(profile.ProfileHash))
                return "The stored screen contains a duplicate profile, ambiguous or unversioned strategy binding, or missing profile hash.";

            var profileRejection = GetProfileEvidenceRejection(profile, FinvizTotalRows, successfulPages);
            if (profileRejection is not null) return profileRejection;
        }

        if (Profiles.Count == 0 || EvidenceHash != ComputeEvidenceHash())
            return "The stored screen metadata does not match its capture fingerprint.";
        return null;
    }

    // Validates profile membership against its original hashes and the exact identities represented by its bindings.
    private static string? GetProfileEvidenceRejection(ProfileScreenOutcome profile, int totalRows, int alpacaPageCount)
    {
        if (profile.Status == "failed" && profile.MembershipHash is null && profile.VerifiedMembers.Count == 0 &&
            profile.AlpacaVerifiedCount == 0 && !String.IsNullOrWhiteSpace(profile.FailureReason))
            return null;

        if (!profile.IsUsable || profile.FailureReason is not null || profile.RetryableFailure ||
            profile.StrategyIdentities is null || profile.StrategyIdentities.Count != profile.Strategies.Count ||
            profile.StrategyIdentities.Any(item => item is null) ||
            !profile.StrategyIdentities.Select(item => $"{item.StrategyId}@{item.SemanticVersion}")
                .ToHashSet(StringComparer.Ordinal).SetEquals(profile.Strategies) ||
            profile.FinvizPreFilterCount < 0 || profile.FinvizPreFilterCount > totalRows ||
            profile.FinvizPreFilterCount > 0 && alpacaPageCount == 0 ||
            profile.AlpacaVerifiedCount != profile.VerifiedMembers.Count ||
            profile.AlpacaVerifiedCount > profile.FinvizPreFilterCount ||
            profile.VerifiedMembers.Any(member => String.IsNullOrWhiteSpace(member.Ticker) || member.Ticker != member.Ticker.Trim().ToUpperInvariant()) ||
            profile.VerifiedMembers.Select(member => member.Ticker).Distinct(StringComparer.Ordinal).Count() != profile.VerifiedMembers.Count ||
            !profile.VerifiedMembers.Select(member => member.Rank).Order().SequenceEqual(Enumerable.Range(1, profile.VerifiedMembers.Count)) ||
            !IsSha256(profile.MembershipHash) || profile.MembershipHash != ProfileScreenOutcome.ComputeMembershipHash(profile.VerifiedMembers))
            return $"Stored counts, ranks, strategy identities or member fingerprint do not match for profile '{profile.ProfileId}'.";
        return null;
    }

    // Accepts only canonical lowercase hexadecimal evidence digests.
    public static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>One screen checked against current session bounds and the approved strategy screening catalog.</summary>
public sealed record VerifiedAfterCloseScreen(
    SealedAfterCloseScreen? Screen,
    string? RefusalReason,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? ProfileRefusals = null,
    DateOnly? SourceSessionDate = null,
    DateOnly? TargetSessionDate = null,
    DateTimeOffset? CaptureStartUtc = null,
    DateTimeOffset? TargetOpenUtc = null)
{
    // Gives the profile's current refusal to both the Paper page and the exact-strategy verifier.
    public string? GetProfileRefusal(ProfileScreenOutcome profile) =>
        RefusalReason ?? (Screen is null ? "No screen was verified for the reviewed session."
            : ProfileRefusals?.GetValueOrDefault(profile.ProfileId) ?? (profile.IsUsable ? null
                : profile.FailureReason ?? $"Profile {profile.ProfileId} did not verify."));

    // Resolves precisely the selected strategy artifact and its eligible members once the receipt was checked by the verifier.
    public bool TryGetProfile(StrategyArtifactIdentity strategy, out ProfileScreenOutcome? profile, out string? refusalReason)
    {
        profile = null;
        refusalReason = RefusalReason;
        if (RefusalReason is not null || Screen is null) return false;
        if (!Screen.TryGetProfileForStrategy(strategy.StrategyId, strategy.SemanticVersion, out profile) || profile is null)
        {
            refusalReason = $"No approved after-close profile is bound to {strategy.StrategyId}@{strategy.SemanticVersion}.";
            return false;
        }

        if (GetProfileRefusal(profile) is { } profileRefusal)
        {
            refusalReason = profileRefusal;
            return false;
        }
        if (profile.StrategyIdentities?.Contains(strategy) != true)
        {
            refusalReason = profile.FailureReason ?? $"The verified screen has no matching content hash for {strategy.StrategyId}@{strategy.SemanticVersion}.";
            return false;
        }
        return true;
    }
}

public interface IAfterCloseScreenVerifier
{
    Task<VerifiedAfterCloseScreen> LoadAsync(DateTimeOffset asOfUtc, bool nextSessionForReview, CancellationToken cancellationToken = default);
}

/// <summary>Read/write repository contract for durable after-close Finviz + Alpaca strategy screen snapshots.</summary>
public interface IAfterCloseScreenStore
{
    Task SaveAsync(SealedAfterCloseScreen snapshot, CancellationToken cancellationToken = default);
    Task<SealedAfterCloseScreen?> LoadForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default);
    Task<SealedAfterCloseScreen?> LoadLatestAsync(CancellationToken cancellationToken = default);
}
