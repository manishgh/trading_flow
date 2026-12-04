using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;

namespace TradingFlow.Backtesting;

/// <summary>Records actual replay work across providers and execution stages.</summary>
public sealed class BacktestReplayMetrics
{
    private long sourceFileOpens;
    private long sha256Passes;
    private long sha256BytesHashed;
    private long csvRowsParsed;
    private long archiveFilesWritten;
    private long catalystHashesComputed;
    private long journalFlushes;
    private long peakScratchBytes;
    private long firstDecisionMs = -1;
    private long firstFillMs = -1;
    private readonly ConcurrentDictionary<string, long> sha256PassesByPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> indicatorUpdatesByFrame = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> stageTicks = new(StringComparer.Ordinal);

    public long SourceFileOpens => Interlocked.Read(ref sourceFileOpens);
    public long Sha256Passes => Interlocked.Read(ref sha256Passes);
    public long Sha256BytesHashed => Interlocked.Read(ref sha256BytesHashed);
    public long CsvRowsParsed => Interlocked.Read(ref csvRowsParsed);
    public long ArchiveFilesWritten => Interlocked.Read(ref archiveFilesWritten);
    public long CatalystHashesComputed => Interlocked.Read(ref catalystHashesComputed);
    public long JournalFlushes => Interlocked.Read(ref journalFlushes);
    public long PeakScratchBytes => Interlocked.Read(ref peakScratchBytes);
    public long? FirstDecisionMs => ReadFirst(ref firstDecisionMs);
    public long? FirstFillMs => ReadFirst(ref firstFillMs);
    public IReadOnlyDictionary<string, long> IndicatorUpdatesByFrame =>
        indicatorUpdatesByFrame.ToArray().ToFrozenDictionary(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, long> StageMilliseconds => stageTicks.ToArray().ToFrozenDictionary(
        stage => stage.Key, stage => (long)Stopwatch.GetElapsedTime(0, stage.Value).TotalMilliseconds, StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, long> Sha256PassesByPath =>
        sha256PassesByPath.ToArray().ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Counts successful source lease opens, once per physical open operation.</summary>
    public void RecordSourceFileOpen() => Interlocked.Increment(ref sourceFileOpens);

    /// <summary>Counts an actual full file hash and its bytes.</summary>
    public void RecordSha256Pass(long bytes)
    {
        Interlocked.Increment(ref sha256Passes);
        Interlocked.Add(ref sha256BytesHashed, bytes);
    }

    /// <summary>Counts parsed rows, including verified parent rows outside an admitted slice.</summary>
    public void RecordCsvRowsParsed(long rows) => Interlocked.Add(ref csvRowsParsed, rows);

    /// <summary>Counts an archive file after publication.</summary>
    public void RecordArchiveFileWritten() => Interlocked.Increment(ref archiveFilesWritten);

    /// <summary>Counts a completed catalyst hash.</summary>
    public void RecordCatalystHashComputed() => Interlocked.Increment(ref catalystHashesComputed);

    /// <summary>Counts each journal flush operation.</summary>
    public void RecordJournalFlush() => Interlocked.Increment(ref journalFlushes);

    /// <summary>Preserves the largest observed total scratch size when stages report concurrently.</summary>
    public void ObserveScratchBytes(long bytes)
    {
        var current = PeakScratchBytes;
        while (bytes > current)
        {
            var previous = Interlocked.CompareExchange(ref peakScratchBytes, bytes, current);
            if (previous == current) return;
            current = previous;
        }
    }

    /// <summary>Records decision latency once from the replay's start clock.</summary>
    public void ObserveFirstDecision(long elapsedMilliseconds) =>
        Interlocked.CompareExchange(ref firstDecisionMs, elapsedMilliseconds, -1);

    /// <summary>Records fill latency once from the replay's start clock.</summary>
    public void ObserveFirstFill(long elapsedMilliseconds) =>
        Interlocked.CompareExchange(ref firstFillMs, elapsedMilliseconds, -1);

    /// <summary>Counts indicator updates reported for a source timeframe.</summary>
    public void RecordIndicatorUpdates(string timeframe, long count = 1) =>
        indicatorUpdatesByFrame.AddOrUpdate(timeframe, count, (_, previous) => previous + count);

    /// <summary>Accumulates Stopwatch ticks before converting the total to milliseconds.</summary>
    public void RecordStageTicks(string stage, long elapsedTicks) =>
        stageTicks.AddOrUpdate(stage, elapsedTicks, (_, previous) => previous + elapsedTicks);

    /// <summary>Captures scalar counters and frozen dictionary copies for logging or probes.</summary>
    public BacktestReplayMetricsSnapshot Snapshot() => new(SourceFileOpens, Sha256Passes, Sha256BytesHashed, CsvRowsParsed,
        ArchiveFilesWritten, CatalystHashesComputed, JournalFlushes, PeakScratchBytes, FirstDecisionMs, FirstFillMs,
        IndicatorUpdatesByFrame, StageMilliseconds);

    /// <summary>Counts file hashes at their source and retains per-path pass counts for replay verification tests.</summary>
    internal void RecordSourceFileHash(string path, long bytes, long elapsedTicks)
    {
        RecordSha256Pass(bytes);
        sha256PassesByPath.AddOrUpdate(path, 1, static (_, previous) => previous + 1);
        RecordStageTicks("prepared_sha256", elapsedTicks);
    }

    /// <summary>Represents an unobserved event as null.</summary>
    private static long? ReadFirst(ref long value)
    {
        var observed = Interlocked.Read(ref value);
        return observed >= 0 ? observed : null;
    }
}

/// <summary>Value snapshot of replay measurements captured at a stage boundary.</summary>
public sealed record BacktestReplayMetricsSnapshot(long SourceFileOpens, long Sha256Passes, long Sha256BytesHashed,
    long CsvRowsParsed, long ArchiveFilesWritten, long CatalystHashesComputed, long JournalFlushes, long PeakScratchBytes,
    long? FirstDecisionMs, long? FirstFillMs, IReadOnlyDictionary<string, long> IndicatorUpdatesByFrame,
    IReadOnlyDictionary<string, long> StageMilliseconds);
