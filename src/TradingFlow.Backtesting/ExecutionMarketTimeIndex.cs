using TradingFlow.Domain.Market;

namespace TradingFlow.Backtesting;

/// <summary>Reads an already verified execution timeline without retaining the complete market history in the portfolio book.</summary>
internal interface IExecutionMarketTimeIndex
{
    // Query verified source coverage without inspecting future price values.
    bool ContainsBar(string symbol, string timeframe, DateTimeOffset startUtc);
    // Keep duplicate failures attached to their original consumed slice.
    bool HasDuplicateBar(string symbol, string timeframe, DateTimeOffset startUtc);
    // Supply the existing data-ended holding rule with dates only.
    IReadOnlyDictionary<string, DateOnly> LastDailySessionsThrough(DateOnly finalSession);
    // Preserve the classification of any derived decision-hour opening windows.
    IReadOnlyDictionary<(string Symbol, DateTimeOffset Start), string> WindowKinds { get; }
    // Order rows by availability, source start, normalized symbol and timeframe duration, as the reference coordinator does.
    IExecutionTimelineCursor OpenTimeline();
}

/// <summary>The store owns paging; the caller owns this forward-only cursor and completes the portfolio only at the global cutoff.</summary>
internal interface IExecutionTimelineCursor : IDisposable
{
    // Peek at one immutable row; paging must not finalize the account or advance its clock.
    bool TryPeek(out ExecutionTimelineBar bar);
    // Consume the current source row once and release any evictable page.
    void MoveNext();
    // Seek past completed rows only when the coordinator has no exposure requiring those rows.
    void SkipThrough(DateTimeOffset availableAtUtc);
}

/// <summary>A canonical source bar with the same start, completion and receipt clocks used by the existing simulator.</summary>
internal sealed record ExecutionTimelineBar(OhlcvBar Bar, DateTimeOffset StartUtc,
    DateTimeOffset EndUtc, DateTimeOffset AvailableAtUtc);
