namespace TradingFlow.NewsService;

public sealed partial class ArticleStore
{
    // Lists say which stocks need extra care; news is stored for every stock whether listed or not.
    private const string ListSchema = """
        CREATE TABLE IF NOT EXISTS lists (reader TEXT NOT NULL, name TEXT NOT NULL, PRIMARY KEY (reader, name)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS list_stocks (symbol TEXT NOT NULL, reader TEXT NOT NULL, name TEXT NOT NULL, PRIMARY KEY (symbol, reader, name)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS stock_history (symbol TEXT PRIMARY KEY, read_at_utc TEXT NOT NULL, problem TEXT NULL) WITHOUT ROWID;
        """;

    /// <summary>One program's lists with their stocks.</summary>
    public IReadOnlyDictionary<string, string[]> ReadLists(string reader)
    {
        using var connection = Connect();
        using var command = Command(connection, null, """
            SELECT l.name, s.symbol FROM lists l LEFT JOIN list_stocks s ON s.reader = l.reader AND s.name = l.name WHERE l.reader = $reader ORDER BY l.name, s.symbol
            """, ("$reader", reader));
        return ReadAll(command, row => (Name: row.GetString(0), Symbol: Optional(row, 1))).GroupBy(row => row.Name, row => row.Symbol, StringComparer.Ordinal)
            .ToDictionary(list => list.Key, list => list.OfType<string>().ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Replaces the stocks of one list, or removes the list when there are none given. Stored news always stays.</summary>
    public void SaveList(string reader, string name, IReadOnlyCollection<string>? symbols)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        using var clear = Command(connection, transaction, "DELETE FROM list_stocks WHERE reader = $reader AND name = $name; DELETE FROM lists WHERE reader = $reader AND name = $name",
            ("$reader", reader), ("$name", name));
        clear.ExecuteNonQuery();
        if (symbols is not null)
        {
            using var add = Command(connection, transaction, "INSERT INTO lists (reader, name) VALUES ($reader, $name)", ("$reader", reader), ("$name", name));
            add.ExecuteNonQuery();
        }

        foreach (var symbol in symbols ?? [])
        {
            using var add = Command(connection, transaction, "INSERT OR IGNORE INTO list_stocks (symbol, reader, name) VALUES ($symbol, $reader, $name)",
                ("$symbol", symbol), ("$reader", reader), ("$name", name));
            add.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>Every listed stock; HasHistory is false until its older news was read, Problem says why Alpaca refused it and when.</summary>
    public IReadOnlyList<(string Symbol, bool HasHistory, string? Problem, DateTimeOffset? ReadAtUtc)> ListedStocks()
    {
        using var connection = Connect();
        using var command = Command(connection, null, """
            SELECT s.symbol, h.read_at_utc, h.problem FROM (SELECT DISTINCT symbol FROM list_stocks) s LEFT JOIN stock_history h ON h.symbol = s.symbol ORDER BY s.symbol
            """);
        return ReadAll(command, row => (row.GetString(0), !row.IsDBNull(1), Optional(row, 2), row.IsDBNull(1) ? (DateTimeOffset?)null : Time(row.GetString(1))));
    }

    /// <summary>Notes that a stock's older news was read, or why it could not be.</summary>
    public void SaveHistoryRead(string symbol, DateTimeOffset readAtUtc, string? problem)
    {
        using var connection = Connect();
        using var command = Command(connection, null, "INSERT OR REPLACE INTO stock_history (symbol, read_at_utc, problem) VALUES ($symbol, $at, $problem)",
            ("$symbol", symbol), ("$at", Text(readAtUtc)), ("$problem", problem));
        command.ExecuteNonQuery();
    }
}
