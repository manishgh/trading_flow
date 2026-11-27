using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Research;

namespace TradingFlow.Data.Evidence.Governance;

public sealed partial class SqliteResearchTrialRegistry
{
    /// <summary>Admits one deployment-approved saved plan for bounded research only; the caller cannot claim a passing study.</summary>
    private async Task<(string? Review, bool Replay, string? Refusal, DateTimeOffset? ObservationCutoff)> ReviewSavedPlanDiagnosticAsync(
        SqliteConnection connection, SqliteTransaction transaction, FrozenResearchStart request,
        ReviewedSavedPlanDiagnostic diagnostic, CancellationToken token)
    {
        _ = ResearchStartIdentity.RequireSha256(diagnostic.PlanSha256);
        if (request.Kind != ResearchStartKind.Portfolio || !IsSavedPlanStart(request.StartId))
            return (null, false, "A first-run diagnostic approval applies only to its exact saved portfolio plan.", null);
        if (String.IsNullOrWhiteSpace(diagnostic.ReviewReference) ||
            diagnostic.ObservationCutoffUtc.Offset != TimeSpan.Zero ||
            diagnostic.ObservationCutoffUtc <= new DateTimeOffset(2016, 1, 1, 0, 0, 0, TimeSpan.Zero) ||
            diagnostic.ObservationCutoffUtc > clock.GetUtcNow() ||
            request.Variants.Any(variant => !variant.DatasetEvidenceFrozen || variant.DatasetIds.Count == 0 ||
                variant.Partitions.Count != 1 || variant.Partitions[0].Name != "development" ||
                variant.Partitions[0].EndUtc > diagnostic.ObservationCutoffUtc))
            return (null, false, "The exact saved-plan diagnostic needs frozen inputs, a review reference and a bounded historical UTC observation cutoff; holdout and embargo partitions are not permitted.", null);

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
        return ($"Research-only first-run diagnostic · {diagnostic.ReviewReference}", false, null, diagnostic.ObservationCutoffUtc);
    }

    /// <summary>Recognizes only the saved-plan route's hashed retry identity, excluding direct and optimization starts.</summary>
    private static bool IsSavedPlanStart(string startId) => startId.StartsWith("saved-plan-", StringComparison.Ordinal) &&
        startId.Length == "saved-plan-".Length + 64 && startId["saved-plan-".Length..].All(Uri.IsHexDigit);
}
