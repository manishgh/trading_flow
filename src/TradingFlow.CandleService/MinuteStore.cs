using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using static TradingFlow.CandleService.Database;
using static TradingFlow.CandleService.StoredTime;

namespace TradingFlow.CandleService;

/// <summary>
/// The unbroken period for which every answer about a stock was complete. A minute inside it without a candle had no trades.
/// From AddedDay on the stock is in the finished-day files. The days from HistoryDay until then get a file of their own: the days before
/// it was first asked for, or those it missed while no list had it.
/// </summary>
public sealed record Coverage(DateTimeOffset From, DateTimeOffset Until, DateOnly HistoryDay, DateOnly AddedDay);

/// <summary>
/// The journal: every one-minute candle in the order it arrived, the stocks to collect and how far each one is read.
/// Rows are only ever added. A changed candle becomes a new row, and the earlier one stays.
/// </summary>
public sealed class MinuteStore(CandleServiceSettings settings, TimeProvider? clock = null)
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS candles (
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            symbol TEXT NOT NULL,
            start_us INTEGER NOT NULL,
            received_us INTEGER NOT NULL,
            open REAL NOT NULL,
            high REAL NOT NULL,
            low REAL NOT NULL,
            close REAL NOT NULL,
            volume INTEGER NOT NULL,
            average_price REAL NULL,
            trade_count INTEGER NULL,
            arrival TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_candles_stock ON candles (symbol, start_us, sequence);
        CREATE TABLE IF NOT EXISTS lists (name TEXT PRIMARY KEY) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS registrations (name TEXT NOT NULL, symbol TEXT NOT NULL, PRIMARY KEY (name, symbol)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS coverage (symbol TEXT PRIMARY KEY, from_us INTEGER NOT NULL, until_us INTEGER NOT NULL, history_day TEXT NOT NULL, added_day TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS registered (symbol TEXT NOT NULL, from_us INTEGER NULL, until_us INTEGER NULL);
        """;

    private const string Columns = "symbol, start_us, received_us, open, high, low, close, volume, average_price, trade_count, arrival, sequence";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly string path = Path.Combine(settings.ServiceRoot, "journal", "minutes.db");
    private readonly Lock writing = new();
    private readonly ConcurrentDictionary<string, long> newest = new(StringComparer.Ordinal);
    // What was stored last, read once after each change, because it is asked for every second.
    private volatile IReadOnlyList<string> symbols = [];
    private volatile IReadOnlyDictionary<string, Coverage> coverage = new Dictionary<string, Coverage>();
    private long lastSequence;
    private volatile bool isOpen;

    /// <summary>False until the file could be opened.</summary>
    public bool IsOpen => isOpen;

    /// <summary>The number of the newest row.</summary>
    public long LastSequence => Volatile.Read(ref lastSequence);

    /// <summary>The end of the newest candle that arrived since the start of the service, downloaded history not counted, or null.</summary>
    public DateTimeOffset? NewestCandle { get; private set; }

    /// <summary>Every stock that at least one list asks for.</summary>
    public IReadOnlyList<string> Symbols => symbols;

    /// <summary>How far every stock ever collected is read.</summary>
    public IReadOnlyDictionary<string, Coverage> Coverage => coverage;

    /// <summary>The number of a stock's newest row since the start of the service, or 0.</summary>
    public long LastSequenceOf(string symbol) => newest.GetValueOrDefault(symbol);

    /// <summary>Creates the tables when needed. The data folder's drive must already be present.</summary>
    public void Open()
    {
        Create(path, Schema);
        using var connection = Database.Open(path);
        using var command = Command(connection, "SELECT COALESCE(MAX(sequence), 0) FROM candles");
        Volatile.Write(ref lastSequence, (long)command.ExecuteScalar()!);
        symbols = ReadSymbols(connection);
        coverage = ReadCoverage(connection);
        using var started = Command(connection, "INSERT INTO registered (symbol) SELECT DISTINCT symbol FROM registrations WHERE NOT EXISTS (SELECT 1 FROM registered)");
        started.ExecuteNonQuery();
        isOpen = true;
    }

    // Notes which stocks were asked for from when until when. For stocks that were asked for before this was noted the start is empty.
    private void NoteRegistered(SqliteConnection connection)
    {
        using var command = Command(connection, """
            UPDATE registered SET until_us = $now WHERE until_us IS NULL AND symbol NOT IN (SELECT symbol FROM registrations);
            INSERT INTO registered (symbol, from_us) SELECT DISTINCT symbol, $now FROM registrations WHERE symbol NOT IN (SELECT symbol FROM registered WHERE until_us IS NULL);
            """, ("$now", Microseconds((clock ?? TimeProvider.System).GetUtcNow())));
        command.ExecuteNonQuery();
    }

    /// <summary>When each stock was on at least one list, oldest first. An empty start means before this was noted, an empty end means still.</summary>
    public ILookup<string, (DateTimeOffset? From, DateTimeOffset? Until)> ReadRegistered()
    {
        using var connection = Database.Open(path);
        using var command = Command(connection, "SELECT symbol, from_us, until_us FROM registered ORDER BY rowid");
        return ReadAll(command, row => (Symbol: row.GetString(0), From: row.IsDBNull(1) ? (DateTimeOffset?)null : Time(row.GetInt64(1)), Until: row.IsDBNull(2) ? (DateTimeOffset?)null : Time(row.GetInt64(2))))
            .ToLookup(row => row.Symbol, row => (row.From, row.Until), StringComparer.Ordinal);
    }

    // Reads the stocks of all lists.
    private static IReadOnlyList<string> ReadSymbols(SqliteConnection connection)
    {
        using var command = Command(connection, "SELECT DISTINCT symbol FROM registrations ORDER BY symbol");
        return ReadAll(command, row => row.GetString(0));
    }

    /// <summary>Every list whose name starts with this text, with its stocks.</summary>
    public IReadOnlyDictionary<string, string[]> Lists(string prefix)
    {
        using var connection = Database.Open(path);
        using var command = Command(connection, "SELECT l.name, r.symbol FROM lists l LEFT JOIN registrations r ON r.name = l.name ORDER BY l.name, r.symbol");
        return ReadAll(command, row => (Name: row.GetString(0), Symbol: row.IsDBNull(1) ? null : row.GetString(1))).Where(row => row.Name.StartsWith(prefix, StringComparison.Ordinal))
            .GroupBy(row => row.Name[prefix.Length..], row => row.Symbol, StringComparer.Ordinal).ToDictionary(list => list.Key, list => list.OfType<string>().ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Removes one list. Stocks that no other list has are not collected any longer; their candles stay.</summary>
    public void Unregister(string name)
    {
        lock (writing)
        {
            using var connection = Database.Open(path);
            using var command = Command(connection, "DELETE FROM registrations WHERE name = $name; DELETE FROM lists WHERE name = $name", ("$name", name));
            command.ExecuteNonQuery();
            NoteRegistered(connection);
            symbols = ReadSymbols(connection);
        }
    }

    /// <summary>
    /// Replaces the stocks of one named list. Returns false and changes nothing when all lists together would exceed the limit
    /// and have more stocks than before; held stocks can take them over it.
    /// Stocks that leave and are in no other list are not collected any longer; their candles stay.
    /// </summary>
    public bool Register(string name, IReadOnlyCollection<string> stocks, int limit)
    {
        lock (writing)
        {
            using var connection = Database.Open(path);
            using var transaction = connection.BeginTransaction();
            using var remove = Command(connection, "INSERT OR IGNORE INTO lists (name) VALUES ($name); DELETE FROM registrations WHERE name = $name", ("$name", name));
            remove.ExecuteNonQuery();
            foreach (var symbol in stocks)
            {
                using var add = Command(connection, "INSERT OR IGNORE INTO registrations (name, symbol) VALUES ($name, $symbol)", ("$name", name), ("$symbol", symbol));
                add.ExecuteNonQuery();
            }

            using var count = Command(connection, "SELECT COUNT(DISTINCT symbol) FROM registrations");
            if ((long)count.ExecuteScalar()! is var total && total > limit && total > symbols.Count) return false;
            NoteRegistered(connection);
            transaction.Commit();
            symbols = ReadSymbols(connection);
            return true;
        }
    }

    // Reads how far every stock is read.
    private static Dictionary<string, Coverage> ReadCoverage(SqliteConnection connection)
    {
        using var command = Command(connection, "SELECT symbol, from_us, until_us, history_day, added_day FROM coverage");
        return ReadAll(command, row => (Symbol: row.GetString(0), Coverage: new Coverage(Time(row.GetInt64(1)), Time(row.GetInt64(2)), Day(row.GetString(3)), Day(row.GetString(4)))))
            .ToDictionary(row => row.Symbol, row => row.Coverage, StringComparer.Ordinal);
    }

    /// <summary>
    /// Stores the candles that are new or changed together with how far the stocks are now read, all or nothing.
    /// Returns how many rows were added. An existing row for the same minute with the same values adds nothing.
    /// </summary>
    public int Save(IEnumerable<Candle> candles, IReadOnlyDictionary<string, Coverage> covered)
    {
        lock (writing)
        {
            using var connection = Database.Open(path);
            using var transaction = connection.BeginTransaction();
            var added = new Dictionary<string, long>(StringComparer.Ordinal);
            var count = 0;
            var end = NewestCandle;
            foreach (var candle in candles)
            {
                if (Insert(connection, candle) is not { } sequence) continue;
                added[candle.Symbol] = sequence;
                if (candle.Arrival != Arrival.History && !(candle.End <= end)) end = candle.End;
                count++;
            }

            foreach (var (symbol, read) in covered) Cover(connection, symbol, read);
            transaction.Commit();
            NewestCandle = end;
            if (covered.Count > 0) coverage = ReadCoverage(connection);
            foreach (var (symbol, sequence) in added) newest[symbol] = sequence;
            if (count > 0) Volatile.Write(ref lastSequence, added.Values.Max());
            return count;
        }
    }

    /// <summary>A stock's candles that start in the period, oldest first; of a corrected candle only the last version unless all are asked for.</summary>
    public IReadOnlyList<Candle> Read(string symbol, DateTimeOffset from, DateTimeOffset before, bool allVersions = false)
    {
        using var connection = Database.Open(path);
        return Read(connection, symbol, from, before, allVersions);
    }

    /// <summary>The last versions of a stock's candles in several periods, read over one connection because opening one costs more than a short read.</summary>
    public IReadOnlyList<IReadOnlyList<Candle>> Read(string symbol, IEnumerable<(DateTimeOffset From, DateTimeOffset Before)> periods)
    {
        using var connection = Database.Open(path);
        return periods.Select(period => Read(connection, symbol, period.From, period.Before, allVersions: false)).ToArray();
    }

    // Reads one period; the rows of one minute stand together, the newest last.
    private static IReadOnlyList<Candle> Read(SqliteConnection connection, string symbol, DateTimeOffset from, DateTimeOffset before, bool allVersions)
    {
        using var command = Command(connection, $"SELECT {Columns} FROM candles WHERE symbol = $symbol AND start_us >= $from AND start_us < $before ORDER BY start_us, sequence",
            ("$symbol", symbol), ("$from", Microseconds(from)), ("$before", Microseconds(before)));
        var rows = ReadAll(command, ReadCandle);
        return allVersions ? rows : rows.Where((row, index) => index == rows.Count - 1 || rows[index + 1].Start != row.Start).ToArray();
    }

    /// <summary>The rows after a number, in the order they arrived, without downloaded history.</summary>
    public IReadOnlyList<Candle> ReadAfter(long sequence, int limit)
    {
        using var connection = Database.Open(path);
        using var command = Command(connection, $"SELECT {Columns} FROM candles WHERE sequence > $sequence AND arrival <> '{Arrival.History}' ORDER BY sequence LIMIT $limit",
            ("$sequence", sequence), ("$limit", limit));
        return ReadAll(command, ReadCandle);
    }

    /// <summary>The start of the oldest of a stock's last so many minutes with trades, or null when it has none.</summary>
    public DateTimeOffset? StartOfLast(string symbol, int minutes)
    {
        using var connection = Database.Open(path);
        using var command = Command(connection, "SELECT MIN(start_us) FROM (SELECT DISTINCT start_us FROM candles WHERE symbol = $symbol ORDER BY start_us DESC LIMIT $minutes)",
            ("$symbol", symbol), ("$minutes", minutes));
        return command.ExecuteScalar() is long start ? Time(start) : null;
    }

    /// <summary>When the first row after a number arrived, without downloaded history, or null when there is none.</summary>
    public DateTimeOffset? ReceivedAfter(long sequence)
    {
        using var connection = Database.Open(path);
        using var command = Command(connection, $"SELECT received_us FROM candles WHERE sequence > $sequence AND arrival <> '{Arrival.History}' ORDER BY sequence LIMIT 1", ("$sequence", sequence));
        return command.ExecuteScalar() is long received ? Time(received) : null;
    }

    // Adds a row unless the newest one for this minute says the same. A changed candle is marked as a correction.
    private static long? Insert(SqliteConnection connection, Candle candle)
    {
        using var find = Command(connection, $"SELECT {Columns} FROM candles WHERE symbol = $symbol AND start_us = $start ORDER BY sequence DESC LIMIT 1",
            ("$symbol", candle.Symbol), ("$start", Microseconds(candle.Start)));
        var before = ReadAll(find, ReadCandle).SingleOrDefault();
        if (before is not null && before.HasSameValues(candle)) return null;
        using var insert = Command(connection, """
            INSERT INTO candles (symbol, start_us, received_us, open, high, low, close, volume, average_price, trade_count, arrival)
            VALUES ($symbol, $start, $received, $open, $high, $low, $close, $volume, $average, $trades, $arrival) RETURNING sequence
            """, ("$symbol", candle.Symbol), ("$start", Microseconds(candle.Start)), ("$received", Microseconds(candle.Received)), ("$open", candle.Open),
            ("$high", candle.High), ("$low", candle.Low), ("$close", candle.Close), ("$volume", candle.Volume), ("$average", candle.AveragePrice),
            ("$trades", candle.TradeCount), ("$arrival", before is null ? candle.Arrival : Arrival.Correction));
        return (long)insert.ExecuteScalar()!;
    }

    // Extends a stock's period; it never gets shorter.
    private static void Cover(SqliteConnection connection, string symbol, Coverage coverage)
    {
        using var command = Command(connection, """
            INSERT INTO coverage (symbol, from_us, until_us, history_day, added_day) VALUES ($symbol, $from, $until, $history, $added)
            ON CONFLICT (symbol) DO UPDATE SET until_us = MAX(until_us, excluded.until_us), history_day = excluded.history_day, added_day = excluded.added_day
            """, ("$symbol", symbol), ("$from", Microseconds(coverage.From)), ("$until", Microseconds(coverage.Until)),
            ("$history", DayText(coverage.HistoryDay)), ("$added", DayText(coverage.AddedDay)));
        command.ExecuteNonQuery();
    }

    // Maps the shared columns.
    private static Candle ReadCandle(SqliteDataReader row) => new(row.GetString(0), "1m", Time(row.GetInt64(1)), Time(row.GetInt64(1)) + Minute, Time(row.GetInt64(2)),
        row.GetDouble(3), row.GetDouble(4), row.GetDouble(5), row.GetDouble(6), row.GetInt64(7), row.IsDBNull(8) ? null : row.GetDouble(8),
        row.IsDBNull(9) ? null : row.GetInt64(9), row.GetString(10), row.GetInt64(11));
}
