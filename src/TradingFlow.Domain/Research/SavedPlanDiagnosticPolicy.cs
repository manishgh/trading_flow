namespace TradingFlow.Domain.Research;

/// <summary>Shared read-only review checks; an opt-in row authorizes only its exact hash and exclusive observation boundary.</summary>
public static class SavedPlanDiagnosticPolicy
{
    /// <summary>Checks the unchanged frozen-input path or the separately reviewed retrospective path without rewriting any variant facts.</summary>
    public static string? Refusal(FrozenResearchStart request, ReviewedSavedPlanDiagnostic review, DateTimeOffset now)
    {
        if (review.PlanSha256 != request.RequestSha256 || request.Kind != ResearchStartKind.Portfolio ||
            !request.StartId.StartsWith("saved-plan-", StringComparison.Ordinal) || request.StartId.Length != "saved-plan-".Length + 64 ||
            !request.StartId["saved-plan-".Length..].All(Uri.IsHexDigit))
            return "A diagnostic approval applies only to its exact saved portfolio plan hash.";
        if (String.IsNullOrWhiteSpace(review.ReviewReference) || review.ObservationCutoffUtc.Offset != TimeSpan.Zero ||
            review.ObservationCutoffUtc <= new DateTimeOffset(2016, 1, 1, 0, 0, 0, TimeSpan.Zero) || review.ObservationCutoffUtc > now ||
            request.Variants.Count == 0 || request.Variants.Any(variant => variant.DatasetIds.Count == 0 ||
                variant.Partitions.Count != 1 || variant.Partitions[0].Name != "development" || variant.Partitions[0].EndUtc > review.ObservationCutoffUtc))
            return "The exact saved-plan diagnostic needs a review reference and bounded historical UTC development window; holdout and embargo partitions are not permitted.";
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
