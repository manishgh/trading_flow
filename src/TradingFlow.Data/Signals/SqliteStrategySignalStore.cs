using System.Globalization;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Signals;

namespace TradingFlow.Data.Signals;

/// <summary>
/// The signal record in the operator database. It creates only its own seven tables and changes no other. The database itself refuses to change
/// or delete a row, so an entry stays as it was saved.
/// </summary>
public sealed partial class SqliteStrategySignalStore(string databasePath) : IStrategySignalStore, IDisposable
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS StrategySignals (
            Id TEXT PRIMARY KEY, StrategyId TEXT NOT NULL, StrategyVersion TEXT NOT NULL, StrategySha256 TEXT NOT NULL, Symbol TEXT NOT NULL, ListName TEXT NOT NULL,
            Day TEXT NOT NULL, DecidedAtUtc TEXT NOT NULL, SavedAtUtc TEXT NOT NULL, Direction TEXT NOT NULL, PriceWhenSaved TEXT NULL, Entry TEXT NOT NULL, Stop TEXT NOT NULL,
            Target TEXT NULL, SpyClose TEXT NULL, PredictorRank INTEGER NULL, PredictorList TEXT NULL, NewsJson TEXT NULL, RulesJson TEXT NOT NULL, DecisionSha256 TEXT NOT NULL,
            UNIQUE (StrategyId, StrategyVersion, StrategySha256, Symbol, DecidedAtUtc));
        CREATE INDEX IF NOT EXISTS IX_StrategySignals_Day ON StrategySignals (Day);
        CREATE TABLE IF NOT EXISTS StrategySignalOutcomes (
            SignalId TEXT NOT NULL REFERENCES StrategySignals (Id), Kind TEXT NOT NULL, Revision INTEGER NOT NULL, Day TEXT NOT NULL, Price TEXT NOT NULL, ReturnPercent TEXT NULL,
            Note TEXT NULL, SavedAtUtc TEXT NOT NULL, PRIMARY KEY (SignalId, Kind, Revision));
        CREATE TABLE IF NOT EXISTS StrategyDayNotes (
            Source TEXT NOT NULL, Strategy TEXT NOT NULL, Symbol TEXT NOT NULL, Day TEXT NOT NULL, Reason TEXT NOT NULL, Detail TEXT NULL, SavedAtUtc TEXT NOT NULL,
            PRIMARY KEY (Source, Strategy, Symbol, Day, Reason));
        CREATE INDEX IF NOT EXISTS IX_StrategyDayNotes_Day ON StrategyDayNotes (Day);
        """;

    private static readonly string[] Tables = ["StrategySignals", "StrategySignalOutcomes", "StrategyDayNotes", "NewsPriceMoves", "HeldTurns", "HeldTurnEnds", "HeldAlertMessages"];
    private readonly string connectionString = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(databasePath), DefaultTimeout = 15 }.ToString();
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile bool isReady;

    /// <inheritdoc />
    public async Task<int> SaveAsync(IReadOnlyCollection<StrategySignal> signals, IReadOnlyCollection<StrategyDayNote> notes, CancellationToken cancellationToken)
    {
        if (signals.Count == 0 && notes.Count == 0) return 0;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var added = 0;
        foreach (var signal in signals)
            added += await ExecuteAsync(connection, transaction, """
                INSERT INTO StrategySignals VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, @p15, @p16, @p17, @p18, @p19) ON CONFLICT DO NOTHING;
                """, cancellationToken, signal.Id.ToString("D"), signal.StrategyId, signal.StrategyVersion, signal.StrategySha256, signal.Symbol, signal.ListName, Write(signal.Day),
                Write(signal.DecidedAtUtc), Write(signal.SavedAtUtc), signal.Direction, Write(signal.PriceWhenSaved), Write(signal.Entry), Write(signal.Stop), Write(signal.Target),
                Write(signal.SpyClose), signal.PredictorRank, signal.PredictorList, signal.NewsJson, signal.RulesJson, signal.DecisionSha256);
        foreach (var note in notes)
            await ExecuteAsync(connection, transaction, "INSERT INTO StrategyDayNotes VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6) ON CONFLICT DO NOTHING;", cancellationToken,
                note.Source, note.Strategy, note.Symbol, Write(note.Day), note.Reason, note.Detail, Write(note.SavedAtUtc));
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    /// <inheritdoc />
    public async Task<int> SaveOutcomesAsync(IReadOnlyCollection<StrategySignalOutcome> outcomes, CancellationToken cancellationToken)
    {
        if (outcomes.Count == 0) return 0;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var added = 0;
        foreach (var outcome in outcomes)
            // The next revision is counted inside the insert, and only when the newest one says something else.
            added += await ExecuteAsync(connection, transaction, """
                INSERT INTO StrategySignalOutcomes
                SELECT @p0, @p1, COALESCE((SELECT MAX(Revision) FROM StrategySignalOutcomes WHERE SignalId = @p0 AND Kind = @p1), 0) + 1, @p2, @p3, @p4, @p5, @p6
                WHERE NOT EXISTS (SELECT 1 FROM StrategySignalOutcomes newest WHERE newest.SignalId = @p0 AND newest.Kind = @p1 AND newest.Day = @p2 AND newest.Price = @p3
                    AND newest.ReturnPercent IS @p4 AND newest.Note IS @p5
                    AND newest.Revision = (SELECT MAX(Revision) FROM StrategySignalOutcomes WHERE SignalId = @p0 AND Kind = @p1));
                """, cancellationToken, outcome.SignalId.ToString("D"), outcome.Kind, Write(outcome.Day), Write(outcome.Price), Write(outcome.ReturnPercent), outcome.Note, Write(outcome.SavedAtUtc));
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(StrategySignal Signal, IReadOnlyList<StrategySignalOutcome> Outcomes)>> ReadAsync(DateOnly since, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var outcomes = (await QueryAsync(connection, """
            SELECT outcome.* FROM StrategySignalOutcomes outcome JOIN StrategySignals signal ON signal.Id = outcome.SignalId
            WHERE signal.Day >= @p0 AND outcome.Revision = (SELECT MAX(Revision) FROM StrategySignalOutcomes other WHERE other.SignalId = outcome.SignalId AND other.Kind = outcome.Kind)
            ORDER BY outcome.Day, outcome.Kind;
            """, row => new StrategySignalOutcome(Guid.Parse(row.GetString(0)), row.GetString(1), row.GetInt32(2), Day(row.GetString(3)), Number(row.GetString(4)), Maybe(row, 5), Text(row, 6),
                Time(row.GetString(7))), since, cancellationToken)).ToLookup(outcome => outcome.SignalId);
        var signals = await QueryAsync(connection, "SELECT * FROM StrategySignals WHERE Day >= @p0 ORDER BY Day DESC, StrategyId, Symbol;", row => new StrategySignal(
            Guid.Parse(row.GetString(0)), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5), Day(row.GetString(6)), Time(row.GetString(7)), Time(row.GetString(8)),
            row.GetString(9), Maybe(row, 10), Number(row.GetString(11)), Number(row.GetString(12)), Maybe(row, 13), Maybe(row, 14), row.IsDBNull(15) ? null : row.GetInt32(15), Text(row, 16), Text(row, 17),
            row.GetString(18), row.GetString(19)), since, cancellationToken);
        return signals.Select(signal => (signal, (IReadOnlyList<StrategySignalOutcome>)outcomes[signal.Id].ToArray())).ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StrategyDayNote>> ReadNotesAsync(DateOnly since, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await QueryAsync(connection, "SELECT * FROM StrategyDayNotes WHERE Day >= @p0 ORDER BY Day DESC, Source, Strategy, Symbol;", row => new StrategyDayNote(
            row.GetString(0), row.GetString(1), row.GetString(2), Day(row.GetString(3)), row.GetString(4), Text(row, 5), Time(row.GetString(6))), since, cancellationToken);
    }

    /// <summary>Releases the lock around the first use.</summary>
    public void Dispose() => gate.Dispose();

    // Opens the database and creates the tables and their guards at the first use.
    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecuteAsync(connection, null, "PRAGMA foreign_keys = ON;", cancellationToken);
            if (!isReady) await PrepareAsync(connection, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task PrepareAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (isReady) return;
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var guards = String.Concat(Tables.SelectMany(table => new[] { "UPDATE", "DELETE" }.Select(change =>
                $"CREATE TRIGGER IF NOT EXISTS {table}_No{change} BEFORE {change} ON {table} BEGIN SELECT RAISE(ABORT, 'The signal record is never changed.'); END;\n")));
            await ExecuteAsync(connection, transaction, Schema + "\n" + NewsSchema + "\n" + HeldSchema + "\n" + guards, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            isReady = true;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<int> ExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("@p" + i.ToString(CultureInfo.InvariantCulture), values[i] ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<T>> QueryAsync<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> read, DateOnly since, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@p0", Write(since));
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(read(reader));
        return rows;
    }

    private static string Write(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Write(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string? Write(decimal? value) => value?.ToString("0.############", CultureInfo.InvariantCulture);

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static decimal Number(string text) => Decimal.Parse(text, CultureInfo.InvariantCulture);

    private static decimal? Maybe(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : Number(row.GetString(column));

    private static string? Text(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);
}
