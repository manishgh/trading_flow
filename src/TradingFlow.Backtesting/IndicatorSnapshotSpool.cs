using System.Collections;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Market;

namespace TradingFlow.Backtesting;

/// <summary>Run-owned immutable indicator projections with a fixed shared read cache and bounded write transactions.</summary>
internal sealed class IndicatorSnapshotSpool : IDisposable
{
    internal const int WindowSize = 256, MaximumCachedWindows = 64, TransactionSize = 4096;
    private readonly object gate = new();
    private static long nextOwner;
    private readonly long ownerOrder = Interlocked.Increment(ref nextOwner);
    private readonly SqliteConnection db;
    private readonly SqliteCommand insert;
    private readonly FileStream? readLease;
    private readonly Dictionary<WindowKey, LinkedListNode<Window>> cache = new();
    private readonly LinkedList<Window> recent = new();
    private readonly List<Series> definitions = new();
    private SqliteTransaction? transaction;
    private int nextSeries, pending;
    private bool complete, disposed;
    internal int PeakCachedSnapshots { get; private set; }

    // Create only a fresh caller-owned file; generated projections remain available for the run's normal evidence review.
    public IndicatorSnapshotSpool(string path)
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
                CREATE TABLE snapshots(series INTEGER NOT NULL, ordinal INTEGER NOT NULL, payload BLOB NOT NULL,
                    PRIMARY KEY(series,ordinal)) WITHOUT ROWID;
                """;
            schema.ExecuteNonQuery();
            insert = db.CreateCommand();
            insert.CommandText = "INSERT INTO snapshots(series,ordinal,payload) VALUES($series,$ordinal,$payload)";
            insert.Parameters.Add("$series", SqliteType.Integer);
            insert.Parameters.Add("$ordinal", SqliteType.Integer);
            insert.Parameters.Add("$payload", SqliteType.Blob);
            insert.Prepare();
        }
        catch { db.Dispose(); throw; }
    }

    // Published files are leased read-only and their embedded identity must match the caller's verified input manifest.
    private IndicatorSnapshotSpool(string path, string manifest)
    {
        readLease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        insert = db.CreateCommand();
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA cache_size=-8192; PRAGMA query_only=ON; SELECT content FROM projection_manifest";
            if (command.ExecuteScalar() is not string content || content != manifest)
                throw new InvalidDataException("Published indicator projection has a different embedded input manifest.");
            complete = true;
        }
        catch { insert.Dispose(); db.Dispose(); readLease.Dispose(); throw; }
    }

    internal static IndicatorSnapshotSpool OpenPublished(string path, string manifest) => new(path, manifest);

    // The manifest is committed inside the same SQLite file as the snapshots before atomic directory publication.
    internal void SealManifest(string manifest)
    {
        lock (gate)
        {
            if (!complete || readLease is not null) throw new InvalidOperationException("Seal a completed writable projection only.");
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE projection_manifest(content TEXT NOT NULL); INSERT INTO projection_manifest VALUES($content); CREATE TABLE projection_series(series INTEGER PRIMARY KEY, count INTEGER NOT NULL)";
            command.Parameters.AddWithValue("$content", manifest);
            command.ExecuteNonQuery();
            foreach (var series in definitions)
            {
                using var descriptor = db.CreateCommand();
                descriptor.CommandText = "INSERT INTO projection_series(series,count) VALUES($series,$count)";
                descriptor.Parameters.AddWithValue("$series", series.Id);
                descriptor.Parameters.AddWithValue("$count", series.Count);
                descriptor.ExecuteNonQuery();
            }
        }
    }

    // Counts are read from committed rows; no published reader can append or register another calculation.
    internal IReadOnlyList<Series> ReadPublishedSeries(IReadOnlyList<int> expectedCounts)
    {
        if (readLease is null) throw new InvalidOperationException("Only published projections can restore series.");
        using var command = db.CreateCommand();
        command.CommandText = "SELECT series, count FROM projection_series ORDER BY series";
        using var rows = command.ExecuteReader();
        var series = expectedCounts.Select((count, id) => new Series(this, id)).ToArray();
        var descriptorCount = 0;
        while (rows.Read())
        {
            descriptorCount++;
            var count = rows.GetInt32(1);
            var id = rows.GetInt32(0);
            if (id < 0 || id >= series.Length || count != expectedCounts[id])
                throw new InvalidDataException("Published indicator projection has unexpected series counts.");
            series[id].SetCount(count);
        }
        if (descriptorCount != expectedCounts.Count || series.Where((value, id) => value.Count != expectedCounts[id]).Any())
            throw new InvalidDataException("Published indicator projection is missing a calculation series.");
        return series;
    }

    // One shared projection is registered per source/profile identity by the caller; empty series remain ordinary empty lists.
    public Series CreateSeries()
    {
        lock (gate)
        {
            EnsureWritable();
            var series = new Series(this, checked(nextSeries++));
            definitions.Add(series);
            return series;
        }
    }

    // Seal the append phase before exposing any indexed read, so cached partial pages cannot become stale.
    public void CompleteWrites(CancellationToken token = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            Flush();
            complete = true;
        }
    }

    // Persist one complete immutable snapshot while holding only its serialized payload and a bounded SQLite page cache.
    private void Append(Series series, IndicatorSnapshot snapshot, CancellationToken token)
    {
        lock (gate)
        {
            EnsureWritable();
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(snapshot);
            AppendPayload(series, JsonSerializer.SerializeToUtf8Bytes(snapshot));
        }
    }

    // Copy only serialized immutable rows, one payload at a time, so group reuse needs neither decoding nor another calculator pass.
    internal void CopySeriesFrom(IndicatorSnapshotSpool source, int sourceId, Series target, int expectedCount, CancellationToken token)
    {
        if (ReferenceEquals(source, this)) throw new InvalidOperationException("Projection copying needs distinct source and destination files.");
        var first = ownerOrder < source.ownerOrder ? gate : source.gate;
        var second = ownerOrder < source.ownerOrder ? source.gate : gate;
        lock (first)
        lock (second)
        {
            EnsureWritable();
            ObjectDisposedException.ThrowIf(source.disposed, source);
            if (!ReferenceEquals(target.Owner, this) || target.Count != 0)
                throw new InvalidOperationException("Copy into a fresh series owned by the destination projection.");
            if (!source.complete) source.Flush();
            using var command = source.db.CreateCommand();
            command.CommandText = "SELECT ordinal,payload FROM snapshots WHERE series=$series ORDER BY ordinal";
            command.Parameters.AddWithValue("$series", sourceId);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                if (rows.GetInt32(0) != target.Count || target.Count >= expectedCount)
                    throw new InvalidDataException("Copied projection rows do not match their sealed series count and order.");
                AppendPayload(target, rows.GetFieldValue<byte[]>(1));
            }
            if (target.Count != expectedCount) throw new InvalidDataException("Copied projection is missing a sealed snapshot row.");
        }
    }

    // Both calculators and byte-preserving imports use the same bounded transaction writer.
    private void AppendPayload(Series series, byte[] payload)
    {
        var newCount = checked(series.Count + 1);
        transaction ??= db.BeginTransaction();
        insert.Transaction = transaction;
        insert.Parameters["$series"].Value = series.Id;
        insert.Parameters["$ordinal"].Value = series.Count;
        insert.Parameters["$payload"].Value = payload;
        insert.ExecuteNonQuery();
        series.SetCount(newCount);
        if (++pending >= TransactionSize) Flush();
    }

    // Bound transaction growth independently of the number of source rows or concurrently declared indicator profiles.
    private void Flush()
    {
        transaction?.Commit();
        transaction?.Dispose();
        transaction = null;
        insert.Transaction = null;
        pending = 0;
    }

    // Reject writes after the phase boundary and all operations after the owning run has released its resources.
    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (complete) throw new InvalidOperationException("The indicator projection has already completed its append phase.");
    }

    // Binary searches and forward scans share a global LRU; no series or enumerator privately retains historical snapshots.
    private IndicatorSnapshot Read(int series, int index, int count)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!complete) throw new InvalidOperationException("Complete indicator projection writes before reading a series.");
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            if (index >= count) throw new ArgumentOutOfRangeException(nameof(index));
            var key = new WindowKey(series, index / WindowSize);
            if (!cache.TryGetValue(key, out var node))
            {
                // Evict before materializing the next page so even the transient live snapshot count remains bounded.
                if (cache.Count == MaximumCachedWindows)
                {
                    cache.Remove(recent.Last!.Value.Key);
                    recent.RemoveLast();
                }
                var first = key.Page * WindowSize;
                var snapshots = new IndicatorSnapshot[Math.Min(WindowSize, count - first)];
                using var command = db.CreateCommand();
                command.CommandText = "SELECT payload FROM snapshots WHERE series=$series AND ordinal >= $first AND ordinal < $end ORDER BY ordinal";
                command.Parameters.AddWithValue("$series", series);
                command.Parameters.AddWithValue("$first", first);
                command.Parameters.AddWithValue("$end", (long)first + snapshots.Length);
                using var rows = command.ExecuteReader();
                var offset = 0;
                while (rows.Read()) snapshots[offset++] = JsonSerializer.Deserialize<IndicatorSnapshot>(rows.GetFieldValue<byte[]>(0))
                    ?? throw new InvalidDataException("Empty snapshot in the owned indicator projection.");
                if (offset != snapshots.Length) throw new InvalidDataException("The owned indicator projection is missing an appended snapshot.");
                node = recent.AddFirst(new Window(key, snapshots));
                cache.Add(key, node);
                PeakCachedSnapshots = Math.Max(PeakCachedSnapshots, recent.Sum(window => window.Snapshots.Length));
            }
            else { recent.Remove(node); recent.AddFirst(node); }
            return node.Value.Snapshots[index % WindowSize];
        }
    }

    // Release handles and read windows after all consumers finish, retaining the run-owned generated file for reviewed cleanup.
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            try { Flush(); }
            finally { disposed = true; insert.Dispose(); db.Dispose(); readLease?.Dispose(); cache.Clear(); recent.Clear(); }
        }
    }

    private readonly record struct WindowKey(int Series, int Page);
    private sealed record Window(WindowKey Key, IndicatorSnapshot[] Snapshots);

    internal sealed class Series : IReadOnlyList<IndicatorSnapshot>, TradingFlow.Engine.Abstractions.ICanonicalAlignedSnapshotSeries
    {
        private readonly IndicatorSnapshotSpool owner;
        internal int Id { get; }
        internal IndicatorSnapshotSpool Owner => owner;
        public int Count { get; private set; }
        // The owner controls every mutation and enforces a single append phase for all projections.
        internal Series(IndicatorSnapshotSpool owner, int id) { this.owner = owner; Id = id; }
        // Publish the new count only after its indexed snapshot has been successfully written.
        internal void SetCount(int count) => Count = count;
        // Preserve append order supplied by the shared completed-candle fanout.
        public void Append(IndicatorSnapshot snapshot) => owner.Append(this, snapshot, default);
        // Cancellation-aware producers can stop before persisting another completed snapshot.
        public void Append(IndicatorSnapshot snapshot, CancellationToken token) => owner.Append(this, snapshot, token);
        public IndicatorSnapshot this[int index] => owner.Read(Id, index, Count);
        // Forward scans borrow shared bounded pages and hold no private historical collection.
        public IEnumerator<IndicatorSnapshot> GetEnumerator() { for (var index = 0; index < Count; index++) yield return this[index]; }
        // Provide the standard read-only-list adapter expected by existing engine consumers.
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
