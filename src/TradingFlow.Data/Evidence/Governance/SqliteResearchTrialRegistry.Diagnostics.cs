using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Backtesting;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingFlow.Data.Evidence.Governance;

public sealed partial class SqliteResearchTrialRegistry
{
    /// <summary>Admits one deployment-approved saved plan for bounded research only; the caller cannot claim a passing study.</summary>
    private async Task<(string? Review, bool Replay, string? Refusal, DateTimeOffset? ObservationCutoff)> ReviewSavedPlanDiagnosticAsync(
        SqliteConnection connection, SqliteTransaction transaction, FrozenResearchStart request,
        ReviewedSavedPlanDiagnostic diagnostic, CancellationToken token)
    {
        _ = ResearchStartIdentity.RequireSha256(diagnostic.PlanSha256);
        if (SavedPlanDiagnosticPolicy.Refusal(request, diagnostic, clock.GetUtcNow()) is { } refusal)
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
            (diagnostic.AllowRetrospectiveWishlist ? " · retrospective wishlist; verified prepared market data required before simulation" : ""),
            false, null, diagnostic.ObservationCutoffUtc);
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
