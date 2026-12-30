using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.NewsService;

namespace TradingFlow.Tests;

/// <summary>The news history for Market Predictor: nothing is lost between two pages, a correction arrives later, and missing news never looks like no news.</summary>
public sealed class NewsHistoryTests : IDisposable
{
    private const string Companies = """
        {"0":{"cik_str":1600033,"ticker":"ELF","title":"e.l.f. Beauty, Inc."},"1":{"cik_str":8,"ticker":"YETI","title":"YETI Holdings, Inc."},"2":{"cik_str":10,"ticker":"BRK-B","title":"BERKSHIRE HATHAWAY INC"}}
        """;
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
    private readonly string dataRoot = Directory.CreateTempSubdirectory("news-history-tests-").FullName;
    private readonly Clock clock = new() { Now = Start };
    private readonly NewsServiceSettings settings;
    private readonly ArticleStore store;
    private readonly SecCompanies companies;
    private readonly NewsCollector collector;
    private readonly BadNewsFlagger flagger;
    private readonly NewsHistory history;
    private HttpStatusCode secAnswer = HttpStatusCode.OK;

    public NewsHistoryTests()
    {
        settings = new(dataRoot, 0, OlderNewsFrom: new(2026, 12, 20), OlderNewsFiles: "files");
        store = new(settings.DatabasePath);
        store.Create();
        companies = new(new HttpClient(new Handler(_ => new(secAnswer) { Content = new StringContent(Companies) })), () => "Test contact", clock);
        collector = new([new NamedSource("alpaca"), new NamedSource("finviz")], store, settings, clock, NullLogger<NewsCollector>.Instance);
        flagger = new(store, collector, companies, clock, NullLogger<BadNewsFlagger>.Instance);
        history = new(store, collector, companies, clock);
    }

    public void Dispose()
    {
        flagger.Dispose();
        collector.Dispose();
        companies.Dispose();
        Directory.Delete(dataRoot, true);
    }

    [Fact]
    public async Task EveryPage_GivesTheNextRecords_AndLaterACorrectionTakesItsFlagBack()
    {
        Save("1", "YETI Cuts FY27 Revenue Outlook", ["YETI"], Start.AddHours(-1));
        Save("2", "Something about another stock", ["MSFT"], Start.AddHours(-1));
        Save("3", "Baird Downgrades Berkshire Hathaway to Neutral", ["BRK-B"], Start.AddHours(-1), "finviz");
        store.SaveScore(1, -0.6m, "finbert", null, clock.Now);
        await flagger.CheckNextAsync(default);

        var request = new HistoryRequest(Start.AddHours(-2), Start, ["yeti", "BRK.B"], Limit: 2);
        var records = new List<HistoryRecord>();
        HistoryAnswer answer;
        do
        {
            answer = await history.ReadAsync(request, default);
            Assert.Equal("snapshot", answer.Phase);
            records.AddRange(answer.Records);
            request = request with { Cursor = answer.NextCursor };
        } while (answer.More);

        Assert.Equal(["article", "article", "score", "check", "check"], records.Select(record => record.Kind));
        Assert.Equal(records.Select(record => record.Sequence).Order().Distinct(), records.Select(record => record.Sequence));
        Assert.Equal(["1", "3", "1", "1", "3"], records.Select(record => record.ArticleId));
        var flag = Assert.Single(records[3].Flags!);
        Assert.Equal(("YETI", BadNewsKind.GuidanceCut, true, clock.Now), (flag.Symbol, flag.Category, flag.Serious, flag.FirstFlaggedAtUtc));
        Assert.Equal(ArticleStore.Finished, records[3].State);
        Assert.Equal(["BRK.B"], records[1].Stocks!);

        // The changed text is outside the period, but its article is inside it; the check of the new text has no flag any longer.
        clock.Now = Start.AddDays(2);
        Save("1", "YETI Confirms FY27 Revenue Outlook", ["YETI"], Start.AddDays(2));
        Save("4", "A new article after the period", ["YETI"], Start.AddDays(2));
        await flagger.CheckNextAsync(default);
        answer = await history.ReadAsync(request, default);
        Assert.Equal("changes", answer.Phase);
        Assert.Equal([("article", 2), ("check", 2)], answer.Records.Select(record => (record.Kind, record.Version!.Value)));
        Assert.Empty(answer.Records[1].Flags!);
        Assert.Equal(new HistoryCompany("YETI", 8, "YETI Holdings, Inc."), Assert.Single(answer.Companies.Stocks).Value);

        // Without an end the new article comes too, and reading on without news gives nothing.
        var open = await history.ReadAsync(new(Start.AddHours(-2), null, ["YETI"]), default);
        Assert.Contains(open.Records, record => record.ArticleId == "4");
        Assert.Empty((await history.ReadAsync(new(Start.AddHours(-2), null, ["YETI"], Cursor: open.NextCursor), default)).Records);
    }

    [Fact]
    public async Task AFindingAboutAnotherCompanyThanTheProviders_ReachesTheReaderOfThatCompany()
    {
        Save("1", "Nvidia Stock Falls After YETI Cuts Outlook", ["NVDA"], Start.AddHours(-1));
        var before = await history.ReadAsync(new(Start.AddHours(-2), Stocks: ["YETI"]), default);
        Assert.Empty(before.Records);
        await flagger.CheckNextAsync(default);
        var check = Assert.Single((await history.ReadAsync(new(Start.AddHours(-2), Stocks: ["YETI"], Cursor: before.NextCursor), default)).Records);
        Assert.Equal(("check", "1", 1, 1L, Start.AddHours(-1)), (check.Kind, check.ArticleId, check.Version, check.ArticleSequence, check.PublishedAtUtc));
        // The reader never got the article, so the check names it.
        Assert.Equal(("Nvidia Stock Falls After YETI Cuts Outlook", 64), (check.Headline, check.TextSha256!.Length));
    }

    [Fact]
    public async Task ABookmark_IsRefused_WhenTheRequestOrTheStoreChanged()
    {
        Save("1", "Headline", ["ELF"], Start.AddHours(-1));
        var copy = File.ReadAllBytes(BackUp());
        clock.Now = Start.AddMinutes(1);
        Save("2", "Headline", ["ELF"], Start.AddHours(-1));
        var request = new HistoryRequest(Start.AddHours(-2), Stocks: ["ELF", "YETI"], Providers: ["finviz", "alpaca"]);
        var answer = await history.ReadAsync(request, default);

        // The same question in another order is the same request.
        Assert.Equal(answer.RequestSha256, (await history.ReadAsync(new(Start.AddHours(-2), Stocks: ["YETI", "ELF"], Providers: ["alpaca", "finviz"], Cursor: answer.NextCursor), default)).RequestSha256);
        await RefusedAsync(request with { Stocks = ["ELF"], Cursor = answer.NextCursor }, 409, reset: true);
        await RefusedAsync(request with { Cursor = "nonsense" }, 400, reset: true);
        await RefusedAsync(request with { Limit = 501 }, 400, reset: false);
        await RefusedAsync(request with { Providers = ["reuters"] }, 400, reset: false);
        await RefusedAsync(new(null), 400, reset: false);

        // An earlier copy of the file that has grown again has another record under the same number.
        File.WriteAllBytes(settings.DatabasePath, copy);
        clock.Now = Start.AddMinutes(5);
        Save("other", "Other headline", ["ELF"], Start.AddHours(-1));
        Save("other2", "Other headline", ["ELF"], Start.AddHours(-1));
        await RefusedAsync(request with { Cursor = answer.NextCursor }, 409, reset: true);
    }

    [Fact]
    public async Task MissingNews_IsNamed_AndAHoleThatIsFilledLaterIsReported()
    {
        store.Save("alpaca", new([], Start.AddDays(-2), Start.AddDays(-1)), false, "");
        store.Save("alpaca", new([], Start.AddHours(-20), Start), false, "The service was not running.");
        var request = new HistoryRequest(Start.AddDays(-2), Start, Providers: ["alpaca"]);
        var answer = await history.ReadAsync(request, default);
        var coverage = Assert.Single(answer.Coverage);
        Assert.False(coverage.Complete);
        Assert.Equal(new HistoryHole(Start.AddDays(-1), Start.AddHours(-20), "The service was not running."), Assert.Single(coverage.Gaps));
        Assert.Equal(("coverage", "gap"), (Assert.Single(answer.Records).Kind, answer.Records[0].State));

        store.SaveReadLater(new("alpaca", Start.AddDays(-1), Start.AddHours(-20), "Downloaded later."), [], false, clock.Now);
        answer = await history.ReadAsync(request with { Cursor = answer.NextCursor }, default);
        Assert.True(Assert.Single(answer.Coverage).Complete);
        Assert.Equal("read later", Assert.Single(answer.Records).State);

        // The time after the last read is missing too, and a source that was never read is never complete.
        var later = (await history.ReadAsync(new(Start.AddDays(-2), Start.AddHours(1)), default)).Coverage;
        Assert.Equal([("alpaca", "Not read yet."), ("finviz", "The service never read this source.")], later.Select(source => (source.Provider, source.Gaps[0].Reason)));
        Assert.All(later, source => Assert.False(source.Complete));
    }

    /// <summary>Without an end the period goes on until now, so a source that stopped is not complete, and a first answer says that there is more when something came in while it was read.</summary>
    [Fact]
    public async Task ASourceThatStopped_IsNotComplete_AndMoreIsTrueUntilEverythingIsRead()
    {
        Save("1", "Headline", ["ELF"], Start.AddHours(-1));
        store.Save("alpaca", new([], Start.AddDays(-1), Start), false, "");
        var request = new HistoryRequest(Start.AddHours(-2), Providers: ["alpaca"], Limit: 1);
        clock.Now = Start.AddMinutes(3);
        Assert.True((await history.ReadAsync(request, default)).Coverage[0].Complete);
        Assert.False((await history.ReadAsync(request with { FromUtc = Start.AddMinutes(1) }, default)).Coverage[0].Complete);
        clock.Now = Start.AddHours(3);
        Assert.Equal(new HistoryHole(Start, clock.Now, "Not read yet."), Assert.Single((await history.ReadAsync(request, default)).Coverage[0].Gaps));

        Save("2", "Headline", ["ELF"], Start.AddHours(-1));
        var first = await history.ReadAsync(request, default);
        Save("3", "Headline", ["ELF"], Start.AddHours(-1));
        var last = await history.ReadAsync(request with { Cursor = first.NextCursor }, default);
        Assert.Equal(("snapshot", "2", true), (last.Phase, last.Records[0].ArticleId, last.More));
        var change = await history.ReadAsync(request with { Cursor = last.NextCursor }, default);
        Assert.Equal(("changes", "3", false), (change.Phase, change.Records[0].ArticleId, change.More));
    }

    [Fact]
    public async Task ACheckThatTookTooLong_IsStoredAsUnknown_AndCanBeFinishedLater()
    {
        Save("1", "YETI Cuts FY27 Revenue Outlook", ["YETI"], Start.AddHours(-1));
        store.SaveChecks(BadNewsRules.Version, 1, [new(1, null)], clock.Now);
        Assert.Equal(1, Assert.Single(store.ListUnfinished(BadNewsRules.Version, 10)).Sequence);
        var answer = await history.ReadAsync(new(Start.AddHours(-2)), default);
        Assert.Equal((ArticleStore.NotFinished, 0), (answer.Records[^1].State, answer.Records[^1].Flags!.Length));

        await flagger.CheckNextAsync(default);
        Assert.Empty(store.ListUnfinished(BadNewsRules.Version, 10));
        var check = Assert.Single((await history.ReadAsync(new(Start.AddHours(-2), Cursor: answer.NextCursor), default)).Records);
        Assert.Equal((ArticleStore.Finished, 1), (check.State, check.Flags!.Length));
        // The first check, read again, is still the same record.
        var again = (await history.ReadAsync(new(Start.AddHours(-2)), default)).Records.Where(record => record.Kind == "check");
        Assert.Equal([(ArticleStore.NotFinished, 0), (ArticleStore.Finished, 1)], again.Select(record => (record.State!, record.Flags!.Length)));
    }

    [Fact]
    public async Task OlderNews_FillsOneDayAtATime_FromAFileOrFromAlpaca_AndNeverReplacesAStoredArticle()
    {
        var firstDay = new DateTimeOffset(2026, 12, 20, 5, 0, 0, TimeSpan.Zero);
        store.Save("alpaca", new([], firstDay.AddDays(2), Start), false, "");
        Save("known", "The newer wording", ["ELF"], firstDay.AddHours(3));
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!, "files")).FullName;
        var file = Path.Combine(folder, "2026-12-20.jsonl");
        File.WriteAllLines(file, new[] { ("known", "The older wording"), ("file", "Only in the file") }
            .Select(article => JsonSerializer.Serialize(new NewsArticle("alpaca", article.Item1, article.Item2, firstDay.AddHours(3), ["ELF"]))));
        File.SetLastWriteTimeUtc(file, firstDay.AddDays(1).UtcDateTime);
        var asked = new List<string>();
        var older = Older(url => { asked.Add(Uri.UnescapeDataString(url)); return Json("""{"news":[{"id":7,"headline":"Downloaded","created_at":"2026-12-21T14:00:00Z","updated_at":"2026-12-21T14:00:00Z","symbols":["ELF"]}],"next_page_token":null}"""); });

        Assert.True(await older.FillNextAsync(settings.OlderNewsFrom!.Value, default));
        Assert.Empty(asked);
        Assert.True(await older.FillNextAsync(settings.OlderNewsFrom.Value, default));
        Assert.Contains("start=2026-12-21T05:00:00Z&end=2026-12-22T05:00:01Z", Assert.Single(asked));
        Assert.False(await older.FillNextAsync(settings.OlderNewsFrom.Value, default));

        var articles = (await history.ReadAsync(new(firstDay), default)).Records.Where(record => record.Kind == "article").ToArray();
        Assert.Equal([("known", 1, Start), ("file", 1, firstDay.AddDays(1)), ("7", 1, Start)], articles.Select(article => (article.ArticleId, article.Version!.Value, article.ReceivedAtUtc!.Value)));
        Assert.Equal(["live", "refill", "refill"], articles.Select(article => article.Arrival));
        Assert.True((await history.ReadAsync(new(firstDay, Start, Providers: ["alpaca"]), default)).Coverage.Single().Complete);
    }

    [Fact]
    public async Task AFailedDownload_LeavesTheDayMissing()
    {
        store.Save("alpaca", new([], Start.AddHours(-1), Start), false, "");
        var older = Older(url => url.Contains("page_token", StringComparison.Ordinal) ? new(HttpStatusCode.InternalServerError) : Json("""{"news":[],"next_page_token":"next"}"""));
        var filling = older.FillNextAsync(settings.OlderNewsFrom!.Value, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => filling);
        Assert.NotEmpty(store.FindHoles("alpaca", Start.AddDays(-2)));
    }

    [Fact]
    public async Task WithoutTheListOfCompanies_TheHistoryWaits_AndCategoriesAreAlwaysKnown()
    {
        secAnswer = HttpStatusCode.Forbidden;
        await RefusedAsync(new(Start), 503, reset: false);
        using var categories = JsonDocument.Parse(JsonSerializer.Serialize(history.ReadCategories(), NewsHistory.Json));
        var cut = categories.RootElement.GetProperty("categories").EnumerateArray().Single(kind => kind.GetProperty("category").GetString() == "GuidanceCut");
        Assert.Equal((150, 139), (cut.GetProperty("checks").EnumerateArray().Sum(check => check.GetProperty("read").GetInt32()), cut.GetProperty("checks").EnumerateArray().Sum(check => check.GetProperty("right").GetInt32())));
        Assert.Equal(Enum.GetValues<BadNewsKind>().Length, categories.RootElement.GetProperty("categories").GetArrayLength());
    }

    // Expects a refusal with this status.
    private async Task RefusedAsync(HistoryRequest request, int status, bool reset)
    {
        var refused = await Assert.ThrowsAsync<HistoryRefused>(() => history.ReadAsync(request, default));
        Assert.Equal((status, reset), (refused.Status, refused.Reset));
    }

    // Copies the closed database into one file.
    private string BackUp()
    {
        var path = Path.Combine(dataRoot, "copy.db");
        using var connection = new SqliteConnection($"Data Source={settings.DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"VACUUM INTO '{path}'";
        command.ExecuteNonQuery();
        return path;
    }

    private void Save(string id, string headline, string[] symbols, DateTimeOffset published, string provider = "alpaca") =>
        store.Save(provider, new([new(new(provider, id, headline, published, symbols), clock.Now)], null, null), false, "");

    private OlderNews Older(Func<string, HttpResponseMessage> answer) => new(new(new HttpClient(new Handler(answer)), new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Alpaca:KeyId"] = "test", ["Alpaca:SecretKey"] = "test" }).Build()), clock), store, collector, settings, clock, NullLogger<OlderNews>.Instance);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    // A clock that the test moves; waiting ends at once.
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A source that only has a name.
    private sealed class NamedSource(string name) : INewsSource
    {
        public string Name => name;
        public TimeSpan Interval => TimeSpan.FromMinutes(1);
        public string? MissingSetting => null;
        public Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Handler(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request.RequestUri!.ToString()));
    }
}
