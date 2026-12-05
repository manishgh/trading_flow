using TradingFlow.Domain.Backtesting;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    // Bounds trade-record requests per stock and run; gaps beyond it stay unresolved (missing evidence), never assumed quiet.
    private const int MaximumQuietIntervalGapsPerStock = 2_000;

    private IIntervalTradePrintSource? intervalTradePrintSource;
    private bool intervalTradePrintSourceResolved;

    /// <summary>
    /// Resolves SIP gap evidence using sealed local archives for prepared and cache-only runs.
    /// Online collection remains available for ordinary SIP runs.
    /// </summary>
    internal IIntervalTradePrintSource? CreateIntervalTradePrintSource(BacktestRunConfig run)
    {
        if (intervalTradePrintSourceResolved) return intervalTradePrintSource;
        intervalTradePrintSourceResolved = true;
        var sipCandles = MarketDataSupportsSipGapEvidence(run);
        if (UseLocalReplayInputs(run))
            return intervalTradePrintSource = sipCandles
                ? AlpacaSipIntervalTradePrintSource.OpenReadOnly(ResolveLocalSipIntervalTradesRoot(run))
                : null;
        if (intervalTradePrintSourceFactory is not null) return intervalTradePrintSource = intervalTradePrintSourceFactory(run);
        if (marketDataProviderFactory is not null || !sipCandles ||
            !run.Providers.Alpaca.DataFeed.Equals("sip", StringComparison.OrdinalIgnoreCase)) return null;
        var rawRoot = logicalInputRoots?.RawRoot ?? run.RawRoot;
        return intervalTradePrintSource = new AlpacaSipIntervalTradePrintSource(_dataProviders.CreateAlpacaMarketDataClient(run),
            Path.Combine(rawRoot, "sip-interval-trades"));
    }

    // Prefers a populated sip-interval-trades archive under run.RawRoot (or pre-workspace logicalInputRoots)
    // before falling back to CandidateIdentityConfiguration so an empty local folder never hides sealed archives.
    internal string ResolveLocalSipIntervalTradesRoot(BacktestRunConfig run)
    {
        var runArchiveRoot = Path.Combine(run.RawRoot, "sip-interval-trades");
        if (HasSealedSipTradeArchives(runArchiveRoot))
            return runArchiveRoot;
        if (logicalInputRoots is { } inputRoots &&
            !String.Equals(inputRoots.RawRoot, run.RawRoot, StringComparison.OrdinalIgnoreCase))
        {
            var inputArchiveRoot = Path.Combine(inputRoots.RawRoot, "sip-interval-trades");
            if (HasSealedSipTradeArchives(inputArchiveRoot))
                return inputArchiveRoot;
        }
        return Path.Combine(CandidateIdentityConfiguration(run).RawRoot, "sip-interval-trades");
    }

    // Checks the bounded 2-level {SYMBOL}/{window}/manifest.json archive layout without deep directory scans.
    private static bool HasSealedSipTradeArchives(string archiveRoot) =>
        Directory.Exists(archiveRoot) &&
        Directory.EnumerateDirectories(archiveRoot)
            .SelectMany(symbolDir => Directory.EnumerateDirectories(symbolDir))
            .Any(windowDir => File.Exists(Path.Combine(windowDir, "manifest.json")));

    // Match tape evidence to the same SIP feed as the candle source.
    private static bool MarketDataSupportsSipGapEvidence(BacktestRunConfig run) =>
        run.Provider.Equals(TradingFlow.Data.Evidence.EvidenceCatalogMarketDataProvider.ProviderName, StringComparison.OrdinalIgnoreCase) ||
        run.Provider.Equals("alpaca", StringComparison.OrdinalIgnoreCase) &&
        run.Providers.Alpaca.DataFeed.Equals("sip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Publishes each stock's confirmed quiet intervals, unresolved gaps and trade-archive references beside the results,
    /// and returns the quiet intervals per stock for the fill replay. Nothing is written when no stock had a gap.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>?> PublishQuietIntervalsAsync(BacktestRunConfig run,
        IReadOnlyList<StrategyTickerBacktestBatch> batches, CancellationToken token)
    {
        var resolved = batches.Where(batch => batch.IntradayQuietIntervals is { } item &&
            (item.QuietIntervals.Count > 0 || item.UnresolvedGaps.Count > 0)).ToArray();
        if (resolved.Length == 0) return null;
        var payload = new
        {
            runName = run.RunName,
            conditionTable = SipNonPriceSettingConditions.Version,
            stocks = resolved.ToDictionary(batch => batch.Ticker, batch => new
            {
                confirmedQuietIntervalsUtc = batch.IntradayQuietIntervals!.QuietIntervals.Order().ToArray(),
                unresolvedGapsUtc = batch.IntradayQuietIntervals.UnresolvedGaps.Select(gap => new
                {
                    startUtc = gap,
                    reason = batch.IntradayQuietIntervals.UnresolvedReasons.GetValueOrDefault(gap, "unresolved")
                }).ToArray(),
                tradeArchives = batch.IntradayQuietIntervals.EvidenceIds
            }, StringComparer.OrdinalIgnoreCase)
        };
        await _artifactWriter.WriteTextAsync(Path.Combine(run.ResultsRoot, "evidence", $"{run.RunName}-quiet-intervals.json"),
            System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), token);
        return resolved.ToDictionary(batch => batch.Ticker.ToUpperInvariant(),
            batch => batch.IntradayQuietIntervals!.QuietIntervals, StringComparer.Ordinal);
    }
}
