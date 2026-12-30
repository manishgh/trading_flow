using System.Collections.Concurrent;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>Reads the text of an article.</summary>
internal static class ArticlePages
{
    /// <summary>
    /// Whether the provider sent a text or links to one. A linked page may be about a different story. The SEC wants a contact in every request and its page is only a list of
    /// files, so filings have no text.
    /// </summary>
    public static bool HasText(NewsArticle article) => article.Content is not null
        || article.Provider != "sec_edgar" && NewsLinkMatch.Classify(article.Provider, article.Headline, article.Url) == NewsLinkMatch.Article;

    /// <summary>The text the provider sent, or that of the linked page. Null when there is none or the page could not be read.</summary>
    public static async Task<string?> ReadTextAsync(this ArticleTextFetcher pages, NewsArticle article, CancellationToken cancellationToken) => article.Content
        ?? (HasText(article) ? await pages.FetchTextAsync(article.Url, cancellationToken) : null);
}

/// <summary>
/// Finds the sentence of an article that speaks most clearly against a stock, with one FinBERT request for each sentence. It is asked only for articles behind an alert, because a
/// long release takes some seconds. The article's own score stays as it is.
/// </summary>
public sealed class ArticleSentences(ArticleStore store, NewsSentimentAnalyzer analyzer, ArticleTextFetcher pages, IHostApplicationLifetime lifetime)
{
    // Weaker sentences say nothing clear.
    private const decimal ClearlyBad = -0.5m;
    private const int MostKept = 500;
    private readonly ConcurrentDictionary<long, Lazy<Task<ArticleSentence>>> found = new();
    // One article after the other, so that new articles get their scores in between.
    private readonly SemaphoreSlim oneAtATime = new(1, 1);

    /// <summary>The answer for one article. The work goes on when the asking program gives up waiting, and its next question gets the result; a failure is not kept.</summary>
    public async Task<ArticleSentence> ReadAsync(long article, CancellationToken cancellationToken)
    {
        if (found.Count >= MostKept) found.Clear();
        var work = found.GetOrAdd(article, sequence => new(() => FindAsync(sequence, lifetime.ApplicationStopping)));
        try
        {
            return await work.Value.WaitAsync(cancellationToken);
        }
        catch when (work.Value.IsFaulted || work.Value.IsCanceled)
        {
            found.TryRemove(new(article, work));
            throw;
        }
    }

    // Scores every sentence. Without FinBERT there is no answer, because a word list is too coarse for one sentence.
    private async Task<ArticleSentence> FindAsync(long sequence, CancellationToken cancellationToken)
    {
        await oneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (store.ReadArticle(sequence)?.Article is not { } article || !ArticlePages.HasText(article)) return new((string?)null);
            var text = await pages.ReadTextAsync(article, cancellationToken) ?? throw new InvalidOperationException("The text of the article could not be read.");
            var (worst, lowest) = ((string?)null, ClearlyBad);
            foreach (var sentence in ArticleTextRules.Sentences(text))
            {
                var result = await analyzer.AnalyzeInBackgroundAsync(new NewsArticle(article.Provider, article.Id, sentence, article.CreatedAt, article.Symbols), cancellationToken);
                if (NewsSentimentAnalyzer.IsFallback(result.AnalyzerName)) throw new InvalidOperationException("FinBERT does not answer at the moment.");
                if (result.Score <= lowest) (worst, lowest) = (sentence, result.Score);
            }

            return new(worst);
        }
        finally
        {
            oneAtATime.Release();
        }
    }
}
