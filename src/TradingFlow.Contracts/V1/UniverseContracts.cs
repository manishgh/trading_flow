using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TradingFlow.Contracts.V1;

public static class PaperMembershipModes
{
    public const string FixedAtLaunch = "fixed_at_launch";
    public const string RefreshSelectedSources = "refresh_selected_sources";
}

public sealed record UniversePreviewRequest(
    string ContractVersion,
    string Horizon,
    DateTimeOffset? AsOfUtc,
    IReadOnlyList<UniverseSourceSelectionRequest> Sources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? PaperMembershipMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    StrategyReference? PaperStrategy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? PaperPreparationKey = null);

public sealed record UniverseSourceSelectionRequest(
    string SourceKind,
    string SourceKey,
    Guid? WishlistId = null,
    string? Query = null);

public sealed record UniversePreviewResponse(
    string ContractVersion,
    Guid UniverseSnapshotId,
    string Horizon,
    DateTimeOffset ResolvedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string ContentSha256,
    IReadOnlyList<UniverseMemberResponse> Members,
    IReadOnlyList<UniverseExclusionResponse> Exclusions,
    DateTimeOffset DecisionCutoffUtc = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PaperMembershipReview? PaperMembership = null)
{
    /// <summary>Fingerprints the exact universe response and its review without including the digest itself.</summary>
    public string ComputeContentSha256() => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with { ContentSha256 = String.Empty })));
}

/// <summary>Retains every server-resolved selection, including sources with no observed stocks.</summary>
public sealed record PaperMembershipReview(
    string Mode, IReadOnlyList<PaperMembershipSource> Sources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PaperStrategyScreenReview? StrategyScreen = null);

/// <summary>The verified nightly profile and intersection returned by the paper review.</summary>
public sealed record PaperStrategyScreenReview(
    StrategyReference Strategy,
    string Status,
    string? RefusalReason,
    Guid? ScreenRunId,
    DateOnly? SourceSessionDate,
    DateOnly? TargetSessionDate,
    string? ProfileId,
    string? ProfileHash,
    string? MembershipHash,
    string? FinvizPayloadSha256,
    string? EvidenceHash,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset? FinvizRequestedAtUtc,
    DateTimeOffset? FinvizReceivedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    int? FinvizTotalRows,
    int? FinvizCount,
    int? MemberCount,
    IReadOnlyList<string> EligibleSymbols);

public sealed record PaperMembershipSource(
    Guid DiscoverySnapshotId,
    string SourceKind,
    string SourceKey,
    Guid? WishlistId,
    string? NormalizedQuery,
    string? QuerySha256,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    int MemberCount,
    string? ProviderReference,
    bool IsBoundedObservation);

public sealed record UniverseMemberResponse(
    string Symbol,
    string Readiness,
    IReadOnlyList<UniverseSourceEvidenceResponse> Sources);

public sealed record UniverseSourceEvidenceResponse(
    string SourceKind,
    string SourceKey,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string ContentSha256,
    bool IsDiagnostic,
    string? ProviderReference = null);

public sealed record UniverseExclusionResponse(
    string Symbol,
    string ReasonCode,
    string Reason);
