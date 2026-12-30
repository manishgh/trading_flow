namespace TradingFlow.Domain.Earnings;

/// <summary>
/// Read-only point-in-time earnings schedule entry representing an upcoming report date
/// and the UTC timestamp when that schedule row was first observed from a provider.
/// </summary>
public sealed record EarningsScheduleEntry(
    string Ticker,
    DateOnly ReportDateExchange,
    EarningsReleaseWindow ReleaseWindow,
    DateTimeOffset FirstSeenAtUtc);

/// <summary>
/// Observed date-range coverage of a static earnings schedule source used for honest
/// backtest diagnostics without fabricating historical schedule timestamps.
/// </summary>
public sealed record EarningsScheduleCoverage(
    DateOnly MinReportDateExchange,
    DateOnly MaxReportDateExchange,
    int EventCount);

/// <summary>
/// Shared read-only earnings schedule lookup consumed by backtest, paper, and live execution.
/// Implementations must strictly enforce point-in-time causality (<c>FirstSeenAtUtc &lt;= asOfUtc</c>).
/// </summary>
public interface IEarningsScheduleLookup
{
    /// <summary>
    /// Optional min/max report-date coverage of a loaded static schedule file; null for live repositories.
    /// </summary>
    EarningsScheduleCoverage? Coverage { get; }

    /// <summary>
    /// Whether all report dates through this day were read, so that a stock without a date has no report by then. If not, entries are refused, but the dates
    /// that are there still count for sales before a report.
    /// </summary>
    bool IsCompleteThrough(DateOnly reportDate) => true;

    /// <summary>
    /// Returns all known upcoming earnings schedule entries for <paramref name="ticker"/> whose report date falls
    /// in [<paramref name="fromExchangeDate"/>, <paramref name="toExchangeDate"/>] and whose
    /// <see cref="EarningsScheduleEntry.FirstSeenAtUtc"/> is at or before <paramref name="asOfUtc"/>.
    /// </summary>
    IReadOnlyList<EarningsScheduleEntry> GetKnownUpcomingEarnings(
        string ticker,
        DateTimeOffset asOfUtc,
        DateOnly fromExchangeDate,
        DateOnly toExchangeDate);
}

/// <summary>Says whether the stored earnings dates are complete, because a stock without a stored date looks the same as one whose date was never read.</summary>
public interface IUpcomingEarningsDates
{
    /// <summary>Whether all dates from today through this one were read from the provider not long ago.</summary>
    bool AreKnownThrough(DateOnly reportDate);
}

/// <summary>
/// Optional async batch prefetcher implemented by database- or network-backed <see cref="IEarningsScheduleLookup"/>
/// providers so a live poll can load all active tickers in one cancellable async query before parallel evaluation.
/// </summary>
public interface IPollEarningsSchedulePrefetcher
{
    /// <summary>
    /// Asynchronously loads all schedule rows for <paramref name="tickers"/> whose report dates fall within
    /// [<paramref name="fromExchangeDate"/>, <paramref name="toExchangeDate"/>] into an immutable in-memory
    /// <see cref="IEarningsScheduleLookup"/> snapshot for zero-I/O per-ticker queries during a poll.
    /// </summary>
    Task<IEarningsScheduleLookup> PrefetchAsync(
        IReadOnlyCollection<string> tickers,
        DateOnly fromExchangeDate,
        DateOnly toExchangeDate,
        CancellationToken cancellationToken);
}
