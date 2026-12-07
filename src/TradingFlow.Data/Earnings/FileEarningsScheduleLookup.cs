using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Earnings;

namespace TradingFlow.Data.Earnings;

/// <summary>
/// Immutable, in-memory cached read-only earnings schedule lookup for backtests.
/// Loads once from either a read-only SQLite database containing <c>EarningsCalendarEvents</c>
/// (opened strictly with <c>Mode=ReadOnly</c>; never creates or writes a database) or a JSON schedule array file,
/// serving O(log N) per-ticker point-in-time lookups without repeated disk or SQLite queries.
/// </summary>
public sealed class FileEarningsScheduleLookup : IEarningsScheduleLookup
{
    private static readonly byte[] SqliteHeaderMagic = "SQLite format 3\0"u8.ToArray();

    private readonly Dictionary<string, EarningsScheduleEntry[]> _entriesByTicker;

    private FileEarningsScheduleLookup(
        Dictionary<string, EarningsScheduleEntry[]> entriesByTicker,
        EarningsScheduleCoverage? coverage)
    {
        _entriesByTicker = entriesByTicker;
        Coverage = coverage;
    }

    /// <summary>
    /// Observed min/max <see cref="EarningsScheduleEntry.ReportDateExchange"/> across all loaded rows, or null when empty.
    /// </summary>
    public EarningsScheduleCoverage? Coverage { get; }

    /// <summary>
    /// Opens and loads an earnings schedule from a read-only SQLite database or JSON file at <paramref name="path"/>.
    /// Throws <see cref="FileNotFoundException"/> when the file does not exist and never creates or mutates any database.
    /// </summary>
    public static FileEarningsScheduleLookup Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Earnings schedule file was not found: '{fullPath}'.", fullPath);
        }

        var rawEntries = IsSqliteFile(fullPath)
            ? ReadFromSqliteReadOnly(fullPath)
            : ReadFromJsonFile(fullPath);

        return FromEntries(rawEntries);
    }

    /// <summary>
    /// Builds an in-memory <see cref="FileEarningsScheduleLookup"/> directly from schedule entries (for unit tests and diagnostics).
    /// </summary>
    public static FileEarningsScheduleLookup FromEntries(IEnumerable<EarningsScheduleEntry> entries)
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
            if (minDate is null || normalized.ReportDateExchange < minDate.Value)
            {
                minDate = normalized.ReportDateExchange;
            }

            if (maxDate is null || normalized.ReportDateExchange > maxDate.Value)
            {
                maxDate = normalized.ReportDateExchange;
            }
        }

        var indexed = new Dictionary<string, EarningsScheduleEntry[]>(grouped.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (ticker, list) in grouped)
        {
            list.Sort(CompareEntries);
            indexed[ticker] = list.ToArray();
        }

        var coverage = totalCount > 0 && minDate is { } min && maxDate is { } max
            ? new EarningsScheduleCoverage(min, max, totalCount)
            : null;
        return new FileEarningsScheduleLookup(indexed, coverage);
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

    // Detects SQLite files via the standard 16-byte header magic (falling back to file extension only when empty).
    private static bool IsSqliteFile(string fullPath)
    {
        var extension = Path.GetExtension(fullPath);
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Span<byte> header = stackalloc byte[16];
        using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (stream.Length >= 16)
            {
                var read = stream.Read(header);
                if (read == 16 && header.SequenceEqual(SqliteHeaderMagic))
                {
                    return true;
                }
            }
        }

        return extension.Equals(".db", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase);
    }

    // Queries EarningsCalendarEvents using a strictly read-only SQLite connection (Mode=ReadOnly, Pooling=False).
    private static List<EarningsScheduleEntry> ReadFromSqliteReadOnly(string fullPath)
    {
        var entries = new List<EarningsScheduleEntry>();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT Ticker, ReportDateExchange, ReleaseWindow, FirstSeenAtUtc FROM EarningsCalendarEvents;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(3))
            {
                continue;
            }

            var ticker = reader.GetString(0).Trim().ToUpperInvariant();
            if (ticker.Length == 0)
            {
                continue;
            }

            var reportDate = ParseReportDate(reader.GetValue(1));
            var releaseWindow = reader.IsDBNull(2)
                ? EarningsReleaseWindow.Unknown
                : ParseReleaseWindow(reader.GetValue(2));
            var firstSeenUtc = ParseUtcTimestamp(reader.GetValue(3));
            entries.Add(new EarningsScheduleEntry(ticker, reportDate, releaseWindow, firstSeenUtc));
        }

        return entries;
    }

    // Reads a JSON array of earnings schedule records using case-insensitive field matching.
    private static List<EarningsScheduleEntry> ReadFromJsonFile(string fullPath)
    {
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException(
                $"Earnings schedule JSON file '{fullPath}' must contain a JSON array of schedule entries.");
        }

        var entries = new List<EarningsScheduleEntry>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(
                    $"Earnings schedule JSON file '{fullPath}' contains a non-object element.");
            }

            var ticker = RequireJsonString(element, "Ticker").Trim().ToUpperInvariant();
            var reportDate = DateOnly.Parse(RequireJsonString(element, "ReportDateExchange"), CultureInfo.InvariantCulture);
            var releaseWindow = ReadOptionalJsonReleaseWindow(element, "ReleaseWindow");
            var firstSeenRaw = RequireJsonString(element, "FirstSeenAtUtc");
            var firstSeenUtc = DateTimeOffset.Parse(firstSeenRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
                .ToUniversalTime();
            entries.Add(new EarningsScheduleEntry(ticker, reportDate, releaseWindow, firstSeenUtc));
        }

        return entries;
    }

    // Parses DateOnly stored as ISO text ("yyyy-MM-dd") or DateTime from SQLite.
    private static DateOnly ParseReportDate(object value) => value switch
    {
        DateOnly date => date,
        DateTime dt => DateOnly.FromDateTime(dt),
        string text => DateOnly.Parse(text.Trim()[..Math.Min(10, text.Trim().Length)], CultureInfo.InvariantCulture),
        _ => DateOnly.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture)
    };

    // Parses UTC DateTimeOffset stored as ISO-8601 text or DateTime from SQLite.
    private static DateTimeOffset ParseUtcTimestamp(object value) => value switch
    {
        DateTimeOffset dto => dto.ToUniversalTime(),
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        string text => DateTimeOffset.Parse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime(),
        _ => DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime()
    };

    // Parses EarningsReleaseWindow from EF string conversion, shorthand aliases (BMO/AMC), or integer enum values.
    private static EarningsReleaseWindow ParseReleaseWindow(object value)
    {
        if (value is long longValue && Enum.IsDefined(typeof(EarningsReleaseWindow), (int)longValue))
        {
            return (EarningsReleaseWindow)(int)longValue;
        }

        if (value is int intValue && Enum.IsDefined(typeof(EarningsReleaseWindow), intValue))
        {
            return (EarningsReleaseWindow)intValue;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        if (String.IsNullOrWhiteSpace(text))
        {
            return EarningsReleaseWindow.Unknown;
        }

        if (Int32.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) &&
            Enum.IsDefined(typeof(EarningsReleaseWindow), numeric))
        {
            return (EarningsReleaseWindow)numeric;
        }

        if (Enum.TryParse<EarningsReleaseWindow>(text, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return text.ToUpperInvariant() switch
        {
            "BMO" or "BEFORE_MARKET_OPEN" or "BEFOREOPEN" => EarningsReleaseWindow.BeforeMarketOpen,
            "AMC" or "AFTER_MARKET_CLOSE" or "AFTERCLOSE" => EarningsReleaseWindow.AfterMarketClose,
            "DURING" or "DURING_MARKET" or "INTRADAY" => EarningsReleaseWindow.DuringMarket,
            _ => EarningsReleaseWindow.Unknown
        };
    }

    // Finds a required string property case-insensitively on a JSON object.
    private static string RequireJsonString(JsonElement element, string propertyName)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String &&
                !String.IsNullOrWhiteSpace(property.Value.GetString()))
            {
                return property.Value.GetString()!;
            }
        }

        throw new InvalidDataException($"Earnings schedule JSON entry is missing required string property '{propertyName}'.");
    }

    // Reads an optional ReleaseWindow property (string or integer) case-insensitively on a JSON object.
    private static EarningsReleaseWindow ReadOptionalJsonReleaseWindow(JsonElement element, string propertyName)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return property.Value.ValueKind switch
            {
                JsonValueKind.String => ParseReleaseWindow(property.Value.GetString() ?? String.Empty),
                JsonValueKind.Number when property.Value.TryGetInt32(out var code) => ParseReleaseWindow(code),
                _ => EarningsReleaseWindow.Unknown
            };
        }

        return EarningsReleaseWindow.Unknown;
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

    // Orders entries by ReportDateExchange ascending, then FirstSeenAtUtc ascending for deterministic lookups.
    private static int CompareEntries(EarningsScheduleEntry left, EarningsScheduleEntry right)
    {
        var dateComparison = left.ReportDateExchange.CompareTo(right.ReportDateExchange);
        return dateComparison != 0
            ? dateComparison
            : left.FirstSeenAtUtc.CompareTo(right.FirstSeenAtUtc);
    }
}
