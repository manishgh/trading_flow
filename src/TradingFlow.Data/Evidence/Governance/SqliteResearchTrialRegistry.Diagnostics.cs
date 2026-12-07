using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Backtesting;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingFlow.Data.Evidence.Governance;

public sealed partial class SqliteResearchTrialRegistry
{
    /// <summary>Carries the resolved deployment diagnostic authority written into immutable trial formulas and start bindings.</summary>
    private sealed record DiagnosticAuthority(string ReviewReference, DateTimeOffset ObservationCutoffUtc, bool AllowRetrospectiveWishlist = false);

    /// <summary>Holds case-insensitive SHA-256 matches across all deployment review collections for one request.</summary>
    private sealed record ReviewCollectionMatches(
        ReviewedSavedPlanDiagnostic[] SavedPlans,
        ReviewedCliDiagnostic[] CliDiagnostics,
        ReviewedResearchReplay[] Replays,
        ReviewedSignalStudy[] SignalStudies);

    /// <summary>
    /// Resolves deployment-owned start admission in strict precedence: exact saved-plan diagnostic, exact CLI diagnostic,
    /// standing diagnostic policy (when no exact review matched), then ordinary study/replay review. Refuses duplicate
    /// entries and cross-collection hash conflicts before admitting or falling through.
    /// </summary>
    private async Task<(string? Review, bool Replay, string? Refusal, DateTimeOffset? ObservationCutoff, DiagnosticAuthority? Diagnostic)>
        ResolveStartAdmissionAsync(SqliteConnection connection, SqliteTransaction transaction, FrozenResearchStart request,
            DateTimeOffset now, CancellationToken token)
    {
        var matches = MatchReviewCollections(request, reviews);
        if (FindReviewCollectionConflict(request.RequestSha256, matches) is { } conflictRefusal)
            return (null, false, conflictRefusal, null, null);

        if (matches.SavedPlans.Length == 1)
        {
            var savedPlan = matches.SavedPlans[0];
            var (review, replay, refusal, cutoff) = await ReviewSavedPlanDiagnosticAsync(connection, transaction, request, savedPlan, now, token);
            var authority = refusal is null ? new DiagnosticAuthority(savedPlan.ReviewReference, savedPlan.ObservationCutoffUtc, savedPlan.AllowRetrospectiveWishlist) : null;
            return (review, replay, refusal, cutoff, authority);
        }

        if (matches.CliDiagnostics.Length == 1)
        {
            var cliDiagnostic = matches.CliDiagnostics[0];
            var (review, refusal, cutoff) = ReviewCliDiagnostic(request, cliDiagnostic, now);
            var authority = refusal is null ? new DiagnosticAuthority(cliDiagnostic.ReviewReference, cliDiagnostic.ObservationCutoffUtc) : null;
            return (review, false, refusal, cutoff, authority);
        }

        if (matches.Replays.Length == 0 && matches.SignalStudies.Length == 0 &&
            ShouldApplyStandingDiagnosticPolicy(request, reviews))
        {
            var standing = reviews.StandingDiagnosticPolicy!;
            var (review, refusal, cutoff) = ReviewStandingDiagnostic(request, standing, now);
            var authority = refusal is null ? new DiagnosticAuthority(standing.ReviewReference, cutoff!.Value) : null;
            return (review, false, refusal, cutoff, authority);
        }

        var ordinary = await ReviewStartAsync(connection, transaction, request, token);
        return (ordinary.Review, ordinary.Replay, ordinary.Refusal, ordinary.ObservationCutoff, null);
    }

    /// <summary>Collects all deployment review entries whose SHA-256 matches the request hash case-insensitively.</summary>
    private static ReviewCollectionMatches MatchReviewCollections(FrozenResearchStart request, ResearchAdmissionReviews reviews) =>
        new(
            (reviews.SavedPlanDiagnostics ?? []).Where(entry => ResearchStartIdentity.Sha256Equals(entry.PlanSha256, request.RequestSha256)).ToArray(),
            (reviews.CliDiagnostics ?? []).Where(entry => ResearchStartIdentity.Sha256Equals(entry.RequestSha256, request.RequestSha256)).ToArray(),
            reviews.DiagnosticReplays.Where(entry => ResearchStartIdentity.Sha256Equals(entry.RequestSha256, request.RequestSha256)).ToArray(),
            reviews.SignalStudies.Where(entry => ResearchStartIdentity.Sha256Equals(entry.PortfolioRequestSha256, request.RequestSha256)).ToArray());

    /// <summary>Returns a concrete refusal when one request hash appears in multiple review collections or duplicates a single-entry collection.</summary>
    private static string? FindReviewCollectionConflict(string requestSha256, ReviewCollectionMatches matches)
    {
        var collections = new List<string>(4);
        if (matches.SavedPlans.Length > 0) collections.Add("SavedPlanDiagnostics");
        if (matches.CliDiagnostics.Length > 0) collections.Add("CliDiagnostics");
        if (matches.Replays.Length > 0) collections.Add("DiagnosticReplays");
        if (matches.SignalStudies.Length > 0) collections.Add("SignalStudies");
        if (collections.Count > 1)
        {
            return $"Deployment admission reviews contain conflicting grants for request SHA-256 '{requestSha256}' across multiple review collections ({String.Join(", ", collections)}). Keep this hash in only one review collection.";
        }

        if (matches.SavedPlans.Length > 1)
        {
            return $"Deployment admission reviews contain {matches.SavedPlans.Length} duplicate SavedPlanDiagnostics entries for request SHA-256 '{requestSha256}'. Remove duplicates so exactly one entry matches.";
        }

        if (matches.CliDiagnostics.Length > 1)
        {
            return $"Deployment admission reviews contain {matches.CliDiagnostics.Length} duplicate CliDiagnostics entries for request SHA-256 '{requestSha256}'. Remove duplicates so exactly one entry matches.";
        }

        if (matches.Replays.Length > 1)
        {
            return $"Deployment admission reviews contain {matches.Replays.Length} duplicate DiagnosticReplays entries for request SHA-256 '{requestSha256}'. Remove duplicates so exactly one entry matches.";
        }

        return null;
    }

    /// <summary>Checks whether a portfolio start is eligible for standing diagnostic policy evaluation without overriding exact reviews or retrospective/unfrozen opt-ins.</summary>
    private static bool ShouldApplyStandingDiagnosticPolicy(FrozenResearchStart request, ResearchAdmissionReviews reviews)
    {
        if (reviews.StandingDiagnosticPolicy is not { } standing || request.Kind != ResearchStartKind.Portfolio)
            return false;
        if (reviews.DiagnosticReplays.Any(entry => ResearchStartIdentity.Sha256Equals(entry.RequestSha256, request.RequestSha256)) ||
            reviews.SignalStudies.Any(entry => ResearchStartIdentity.Sha256Equals(entry.PortfolioRequestSha256, request.RequestSha256)))
            return false;
        var routeAllowed = (standing.AllowCliBacktests && CliDiagnosticPolicy.IsCliBacktestStartId(request.StartId)) ||
            (standing.AllowSavedPlans && CliDiagnosticPolicy.IsSavedPlanStartId(request.StartId));
        if (!routeAllowed)
            return false;
        return request.Variants.All(variant =>
            variant.DatasetEvidenceFrozen && variant.Formulas.GetValueOrDefault("retrospective_subset") != "true");
    }

    /// <summary>Validates an exact-hash CLI diagnostic approval against frozen dataset and historical cutoff boundaries.</summary>
    private static (string? Review, string? Refusal, DateTimeOffset? ObservationCutoff) ReviewCliDiagnostic(
        FrozenResearchStart request, ReviewedCliDiagnostic diagnostic, DateTimeOffset now)
    {
        _ = ResearchStartIdentity.RequireSha256(diagnostic.RequestSha256);
        if (CliDiagnosticPolicy.Refusal(request, diagnostic, now) is { } refusal)
            return (null, refusal, null);
        return ($"Research-only CLI diagnostic · {diagnostic.ReviewReference}", null, diagnostic.ObservationCutoffUtc);
    }

    /// <summary>Validates a deployment standing diagnostic policy and bounds observation strictly to the request's historical development window.</summary>
    private static (string? Review, string? Refusal, DateTimeOffset? ObservationCutoff) ReviewStandingDiagnostic(
        FrozenResearchStart request, CliDiagnosticStandingPolicy policy, DateTimeOffset now)
    {
        if (CliDiagnosticPolicy.Refusal(request, policy, now, out var cutoff) is { } refusal)
            return (null, refusal, null);
        return ($"Research-only standing diagnostic · {policy.ReviewReference}", null, cutoff);
    }

    /// <summary>Admits one deployment-approved saved plan for bounded research only; the caller cannot claim a passing study.</summary>
    private async Task<(string? Review, bool Replay, string? Refusal, DateTimeOffset? ObservationCutoff)> ReviewSavedPlanDiagnosticAsync(
        SqliteConnection connection, SqliteTransaction transaction, FrozenResearchStart request,
        ReviewedSavedPlanDiagnostic diagnostic, DateTimeOffset now, CancellationToken token)
    {
        _ = ResearchStartIdentity.RequireSha256(diagnostic.PlanSha256);
        if (SavedPlanDiagnosticPolicy.Refusal(request, diagnostic, now) is { } refusal)
            return (null, false, refusal, null);

        // The immediate reservation transaction serializes different keys. Refused attempts never consume permission.
        var priorId = await ReadScalarAsync(connection, transaction, """
            SELECT start_id FROM research_starts
            WHERE state <> 'Refused' AND json_extract(canonical_json, '$.request.requestSha256') = $plan
            ORDER BY registered_at_utc, start_id LIMIT 1;
            """, token, ("$plan", request.RequestSha256));
        if (priorId is not null)
        {
            _ = await ReadStartAsync(connection, transaction, priorId, token)
                ?? throw new InvalidDataException("The prior saved-plan reservation is missing.");
            return (null, false, $"This exact saved plan already reserved its research run as '{priorId}'. Retry that start's original key; a different key cannot create another diagnostic run.", null);
        }
        return ($"Research-only first-run diagnostic · {diagnostic.ReviewReference}" +
            (diagnostic.AllowRetrospectiveSubset ? " · later-observed cohort intersected with original dated screen; retrospective diagnostic only" : "") +
            (diagnostic.AllowRetrospectiveWishlist ? " · retrospective wishlist; verified prepared market data required before simulation" : ""),
            false, null, diagnostic.ObservationCutoffUtc);
    }

    /// <summary>Reads only small provenance fields; result trade and audit arrays are skipped by the streaming JSON reader.</summary>
    private sealed record RetrospectiveSubsetResultEnvelope(RetrospectiveSubsetProvenance? RetrospectiveSubset,
        PreparedMarketDataSummary? PreparedMarketData, UniversePromotionEligibility? UniversePromotion);

    /// <summary>Accepts retrospective subset output only when its cohort and original evidence match the admitted scientific facts.</summary>
    private static async Task<string> VerifyRetrospectiveSubsetResultAsync(ResearchStartBinding binding, string? path, CancellationToken token)
    {
        if (!binding.SavedPlanDiagnostic || path is null)
            throw new InvalidDataException("Retrospective subset output requires its exact saved-plan diagnostic admission.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        file.Position = 0;
        var result = await JsonSerializer.DeserializeAsync<RetrospectiveSubsetResultEnvelope>(file, new JsonSerializerOptions(JsonSerializerDefaults.Web), token)
            ?? throw new InvalidDataException("Retrospective subset result is empty.");
        var provenance = result.RetrospectiveSubset ?? throw new InvalidDataException("The completed result lost its retrospective cohort annotation.");
        if (result.PreparedMarketData is not { } prepared || prepared.SnapshotSha256 != provenance.PreparedSnapshotSha256 ||
            binding.ProtectedObservationStartUtc is not { } cutoff || prepared.EndUtc > cutoff || result.UniversePromotion is not { IsEligible: false } ||
            !result.UniversePromotion.Failures.Contains("retrospective_subset_not_promotion_eligible", StringComparer.Ordinal))
            throw new InvalidDataException("The retrospective subset result lost its prepared cutoff or mandatory promotion refusal.");
        foreach (var variant in binding.Request.Variants)
        {
            var facts = variant.Formulas;
            if (facts.GetValueOrDefault("retrospective_subset") != "true" ||
                facts.GetValueOrDefault("retrospective_subset_original_plan_sha256") != provenance.OriginalPlanSha256 ||
                facts.GetValueOrDefault("retrospective_subset_sha256") != provenance.SymbolsSha256 ||
                facts.GetValueOrDefault("retrospective_subset_source_sha256") != provenance.SourceSha256 ||
                facts.GetValueOrDefault("retrospective_subset_selection_rule") != provenance.SelectionRule ||
                DateTimeOffset.Parse(facts["retrospective_subset_observed_at_utc"], System.Globalization.CultureInfo.InvariantCulture) != provenance.ObservedAtUtc ||
                !variant.DatasetIds.Contains("screen-manifest:" + provenance.OriginalScreenManifestSha256, StringComparer.Ordinal))
                throw new InvalidDataException("The retrospective subset result differs from the exact original screen, cohort or observation evidence.");
        }
        return hash;
    }

    /// <summary>Hashes and checks the same read-leased completed bytes before accepting a retrospective result into the canonical ledger.</summary>
    private static async Task<string> VerifyRetrospectiveResultAsync(ResearchStartBinding binding, string? path, CancellationToken token)
    {
        if (path is null) throw new InvalidDataException("A completed retrospective diagnostic requires its published result provenance.");
        var admission = SavedPlanDiagnosticPolicy.WorkerAdmission(binding)!;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
        file.Position = 0;
        using var document = await JsonDocument.ParseAsync(file, cancellationToken: token);
        var provenanceElement = document.RootElement.EnumerateObject().SingleOrDefault(item =>
            item.Name.Equals("retrospectiveWishlist", StringComparison.OrdinalIgnoreCase)).Value;
        var preparedElement = document.RootElement.EnumerateObject().SingleOrDefault(item =>
            item.Name.Equals("preparedMarketData", StringComparison.OrdinalIgnoreCase)).Value;
        if (provenanceElement.ValueKind != JsonValueKind.Object || preparedElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The completed result lacks its retrospective wishlist and prepared-snapshot provenance.");
        var provenance = EvidenceCanonicalJson.Deserialize<RetrospectiveWishlistProvenance>(Encoding.UTF8.GetBytes(provenanceElement.GetRawText()));
        var prepared = EvidenceCanonicalJson.Deserialize<PreparedMarketDataSummary>(Encoding.UTF8.GetBytes(preparedElement.GetRawText()));
        if (provenance.PlanSha256 != admission.PlanSha256 || provenance.ReviewReference != admission.ReviewReference ||
            provenance.ObservationCutoffUtc != admission.ObservationCutoffUtc || provenance.UniverseSnapshotId != admission.UniverseSnapshotId ||
            provenance.PreparedSnapshotSha256 != prepared.SnapshotSha256 || prepared.EndUtc > admission.ObservationCutoffUtc ||
            prepared.StartUtc >= prepared.EndUtc)
            throw new InvalidDataException("The retrospective result differs from its exact admitted plan, membership, cutoff or prepared snapshot.");
        _ = ResearchStartIdentity.RequireSha256(prepared.SnapshotSha256);
        return hash;
    }
}
