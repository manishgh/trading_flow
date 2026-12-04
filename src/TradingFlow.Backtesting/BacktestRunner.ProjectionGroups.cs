using TradingFlow.Domain.Backtesting;
using Microsoft.Extensions.Logging;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    internal sealed record ProjectionGroupSpec(MarketEvidenceProfile Profile, IndicatorFeatureFlags EnabledFeatures);

    private sealed record MissingProjection(string Key, MarketEvidenceProfile Profile, IndicatorFeatureFlags EnabledFeatures,
        string? Manifest, IndicatorSnapshotSpool.Series? Series, Action<IndicatorSnapshot> Append);

    // One private spool bounds book read handles and cache pages regardless of how many immutable equivalence groups it borrows.
    private async Task<Dictionary<(string Ticker, string Timeframe, string Key), IReadOnlyList<IndicatorSnapshot>>>
        PrepareProjectionGroupsAsync(BacktestRunConfig run, CandlePipelineResult market,
            IReadOnlyDictionary<string, ProjectionGroupSpec> settings, CancellationToken token,
            IProgress<BacktestProgress>? progress = null)
    {
        var outputs = new Dictionary<(string Ticker, string Timeframe, string Key), IReadOnlyList<IndicatorSnapshot>>();
        if (settings.Count == 0) return outputs;
        var store = _transientArtifactRoot is null ? null : new IndicatorSnapshotSpool(
            Path.Combine(TransientArtifactRoot, "candles", "indicator-projections-" + Guid.NewGuid().ToString("N") + ".sqlite"));
        if (store is not null) ownedIndicatorProjections.Add(store);
        var root = Path.Combine(logicalInputRoots?.NormalizedRoot ?? run.NormalizedRoot, "_indicator-projections");
        var useDiskCache = store is not null && UseDiskIndicatorProjectionCache;
        var findProjectionSource = useDiskCache ? preparedData?.CreateProjectionSourceLookup(run) : null;
        var orderedStates = market.TickerStates.Values.OrderBy(item => item.Ticker, StringComparer.Ordinal).ToArray();
        var totalTickers = orderedStates.Length;
        var completedTickers = 0;
        var nextProgressReportAt = DateTimeOffset.MinValue;
        foreach (var state in orderedStates)
        {
            foreach (var frame in state.BarsByTimeframe.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                var profiles = settings.Where(item => item.Key.EndsWith(":" + frame.Key, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
                if (profiles.Length == 0) continue;
                var sourceManifest = useDiskCache ? ProjectionSourceManifest(run, market, state.Ticker, frame.Key, findProjectionSource) : null;
                // Only this source lock survives the calculation. Profile locks are acquired briefly, one at a time, inside it.
                using var sourceOwner = sourceManifest is null ? null
                    : await VerifiedIndicatorProjectionCache.AcquireSourceAsync(root, sourceManifest, token);
                var missing = new List<MissingProjection>();
                foreach (var profile in profiles)
                {
                    token.ThrowIfCancellationRequested();
                    var identity = (state.Ticker, frame.Key, profile.Key);
                    var manifest = sourceManifest is null ? null : ProjectionManifest(sourceManifest, profile.Key, profile.Value.Profile, profile.Value.EnabledFeatures);
                    if (store is null)
                    {
                        var values = new List<IndicatorSnapshot>(frame.Value.Count);
                        outputs.Add(identity, values);
                        missing.Add(new(profile.Key, profile.Value.Profile, profile.Value.EnabledFeatures, null, null, values.Add));
                        continue;
                    }
                    var target = store.CreateSeries();
                    outputs.Add(identity, target);
                    using var cached = manifest is null ? null : await VerifiedIndicatorProjectionCache.TryOpenAsync(root, manifest, token);
                    if (cached is not null)
                    {
                        _ = cached.ReadPublishedSeries([frame.Value.Count]);
                        store.CopySeriesFrom(cached, 0, target, frame.Value.Count, token);
                        _logger.LogInformation(new EventId(28701, "IndicatorProjectionCacheHit"),
                            "Reused verified indicator projection {Ticker} {Timeframe} {IndicatorKey}", state.Ticker, frame.Key, profile.Key);
                    }
                    else missing.Add(new(profile.Key, profile.Value.Profile, profile.Value.EnabledFeatures, manifest, target, target.Append));
                }
                if (missing.Count == 0) continue;
                var basis = state.BasisByTimeframe.TryGetValue(frame.Key, out var admittedBasis)
                    ? admittedBasis : MarketSourceBasis.FromSeries(frame.Value);
                await CalculateProjectionGroupAsync(state.Ticker, frame.Key, frame.Value, basis, missing, token, ReplayMetrics);
                foreach (var projection in missing)
                    _logger.LogInformation(new EventId(28702, "IndicatorProjectionCalculated"),
                        "Calculated indicator projection {Ticker} {Timeframe} {IndicatorKey}", state.Ticker, frame.Key, projection.Key);
                if (store is null) continue;
                foreach (var projection in missing.Where(item => item.Manifest is not null))
                {
                    using var publication = await VerifiedIndicatorProjectionCache.AcquireAsync(root, projection.Manifest!, token);
                    using var existing = publication.Existing;
                    if (existing is not null) continue;
                    using var writer = new IndicatorSnapshotSpool(publication.StagingPath!);
                    var target = writer.CreateSeries();
                    writer.CopySeriesFrom(store, projection.Series!.Id, target, projection.Series.Count, token);
                    writer.CompleteWrites(token);
                    using var published = await publication.PublishAsync(writer, token);
                }
            }
            completedTickers++;
            var now = DateTimeOffset.UtcNow;
            if (progress is not null && (completedTickers == totalTickers || now >= nextProgressReportAt))
            {
                nextProgressReportAt = now.AddSeconds(2);
                progress.Report(new BacktestProgress(
                    "indicator_projections",
                    $"Prepared indicator projections for {completedTickers}/{totalTickers} ticker(s).",
                    state.Ticker,
                    completedTickers,
                    totalTickers));
            }
        }
        store?.CompleteWrites(token);
        return outputs;
    }

    // Every missing profile sees the same single source enumeration; a hit neither rebuilds its state nor subscribes to calculation.
    private static async Task CalculateProjectionGroupAsync(string ticker, string timeframe, IReadOnlyList<OhlcvBar> bars,
        MarketSourceBasis? basis, IReadOnlyList<MissingProjection> missing, CancellationToken token,
        BacktestReplayMetrics? metrics = null)
    {
        var calculators = missing.ToDictionary(item => item.Key,
            item => new CandleCloseIndicators(item.Profile, basis, item.EnabledFeatures), StringComparer.Ordinal);
        var subscriptions = missing.Select(item => new CandleFanoutSubscription(timeframe, item.Key, (frame, _) =>
        {
            var completed = frame.Candle.Timestamp.Add(TimeframeParser.Parse(timeframe));
            item.Append(frame.Indicators! with { AvailableAtUtc = frame.AvailableAtUtc > completed ? frame.AvailableAtUtc : null });
            return ValueTask.CompletedTask;
        })).ToArray();
        var clock = DateTimeOffset.MinValue;
        await CandleCloseFanout.RunAsync([new(ticker, timeframe, bars)], subscriptions,
            (key, bar) => calculators[key].Append(bar), AvailableAt, null, token);
        if (metrics is not null && bars.Count > 0)
        {
            metrics.RecordIndicatorUpdates(timeframe, (long)bars.Count * missing.Count);
        }

        DateTimeOffset AvailableAt(OhlcvBar bar)
        {
            var completed = bar.Timestamp.Add(TimeframeParser.Parse(bar.Timeframe));
            var available = bar.KnownAtUtc is { } received && received > completed ? received : completed;
            if (available > clock) clock = available;
            return clock;
        }
    }
}
