using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using TradingFlow.Data.Csv;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Backtesting;

/// <summary>Prepares the comparison union under current-host locks, commits every choice, then releases the gate before execution.</summary>
public sealed partial class PreparedMarketDataService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConfiguredDataProviders dataProviders;
    private readonly Func<BacktestRunConfig, TradingFlow.Engine.Abstractions.IMarketDataProvider>? providerFactory;
    private readonly IPreparedMarketDataBindingStore? bindingStore;

    /// <summary>Shares the host's normal adapters and allows explicit evidence-producing frozen providers in offline callers.</summary>
    public PreparedMarketDataService(ConfiguredDataProviders dataProviders,
        Func<BacktestRunConfig, TradingFlow.Engine.Abstractions.IMarketDataProvider>? marketDataProviderFactory = null,
        IPreparedMarketDataBindingStore? bindingStore = null)
    {
        this.dataProviders = dataProviders;
        providerFactory = marketDataProviderFactory;
        this.bindingStore = bindingStore;
    }

    /// <summary>Freezes admission parameters through existing exclusive publication without collecting provider data.</summary>
    public static async Task<PreparedMarketDataRequestReference> WriteRequestAsync(PreparedMarketDataRequest request,
        string absolutePath, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(absolutePath))
            throw new ArgumentException("Prepared request path must be absolute.", nameof(absolutePath));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        await PublishExactAsync(absolutePath, bytes, token);
        return new(Path.GetFullPath(absolutePath), Hash(bytes));
    }

    /// <summary>Reads the admitted immutable request bytes and uses their directory for comparison-owned selections.</summary>
    public async Task<PreparedMarketDataHandle> PrepareAsync(PreparedMarketDataRequestReference reference,
        IProgress<BacktestProgress>? progress, CancellationToken cancellationToken)
    {
        var metrics = new BacktestReplayMetrics();
        var files = CreateFileSet(metrics);
        try
        {
            var request = await ReadVerifiedRequestAsync(reference, files, cancellationToken);
            var root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reference.Path))!,
                "_prepared-" + Hash(System.Text.Encoding.UTF8.GetBytes(request.ComparisonId)));
            return await PrepareCoreAsync(request, reference.Sha256.ToLowerInvariant(), root, progress, files, metrics, cancellationToken);
        }
        catch { files.Dispose(); throw; }
    }

    /// <summary>Shares exact admitted request-byte verification between worker policy checks and actual preparation.</summary>
    public static async Task<PreparedMarketDataRequest> ReadVerifiedRequestAsync(PreparedMarketDataRequestReference reference, CancellationToken token)
    {
        using var files = new PreparedMarketDataFileSet();
        return await ReadVerifiedRequestAsync(reference, files, token);
    }

    /// <summary>Deserializes the request directly from its verified read lease.</summary>
    private static async Task<PreparedMarketDataRequest> ReadVerifiedRequestAsync(PreparedMarketDataRequestReference reference,
        PreparedMarketDataFileSet files, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(reference.Path)) throw new InvalidDataException("Prepared request path must be absolute.");
        await files.AcquireAsync(reference.Path, reference.Sha256 ?? String.Empty, null, "Prepared comparison request changed after admission.", token);
        using var stream = files.OpenRead(reference.Path);
        var request = await JsonSerializer.DeserializeAsync<PreparedMarketDataRequest>(stream, Json, token)
            ?? throw new InvalidDataException("Prepared comparison request is empty.");
        if (request.SchemaVersion != 1 || request.Books.Count == 0)
            throw new InvalidDataException("Prepared comparison request has no valid execution matrix.");
        return request;
    }

    /// <summary>Standalone and optimizer callers publish the same immutable request beside their retained result artifacts.</summary>
    public async Task<PreparedMarketDataHandle> PrepareAsync(PreparedMarketDataRequest request,
        IProgress<BacktestProgress>? progress, CancellationToken cancellationToken)
    {
        if (request.Books is not { Count: > 0 }) throw new InvalidDataException("Prepared comparison has no books.");
        var root = Path.Combine(Path.GetFullPath(request.Books[0].Run.ResultsRoot), "_prepared",
            Hash(System.Text.Encoding.UTF8.GetBytes(request.ComparisonId)));
        Directory.CreateDirectory(root);
        var requestPath = Path.Combine(root, "request.json");
        var reference = await WriteRequestAsync(request, requestPath, cancellationToken);
        var metrics = new BacktestReplayMetrics();
        var files = CreateFileSet(metrics);
        try
        {
            await files.AcquireAsync(reference.Path, reference.Sha256, null, "Prepared comparison request changed after admission.", cancellationToken);
            return await PrepareCoreAsync(request, reference.Sha256, root, progress, files, metrics, cancellationToken);
        }
        catch { files.Dispose(); throw; }
    }

    /// <summary>Recovers per-query choices, validates a completed snapshot and binds it once before returning any executable provider.</summary>
    private async Task<PreparedMarketDataHandle> PrepareCoreAsync(PreparedMarketDataRequest request,
        string requestHash, string root, IProgress<BacktestProgress>? progress, PreparedMarketDataFileSet files,
        BacktestReplayMetrics metrics, CancellationToken cancellationToken)
    {
        progress?.Report(BacktestProgress.StageOnly("preparing_candles", "Preparing the comparison's fixed candles and exchange calendars."));
        Directory.CreateDirectory(root);
        var gate = Gates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var fileLock = await AcquireLockAsync(Path.Combine(root, "preparation.lock"), cancellationToken);
            var snapshotPath = Path.Combine(root, "snapshot.json");
            var bindingPath = Path.Combine(root, "selection.json");
            var binding = bindingStore is null
                ? File.Exists(bindingPath) ? await ReadAsync<PreparedMarketDataBinding>(bindingPath, cancellationToken) : null
                : await bindingStore.GetAsync(request.ComparisonId, cancellationToken);
            var snapshotExists = File.Exists(snapshotPath);
            if (binding is not null &&
                (!binding.RequestSha256.Equals(requestHash, StringComparison.OrdinalIgnoreCase) ||
                 !Path.GetFullPath(binding.SnapshotPath).Equals(snapshotPath, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Comparison is already bound to different prepared inputs.");

            // Existing selections depend on public source identity only, even when the admitted book used use_cache.
            var queries = BuildQueries(request, committed: binding is not null || snapshotExists);
            await PublishExactAsync(Path.Combine(root, "request-identity.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { SchemaVersion = 1, RequestSha256 = requestHash }, Json), cancellationToken);
            if (binding is null && !snapshotExists)
            {
                var parts = await SelectPartsAsync(request, requestHash, queries, root, progress, cancellationToken);
                await CheckNewSelectionCalendarsAsync(request, parts, files, cancellationToken);
                var captured = new PreparedMarketDataSelection(1, requestHash, DateTimeOffset.UtcNow, parts);
                await PublishExactAsync(snapshotPath, JsonSerializer.SerializeToUtf8Bytes(captured, Json), cancellationToken);
            }

            var (selection, snapshotHash) = await ReadSnapshotAsync(files, snapshotPath, binding?.SnapshotSha256,
                "Pinned comparison snapshot changed after binding.", "Prepared comparison snapshot is empty.", cancellationToken);
            RequireSelection(selection, binding?.RequestSha256 ?? requestHash, queries);
            var summary = Summary(selection, snapshotHash);
            if (binding is not null)
            {
                if (JsonSerializer.Serialize(summary, Json) != JsonSerializer.Serialize(binding.Summary, Json))
                    throw new InvalidDataException("Prepared binding summary differs from its immutable snapshot.");
                return await OpenHandleAsync(request, queries, selection, binding, files, metrics, cancellationToken);
            }

            binding = new(requestHash, snapshotPath, snapshotHash, summary);
            // Obtain verified read leases before persisting the binding; no book sees an unverified publication.
            var handle = await OpenHandleAsync(request, queries, selection, binding, files, metrics, cancellationToken);
            if (bindingStore is null) await PublishExactAsync(bindingPath, JsonSerializer.SerializeToUtf8Bytes(binding, Json), cancellationToken);
            else await bindingStore.BindAsync(request.ComparisonId, binding, cancellationToken);
            return handle;
        }
        finally { gate.Release(); }
    }

    /// <summary>Commits immutable query receipts and shares discovery metadata within preparation; refresh recovery never recollects selected parts.</summary>
    private static async Task<IReadOnlyList<PreparedMarketDataPart>> SelectPartsAsync(PreparedMarketDataRequest request,
        string requestHash, IReadOnlyList<Query> queries, string root, IProgress<BacktestProgress>? progress, CancellationToken token)
    {
        var parts = new PreparedMarketDataPart[queries.Count];
        var used = request.Books.ToDictionary(book => book.BookId, _ => 0L, StringComparer.Ordinal);
        var limits = request.Books.ToDictionary(book => book.BookId, book => (long)book.Run.Engine.MaxRetainedReplayBars, StringComparer.Ordinal);
        var readers = new Dictionary<(IMarketDataProvider Provider, string Root, string Policy), CachedMarketDataProvider>();
        var completed = 0;

        var indexed = queries.Select((query, index) => (Index: index, Query: query)).ToArray();
        // Prepare calendars first, then group bar queries by (provider, timeframe) so partition-backed providers can scope
        // their in-memory partition cache to each group's uncached symbols while preserving exact snapshot part ordering.
        foreach (var item in indexed.Where(item => item.Query.CalendarStart.HasValue))
        {
            parts[item.Index] = await SelectPartAsync(item.Query, root, used, limits, readers, token);
            completed++;
            progress?.Report(new BacktestProgress("preparing_candles", $"Prepared {completed}/{queries.Count} source requests.", item.Query.Ticker, completed, queries.Count));
        }

        foreach (var group in indexed.Where(item => !item.Query.CalendarStart.HasValue)
            .GroupBy(item => (item.Query.Provider, Timeframe: item.Query.Timeframe!)))
        {
            var uncachedSymbols = group
                .Where(item => !File.Exists(PartPath(root, item.Query.Id)))
                .Select(item => item.Query.Ticker!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            using var symbolScope = uncachedSymbols.Length > 0
                ? (group.Key.Provider as IPreparedMarketDataSymbolScope)?.BeginPreparedSymbolScope(uncachedSymbols)
                : null;
            foreach (var item in group)
            {
                parts[item.Index] = await SelectPartAsync(item.Query, root, used, limits, readers, token);
                completed++;
                progress?.Report(new BacktestProgress("preparing_candles", $"Prepared {completed}/{queries.Count} source requests.", item.Query.Ticker, completed, queries.Count));
            }
        }

        return parts;
    }

    /// <summary>Selects or loads one immutable prepared query part, verifies it against the book row allowance, and updates book usage.</summary>
    private static async Task<PreparedMarketDataPart> SelectPartAsync(Query query, string root,
        Dictionary<string, long> used, Dictionary<string, long> limits,
        Dictionary<(IMarketDataProvider Provider, string Root, string Policy), CachedMarketDataProvider> readers, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var partPath = PartPath(root, query.Id);
        var maximum = query.CalendarStart.HasValue ? Int64.MaxValue : query.Books.Min(book => limits[book] - used[book]);
        if (maximum <= 0) throw new InvalidOperationException("Prepared source rows exceed engine.max_retained_replay_bars for a referencing book.");
        PreparedMarketDataPart part;
        if (File.Exists(partPath)) part = await ReadAsync<PreparedMarketDataPart>(partPath, token);
        else
        {
            var key = (query.Provider, query.Run.NormalizedRoot, query.Run.CachePolicy);
            if (!readers.TryGetValue(key, out var cache))
            {
                cache = new CachedMarketDataProvider(query.Provider, query.Run.NormalizedRoot, query.Run.CachePolicy);
                readers.Add(key, cache);
            }
            var version = query.CalendarStart is { } first
                ? await cache.SelectPreparedCalendarAsync(first, query.CalendarEnd!.Value, token)
                : await cache.SelectPreparedBarsAsync(query.Ticker!, query.Timeframe!, query.Start, query.End, maximum, token);
            part = new(query.Id, version);
            await PublishExactAsync(partPath, JsonSerializer.SerializeToUtf8Bytes(part, Json), token);
        }
        await VerifyPartAsync(query, part, maximum, token);
        if (!part.Version.IsCalendar)
            foreach (var book in query.Books) used[book] = checked(used[book] + part.Version.RowCount);
        return part;
    }

    /// <summary>Returns the immutable per-query selection receipt path inside the comparison's prepared directory.</summary>
    private static string PartPath(string root, string queryId) => Path.Combine(root, "part-" + queryId + ".json");

    /// <summary>Checks the exchange session authority before publishing a first snapshot.</summary>
    private static async Task CheckNewSelectionCalendarsAsync(PreparedMarketDataRequest request,
        IReadOnlyList<PreparedMarketDataPart> parts, PreparedMarketDataFileSet files, CancellationToken token)
    {
        if (!request.Books.Any(book => book.Run.Engine.ExecutionSourceManifestPath is not null)) return;
        var calendars = new List<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>();
        foreach (var part in parts.Where(part => part.Version.IsCalendar))
        {
            var verified = await CachedMarketDataProvider.VerifyPreparedVersionAsync(part.Version, files, token);
            calendars.Add(await CachedMarketDataProvider.ReadVerifiedPreparedCalendarAsync(verified, token));
        }
        await VerifyFrozenCalendarsAsync(request, calendars, files, token);
    }

    /// <summary>Checks exact request membership, actual rows, and book budgets on the read leases retained for execution.</summary>
    private static async Task<IReadOnlyDictionary<string, PreparedMarketDataHandle.VerifiedPart>> VerifyPartsAsync(
        PreparedMarketDataRequest request, IReadOnlyList<Query> queries, IReadOnlyList<PreparedMarketDataPart> parts,
        PreparedMarketDataFileSet files, BacktestReplayMetrics metrics, CancellationToken token)
    {
        var indexedParts = parts.ToDictionary(part => part.QueryId, StringComparer.Ordinal);
        var verified = new Dictionary<string, PreparedMarketDataHandle.VerifiedPart>(StringComparer.Ordinal);
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        var limits = request.Books.ToDictionary(book => book.BookId, book => (long)book.Run.Engine.MaxRetainedReplayBars, StringComparer.Ordinal);
        foreach (var query in queries)
        {
            var part = indexedParts[query.Id];
            RequirePartRequest(query, part);
            var source = await CachedMarketDataProvider.VerifyPreparedVersionAsync(part.Version, files, token);
            if (part.Version.IsCalendar)
            {
                var calendar = await CachedMarketDataProvider.ReadVerifiedPreparedCalendarAsync(source, token);
                verified.Add(query.Id, new(source, calendar.ToFrozenDictionary()));
                continue;
            }

            var started = Stopwatch.GetTimestamp();
            foreach (var _ in CachedMarketDataProvider.ReadVerifiedPreparedBars(source, query.Books.Min(book => limits[book]), token,
                         metrics.RecordCsvRowsParsed)) { }
            metrics.RecordStageTicks("prepared_csv_parse", Stopwatch.GetTimestamp() - started);
            verified.Add(query.Id, new(source, null));
            foreach (var book in query.Books)
                totals[book] = checked(totals.GetValueOrDefault(book) + part.Version.RowCount);
        }
        foreach (var book in limits.Keys)
            if (totals.GetValueOrDefault(book) > limits[book])
                throw new InvalidDataException("Prepared source row totals exceed a referencing book's replay allowance.");
        return verified;
    }

    /// <summary>Rejects changed query geometry or evidence before publishing an individual receipt.</summary>
    private static async Task VerifyPartAsync(Query query, PreparedMarketDataPart part, long maximum, CancellationToken token)
    {
        RequirePartRequest(query, part);
        var version = part.Version;
        if (version.IsCalendar) _ = await CachedMarketDataProvider.ReadPreparedCalendarAsync(version, token);
        else
        {
            // Exhaust the verified stream before admitting this version; coverage checks run at the end.
            await foreach (var _ in CachedMarketDataProvider.StreamPreparedBarsAsync(version, maximum, token)) { }
        }
    }

    /// <summary>Shares exact source request checks between first collection and verification-only reopen.</summary>
    private static void RequirePartRequest(Query query, PreparedMarketDataPart part)
    {
        var version = part.Version;
        var cache = new CachedMarketDataProvider(query.Provider, query.Run.NormalizedRoot, query.Run.CachePolicy);
        var expectedRequestHash = query.CalendarStart is { } first
            ? cache.GetPreparedCalendarRequestSha256(first, query.CalendarEnd!.Value)
            : cache.GetPreparedBarsRequestSha256(query.Ticker!, query.Timeframe!, query.Start, query.End);
        if (part.QueryId != query.Id || version.IsCalendar != query.CalendarStart.HasValue ||
            version.RequestSha256 != expectedRequestHash ||
            (!version.IsCalendar && (version.Ticker != query.Ticker || version.Timeframe != query.Timeframe || version.StartUtc != query.Start || version.EndUtc != query.End)) ||
            (version.IsCalendar && (DateOnly.FromDateTime(version.StartUtc.UtcDateTime) != query.CalendarStart || DateOnly.FromDateTime(version.EndUtc.UtcDateTime) != query.CalendarEnd)))
            throw new InvalidDataException("Prepared query receipt differs from the admitted source request.");
    }

    /// <summary>Requires the whole admitted query graph, so a published partial selection cannot authorize execution.</summary>
    private static void RequireSelection(PreparedMarketDataSelection selection, string requestHash, IReadOnlyList<Query> queries)
    {
        if (selection.SchemaVersion != 1 || selection.RequestSha256 != requestHash || selection.Parts.Count != queries.Count ||
            !selection.Parts.Select(part => part.QueryId).Order().SequenceEqual(queries.Select(query => query.Id).Order()))
            throw new InvalidDataException("Prepared snapshot does not contain the complete admitted request.");
    }

    /// <summary>Reports actual capture times and the historical revision limitation without exposing storage paths.</summary>
    private static PreparedMarketDataSummary Summary(PreparedMarketDataSelection selection, string hash)
    {
        var versions = selection.Parts.Select(part => part.Version).ToArray();
        var bars = versions.Where(version => !version.IsCalendar).ToArray();
        return new(hash[..24], hash, selection.PreparedAtUtc, bars.Min(version => version.StartUtc), bars.Max(version => version.EndUtc),
            bars.Select(version => version.ProviderIdentity).Distinct().Order().ToArray(), bars.Select(version => version.DataFeed).Distinct().Order().ToArray(),
            bars.Select(version => version.AdjustmentPolicy).Distinct().Order().ToArray(), versions.Count(version => version.Reused), versions.Count(version => !version.Reused),
            $"Historical bars captured between {versions.Min(version => version.CollectedAtUtc):O} and {versions.Max(version => version.CollectedAtUtc):O}; original historical revision availability remains unproved where applicable.");
    }

    /// <summary>Publishes immutable artifacts through an exclusively created same-directory file and refuses different existing bytes.</summary>
    private static async Task PublishExactAsync(string path, byte[] bytes, CancellationToken token)
    {
        try
        {
            await AtomicFileArtifactWriter.Instance.WriteStreamExclusiveAsync(path,
                (stream, cancellationToken) => stream.WriteAsync(bytes, cancellationToken).AsTask(), token);
        }
        catch (IOException) when (File.Exists(path))
        {
            var existing = await File.ReadAllBytesAsync(path, token);
            if (!bytes.AsSpan().SequenceEqual(existing))
                throw new InvalidDataException("Immutable comparison artifact already exists with different bytes.");
        }
    }

    /// <summary>Waits asynchronously for the current host's preparation owner; cancellation leaves all committed data intact.</summary>
    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(100, token); }
        }
    }

    /// <summary>Reads retained selection metadata; malformed committed JSON fails instead of triggering recollection.</summary>
    private static async Task<T> ReadAsync<T>(string path, CancellationToken token) =>
        JsonSerializer.Deserialize<T>(await File.ReadAllBytesAsync(path, token), Json) ?? throw new InvalidDataException("Prepared artifact is empty.");
}
