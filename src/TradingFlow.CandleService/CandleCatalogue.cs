using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TradingFlow.CandleService;

/// <summary>A candle file and what was found in it. Problem says why it is not given out, when it is not.</summary>
public sealed record KnownFile(
    string Source, string Path, long Length, DateTimeOffset ModifiedUtc, DateOnly FirstDay, DateOnly LastDay,
    string? Sha256, long Rows, DateTimeOffset? ReceivedUntilUtc, string? Problem);

/// <summary>One stock's candles in one file and year.</summary>
public sealed record StockYear(string Symbol, int Year, long Rows, YearDays Days);

/// <summary>
/// What the service knows about the existing files. It can be rebuilt from them at any time; the candle files are only ever read.
/// Every call opens the database anew, so the service works again by itself after the drive was away.
/// </summary>
public sealed class CandleCatalogue(string databasePath)
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS files (
            id INTEGER PRIMARY KEY,
            source TEXT NOT NULL,
            path TEXT NOT NULL UNIQUE COLLATE NOCASE,
            length INTEGER NOT NULL,
            modified_utc TEXT NOT NULL,
            first_day TEXT NOT NULL,
            last_day TEXT NOT NULL,
            sha256 TEXT NULL,
            rows INTEGER NOT NULL,
            received_until_utc TEXT NULL,
            problem TEXT NULL);
        CREATE INDEX IF NOT EXISTS ix_files_source ON files (source, first_day);
        CREATE TABLE IF NOT EXISTS stock_years (
            symbol TEXT NOT NULL,
            year INTEGER NOT NULL,
            file_id INTEGER NOT NULL REFERENCES files (id),
            rows INTEGER NOT NULL,
            days BLOB NOT NULL,
            PRIMARY KEY (symbol, year, file_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_stock_years_file ON stock_years (file_id);
        CREATE TABLE IF NOT EXISTS finished_sources (name TEXT PRIMARY KEY, location TEXT NOT NULL);
        """;

    private const string FileColumns =
        "f.source, f.path, f.length, f.modified_utc, f.first_day, f.last_day, f.sha256, f.rows, f.received_until_utc, f.problem";

    /// <summary>Creates the database when needed. The folder's drive must already be present.</summary>
    public void Create()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = Connect(SqliteOpenMode.ReadWriteCreate);
        using var command = Command(connection, Schema);
        command.ExecuteNonQuery();
    }

    /// <summary>Every known file of a source by its path.</summary>
    public IReadOnlyDictionary<string, KnownFile> ListFiles(string source)
    {
        using var connection = Connect();
        using var command = Command(connection, $"SELECT {FileColumns} FROM files f WHERE f.source = $source", ("$source", source));
        return ReadAll(command, ReadFile).ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Stores what an inspection found, replacing an earlier result for the same file.</summary>
    public void Save(KnownFile file, IEnumerable<StockYear> stockYears)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        Remove(connection, file.Path);
        using var insert = Command(connection, """
            INSERT INTO files (source, path, length, modified_utc, first_day, last_day, sha256, rows, received_until_utc, problem)
            VALUES ($source, $path, $length, $modified, $first, $last, $sha, $rows, $received, $problem) RETURNING id
            """, ("$source", file.Source), ("$path", file.Path), ("$length", file.Length), ("$modified", Text(file.ModifiedUtc)),
            ("$first", Text(file.FirstDay)), ("$last", Text(file.LastDay)), ("$sha", file.Sha256), ("$rows", file.Rows),
            ("$received", file.ReceivedUntilUtc is { } received ? Text(received) : null), ("$problem", file.Problem));
        var id = (long)insert.ExecuteScalar()!;
        foreach (var stock in stockYears)
        {
            using var add = Command(connection, "INSERT INTO stock_years (symbol, year, file_id, rows, days) VALUES ($symbol, $year, $id, $rows, $days)",
                ("$symbol", stock.Symbol), ("$year", stock.Year), ("$id", id), ("$rows", stock.Rows), ("$days", stock.Days.ToBytes()));
            add.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>The files that hold a stock in these years, with that stock's part of each.</summary>
    public IReadOnlyList<(KnownFile File, StockYear Stock)> Find(string symbol, int firstYear, int lastYear, IReadOnlyCollection<string> sources)
    {
        using var connection = Connect();
        using var command = Command(connection, $"""
            SELECT {FileColumns}, s.symbol, s.year, s.rows, s.days FROM stock_years s JOIN files f ON f.id = s.file_id
            WHERE s.symbol = $symbol AND s.year BETWEEN $first AND $last ORDER BY f.first_day, f.path
            """, ("$symbol", symbol), ("$first", firstYear), ("$last", lastYear));
        return ReadAll(command, row => (ReadFile(row), new StockYear(row.GetString(10), row.GetInt32(11), row.GetInt64(12), new((byte[])row[13]))))
            .Where(found => sources.Contains(found.Item1.Source)).ToArray();
    }

    /// <summary>Counts a source's files by the period they cover and the reason they are not given out, if any.</summary>
    public IReadOnlyList<(DateOnly FirstDay, DateOnly LastDay, string? Problem, int Files)> CountByPeriod(string source)
    {
        using var connection = Connect();
        using var command = Command(connection, "SELECT first_day, last_day, problem, COUNT(*) FROM files WHERE source = $source GROUP BY 1, 2, 3 ORDER BY 1, 2, 3", ("$source", source));
        return ReadAll(command, row => (Day(row.GetString(0)), Day(row.GetString(1)), row.IsDBNull(2) ? null : row.GetString(2), row.GetInt32(3)));
    }

    /// <summary>Notes that all files of a source were gone through, and forgets those it no longer has.</summary>
    public void Finish(SourceSettings source, IEnumerable<string> paths)
    {
        var gone = ListFiles(source.Name).Keys.Except(paths, StringComparer.OrdinalIgnoreCase).ToArray();
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        foreach (var path in gone) Remove(connection, path);
        using var note = Command(connection, "INSERT OR REPLACE INTO finished_sources (name, location) VALUES ($name, $location)", ("$name", source.Name), ("$location", source.Location));
        note.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>Whether all files of a source at its present location were gone through before.</summary>
    public bool IsFinished(SourceSettings source)
    {
        using var connection = Connect();
        using var command = Command(connection, "SELECT COUNT(*) FROM finished_sources WHERE name = $name AND location = $location", ("$name", source.Name), ("$location", source.Location));
        return (long)command.ExecuteScalar()! > 0;
    }

    // Forgets what is known about one file; the file itself is not touched.
    private static void Remove(SqliteConnection connection, string path)
    {
        using var remove = Command(connection, """
            DELETE FROM stock_years WHERE file_id IN (SELECT id FROM files WHERE path = $path);
            DELETE FROM files WHERE path = $path;
            """, ("$path", path));
        remove.ExecuteNonQuery();
    }

    // Maps the shared file columns.
    private static KnownFile ReadFile(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetInt64(2), Time(row.GetString(3)), Day(row.GetString(4)), Day(row.GetString(5)),
        row.IsDBNull(6) ? null : row.GetString(6), row.GetInt64(7), row.IsDBNull(8) ? null : Time(row.GetString(8)), row.IsDBNull(9) ? null : row.GetString(9));

    // Opens the existing file; only Create may make a new one.
    private SqliteConnection Connect(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Pooling = false }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Builds a command with its values bound as parameters; null becomes a database null.
    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    // Runs a query and maps every row.
    private static List<T> ReadAll<T>(SqliteCommand command, Func<SqliteDataReader, T> map)
    {
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    private static string Text(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string Text(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
