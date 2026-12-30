using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Market;
using TradingFlow.NewsService;

namespace TradingFlow.Tests;

/// <summary>The always-running news service: what it keeps, what it reports as missing, and how each provider is read.</summary>
public sealed class NewsServiceTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 22, 17, 0, 0, TimeSpan.Zero);
    private readonly string dataRoot = Directory.CreateTempSubdirectory("news-service-tests-").FullName;
    private readonly ManualClock clock = new(Noon);
    private readonly NewsServiceSettings settings;
    private readonly ArticleStore store;

    public NewsServiceTests()
    {
        settings = new(dataRoot, 0);
        store = new(settings.DatabasePath);
        store.Create();
    }

    public void Dispose() => Directory.Delete(dataRoot, true);

    [Fact]
    public void ChangedArticle_BecomesNewVersion_AndKeepsTheEarlierTextAndReceivedTime()
    {
        Assert.Equal(1, Save(Article("a1", "First wording"), Noon));
        Assert.Equal(0, Save(Article("a1", "First wording"), Noon.AddMinutes(1)));
        Assert.Equal(1, Save(Article("a1", "Corrected wording"), Noon.AddMinutes(2)));

        Assert.Equal(
            ["1|1|First wording|2026-12-22T17:00:00.000000Z|live", "2|2|Corrected wording|2026-12-22T17:02:00.000000Z|live"],
            Rows("SELECT sequence || '|' || version || '|' || headline || '|' || received_at_utc || '|' || arrival FROM article_versions ORDER BY sequence"));
    }

    [Fact]
    public void StocksListedInParts_AreAddedTogether()
    {
        int SavePart(string symbol) => store.Save("test", new([Received(Article("a1", "Deal", symbol), Noon)], null, null, ListsStocksInParts: true), false, "");

        Assert.Equal([1, 1, 0], new[] { SavePart("NVDA"), SavePart("MRVL"), SavePart("NVDA") });
        Assert.Equal(["""["NVDA"]""", """["NVDA","MRVL"]"""], Rows("SELECT symbols FROM article_versions ORDER BY sequence"));
    }

    [Fact]
    public void ACorrectedStockList_ReplacesTheEarlierOne()
    {
        Save(Article("a1", "Deal", "NVDA", "WRONG"), Noon);
        Assert.Equal(0, Save(Article("a1", "Deal", "WRONG", "NVDA"), Noon));
        Assert.Equal(1, Save(Article("a1", "Deal", "NVDA"), Noon.AddMinutes(1)));

        Assert.Equal(["""["NVDA","WRONG"]""", """["NVDA"]"""], Rows("SELECT symbols FROM article_versions ORDER BY sequence"));
    }

    [Fact]
    public void AClockThatRanAhead_IsCorrectedByTheNextRead()
    {
        Save(Article("a1", "Ahead"), Noon, from: Noon.AddHours(-1), until: Noon.AddHours(2));
        Assert.Equal(Noon.AddMinutes(-30), NewsSourceRules.ReadFrom(store.CoveredUntil("test"), Noon));
        Save(Article("a2", "Right"), Noon, from: Noon.AddMinutes(-30), until: Noon);
        Assert.Equal(Noon, store.CoveredUntil("test"));
    }

    [Fact]
    public async Task Health_ShowsAHoleThatIsStillOpen_AndOneThatBeganBeforeTheLastSevenDays()
    {
        var source = new FakeSource(() => throw new HttpRequestException());
        var collector = Collector(source);
        await collector.StartAsync(default);
        await source.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await collector.StopAsync(default);
        await collector.ReadOnceAsync(source, default);
        Save(Article("a1", "Before"), Noon, from: Noon.AddDays(-9), until: Noon.AddDays(-8));
        Assert.Equal(new NewsGap("test", Noon.AddDays(-8), Noon, "The provider could not be reached."), Assert.Single(ServiceHealth.Read(collector, store, Noon).Gaps));

        Save(Article("a2", "After"), Noon, from: Noon.AddHours(-1), until: Noon);
        Assert.Equal((Noon.AddDays(-8), Noon.AddHours(-1)), ServiceHealth.Read(collector, store, Noon).Gaps.Select(gap => (gap.FromUtc, gap.UntilUtc)).Single());
    }

    [Theory]
    [InlineData("UPDATE article_versions SET headline = 'x'")]
    [InlineData("DELETE FROM article_versions")]
    public void StoredArticles_CannotBeChangedOrDeleted(string sql)
    {
        Save(Article("a1", "Kept"), Noon);
        Assert.Throws<SqliteException>(() => Rows(sql));
        Assert.Equal(["Kept"], Rows("SELECT headline FROM article_versions"));
    }

    [Fact]
    public void SequenceAndCoverage_ContinueAfterARestart()
    {
        Save(Article("a1", "Before"), Noon, from: Noon.AddHours(-1), until: Noon);
        new ArticleStore(settings.DatabasePath).Create();
        Save(Article("a2", "After"), Noon.AddMinutes(1), from: Noon.AddMinutes(-30), until: Noon.AddMinutes(1));

        Assert.Equal(["1", "2"], Rows("SELECT CAST(sequence AS TEXT) FROM article_versions ORDER BY sequence"));
        var period = Assert.Single(store.ListCoverage(Noon.AddDays(-1)));
        Assert.Equal((Noon.AddHours(-1), Noon.AddMinutes(1), null), (period.FromUtc, period.UntilUtc, period.GapReason));
    }

    [Fact]
    public void ReadThatDoesNotReachBack_LeavesAReportedGap()
    {
        Save(Article("a1", "Before"), Noon, from: Noon.AddHours(-1), until: Noon);
        Save(Article("a2", "After"), Noon.AddHours(5), from: Noon.AddHours(3), until: Noon.AddHours(5));

        var gap = Assert.Single(ServiceHealth.FindGaps(store.ListCoverage(Noon.AddDays(-1))));
        Assert.Equal(new NewsGap("test", Noon, Noon.AddHours(3), "The service was not running."), gap);
    }

    [Fact]
    public async Task Collector_MarksArticlesAfterDowntimeAsRefill_AndNormalOnesAsLive()
    {
        var source = new FakeSource(() => new([Received(Article($"a{clock.GetUtcNow():HHmm}", "News"), clock.GetUtcNow())], Noon.AddDays(-1), clock.GetUtcNow()));
        var collector = Collector(source);
        await collector.ReadOnceAsync(source, default);
        clock.Now = Noon.AddMinutes(1);
        await collector.ReadOnceAsync(source, default);
        clock.Now = Noon.AddMinutes(30);
        await collector.ReadOnceAsync(source, default);

        Assert.Equal(["refill", "live", "refill"], Rows("SELECT arrival FROM article_versions ORDER BY sequence"));
    }

    [Fact]
    public async Task Collector_RecordsAFailureWithoutTheProviderMessage_AndExplainsTheGapItLeaves()
    {
        SourceRead Fail() => throw new HttpRequestException("https://host/?auth=SECRET", null, HttpStatusCode.TooManyRequests);
        var reads = new Queue<Func<SourceRead>>([() => new([], Noon.AddHours(-1), Noon), Fail, () => new([], Noon.AddMinutes(20), Noon.AddMinutes(40))]);
        var source = new FakeSource(() => reads.Dequeue()());
        var collector = Collector(source);
        await collector.ReadOnceAsync(source, default);
        await collector.ReadOnceAsync(source, default);
        Assert.Equal(new SourceStatus("test", "failed", Noon, "The provider answered HTTP 429."), Assert.Single(collector.Statuses));

        await collector.ReadOnceAsync(source, default);
        var gap = Assert.Single(ServiceHealth.FindGaps(store.ListCoverage(Noon.AddDays(-1))));
        Assert.Equal("Reading failed: The provider answered HTTP 429.", gap.Reason);
    }

    [Fact]
    public async Task Collector_WaitsForTheDrive_InsteadOfCreatingItsFolder_AndStartsOnceItIsThere()
    {
        var folder = Path.Combine(dataRoot, "unplugged");
        var waiting = new TaskCompletionSource();
        var later = new ManualClock(Noon) { Delay = waiting };
        var source = new FakeSource(() => new([Received(Article("a1", "News"), Noon)], null, null));
        var laterStore = new ArticleStore(new NewsServiceSettings(folder, 0).DatabasePath);
        using var collector = new NewsCollector([source], laterStore, new(folder, 0), later, NullLogger<NewsCollector>.Instance);
        await collector.StartAsync(default);
        await later.FirstDelay.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(Directory.Exists(folder));
        Assert.Equal(("the news file is not available", "starting"),
            (ServiceHealth.Read(collector, laterStore, Noon).Status, Assert.Single(collector.Statuses).State));

        Directory.CreateDirectory(folder);
        waiting.SetResult();
        await source.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await collector.StopAsync(default);
        Assert.True(collector.StoreReady);
    }

    [Fact]
    public async Task Store_ReportsAMissingFile_AndWorksAgainWhenItReturns()
    {
        var source = new FakeSource(() => new([Received(Article("a1", "News"), Noon)], null, null));
        var collector = Collector(source);
        var away = settings.DatabasePath + ".away";
        File.Move(settings.DatabasePath, away);
        await collector.ReadOnceAsync(source, default);
        Assert.Equal("The news file could not be read or written.", Assert.Single(collector.Statuses).Problem);
        Assert.False(File.Exists(settings.DatabasePath));

        File.Move(away, settings.DatabasePath);
        await collector.ReadOnceAsync(source, default);
        Assert.Equal("ok", Assert.Single(collector.Statuses).State);
    }

    [Fact]
    public async Task Alpaca_ReadsAllStocksAcrossPages_WithAnOverlap()
    {
        var urls = new List<string>();
        var source = AlpacaSource(url =>
        {
            urls.Add(url);
            return url.Contains("page_token") ? Json(AlpacaPage(null, ("2", "2026-12-22T16:59:00Z"))) : Json(AlpacaPage("next", ("1", "2026-12-22T16:40:00Z")));
        });
        var read = await source.ReadAsync(Noon.AddMinutes(-1), default);

        Assert.Equal(["1", "2"], read.Articles.Select(received => received.Article.Id));
        Assert.Equal((Noon.AddMinutes(-31), Noon, null), (read.CoveredFromUtc, read.CoveredUntilUtc, read.Problem));
        Assert.All(urls, url => Assert.DoesNotContain("symbols=", url));
        Assert.Contains("start=2026-12-22T16%3A29%3A00Z", urls[0]);
    }

    [Theory]
    [InlineData("2026-12-22T14:00:00Z", "2026-12-22T16:40:00Z")]
    [InlineData("2026-12-22T16:59:00Z", "2026-12-22T16:59:00Z")]
    public async Task Alpaca_WhenALaterPageFails_KeepsWhatArrived_AndNeverCoversLessThanBefore(string coveredBefore, string coveredAfter)
    {
        var source = AlpacaSource(url => url.Contains("page_token")
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : Json(AlpacaPage("next", ("1", "2026-12-22T16:40:00Z"))));
        var read = await source.ReadAsync(DateTimeOffset.Parse(coveredBefore), default);

        Assert.Single(read.Articles);
        Assert.Equal(DateTimeOffset.Parse(coveredAfter), read.CoveredUntilUtc);
        Assert.Equal("The provider answered HTTP 500.", read.Problem);
    }

    [Fact]
    public async Task Alpaca_WhenTheFirstPageFails_ClaimsNothing()
    {
        var source = AlpacaSource(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Assert.ThrowsAsync<HttpRequestException>(() => source.ReadAsync(Noon, default));
    }

    [Fact]
    public async Task Alpaca_CountsArticlesItCannotUse()
    {
        var source = AlpacaSource(_ => Json("""{"news":[{"id":1,"headline":"","created_at":"2026-12-22T16:40:00Z","symbols":[]}],"next_page_token":null}"""));
        var read = await source.ReadAsync(Noon, default);
        Assert.Equal((0, 1), (read.Articles.Count, read.SkippedArticles));
    }

    [Fact]
    public async Task Finviz_MergesBothListsByLink_AndIsCoveredOnlyWhereEverySectionReaches()
    {
        const string stocks = "Title,Source,Date,Url,Category,Ticker\nDeal,Wire,2026-12-22 11:50:00,https://x/deal,Stock,\"NVDA,MRVL\"\nOld,Wire,2026-12-22 10:00:00,https://x/old,Stock,AMD\n";
        const string market = "Title,Source,Date,Url,Category\nDeal,Wire,2026-12-22 11:50:00,https://x/deal,Market\nRates,Wire,2026-12-22 11:00:00,https://x/rates,Market\nEssay,Blog,2026-12-18 09:00:00,https://x/essay,Blog\n";
        var client = new HttpClient(new Handler(url => Json(url.Contains("v=3") ? stocks : market)));
        var read = await new FinvizNewsSource(client, "test", clock).ReadAsync(null, default);

        Assert.Equal(["https://x/deal", "https://x/old", "https://x/rates", "https://x/essay"], read.Articles.Select(received => received.Article.Id));
        Assert.Equal(["NVDA", "MRVL"], read.Articles[0].Article.Symbols);
        Assert.Empty(read.Articles[2].Article.Symbols);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 16, 0, 0, TimeSpan.Zero), read.CoveredFromUtc);
    }

    [Fact]
    public async Task Finviz_LeavesOutRowsWithoutAReadableDate_SoTheyCannotBecomeNewVersionsForever()
    {
        const string list = "Title,Source,Date,Url,Category,Ticker\nGood,Wire,2026-12-22 11:50:00,,Stock,NVDA\nOther,Wire,2026-12-22 11:50:00,,Stock,AMD\nBroken,Wire,someday,https://x/b,Stock,NVDA\n";
        var read = await new FinvizNewsSource(new HttpClient(new Handler(_ => Json(list))), "test", clock).ReadAsync(null, default);

        Assert.Equal(["Good", "Other"], read.Articles.Select(received => received.Article.Headline));
        Assert.True(read.ListsStocksInParts);
        Assert.Equal(2, read.SkippedArticles);
    }

    [Fact]
    public async Task Sec_SkipsAnEntryItCannotRead_AndKeepsTheRest()
    {
        var read = await SecSource(form => Feed(
            Entry(form, "Marvell Technology, Inc.", 1835632, "Filer", "acc-" + form, "11:40"),
            "<entry><title>No company here</title><id>x</id><updated>2026-12-22T11:00:00-05:00</updated></entry>")).ReadAsync(Noon.AddMinutes(-1), default);

        Assert.Equal((SecFilingsSource.Forms.Length, SecFilingsSource.Forms.Length), (read.Articles.Count, read.SkippedArticles));
    }

    [Fact]
    public async Task Sec_JoinsBothCompaniesOfAStakeReport_KeepsItemText_AndDropsCompaniesWithoutATicker()
    {
        var read = await SecSource(form => form switch
        {
            "SCHEDULE 13G" => Feed(Entry("SCHEDULE 13G", "NVIDIA CORP", 1045810, "Filed by", "acc-1", "11:30"), Entry("SCHEDULE 13G", "Marvell Technology, Inc.", 1835632, "Subject", "acc-1", "11:30")),
            "8-K" => Feed(Entry("8-K/A", "Marvell Technology, Inc.", 1835632, "Filer", "acc-2", "11:40", "Item 1.01: Entry into a Material Definitive Agreement"), Entry("8-K", "Loan Trust 2024-C30", 99, "Filer", "acc-3", "11:41")),
            _ => Feed(Entry(form, "Loan Trust 2024-C30", 99, "Filer", "acc-" + form, "09:00"))
        }).ReadAsync(Noon.AddMinutes(-1), default);

        var stake = read.Articles.Single(received => received.Article.Id == "acc-1").Article;
        Assert.Equal("SCHEDULE 13G - Marvell Technology, Inc. (Subject), NVIDIA CORP (Filed by)", stake.Headline);
        Assert.Equal(["MRVL", "NVDA"], stake.Symbols);
        var agreement = read.Articles.Single(received => received.Article.Id == "acc-2").Article;
        Assert.Contains("Item 1.01: Entry into a Material Definitive Agreement", agreement.Summary);
        Assert.Equal(2, read.Articles.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.Zero), read.CoveredFromUtc);
    }

    [Fact]
    public async Task Sec_ReadsFurtherPagesUntilTheLastRead_AndLeavesAFilingCutAtTheEndForLater()
    {
        var page = 0;
        var read = await SecSource((form, url) =>
        {
            if (form != "8-K") return Feed(Entry(form, "Loan Trust", 99, "Filer", "acc-" + form, "08:00"));
            page = url.Contains("start=100") ? 1 : 0;
            return Feed(Enumerable.Range(0, 100).Select(index => Entry("8-K", "Marvell Technology, Inc.", 1835632, "Filer",
                $"p{page}-{index}", page == 0 ? "11:50" : "11:00")).ToArray());
        }).ReadAsync(Noon.AddMinutes(-10), default);

        Assert.Equal(1, page);
        Assert.Equal(199, read.Articles.Count);
        Assert.DoesNotContain(read.Articles, received => received.Article.Id == "p1-99");
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 16, 0, 0, TimeSpan.Zero), read.CoveredFromUtc);
    }

    [Theory]
    [InlineData("2026-12-22T11:10:00Z", "2026-12-22T11:09:00Z", 2)]
    [InlineData("2026-12-22T17:00:00Z", "2026-12-22T03:00:00Z", 2)]
    [InlineData("2026-12-22T17:00:00Z", "2026-12-22T16:59:00Z", 1)]
    [InlineData("2026-12-22T10:50:00Z", "2026-12-22T10:49:00Z", 1)]
    public async Task Sec_ReadsBackOverTheEvening_UntilTheMorningReleaseIsStored(string now, string coveredUntil, int pages)
    {
        clock.Now = DateTimeOffset.Parse(now);
        var requested = 0;
        await SecSource((form, url) =>
        {
            if (form != "8-K") return Feed(Entry(form, "Loan Trust", 99, "Filer", "acc-" + form, "00:01"));
            requested++;
            return url.Contains("start=100")
                ? Feed(Entry("8-K", "Loan Trust", 99, "Filer", "last", "00:01"))
                : Feed(Enumerable.Range(0, 100).Select(index => Entry("8-K", "Loan Trust", 99, "Filer", $"p-{index}", "00:02")).ToArray());
        }).ReadAsync(DateTimeOffset.Parse(coveredUntil), default);
        Assert.Equal(pages, requested);
    }

    [Theory]
    [InlineData("8-K", false)]
    [InlineData("20-F", true)]
    public async Task Sec_AnEmptyList_CountsAsCompleteOnlyForAFormThatCanBeMissingForDays(string emptyForm, bool isCovered)
    {
        var read = await SecSource(form => form == emptyForm ? Feed() : Feed(Entry(form, "Marvell Technology, Inc.", 1835632, "Filer", "acc-" + form, "09:00")))
            .ReadAsync(Noon.AddMinutes(-1), default);
        Assert.Equal((SecFilingsSource.Forms.Length - 1, isCovered, isCovered), (read.Articles.Count, read.CoveredUntilUtc is not null, read.Problem is null));
    }

    [Fact]
    public async Task PublicFeed_KeepsUsableItems_AndCountsTheRest()
    {
        const string xml = """
            <rss><channel>
              <item><title>Rate &amp; outlook</title><link>https://x/1</link><guid>g1</guid><pubDate>Tue, 22 Dec 2026 16:00:00 GMT</pubDate><description>&lt;p&gt;Text&lt;/p&gt;</description></item>
              <item><title>Date only</title><link>https://x/2</link><pubDate>22 Dec 2026</pubDate></item>
            </channel></rss>
            """;
        var source = new PublicFeedSource(new HttpClient(new Handler(_ => Json(xml))), PublicFeedSource.Feeds[0], clock);
        var read = await source.ReadAsync(null, default);

        var article = Assert.Single(read.Articles).Article;
        Assert.Equal(("g1", "Rate & outlook", "Text", 1), (article.Id, article.Headline, article.Summary, read.SkippedArticles));
        Assert.Equal((Noon.AddHours(-1), Noon), (read.CoveredFromUtc, read.CoveredUntilUtc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("data")]
    public void Settings_RequireAFullDataFolder(string? dataRoot)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("TRADINGFLOW_DATA_ROOT", dataRoot)]).Build();
        Assert.Throws<InvalidOperationException>(() => NewsServiceSettings.Read(configuration));
    }

    // Stores one article as a normal minute read of a source named "test".
    private int Save(NewsArticle article, DateTimeOffset receivedAt, DateTimeOffset? from = null, DateTimeOffset? until = null) =>
        store.Save("test", new([Received(article, receivedAt)], from, until), false, "The service was not running.");

    private static ReceivedArticle Received(NewsArticle article, DateTimeOffset receivedAt) => new(article, receivedAt);

    private static NewsArticle Article(string id, string headline, params string[] symbols) => new("test", id, headline, Noon.AddMinutes(-5), symbols);

    // Reads the database file directly, the way a separate program would.
    private string[] Rows(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={settings.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    private NewsCollector Collector(INewsSource source) => new([source], store, settings, clock, NullLogger<NewsCollector>.Instance);

    private AlpacaNewsSource AlpacaSource(Func<string, HttpResponseMessage> answer)
    {
        var credentials = new AlpacaCredentialProvider(new ConfigurationBuilder().Build(), _ => "test");
        return new(new AlpacaMarketNewsReader(new HttpClient(new Handler(answer)), credentials, clock), clock);
    }

    private static string AlpacaPage(string? next, params (string Id, string Time)[] articles) =>
        $$"""{"news":[{{String.Join(",", articles.Select(article => $$"""{"id":{{article.Id}},"headline":"News","created_at":"{{article.Time}}","updated_at":"{{article.Time}}","symbols":["AAPL"]}"""))}}],"next_page_token":{{(next is null ? "null" : $"\"{next}\"")}}}""";

    private SecFilingsSource SecSource(Func<string, string> feedForForm) => SecSource((form, _) => feedForForm(form));

    // Answers the company list and one feed per form, as the SEC does.
    private SecFilingsSource SecSource(Func<string, string, string> feedForForm) => new(new SecCompanies(new HttpClient(new Handler(url => Json(
        url == SecCompanies.Url
            ? """{"0":{"cik_str":1045810,"ticker":"NVDA","title":"NVIDIA CORP"},"1":{"cik_str":1835632,"ticker":"MRVL","title":"Marvell Technology, Inc."},"2":{"cik_str":1835632,"ticker":"MRVL-B","title":"Marvell Technology, Inc."}}"""
            : feedForForm(Uri.UnescapeDataString(url.Split("type=")[1]), url)))), () => "Test contact", clock), clock);

    private static string Feed(params string[] entries) => $"""<feed xmlns="http://www.w3.org/2005/Atom">{String.Concat(entries)}</feed>""";

    private static string Entry(string form, string company, long number, string role, string id, string newYorkTime, string? item = null) => $"""
        <entry><title>{form} - {company} ({number:D10}) ({role})</title><link rel="alternate" href="https://www.sec.gov/{id}"/>
        <summary type="html">&lt;b&gt;Filed:&lt;/b&gt; 2026-12-22 {(item is null ? "" : $"&lt;br&gt;{item}")}</summary>
        <updated>2026-12-22T{newYorkTime}:00-05:00</updated><id>urn:tag:sec.gov,2008:accession-number={id}</id></entry>
        """;

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Handler(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        // Answers from the request link alone.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = answer(request.RequestUri!.AbsoluteUri);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        /// <summary>When set, every wait ends as soon as the test completes it.</summary>
        public TaskCompletionSource? Delay { get; init; }

        public TaskCompletionSource FirstDelay { get; } = new();

        public override DateTimeOffset GetUtcNow() => Now;

        // Replaces real waiting with the test's own signal; without one, time passes normally.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Delay is null) return base.CreateTimer(callback, state, dueTime, period);
            FirstDelay.TrySetResult();
            Delay.Task.ContinueWith(_ => callback(state), TaskScheduler.Default);
            return base.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class FakeSource(Func<SourceRead> read) : INewsSource
    {
        public string Name => "test";

        public TimeSpan Interval => TimeSpan.FromMinutes(1);

        public string? MissingSetting => null;

        public TaskCompletionSource Finished { get; } = new();

        public Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken)
        {
            Finished.TrySetResult();
            return Task.FromResult(read());
        }
    }
}
