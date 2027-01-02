using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.NewsService;

namespace TradingFlow.Tests;

/// <summary>The rules for good news and for the text of articles, and that their findings stay apart from what other programs read.</summary>
public sealed class GoodNewsTests : IDisposable
{
    private const string Companies = """
        {"0":{"cik_str":1,"ticker":"CASY","title":"Caseys General Stores Inc"},"1":{"cik_str":2,"ticker":"SMMT","title":"Summit Therapeutics Inc."},
         "2":{"cik_str":3,"ticker":"NVDA","title":"NVIDIA CORP"},"3":{"cik_str":4,"ticker":"YETI","title":"YETI Holdings, Inc."},
         "4":{"cik_str":5,"ticker":"GOOGL","title":"Alphabet Inc."},"5":{"cik_str":5,"ticker":"GOOG","title":"Alphabet Inc."}}
        """;
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
    private readonly string dataRoot = Directory.CreateTempSubdirectory("good-news-tests-").FullName;
    private readonly ArticleStore store;
    private readonly SecCompanies companies;
    private readonly GoodNewsFinder finder;
    private readonly NewsCollector collector;

    public GoodNewsTests()
    {
        NewsServiceSettings settings = new(dataRoot, 0, $"good-news-tests-{Guid.NewGuid():N}");
        var clock = new FixedClock();
        store = new(settings.DatabasePath);
        store.Create();
        companies = new(new HttpClient(new Answer()), () => "Test contact", clock);
        collector = new([], store, settings, clock, NullLogger<NewsCollector>.Instance);
        finder = new(store, collector, companies, clock, NullLogger<GoodNewsFinder>.Instance);
    }

    public void Dispose()
    {
        finder.Dispose();
        collector.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(dataRoot, true);
    }

    [Theory]
    [InlineData("Casey's agrees to be acquired by Nvidia for $20 billion", "CASY", "CASY TakeoverOffer")]
    [InlineData("Nvidia to acquire Yeti Holdings for $4 billion in cash", "NVDA,YETI", "YETI TakeoverOffer")]
    // The provider names only the buyer, but the full name of the bought company is known.
    [InlineData("Nvidia to acquire Yeti Holdings for $4 billion in cash", "NVDA", "YETI TakeoverOffer")]
    [InlineData("Yeti Holdings will be acquired by Nvidia", "YETI", "YETI TakeoverOffer")]
    [InlineData("Yeti receives unsolicited takeover offer", "YETI", "YETI TakeoverOffer")]
    [InlineData("Casey's raises FY27 EPS guidance", "CASY", "CASY GuidanceRaise")]
    [InlineData("FDA approves Summit Therapeutics' lung cancer drug", "SMMT", "SMMT DrugApproval")]
    [InlineData("Summit Therapeutics says Phase 3 trial met its primary endpoint", "SMMT", "SMMT TrialSuccess")]
    [InlineData("Nvidia Q3 EPS $1.30 beats $1.25 estimate", "NVDA", "NVDA EarningsBeat")]
    [InlineData("Morgan Stanley upgrades Yeti Holdings to Overweight", "YETI", "YETI Upgrade")]
    [InlineData("Nvidia wins $500 million contract from the army", "NVDA", "NVDA ContractWon")]
    [InlineData("Alphabet authorizes $70 billion share buyback", "GOOGL", "GOOGL ShareBuyback")]
    public async Task ClearGoodNews_IsFoundForItsCompany(string headline, string stocks, string expected) => Assert.Equal([expected], await FindAsync(headline, stocks));

    [Theory]
    [InlineData("FDA grants priority review to Summit Therapeutics' drug", "SMMT")]
    [InlineData("FDA rejects Summit Therapeutics' drug", "SMMT")]
    [InlineData("Summit Therapeutics Phase 3 trial fails to meet primary endpoint", "SMMT")]
    [InlineData("Summit Therapeutics starts Phase 3 trial", "SMMT")]
    [InlineData("Alphabet reports transactions under its share buyback program", "GOOGL")]
    [InlineData("Casey's raises dividend", "CASY")]
    [InlineData("Casey's beats Q3 EPS estimates, cuts guidance", "CASY")]
    [InlineData("Could Yeti Holdings be acquired by Nvidia?", "YETI")]
    [InlineData("Nvidia raises $2 billion", "NVDA")]
    [InlineData("3 reasons to buy Nvidia for $180", "NVDA")]
    [InlineData("Nvidia gets China approval for chip sales", "NVDA")]
    // The one who pays did not win the contract.
    [InlineData("Alphabet signs $10 billion cloud contract with Nvidia", "GOOGL,NVDA")]
    public async Task OtherNews_IsNotGoodNews(string headline, string stocks) => Assert.Empty(await FindAsync(headline, stocks));

    [Fact]
    public async Task AnArticlesText_IsReadSentenceBySentence_AndTheCompanyMayCallItselfWe()
    {
        var names = await companies.ReadNamesAsync(default);
        const string Text = "Yeti Holdings, Inc. Reports results for the third quarter today. We lowered our full-year outlook because demand was weak. Net sales were flat compared with last year. We could raise our guidance later in the year.";
        var finding = Assert.Single(ArticleTextRules.Find(Text, ["YETI"], names));
        Assert.Equal(("YETI", "GuidanceCut", "We lowered our full-year outlook because demand was weak."), (finding.Symbol, finding.Kind, finding.Sentence));
        // With two companies "we" may be either.
        Assert.Empty(ArticleTextRules.Find(Text, ["YETI", "NVDA"], names));
        Assert.Equal(4, ArticleTextRules.Sentences(Text).Count());
        Assert.Equal("Yeti Holdings, Inc. Reports results for the third quarter today.", ArticleTextRules.Sentences(Text).First());
    }

    [Fact]
    public async Task Findings_AreStoredOnce_ShownOnlyWhenChecked_AndNeverReachTheFlags()
    {
        Save("1", "Alphabet raises its annual outlook", Start.AddHours(-30));
        Save("2", "Alphabet lifts its annual guidance", Start.AddHours(-2));
        Assert.Equal(2, await finder.ReadNextAsync(default));
        Assert.Equal(0, await finder.ReadNextAsync(default));

        // No kind was checked yet, so nothing is given out and every kind is named.
        var hidden = finder.Read(["GOOG"]);
        Assert.Empty(hidden.Stories);
        Assert.Equal(Enum.GetValues<GoodNewsKind>().Length, hidden.NotShown.Count);

        // Once it is checked, both headlines are one event, found for each share class.
        var story = Assert.Single(finder.Read(["GOOG"], new HashSet<GoodNewsKind> { GoodNewsKind.GuidanceRaise }).Stories);
        Assert.Equal(("GOOG", true, "Alphabet raises its annual outlook"), (story.Symbol, story.IsSerious, story.Headline));

        // Who asks for every kind gets old news too, and is told which kinds were not checked.
        Save("3", "Nvidia wins $500 million contract from the army", Start.AddDays(-60), "NVDA", "https://example.com/3");
        await finder.ReadNextAsync(default);
        Assert.Empty(finder.Read(["NVDA"], new HashSet<GoodNewsKind> { GoodNewsKind.ContractWon }).Stories);
        var every = finder.ReadEveryKind(["NVDA"]);
        Assert.Equal((GoodNewsKind.ContractWon, "https://example.com/3"), (Assert.Single(every.Stories).Kind, every.Stories[0].Link));
        Assert.Equal(hidden.NotShown, every.NotShown);
        Assert.Empty(store.CountFlags());
    }

    // Finds the good news of one headline as "STOCK Kind".
    private async Task<IEnumerable<string>> FindAsync(string headline, string stocks) =>
        GoodNewsRules.Find(headline, stocks.Split(','), await companies.ReadNamesAsync(default)).Select(finding => $"{finding.Symbol} {finding.Kind}");

    private void Save(string id, string headline, DateTimeOffset published, string stock = "GOOGL", string? link = null) =>
        store.Save("alpaca", new([new(new NewsArticle("alpaca", id, headline, published, [stock], Url: link), Start)], null, null), false, "");

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start;
    }

    private sealed class Answer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Companies) });
    }
}
