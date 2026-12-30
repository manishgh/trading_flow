using TradingFlow.Domain.Earnings;

namespace TradingFlow.Data.Earnings;

/// <summary>
/// Read-only earnings schedule lookup backed by <see cref="IEarningsRepository"/> for paper and live execution.
/// Implements <see cref="IPollEarningsSchedulePrefetcher"/> so live polls load all active tickers in one async query
/// without blocking worker threads or issuing N+1 SQLite reads. Strictly enforces <c>FirstSeenAtUtc &lt;= asOfUtc</c>.
/// </summary>
public sealed class RepositoryEarningsScheduleLookup(IEarningsRepository repository, IUpcomingEarningsDates? upcoming = null)
    : IEarningsScheduleLookup, IPollEarningsSchedulePrefetcher
{
    private readonly IEarningsRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    /// <summary>
    /// Live repositories query dynamic upcoming windows rather than a bounded static archive, so coverage bounds are null.
    /// </summary>
    public EarningsScheduleCoverage? Coverage => null;

    /// <inheritdoc />
    public bool IsCompleteThrough(DateOnly reportDate) => upcoming?.AreKnownThrough(reportDate) != false;

    /// <summary>
    /// Asynchronously fetches all upcoming earnings rows for <paramref name="tickers"/> across
    /// [<paramref name="fromExchangeDate"/>, <paramref name="toExchangeDate"/>] in a single cancellable repository call
    /// and returns an immutable <see cref="InMemoryEarningsScheduleLookup"/> snapshot for the poll, which knows whether all
    /// dates of the period were read.
    /// </summary>
    public async Task<IEarningsScheduleLookup> PrefetchAsync(
        IReadOnlyCollection<string> tickers,
        DateOnly fromExchangeDate,
        DateOnly toExchangeDate,
        CancellationToken cancellationToken)
    {
        if (tickers is null || tickers.Count == 0 || toExchangeDate < fromExchangeDate)
        {
            return InMemoryEarningsScheduleLookup.Create(Array.Empty<EarningsScheduleEntry>());
        }

        var normalizedTickers = tickers
            .Select(ticker => ticker.Trim().ToUpperInvariant())
            .Where(ticker => ticker.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (normalizedTickers.Length == 0)
        {
            return InMemoryEarningsScheduleLookup.Create(Array.Empty<EarningsScheduleEntry>());
        }

        DateOnly? completeThrough = IsCompleteThrough(toExchangeDate) ? null : DateOnly.MinValue;
        // Finviz writes a share class with a dash, Alpaca with a dot.
        var askedNames = normalizedTickers.ToLookup(ProviderName, StringComparer.Ordinal);
        var events = await _repository.GetCalendarAsync(
            fromExchangeDate,
            toExchangeDate,
            askedNames.Select(asked => asked.Key).ToArray(),
            cancellationToken);
        var entries = new List<EarningsScheduleEntry>(events.Count);
        foreach (var item in events)
        {
            if (String.IsNullOrWhiteSpace(item.Ticker) ||
                item.ReportDateExchange < fromExchangeDate ||
                item.ReportDateExchange > toExchangeDate)
            {
                continue;
            }

            entries.AddRange(askedNames[item.Ticker.Trim().ToUpperInvariant()].Select(asked =>
                new EarningsScheduleEntry(asked, item.ReportDateExchange, item.ReleaseWindow, item.FirstSeenAtUtc.ToUniversalTime())));
        }

        return InMemoryEarningsScheduleLookup.Create(entries, completeThrough: completeThrough);
    }

    /// <summary>
    /// Queries <see cref="IEarningsRepository.GetCalendarAsync"/> for <paramref name="ticker"/> over
    /// [<paramref name="fromExchangeDate"/>, <paramref name="toExchangeDate"/>] and retains only rows first observed
    /// at or before <paramref name="asOfUtc"/> (UTC).
    /// </summary>
    public IReadOnlyList<EarningsScheduleEntry> GetKnownUpcomingEarnings(
        string ticker,
        DateTimeOffset asOfUtc,
        DateOnly fromExchangeDate,
        DateOnly toExchangeDate)
    {
        if (String.IsNullOrWhiteSpace(ticker) || toExchangeDate < fromExchangeDate)
        {
            return Array.Empty<EarningsScheduleEntry>();
        }

        var normalizedTicker = ticker.Trim().ToUpperInvariant();
        var cutoffUtc = asOfUtc.ToUniversalTime();
        var events = _repository
            .GetCalendarAsync(fromExchangeDate, toExchangeDate, [ProviderName(normalizedTicker)], CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        if (events.Count == 0)
        {
            return Array.Empty<EarningsScheduleEntry>();
        }

        var results = new List<EarningsScheduleEntry>();
        foreach (var item in events)
        {
            var firstSeenUtc = item.FirstSeenAtUtc.ToUniversalTime();
            if (firstSeenUtc > cutoffUtc ||
                item.ReportDateExchange < fromExchangeDate ||
                item.ReportDateExchange > toExchangeDate)
            {
                continue;
            }

            results.Add(new EarningsScheduleEntry(
                normalizedTicker,
                item.ReportDateExchange,
                item.ReleaseWindow,
                firstSeenUtc));
        }

        if (results.Count > 1)
        {
            results.Sort(CompareEntries);
        }

        return results;
    }

    // The name under which the calendar stores a stock.
    private static string ProviderName(string ticker) => ticker.Replace('.', '-');

    // Orders entries deterministically by exchange report date ascending, then earliest observation UTC timestamp.
    private static int CompareEntries(EarningsScheduleEntry left, EarningsScheduleEntry right)
    {
        var dateComparison = left.ReportDateExchange.CompareTo(right.ReportDateExchange);
        return dateComparison != 0
            ? dateComparison
            : left.FirstSeenAtUtc.CompareTo(right.FirstSeenAtUtc);
    }
}
