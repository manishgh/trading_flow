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

    /// <summary>Uses the original assessment cache for local runs and the configured collection path for ordinary research.</summary>
    private ICatalystProvider? CreateNewsProvider(BacktestRunConfig run)
    {
        if (!run.News.Enabled || _historicalNewsProvider is not null) return null;
        if (UseLocalReplayInputs(run))
        {
            if (run.News.ProviderName.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
            var original = CandidateIdentityConfiguration(run);
            return CachedCatalystProvider.OpenReadOnly(run.News.ProviderName,
                Path.Combine(original.NormalizedRoot, GetCacheWindowSegment(original.TimeWindow)), original.RawRoot);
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
