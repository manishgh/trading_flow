using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Alpaca;
using TradingFlow.Data.News;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.Engine.Abstractions;
using TradingFlow.NewsService;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Tests;

/// <summary>From a stored article to the site's news table: scores, stock lists, the pipe between both programs and the receiver.</summary>
public sealed class NewsServiceConnectionTests : IDisposable
{
    private readonly string dataRoot = Directory.CreateTempSubdirectory("news-connection-tests-").FullName;
    private readonly DateTimeOffset now = new(DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
    private readonly NewsServiceSettings settings;
    private readonly ArticleStore store;
    private readonly NewsCollector collector;
    private readonly Scorer finbert = new();

    public NewsServiceConnectionTests()
    {
        settings = new(dataRoot, 0, $"news-tests-{Guid.NewGuid():N}", ReplacesSite: true);
        store = new(settings.DatabasePath);
        store.Create();
        collector = new([new Source()], store, settings, TimeProvider.System, NullLogger<NewsCollector>.Instance);
    }

    public void Dispose()
    {
        collector.Dispose();
        Directory.Delete(dataRoot, true);
    }

    [Fact]
    public async Task ScoredNews_ReachesTheSitesTable_ForEveryNamedStock_AndCorrectionsReplaceIt()
    {
        await using var site = new CandidateWorkflowTestDatabase();
        await site.InitializeAsync();
        var repository = new SqliteNewsFeedRepository(site);
        var earnings = new Mock<IEarningsRepository>();
        var feed = Feed(repository);
        using var scoring = ScorerOf();
        await using var service = await StartServiceAsync(scoring);
        using var receiver = new NewsReceiver(settings.Pipe, repository, new(earnings.Object, NullLogger<HeadlineEarnings>.Instance), feed, NullLogger<NewsReceiver>.Instance);

        Save(Article("1", "Airbnb Q2 EPS $1.37 Beats $1.25 Estimate, Sales $3.608B Beat $3.576B Estimate", "ABNB", "BKNG") with { Content = "Text", Summary = "Short" });
        await scoring.ScoreNextAsync(default);
        await receiver.StartAsync(default);
        var rows = await WaitForAsync(repository, items => items.Count == 2);
        Assert.Equal([("test:1", "ABNB", -0.7m, "finbert", "Short"), ("test:1|bkng", "BKNG", -0.7m, "finbert", "Short")],
            rows.OrderBy(row => row.Id).Select(row => (row.Id, row.Ticker, row.SentimentScore, row.SentimentAnalyzer, row.Summary)));
        await WaitForAsync(repository, _ => feed.GetRefreshStatus() is { Running: true, State: "success" });

        // Only Alpaca headlines carry earnings results.
        earnings.VerifyNoOtherCalls();
        Save(Article("2", "Airbnb Q2 EPS $1.37 Beats $1.25 Estimate, Sales $3.608B Beat $3.576B Estimate", "ABNB") with { Provider = "alpaca", Content = "Text" });
        Save(Article("1", "Corrected headline", "ABNB", "BKNG") with { Content = "Text" });
        await scoring.ScoreNextAsync(default);
        rows = await WaitForAsync(repository, items => items.Count(item => item.Headline == "Corrected headline") == 2 && items.Count == 3);

        // When the service stops, its open connection ends at once and the site says that nothing new arrives.
        await service.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        await WaitForAsync(repository, _ => feed.GetRefreshStatus() is { Running: false, State: "failed" });
        await receiver.StopAsync(default);
        earnings.Verify(repo => repo.TryApplyNewsResultAsync("ABNB", now.AddMinutes(-5), It.IsAny<EarningsNewsResult>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AServiceThatHasNotTakenOver_GivesTheSiteNoNews_AndTheSiteSaysSo()
    {
        await using var site = new CandidateWorkflowTestDatabase();
        await site.InitializeAsync();
        var repository = new SqliteNewsFeedRepository(site);
        var feed = Feed(repository);
        using var scoring = ScorerOf();
        Save(Article("1", "Headline", "ABNB") with { Content = "Text" });
        await scoring.ScoreNextAsync(default);
        await using var service = await StartServiceAsync(scoring, replacesSite: false);
        using var receiver = new NewsReceiver(settings.Pipe, repository, new(Mock.Of<IEarningsRepository>(), NullLogger<HeadlineEarnings>.Instance), feed, NullLogger<NewsReceiver>.Instance);
        await receiver.StartAsync(default);
        Assert.Empty(await WaitForAsync(repository, _ => feed.GetRefreshStatus() is { Running: false, State: "failed" }));
        await receiver.StopAsync(default);
    }

    [Fact]
    public async Task AnEarningsResult_IsAppliedAgainAfterAFailure()
    {
        await using var site = new CandidateWorkflowTestDatabase();
        await site.InitializeAsync();
        var repository = new SqliteNewsFeedRepository(site);
        var earnings = new Mock<IEarningsRepository>();
        earnings.SetupSequence(repo => repo.TryApplyNewsResultAsync("ABNB", It.IsAny<DateTimeOffset>(), It.IsAny<EarningsNewsResult>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("The database is locked.")).ReturnsAsync(true);
        using var scoring = ScorerOf();
        await using var service = await StartServiceAsync(scoring);
        using var receiver = new NewsReceiver(settings.Pipe, repository, new(earnings.Object, NullLogger<HeadlineEarnings>.Instance), Feed(repository), NullLogger<NewsReceiver>.Instance);
        Save(Article("2", "Airbnb Q2 EPS $1.37 Beats $1.25 Estimate, Sales $3.608B Beat $3.576B Estimate", "ABNB") with { Provider = "alpaca", Content = "Text" });
        await scoring.ScoreNextAsync(default);
        await receiver.StartAsync(default);
        await WaitForAsync(repository, items => items.Count == 1);
        await receiver.StopAsync(default);
        earnings.Verify(repo => repo.TryApplyNewsResultAsync("ABNB", now.AddMinutes(-5), It.IsAny<EarningsNewsResult>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ARestartedSite_GetsTheNewsOfFiveDays_AndLeavesUnchangedRowsAlone()
    {
        await using var site = new CandidateWorkflowTestDatabase();
        await site.InitializeAsync();
        var repository = new SqliteNewsFeedRepository(site);
        // What the site collected itself: the same Finviz link under its own ID, received earlier.
        await repository.InsertNewAsync([new("NVDA", now.AddMinutes(-5), CatalystType.NewsReport, "Deal", 0m, "finviz", "own-id", Url: "https://x/deal", ReceivedAt: now.AddMinutes(-4))], default);
        Save(new("finviz", "https://x/deal", "Deal", now.AddMinutes(-5), ["NVDA"], Url: "https://x/deal"));
        Save(Article("old", "Six days old", "NVDA") with { CreatedAt = now.AddDays(-6) });
        using var scoring = ScorerOf();
        Assert.Equal(1, await scoring.ScoreNextAsync(default));

        var sent = store.ReadScored(store.StartAfter(null, now - ArticleScorer.Period), now - ArticleScorer.Period, 200);
        Assert.Single(await repository.SaveReceivedAsync(sent, default));
        Assert.Empty(await repository.SaveReceivedAsync(sent, default));
        var row = Assert.Single(await repository.GetRecentAsync(now.AddDays(-9), 200, null, default));
        Assert.Equal((now.AddMinutes(-4), "finbert"), (row.IngestedAt, row.SentimentAnalyzer));

        // A corrected headline keeps its own received time, because its text was not known earlier.
        Assert.Single(await repository.SaveReceivedAsync([sent[0] with { Headline = "Other deal" }], default));
        Assert.Equal(now, Assert.Single(await repository.GetRecentAsync(now.AddDays(-9), 200, null, default)).IngestedAt);

        // A number from a store that was made anew starts over; a known one continues.
        var last = sent[^1].Sequence;
        Assert.Equal(last, store.StartAfter(last, now - ArticleScorer.Period));
        Assert.True(store.StartAfter(last + 100, now - ArticleScorer.Period) < last);
    }

    [Fact]
    public async Task ACorrectedStockList_NeverShowsAnArticleTwiceForAStock()
    {
        await using var site = new CandidateWorkflowTestDatabase();
        await site.InitializeAsync();
        var repository = new SqliteNewsFeedRepository(site);
        var article = new ScoredArticle(1, "alpaca", "9", 1, "First", null, null, null, ["A", "B"], now.AddMinutes(-5), now, 0m, "finbert");
        await repository.SaveReceivedAsync([article], default);
        await repository.SaveReceivedAsync([article with { Version = 2, Headline = "Second", Symbols = ["B", "C"] }], default);
        Assert.Equal([("A", "First"), ("B", "Second"), ("C", "Second")],
            (await repository.GetRecentAsync(now.AddDays(-1), 200, null, default)).OrderBy(row => row.Ticker).Select(row => (row.Ticker, row.Headline)));
    }

    [Theory]
    [InlineData(false, nameof(NewsFeedService), nameof(AlpacaNewsStreamService))]
    [InlineData(true, nameof(NewsReceiver))]
    public async Task TheSite_EitherCollectsNewsItselfOrReceivesIt_NeverBoth(bool receives, params string[] expected)
    {
        await using var site = new CandidateWorkflowTestDatabase();
        var services = new ServiceCollection().AddLogging().AddSingleton(new SqliteNewsFeedRepository(site)).AddSingleton(Mock.Of<IEarningsRepository>())
            .AddSingleton<HeadlineEarnings>().AddSingleton(new NewsSentimentAnalyzer(finbert)).AddSingleton<INewsFeedRepository>(new SqliteNewsFeedRepository(site))
            .AddSingleton(new AlpacaCredentialProvider(new ConfigurationBuilder().Build(), _ => "test")).AddSingleton(Feed(new SqliteNewsFeedRepository(site)));
        services.AddTradingFlowRuntimeHostedServices(new(Enabled: false, EnableEarningsMonitor: false, EnableMarketFeeds: true, ReceiveNewsFromService: receives));
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(expected, provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Select(service => service.GetType().Name));
    }

    [Fact]
    public async Task ListedStocksAreScoredFirst_AndAWordListScoreIsReplacedOnceFinbertAnswers()
    {
        store.SaveList("tradingflow", "held", ["BDX"]);
        Save(Article("1", "Held", "BDX") with { Content = "Text" });
        Save(Article("2", "Newer", "ZZZZ") with { Content = "Text" });
        Assert.Equal(["Held", "Newer"], store.ListUnscored(now.AddDays(-1), null, 10).Select(item => item.Article.Headline));

        finbert.Name = NewsSentimentAnalyzer.FallbackName;
        using var scoring = ScorerOf();
        Assert.Equal(2, await scoring.ScoreNextAsync(default));
        finbert.Name = "finbert";
        Assert.Equal(0, await scoring.ScoreNextAsync(default));
        Assert.Equal(0, await scoring.ScoreNextAsync(default));
        Assert.Equal(["finbert", "finbert"], store.ReadScored(0, now.AddDays(-1), 10).Select(item => item.Scorer));
        Assert.Empty(store.ListUnscored(now.AddDays(-1), NewsSentimentAnalyzer.FallbackName, 10));
    }

    [Fact]
    public async Task ANewListedStock_GetsItsOlderNewsOnce_AndTheHourlyCheckFindsWhatWasMissed()
    {
        var clock = new Clock { Now = now };
        var asked = new List<string>();
        var credentials = new AlpacaCredentialProvider(new ConfigurationBuilder().Build(), _ => "test");
        using var http = new HttpClient(new Handler(url =>
        {
            asked.Add(url);
            if (url.Contains("BAD")) return new(HttpStatusCode.BadRequest);
            return new(HttpStatusCode.OK) { Content = new StringContent($$"""
                {"news":[{"id":{{asked.Count}},"headline":"News","created_at":"{{now.AddDays(-30):yyyy-MM-ddTHH:mm:ssZ}}","symbols":["BDX"]}],"next_page_token":null}
                """) };
        }));
        using var listed = new ListedStockNews(new(http, credentials, clock), store, collector, clock, NullLogger<ListedStockNews>.Instance);
        store.SaveList("tradingflow", "held", ["BDX", "BAD"]);
        await listed.UpdateAsync(default);
        Assert.Equal(["BAD", "BDX", "BDX"], asked.Select(url => url.Split("symbols=")[1]));
        Assert.Equal(new ListedStockState(2, 0, 1, now, 1), listed.Read());

        // Within the hour nothing is asked again, also not for a stock that left and came back.
        store.SaveList("tradingflow", "held", null);
        store.SaveList("tradingflow", "saved:1", ["BDX"]);
        clock.Now = now.AddMinutes(30);
        await listed.UpdateAsync(default);
        Assert.Equal(3, asked.Count);
        clock.Now = now.AddMinutes(61);
        await listed.UpdateAsync(default);
        Assert.Equal(4, asked.Count);
        Assert.Equal(2, listed.Read().MissedArticles);

        // Alpaca refuses the first group of 50 because of one renamed stock; the second group is still checked.
        var many = Enumerable.Range(0, 49).Select(number => $"A{number:00}").Append("BAD").Append("ZZZ").ToArray();
        foreach (var symbol in many) store.SaveHistoryRead(symbol, now, null);
        store.SaveList("tradingflow", "saved:1", many);
        clock.Now = now.AddMinutes(125);
        await listed.UpdateAsync(default);
        Assert.Equal(6, asked.Count);
        Assert.EndsWith("symbols=ZZZ", asked[5]);
        Assert.Equal(3, listed.Read().MissedArticles);
    }

    [Fact]
    public async Task ListsArriveOverThePipe_AndOtherProgramsAreRefused()
    {
        using var scoring = ScorerOf();
        await using var service = await StartServiceAsync(scoring);
        using var site = new StockListClient(settings.Pipe);
        await site.SaveListAsync("held", ["BRK-B", "BDX"], default);
        await site.SaveListAsync("wishlist:1", [], default);
        Assert.Equal(["BDX", "BRK.B"], (await site.ReadListsAsync(default))["held"]);
        await site.RemoveListAsync("held", default);
        Assert.Equal(["wishlist:1"], (await site.ReadListsAsync(default)).Keys);

        using var other = LocalServicePipe.Connect(settings.Pipe);
        other.DefaultRequestHeaders.Remove("X-Reader");
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/v1/registrations")).StatusCode);
        other.DefaultRequestHeaders.Add("X-Reader", "market-predictor");
        using var stream = await other.GetAsync("/v1/tradingflow/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
    }

    [Theory]
    [InlineData("""{"T":"n","id":7,"headline":"Live","created_at":"2026-12-22T16:40:00Z","symbols":["BDX"]}""", "7")]
    [InlineData("""{"T":"success","msg":"connected"}""", null)]
    public void OnlyArticlesOfTheLiveConnectionAreRead(string message, string? id)
    {
        using var document = System.Text.Json.JsonDocument.Parse(message);
        Assert.Equal(id, AlpacaMarketNewsReader.ReadLiveArticle(document.RootElement)?.Id);
    }

    // Runs the service's own requests on a pipe of its own, with a source that never delivers anything.
    private async Task<WebApplication> StartServiceAsync(ArticleScorer scoring, bool replacesSite = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(settings.Pipe));
        builder.Services.AddSingleton(store).AddSingleton(collector).AddSingleton(scoring).AddSingleton(settings with { ReplacesSite = replacesSite }).AddSingleton(TimeProvider.System).AddSingleton<NewsPipe>();
        var app = builder.Build();
        NewsPipe.Map(app);
        await collector.StartAsync(default);
        await app.StartAsync();
        while (!collector.StoreReady || collector.Statuses[0].State == "starting") await Task.Delay(20);
        return app;
    }

    private ArticleScorer ScorerOf() => new(store, collector, new NewsSentimentAnalyzer(finbert), new(NullLogger<ArticleTextFetcher>.Instance), settings, new SecCompanies(new HttpClient(), () => null, TimeProvider.System), TimeProvider.System, NullLogger<ArticleScorer>.Instance);

    // The site's feed with only the parts that show the service's state.
    private static NewsFeedService Feed(SqliteNewsFeedRepository repository) => new(null!, null!, null!, repository, null!, null!, null!, null!, null!, TimeProvider.System,
        new NewsSentimentAnalyzer(new Scorer()), NullLogger<NewsFeedService>.Instance);

    private void Save(NewsArticle article) => store.Save("test", new([new(article, now)], null, null), false, "");

    private NewsArticle Article(string id, string headline, params string[] symbols) => new("test", id, headline, now.AddMinutes(-5), symbols);

    // Reads the site's table until it looks as expected, for at most ten seconds.
    private async Task<IReadOnlyList<PersistedNewsItem>> WaitForAsync(SqliteNewsFeedRepository repository, Func<IReadOnlyList<PersistedNewsItem>, bool> isExpected)
    {
        for (var attempt = 0; ; attempt++)
        {
            var rows = await repository.GetRecentAsync(now.AddDays(-9), 200, null, default);
            if (isExpected(rows)) return rows;
            Assert.True(attempt < 200, "The news did not arrive: " + String.Join("; ", rows.Select(row => row.Headline)));
            await Task.Delay(50);
        }
    }

    private sealed class Scorer : ISentimentAnalyzer
    {
        public string Name { get; set; } = "finbert";

        public string AnalyzerName => Name;

        public Task<SentimentResult> AnalyzeAsync(NewsArticle article, CancellationToken cancellationToken) => Task.FromResult(new SentimentResult(-0.7m, "negative", Name));
    }

    private sealed class Source : INewsSource
    {
        public string Name => "alpaca";

        public TimeSpan Interval => TimeSpan.FromMinutes(1);

        public string? MissingSetting => null;

        public Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken) =>
            Task.FromResult(new SourceRead([], DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request.RequestUri!.AbsoluteUri));
    }
}
