using System.Collections;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Market;

namespace TradingFlow.Backtesting;

/// <summary>Run-owned indexed candle spool. A cursor reads one observed bar at a time in shared market-clock order.</summary>
internal sealed class ExecutionCandleSpool : IReadOnlyCollection<OhlcvBar>, IExecutionMarketTimeIndex, IIntradayMarketBarLookup, IDisposable
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private readonly SqliteConnection db;
    private readonly string lookupTimeframe;
    public int Count { get; private set; }
    internal int InvalidOhlc { get; private set; }
    internal int NegativeVolume { get; private set; }
    internal int ZeroVolume { get; private set; }
    public IReadOnlyDictionary<(string Symbol, DateTimeOffset Start), string> WindowKinds { get; } =
        new Dictionary<(string Symbol, DateTimeOffset Start), string>();

    private ExecutionCandleSpool(SqliteConnection connection, string lookupTimeframe)
    {
        db = connection;
        this.lookupTimeframe = lookupTimeframe;
    }

    /// <summary>Creates a fresh owned spool from canonical pipeline output. The ledger is reusable by independent books in this run.</summary>
    public static ExecutionCandleSpool Write(string path, IEnumerable<OhlcvBar> bars, CancellationToken token,
        bool requireMonotonicReceipts = true, string lookupTimeframe = "5m")
    {
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            var spool = new ExecutionCandleSpool(connection, lookupTimeframe.Trim().ToLowerInvariant());
            spool.Populate(bars, token, requireMonotonicReceipts);
            return spool;
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>Streams bars directly from an async source into a fresh owned spool without an intermediate SQLite copy.</summary>
    public static async Task<ExecutionCandleSpool> WriteAsync(string path, IAsyncEnumerable<OhlcvBar> bars, CancellationToken token,
        bool requireMonotonicReceipts = true, string lookupTimeframe = "5m", Func<OhlcvBar, Exception>? onDuplicate = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            var spool = new ExecutionCandleSpool(connection, lookupTimeframe.Trim().ToLowerInvariant());
            await spool.PopulateAsync(bars, token, requireMonotonicReceipts, onDuplicate);
            return spool;
        }
        catch { connection.Dispose(); throw; }
    }

    // Populates the SQLite spool asynchronously in a single transaction, enforcing uniqueness and optional receipt monotonicity.
    private async Task PopulateAsync(IAsyncEnumerable<OhlcvBar> bars, CancellationToken token,
        bool requireMonotonicReceipts, Func<OhlcvBar, Exception>? onDuplicate)
    {
        using var schema = db.CreateCommand();
        schema.CommandText = """
            PRAGMA cache_size=-8192;
            PRAGMA temp_store=FILE;
            CREATE TABLE candles(seq INTEGER PRIMARY KEY, symbol TEXT NOT NULL, frame TEXT NOT NULL,
                start INTEGER NOT NULL, duration INTEGER NOT NULL, available INTEGER NOT NULL, session INTEGER,
                payload BLOB NOT NULL, UNIQUE(symbol,frame,start));
            """;
        schema.ExecuteNonQuery();
        using var transaction = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT OR IGNORE INTO candles(symbol,frame,start,duration,available,session,payload) VALUES ($s,$f,$t,$d,$a,$n,$p)";
        foreach (var name in new[] { "$s", "$f" }) insert.Parameters.Add(name, SqliteType.Text);
        foreach (var name in new[] { "$t", "$d", "$a", "$n" }) insert.Parameters.Add(name, SqliteType.Integer);
        insert.Parameters.Add("$p", SqliteType.Blob);
        insert.Prepare();
        var durations = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        await foreach (var bar in bars.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            var frame = bar.Timeframe.Trim().ToLowerInvariant();
            if (!durations.TryGetValue(frame, out var span))
                durations.Add(frame, span = TimeframeParser.Parse(frame));
            var end = bar.Timestamp.Add(span);
            insert.Parameters["$s"].Value = bar.Ticker.Trim().ToUpperInvariant();
            insert.Parameters["$f"].Value = frame;
            insert.Parameters["$t"].Value = bar.Timestamp.UtcTicks;
            insert.Parameters["$d"].Value = span.Ticks;
            insert.Parameters["$a"].Value = bar.KnownAtUtc > end ? bar.KnownAtUtc.Value.UtcTicks : end.UtcTicks;
            insert.Parameters["$n"].Value = frame == "1d"
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, NewYork).DateTime).DayNumber : DBNull.Value;
            insert.Parameters["$p"].Value = JsonSerializer.SerializeToUtf8Bytes(bar);
            if (insert.ExecuteNonQuery() == 0)
            {
                throw onDuplicate?.Invoke(bar)
                    ?? new InvalidDataException($"Duplicate execution candle for {bar.Ticker} {bar.Timeframe} at {bar.Timestamp:O}.");
            }
            if (BacktestValidator.IsInvalidOhlc(bar)) InvalidOhlc++;
            if (bar.Volume < 0) NegativeVolume++;
            if (bar.Volume == 0) ZeroVolume++;
            Count = checked(Count + 1);
        }
        using var index = db.CreateCommand();
        index.Transaction = transaction;
        index.CommandText = """
            CREATE INDEX timeline_order ON candles(available,start,symbol,duration,seq);
            CREATE INDEX frame_order ON candles(frame,seq);
            CREATE INDEX daily_sessions ON candles(symbol,session) WHERE session IS NOT NULL;
            SELECT EXISTS(SELECT 1 FROM (
              SELECT available,lag(available) OVER(PARTITION BY symbol,frame ORDER BY start) previous FROM candles
            ) WHERE previous > available);
            """;
        if (Convert.ToInt32(index.ExecuteScalar()) != 0 && requireMonotonicReceipts)
            throw new InvalidDataException("Execution candles become available out of event-time order.");
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    private void Populate(IEnumerable<OhlcvBar> bars, CancellationToken token, bool requireMonotonicReceipts)
    {
        using var schema = db.CreateCommand();
        schema.CommandText = """
            PRAGMA cache_size=-8192;
            PRAGMA temp_store=FILE;
            CREATE TABLE candles(seq INTEGER PRIMARY KEY, symbol TEXT NOT NULL, frame TEXT NOT NULL,
                start INTEGER NOT NULL, duration INTEGER NOT NULL, available INTEGER NOT NULL, session INTEGER,
                payload BLOB NOT NULL, UNIQUE(symbol,frame,start));
            """;
        schema.ExecuteNonQuery();
        using var transaction = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO candles(symbol,frame,start,duration,available,session,payload) VALUES ($s,$f,$t,$d,$a,$n,$p)";
        foreach (var name in new[] { "$s", "$f" }) insert.Parameters.Add(name, SqliteType.Text);
        foreach (var name in new[] { "$t", "$d", "$a", "$n" }) insert.Parameters.Add(name, SqliteType.Integer);
        insert.Parameters.Add("$p", SqliteType.Blob);
        insert.Prepare();
        var durations = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        foreach (var bar in bars)
        {
            token.ThrowIfCancellationRequested();
            var frame = bar.Timeframe.Trim().ToLowerInvariant();
            if (!durations.TryGetValue(frame, out var span))
                durations.Add(frame, span = TimeframeParser.Parse(frame));
            var end = bar.Timestamp.Add(span);
            insert.Parameters["$s"].Value = bar.Ticker.Trim().ToUpperInvariant();
            insert.Parameters["$f"].Value = frame;
            insert.Parameters["$t"].Value = bar.Timestamp.UtcTicks;
            insert.Parameters["$d"].Value = span.Ticks;
            insert.Parameters["$a"].Value = bar.KnownAtUtc > end ? bar.KnownAtUtc.Value.UtcTicks : end.UtcTicks;
            insert.Parameters["$n"].Value = frame == "1d"
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, NewYork).DateTime).DayNumber : DBNull.Value;
            insert.Parameters["$p"].Value = JsonSerializer.SerializeToUtf8Bytes(bar);
            insert.ExecuteNonQuery();
            if (BacktestValidator.IsInvalidOhlc(bar)) InvalidOhlc++;
            if (bar.Volume < 0) NegativeVolume++;
            if (bar.Volume == 0) ZeroVolume++;
            Count = checked(Count + 1);
        }
        using var index = db.CreateCommand();
        index.Transaction = transaction;
        index.CommandText = """
            CREATE INDEX timeline_order ON candles(available,start,symbol,duration,seq);
            CREATE INDEX frame_order ON candles(frame,seq);
            CREATE INDEX daily_sessions ON candles(symbol,session) WHERE session IS NOT NULL;
            SELECT EXISTS(SELECT 1 FROM (
              SELECT available,lag(available) OVER(PARTITION BY symbol,frame ORDER BY start) previous FROM candles
            ) WHERE previous > available);
            """;
        if (Convert.ToInt32(index.ExecuteScalar()) != 0 && requireMonotonicReceipts)
            throw new InvalidDataException("Execution candles become available out of event-time order.");
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public bool ContainsBar(string symbol, string timeframe, DateTimeOffset startUtc)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM candles WHERE symbol=$s AND frame=$f AND start=$t";
        cmd.Parameters.AddWithValue("$s", symbol.Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("$f", timeframe.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$t", startUtc.UtcTicks);
        return cmd.ExecuteScalar() is not null;
    }

    // ORB keeps its existing global five-minute book clock and asks for one exact source interval without a history-sized dictionary.
    public OhlcvBar this[(string Symbol, DateTimeOffset Time) key] => TryGetValue(key, out var bar)
        ? bar : throw new KeyNotFoundException("The requested ORB interval is absent from its owned source projection.");

    // Read a single immutable interval from the existing unique source index.
    public bool TryGetValue((string Symbol, DateTimeOffset Time) key, out OhlcvBar bar)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT payload FROM candles WHERE symbol=$symbol AND frame=$frame AND start=$start";
        command.Parameters.AddWithValue("$symbol", key.Symbol.ToUpperInvariant());
        command.Parameters.AddWithValue("$frame", lookupTimeframe);
        command.Parameters.AddWithValue("$start", key.Time.UtcTicks);
        if (command.ExecuteScalar() is byte[] payload)
        {
            bar = JsonSerializer.Deserialize<OhlcvBar>(payload) ?? throw new InvalidDataException("An owned execution candle is empty.");
            return true;
        }
        bar = null!;
        return false;
    }

    // Optional preceding-interval liquidity reads retain the exact reference book's absent-bar behavior.
    public OhlcvBar? GetValueOrDefault((string Symbol, DateTimeOffset Time) key) => TryGetValue(key, out var bar) ? bar : null;

    // Only canonical, already deduplicated pipeline rows enter this spool; a conflicting source cannot become playable.
    public bool HasDuplicateBar(string symbol, string timeframe, DateTimeOffset startUtc) => false;

    public IReadOnlyDictionary<string, DateOnly> LastDailySessionsThrough(DateOnly finalSession)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT symbol,max(session) FROM candles WHERE session <= $end GROUP BY symbol";
        cmd.Parameters.AddWithValue("$end", finalSession.DayNumber);
        using var rows = cmd.ExecuteReader();
        var dates = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        while (rows.Read()) dates.Add(rows.GetString(0), DateOnly.FromDayNumber(rows.GetInt32(1)));
        return dates;
    }

    public IExecutionTimelineCursor OpenTimeline() => new Cursor(db);

    // Read only requested frames for reports and daily closing marks, in original insertion order.
    internal static IEnumerable<OhlcvBar> SelectFrames(IReadOnlyCollection<OhlcvBar> bars, IEnumerable<string> frames)
    {
        var selected = frames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) return [];
        if (bars is ExecutionCandleSpool spool) return spool.ReadFrames(selected);
        if (bars is RollingExecutionMarketView rollingView) return rollingView.ReadFrames(selected);
        return bars.Where(bar => selected.Contains(bar.Timeframe));
    }

    // Use bound parameters even when timeframe names originate in an admitted strategy.
    private IEnumerable<OhlcvBar> ReadFrames(IReadOnlySet<string> frames)
    {
        using var cmd = db.CreateCommand();
        foreach (var frame in frames)
            cmd.Parameters.AddWithValue("$f" + cmd.Parameters.Count, frame.ToLowerInvariant());
        var placeholders = cmd.Parameters.Cast<SqliteParameter>().Select(p => p.ParameterName);
        cmd.CommandText = $"SELECT payload FROM candles WHERE frame IN ({String.Join(",", placeholders)}) ORDER BY seq";
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) yield return Decode(rows);
    }
    public IEnumerator<OhlcvBar> GetEnumerator()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT payload FROM candles ORDER BY seq";
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) yield return Decode(rows);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() => db.Dispose();

    private static OhlcvBar Decode(SqliteDataReader reader) =>
        JsonSerializer.Deserialize<OhlcvBar>(reader.GetFieldValue<byte[]>(0))
            ?? throw new InvalidDataException("Empty execution candle in owned spool.");

    private sealed class Cursor : IExecutionTimelineCursor
    {
        private readonly SqliteCommand cmd;
        private SqliteDataReader? reader;
        private bool hasRow;
        private ExecutionTimelineBar? peeked;

        public Cursor(SqliteConnection db)
        {
            cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT payload,start,duration,available FROM candles WHERE available > $after
                ORDER BY available,start,symbol,duration,seq
                """;
            cmd.Parameters.AddWithValue("$after", -1L);
            Seek(-1L);
        }
        private void Seek(long after)
        {
            reader?.Dispose();
            cmd.Parameters["$after"].Value = after;
            reader = cmd.ExecuteReader();
            MoveNext();
        }
        public bool TryPeek(out ExecutionTimelineBar bar)
        {
            if (!hasRow) { bar = null!; return false; }
            if (peeked is null)
            {
                var start = new DateTimeOffset(reader!.GetInt64(1), TimeSpan.Zero);
                peeked = new(Decode(reader), start, start.AddTicks(reader.GetInt64(2)),
                    new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero));
            }
            bar = peeked;
            return true;
        }
        public void MoveNext() { hasRow = reader!.Read(); peeked = null; }
        public void SkipThrough(DateTimeOffset availableAtUtc)
        {
            if (hasRow && reader!.GetInt64(3) <= availableAtUtc.UtcTicks) Seek(availableAtUtc.UtcTicks);
        }
        public void Dispose() { reader?.Dispose(); cmd.Dispose(); }
    }
}
