using TradingFlow.Alpaca;

namespace TradingFlow.NewsService;

/// <summary>Reads all Alpaca news since the last covered minute. It never opens the live connection the site uses.</summary>
public sealed class AlpacaNewsSource(AlpacaMarketNewsReader reader, TimeProvider clock) : INewsSource
{
    // About a week of news; a longer hole is filled over several reads, each continuing where the last one ended.
    private const int MaximumPages = 200;

    public string Name => "alpaca";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public string? MissingSetting => reader.IsConfigured ? null : "Alpaca:KeyId and Alpaca:SecretKey";

    /// <summary>
    /// Reads page by page. When a later page fails, everything up to the last article received still counts as covered.
    /// </summary>
    public async Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken)
    {
        var until = clock.GetUtcNow();
        var from = NewsSourceRules.ReadFrom(coveredUntilUtc, until);
        var covered = coveredUntilUtc is null ? from : from + NewsSourceRules.Overlap;
        var articles = new List<ReceivedArticle>();
        var skipped = 0;
        string? pageToken = null;
        for (var page = 0; page < MaximumPages; page++)
        {
            AlpacaMarketNewsPage answer;
            try
            {
                answer = await reader.ReadPageAsync(from, until, pageToken, cancellationToken);
            }
            catch (Exception error) when (articles.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                return Interrupted(articles, from, covered, skipped, NewsSourceRules.DescribeFailure(error));
            }

            articles.AddRange(answer.Articles.Select(article => new ReceivedArticle(article, answer.ReceivedAtUtc)));
            skipped += answer.Skipped;
            pageToken = answer.NextPageToken;
            if (pageToken is null) return new(articles, from, until, skipped);
        }

        return Interrupted(articles, from, covered, skipped, "More news is waiting; the next read continues.");
    }

    // Covers up to the newest article received, or to what earlier reads had covered; the next read repeats that moment.
    private static SourceRead Interrupted(
        List<ReceivedArticle> articles, DateTimeOffset from, DateTimeOffset covered, int skipped, string problem)
    {
        if (articles.Count == 0) return new([], null, null, skipped, problem);
        var newest = articles.Max(received => received.Article.UpdatedAt ?? received.Article.CreatedAt);
        return new(articles, from, newest > covered ? newest : covered, skipped, problem);
    }
}
