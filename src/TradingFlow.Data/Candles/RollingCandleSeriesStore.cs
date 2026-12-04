using System.Collections;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Market;

namespace TradingFlow.Data.Candles;

/// <summary>Canonical source admission on disk with a fixed 8×512-bar read cache. Original archives remain outside this run-owned projection.</summary>
public sealed class RollingCandleSeriesStore : IRollingCandleSeriesStore, IDisposable
{
    public const int WindowSize = 512, MaximumCachedWindows = 8;
    private readonly object gate = new();
    private readonly SqliteConnection db;
    private readonly SqliteCommand insert, existing;
    private SqliteTransaction? transaction;
    private int pending;
    private bool disposed;
    private long deserializedBarCount;
    private readonly Dictionary<(string Ticker, string Frame), int> counts = new();
    private readonly HashSet<(string Ticker, string Frame)> sealedSeries = new();
    private readonly Dictionary<WindowKey, LinkedListNode<Window>> cache = new();
    private readonly LinkedList<Window> recent = new();
    public int PeakCachedBars { get; private set; }
    public long DeserializedBarCount => Interlocked.Read(ref deserializedBarCount);

    // Create only a new caller-owned file; retain committed projections after failure for the normal quant-review cleanup workflow.
    public RollingCandleSeriesStore(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var schema = db.CreateCommand();
            schema.CommandText = """
                PRAGMA cache_size=-8192;
                PRAGMA temp_store=FILE;
                CREATE TABLE source(seq INTEGER PRIMARY KEY,ticker TEXT NOT NULL,frame TEXT NOT NULL,utc INTEGER NOT NULL,known INTEGER,
                  quality INTEGER NOT NULL DEFAULT 0,payload BLOB NOT NULL,UNIQUE(ticker,frame,utc));
                CREATE TABLE positions(ticker TEXT NOT NULL,frame TEXT NOT NULL,ordinal INTEGER NOT NULL,seq INTEGER NOT NULL,available INTEGER NOT NULL,
                  PRIMARY KEY(ticker,frame,ordinal)) WITHOUT ROWID;
                CREATE UNIQUE INDEX positions_source ON positions(seq);
                """;
            schema.ExecuteNonQuery();
            insert = db.CreateCommand();
            insert.CommandText = "INSERT OR IGNORE INTO source(ticker,frame,utc,known,quality,payload) VALUES($ticker,$frame,$utc,$known,$quality,$payload)";
            insert.Parameters.Add("$ticker", SqliteType.Text);
            insert.Parameters.Add("$frame", SqliteType.Text);
            insert.Parameters.Add("$utc", SqliteType.Integer);
            insert.Parameters.Add("$known", SqliteType.Integer);
            insert.Parameters.Add("$quality", SqliteType.Integer);
            insert.Parameters.Add("$payload", SqliteType.Blob);
            insert.Prepare();
            existing = db.CreateCommand();
            existing.CommandText = "SELECT payload FROM source WHERE ticker=$ticker AND frame=$frame AND utc=$utc";
            existing.Parameters.Add("$ticker", SqliteType.Text);
            existing.Parameters.Add("$frame", SqliteType.Text);
            existing.Parameters.Add("$utc", SqliteType.Integer);
            existing.Prepare();
        }
        catch { db.Dispose(); throw; }
    }

    // Serialize admission, not the whole source: only one current payload and a bounded SQLite page cache are held while grouping runs concurrently.
    public RollingCandleAddResult Add(OhlcvBar bar, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            var key = (bar.Ticker, bar.Timeframe);
            if (sealedSeries.Contains(key)) throw new InvalidOperationException("Cannot append after a rolling candle series was exposed for execution.");
            transaction ??= db.BeginTransaction();
            insert.Transaction = existing.Transaction = transaction;
            insert.Parameters["$ticker"].Value = existing.Parameters["$ticker"].Value = bar.Ticker;
            insert.Parameters["$frame"].Value = existing.Parameters["$frame"].Value = bar.Timeframe;
            insert.Parameters["$utc"].Value = existing.Parameters["$utc"].Value = bar.Timestamp.UtcTicks;
            insert.Parameters["$known"].Value = bar.KnownAtUtc is { } known ? known.UtcTicks : DBNull.Value;
            insert.Parameters["$quality"].Value = ComputeQualityFlags(bar);
            insert.Parameters["$payload"].Value = JsonSerializer.SerializeToUtf8Bytes(bar);
            if (insert.ExecuteNonQuery() == 0)
            {
                var payload = (byte[])existing.ExecuteScalar()!;
                return JsonSerializer.Deserialize<OhlcvBar>(payload) == bar ? RollingCandleAddResult.Duplicate : RollingCandleAddResult.Conflict;
            }
            counts[key] = checked(counts.GetValueOrDefault(key) + 1);
            if (++pending >= 4096) Flush();
            return RollingCandleAddResult.Added;
        }
    }

    // Build a small disk ordinal index over admitted timestamps; snapshots retain no array of source records or timestamp identities.
    public IReadOnlyList<OhlcvBar> OpenSeries(string ticker, string timeframe, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            Flush();
            var key = (ticker, timeframe);
            var count = counts.GetValueOrDefault(key);
            if (count == 0) return Array.Empty<OhlcvBar>();
            if (!sealedSeries.Contains(key))
            {
                using var indexing = db.BeginTransaction();
                using var command = db.CreateCommand();
                command.Transaction = indexing;
                command.CommandText = """
                    INSERT INTO positions(ticker,frame,ordinal,seq,available)
                    SELECT ticker,frame,row_number() OVER(ORDER BY utc)-1,seq,
                        MAX(CASE WHEN known > utc+$duration THEN known ELSE utc+$duration END)
                            OVER(ORDER BY utc ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW)
                    FROM source WHERE ticker=$ticker AND frame=$frame ORDER BY utc;
                    """;
                command.Parameters.AddWithValue("$ticker", ticker);
                command.Parameters.AddWithValue("$frame", timeframe);
                command.Parameters.AddWithValue("$duration", TimeframeParser.Parse(timeframe).Ticks);
                using var registration = cancellationToken.Register(command.Cancel);
                try { command.ExecuteNonQuery(); }
                catch (SqliteException) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
                cancellationToken.ThrowIfCancellationRequested();
                indexing.Commit();
                sealedSeries.Add(key);
            }
            return new Series(this, ticker, timeframe, count);
        }
    }

    // Commit only bounded batches; there is no per-row durable file flush on the ingestion hot path.
    private void Flush()
    {
        transaction?.Commit();
        transaction?.Dispose();
        transaction = null;
        insert.Transaction = existing.Transaction = null;
        pending = 0;
    }

    // Resolve only the requested interval from the canonical unique source index; the portfolio retains receipt and price validation.
    private bool TryGetBar(string ticker, string frame, DateTimeOffset timestamp, out OhlcvBar bar)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT payload FROM source WHERE ticker=$ticker AND frame=$frame AND utc=$utc";
            command.Parameters.AddWithValue("$ticker", ticker);
            command.Parameters.AddWithValue("$frame", frame);
            command.Parameters.AddWithValue("$utc", timestamp.UtcTicks);
            if (command.ExecuteScalar() is byte[] payload)
            {
                bar = JsonSerializer.Deserialize<OhlcvBar>(payload) ?? throw new InvalidDataException("Empty canonical source interval.");
                Interlocked.Increment(ref deserializedBarCount);
                return true;
            }
            bar = null!;
            return false;
        }
    }

    // Locate an ordinal through source time and the unique position index, touching no OHLC payload or intervening source rows.
    private int LowerBoundTimestamp(string ticker, string frame, DateTimeOffset timestamp)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT ordinal FROM positions WHERE seq=(
                    SELECT seq FROM source WHERE ticker=$ticker AND frame=$frame AND utc >= $utc ORDER BY utc LIMIT 1);
                """;
            command.Parameters.AddWithValue("$ticker", ticker);
            command.Parameters.AddWithValue("$frame", frame);
            command.Parameters.AddWithValue("$utc", timestamp.UtcTicks);
            return command.ExecuteScalar() is long ordinal ? checked((int)ordinal) : counts[(ticker, frame)];
        }
    }

    // Read one indexed page under a global fixed-size LRU, independent of source history length or ticker count.
    private OhlcvBar Read(string ticker, string frame, int index)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var key = new WindowKey(ticker, frame, index / WindowSize);
            if (!cache.TryGetValue(key, out var node))
            {
                var bars = ReadRange(ticker, frame, key.Page * WindowSize, WindowSize);
                if (cache.Count == MaximumCachedWindows)
                {
                    cache.Remove(recent.Last!.Value.Key);
                    recent.RemoveLast();
                }
                node = recent.AddFirst(new Window(key, bars));
                cache.Add(key, node);
                PeakCachedBars = Math.Max(PeakCachedBars, recent.Sum(window => window.Bars.Length));
            }
            else { recent.Remove(node); recent.AddFirst(node); }
            return node.Value.Bars[index % WindowSize];
        }
    }

    // A chronological scan advances by range; interleaving hundreds of symbols therefore never rereads an evicted page.
    private OhlcvBar[] ReadRange(string ticker, string frame, int first, int length)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT s.payload FROM positions p JOIN source s ON s.seq=p.seq
                WHERE p.ticker=$ticker AND p.frame=$frame AND p.ordinal >= $first AND p.ordinal < $end ORDER BY p.ordinal;
                """;
            command.Parameters.AddWithValue("$ticker", ticker);
            command.Parameters.AddWithValue("$frame", frame);
            command.Parameters.AddWithValue("$first", first);
            command.Parameters.AddWithValue("$end", (long)first + length);
            var result = new OhlcvBar[Math.Min(length, counts[(ticker, frame)] - first)];
            using var reader = command.ExecuteReader();
            var index = 0;
            while (reader.Read())
            {
                result[index++] = JsonSerializer.Deserialize<OhlcvBar>(reader.GetFieldValue<byte[]>(0))
                    ?? throw new InvalidDataException("Empty row in owned rolling candle projection.");
                Interlocked.Increment(ref deserializedBarCount);
            }
            if (index != result.Length) throw new InvalidDataException("Incomplete range in owned rolling candle projection.");
            return result;
        }
    }

    // Page only source timestamp/receipt columns; clock replay never parses a future candle payload a second time.
    private DateTimeOffset[] ReadAvailabilityRange(string ticker, string frame, int first, int length)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT p.available FROM positions p
                WHERE p.ticker=$ticker AND p.frame=$frame AND p.ordinal >= $first AND p.ordinal < $end ORDER BY p.ordinal;
                """;
            command.Parameters.AddWithValue("$ticker", ticker);
            command.Parameters.AddWithValue("$frame", frame);
            command.Parameters.AddWithValue("$first", first);
            command.Parameters.AddWithValue("$end", (long)first + length);
            var result = new DateTimeOffset[Math.Min(length, counts[(ticker, frame)] - first)];
            using var reader = command.ExecuteReader();
            var index = 0;
            while (reader.Read())
            {
                result[index++] = new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero);
            }
            if (index != result.Length) throw new InvalidDataException("Incomplete source availability metadata.");
            return result;
        }
    }

    // Computes OHLC and volume quality bit flags matching BacktestValidator during canonical admission.
    private static int ComputeQualityFlags(OhlcvBar bar)
    {
        var flags = 0;
        if (bar.Open <= 0 || bar.High <= 0 || bar.Low <= 0 || bar.Close <= 0 || bar.High < bar.Low ||
            bar.Open > bar.High || bar.Open < bar.Low || bar.Close > bar.High || bar.Close < bar.Low)
            flags |= 1;
        if (bar.Volume < 0) flags |= 2;
        if (bar.Volume == 0) flags |= 4;
        return flags;
    }

    // Aggregates indexed admission quality flags over [startUtc, endUtc] without deserializing candle JSON payloads.
    private CandleQualityCounts CountQuality(string ticker, string frame, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT COUNT(*),
                    COALESCE(SUM(CASE WHEN (quality & 1) != 0 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN (quality & 2) != 0 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN (quality & 4) != 0 THEN 1 ELSE 0 END), 0)
                FROM source
                WHERE ticker=$ticker AND frame=$frame AND utc >= $start AND utc <= $end;
                """;
            command.Parameters.AddWithValue("$ticker", ticker);
            command.Parameters.AddWithValue("$frame", frame);
            command.Parameters.AddWithValue("$start", startUtc.UtcTicks);
            command.Parameters.AddWithValue("$end", endUtc.UtcTicks);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return default;
            return new CandleQualityCounts(
                checked((int)reader.GetInt64(0)),
                checked((int)reader.GetInt64(1)),
                checked((int)reader.GetInt64(2)),
                checked((int)reader.GetInt64(3)));
        }
    }

    // Checks raw availability monotonicity in [startUtc, endUtc] via SQLite timestamps without deserializing bar payloads.
    private bool HasNonMonotonicReceipts(string ticker, string frame, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var durationTicks = TimeframeParser.Parse(frame).Ticks;
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT EXISTS(SELECT 1 FROM (
                    SELECT avail, lag(avail) OVER(ORDER BY utc) AS prev
                    FROM (
                        SELECT utc, CASE WHEN known > utc + $duration THEN known ELSE utc + $duration END AS avail
                        FROM source
                        WHERE ticker=$ticker AND frame=$frame AND utc >= $start AND utc <= $end
                    )
                ) WHERE prev > avail);
                """;
            command.Parameters.AddWithValue("$ticker", ticker);
            command.Parameters.AddWithValue("$frame", frame);
            command.Parameters.AddWithValue("$duration", durationTicks);
            command.Parameters.AddWithValue("$start", startUtc.UtcTicks);
            command.Parameters.AddWithValue("$end", endUtc.UtcTicks);
            return Convert.ToInt32(command.ExecuteScalar()) != 0;
        }
    }

    // Release only owned database handles and in-memory windows; retain generated source projections for the run's normal cleanup review.
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            try { Flush(); }
            finally { disposed = true; insert.Dispose(); existing.Dispose(); db.Dispose(); cache.Clear(); recent.Clear(); }
        }
    }

    private readonly record struct WindowKey(string Ticker, string Frame, int Page);
    private sealed record Window(WindowKey Key, OhlcvBar[] Bars);
    private sealed class Series(RollingCandleSeriesStore owner, string ticker, string frame, int count)
        : IIndexedCandleSeries, ICandleAvailabilitySeries, ICandleQualitySummarySeries
    {
        public int Count { get; } = count;
        public IReadOnlyList<DateTimeOffset> AvailabilityClocks { get; } = new AvailabilitySeries(owner, ticker, frame, count);
        public OhlcvBar this[int index] => index >= 0 && index < Count ? owner.Read(ticker, frame, index) : throw new ArgumentOutOfRangeException(nameof(index));
        public bool TryGetBar(DateTimeOffset timestamp, out OhlcvBar bar) => owner.TryGetBar(ticker, frame, timestamp, out bar);
        public int LowerBoundTimestamp(DateTimeOffset timestamp) => owner.LowerBoundTimestamp(ticker, frame, timestamp);
        public CandleQualityCounts CountQuality(DateTimeOffset startUtc, DateTimeOffset endUtc) => owner.CountQuality(ticker, frame, startUtc, endUtc);
        public bool HasNonMonotonicReceipts(DateTimeOffset startUtc, DateTimeOffset endUtc) => owner.HasNonMonotonicReceipts(ticker, frame, startUtc, endUtc);
        // One small timestamp page per cursor supports a global one-lookahead merge without candle or snapshot deserialization.
        public IEnumerable<DateTimeOffset> ReadAvailability(CancellationToken cancellationToken)
        {
            foreach (var at in AvailabilityClocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return at;
            }
        }
        // Keep only 32 bars per actively merged series; random-access consumers retain the separate shared LRU.
        public IEnumerator<OhlcvBar> GetEnumerator()
        {
            const int scanSize = 32;
            for (long first = 0; first < Count; first += scanSize)
                foreach (var bar in owner.ReadRange(ticker, frame, (int)first, scanSize)) yield return bar;
        }
        // Preserve ordinary readonly-list consumers without exposing the store's mutable admission state.
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class AvailabilitySeries(RollingCandleSeriesStore owner, string ticker, string frame, int count)
        : IReadOnlyList<DateTimeOffset>
    {
        private readonly object sync = new();
        private int page = -1;
        private DateTimeOffset[] values = [];
        public int Count => count;
        public DateTimeOffset this[int index]
        {
            get
            {
                if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
                lock (sync)
                {
                    ObjectDisposedException.ThrowIf(owner.disposed, owner);
                    if (page != index / 32)
                    {
                        values = owner.ReadAvailabilityRange(ticker, frame, index / 32 * 32, 32);
                        page = index / 32;
                    }
                    return values[index % 32];
                }
            }
        }

        // Metadata cursors retain just one 32-instant page irrespective of source history length.
        public IEnumerator<DateTimeOffset> GetEnumerator()
        {
            for (var index = 0; index < Count; index++) yield return this[index];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
