using System.Text.RegularExpressions;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>
/// Reads every stored headline with the rules for good news and answers which of it still counts for a stock. All findings are stored, so that they can be checked by hand;
/// without asking for every kind only those that passed that check are given out. It only reports: no order code reads it.
/// </summary>
public sealed class GoodNewsFinder(ArticleStore store, NewsCollector collector, SecCompanies companies, TimeProvider clock, ILogger<GoodNewsFinder> logger) : BackgroundService
{
    private const int MostAtATime = 500;
    // Headlines about one event within these days belong together; minor news is a new event each day.
    private const int SameEventDays = 7;
    // The longest counting time, 60 trading days, with weekends and holidays.
    private static readonly TimeSpan LongestCount = TimeSpan.FromDays(95);
    private static readonly TimeSpan IdlePause = TimeSpan.FromSeconds(5);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    // The company news. Other sources write about whole markets, and the SEC's filings have no headline of their own.
    private static readonly string[] Providers = ["alpaca", "finviz"];
    private static readonly IReadOnlySet<GoodNewsKind> EveryKind = Enum.GetValues<GoodNewsKind>().ToHashSet();
    private long? readUntil;
    private string? problem = "The stored news has not been checked for good news yet.";

    /// <summary>Reads new articles until the service stops; a failure is reported and tried again.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var isIdle = true;
            try
            {
                if (collector.StoreReady) isIdle = await ReadNextAsync(stoppingToken) < MostAtATime;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                var reason = $"New headlines are not checked for good news: {NewsSourceRules.DescribeFailure(error)}";
                if (reason != problem) logger.LogWarning("{Problem} Error={ErrorType}", reason, error.GetType().Name);
                problem = reason;
            }

            if (isIdle) await Task.Delay(IdlePause, clock, stoppingToken);
        }
    }

    /// <summary>Reads the next articles and returns how many there were.</summary>
    internal async Task<int> ReadNextAsync(CancellationToken cancellationToken)
    {
        var newest = store.NewestSequence;
        if (newest == readUntil) return 0;
        var names = await companies.ReadNamesAsync(cancellationToken);
        var articles = store.ListUnchecked(GoodNewsRules.Version, MostAtATime);
        if (articles.Count > 0)
            store.SaveFindings(GoodNewsRules.Version, articles[^1].Sequence, articles.Where(item => Providers.Contains(item.Article.Provider)).SelectMany(item => Find(item, names)).ToArray(), clock.GetUtcNow());
        if (articles.Count == MostAtATime) return articles.Count;
        readUntil = newest;
        problem = null;
        return articles.Count;
    }

    /// <summary>The good news of these stocks that still counts today, newest first, of the kinds that passed the check.</summary>
    public GoodNewsAnswer Read(IReadOnlyCollection<string> symbols) => Read(symbols, GoodNewsRules.Checked);

    /// <summary>The good news of every kind of the last three months, newest first, also when it no longer counts. NotShown still names the kinds whose rules were not checked by hand.</summary>
    public GoodNewsAnswer ReadEveryKind(IReadOnlyCollection<string> symbols) =>
        Read(symbols, EveryKind, isOlderToo: true) with { NotShown = EveryKind.Except(GoodNewsRules.Checked).ToArray() };

    // The same for given kinds, so that a test can see what an answer looks like once kinds are checked.
    internal GoodNewsAnswer Read(IReadOnlyCollection<string> symbols, IReadOnlySet<GoodNewsKind> shown, bool isOlderToo = false)
    {
        var now = clock.GetUtcNow();
        var asked = symbols.ToLookup(companies.MainTickerOf, StringComparer.Ordinal);
        var stories = shown.Count == 0 ? [] : store.ReadGoodNews(companies.ShareClassesOf(asked.Select(company => company.Key).ToHashSet()), now - LongestCount)
            .Where(news => shown.Contains(news.Kind)).Select(news => news with { Symbol = companies.MainTickerOf(news.Symbol) })
            .GroupBy(news => (news.Symbol, news.Kind)).SelectMany(ToStories).Where(story => isOlderToo || story.CountsUntil >= DayOf(now))
            .SelectMany(story => asked[story.Symbol].Select(symbol => story with { Symbol = symbol })).OrderByDescending(story => story.PublishedAtUtc).ToArray();
        return new(stories, EveryKind.Except(shown).ToArray(), problem ?? collector.ProblemOf(Providers));
    }

    // A headline that takes the rules too long gets no answer, so that it cannot stop the check of all later ones.
    private IEnumerable<(long, RuleFinding)> Find(UncheckedArticle item, CompanyNames names)
    {
        try
        {
            return GoodNewsRules.Find(item.Article.Headline, companies.MainTickersOf(item.Article), names).Select(finding => (item.Sequence, new RuleFinding(finding.Symbol, finding.Kind.ToString(), finding.MatchedText))).ToArray();
        }
        catch (RegexMatchTimeoutException)
        {
            logger.LogWarning("The headline of {Provider} article {Article} took too long and was not checked for good news.", item.Article.Provider, item.Article.Id);
            return [];
        }
    }

    // The first headline of each event stands for it, because from then on it was known.
    private static IEnumerable<GoodNewsStory> ToStories(IEnumerable<StoredGoodNews> same)
    {
        DateOnly? before = null;
        foreach (var news in same)
        {
            var day = DayOf(news.PublishedAtUtc);
            var isNew = before is not { } last || day.DayNumber - last.DayNumber > (news.Kind.IsSerious() ? SameEventDays : 0);
            before = day;
            if (isNew) yield return new(news.Symbol, news.Kind, news.Kind.IsSerious(), news.Headline, news.Publisher, news.PublishedAtUtc, news.ReceivedAtUtc, BadNewsFlagger.AddWeekdays(day, news.Kind.TradingDays()), news.Link);
        }
    }

    private static DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, NewYork).DateTime);
}
