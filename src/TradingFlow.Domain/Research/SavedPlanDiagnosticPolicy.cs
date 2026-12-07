namespace TradingFlow.Domain.Research;

/// <summary>Shared read-only review checks; an opt-in row authorizes only its exact hash and exclusive observation boundary.</summary>
public static class SavedPlanDiagnosticPolicy
{
    /// <summary>Checks the unchanged frozen-input path or the separately reviewed retrospective path without rewriting any variant facts.</summary>
    public static string? Refusal(FrozenResearchStart request, ReviewedSavedPlanDiagnostic review, DateTimeOffset now)
    {
        if (!ResearchStartIdentity.Sha256Equals(review.PlanSha256, request.RequestSha256) || request.Kind != ResearchStartKind.Portfolio ||
            !request.StartId.StartsWith("saved-plan-", StringComparison.Ordinal) || request.StartId.Length != "saved-plan-".Length + 64 ||
            !request.StartId["saved-plan-".Length..].All(Uri.IsHexDigit))
            return "A diagnostic approval applies only to its exact saved portfolio plan hash.";
        if (String.IsNullOrWhiteSpace(review.ReviewReference) || review.ObservationCutoffUtc.Offset != TimeSpan.Zero ||
            review.ObservationCutoffUtc <= new DateTimeOffset(2016, 1, 1, 0, 0, 0, TimeSpan.Zero) || review.ObservationCutoffUtc > now ||
            request.Variants.Count == 0 || request.Variants.Any(variant => variant.DatasetIds.Count == 0 ||
                variant.Partitions.Count != 1 || variant.Partitions[0].Name != "development" || variant.Partitions[0].EndUtc > review.ObservationCutoffUtc))
            return "The exact saved-plan diagnostic needs a review reference and bounded historical UTC development window; holdout and embargo partitions are not permitted.";
        var subsetVariants = request.Variants.Count(variant => variant.Formulas.GetValueOrDefault("retrospective_subset") == "true");
        if (subsetVariants != 0 && (!review.AllowRetrospectiveSubset || review.AllowRetrospectiveWishlist || subsetVariants != request.Variants.Count))
            return "A later-observed cohort requires a separate exact-plan retrospective-subset diagnostic approval for every variant.";
        if (review.AllowRetrospectiveSubset && (subsetVariants != request.Variants.Count || request.Variants.Any(variant =>
                !variant.DatasetEvidenceFrozen || !HasSubsetIdentity(variant) ||
                !DateTimeOffset.TryParse(variant.Formulas.GetValueOrDefault("retrospective_subset_observed_at_utc"), out var observed) ||
                observed.Offset != TimeSpan.Zero || observed < review.ObservationCutoffUtc || observed > now)))
            return "The retrospective-subset diagnostic needs frozen original screen inputs and the honest later cohort observation time.";
        if (!review.AllowRetrospectiveWishlist)
            return request.Variants.Any(variant => !variant.DatasetEvidenceFrozen)
                ? "This diagnostic review requires exact frozen datasets. Retrospective wishlist membership needs a separate exact-plan review opt-in and verified prepared data before simulation." : null;
        var snapshots = request.Variants.SelectMany(variant => variant.DatasetIds).Distinct(StringComparer.Ordinal).ToArray();
        if (request.Variants.Any(variant => variant.DatasetEvidenceFrozen || variant.Formulas.GetValueOrDefault("price_basis") != "unverified" ||
                variant.Partitions[0].EndUtc != review.ObservationCutoffUtc) ||
            snapshots.Length != 1 || !snapshots[0].StartsWith("discovery-snapshot:", StringComparison.Ordinal) ||
            !Guid.TryParseExact(snapshots[0]["discovery-snapshot:".Length..], "N", out _))
            return "The retrospective wishlist opt-in requires one exact discovery snapshot and honestly unfrozen market-input facts for every variant.";
        return null;
    }

    /// <summary>Requires every scientific reference to bind the same exact source hashes and observed cohort.</summary>
    private static bool HasSubsetIdentity(FrozenResearchVariant variant)
    {
        var facts = variant.Formulas;
        var roster = facts.GetValueOrDefault("retrospective_subset_sha256");
        var source = facts.GetValueOrDefault("retrospective_subset_source_sha256");
        var original = facts.GetValueOrDefault("retrospective_subset_original_plan_sha256");
        return new[] { roster, source, original }.All(value => value is { Length: 64 } && value.All(Char.IsAsciiHexDigitLower)) &&
            !String.IsNullOrWhiteSpace(facts.GetValueOrDefault("retrospective_subset_selection_rule")) &&
            variant.DatasetIds.Contains("retrospective-subset:" + roster, StringComparer.Ordinal) &&
            variant.DatasetIds.Contains("retrospective-subset-source:" + source, StringComparer.Ordinal) &&
            variant.DatasetIds.Any(id => id.StartsWith("screen-manifest:", StringComparison.Ordinal) && id.Length == 80 && id[16..].All(Char.IsAsciiHexDigitLower));
    }

    /// <summary>Derives worker requirements only from the immutable accepted binding, never from a worker-supplied flag.</summary>
    public static RetrospectiveWishlistAdmission? WorkerAdmission(ResearchStartBinding binding)
    {
        if (!binding.RetrospectiveWishlist) return null;
        var cutoff = binding.ProtectedObservationStartUtc ?? throw new InvalidDataException("A retrospective diagnostic lost its observation cutoff.");
        var snapshot = binding.Request.Variants.SelectMany(variant => variant.DatasetIds).Distinct(StringComparer.Ordinal).Single();
        return new(binding.Request.RequestSha256, binding.ReviewEvidence ?? throw new InvalidDataException("A retrospective diagnostic lost its review."),
            cutoff, Guid.ParseExact(snapshot["discovery-snapshot:".Length..], "N"), binding.Request.Executions.Keys.ToArray());
    }
}
