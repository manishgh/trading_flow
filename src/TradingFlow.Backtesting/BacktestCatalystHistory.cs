using System.Collections;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Market;

namespace TradingFlow.Backtesting;

/// <summary>Run-owned, ordered news history. Books share indexed events and the latest article as of each close.</summary>
internal sealed class BacktestCatalystHistory : IDisposable
{
    private readonly SqliteConnection db;
    private readonly object gate = new();

    // The database belongs to this execution and retains no source or operator ownership.
    public BacktestCatalystHistory(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        db = new(new SqliteConnectionStringBuilder {DataSource = path, Pooling = false}.ToString());
        try
        {
            db.Open();
            using var schema = db.CreateCommand();
            schema.CommandText = """
                PRAGMA cache_size=-2048;
                CREATE TABLE events(symbol TEXT NOT NULL, ordinal INTEGER NOT NULL, available INTEGER NOT NULL, payload BLOB NOT NULL,
                  PRIMARY KEY(symbol,ordinal)) WITHOUT ROWID;
                CREATE INDEX by_receipt ON events(symbol,available,ordinal);
                """;
            schema.ExecuteNonQuery();
        }
        catch { db.Dispose(); throw; }
    }

    // Use the source's stable publication order for equal availability times, including separately reported revisions.
    public async Task<Series> AddAsync(string ticker, IAsyncEnumerable<CatalystEvent> articles, CancellationToken token)
    {
        // A private writer stages in file-backed SQLite so a late, out-of-order article does not require sorting the feed in RAM.
        using var writer = new SqliteConnection(db.ConnectionString);
        writer.Open();
        using var setup = writer.CreateCommand();
        setup.CommandText = "PRAGMA temp_store=FILE; PRAGMA cache_size=-2048; CREATE TEMP TABLE incoming(seq INTEGER PRIMARY KEY, published INTEGER, available INTEGER, payload BLOB)";
        setup.ExecuteNonQuery();
        using var tx = writer.BeginTransaction();
        using var command = writer.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO incoming(published,available,payload) VALUES($p,$a,$v)";
        var published = command.Parameters.Add("$p", SqliteType.Integer);
        var available = command.Parameters.Add("$a", SqliteType.Integer);
        var payload = command.Parameters.Add("$v", SqliteType.Blob);
        command.Prepare();
        var count = 0;
        await foreach (var article in articles.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            published.Value = article.Timestamp.UtcTicks;
            available.Value = (article.DecisionAvailableAt ?? article.Timestamp).UtcTicks;
            payload.Value = JsonSerializer.SerializeToUtf8Bytes(article);
            command.ExecuteNonQuery();
            count = checked(count + 1);
        }
        using var seal = writer.CreateCommand();
        seal.Transaction = tx;
        seal.CommandText = "INSERT INTO events SELECT $s, row_number() OVER(ORDER BY published,seq)-1,available,payload FROM incoming";
        seal.Parameters.AddWithValue("$s", ticker);
        using var registration = token.Register(seal.Cancel);
        token.ThrowIfCancellationRequested();
        seal.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(this, ticker, count);
    }

    // Find the last visible article and cache its interval of validity for sequential and random-access consumers.
    private (CatalystEvent? Article, long Start, long? End) Find(string ticker, long ticks)
    {
        lock (gate)
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT previous.available, previous.payload, next.available FROM
                  (SELECT min(available) AS available FROM events WHERE symbol=$s AND available>$a) AS next
                  LEFT JOIN (SELECT available,payload FROM events WHERE symbol=$s AND available <= $a
                    ORDER BY available DESC,ordinal DESC LIMIT 1) AS previous ON 1=1;
                """;
            command.Parameters.AddWithValue("$s", ticker);
            command.Parameters.AddWithValue("$a", ticks);
            using var row = command.ExecuteReader();
            if (!row.Read()) throw new InvalidDataException("Missing news availability interval.");
            return (row.IsDBNull(1) ? null : Decode(row.GetFieldValue<byte[]>(1)),
                row.IsDBNull(0) ? long.MinValue : row.GetInt64(0), row.IsDBNull(2) ? null : row.GetInt64(2));
        }
    }

    // Read a bounded contiguous range without keeping SQLite readers open across strategy decisions.
    private CatalystEvent[] Read(string ticker, int start, int count)
    {
        lock (gate)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT payload FROM events WHERE symbol=$s AND ordinal >= $i ORDER BY ordinal LIMIT $n";
            command.Parameters.AddWithValue("$s", ticker);
            command.Parameters.AddWithValue("$i", start);
            command.Parameters.AddWithValue("$n", count);
            using var reader = command.ExecuteReader();
            var output = new CatalystEvent[count];
            for (var i = 0; i < count; i++)
            {
                if (!reader.Read()) throw new InvalidDataException("Incomplete owned news history.");
                output[i] = Decode(reader.GetFieldValue<byte[]>(0));
            }
            return output;
        }
    }

    private static CatalystEvent Decode(byte[] payload) => JsonSerializer.Deserialize<CatalystEvent>(payload)
        ?? throw new InvalidDataException("Empty event in owned news history.");

    public void Dispose() => db.Dispose();

    internal sealed class Series(BacktestCatalystHistory owner, string ticker, int count) : IReadOnlyList<CatalystEvent>
    {
        private readonly object gate = new();
        private (CatalystEvent? Article, long Start, long? End)? cached;
        public int Count => count;
        public CatalystEvent this[int index] => (uint)index < count ? owner.Read(ticker, index, 1)[0]
            : throw new ArgumentOutOfRangeException(nameof(index));

        internal CatalystEvent? LatestAt(DateTimeOffset cutoff)
        {
            lock (gate)
            {
                var ticks = cutoff.UtcTicks;
                if (cached is not { } hit || ticks < hit.Start || ticks >= hit.End)
                    cached = owner.Find(ticker, ticks);
                return cached.Value.Article;
            }
        }

        public IEnumerator<CatalystEvent> GetEnumerator()
        {
            const int size = 32;
            for (long start = 0; start < count; start += size)
                foreach (var article in owner.Read(ticker, (int)start, Math.Min(size, count - (int)start))) yield return article;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
