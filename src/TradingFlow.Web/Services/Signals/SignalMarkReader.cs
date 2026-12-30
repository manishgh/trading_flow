using Microsoft.Extensions.Caching.Memory;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>A day on which all rules of the strategy were met, for the chart.</summary>
public sealed record SignalMark(DateOnly Day, decimal Entry, decimal Stop, decimal? Target)
{
    /// <summary>The start of the candle for a same-day signal; null when the whole day is the candle.</summary>
    public DateTimeOffset? AtUtc { get; init; }

    /// <summary>"long" or "short" when it can differ from mark to mark; null when the strategy has one direction.</summary>
    public string? Direction { get; init; }
}

/// <summary>The marks of one strategy in one stock's chart, with a sentence on what they are.</summary>
public sealed record SignalMarks(string Strategy, string Direction, IReadOnlyList<SignalMark> Marks, string Note)
{
    /// <summary>After how many seconds the page asks again.</summary>
    public int RefreshSeconds { get; init; } = 3600;
}

/// <summary>
/// Calculates for past days on which of them the strategy's rules were met, with the same check that makes today's signals. The marks are not part of
/// the signal record: they are made today, with today's candles, whether or not the stock was on the list then.
/// </summary>
public sealed class SignalMarkReader(StrategySignalBook book, IStockStrategyEvidenceLoader evidence, ConfigCatalogService profiles, IMemoryCache cache, TimeProvider clock) : IDisposable
{
    // Earlier days are kept back for tests (docs/operating-boundaries.md), so the chart must not show results for them.
    internal static readonly DateOnly FirstDay = new(2025, 11, 1);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    // An answer with missing facts is asked again soon.
    private static readonly TimeSpan ShortLifetime = TimeSpan.FromMinutes(5);
    // One stock at a time keeps memory and Alpaca requests low.
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>Returns the marks, or null when the settings do not name the strategy.</summary>
    public async Task<SignalMarks?> ReadAsync(string symbol, string strategyKey, CancellationToken cancellationToken)
    {
        if ((await book.StrategiesAsync(cancellationToken)).SingleOrDefault(item => item.Key == strategyKey) is not { } strategy || StrategySignalBook.Settings(profiles) is not { } profile) return null;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), PreparationCalendarAdapter.Exchange).DateTime);
        // The last day's candle is final a few minutes after midnight, so the answers before and after that moment are kept apart.
        var key = $"signal-marks:{strategyKey}:{symbol}:{(clock.GetUtcNow() >= StrategySignalBook.FinalAt(today.AddDays(-1)) ? today : today.AddDays(-1))}";
        if (cache.TryGetValue(key, out SignalMarks? kept)) return kept;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(key, out kept)) return kept;
            var (marks, isComplete) = await CalculateAsync(AlpacaSymbolMapper.ToCanonicalSymbol(symbol), strategy, profile, today, cancellationToken);
            return cache.Set(key, marks, isComplete ? Lifetime : ShortLifetime);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => gate.Dispose();

    // Loads enough days before the first mark for the longest average, then checks day by day. The second value is false when a fact was missing on some day.
    private async Task<(SignalMarks Marks, bool IsComplete)> CalculateAsync(string symbol, StrategyOnLists strategy, BacktestRunConfig profile, DateOnly today, CancellationToken cancellationToken)
    {
        var longer = profile with { TimeWindow = profile.TimeWindow with { WarmupLookbackDays = today.DayNumber - FirstDay.DayNumber + profile.TimeWindow.WarmupLookbackDays } };
        // A year of news per stock is not loaded; the marks say that the news rule is left out.
        var needsNews = StrategyCapabilityInspector.EntryNeedsNews(strategy.Strategy.Definition);
        var rules = needsNews ? strategy.Strategy.Definition with { EntryRules = strategy.Strategy.Definition.EntryRules with { VetoFreshNewsHours = null } } : strategy.Strategy.Definition;
        var runtime = strategy.Strategy with { Definition = rules };
        var batch = await evidence.LoadAsync(longer, runtime, [symbol], cancellationToken);
        var direction = rules.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ? "short" : "long";
        if (batch.Stocks.GetValueOrDefault(symbol)?.Market is null) return (new(strategy.Key, direction, [], "No candles were returned for this stock."), false);
        var (marks, unknown) = (new List<SignalMark>(), new List<string>());
        var now = clock.GetUtcNow();
        foreach (var session in batch.Calendar.Values.Where(session => session.IsTradingDay && session.TradeDate >= FirstDay && StrategySignalBook.FinalAt(session.TradeDate) <= now).OrderBy(session => session.TradeDate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var check = StrategyDayChecker.Check(runtime, longer, symbol, batch, StrategySignalBook.FinalAt(session.TradeDate), isLive: false);
            if (check is { State: "signal", Day: { } day, Entry: { } entry, Stop: { } stop } && day == session.TradeDate) marks.Add(new(day, entry, stop, check.Target));
            else if (check.State == "missing") unknown.Add(check.Missing ?? "unknown reason");
        }

        return (new(strategy.Key, direction, marks, $"Days since {FirstDay:d MMM yyyy} on which all rules were met, calculated today. The stock may not have been on the evening list then. "
            + (rules.EntryRules.ExcludeDaysBeforeEarnings is null ? "Earnings dates are not checked." : "Earnings dates are known only since 6 Oct 2026; before that the earnings rule could not refuse a day.")
            + (needsNews ? " News is not checked for earlier days." : "")
            + (rules.Execution.NextDayStopOrder is null ? "" : " The entry is a stop order for the next day; a mark does not say that it was filled.")
            + (direction == "short" ? " Whether the shares could be borrowed on those days is not known." : "")
            + (unknown.Count > 0 ? $" {unknown.Count} days could not be checked, the last one because: {unknown[^1]}" : "")), unknown.Count == 0);
    }
}
