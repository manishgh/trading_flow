using TradingFlow.Domain.Earnings;

namespace TradingFlow.Data.Earnings;

/// <summary>
/// Immutable, lock-free in-memory <see cref="IEarningsScheduleLookup"/> serving O(log N) binary-searched
/// point-in-time queries with strict <c>FirstSeenAtUtc &lt;= asOfUtc</c> causality enforcement.
/// Used for per-poll prefetched snapshots in live/paper execution and static schedule tests.
/// </summary>
public sealed class InMemoryEarningsScheduleLookup : IEarningsScheduleLookup
{
    private readonly Dictionary<string, EarningsScheduleEntry[]> _entriesByTicker;

    private InMemoryEarningsScheduleLookup(
        Dictionary<string, EarningsScheduleEntry[]> entriesByTicker,
        EarningsScheduleCoverage? coverage)
    {
        _entriesByTicker = entriesByTicker;
        Coverage = coverage;
    }

    /// <summary>
    /// Optional min/max report-date coverage of the snapshot; null for dynamic live-poll prefetches.
    /// </summary>
    public EarningsScheduleCoverage? Coverage { get; }

    // The last day through which all dates were read; without one they are complete.
    private DateOnly? CompleteThrough { get; init; }

    /// <inheritdoc />
    public bool IsCompleteThrough(DateOnly reportDate) => CompleteThrough is not { } last || reportDate <= last;

    /// <summary>
    /// Builds an immutable per-ticker indexed snapshot from <paramref name="entries"/>, preserving
    /// <see cref="EarningsScheduleEntry.FirstSeenAtUtc"/> in UTC for causal per-decision filtering.
    /// </summary>
    public static InMemoryEarningsScheduleLookup Create(
        IEnumerable<EarningsScheduleEntry> entries,
        bool computeCoverage = false,
        DateOnly? completeThrough = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var grouped = new Dictionary<string, List<EarningsScheduleEntry>>(StringComparer.OrdinalIgnoreCase);
        DateOnly? minDate = null;
        DateOnly? maxDate = null;
        var totalCount = 0;

        foreach (var raw in entries)
        {
            if (String.IsNullOrWhiteSpace(raw.Ticker))
            {
                continue;
            }

            var ticker = raw.Ticker.Trim().ToUpperInvariant();
            var normalized = raw with
            {
                Ticker = ticker,
                FirstSeenAtUtc = raw.FirstSeenAtUtc.ToUniversalTime()
            };

            if (!grouped.TryGetValue(ticker, out var list))
            {
                list = [];
                grouped[ticker] = list;
            }

            list.Add(normalized);
            totalCount++;
            if (computeCoverage)
            {
                if (minDate is null || normalized.ReportDateExchange < minDate.Value)
                {
                    minDate = normalized.ReportDateExchange;
                }

                if (maxDate is null || normalized.ReportDateExchange > maxDate.Value)
                {
                    maxDate = normalized.ReportDateExchange;
                }
            }
        }

        var indexed = new Dictionary<string, EarningsScheduleEntry[]>(grouped.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (ticker, list) in grouped)
        {
            list.Sort(CompareEntries);
            indexed[ticker] = list.ToArray();
        }

        var coverage = computeCoverage && totalCount > 0 && minDate is { } min && maxDate is { } max
            ? new EarningsScheduleCoverage(min, max, totalCount)
            : null;
        return new InMemoryEarningsScheduleLookup(indexed, coverage) { CompleteThrough = completeThrough };
    }

    /// <summary>
    /// Performs an O(log N) binary-search lookup for <paramref name="ticker"/> over
    /// [<paramref name="fromExchangeDate"/>, <paramref name="toExchangeDate"/>] and strictly enforces
    /// <c>FirstSeenAtUtc &lt;= asOfUtc</c>.
    /// </summary>
    public IReadOnlyList<EarningsScheduleEntry> GetKnownUpcomingEarnings(
        string ticker,
        DateTimeOffset asOfUtc,
        DateOnly fromExchangeDate,
        DateOnly toExchangeDate)
    {
        if (String.IsNullOrWhiteSpace(ticker) ||
            toExchangeDate < fromExchangeDate ||
            !_entriesByTicker.TryGetValue(ticker.Trim(), out var series) ||
            series.Length == 0)
        {
            return Array.Empty<EarningsScheduleEntry>();
        }

        var startIndex = LowerBound(series, fromExchangeDate);
        if (startIndex >= series.Length || series[startIndex].ReportDateExchange > toExchangeDate)
        {
            return Array.Empty<EarningsScheduleEntry>();
        }

        var cutoffUtc = asOfUtc.ToUniversalTime();
        List<EarningsScheduleEntry>? matches = null;
        for (var i = startIndex; i < series.Length; i++)
        {
            var entry = series[i];
            if (entry.ReportDateExchange > toExchangeDate)
            {
                break;
            }

            if (entry.FirstSeenAtUtc <= cutoffUtc)
            {
                matches ??= [];
                matches.Add(entry);
            }
        }

        return matches is null ? Array.Empty<EarningsScheduleEntry>() : matches;
    }

    // Returns the lowest index in sorted entries whose ReportDateExchange >= targetDate.
    private static int LowerBound(EarningsScheduleEntry[] entries, DateOnly targetDate)
    {
        var lo = 0;
        var hi = entries.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (entries[mid].ReportDateExchange < targetDate)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    // Orders entries deterministically by ReportDateExchange ascending, then FirstSeenAtUtc ascending.
    private static int CompareEntries(EarningsScheduleEntry left, EarningsScheduleEntry right)
    {
        var dateComparison = left.ReportDateExchange.CompareTo(right.ReportDateExchange);
        return dateComparison != 0
            ? dateComparison
            : left.FirstSeenAtUtc.CompareTo(right.FirstSeenAtUtc);
    }
}
