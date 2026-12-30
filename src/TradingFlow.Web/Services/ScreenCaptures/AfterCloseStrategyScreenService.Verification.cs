using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;

namespace TradingFlow.Web.Services.ScreenCaptures;

public sealed partial class AfterCloseStrategyScreenService
{
    /// <summary>Validates stored evidence against the exchange calendar and screening catalog for review or order submission.</summary>
    public async Task<VerifiedAfterCloseScreen> LoadAsync(
        DateTimeOffset asOfUtc, bool nextSessionForReview, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsureCapturePermissions();
            var bounds = await ResolveSessionWindowAsync(asOfUtc, nextSessionForReview, cancellationToken);
            var (catalog, paused) = LoadCatalog();
            var snapshot = await store.LoadForSessionAsync(bounds.Target.Date, cancellationToken);
            return CheckCurrentScreen(snapshot, bounds, catalog, asOfUtc) with { PausedProfiles = paused };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "After-close screen evidence could not be verified at {AsOfUtc}.", asOfUtc);
            return new VerifiedAfterCloseScreen(null, exception.Message);
        }
    }

    // Checks the supplied target against the same exchange window that controls the scheduled capture.
    internal async Task<(DateOnly SourceSessionDate, DateOnly TargetSessionDate)> ResolveSessionBoundsAsync(
        DateTimeOffset nowUtc, DateOnly? explicitTargetSessionDate, CancellationToken cancellationToken)
    {
        var bounds = await ResolveCaptureWindowAsync(nowUtc, explicitTargetSessionDate, cancellationToken);
        return (bounds.Source.Date, bounds.Target.Date);
    }

    // A provider request can start at close plus 30 minutes and must finish before the next actual regular open.
    private async Task<SessionBounds> ResolveCaptureWindowAsync(
        DateTimeOffset now, DateOnly? requested, CancellationToken cancellationToken)
    {
        var bounds = await ResolveSessionWindowAsync(now, true, cancellationToken);
        if (requested is { } date && date != bounds.Target.Date)
            throw new InvalidOperationException($"Requested target {date:yyyy-MM-dd} does not match the next eligible exchange session {bounds.Target.Date:yyyy-MM-dd}.");
        if (now >= bounds.Target.OpenUtc)
            throw new InvalidOperationException($"The {bounds.Target.Date:yyyy-MM-dd} New York exchange session is open. Capture cannot use quotes from that session.");
        var due = bounds.Source.CloseUtc + PostCloseDelay;
        if (now < due)
            throw new InvalidOperationException($"Capture for {bounds.Target.Date:yyyy-MM-dd} starts {PostCloseDelay.TotalMinutes:0} minutes after the {bounds.Source.Date:yyyy-MM-dd} close, at {due:O}.");
        return bounds;
    }

    // The preview may select an upcoming session. New broker entries may only use the current regular exchange session.
    private async Task<SessionBounds> ResolveSessionWindowAsync(DateTimeOffset now, bool allowUpcoming, CancellationToken cancellationToken)
    {
        var today = ToNewYorkDate(now);
        var cal = await LoadCalendarAsync(today.AddDays(-10), today.AddDays(14), cancellationToken);
        var trading = cal.Sessions.Where(session => session.TradingDay).OrderBy(session => session.Date).ToArray();
        var active = trading.SingleOrDefault(session => now >= session.OpenUtc && now < session.CloseUtc);
        var target = active ?? (allowUpcoming ? trading.FirstOrDefault(session => session.OpenUtc > now) : null)
            ?? throw new InvalidOperationException($"No eligible {(allowUpcoming ? "current or next" : "currently open")} New York exchange session exists at {now:O}.");
        var source = trading.LastOrDefault(session => session.Date < target.Date && session.CloseUtc <= now)
            ?? throw new InvalidOperationException($"The exchange calendar did not supply the completed session preceding {target.Date:yyyy-MM-dd}.");
        return new SessionBounds(source, target);
    }

    // Rejects missing dates, duplicated dates and contradictory exchange clocks instead of guessing holidays or early closes.
    private async Task<PreparationCalendar> LoadCalendarAsync(DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        try
        {
            var result = await calendar.LoadAsync(start, end, cancellationToken);
            var expected = end.DayNumber - start.DayNumber + 1;
            if (result.Sessions.Length != expected ||
                result.Sessions.Select(session => session.Date).Distinct().Count() != expected ||
                result.Sessions.Any(session => session.Date < start || session.Date > end || session.TradingDay &&
                    (session.OpenUtc >= session.CloseUtc || ToNewYorkDate(session.OpenUtc) != session.Date ||
                    ToNewYorkDate(session.CloseUtc) != session.Date)))
                throw new InvalidDataException("The response did not contain exactly one valid schedule record for each requested New York date.");
            return result;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"The New York exchange calendar from {start:yyyy-MM-dd} through {end:yyyy-MM-dd} is unavailable. {exception.Message}", exception);
        }
    }

    // Recomputes persisted evidence once per read, compares authoritative clocks, and checks current catalog rules per profile.
    private VerifiedAfterCloseScreen CheckCurrentScreen(
        SealedAfterCloseScreen? snapshot, SessionBounds bounds, StrategyScreeningCatalog catalog, DateTimeOffset asOf)
    {
        string? refusal = null;
        if (snapshot is null)
            refusal = $"No after-close screen is stored for the {bounds.Target.Date:yyyy-MM-dd} New York session.";
        else if (snapshot.Status == "failed" && snapshot.Evidence is null)
            refusal = snapshot.FailureReason ?? "The after-close provider capture failed.";
        else if (snapshot.GetEvidenceRejection() is { } invalidEvidence)
            refusal = invalidEvidence;
        else if (snapshot.SourceSessionDate != bounds.Source.Date || snapshot.TargetSessionDate != bounds.Target.Date)
            refusal = $"The screen does not cover the expected {bounds.Source.Date:yyyy-MM-dd} close and {bounds.Target.Date:yyyy-MM-dd} New York session.";
        else if (snapshot.Evidence is not { } evidence || evidence.SourceCloseUtc != bounds.Source.CloseUtc ||
            evidence.TargetOpenUtc != bounds.Target.OpenUtc || snapshot.CompletedAtUtc > asOf ||
            evidence.FinvizQueryHash != EvidenceCanonicalJson.ComputeSha256(FinvizClient.NormalizeBroadLiquidQuery(catalog.BroadFinvizQuery)))
            refusal = "Stored capture clocks or Finviz query no longer match the reviewed exchange window and broad screen.";

        var invalidProfiles = refusal is null && snapshot is not null ? CheckCurrentProfiles(snapshot, catalog) : null;
        return new VerifiedAfterCloseScreen(snapshot, refusal, invalidProfiles, bounds.Source.Date,
            bounds.Target.Date, bounds.Source.CloseUtc + PostCloseDelay, bounds.Target.OpenUtc);
    }

    // Compare each stored profile with the enabled artifacts and rule hash used for today's review.
    private IReadOnlyDictionary<string, string> CheckCurrentProfiles(SealedAfterCloseScreen screen, StrategyScreeningCatalog catalog)
    {
        var configured = catalog.Profiles.ToDictionary(profile => profile.ProfileId, StringComparer.Ordinal);
        var available = artifacts.GetSnapshot().ExecutableArtifacts.ToLookup(
            item => $"{item.Identity.StrategyId}@{item.Identity.SemanticVersion}", StringComparer.Ordinal);
        var refusals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var stored in screen.Profiles)
        {
            if (!stored.IsUsable)
                refusals.Add(stored.ProfileId, stored.FailureReason ?? $"Profile {stored.ProfileId} did not verify.");
            else if (!configured.TryGetValue(stored.ProfileId, out var current) || stored.ProfileHash != current.ComputeProfileHash())
                refusals.Add(stored.ProfileId, $"The approved rules or bindings for profile {stored.ProfileId} have changed, or the list is paused.");
            else
            {
                var (expected, rejection) = ResolveBindings(current, available);
                if (rejection is not null || stored.StrategyIdentities is null ||
                    !expected.ToHashSet().SetEquals(stored.StrategyIdentities))
                    refusals.Add(stored.ProfileId, rejection ?? $"The strategy content bound to profile {stored.ProfileId} has changed.");
            }
        }
        return refusals;
    }

    // Re-reads the reviewed screen rules so a changed rule requires a fresh capture and review. Paused screens are not run.
    private (StrategyScreeningCatalog Active, IReadOnlyList<StrategyScreeningProfile> Paused) LoadCatalog()
    {
        var catalog = StrategyScreeningCatalog.Load(paths.ResolveRepositoryPath(DefaultCatalogRelativePath));
        var profiles = catalog.Profiles.ToLookup(profile => profile.PausedReason is null);
        return (catalog with { Profiles = profiles[true].ToArray() }, profiles[false].ToArray());
    }

    // Converts storage and provider clocks to the New York exchange's civil session date.
    private static DateOnly ToNewYorkDate(DateTimeOffset utcTimestamp) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcTimestamp, PreparationCalendarAdapter.Exchange).DateTime);

    private sealed record SessionBounds(PreparationSession Source, PreparationSession Target);
}
