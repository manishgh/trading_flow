using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Backtesting;
using TradingFlow.Data.Evidence;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Universe;

internal sealed record RawSlice(string OriginalRunPath, string OriginalRunSha256, DateTimeOffset EvaluationStart,
    DateTimeOffset EvaluationEnd, DateTimeOffset DataStart, string[] Symbols, OhlcvBar[] Bars,
    Dictionary<DateOnly, MarketSessionSchedule> Calendar, Dictionary<string, string> Listings,
    Dictionary<string, IReadOnlyList<ShareSplit>> Splits, CatalystEvent[] News, object[]? SourceFiles = null);

internal static class RetainedRawSlice
{
    // Run only in the exclusive guarded slot. The evidence adapter filters symbol/date partitions before decoding.
    // This freezes one small shared input once; old/current executions never recollect or reclassify it.
    internal static async Task FreezeAsync(string originalRunPath, string newFolder)
    {
        if (Directory.Exists(newFolder)) throw new IOException("Raw fixture folder must be new.");
        Directory.CreateDirectory(newFolder);
        var sourceRun = new SimpleYamlReader().ReadBacktestRun(originalRunPath);
        var start = DateTimeOffset.Parse("2026-10-14T04:00:00Z");
        var end = DateTimeOffset.Parse("2026-10-16T04:00:00Z");
        var dataStart = start.AddDays(-sourceRun.TimeWindow.WarmupLookbackDays);
        var from = dataStart.AddDays(-155); // Exact canonical70-close regime overfetch.
        string[] symbols = ["ASTS"];
        if (symbols.Any(symbol => !sourceRun.Tickers.Contains(symbol, StringComparer.Ordinal)))
            throw new InvalidDataException("Frozen diagnostic symbols must belong to the original saved universe.");
        var ranked = sourceRun.Universe!.RankedMembership!;
        var screen = PublishedResearchScreen.Read(Path.GetDirectoryName(ranked.ManifestPath)!, ranked.ManifestSha256);
        var membership = screen.ToMembership(new(2026, 10, 14), new(2026, 10, 15));
        if (symbols.Any(symbol => membership.EligibleDays(symbol).Count == 0))
            throw new InvalidDataException("Every selected raw-fixture symbol must have an actual eligible decision session in the original screen.");
        var provider = EvidenceCatalogMarketDataProvider.Open(sourceRun.Providers.EvidenceCatalog!,
            new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(newFolder, "source-receipts"))));
        var rows = new List<OhlcvBar>();
        foreach (var symbol in symbols.Concat(["SPY", "QQQ"]))
        {
            await foreach (var bar in provider.GetBarsAsync([symbol], ["1d"], from, end, default)) rows.Add(bar);
            if (symbols.Contains(symbol))
                await foreach (var bar in provider.GetBarsAsync([symbol], ["5m"], dataStart, end, default)) rows.Add(bar);
        }
        if (rows.Count > 150_000) throw new InvalidDataException("Small raw fixture exceeds its explicit150000bar limit.");
        foreach (var symbol in symbols.Concat(["SPY", "QQQ"]))
            if (rows.Count(bar => bar.Ticker == symbol && bar.Timeframe == "1d") < 260)
                throw new InvalidDataException(symbol + " lacks the required raw daily warmup.");
        var calendarThrough = DateOnly.FromDateTime(start.UtcDateTime).AddDays(14);
        if (calendarThrough > screen.Manifest.To) calendarThrough = screen.Manifest.To;
        var schedules = await provider.LoadMarketSessionSchedulesAsync(DateOnly.FromDateTime(from.UtcDateTime).AddDays(-2), calendarThrough, default);
        var listings = (await provider.LoadListingExchangesAsync(default)).Where(pair => symbols.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var splits = (await provider.LoadShareSplitsAsync(default)).Where(pair => symbols.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        provider = null!; // Release decoded source partitions before article classification in this bounded fixture producer.
        GC.Collect(); GC.WaitForPendingFinalizers();
        var package = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sourceRun.Providers.EvidenceCatalog!.CatalogPath))!,
            "historical-news-source-packages", "diagnostic-20261022-verified");
        var news = new List<CatalystEvent>();
        var sources = new List<object>();
        var receipts = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(Path.Combine(package, "receipts"), "observation-*.json"))
        {
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var item = receipt.RootElement;
            if (item.TryGetProperty("PayloadSha256", out var hash) && item.TryGetProperty("CapturedUtc", out var captured) && captured.ValueKind == JsonValueKind.String)
            {
                var key = hash.GetString()!;
                var received = captured.GetDateTimeOffset();
                if (!receipts.TryGetValue(key, out var previous) || received < previous) receipts[key] = received;
                sources.Add(new { Path = path, Sha256 = HashFile(path), Length = new FileInfo(path).Length });
            }
        }
        var analyzer = new VaderSentimentAnalyzer();
        var classified = DateTimeOffset.UtcNow;
        foreach (var path in Directory.EnumerateFiles(Path.Combine(package, "datasets"), "*.json").Order(StringComparer.Ordinal))
        {
            if (new FileInfo(path).Length > 20_000_000) throw new InvalidDataException("Article source page exceeds20MB bounded fixture limit.");
            var bytes = await File.ReadAllBytesAsync(path);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("news", out var articles)) continue;
            sources.Add(new { Path = path, Sha256 = hash, Length = bytes.Length });
            foreach (var item in articles.EnumerateArray())
            {
                var articleSymbols = item.GetProperty("symbols").EnumerateArray().Select(value => value.GetString()!).ToArray();
                var selected = symbols.Where(symbol => articleSymbols.Contains(symbol, StringComparer.Ordinal)).ToArray();
                if (selected.Length == 0) continue;
                var created = item.GetProperty("created_at").GetDateTimeOffset();
                var updated = item.GetProperty("updated_at").GetDateTimeOffset();
                if (created >= end || created < start.AddDays(-5)) continue;
                string? Text(string key) => item.TryGetProperty(key, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                var article = new NewsArticle("alpaca", item.GetProperty("id").ToString(), item.GetProperty("headline").GetString()!,
                    created, articleSymbols, Text("summary"), Text("content"), Text("source"), Text("url"), updated);
                var sentiment = await analyzer.AnalyzeAsync(article, default);
                DateTimeOffset? received = receipts.TryGetValue(hash, out var receiptAt) ? receiptAt : null;
                foreach (var symbol in selected) news.Add(new(symbol, created, CatalystType.NewsReport, article.Headline, sentiment.Score,
                    "alpaca", article.Id, article.Summary, article.Source, article.Url, received, updated,
                    received.HasValue ? CatalystAvailabilityEvidence.ObservedReceiptTime : CatalystAvailabilityEvidence.ProviderUpdatedTimestampOnly,
                    received is { } at && at > classified ? at : classified,
                    CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime, "vader"));
            }
        }
        var uniqueNews = news.DistinctBy(story => (story.Ticker, story.ExternalId, story.UpdatedAt)).OrderBy(story => story.Ticker)
            .ThenBy(story => story.Timestamp).ThenBy(story => story.ExternalId).ToArray();
        if (uniqueNews.Length == 0) throw new InvalidDataException("The selected raw fixture has no dated retained articles; never replace them with invented absence.");
        var slice = new RawSlice(Path.GetFullPath(originalRunPath), HashFile(originalRunPath), start, end, dataStart, symbols,
            rows.OrderBy(bar => bar.Ticker).ThenBy(bar => bar.Timeframe).ThenBy(bar => bar.Timestamp).ToArray(),
            schedules.ToDictionary(pair => pair.Key, pair => pair.Value), listings.Where(pair => symbols.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value),
            splits.Where(pair => symbols.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value), uniqueNews, sources.ToArray());
        await WriteNewAsync(Path.Combine(newFolder, "slice.json"), slice);
        await WriteNewAsync(Path.Combine(newFolder, "scope.json"), new { Source = sourceRun.Providers.EvidenceCatalog,
            Selection = "ASTS belongs to the original universe, is eligible in the original screen on14/15October and intersects the retained article package; diagnostic only, no return selection. Earlier dates keep the normal resolver's14day forward calendar inside the pinned dataset'sOctober30end.",
            Classification = "Frozen once offline using the ordinary named VADER fallback; no historical FinBERT accuracy claim.", ClassifiedAtUtc = classified,
            HistoricalArticleCompleteness = "Not established; only these retained revisions are supplied equally to each engine.", SliceSha256 = HashFile(Path.Combine(newFolder, "slice.json")) });
    }

    internal static string HashFile(string path) { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
    internal static async Task WriteNewAsync(string path, object data)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await JsonSerializer.SerializeAsync(stream, data, new JsonSerializerOptions { WriteIndented = true }); stream.Flush(true);
    }
}

internal sealed class FrozenRawProvider(RawSlice slice, Action<string, object>? recordRead = null) : IMarketDataProvider, IMarketSessionScheduleProvider,
    IMarketDataProvenanceProvider, IListingExchangeSource, IShareSplitProvider
{
    public MarketDataProvenance MarketDataProvenance => new("tradingflow_evidence_catalog", "sip", "raw");
    public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> frames,
        DateTimeOffset start, DateTimeOffset end, [EnumeratorCancellation] CancellationToken token)
    {
        if (start < slice.DataStart.AddDays(-155) || end > slice.EvaluationEnd) throw new InvalidDataException("Raw fixture query exceeds the sealed input bounds.");
        foreach (var ticker in tickers) foreach (var frame in frames)
        {
            if (!slice.Symbols.Concat(["SPY", "QQQ"]).Contains(ticker) || frame is not ("1d" or "5m"))
                throw new InvalidDataException("Raw fixture query requests an unsealed source.");
            var rows = slice.Bars.Where(bar => bar.Ticker == ticker && bar.Timeframe == frame && bar.Timestamp >= start && bar.Timestamp < end).ToArray();
            recordRead?.Invoke($"{ticker}|{frame}|{start:O}|{end:O}", new { Ticker = ticker, Timeframe = frame, Start = start, End = end,
                Count = rows.Length, RowsSha256 = TradingFlow.Domain.Research.EvidenceCanonicalJson.ComputeSha256(rows) });
            foreach (var bar in rows)
            { token.ThrowIfCancellationRequested(); yield return bar; }
        }
        await Task.CompletedTask;
    }
    public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(DateOnly start, DateOnly end, CancellationToken token)
    {
        var result = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var day = start; day <= end; day = day.AddDays(1)) result.Add(day, slice.Calendar.TryGetValue(day, out var value)
            ? value : throw new InvalidDataException("Raw fixture calendar query exceeds sealed dates."));
        return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(result);
    }
    public Task<IReadOnlyDictionary<string, string>> LoadListingExchangesAsync(CancellationToken token) => Task.FromResult<IReadOnlyDictionary<string, string>>(slice.Listings);
    public Task<IReadOnlyDictionary<string, IReadOnlyList<ShareSplit>>> LoadShareSplitsAsync(CancellationToken token) => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<ShareSplit>>>(slice.Splits);
}
