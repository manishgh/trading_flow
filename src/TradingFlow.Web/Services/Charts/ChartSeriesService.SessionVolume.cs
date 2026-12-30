using TradingFlow.Contracts.V1;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Web.Services.Charts;

public sealed partial class ChartSeriesService
{
    private const int MaximumLatestVolumes = 32;
    private static readonly TimeSpan LatestVolumeBudget = TimeSpan.FromSeconds(15);
    private readonly Dictionary<string, LatestVolume> latestVolumes = [];
    // One at a time, so that daily and weekly charts never take both places for loading candles.
    private readonly SemaphoreSlim latestVolumePermit = new(1);

    // The last finished result of one stock and the work on the next one. Guarded by the dictionary's lock.
    private sealed class LatestVolume
    {
        public ChartSessionVolume? Value { get; set; }
        public Task Refresh { get; set; } = Task.CompletedTask;
        public DateTimeOffset Used { get; set; }
    }

    // Returns the last finished result at once, or null before the first one, and starts the next unless it is still running.
    private ChartSessionVolume? LatestSessionVolume(string symbol)
    {
        lock (latestVolumes)
        {
            if (!latestVolumes.TryGetValue(symbol, out var latest))
            {
                if (latestVolumes.Count >= MaximumLatestVolumes)
                    latestVolumes.Remove(latestVolumes.MinBy(item => item.Value.Used).Key);
                latestVolumes[symbol] = latest = new LatestVolume();
            }
            latest.Used = clock.GetUtcNow();
            if (latest.Refresh.IsCompleted) latest.Refresh = Task.Run(() => RefreshLatestVolumeAsync(symbol, latest));
            return latest.Value;
        }
    }

    // Belongs to no single viewer and has its own time limit. A failure keeps the last result, which names its session and time.
    private async Task RefreshLatestVolumeAsync(string symbol, LatestVolume latest)
    {
        // The time limit starts with the read and outlasts the history's own, so no read runs on after the next stock starts.
        await latestVolumePermit.WaitAsync();
        try
        {
            using var budget = new CancellationTokenSource(LatestVolumeBudget);
            var value = await ReadLatestSessionVolumeAsync(symbol, budget.Token);
            lock (latestVolumes) latest.Value = value;
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Session volume unavailable for {Symbol}.", symbol);
        }
        finally
        {
            latestVolumePermit.Release();
        }
    }

    // The latest session exactly as the one-minute chart calculates it, without its line. Null when its first minutes are unknown.
    // The history reports a failed provider read as a limitation instead of throwing it.
    private async Task<ChartSessionVolume?> ReadLatestSessionVolumeAsync(string symbol, CancellationToken token)
    {
        var requestedAt = clock.GetUtcNow().ToUniversalTime();
        var history = await source.ReadLatestMinutesAsync(symbol, ChartBarProjector.NewYorkDate(requestedAt.AddTicks(-1)), token);
        if (history.Sessions.Count == 0) return null;
        var canonical = await stream.ReadChartCanonicalAsync(symbol,
            ChartBarProjector.At(history.Sessions[0], TimeOnly.MinValue), requestedAt, requestedAt, token);
        // Its own context keeps this shorter history out of the one-minute chart's stored calculation.
        var projection = ReadProjection(new ChartSeriesKey(symbol, "1m", "regular", "latest"), history, canonical,
            history.Projector, requestedAt, clock.GetUtcNow().ToUniversalTime(), false);
        if (projection.SessionVolumes?.LastOrDefault() is { } session) return session with { VwapMinutes = [], VwapPrices = [] };
        return history.Limitation is null ? null : throw new InvalidDataException(history.Limitation);
    }
}
