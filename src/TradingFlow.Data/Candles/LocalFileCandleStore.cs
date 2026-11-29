using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Data.Candles;

/// <summary>
/// Local JSONL implementation of <see cref="ICandleStore"/>. It is designed
/// for paper/live recovery and later blob archival: the hot path writes to
/// local disk quickly, while a separate process can copy files listed in the
/// pending archive manifests to Azure Blob.
/// </summary>
public sealed class LocalFileCandleStore : IFencedCandleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks = new(StringComparer.OrdinalIgnoreCase);
    // How many different candle files one write request updates at the same time.
    private const int MaximumParallelFileWrites = 8;
    private readonly string rootPath;

    public LocalFileCandleStore(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        this.rootPath = Path.GetFullPath(rootPath);
    }

    public async Task AdvanceFencingTokenAsync(
        CandleStoreContext context,
        string source,
        long fencingToken,
        CancellationToken cancellationToken)
    {
        await using var fence = await AcquireFenceAsync(
            new CandleStoreWriteRequest(context, source, [], fencingToken),
            fencingToken,
            cancellationToken);
    }

    /// <summary>
    /// Persists candles grouped by ticker/timeframe/UTC date. We upsert instead
    /// of append because paper/live warmup windows overlap on every iteration.
    /// </summary>
    public async Task UpsertBarsAsync(CandleStoreWriteRequest request, CancellationToken cancellationToken)
    {
        if (request.Bars.Count == 0)
        {
            return;
        }

        if (request.Source.Equals("stream", StringComparison.OrdinalIgnoreCase) &&
            request.FencingToken is null)
        {
            throw new InvalidOperationException(
                "Stream candle persistence requires a positive fencing token.");
        }

        if (request.FencingToken is { } fencingToken)
        {
            await using var fence = await AcquireFenceAsync(request, fencingToken, cancellationToken);
            await UpsertCoreAsync(request, cancellationToken);
            return;
        }

        await UpsertCoreAsync(request, cancellationToken);
    }

    // Prepare one batch before its archive intent; sorted provider series borrow day ranges instead of duplicating bars.
    private async Task UpsertCoreAsync(CandleStoreWriteRequest request, CancellationToken cancellationToken)
    {
        var groups = request.Bars is SortedCandleSeriesCollection sorted
            ? TryPrepareSortedFileWrites(request, sorted) ?? PrepareGenericFileWrites(request)
            : PrepareGenericFileWrites(request);
        var writtenFiles = groups.Select(group => group.Path).ToArray();

        // Persist a unique write intent before candle I/O. It is not visible to
        // the archive consumer until CommitArchiveIntentAsync runs after every
        // affected candle file has been flushed.
        var archiveIntent = await WriteArchiveIntentAsync(request, writtenFiles, cancellationToken);
        // Each group is a different file, so files are written several at a time; every file write stays
        // atomic and flushed to disk. One file at a time, the earnings monitor's ~1,000-file write took
        // 23-36 s per pass on 4-5 Nov 2026, almost all of it waiting on each file's open and flush.
        await Parallel.ForEachAsync(
            groups,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaximumParallelFileWrites,
                CancellationToken = cancellationToken
            },
            async (group, token) =>
            {
                if (request.FencingToken.HasValue)
                {
                    await AppendFileAsync(group.Path, group.Bars, token);
                }
                else
                {
                    await UpsertFileAsync(group.Path, group.Bars, token);
                }
            });

        await CommitArchiveIntentAsync(archiveIntent, cancellationToken);
    }

    // Retain stable timestamp ordering and last-row precedence for arbitrary or colliding input series.
    private CandleFileWrite[] PrepareGenericFileWrites(CandleStoreWriteRequest request)
    {
        return request.Bars
            .GroupBy(bar => new CandleFileKey(
                NormalizeSegment(bar.Ticker),
                NormalizeSegment(bar.Timeframe),
                DateOnly.FromDateTime(bar.Timestamp.UtcDateTime.Date)))
            .Select(group => new CandleFileWrite(
                ResolveCandlePath(request.Context, request.Source, group.Key),
                group.OrderBy(bar => bar.Timestamp).ToArray()))
            .ToArray();
    }

    // Use slices only when each series is sorted and owns its physical files; aliases fall back before any I/O.
    private CandleFileWrite[]? TryPrepareSortedFileWrites(
        CandleStoreWriteRequest request,
        SortedCandleSeriesCollection sorted)
    {
        var groups = new List<CandleFileWrite>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var series in sorted.Series)
        {
            if (series.Count == 0)
            {
                continue;
            }

            if (!IsSortedHomogeneousSeries(series))
            {
                return null;
            }

            var ticker = NormalizeSegment(series[0].Ticker);
            var timeframe = NormalizeSegment(series[0].Timeframe);
            var start = 0;
            while (start < series.Count)
            {
                var date = DateOnly.FromDateTime(series[start].Timestamp.UtcDateTime.Date);
                var end = start + 1;
                while (end < series.Count &&
                       DateOnly.FromDateTime(series[end].Timestamp.UtcDateTime.Date) == date)
                {
                    end++;
                }

                var key = new CandleFileKey(ticker, timeframe, date);
                var path = ResolveCandlePath(request.Context, request.Source, key);
                if (!paths.Add(path))
                {
                    return null;
                }

                groups.Add(new CandleFileWrite(path, new CandleBarRange(series, start, end - start)));
                start = end;
            }
        }

        return groups.ToArray();
    }

    // Check public borrowed input before skipping generic grouping, including duplicate timestamps in their original order.
    private static bool IsSortedHomogeneousSeries(IReadOnlyList<OhlcvBar> series)
    {
        var first = series[0];
        for (var index = 1; index < series.Count; index++)
        {
            var bar = series[index];
            if (!String.Equals(bar.Ticker, first.Ticker, StringComparison.Ordinal) ||
                !String.Equals(bar.Timeframe, first.Timeframe, StringComparison.Ordinal) ||
                bar.Timestamp < series[index - 1].Timestamp)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<FileStream> AcquireFenceAsync(
        CandleStoreWriteRequest request,
        long fencingToken,
        CancellationToken cancellationToken)
    {
        if (fencingToken <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fencingToken), "A persisted stream fencing token must be positive.");
        }

        var directory = Path.Combine(
            rootPath,
            NormalizeSegment(request.Context.Scope),
            NormalizeSegment(request.Context.RunName),
            NormalizeSegment(request.Context.ProviderName),
            NormalizeSegment(request.Source));
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, "_stream-fence.lock");
        var tokenPath = Path.Combine(directory, "_stream-fence.token");
        var stream = await AcquireExclusiveLockAsync(lockPath, cancellationToken);

        try
        {
            var current = await ReadFenceAsync(tokenPath, cancellationToken);
            if (fencingToken < current)
            {
                throw new StaleCandleStoreWriteException(
                    $"Stream fence {fencingToken} is stale; durable fence is {current}.");
            }

            if (fencingToken > current)
            {
                await WriteTextAtomicAsync(
                    tokenPath,
                    fencingToken.ToString(CultureInfo.InvariantCulture),
                    cancellationToken);
            }

            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static async Task<long> ReadFenceAsync(string tokenPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(tokenPath))
        {
            return 0;
        }

        var text = await File.ReadAllTextAsync(tokenPath, cancellationToken);
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidDataException("The durable market-stream fence is corrupt.");
    }

    /// <summary>
    /// Reads all physical sources for a ticker/timeframe window. Normal reads
    /// select one effective version per timestamp; replay reads preserve every
    /// distinct version in availability order.
    /// </summary>
    public async Task<IReadOnlyList<OhlcvBar>> ReadBarsAsync(CandleStoreReadRequest request, CancellationToken cancellationToken)
    {
        var bars = new List<OhlcvBar>();
        var startDate = DateOnly.FromDateTime(request.Start.UtcDateTime.Date);
        var endDate = DateOnly.FromDateTime(request.End.UtcDateTime.Date);
        var ticker = NormalizeSegment(request.Ticker);
        var timeframe = NormalizeSegment(request.Timeframe);

        for (var date = startDate; date <= endDate; date = date.AddDays(1))
        {
            foreach (var source in EnumerateSources(request, timeframe, ticker, date))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(source))
                {
                    continue;
                }

                await foreach (var bar in ReadFileAsync(source, cancellationToken))
                {
                    var knownAt = bar.KnownAtUtc?.ToUniversalTime() ??
                        bar.Timestamp.ToUniversalTime().Add(TradingFlow.Engine.Market.TimeframeParser.Parse(bar.Timeframe));
                    if (bar.Timestamp >= request.Start &&
                        bar.Timestamp <= request.End &&
                        (request.AsOfUtc is null || knownAt <= request.AsOfUtc.Value.ToUniversalTime()) &&
                        bar.Ticker.Equals(request.Ticker, StringComparison.OrdinalIgnoreCase) &&
                        bar.Timeframe.Equals(request.Timeframe, StringComparison.OrdinalIgnoreCase))
                    {
                        bars.Add(bar);
                    }
                }
            }
        }

        var orderedVersions = bars
            .Distinct()
            .OrderBy(bar => bar.Timestamp)
            .ThenBy(ResolveKnownAtUtc)
            .ToArray();
        if (request.ReadMode == CandleStoreReadMode.AllVersions)
        {
            return orderedVersions;
        }

        return orderedVersions
            .GroupBy(bar => bar.Timestamp)
            .Select(group => group.Last())
            .ToArray();
    }

    private static DateTimeOffset ResolveKnownAtUtc(OhlcvBar bar) =>
        bar.KnownAtUtc?.ToUniversalTime() ??
        bar.Timestamp.ToUniversalTime().Add(
            TradingFlow.Engine.Market.TimeframeParser.Parse(bar.Timeframe));

    private static async Task AppendFileAsync(
        string path,
        IEnumerable<OhlcvBar> incomingBars,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await RepairIncompleteTailAsync(path, cancellationToken);
        await using var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            16 * 1024,
            FileOptions.WriteThrough | FileOptions.Asynchronous);
        await using var writer = new StreamWriter(stream, Utf8NoBom);
        foreach (var bar in incomingBars.OrderBy(value => value.Timestamp))
        {
            var normalized = bar with
            {
                Ticker = bar.Ticker.Trim().ToUpperInvariant(),
                Timeframe = bar.Timeframe.Trim().ToLowerInvariant(),
                Timestamp = bar.Timestamp.ToUniversalTime()
            };
            var dto = new CandleLine(
                normalized.Ticker,
                normalized.Timestamp,
                normalized.Timeframe,
                normalized.Open,
                normalized.High,
                normalized.Low,
                normalized.Close,
                normalized.Volume,
                normalized.DataFeed,
                normalized.AdjustmentPolicy,
                normalized.KnownAtUtc,
                normalized.CoverageVerifiedThroughUtc);
            await writer.WriteLineAsync(
                JsonSerializer.Serialize(dto, JsonOptions).AsMemory(),
                cancellationToken);
        }

        await writer.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private async Task UpsertFileAsync(string path, IEnumerable<OhlcvBar> incomingBars, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var gate = FileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Merge in memory under a per-file lock. This avoids duplicate rows
            // when Alpaca lookback reads overlap while keeping each file ordered.
            var barsByTimestamp = new SortedDictionary<DateTimeOffset, OhlcvBar>();
            if (File.Exists(path))
            {
                await foreach (var existing in ReadFileAsync(path, cancellationToken))
                {
                    barsByTimestamp[existing.Timestamp] = existing;
                }
            }

            foreach (var bar in incomingBars)
            {
                barsByTimestamp[bar.Timestamp] = bar with
                {
                    Ticker = bar.Ticker.Trim().ToUpperInvariant(),
                    Timeframe = bar.Timeframe.Trim().ToLowerInvariant(),
                    Timestamp = bar.Timestamp.ToUniversalTime()
                };
            }

            await WriteFileAtomicAsync(path, barsByTimestamp.Values, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async IAsyncEnumerable<OhlcvBar> ReadFileAsync(
        string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous);
        using var reader = new StreamReader(stream, Utf8NoBom);
        var line = await reader.ReadLineAsync(cancellationToken);
        while (line is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nextLine = await reader.ReadLineAsync(cancellationToken);
            if (String.IsNullOrWhiteSpace(line))
            {
                line = nextLine;
                continue;
            }

            CandleLine? dto;
            try
            {
                dto = JsonSerializer.Deserialize<CandleLine>(line, JsonOptions);
            }
            catch (JsonException) when (nextLine is null)
            {
                // A reader can observe the final record while the append writer is
                // still flushing, or after a process crash. The next fenced append
                // truncates this incomplete tail before writing another record.
                yield break;
            }

            if (dto is null)
            {
                line = nextLine;
                continue;
            }

            yield return new OhlcvBar(
                dto.Ticker,
                dto.Timestamp,
                dto.Timeframe,
                dto.Open,
                dto.High,
                dto.Low,
                dto.Close,
                dto.Volume,
                dto.DataFeed,
                dto.AdjustmentPolicy,
                dto.KnownAtUtc,
                dto.CoverageVerifiedThroughUtc);
            line = nextLine;
        }
    }

    private static async Task RepairIncompleteTailAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Read,
            4 * 1024,
            FileOptions.WriteThrough | FileOptions.Asynchronous);
        if (stream.Length == 0)
        {
            return;
        }

        var finalByte = new byte[1];
        stream.Position = stream.Length - 1;
        await stream.ReadExactlyAsync(finalByte, cancellationToken);
        if (finalByte[0] != (byte)'\n')
        {
            var lastCompleteNewline = await FindPreviousNewlineAsync(
                stream,
                stream.Length,
                cancellationToken);
            stream.SetLength(lastCompleteNewline + 1);
            stream.Flush(flushToDisk: true);
            return;
        }

        var previousNewline = await FindPreviousNewlineAsync(
            stream,
            stream.Length - 1,
            cancellationToken);
        var lineStart = previousNewline + 1;
        var lineLength = checked((int)(stream.Length - 1 - lineStart));
        var lineBytes = new byte[lineLength];
        stream.Position = lineStart;
        await stream.ReadExactlyAsync(lineBytes, cancellationToken);
        if (lineBytes.Length > 0 && lineBytes[^1] == (byte)'\r')
        {
            Array.Resize(ref lineBytes, lineBytes.Length - 1);
        }

        try
        {
            if (lineBytes.Length == 0 ||
                JsonSerializer.Deserialize<CandleLine>(lineBytes, JsonOptions) is null)
            {
                throw new JsonException("Final candle record is empty.");
            }
        }
        catch (JsonException)
        {
            stream.SetLength(lineStart);
            stream.Flush(flushToDisk: true);
        }
    }

    private static async Task<long> FindPreviousNewlineAsync(
        FileStream stream,
        long beforeExclusive,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4 * 1024];
        var searchEnd = beforeExclusive;
        while (searchEnd > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, searchEnd);
            var start = searchEnd - count;
            stream.Position = start;
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
            for (var index = count - 1; index >= 0; index--)
            {
                if (buffer[index] == (byte)'\n')
                {
                    return start + index;
                }
            }

            searchEnd = start;
        }

        return -1;
    }

    private static async Task WriteFileAtomicAsync(string path, IEnumerable<OhlcvBar> bars, CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            // Write-through plus replace/move gives readers either the old full
            // file or the new full file; never a half-written candle file.
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.WriteThrough | FileOptions.Asynchronous))
            await using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                foreach (var bar in bars.OrderBy(x => x.Timestamp))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dto = new CandleLine(
                        bar.Ticker,
                        bar.Timestamp.ToUniversalTime(),
                        bar.Timeframe,
                        bar.Open,
                        bar.High,
                        bar.Low,
                        bar.Close,
                        bar.Volume,
                        bar.DataFeed,
                        bar.AdjustmentPolicy,
                        bar.KnownAtUtc,
                        bar.CoverageVerifiedThroughUtc);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(dto, JsonOptions).AsMemory(), cancellationToken);
                }

                await writer.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            await ReplaceOrMoveAsync(temporaryPath, path, cancellationToken);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private async Task<ArchiveIntentHandle> WriteArchiveIntentAsync(
        CandleStoreWriteRequest request,
        IReadOnlyList<string> writtenFiles,
        CancellationToken cancellationToken)
    {
        var intentRoot = Path.Combine(rootPath, "_archive-preparing");
        Directory.CreateDirectory(intentRoot);
        var now = DateTimeOffset.UtcNow;
        var intent = new CandleArchiveIntent(
            Guid.NewGuid().ToString("N"),
            now,
            request.Context.Scope,
            request.Context.RunName,
            request.Context.ProviderName,
            request.Source,
            writtenFiles
                .Select(path => Path.GetRelativePath(rootPath, path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray());
        var intentPath = Path.Combine(intentRoot, $"{now:yyyyMMddHHmmssfffffff}-{intent.IntentId}.json");
        await WriteTextAtomicAsync(
            intentPath,
            JsonSerializer.Serialize(intent, JsonOptions),
            cancellationToken);
        return new ArchiveIntentHandle(intentPath, intent);
    }

    private async Task CommitArchiveIntentAsync(
        ArchiveIntentHandle handle,
        CancellationToken cancellationToken)
    {
        var intent = handle.Intent;
        var manifestRoot = Path.Combine(rootPath, "_archive-pending");
        Directory.CreateDirectory(manifestRoot);
        var manifestPath = Path.Combine(
            manifestRoot,
            $"{NormalizeSegment(intent.Scope)}-{NormalizeSegment(intent.RunName)}-" +
            $"{NormalizeSegment(intent.ProviderName)}-{NormalizeSegment(intent.Source)}-{intent.CreatedAtUtc:yyyyMMddHHmm}.json");
        // A future archive consumer must acquire this same lock before reading
        // and acknowledging a manifest. The pending document is consumer-visible
        // only after candle durability has been established.
        var gate = FileLocks.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var crossProcessLock = await AcquireExclusiveLockAsync(
                $"{manifestPath}.lock",
                cancellationToken);
            CandleArchiveManifest? existing = null;
            if (File.Exists(manifestPath))
            {
                existing = JsonSerializer.Deserialize<CandleArchiveManifest>(
                    await File.ReadAllTextAsync(manifestPath, cancellationToken),
                    JsonOptions);
            }

            var committedIntentIds = (existing?.CommittedIntentIds ?? [])
                .Append(intent.IntentId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();
            var files = (existing?.Files ?? [])
                .Concat(intent.Files)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var manifest = new CandleArchiveManifest(
                existing?.ManifestId ?? Guid.NewGuid().ToString("N"),
                existing?.CreatedAtUtc ?? intent.CreatedAtUtc,
                intent.Scope,
                intent.RunName,
                intent.ProviderName,
                intent.Source,
                committedIntentIds,
                files);

            await WriteTextAtomicAsync(
                manifestPath,
                JsonSerializer.Serialize(manifest, JsonOptions),
                cancellationToken);
            TryDelete(handle.Path);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<FileStream> AcquireExclusiveLockAsync(
        string lockPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    128,
                    FileOptions.WriteThrough | FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
            }
        }
    }

    private static async Task WriteTextAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.WriteThrough | FileOptions.Asynchronous))
            await using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            await ReplaceOrMoveAsync(temporaryPath, path, cancellationToken);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private string ResolveCandlePath(CandleStoreContext context, string source, CandleFileKey key)
    {
        return Path.Combine(
            rootPath,
            NormalizeSegment(context.Scope),
            NormalizeSegment(context.RunName),
            NormalizeSegment(context.ProviderName),
            NormalizeSegment(source),
            key.Timeframe,
            key.Ticker,
            $"{key.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.jsonl");
    }

    private IEnumerable<string> EnumerateSources(CandleStoreReadRequest request, string timeframe, string ticker, DateOnly date)
    {
        var basePath = Path.Combine(
            rootPath,
            NormalizeSegment(request.Scope),
            NormalizeSegment(request.RunName),
            NormalizeSegment(request.ProviderName));

        if (!Directory.Exists(basePath))
        {
            yield break;
        }

        var sourceDirectories = request.Source is { Length: > 0 }
            ? [Path.Combine(basePath, NormalizeSegment(request.Source))]
            : Directory.EnumerateDirectories(basePath);
        foreach (var sourceDirectory in sourceDirectories
                     .OrderBy(GetSourcePrecedence)
                     .ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            // Read across all source folders. This lets recovery callers ask for
            // "AMD 5m" without knowing whether it was provider-loaded or derived.
            yield return Path.Combine(
                sourceDirectory,
                timeframe,
                ticker,
                $"{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.jsonl");
        }
    }

    private static int GetSourcePrecedence(string sourceDirectory) =>
        Path.GetFileName(sourceDirectory).ToLowerInvariant() switch
        {
            "derived" => 100,
            "provider" => 200,
            "stream" => 300,
            _ => 0
        };

    private static string NormalizeSegment(string value)
    {
        var normalized = String.IsNullOrWhiteSpace(value)
            ? "unknown"
            : value.Trim().ToLowerInvariant();

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            normalized = normalized.Replace(invalid, '_');
        }

        return normalized;
    }

    /// <summary>
    /// Swaps the flushed temporary file into place, retrying twice when another process briefly holds the
    /// destination open. The wait does not block a thread, because several files are now written at once.
    /// </summary>
    private static async Task ReplaceOrMoveAsync(string temporaryPath, string destinationPath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (File.Exists(destinationPath))
                {
                    File.Replace(temporaryPath, destinationPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temporaryPath, destinationPath, overwrite: false);
                }
                return;
            }
            catch (IOException)
            {
                if (attempt == 2) throw;
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private readonly record struct CandleFileKey(string Ticker, string Timeframe, DateOnly Date);

    private sealed record CandleFileWrite(string Path, IEnumerable<OhlcvBar> Bars);

    private sealed class CandleBarRange(IReadOnlyList<OhlcvBar> bars, int start, int count) : IEnumerable<OhlcvBar>
    {
        // Enumerate a UTC day's original rows without allocating another array or changing equal-timestamp order.
        public IEnumerator<OhlcvBar> GetEnumerator()
        {
            for (var index = start; index < start + count; index++)
            {
                yield return bars[index];
            }
        }

        // Keep both enumeration interfaces on the same borrowed day range.
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record CandleLine(
        string Ticker,
        DateTimeOffset Timestamp,
        string Timeframe,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        decimal Volume,
        string DataFeed = "unspecified",
        string AdjustmentPolicy = "unspecified",
        DateTimeOffset? KnownAtUtc = null,
        DateTimeOffset? CoverageVerifiedThroughUtc = null);

    private sealed record CandleArchiveManifest(
        string ManifestId,
        DateTimeOffset CreatedAtUtc,
        string Scope,
        string RunName,
        string ProviderName,
        string Source,
        IReadOnlyList<string> CommittedIntentIds,
        IReadOnlyList<string> Files);

    private sealed record CandleArchiveIntent(
        string IntentId,
        DateTimeOffset CreatedAtUtc,
        string Scope,
        string RunName,
        string ProviderName,
        string Source,
        IReadOnlyList<string> Files);

    private sealed record ArchiveIntentHandle(string Path, CandleArchiveIntent Intent);
}
