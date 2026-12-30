using System.Collections.Concurrent;

namespace TradingFlow.NewsService;

/// <summary>What one source did last. Problem is null after a read without trouble.</summary>
public sealed record SourceStatus(string Source, string State, DateTimeOffset? LastReadUtc, string? Problem, int Received = 0);

/// <summary>
/// Reads every source at its own pace and stores what arrives. Sources are independent: one failing provider never
/// delays another. Nothing is read until the news file can be opened on the data drive.
/// </summary>
public sealed class NewsCollector(
    IEnumerable<INewsSource> sources, ArticleStore store, NewsServiceSettings settings, TimeProvider clock, ILogger<NewsCollector> logger) : BackgroundService
{
    private static readonly TimeSpan OpenRetryInterval = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, SourceStatus> statuses = new(StringComparer.Ordinal);
    private volatile bool storeReady;

    /// <summary>False until the news file could be opened.</summary>
    public bool StoreReady => storeReady;

    /// <summary>Everything this service reads.</summary>
    public IReadOnlyList<INewsSource> Sources { get; } = sources.ToArray();

    /// <summary>How long a source may stay without a complete read before its news counts as missing.</summary>
    public static TimeSpan LongestPause(INewsSource source) => source.Interval * 3;

    /// <summary>The latest state of each source, by name; one that has not finished a read is "starting".</summary>
    public IReadOnlyList<SourceStatus> Statuses => Sources
        .Select(source => statuses.GetValueOrDefault(source.Name) ?? new SourceStatus(source.Name, "starting", null, null))
        .OrderBy(status => status.Source, StringComparer.Ordinal).ToArray();

    /// <summary>Why news of one of these sources is not arriving, or null. Missing news must not look like the absence of news.</summary>
    public string? ProblemOf(IReadOnlyCollection<string> names) => Statuses.FirstOrDefault(status => names.Contains(status.Source) && status.State != "ok") is { } failed
        ? $"New {failed.Source} news is not arriving. {failed.Problem}".TrimEnd() : null;

    /// <summary>Waits for the drive, then runs all sources until the service stops.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await OpenStoreAsync(stoppingToken);
        await Task.WhenAll(Sources.Select(source => RunSourceAsync(source, stoppingToken)));
    }

    // Tries until the database file is usable, so a missing drive or a locked file delays the service but never ends it.
    private async Task OpenStoreAsync(CancellationToken stoppingToken)
    {
        while (!TryOpenStore()) await Task.Delay(OpenRetryInterval, clock, stoppingToken);
        storeReady = true;
    }

    // The data folder must already exist: creating it could silently start a second store on the wrong drive.
    private bool TryOpenStore()
    {
        if (!Directory.Exists(settings.DataRoot))
        {
            logger.LogWarning("The data folder {DataRoot} is not available; waiting for its drive.", settings.DataRoot);
            return false;
        }

        try
        {
            store.Create();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            logger.LogWarning("The news file cannot be opened yet. Error={ErrorType}", error.GetType().Name);
            return false;
        }
    }

    // Repeats one source until shutdown; a source without its setting is reported once and left alone.
    private async Task RunSourceAsync(INewsSource source, CancellationToken stoppingToken)
    {
        if (source.MissingSetting is { } setting)
        {
            statuses[source.Name] = new(source.Name, "not configured", null, $"The setting {setting} is missing.");
            logger.LogWarning("News source {Source} is off because {Setting} is missing.", source.Name, setting);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await ReadOnceAsync(source, stoppingToken);
            await Task.Delay(source.Interval, clock, stoppingToken);
        }
    }

    /// <summary>Reads and stores one source once. A failure is recorded and never stops the service.</summary>
    internal async Task ReadOnceAsync(INewsSource source, CancellationToken cancellationToken)
    {
        try
        {
            var coveredUntil = store.CoveredUntil(source.Name);
            var isRefill = coveredUntil is null || clock.GetUtcNow() - coveredUntil > LongestPause(source);
            var read = await source.ReadAsync(coveredUntil, cancellationToken);
            var added = store.Save(source.Name, read, isRefill, GapReason(source.Name));
            statuses[source.Name] = new(source.Name, read.Problem is null ? "ok" : "partial", clock.GetUtcNow(), read.Problem, read.Articles.Count);
            if (added > 0) logger.LogInformation("Stored {Added} new article version(s) from {Source}. Refill={Refill}", added, source.Name, isRefill);
            if (read.SkippedArticles > 0) logger.LogWarning("{Source} returned {Skipped} article(s) without an id, headline or time.", source.Name, read.SkippedArticles);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            var problem = NewsSourceRules.DescribeFailure(error);
            statuses[source.Name] = new(source.Name, "failed", clock.GetUtcNow(), problem);
            logger.LogWarning("News source {Source} failed: {Problem} Error={ErrorType}", source.Name, problem, error.GetType().Name);
        }
    }

    // Explains a hole that this read may leave behind, from what happened just before it.
    private string GapReason(string source) => statuses.TryGetValue(source, out var last)
        ? last.State == "failed" ? $"Reading failed: {last.Problem}" : "The provider's list no longer reached back to the last read."
        : "The service was not running.";
}
