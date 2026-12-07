using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Storage;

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
    private Task<IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>?> PublishQuietIntervalsAsync(BacktestRunConfig run,
        IReadOnlyList<StrategyTickerBacktestBatch> batches, CancellationToken token)
    {
        var byTicker = batches
            .Where(batch => batch.IntradayQuietIntervals is { } item &&
                (item.QuietIntervals.Count > 0 || item.UnresolvedGaps.Count > 0))
            .ToDictionary(batch => batch.Ticker, batch => batch.IntradayQuietIntervals!, StringComparer.OrdinalIgnoreCase);
        return PublishQuietIntervalsAsync(run, byTicker, token);
    }

    // Writes evidence/{runName}-quiet-intervals.json for any run whose stocks had confirmed quiet intervals or unresolved gaps,
    // and returns the confirmed quiet intervals keyed by upper-case ticker symbol for chronological replay.
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>?> PublishQuietIntervalsAsync(
        BacktestRunConfig run,
        IReadOnlyDictionary<string, QuietIntervalResolution> resolutionsByTicker,
        CancellationToken token)
    {
        var resolved = resolutionsByTicker
            .Where(pair => pair.Value.QuietIntervals.Count > 0 || pair.Value.UnresolvedGaps.Count > 0)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (resolved.Length == 0) return null;
        var payload = new
        {
            runName = run.RunName,
            conditionTable = SipNonPriceSettingConditions.Version,
            stocks = resolved.ToDictionary(pair => pair.Key, pair => new
            {
                confirmedQuietIntervalsUtc = pair.Value.QuietIntervals.Order().ToArray(),
                unresolvedGapsUtc = pair.Value.UnresolvedGaps.Select(gap => new
                {
                    startUtc = gap,
                    reason = pair.Value.UnresolvedReasons.GetValueOrDefault(gap, "unresolved")
                }).ToArray(),
                tradeArchives = pair.Value.EvidenceIds
            }, StringComparer.OrdinalIgnoreCase)
        };
        await _artifactWriter.WriteTextAsync(Path.Combine(run.ResultsRoot, "evidence", $"{run.RunName}-quiet-intervals.json"),
            System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), token);
        return resolved.ToDictionary(pair => pair.Key.Trim().ToUpperInvariant(),
            pair => pair.Value.QuietIntervals, StringComparer.Ordinal);
    }

    // Resolves missing regular-session five-minute slices required by DailyRthFiveMinuteV1 candidates against sealed
    // SIP trade-print archives (or online SIP when configured), writes evidence/{runName}-quiet-intervals.json when
    // any gap exists, and returns only verified quiet slices. Unproved gaps remain unresolved and fail closed in replay.
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>?> ResolveAndPublishFineExecutionQuietIntervalsAsync(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        IReadOnlyDictionary<string, PreparedTickerEvaluationContext> tickerContexts,
        CancellationToken cancellationToken)
    {
        if (run.Engine.ExecutionReplayPolicyId != ExecutionReplayPolicy.DailyRthFiveMinuteV1 ||
            candidates.Count == 0)
        {
            return null;
        }

        var requiredByTicker = new Dictionary<string, SortedSet<DateTimeOffset>>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (candidate.ExecutionReplay is not { PolicyId: ExecutionReplayPolicy.DailyRthFiveMinuteV1, RequiredSliceStarts.Count: > 0 } replay)
            {
                continue;
            }

            var symbol = candidate.Ticker.Trim().ToUpperInvariant();
            if (!requiredByTicker.TryGetValue(symbol, out var slices))
            {
                slices = [];
                requiredByTicker[symbol] = slices;
            }

            foreach (var sliceStart in replay.RequiredSliceStarts)
            {
                slices.Add(sliceStart.ToUniversalTime());
            }
        }

        if (requiredByTicker.Count == 0)
        {
            return null;
        }

        var zone = ResolveTimezone(ResolveExchangeTimezone(strategies));
        var source = CreateIntervalTradePrintSource(run);
        var resolutions = new Dictionary<string, QuietIntervalResolution>(StringComparer.OrdinalIgnoreCase);

        foreach (var (symbol, requiredSlices) in requiredByTicker.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<OhlcvBar>? fiveMinuteBars = null;
            if (tickerContexts.TryGetValue(symbol, out var context))
            {
                context.BarsByTimeframe.TryGetValue(ExecutionReplayPolicy.Timeframe, out fiveMinuteBars);
            }

            var missingGaps = FindMissingFiveMinuteSlices(fiveMinuteBars, requiredSlices);
            if (missingGaps.Count == 0)
            {
                continue;
            }

            resolutions[symbol] = await IntradayQuietIntervals.ResolveAsync(
                symbol,
                missingGaps,
                zone,
                source,
                MaximumQuietIntervalGapsPerStock,
                cancellationToken);
        }

        return resolutions.Count == 0
            ? null
            : await PublishQuietIntervalsAsync(run, resolutions, cancellationToken);
    }

    // Identifies required five-minute slice starts absent from the ticker's observed 5m bar stream in O(K log N) for indexed series.
    private static IReadOnlyList<DateTimeOffset> FindMissingFiveMinuteSlices(
        IReadOnlyList<OhlcvBar>? fiveMinuteBars,
        SortedSet<DateTimeOffset> requiredSlices)
    {
        if (requiredSlices.Count == 0)
        {
            return Array.Empty<DateTimeOffset>();
        }

        if (fiveMinuteBars is null || fiveMinuteBars.Count == 0)
        {
            return requiredSlices.ToArray();
        }

        var missing = new List<DateTimeOffset>();
        if (fiveMinuteBars is IIndexedCandleSeries indexed)
        {
            foreach (var slice in requiredSlices)
            {
                var position = indexed.LowerBoundTimestamp(slice);
                if (position >= fiveMinuteBars.Count || fiveMinuteBars[position].Timestamp.ToUniversalTime() != slice)
                {
                    missing.Add(slice);
                }
            }

            return missing;
        }

        var minSlice = requiredSlices.Min;
        var maxSlice = requiredSlices.Max;
        var observed = new HashSet<DateTimeOffset>();
        for (var i = 0; i < fiveMinuteBars.Count; i++)
        {
            var ts = fiveMinuteBars[i].Timestamp.ToUniversalTime();
            if (ts >= minSlice && ts <= maxSlice)
            {
                observed.Add(ts);
            }
        }

        foreach (var slice in requiredSlices)
        {
            if (!observed.Contains(slice))
            {
                missing.Add(slice);
            }
        }

        return missing;
    }
}
