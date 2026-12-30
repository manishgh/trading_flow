using System.Collections.Concurrent;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>
/// Gives every article of the last five days its FinBERT score, listed stocks first. While FinBERT does not answer, a simpler word list
/// scores at once, so no article waits, and FinBERT scores it again later. Older news, for example a new stock's history, stays without a score.
/// It starts only when this service has taken over from the site, because both use the same FinBERT helper.
/// </summary>
public sealed class ArticleScorer(
    ArticleStore store, NewsCollector collector, NewsSentimentAnalyzer analyzer, ArticleTextFetcher pages, NewsServiceSettings settings, TimeProvider clock, ILogger<ArticleScorer> logger) : BackgroundService
{
    /// <summary>The site shows three days. Two more cover a filing accepted on the evening before a long weekend and released after it.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromDays(5);

    private const int AtOnce = 4;
    // Few at a time, so slow web pages delay a new article about a held stock by seconds only.
    private const int MostAtATime = 8;
    private const int MostAgain = 40;
    private const int FailuresBeforeStop = 3;
    private static readonly TimeSpan IdlePause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PauseAfterFailedRetry = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<long, DateTimeOffset> triedAgainFrom = new();
    private DateTimeOffset nextRetry;
    private long? emptyAt;
    private bool hadProblem;

    /// <summary>Why scores come from the word list at the moment, or null.</summary>
    public string? Problem => analyzer.Problem;

    /// <summary>Scores until the service stops; a locked or missing news file only delays it.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (settings.ReplacesSite && !stoppingToken.IsCancellationRequested)
        {
            var isIdle = true;
            try
            {
                if (collector.StoreReady) isIdle = await ScoreNextAsync(stoppingToken) == 0;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Articles could not be scored: {Problem} Error={ErrorType}", NewsSourceRules.DescribeFailure(error), error.GetType().Name);
            }

            if (isIdle) await Task.Delay(IdlePause, clock, stoppingToken);
        }
    }

    /// <summary>Scores the next articles without any score; when there are none, FinBERT gets another chance once a minute. Returns how many were tried.</summary>
    internal async Task<int> ScoreNextAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        foreach (var due in triedAgainFrom.Where(entry => entry.Value <= now)) triedAgainFrom.TryRemove(due.Key, out _);
        var newest = store.NewestSequence;
        var waiting = newest == emptyAt ? [] : NextWaiting(now, null, MostAtATime);
        await Parallel.ForEachAsync(waiting, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = cancellationToken }, ScoreAsync);
        if (waiting.Count == 0 && triedAgainFrom.IsEmpty) emptyAt = newest;
        if (waiting.Count == 0 && now >= nextRetry)
        {
            nextRetry = now + RetryInterval;
            await analyzer.ReadHealthAsync(cancellationToken);
            // Once FinBERT is back, the articles that failed because of it need not wait any longer.
            if (hadProblem && Problem is null) triedAgainFrom.Clear();
            hadProblem = Problem is not null;
            if (analyzer.IsConfigured) await ScoreAgainAsync(NextWaiting(now, NewsSentimentAnalyzer.FallbackName, MostAgain), cancellationToken);
        }

        return waiting.Count;
    }

    // The next articles without those that failed a moment ago, so a few that always fail cannot hold up the others.
    private IReadOnlyList<UnscoredArticle> NextWaiting(DateTimeOffset now, string? scorer, int count) =>
        store.ListUnscored(now - Period, scorer, count + triedAgainFrom.Count).Where(item => !triedAgainFrom.ContainsKey(item.Sequence)).Take(count).ToArray();

    // Scores one article; a failure is noted and tried again later.
    private async ValueTask ScoreAsync(UnscoredArticle waiting, CancellationToken cancellationToken)
    {
        try
        {
            var article = waiting.Article;
            var linkedText = await ReadLinkedTextAsync(article, cancellationToken);
            var result = await analyzer.AnalyzeAsync(article with { Content = article.Content ?? linkedText }, cancellationToken);
            store.SaveScore(waiting.Sequence, result.Score, result.AnalyzerName, ArticleTextFetcher.Preview(article.Summary, linkedText), clock.GetUtcNow());
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            triedAgainFrom[waiting.Sequence] = clock.GetUtcNow() + RetryInterval;
            logger.LogWarning("Article {Sequence} could not be scored: {Problem} Error={ErrorType}", waiting.Sequence, NewsSourceRules.DescribeFailure(error), error.GetType().Name);
        }
    }

    // Alpaca sends an article's text. For others the linked page is read, unless it may be about a different story.
    // The SEC wants a contact in every request and its page is only a list of files, so filings keep their own summary.
    private async Task<string?> ReadLinkedTextAsync(NewsArticle article, CancellationToken cancellationToken) =>
        article is { Content: null, Provider: not "sec_edgar" } && NewsLinkMatch.Classify(article.Provider, article.Headline, article.Url) == NewsLinkMatch.Article
            ? await pages.FetchTextAsync(article.Url, cancellationToken) : null;

    // Replaces word-list scores and stops after a few failures in a row, so a stopped FinBERT costs little.
    private async Task ScoreAgainAsync(IReadOnlyList<UnscoredArticle> waiting, CancellationToken cancellationToken)
    {
        var failures = 0;
        foreach (var item in waiting.TakeWhile(_ => failures < FailuresBeforeStop))
        {
            var result = await analyzer.AnalyzeInBackgroundAsync(item.Article, cancellationToken);
            failures = NewsSentimentAnalyzer.IsFallback(result.AnalyzerName) ? failures + 1 : 0;
            if (failures == 0) store.SaveScore(item.Sequence, result.Score, result.AnalyzerName, item.Article.Summary, clock.GetUtcNow());
            else triedAgainFrom[item.Sequence] = clock.GetUtcNow() + PauseAfterFailedRetry;
        }
    }
}
