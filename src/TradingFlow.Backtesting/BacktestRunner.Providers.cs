using TradingFlow.Data.Catalysts;
using TradingFlow.Data.Csv;
using TradingFlow.Data.Evidence;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Backtesting;

// Research cache wrappers around the shared raw data provider composition.
public sealed partial class BacktestRunner
{
    // Deliver pipeline milestones before subsequent runner stages, without queuing a callback per candle.
    private sealed class MarketPipelineProgress(IProgress<BacktestProgress> progress, int tickerCount) : IProgress<string>
    {
        public void Report(string message) =>
            progress.Report(new BacktestProgress("market_pipeline", message, null, 0, tickerCount));
    }

    // Prepared selections require pinned exchange sessions. A file-declared CSV can be offline without one.
    private bool HasPreparedReplayInputs(PreparedMarketDataRequestReference? reference = null) =>
        verifiedPreparedReplay || preparedData is not null || preparedDataReference is not null || reference is not null;

    // Prepared books and explicit cache-only runs use the original inputs available on disk.
    private bool UseLocalReplayInputs(BacktestRunConfig run, PreparedMarketDataRequestReference? reference = null) =>
        HasPreparedReplayInputs(reference) || run.CachePolicy.Equals("cache_only", StringComparison.OrdinalIgnoreCase);

    // Opens only the run's named immutable catalog datasets for listings and splits; this adapter has no network client.
    private EvidenceCatalogMarketDataProvider? OpenFrozenCatalog(BacktestRunConfig run) =>
        run.Providers.EvidenceCatalog is { } catalog
            ? EvidenceCatalogMarketDataProvider.Open(catalog, RequireRawArchiveWriter())
            : null;

    /// <summary>Uses seeded local catalyst files when present, otherwise falls back to the logical replay cache; ordinary research uses the configured collection path.</summary>
    internal ICatalystProvider? CreateNewsProvider(BacktestRunConfig run)
    {
        if (!run.News.Enabled || _historicalNewsProvider is not null) return null;
        if (UseLocalReplayInputs(run))
        {
            if (run.News.ProviderName.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
            var (cacheSegment, archiveRoot) = ResolveLocalCatalystCache(run);
            return CachedCatalystProvider.OpenReadOnly(run.News.ProviderName, cacheSegment, archiveRoot);
        }
        var provider = _dataProviders.CreateNews(run, RequireRawArchiveWriter());

        if (provider is null ||
            run.CachePolicy.Equals("bypass", StringComparison.OrdinalIgnoreCase))
        {
            return provider;
        }

        return new CachedCatalystProvider(
            provider,
            Path.Combine(run.NormalizedRoot, GetCacheWindowSegment(run.TimeWindow)),
            run.CachePolicy,
            RequireRawArchiveWriter(),
            run.RawRoot);
    }

    // Resolves the read-only catalyst cache root for local/cache-only replays: prefers seeded provider-matching
    // catalyst files under run.NormalizedRoot (or pre-workspace logicalInputRoots) when present, otherwise falls back
    // to CandidateIdentityConfiguration so prepared replays with an empty scratch workspace still open their original cache.
    private (string CacheSegment, string ArchiveRoot) ResolveLocalCatalystCache(BacktestRunConfig run)
    {
        var windowSegment = GetCacheWindowSegment(run.TimeWindow);
        var runSegment = Path.Combine(run.NormalizedRoot, windowSegment);
        if (HasCachedCatalystFiles(runSegment, run.News.ProviderName, run.Tickers))
            return (runSegment, run.RawRoot);
        if (logicalInputRoots is { } inputRoots)
        {
            var inputSegment = Path.Combine(inputRoots.NormalizedRoot, windowSegment);
            if (!String.Equals(inputSegment, runSegment, StringComparison.OrdinalIgnoreCase) &&
                HasCachedCatalystFiles(inputSegment, run.News.ProviderName, run.Tickers))
                return (inputSegment, inputRoots.RawRoot);
        }
        var original = CandidateIdentityConfiguration(run);
        return (Path.Combine(original.NormalizedRoot, GetCacheWindowSegment(original.TimeWindow)), original.RawRoot);
    }

    // Returns true when a cache segment contains at least one provider-matching catalyst payload JSON file
    // (excluding archive receipts) inside immediate 1-level {TICKER} subdirectories.
    private static bool HasCachedCatalystFiles(string cacheSegment, string providerName, IReadOnlyCollection<string> tickers)
    {
        if (!Directory.Exists(cacheSegment)) return false;
        var provider = providerName.Trim().ToLowerInvariant();
        if (provider.Length == 0) return false;
        var pattern = $"catalysts_{provider}_*.json";
        var tickerDirs = tickers.Count > 0
            ? tickers.Select(ticker => ticker.Trim().ToUpperInvariant())
                .Where(ticker => ticker.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Select(ticker => Path.Combine(cacheSegment, ticker))
            : Directory.EnumerateDirectories(cacheSegment);
        return tickerDirs.Any(tickerDir =>
            Directory.Exists(tickerDir) &&
            Directory.EnumerateFiles(tickerDir, pattern, SearchOption.TopDirectoryOnly)
                .Any(path => !path.EndsWith(CachedCatalystProvider.ArchiveReceiptSuffix, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Reuses the shared adapter wiring while retaining research cache policy and frozen provider overrides.</summary>
    private IMarketDataProvider CreateProvider(BacktestRunConfig run)
    {
        if (preparedData is not null) return preparedData.CreateProvider(run);
        if (verifiedPreparedReplay) throw new InvalidDataException("Verified replay lost its leased candle and exchange session selection.");
        // Research replay may supply a frozen, provenance-bound source. The decision engine is unchanged.
        if (marketDataProviderFactory is not null) return marketDataProviderFactory(run);
        var provider = _dataProviders.CreateMarket(run, RequireRawArchiveWriter(), _csvSourceRoot);

        if (run.Provider.Equals("csv", StringComparison.OrdinalIgnoreCase) ||
            run.CachePolicy.Equals("bypass", StringComparison.OrdinalIgnoreCase))
        {
            return provider;
        }

        return new CachedMarketDataProvider(
            provider,
            Path.Combine(run.NormalizedRoot, GetCacheWindowSegment(run.TimeWindow)),
            run.CachePolicy);
    }

    private IRawArchiveWriter RequireRawArchiveWriter() =>
        _rawArchiveWriter ?? throw new InvalidOperationException(
            "Provider access requires a raw archive writer so required responses are durable before parsing.");

    private static string GetCacheWindowSegment(TimeWindowConfig timeWindow)
    {
        if (timeWindow.Type.Equals("rolling", StringComparison.OrdinalIgnoreCase))
        {
            return $"{timeWindow.LookbackDays + Math.Max(timeWindow.WarmupLookbackDays, 0)}d";
        }

        if (timeWindow.Start is not null && timeWindow.End is not null)
        {
            return $"{timeWindow.Start:yyyyMMdd}-{timeWindow.End:yyyyMMdd}";
        }

        return "custom-window";
    }

}
