using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>
/// Reads every stored headline with the bad-news rules, a new one within seconds, and answers which bad news still counts for a stock. After a
/// change of the rules all stored news is read again. It only reports: no order code reads its flags.
/// </summary>
public sealed class BadNewsFlagger(ArticleStore store, NewsCollector collector, SecCompanies companies, TimeProvider clock, ILogger<BadNewsFlagger> logger) : BackgroundService
{
    private const int MostAtATime = 500;
    private const int MostTriedAgain = 20;
    // The longest counting time, 60 trading days, with weekends and holidays.
    private static readonly TimeSpan LongestCount = TimeSpan.FromDays(95);
    private static readonly TimeSpan IdlePause = TimeSpan.FromSeconds(2);
    // A flag made later than this after the article's arrival came too late to act on it.
    private static readonly TimeSpan LiveWithin = TimeSpan.FromMinutes(5);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    // The company news both rules and accuracy check were made for. Other sources write about whole markets.
    private static readonly string[] Providers = ["alpaca", "finviz"];
    // Weekly remarks about one event must not swallow the next event.
    private const int LongestStory = 14;
    private const string SecProvider = "sec_edgar";
    // The official notice that earlier financial statements can no longer be relied on.
    private const string UnreliableStatements = "Item 4.02";
    // The rules took too long for these; an hour later the computer may be less busy.
    private static readonly TimeSpan TryAgainAfter = TimeSpan.FromHours(1);
    private DateTimeOffset nextTryAgain;
    private long? checkedUntil;
    private string? problem = "The stored news has not been checked for bad news yet.";

    /// <summary>Why new headlines are not checked at the moment, or null.</summary>
    public string? Problem => problem;

    /// <summary>Checks new articles until the service stops; a failure is reported and tried again.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var isIdle = true;
            try
            {
                if (collector.StoreReady) isIdle = await CheckNextAsync(stoppingToken) < MostAtATime;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                var reason = $"New headlines are not checked for bad news: {(companies.HasContact ? NewsSourceRules.DescribeFailure(error) : "SEC_USER_AGENT is missing, so company names cannot be read.")}";
                if (reason != problem) logger.LogWarning("{Problem} Error={ErrorType}", reason, error.GetType().Name);
                problem = reason;
            }

            if (isIdle) await Task.Delay(IdlePause, clock, stoppingToken);
        }
    }

    /// <summary>Checks the next articles and returns how many there were.</summary>
    internal async Task<int> CheckNextAsync(CancellationToken cancellationToken)
    {
        await CheckUnfinishedAsync(cancellationToken);
        var newest = store.NewestSequence;
        if (newest == checkedUntil) return 0;
        var names = await companies.ReadNamesAsync(cancellationToken);
        var articles = store.ListUnchecked(BadNewsRules.Version, MostAtATime);
        if (articles.Count > 0)
        {
            var results = articles.Where(item => IsRead(item.Article)).Select(item => new CheckedArticle(item.Sequence, Check(item.Article, names))).ToArray();
            store.SaveChecks(BadNewsRules.Version, articles[^1].Sequence, results, clock.GetUtcNow());
            foreach (var result in results)
                foreach (var finding in result.Findings ?? []) logger.LogInformation("Bad news {Kind} for {Symbol} in article {Article}.", finding.Kind, finding.Symbol, result.Sequence);
        }

        if (articles.Count == MostAtATime) return articles.Count;
        checkedUntil = newest;
        problem = null;
        return articles.Count;
    }

    // Reads the headlines again for which the rules took too long. Those that take too long once more stay unknown until the next hour.
    private async Task CheckUnfinishedAsync(CancellationToken cancellationToken)
    {
        if (clock.GetUtcNow() is var now && now < nextTryAgain) return;
        nextTryAgain = now + TryAgainAfter;
        if (store.ListUnfinished(BadNewsRules.Version, MostTriedAgain) is not { Count: > 0 } waiting) return;
        var names = await companies.ReadNamesAsync(cancellationToken);
        store.SaveChecks(BadNewsRules.Version, null, waiting.Select(item => new CheckedArticle(item.Sequence, Check(item.Article, names))).Where(result => result.Findings is not null).ToArray(), clock.GetUtcNow());
    }

    /// <summary>The bad news of these stocks that still counts today, newest first, without the kinds that were not checked on enough examples.</summary>
    public BadNewsAnswer Read(IReadOnlyCollection<string> symbols)
    {
        var now = clock.GetUtcNow();
        var today = NewYorkDay(now);
        // All share classes of a company have its flag.
        var asked = symbols.ToLookup(companies.MainTickerOf, StringComparer.Ordinal);
        var stories = ToStories(store.ReadFlags(BadNewsRules.Version, companies.ShareClassesOf(asked.Select(company => company.Key).ToHashSet()), now - LongestCount))
            .Where(story => story.CountsUntil >= today)
            .SelectMany(story => asked[story.Symbol].Select(symbol => story with { Symbol = symbol }))
            .OrderByDescending(story => story.PublishedAtUtc).ToArray();
        return new(stories, Enum.GetValues<BadNewsKind>().Where(kind => !BadNewsRules.Checked.Contains(kind)).ToArray(), problem ?? collector.ProblemOf(Providers), MissingNews(now));
    }

    /// <summary>Every story published since a moment, also those that no longer count, under the main stock of each company.</summary>
    public BadNewsHistory ReadHistory(DateTimeOffset since) =>
        // Reading starts much earlier, so that a story that began before is not taken for a new one, also when it was written about without a break for weeks.
        new(BadNewsRules.Version, ToStories(store.ReadFlags(BadNewsRules.Version, null, since.AddDays(-4 * LongestStory))).Where(story => story.PublishedAtUtc >= since).ToArray());

    // Joins the flags of the kinds that were checked on enough examples to stories of one company each.
    private IEnumerable<BadNewsStory> ToStories(IReadOnlyList<StoredFlag> flags) =>
        flags.Select(flag => flag with { Symbol = companies.MainTickerOf(flag.Symbol) }).Where(flag => BadNewsRules.Checked.Contains(flag.Kind))
            .GroupBy(flag => (flag.Symbol, flag.Kind)).SelectMany(same => SplitStories([.. same])).Select(story => ToStory(story[0], story.Count));

    // The first period without news inside the longest counting time of the shown kinds. A refilled period is not one.
    private string? MissingNews(DateTimeOffset now)
    {
        var since = now - TimeSpan.FromDays(BadNewsRules.Checked.Max(kind => kind.TradingDays()) * 7 / 5);
        var missing = Providers.SelectMany(provider => store.FindHoles(provider, since)).ToArray();
        return missing.Length == 0 ? null : String.Join(" ", missing.Select(hole =>
            String.Create(System.Globalization.CultureInfo.InvariantCulture, $"The {hole.Source} news from {hole.FromUtc:d MMM HH:mm} to {hole.UntilUtc:d MMM HH:mm} UTC was not read.")));
    }

    // Headlines are read by the rules; of the SEC's filings only the official notice counts, because its form names it.
    private IReadOnlyList<BadNewsFinding>? Check(NewsArticle article, CompanyNames names) => article.Provider switch
    {
        SecProvider when article.Summary?.Contains(UnreliableStatements, StringComparison.Ordinal) == true =>
            companies.MainTickersOf(article).Select(symbol => new BadNewsFinding(symbol, BadNewsKind.AccountingTrouble, UnreliableStatements)).ToArray(),
        SecProvider => [],
        _ => CheckHeadline(article, names)
    };

    // The rules were made for company news and for the SEC's filings; about other sources they say nothing.
    private static bool IsRead(NewsArticle article) => article.Provider == SecProvider || Providers.Contains(article.Provider);

    // A headline that takes the rules too long gets no answer, so that it cannot stop the check of all later ones and is not taken for good news either.
    private IReadOnlyList<BadNewsFinding>? CheckHeadline(NewsArticle article, CompanyNames names)
    {
        try
        {
            return BadNewsRules.Find(article.Headline, companies.MainTickersOf(article), names);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            logger.LogWarning("The headline of {Provider} article {Article} took too long and was not checked for bad news.", article.Provider, article.Id);
            return null;
        }
    }

    // Flags of one stock and kind, first known first, as stories: one for each New York day. Serious news is written about for days, and a share
    // sale is announced one day and priced the next, so a headline within a week of the story's others belongs to it; otherwise each would start a new, later "price since the news".
    private static List<List<StoredFlag>> SplitStories(StoredFlag[] flags)
    {
        List<List<StoredFlag>> stories = [];
        foreach (var flag in flags)
        {
            if (stories.Find(story => DaysBetween(story[0], flag) <= LongestStory && story.Exists(other => IsSameEvent(other, flag))) is { } story) story.Add(flag);
            else stories.Add([flag]);
        }

        return stories;
    }

    // Whether two flags of the same stock and kind can be about one event. A provider may date an article earlier than one that came before it.
    private static bool IsSameEvent(StoredFlag one, StoredFlag other) => DaysBetween(one, other) <= (one.Kind.IsSerious() ? 7 : 0);

    // The calendar days in New York between two headlines, whichever came first.
    private static int DaysBetween(StoredFlag one, StoredFlag other) => Math.Abs(NewYorkDay(one.PublishedAtUtc).DayNumber - NewYorkDay(other.PublishedAtUtc).DayNumber);

    // The first headline stands for the story, because from then on it was known.
    private static BadNewsStory ToStory(StoredFlag first, int headlines) => new(first.Symbol, first.Kind, first.Kind.IsSerious(), first.Headline, first.Publisher,
        first.PublishedAtUtc, first.ReceivedAtUtc, first.FlaggedAtUtc, first.ArrivedLive && first.FlaggedAtUtc - first.ReceivedAtUtc <= LiveWithin, headlines,
        AddWeekdays(NewYorkDay(first.PublishedAtUtc), first.Kind.TradingDays()), first.Article);

    /// <summary>The day some weekdays later. They stand for trading days, so a flag can end a day or two early after a holiday.</summary>
    internal static DateOnly AddWeekdays(DateOnly day, int count)
    {
        while (count > 0)
        {
            day = day.AddDays(1);
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) count--;
        }

        return day;
    }

    // The New York calendar day of a moment.
    private static DateOnly NewYorkDay(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, NewYork).DateTime);
}
