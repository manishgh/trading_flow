using System.Collections.Concurrent;
using TradingFlow.Domain.Signals;
using TradingFlow.Web.Services.CohortPaper;

namespace TradingFlow.Web.Services.Signals;

/// <summary>
/// Notes which stocks the automatic paper buyer left out and why. It only reads the buyer's finished check. A failure is logged and never reaches the
/// buyer, whose sales and stops must go on.
/// </summary>
public sealed class BuyerNotes(IStrategySignalStore store, ILogger<BuyerNotes> logger)
{
    /// <summary>The source name in the notes.</summary>
    public const string Source = "paper buyer";
    // The buyer checks every minute; an entry already written today is not sent to the database again.
    private readonly ConcurrentDictionary<(string, string, DateOnly, string), bool> written = new();
    // These stocks were bought, not left out.
    private static readonly string[] Bought = ["already_held_in_sleeve", "already_traded_today_in_sleeve"];
    private readonly Lock gate = new();
    private Task last = Task.CompletedTask;

    /// <summary>Queues the notes of a finished check and returns at once, so a locked database never delays the buyer. Checks are saved one after the other.</summary>
    /// <returns>The end of the saving, for tests.</returns>
    public Task Queue(CohortPaperStatus status, CancellationToken cancellationToken)
    {
        lock (gate) return last = last.ContinueWith(_ => TryRecordAsync(status, cancellationToken), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    /// <summary>Saves what is new in this check. Only the time in which the buyer may buy counts.</summary>
    private async Task TryRecordAsync(CohortPaperStatus status, CancellationToken cancellationToken)
    {
        try
        {
            if (!status.Enabled || status.MarketWindow != "regular_execution_window") return;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(status.ObservedAtUtc, PreparationCalendarAdapter.Exchange).DateTime);
            foreach (var old in written.Keys.Where(key => key.Item3 != day)) written.TryRemove(old, out _);
            var notes = status.Sleeves.SelectMany(sleeve => Describe(sleeve, day, status.ObservedAtUtc)).Where(note => !written.ContainsKey(Key(note))).DistinctBy(Key).ToArray();
            await store.SaveAsync([], notes, cancellationToken);
            foreach (var note in notes) written[Key(note)] = true;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "The automatic buyer's skipped stocks could not be noted; the buyer goes on.");
        }
    }

    private static (string, string, DateOnly, string) Key(StrategyDayNote note) => (note.Strategy, note.Symbol, note.Day, note.Reason);

    // Left-out stocks, and the reason when the whole part bought nothing. A reason with changing numbers, such as a price gap, is noted once with its first numbers.
    private static IEnumerable<StrategyDayNote> Describe(CohortSleeveStatus sleeve, DateOnly day, DateTimeOffset now)
    {
        if (sleeve.State != "active") yield return new(Source, sleeve.Cohort, "", day, sleeve.State, sleeve.Detail, now);
        foreach (var action in sleeve.Actions.Where(action => action.Side is "skip" or "buy" && action.Status is "skipped" or "blocked" or "rejected" && !Bought.Contains(action.Reason)))
            yield return new(Source, sleeve.Cohort, action.Symbol, day, (action.Reason ?? action.Status).Split('(')[0].Trim(), action.Reason, now);
    }
}
