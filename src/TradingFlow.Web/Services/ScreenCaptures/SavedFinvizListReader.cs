using TradingFlow.Application.Preparation;
using TradingFlow.Data.ScreenCaptures;
using TradingFlow.Domain.ScreenCaptures;
using TradingFlow.Engine.Storage;
using TradingFlow.Finviz;

namespace TradingFlow.Web.Services.ScreenCaptures;

/// <summary>One nightly Finviz list read back from disk.</summary>
/// <param name="SessionDate">The market day after which the list was saved.</param>
/// <param name="ReceivedAtUtc">When Finviz delivered it.</param>
/// <param name="OutdatedReason">Why this is not the newest list that should exist, or null when it is.</param>
public sealed record SavedFinvizList(DateOnly SessionDate, DateTimeOffset ReceivedAtUtc, string ArchiveReference,
    IReadOnlyList<FinvizScreenerRow> Rows, string? OutdatedReason);

/// <summary>
/// Reads the list saved after the last close for a stock selection. The desk, news and paper runs all read through here,
/// so none of them contacts Finviz.
/// </summary>
public sealed class SavedFinvizListReader(SqliteFinvizCaptureCatalog catalog, FinvizClient client, RawArchiveOptions archive,
    IPreparationCalendar calendar, TimeProvider clock, ILogger<SavedFinvizListReader> logger)
{
    /// <summary>
    /// Returns the newest saved list, or null when this selection has never been saved. The archived file is checked
    /// against its recorded size and fingerprint first; a damaged file throws instead of supplying stocks.
    /// </summary>
    public async Task<SavedFinvizList?> ReadAsync(string query, CancellationToken token)
    {
        var published = await catalog.FindLatestPublishedAsync(FinvizClient.CanonicalizeScheduledSelection(query), token);
        if (published is null)
            return null;
        var rows = new List<FinvizScreenerRow>();
        var saved = await client.RecoverScreenerExportAsync(published.Request, archive, token, rows);
        if (saved is not { State: FinvizCaptureState.Captured or FinvizCaptureState.VerifiedEmpty, ReceivedAtUtc: { } receivedAt })
            throw new InvalidDataException($"The saved Finviz file for {published.SessionDate:yyyy-MM-dd} is missing or damaged. {saved?.Reason}");
        return new SavedFinvizList(published.SessionDate, receivedAt, $"raw-archive:{saved.ArchiveId}", rows,
            await ExplainIfOutdatedAsync(published.SessionDate, token));
    }

    // Compare the list's market day with the newest day whose nightly read is already due on the exchange calendar.
    private async Task<string?> ExplainIfOutdatedAsync(DateOnly listDate, CancellationToken token)
    {
        try
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
            var sessions = (await calendar.LoadAsync(today.AddDays(-10), today, token)).Sessions;
            var newest = sessions.Where(session => session.TradingDay && session.CloseUtc + FinvizPlannedSlot.DelayAfterClose <= now)
                .Max(session => session.Date);
            return listDate >= newest ? null
                : $"This list is from {listDate:d MMM yyyy}. The list for {newest:d MMM yyyy} has not been saved.";
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The exchange calendar could not be read to check the saved Finviz list of {SessionDate}.", listDate);
            return $"This list is from {listDate:d MMM yyyy}. The exchange calendar could not be read, so it is unknown whether a newer one is due.";
        }
    }
}
