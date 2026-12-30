using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradingFlow.Domain.Signals;

namespace TradingFlow.Web.Pages;

/// <summary>One strategy version in one month: its signals, and the notes about days and stocks that were left out.</summary>
public sealed record SignalMonth(string Strategy, DateOnly Month, IReadOnlyList<SignalRow> Signals, int DaysChecked, IReadOnlyList<StrategyDayNote> Notes);

/// <summary>A recorded signal with its newest later prices.</summary>
public sealed record SignalRow(StrategySignal Signal, IReadOnlyDictionary<string, StrategySignalOutcome> Outcomes)
{
    /// <summary>The time in New York of a same-day signal, or null for a signal of a whole day, which is decided after midnight.</summary>
    public string? SignalTime => Signal.DecidedAtUtc < TradingFlow.Web.Services.PreparationCalendarAdapter.Utc(Signal.Day.AddDays(1), TimeOnly.MinValue) ? TradingFlow.Web.Services.Signals.OpeningRangeDayChecker.Clock(Signal.DecidedAtUtc) : null;

    /// <summary>The gain or loss since the next open as text, or "—" while the day has not come.</summary>
    public string Change(string kind) => Outcomes.GetValueOrDefault(kind)?.ReturnPercent is { } value ? value.ToString("+0.0;−0.0;0.0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "—";
}

/// <summary>Shows the signal record by strategy version and month. Nothing is added up over strategies or months, and nothing here can be changed.</summary>
[Authorize]
public sealed class SignalRecordModel(IStrategySignalStore store, TimeProvider clock) : PageModel
{
    // Older months stay in the database and are left out here to keep the page readable.
    private const int ShownMonths = 12;

    public IReadOnlyList<SignalMonth> Months { get; private set; } = [];

    /// <summary>Reads the record and groups it.</summary>
    public async Task OnGetAsync(CancellationToken token)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var since = new DateOnly(today.Year, today.Month, 1).AddMonths(1 - ShownMonths);
        Months = Group(await store.ReadAsync(since, token), await store.ReadNotesAsync(since, token));
    }

    /// <summary>One entry per strategy version and month, newest month first. A month with notes only is shown too, so days without a check stay visible.</summary>
    public static IReadOnlyList<SignalMonth> Group(IReadOnlyList<(StrategySignal Signal, IReadOnlyList<StrategySignalOutcome> Outcomes)> signals, IReadOnlyList<StrategyDayNote> notes)
    {
        var rows = signals.ToLookup(item => ($"{item.Signal.StrategyId}@{item.Signal.StrategyVersion}", FirstOf(item.Signal.Day)),
            item => new SignalRow(item.Signal, item.Outcomes.ToDictionary(outcome => outcome.Kind, StringComparer.Ordinal)));
        var left = notes.ToLookup(note => (note.Strategy, FirstOf(note.Day)));
        return rows.Select(same => same.Key).Union(left.Select(same => same.Key)).OrderByDescending(key => key.Item2).ThenBy(key => key.Item1, StringComparer.Ordinal)
            .Select(key => new SignalMonth(key.Item1, key.Item2, rows[key].ToArray(), left[key].Count(note => note.Reason == "checked"), left[key].Where(note => note.Reason != "checked").ToArray())).ToArray();
    }

    private static DateOnly FirstOf(DateOnly day) => new(day.Year, day.Month, 1);
}
