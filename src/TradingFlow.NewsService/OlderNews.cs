using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Market;

namespace TradingFlow.NewsService;

/// <summary>How far the older news is filled: the next day to read, null when nothing is missing, and why reading waits.</summary>
public sealed record OlderNewsState(DateOnly? NextDay, string? Problem);

/// <summary>
/// Fills the holes in Alpaca's news since a set day, one New York day at a time: from a file when the day was downloaded earlier, otherwise from Alpaca. Everything
/// is stored as older news with the time it really reached this computer. It reads slowly, because paper trading shares Alpaca's limit of requests a minute.
/// </summary>
public sealed class OlderNews(
    AlpacaMarketNewsReader reader, ArticleStore store, NewsCollector collector, NewsServiceSettings settings, TimeProvider clock, ILogger<OlderNews> logger) : BackgroundService
{
    private const string Source = "alpaca";
    private static readonly TimeSpan BetweenRequests = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>The present state for the health page, or null while no first day is set.</summary>
    public OlderNewsState? State { get; private set; }

    /// <summary>Fills day after day until nothing is missing, then looks again every few minutes.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.OlderNewsFrom is not { } first || !reader.IsConfigured) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var pause = BetweenRequests;
            try
            {
                if (collector.StoreReady && !await FillNextAsync(first, stoppingToken)) pause = Pause;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                // Alpaca may have refused because of too many requests, and paper trading needs them more.
                pause = Pause;
                State = new(State?.NextDay, NewsSourceRules.DescribeFailure(error));
                logger.LogWarning("Older news could not be read: {Problem} Error={ErrorType}", State.Problem, error.GetType().Name);
            }

            await Task.Delay(pause, clock, stoppingToken);
        }
    }

    /// <summary>Fills the first missing day, or the missing part of it. Returns false when nothing is missing.</summary>
    internal async Task<bool> FillNextAsync(DateOnly first, CancellationToken cancellationToken)
    {
        if (store.FindHoles(Source, StartOf(first)).FirstOrDefault() is not { } hole)
        {
            State = new(null, null);
            return false;
        }

        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(hole.FromUtc, NewYork).DateTime);
        State = new(day, null);
        var end = StartOf(day.AddDays(1));
        var part = hole with { UntilUtc = hole.UntilUtc < end ? hole.UntilUtc : end };
        var isFile = File.Exists(FileOf(day));
        var (articles, unusable) = isFile ? (await ReadFileAsync(FileOf(day), cancellationToken), 0) : await DownloadAsync(part, cancellationToken);
        var reason = isFile ? "Read from a file downloaded earlier." : unusable == 0 ? "Downloaded later." : $"Downloaded later, without {unusable} article(s) that have no id, headline or time.";
        var added = store.SaveReadLater(part with { Reason = reason }, articles, keepStored: isFile, clock.GetUtcNow());
        logger.LogInformation("Stored {Added} older article version(s) of {Day}. FromFile={FromFile}", added, day, isFile);
        return true;
    }

    // Reads all pages of the period; a failed page throws, so a day never counts as filled when it is not.
    private async Task<(IReadOnlyList<ReceivedArticle> Articles, int Unusable)> DownloadAsync(CoverageHole part, CancellationToken cancellationToken)
    {
        var articles = new List<ReceivedArticle>();
        string? pageToken = null;
        var unusable = 0;
        do
        {
            // The reader asks in whole seconds, so one more keeps the last part of a second.
            var page = await reader.ReadPageAsync(part.FromUtc, part.UntilUtc.AddSeconds(1), pageToken, cancellationToken);
            articles.AddRange(page.Articles.Select(article => new ReceivedArticle(article, page.ReceivedAtUtc)));
            unusable += page.Skipped;
            pageToken = page.NextPageToken;
            if (pageToken is not null) await Task.Delay(BetweenRequests, clock, cancellationToken);
        } while (pageToken is not null);

        return (articles, unusable);
    }

    // Reads a day's file, one article in each line. The time of the file is the time of its download.
    private static async Task<IReadOnlyList<ReceivedArticle>> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        var received = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
        return (await File.ReadAllLinesAsync(path, cancellationToken)).Where(line => line.Length > 0)
            .Select(line => new ReceivedArticle(JsonSerializer.Deserialize<NewsArticle>(line) ?? throw new InvalidDataException("An older news file has an empty line."), received)).ToArray();
    }

    // Where a day's file would be; without a set folder there is none.
    private string FileOf(DateOnly day) => Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!, settings.OlderNewsFiles ?? "none", $"{day:yyyy-MM-dd}.jsonl");

    // The first moment of a New York day.
    private static DateTimeOffset StartOf(DateOnly day) => new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), NewYork));
}
