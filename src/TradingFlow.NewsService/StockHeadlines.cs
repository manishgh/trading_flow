using System.Text.RegularExpressions;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>
/// Finds the newest headline that speaks about a stock and has a clearly good or bad tone. Providers file an article under every stock they
/// mention, so the headline itself must start with the company, as for the bad-news rules. It only reports; no order code reads it.
/// </summary>
public sealed class StockHeadlines(ArticleStore store, NewsCollector collector, SecCompanies companies, TimeProvider clock, ILogger<StockHeadlines> logger)
{
    // Three trading days with a holiday and a weekend between them, counted from the close before the first one.
    private static readonly TimeSpan LookBack = TimeSpan.FromDays(8);
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    // The company news; other sources write about whole markets.
    private static readonly string[] Providers = ["alpaca", "finviz"];
    private const int MostArticles = 50_000;
    private readonly SemaphoreSlim oneAtATime = new(1, 1);
    private Found? found;

    /// <summary>What the stored articles say, by the company a headline speaks about and by the stock it was filed under.</summary>
    private sealed record Found(long Sequence, DateTimeOffset ReadUtc, IReadOnlyDictionary<string, ScoredArticle> ByCompany, ILookup<string, ScoredArticle> ByFiling);

    /// <summary>The newest clear headline of each stock and of each fund; one without any is left out.</summary>
    public async Task<StockHeadlineAnswer> ReadAsync(IReadOnlyCollection<string> stocks, IReadOnlyCollection<string> funds, CancellationToken cancellationToken)
    {
        var articles = await FindAsync(cancellationToken);
        return new([
            .. stocks.Where(stock => articles.ByCompany.ContainsKey(companies.MainTickerOf(stock))).Select(stock => ToHeadline(stock, articles.ByCompany[companies.MainTickerOf(stock)])),
            .. funds.Where(articles.ByFiling.Contains).Select(fund => ToHeadline(fund, articles.ByFiling[fund].MaxBy(article => article.PublishedAtUtc)!))], collector.ProblemOf(Providers));
    }

    // Reads the stored articles again when new ones arrived, at most every 30 seconds however many pages ask.
    private async Task<Found> FindAsync(CancellationToken cancellationToken)
    {
        await oneAtATime.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            if (found is not null && (found.Sequence == store.NewestSequence || now - found.ReadUtc < Lifetime)) return found;
            var names = await companies.ReadNamesAsync(cancellationToken);
            var sequence = store.NewestSequence;
            var clear = store.ReadScored(0, now - LookBack, MostArticles).Where(article => Providers.Contains(article.Provider)
                && Math.Abs(article.Score) > StockHeadlineAnswer.ClearTone && article.PublishedAtUtc <= now).ToArray();
            return found = new(sequence, now,
                clear.Select(article => (Company: FindCompany(article, names), Article: article))
                    .Where(item => item.Company is not null).GroupBy(item => item.Company!, item => item.Article, StringComparer.Ordinal)
                    .ToDictionary(same => same.Key, same => same.MaxBy(article => article.PublishedAtUtc)!, StringComparer.Ordinal),
                clear.SelectMany(article => Tickers(article).Select(ticker => (ticker, article))).ToLookup(item => item.ticker, item => item.article, StringComparer.Ordinal));
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    // The company a headline starts with, or null. A headline that takes the rules too long is passed over, so that it cannot hold up all others.
    private string? FindCompany(ScoredArticle article, CompanyNames names)
    {
        try
        {
            return HeadlineRules.FindCompanyAtStart(article.Headline, Tickers(article).Select(companies.MainTickerOf).Distinct().ToArray(), names);
        }
        catch (RegexMatchTimeoutException)
        {
            logger.LogWarning("A headline of {Provider} took too long and is not shown before the open.", article.Provider);
            return null;
        }
    }

    // The stocks the provider filed an article under, in Alpaca's spelling.
    private static IEnumerable<string> Tickers(ScoredArticle article) => article.Symbols.Select(NewsPipe.ToAlpacaName);

    private static StockHeadline ToHeadline(string symbol, ScoredArticle article) =>
        new(symbol, article.Headline, article.Publisher ?? article.Provider, article.PublishedAtUtc, article.ReceivedAtUtc, article.Score);
}
