using System.Collections;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

/// <summary>Run-owned, ordered news history. Books share indexed events and the latest article as of each close.</summary>
internal sealed class BacktestCatalystHistory : IDisposable
{
    private readonly SqliteConnection db;
    private readonly object gate = new();
    private StrategyDecisionRequestAssembler.CatalystFilterTally filterTally;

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
                CREATE TABLE events(symbol TEXT NOT NULL, ordinal INTEGER NOT NULL, published INTEGER NOT NULL, updated INTEGER NOT NULL, available INTEGER NOT NULL, payload BLOB NOT NULL,
                  PRIMARY KEY(symbol,ordinal)) WITHOUT ROWID;
                CREATE INDEX by_receipt ON events(symbol,available,ordinal);
                CREATE INDEX by_published ON events(symbol,published,ordinal);
                CREATE INDEX by_updated ON events(symbol,updated,ordinal);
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
        setup.CommandText = "PRAGMA temp_store=FILE; PRAGMA cache_size=-2048; CREATE TEMP TABLE incoming(seq INTEGER PRIMARY KEY, published INTEGER, updated INTEGER, available INTEGER, payload BLOB)";
        setup.ExecuteNonQuery();
        using var tx = writer.BeginTransaction();
        using var command = writer.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO incoming(published,updated,available,payload) VALUES($p,$u,$a,$v)";
        var published = command.Parameters.Add("$p", SqliteType.Integer);
        var updated = command.Parameters.Add("$u", SqliteType.Integer);
        var available = command.Parameters.Add("$a", SqliteType.Integer);
        var payload = command.Parameters.Add("$v", SqliteType.Blob);
        command.Prepare();
        var localTally = new StrategyDecisionRequestAssembler.CatalystFilterTally();
        await foreach (var article in articles.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            localTally.Record(article);
            published.Value = article.Timestamp.UtcTicks;
            updated.Value = (article.UpdatedAt ?? article.Timestamp).UtcTicks;
            available.Value = (article.DecisionAvailableAt ?? article.Timestamp).UtcTicks;
            payload.Value = JsonSerializer.SerializeToUtf8Bytes(article);
            command.ExecuteNonQuery();
        }
        using var seal = writer.CreateCommand();
        seal.Transaction = tx;
        seal.CommandText = "INSERT INTO events SELECT $s, row_number() OVER(ORDER BY published,seq)-1,published,updated,available,payload FROM incoming";
        seal.Parameters.AddWithValue("$s", ticker);
        using var registration = token.Register(seal.Cancel);
        token.ThrowIfCancellationRequested();
        seal.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
        lock (gate)
        {
            filterTally.Merge(localTally);
        }
        return new(this, ticker, localTally.TotalLoaded);
    }

    // Returns the accumulated catalyst admissibility counts across all tickers loaded into this run's history, or null if none loaded.
    public CatalystFilterDiagnostics? GetFilterDiagnostics()
    {
        lock (gate)
        {
            return filterTally.TotalLoaded == 0
                ? null
                : filterTally.ToDiagnostics();
        }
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

    // Query ordinals whose receipt, publication, or provider update timestamp falls inside [startTicks, endTicks],
    // preserving observed-receipt, historical-delay, and revision-time evaluation clocks.
    private int[] ReadWindowOrdinals(string ticker, long startTicks, long endTicks)
    {
        lock (gate)
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT ordinal FROM (
                  SELECT ordinal FROM events WHERE symbol=$s AND available >= $start AND available <= $end
                  UNION
                  SELECT ordinal FROM events WHERE symbol=$s AND published >= $start AND published <= $end
                  UNION
                  SELECT ordinal FROM events WHERE symbol=$s AND updated >= $start AND updated <= $end
                ) ORDER BY ordinal;
                """;
            command.Parameters.AddWithValue("$s", ticker);
            command.Parameters.AddWithValue("$start", startTicks);
            command.Parameters.AddWithValue("$end", endTicks);
            using var reader = command.ExecuteReader();
            var ordinals = new List<int>();
            while (reader.Read()) ordinals.Add(reader.GetInt32(0));
            return ordinals.ToArray();
        }
    }

    // Read only uncached ordinals from SQLite so memoized catalyst snapshots never pay repeat JSON decoding or SHA-256 hashing.
    private Dictionary<int, CatalystEvent> ReadByOrdinals(string ticker, IReadOnlyList<int> ordinals)
    {
        var output = new Dictionary<int, CatalystEvent>(ordinals.Count);
        if (ordinals.Count == 0) return output;
        lock (gate)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT payload FROM events WHERE symbol=$s AND ordinal=$o";
            command.Parameters.AddWithValue("$s", ticker);
            var ordinalParam = command.Parameters.Add("$o", SqliteType.Integer);
            command.Prepare();
            foreach (var ordinal in ordinals)
            {
                ordinalParam.Value = ordinal;
                var payload = command.ExecuteScalar() as byte[]
                    ?? throw new InvalidDataException("Incomplete owned news history.");
                output[ordinal] = Decode(payload);
            }
        }
        return output;
    }

    private static CatalystEvent Decode(byte[] payload) => JsonSerializer.Deserialize<CatalystEvent>(payload)
        ?? throw new InvalidDataException("Empty event in owned news history.");

    public void Dispose() => db.Dispose();

    internal sealed class Series(BacktestCatalystHistory owner, string ticker, int count) : IReadOnlyList<CatalystEvent>
    {
        private const int MaxMemoizedSnapshots = 512;
        private readonly object gate = new();
        private readonly Dictionary<int, StrategyCatalystSnapshot?> snapshotCache = [];
        private readonly Queue<int> snapshotCacheOrder = new();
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

        // Return all catalysts whose publication or observed receipt lies in [startUtc, endUtc] in stable ordinal order.
        internal IReadOnlyList<CatalystEvent> ReadWindow(DateTimeOffset startUtc, DateTimeOffset endUtc)
        {
            if (count == 0 || endUtc < startUtc) return Array.Empty<CatalystEvent>();
            var ordinals = owner.ReadWindowOrdinals(ticker, startUtc.UtcTicks, endUtc.UtcTicks);
            if (ordinals.Length == 0) return Array.Empty<CatalystEvent>();
            var events = owner.ReadByOrdinals(ticker, ordinals);
            var result = new CatalystEvent[ordinals.Length];
            for (var i = 0; i < ordinals.Length; i++) result[i] = events[ordinals[i]];
            return result;
        }

        // Return memoized StrategyCatalystSnapshots for [startUtc, endUtc], hashing each underlying article at most once while cached.
        internal IReadOnlyList<StrategyCatalystSnapshot> ReadSnapshotsInWindow(
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            Func<CatalystEvent, StrategyCatalystSnapshot?> snapshotFactory)
        {
            if (count == 0 || endUtc < startUtc) return Array.Empty<StrategyCatalystSnapshot>();
            var ordinals = owner.ReadWindowOrdinals(ticker, startUtc.UtcTicks, endUtc.UtcTicks);
            return MaterializeSnapshotsForOrdinals(ordinals, snapshotFactory);
        }

        // Return memoized StrategyCatalystSnapshots for the entire series without re-hashing cached ordinals across bars.
        internal IReadOnlyList<StrategyCatalystSnapshot> ReadAllSnapshots(
            Func<CatalystEvent, StrategyCatalystSnapshot?> snapshotFactory)
        {
            if (count == 0) return Array.Empty<StrategyCatalystSnapshot>();
            var ordinals = new int[count];
            for (var i = 0; i < count; i++) ordinals[i] = i;
            return MaterializeSnapshotsForOrdinals(ordinals, snapshotFactory);
        }

        // Resolve cached snapshots for the requested ordinals and batch-fetch only cache misses from SQLite.
        private IReadOnlyList<StrategyCatalystSnapshot> MaterializeSnapshotsForOrdinals(
            int[] ordinals,
            Func<CatalystEvent, StrategyCatalystSnapshot?> snapshotFactory)
        {
            if (ordinals.Length == 0) return Array.Empty<StrategyCatalystSnapshot>();
            List<int>? misses = null;
            lock (gate)
            {
                foreach (var ordinal in ordinals)
                {
                    if (!snapshotCache.ContainsKey(ordinal))
                    {
                        misses ??= [];
                        misses.Add(ordinal);
                    }
                }
            }

            Dictionary<int, StrategyCatalystSnapshot?>? computedByOrdinal = null;
            if (misses is not null)
            {
                var fetched = owner.ReadByOrdinals(ticker, misses);
                computedByOrdinal = new Dictionary<int, StrategyCatalystSnapshot?>(misses.Count);
                for (var i = 0; i < misses.Count; i++)
                {
                    var ordinal = misses[i];
                    computedByOrdinal[ordinal] = snapshotFactory(fetched[ordinal]);
                }

                lock (gate)
                {
                    foreach (var (ordinal, snapshot) in computedByOrdinal)
                    {
                        if (!snapshotCache.ContainsKey(ordinal))
                        {
                            snapshotCache[ordinal] = snapshot;
                            snapshotCacheOrder.Enqueue(ordinal);
                            while (snapshotCache.Count > MaxMemoizedSnapshots && snapshotCacheOrder.TryDequeue(out var evicted))
                            {
                                snapshotCache.Remove(evicted);
                            }
                        }
                    }
                }
            }

            var output = new List<StrategyCatalystSnapshot>(ordinals.Length);
            lock (gate)
            {
                foreach (var ordinal in ordinals)
                {
                    if (snapshotCache.TryGetValue(ordinal, out var cachedSnapshot))
                    {
                        if (cachedSnapshot is not null) output.Add(cachedSnapshot);
                    }
                    else if (computedByOrdinal is not null && computedByOrdinal.TryGetValue(ordinal, out var freshlyComputed))
                    {
                        // Serve newly computed entries that were evicted from the 512-item cache without re-reading SQLite or re-hashing.
                        if (freshlyComputed is not null) output.Add(freshlyComputed);
                    }
                }
            }

            return output;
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
