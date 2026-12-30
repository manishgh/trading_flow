using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.NewsService;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Tests;

/// <summary>The bad-news flag: which headlines count, for which company, and what the desk says about them.</summary>
public sealed class BadNewsTests : IDisposable
{
    private const string Companies = """
        {"0":{"cik_str":1,"ticker":"CASY","title":"Caseys General Stores Inc"},"1":{"cik_str":2,"ticker":"SF","title":"STIFEL FINANCIAL CORP"},
         "2":{"cik_str":3,"ticker":"SMMT","title":"Summit Therapeutics Inc."},"3":{"cik_str":4,"ticker":"SMMF","title":"Summit Financial Group Inc"},
         "4":{"cik_str":5,"ticker":"NVDA","title":"NVIDIA CORP"},"5":{"cik_str":6,"ticker":"XYZ","title":"Block, Inc."},
         "6":{"cik_str":7,"ticker":"STHO","title":"Star Holdings"},"7":{"cik_str":8,"ticker":"YETI","title":"YETI Holdings, Inc."},
         "8":{"cik_str":9,"ticker":"GIS","title":"GENERAL MILLS INC"},"9":{"cik_str":10,"ticker":"BRK-B","title":"BERKSHIRE HATHAWAY INC"},
         "10":{"cik_str":11,"ticker":"KBH","title":"KB HOME"},"11":{"cik_str":12,"ticker":"CRI","title":"CARTERS INC"},
         "12":{"cik_str":13,"ticker":"ACN","title":"Accenture plc"},"13":{"cik_str":14,"ticker":"BKV","title":"BKV Corp"},
         "14":{"cik_str":10,"ticker":"BRK-A","title":"BERKSHIRE HATHAWAY INC"},"15":{"cik_str":15,"ticker":"ASM","title":"Avino Silver & Gold Mines Ltd"},
         "16":{"cik_str":16,"ticker":"GOOGL","title":"Alphabet Inc."},"17":{"cik_str":16,"ticker":"GOOG","title":"Alphabet Inc."},
         "18":{"cik_str":17,"ticker":"DAL","title":"DELTA AIR LINES, INC."},"19":{"cik_str":18,"ticker":"UAL","title":"United Airlines Holdings, Inc."},
         "20":{"cik_str":19,"ticker":"DHI","title":"HORTON D R INC /DE/"},"21":{"cik_str":20,"ticker":"BETA","title":"Beta Technologies, Inc."},
         "22":{"cik_str":21,"ticker":"BBNX","title":"Beta Bionics, Inc."},"23":{"cik_str":22,"ticker":"KEY","title":"KEYCORP /NEW/"},"24":{"cik_str":23,"ticker":"JBHT","title":"HUNT J B TRANSPORT SERVICES INC"}}
        """;
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
    private readonly string dataRoot = Directory.CreateTempSubdirectory("bad-news-tests-").FullName;
    private readonly Clock clock = new() { Now = Start };
    private readonly NewsServiceSettings settings;
    private readonly ArticleStore store;
    private readonly SecCompanies companies;
    private readonly NewsCollector collector;
    private readonly BadNewsFlagger flagger;
    private Func<HttpResponseMessage> secAnswer = () => new(HttpStatusCode.OK) { Content = new StringContent(Companies) };
    private int secRequests;

    public BadNewsTests()
    {
        settings = new(dataRoot, 0, $"bad-news-tests-{Guid.NewGuid():N}");
        store = new(settings.DatabasePath);
        store.Create();
        companies = new(new HttpClient(new Handler(() => { secRequests++; return secAnswer(); })), () => "Test contact", clock);
        collector = new([], store, settings, clock, NullLogger<NewsCollector>.Instance);
        flagger = FlaggerOf(store);
    }

    public void Dispose()
    {
        flagger.Dispose();
        collector.Dispose();
        companies.Dispose();
        Directory.Delete(dataRoot, true);
    }

    [Theory]
    [InlineData("Stifel Downgrades Casey's General Stores to Hold", "SF", "CASY Downgrade")]
    [InlineData("Carter's Shares Fall After Wells Fargo Downgrade", "CRI", "CRI Downgrade")]
    [InlineData("YETI Stock Slides After Q3 Revenue Miss: Company Cuts 2026 Sales And EPS Outlook", "YETI", "YETI GuidanceCut")]
    [InlineData("KB Home stock drops 4% as Q4 earnings and revenue miss estimates", "KBH", "KBH EarningsMiss")]
    [InlineData("YETI Q3 EPS $0.40 Misses $0.55 Estimate, Sales $299.000M Miss $310.000M Estimate", "YETI", "YETI EarningsMiss")]
    [InlineData("Summit Therapeutics Announces Pricing of $15 Million Public Offering", "", "SMMT ShareSale")]
    [InlineData("Nvidia Delays Quarterly Report Due to Material Weaknesses in Internal Controls", "", "NVDA AccountingTrouble")]
    [InlineData("FDA rejects Summit's ivonescimab application for lung cancer", "SMMT", "SMMT RegulatorAgainst")]
    [InlineData("Block, Inc. Fined Nearly $1 Billion for Anti-Money Laundering Violations", "XYZ", "XYZ RegulatorAgainst")]
    [InlineData("Summit stock slips as eye pain drug misses endpoint", "SMMT", "SMMT FailedTrial")]
    [InlineData("Jensen Huang resigns as Nvidia CEO amid scandals", "SNPS", "NVDA ExecutiveLeaves")]
    [InlineData("KeyBanc Downgrades Casey's General Stores to Sector Weight", "CASY", "CASY Downgrade")]
    [InlineData("Baird Downgrades YETI to Neutral, Lowers Price Target", "YETI", "YETI Downgrade")]
    [InlineData("Nvidia downgraded to Neutral on May 5", "NVDA", "NVDA Downgrade")]
    [InlineData("FDA denies approval of Summit's lung cancer drug", "SMMT", "SMMT RegulatorAgainst")]
    [InlineData("GOOG downgraded to Hold", "GOOG", "GOOGL Downgrade")]
    [InlineData("Alphabet (GOOG) downgraded to Hold", "GOOG", "GOOGL Downgrade")]
    [InlineData("Delta downgraded to Hold", "DAL,UAL", "DAL Downgrade")]
    [InlineData("Exxon Mobil Q2 Adj. EPS $1.94 Misses $2.01 Estimate", "XOM", "XOM EarningsMiss")]
    [InlineData("YETI Stock Slides After Q2 Earnings Miss", "YETI", "YETI EarningsMiss")]
    [InlineData("YETI Stock Slides After Q2's Earnings Miss", "YETI", "YETI EarningsMiss")]
    [InlineData("YETI Q3 EPS $0.40 Misses $0.55 Estimate, Guides Q4 Sales Below Consensus", "YETI", "YETI EarningsMiss")]
    [InlineData("YETI Shares Tank After Q2 Earnings: 'Reduced Guidance Implies Uncertainty'", "YETI", "YETI GuidanceCut")]
    [InlineData("Citing Weak Demand, YETI Cuts FY27 Revenue Outlook", "YETI", "YETI GuidanceCut")]
    [InlineData("YETI Slashes FY27 Topline Outlook", "YETI", "YETI GuidanceCut")]
    [InlineData("YETI stock drops after $15M share offering", "YETI", "YETI ShareSale")]
    [InlineData("YETI Says Jane Doe Stepping Down As CFO", "YETI", "YETI ExecutiveLeaves")]
    [InlineData("YETI ousts CEO and cuts 7% of workforce", "YETI", "YETI ExecutiveLeaves")]
    [InlineData("FDA Issued A Complete Response Letter To Summit's Cancer Drug", "SMMT", "SMMT RegulatorAgainst")]
    [InlineData("YETI Announces Proposed Public Offerings of Depositary Shares and Common Stock", "YETI", "YETI ShareSale")]
    [InlineData("YETI Reports Second Quarter 2026 Financial Results Below Expectations", "YETI", "YETI EarningsMiss")]
    [InlineData("YETI Beats On Revenue But Misses On EPS As Costs Climb", "YETI", "YETI EarningsMiss")]
    [InlineData("YETI Stock Slides On Wider-Than-Expected Q3 Loss", "YETI", "YETI EarningsMiss")]
    [InlineData("Cooler Maker YETI Trims Total Revenue Guidance", "YETI", "YETI GuidanceCut")]
    [InlineData("YETI Lowers FY27 GAAP Diluted EPS To $8.14-$8.74", "YETI", "YETI GuidanceCut")]
    [InlineData("YETI Lowers Fiscal Year 2026 Shipments and Depletions Guidance", "YETI", "YETI GuidanceCut")]
    [InlineData("D.R. Horton Lowers Full-Year Outlook", "", "DHI GuidanceCut")]
    [InlineData("Beta Bionics, Inc. Announces Pricing of Public Offering", "BETA", "BBNX ShareSale")]
    [InlineData("YETI Appoints Jane Doe as Interim CFO", "YETI", "YETI ExecutiveLeaves")]
    [InlineData("FTC and 22 States File Lawsuit Against Nvidia Over Pricing", "NVDA", "NVDA RegulatorAgainst")]
    [InlineData("FDA Issues Complete Response Letter For Ivonescimab", "SMMT", "SMMT RegulatorAgainst")]
    [InlineData("Summit's Ivonescimab Fails Primary Endpoint in Late-Stage Trial", "SMMT", "SMMT FailedTrial")]
    [InlineData("YETI Receives Nasdaq Notice Regarding Late 10-Q Filing", "YETI", "YETI AccountingTrouble")]
    [InlineData("YETI Analyst Downgrades Stock After 2026 Gains", "YETI", "YETI Downgrade")]
    [InlineData("YETI Shares Plunge After Disappointing Guidance Cut", "YETI", "YETI GuidanceCut")]
    [InlineData("YETI Lifts Guidance, But Q3 EPS Below Consensus", "YETI", "YETI EarningsMiss")]
    [InlineData("BofA Downgrades J.B. Hunt to Neutral", "BAC", "JBHT Downgrade")]
    [InlineData("Nvidia Stock Falls After YETI Cuts Outlook", "NVDA,YETI", "YETI GuidanceCut")]
    [InlineData("Berkshire Hathaway Loses County Food Service Contract", "", "BRK.B ContractLost")]
    public void ClearBadNews_IsFlaggedForTheCompanyInTheHeadline_NotForTheProvidersStock(string headline, string providerStock, string expected) =>
        Assert.Equal([expected], Find(headline, providerStock));

    [Theory]
    [InlineData("Could Nvidia cut its guidance?", "NVDA")]
    [InlineData("General Mills profit outlook prompts Jefferies to cut forecasts", "GIS")]
    [InlineData("YETI Raises Guidance After Earnings Beat", "YETI")]
    [InlineData("Summit Therapeutics Announces Closing of $15 Million Public Offering", "SMMT")]
    [InlineData("BKV Corporation Announces Withdrawal of Public Offering of Common Stock", "BKV")]
    [InlineData("BKV Announces Three-Month Moratorium on New Equity Offerings", "BKV")]
    [InlineData("Tri Star CEO exits following Shell sale, COO takes helm at Kimbro Oil", "SHEL")]
    [InlineData("Accenture Dismisses Americas CEO John Walsh Over Employee Relationship", "ACN")]
    [InlineData("Summit Downgraded", "")]
    [InlineData("Block Communications Loses Contract", "")]
    [InlineData("Rosen Law Firm Investigates Nvidia Following Guidance Cut", "NVDA")]
    [InlineData("Nvidia Spokesperson Says It Remains Committed Following News Of Startup CEO's Departure", "NVDA")]
    [InlineData("Nvidia's One Medical CEO Departs Amid Leadership Shift", "NVDA")]
    [InlineData("Nvidia CFO Restates Earlier Forecast Of A 5% Decline In Prices", "NVDA")]
    [InlineData("Nvidia Tops Q2 Estimates, Guides Q3 Adj. EPS Below Consensus", "NVDA")]
    [InlineData("YETI Prices 46,264,168 Common Shares Offering By Its Principal Stockholder At $44/Share", "YETI")]
    [InlineData("Delta rival United downgraded to Hold", "DAL,UAL")]
    [InlineData("Nvidia rival AMD downgraded to Hold", "NVDA,YETI")]
    [InlineData("UBS Downgrades ASM International to Neutral", "ASM")]
    [InlineData("Barclays Downgrades European Retail Sector", "CASY")]
    [InlineData("S&P Downgrades Nvidia Credit Rating", "NVDA")]
    [InlineData("YETI Cuts Stores and Ups Full-Year Guidance", "YETI")]
    [InlineData("YETI Guides Q4 EPS That Falls Short of Estimates", "YETI")]
    [InlineData("Nvidia Stock Falls After Lululemon Earnings Miss", "NVDA")]
    [InlineData("YETI Reduces Net Loss and Lifts Guidance", "YETI")]
    [InlineData("YETI Suspends Dividend and Boosts Guidance", "YETI")]
    [InlineData("YETI Lowers 2026 Net Loss Guidance", "YETI")]
    [InlineData("Nvidia Shares Move Lower After Seagate Lowers Guidance", "NVDA")]
    [InlineData("YETI Sees FY27 EPS Below Consensus, But Q2 Earnings Beat", "YETI")]
    [InlineData("YETI Guides Fiscal Second-Quarter Adjusted Earnings Per Share Below Estimates", "YETI")]
    [InlineData("YETI Announces Secondary Offering of BlackRock Stock", "YETI")]
    [InlineData("YETI Outlook Lowered to Negative by Moody's", "YETI")]
    [InlineData("FDA Places Warning Label on Pfizer's Gene Therapy", "SMMT")]
    [InlineData("YETI Faces Shareholder Investigation Following Guidance Cut", "YETI")]
    [InlineData("YETI to Cut 2026 Comp Guidance, RBC Says", "YETI")]
    [InlineData("YETI Cuts Costs and Maintains Guidance", "YETI")]
    [InlineData("Law Firms Initiate Investigations Following YETI Guidance Reduction", "YETI")]
    [InlineData("YETI Unveils Lower-Than-Expected First-Quarter Earnings Forecast", "YETI")]
    [InlineData("YETI CTO Jane Doe Files Plan to Sell 6,000 Shares", "YETI")]
    [InlineData("Summit Shares Rise Following Clinical Trial Failure of Rival", "SMMT")]
    [InlineData("FTC Orders Nvidia to Provide Information on Pricing", "NVDA")]
    [InlineData("YETI CEO Jane Doe Appointed Interim CEO of Casey's Fuel", "YETI")]
    [InlineData("KeyBanc Cautious On YETI's Future: Downgrades Shares", "KEY")]
    public void QuestionsClosingsOtherCompaniesAndUnclearNames_AreNotFlagged(string headline, string providerStock) => Assert.Empty(Find(headline, providerStock));

    [Fact]
    public async Task Flags_AreStoredOnce_GroupedByDay_AndOnlyCheckedKindsAreShown()
    {
        Save("1", "Stifel Downgrades Casey's General Stores to Hold", "SF");
        Save("2", "Baird Downgrades Casey's to Neutral", "CASY");
        Save("3", "Casey's CFO Resigns", "CASY");
        clock.Now = Start.AddSeconds(3);
        Assert.Equal(3, await flagger.CheckNextAsync(default));
        Assert.Equal(0, await flagger.CheckNextAsync(default));

        var answer = flagger.Read(["CASY", "SF"]);
        var story = Assert.Single(answer.Stories);
        Assert.Equal(new("CASY", BadNewsKind.Downgrade, false, "Stifel Downgrades Casey's General Stores to Hold", "Benzinga", Start.AddMinutes(-1), Start,
            Start.AddSeconds(3), IsLive: true, 2, new DateOnly(2026, 12, 30)), story);
        Assert.Contains(BadNewsKind.ExecutiveLeaves, answer.NotShown);
        Assert.Contains(store.ReadFlags(BadNewsRules.Version, ["CASY"], Start.AddDays(-1)), flag => flag.Kind == BadNewsKind.ExecutiveLeaves);

        // A restart continues where it stopped, a corrected headline takes the flag back, and after five trading days it no longer counts.
        using var restarted = FlaggerOf(new(settings.DatabasePath));
        Save("1", "Stifel Upgrades Casey's General Stores to Buy", "SF");
        Assert.Equal(1, await restarted.CheckNextAsync(default));
        Assert.Equal("Baird Downgrades Casey's to Neutral", Assert.Single(flagger.Read(["CASY"]).Stories).Headline);
        clock.Now = Start.AddDays(8);
        Assert.Empty(restarted.Read(["CASY"]).Stories);
    }

    [Fact]
    public async Task ARepeatedHeadline_KeepsTheFirstTime_AndEveryShareClassHasTheFlag()
    {
        Save("1", "Baird Downgrades Berkshire Hathaway to Neutral", "BRK-B", provider: "finviz");
        await flagger.CheckNextAsync(default);
        clock.Now = Start.AddHours(4);
        Save("1", "Baird Downgrades Berkshire Hathaway to Neutral", "GIS", provider: "finviz", isRefill: true);
        await flagger.CheckNextAsync(default);

        var stories = flagger.Read(["BRK.A", "BRK.B"]).Stories;
        Assert.Equal(["BRK.A", "BRK.B"], stories.Select(story => story.Symbol).Order());
        Assert.All(stories, story => Assert.Equal((Start, Start, true, 1), (story.ReceivedAtUtc, story.FlaggedAtUtc, story.IsLive, story.Headlines)));
    }

    [Fact]
    public async Task AShareSaleAnnouncedAndPricedTheNextDay_IsOneStory()
    {
        Save("1", "Casey's Announces Proposed Public Offering of Common Stock", "CASY");
        clock.Now = Start.AddDays(1);
        Save("2", "Casey's Prices $50 Million Public Offering", "CASY", published: clock.Now);
        await flagger.CheckNextAsync(default);
        Assert.Equal(2, Assert.Single(flagger.Read(["CASY"]).Stories).Headlines);
    }

    [Fact]
    public async Task AnEarningsMissWrittenAboutForDays_IsOneStory_ThatStartsWithTheFirstHeadline()
    {
        Save("1", "Casey's Q2 EPS $1.20 Misses $1.30 Estimate", "CASY");
        await flagger.CheckNextAsync(default);
        clock.Now = Start.AddDays(5);
        Save("2", "Casey's Shares Slide After Q2 Earnings Miss", "CASY", published: clock.Now);
        await flagger.CheckNextAsync(default);

        var story = Assert.Single(flagger.Read(["CASY"]).Stories);
        Assert.Equal((BadNewsKind.EarningsMiss, true, 2, Start, new DateOnly(2027, 1, 21)), (story.Kind, story.IsSerious, story.Headlines, story.ReceivedAtUtc, story.CountsUntil));

        // Weekly remarks do not go on for ever: after two weeks a headline starts a new event.
        clock.Now = Start.AddDays(11);
        Save("2b", "Casey's Stock Steadies After Earnings Miss", "CASY", published: clock.Now);
        clock.Now = Start.AddDays(16);
        Save("2c", "Casey's Reports Earnings Miss", "CASY", published: clock.Now);
        await flagger.CheckNextAsync(default);
        Assert.Equal([1, 3], flagger.Read(["CASY"]).Stories.Select(next => next.Headlines));

        // Weeks later it is another quarter's miss, with its own time.
        clock.Now = Start.AddDays(26);
        Save("3", "Casey's Q3 Earnings Miss Estimates", "CASY", published: clock.Now);
        await flagger.CheckNextAsync(default);
        Assert.Equal([clock.Now, Start.AddDays(16), Start], flagger.Read(["CASY"]).Stories.Select(next => next.ReceivedAtUtc));
    }

    [Fact]
    public async Task NewsThatWasNeverRead_IsNamed_SoItDoesNotLookLikeGoodNews()
    {
        store.Save("alpaca", new([], Start.AddDays(-20), Start), false, "");
        store.Save("finviz", new([], Start.AddDays(-1), Start), false, "");
        await flagger.CheckNextAsync(default);
        var answer = flagger.Read(["CASY"]);
        Assert.Equal("The alpaca news from 30 Sep 15:00 to 3 Dec 15:00 UTC was not read. The finviz news from 30 Sep 15:00 to 22 Dec 15:00 UTC was not read.", answer.MissingNews);
        var lines = BadNewsPresenter.Present("CASY", isHeld: true, answer, new Dictionary<BadNewsStory, PriceSinceNews>(), Start).Lines;
        Assert.Equal(["None of these found: guidance cut, earnings miss, share sale, downgrade", "Some news is missing", "Not checked here"], lines.Select(line => line.Title));
        Assert.Contains("60 trading days for share sale, 5 trading days for downgrade", lines[0].Detail);
    }

    [Fact]
    public async Task OlderNews_IsMarkedAsNotLive_AndTheSecsNoticeAboutUnreliableStatementsCounts()
    {
        Save("1", "Stifel Downgrades Casey's General Stores to Hold", "SF", isRefill: true);
        Save("2", "8-K - BERKSHIRE HATHAWAY INC (Filer)", "BRK-B", provider: "sec_edgar", summary: "Size: 200 KB Item 4.02: Non-Reliance on Previously Issued Financial Statements");
        Save("3", "8-K - NVIDIA CORP (Filer)", "NVDA", provider: "sec_edgar", summary: "Size: 200 KB Item 8.01: Other Events");
        await flagger.CheckNextAsync(default);

        Assert.False(Assert.Single(flagger.Read(["CASY"]).Stories).IsLive);
        Assert.Equal([("BRK.B", BadNewsKind.AccountingTrouble)], store.ReadFlags(BadNewsRules.Version, ["BRK.B", "NVDA"], Start.AddDays(-1)).Select(flag => (flag.Symbol, flag.Kind)));
    }

    [Fact]
    public async Task WithoutCompanyNames_NothingIsPassedOver_AndTheSecIsAskedOnceAMinute()
    {
        var works = secAnswer;
        secAnswer = () => new(HttpStatusCode.ServiceUnavailable);
        Save("1", "Stifel Downgrades Casey's General Stores to Hold", "SF");
        await Assert.ThrowsAsync<HttpRequestException>(() => flagger.CheckNextAsync(default));
        await Assert.ThrowsAsync<HttpRequestException>(() => flagger.CheckNextAsync(default));
        Assert.Equal(1, secRequests);
        Assert.NotNull(flagger.Read(["CASY"]).Problem);

        secAnswer = works;
        clock.Now += TimeSpan.FromMinutes(1);
        await flagger.CheckNextAsync(default);
        var answer = flagger.Read(["CASY"]);
        Assert.Single(answer.Stories);
        Assert.Null(answer.Problem);

        // A failed daily refresh keeps the older list.
        secAnswer = () => new(HttpStatusCode.ServiceUnavailable);
        clock.Now += TimeSpan.FromDays(2);
        Assert.Equal(23, (await companies.ReadTickersAsync(default)).Count);
        Assert.Equal(3, secRequests);
    }

    [Fact]
    public async Task TheNewestClearHeadline_MustBeAboutTheCompany_AndAFundsMayOnlyBeFiledUnderIt()
    {
        Scored("1", "Casey's General Stores raises annual outlook", "CASY", 0.9m, 300);
        Scored("2", "Casey's General Stores to present at a conference", "CASY", 0.05m, 60);
        Scored("3", "Stifel Downgrades Casey's General Stores to Hold", "CASY", -0.8m, 30);
        Scored("4", "Could Casey's General Stores fall further?", "CASY", -0.8m, 20);
        Scored("5", "Why chip stocks fell today", "SMH", -0.7m, 10);
        Scored("6", "Alphabet wins a large cloud contract", "GOOGL", 0.8m, 10);
        Scored("7", "KB Home wins an old contract", "KBH", 0.8m, 60 * 24 * 9);
        Scored("8", "YETI opens a store next year", "YETI", 0.8m, -60);
        await collector.StartAsync(default);
        await using (await StartAsync(settings.Pipe, app => NewsPipe.Map(app)))
        {
            using var client = new BeforeOpenClient(settings.Pipe, settings.Pipe + "-none", new(false, true), NullLogger<BeforeOpenClient>.Instance);
            while (!collector.StoreReady) await Task.Delay(20);
            var facts = await client.ReadAsync(["CASY", "GOOG", "KBH", "YETI", "NVDA"], ["SMH", "XLE"], default);
            Assert.Equal(["CASY: Casey's General Stores raises annual outlook 0.9", "GOOG: Alphabet wins a large cloud contract 0.8", "SMH: Why chip stocks fell today -0.7"],
                facts.Headlines!.Values.OrderBy(headline => headline.Symbol).Select(headline => String.Create(CultureInfo.InvariantCulture, $"{headline.Symbol}: {headline.Headline} {headline.Score}")));
            Assert.Contains("candle service is switched off", Assert.Single(facts.Problems));
        }

        using var alone = new BeforeOpenClient(settings.Pipe, settings.Pipe, new(true, true), NullLogger<BeforeOpenClient>.Instance);
        var missing = await alone.ReadAsync(["CASY"], [], default);
        Assert.Equal((null, null), (missing.Candles, missing.Headlines));
        Assert.All(missing.Problems, problem => Assert.Contains("did not answer", problem));
        Assert.Equal(2, missing.Problems.Count);

        void Scored(string id, string headline, string symbol, decimal score, int minutesAgo)
        {
            Save(id, headline, symbol, published: Start.AddMinutes(-minutesAgo));
            store.SaveScore(store.NewestSequence, score, "test", null, Start);
        }
    }

    [Fact]
    public async Task TheDesk_GetsFlagsOverThePipe_AndSaysWhenTheServiceDoesNotAnswer()
    {
        Save("1", "Stifel Downgrades Casey's General Stores to Hold", "SF");
        await flagger.CheckNextAsync(default);
        await collector.StartAsync(default);
        await using (await StartAsync(settings.Pipe, app => NewsPipe.Map(app)))
        {
            using var reader = Reader(settings.Pipe);
            while (!collector.StoreReady) await Task.Delay(20);
            var stock = Assert.Single(await reader.ReadAsync(["CASY", "SF"], new HashSet<string>(), default));
            Assert.Equal(("CASY", "Downgrade · 1 min", "warn"), (stock.Ticker, stock.Badges[0].Label, stock.Badges[0].Tone));
        }

        using var alone = Reader(settings.Pipe);
        var unchecked_ = Assert.Single(await alone.ReadAsync(["CASY", "SF"], new HashSet<string> { "CASY" }, default));
        Assert.Equal(["Bad news check incomplete"], unchecked_.Badges.Select(badge => badge.Label));
        using var off = new BadNewsReader(settings.Pipe, settings.Pipe, false, clock, NullLogger<BadNewsReader>.Instance);
        Assert.Empty(await off.ReadAsync(["CASY"], new HashSet<string> { "CASY" }, default));
    }

    [Theory]
    [InlineData("2026-12-23T14:26:00Z", 101, "a sale rule would sell now")]
    [InlineData("2026-12-23T14:26:00Z", 99, "a sale rule would not sell now")]
    [InlineData("2026-12-23T22:00:00Z", 101, "There is no finished candle of regular trading since the news yet")]
    [InlineData("2026-12-23T14:00:00Z", 101, "The price since the news is not known")]
    public async Task ForAHeldStock_ThePriceStartsWithTheFirstRegularTradingAfterTheNews(string known, int firstRegularPrice, string expected)
    {
        var story = new BadNewsStory("CASY", BadNewsKind.GuidanceCut, true, "Casey's cuts outlook", "Benzinga", Start, Start, DateTimeOffset.Parse(known), true, 1, new(2027, 1, 25));
        var asked = new List<string>();
        await using var service = await StartAsync(settings.Pipe, app =>
        {
            app.MapGet("/v1/bad-news", () => Results.Json(new BadNewsAnswer([story], [], null)));
            app.MapGet("/v1/bars/latest", (string timeframe) =>
            {
                lock (asked) asked.Add(timeframe);
                // One candle before the open, the first regular one at 09:30 New York, and the latest price of 100.
                return Results.Text("""{"stocks":{"CASY":{"late":false,"bars":[{"start":"2026-12-23T14:25:00Z","open":120,"close":120},{"start":"2026-12-23T14:30:00Z","open":FIRST,"close":100}]}}}"""
                    .Replace("FIRST", $"{firstRegularPrice}"));
            });
        });
        using var reader = Reader(settings.Pipe);
        async Task<PredictionLine> ReadAsync() => Assert.Single(await reader.ReadAsync(["CASY"], new HashSet<string> { "CASY" }, default)).Lines[0];
        Assert.Contains(expected, (await ReadAsync()).Trust);
        Assert.Contains("This flag sends no order.", (await ReadAsync()).Trust);
        // The first price is asked for only until it is known.
        Assert.Equal(expected.StartsWith('a') ? 1 : 2, asked.Count(timeframe => timeframe == "5m"));
    }

    [Theory]
    [InlineData(BadNewsKind.Downgrade, true, "because this kind is minor")]
    [InlineData(BadNewsKind.ShareSale, false, "recognised later than it came out")]
    [InlineData(BadNewsKind.ShareSale, true, "The price since the news is not known")]
    public void TheDesk_ExplainsWhyASaleRuleCannotOrWouldNotSell(BadNewsKind kind, bool isLive, string expected)
    {
        var story = new BadNewsStory("CASY", kind, kind.IsSerious(), "Headline", null, Start, Start, Start, isLive, 2, new(2026, 12, 30));
        var view = BadNewsPresenter.Present("CASY", isHeld: true, new([story], [BadNewsKind.GuidanceCut], null), new Dictionary<BadNewsStory, PriceSinceNews>(), Start.AddHours(3));
        Assert.Contains(expected, view.Lines[0].Trust);
        Assert.Contains("2 headlines", view.Lines[0].Detail);
        Assert.Contains("guidance cut", view.Lines[1].Detail);
        Assert.EndsWith("· 3 h", view.Badges[0].Label);
    }

    [Fact]
    public void OnlyTheNewsServiceAndTheDeskKnowTheFlags_SoTheyReachNoOrder()
    {
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        string[] allowed = ["TradingFlow.NewsService/", "TradingFlow.Tests/", "TradingFlow.Domain/News/BadNews.cs", "TradingFlow.Web/BadNewsEndpoints.cs", "TradingFlow.Web/DeskEndpoints.cs",
            "TradingFlow.Web/Services/BadNewsPresenter.cs", "TradingFlow.Web/Services/LocalServices/BadNewsReader.cs",
            // Shows only whether the check itself works.
            "TradingFlow.Web/Services/LocalServices/LocalServiceStatusReader.cs", "TradingFlow.Web/Services/RuntimeHostedServiceRegistration.cs"];
        var users = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).Select(path => (Path: path, Name: Path.GetRelativePath(source, path).Replace('\\', '/')))
            .Where(file => !file.Name.Contains("/obj/") && !file.Name.Contains("/bin/") && !allowed.Any(file.Name.StartsWith) && File.ReadAllText(file.Path).Contains("BadNews")).Select(file => file.Name);
        Assert.True(File.Exists(Path.Combine(source, allowed[2])));
        Assert.Empty(users);
    }

    // Finds the bad news of one headline as "STOCK Kind".
    private IEnumerable<string> Find(string headline, string providerStock)
    {
        var names = companies.ReadNamesAsync(default).GetAwaiter().GetResult();
        var stocks = providerStock.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(names.MainTickerOf).ToArray();
        return BadNewsRules.Find(headline, stocks, names).Select(finding => $"{finding.Symbol} {finding.Kind}");
    }

    private void Save(string id, string headline, string symbol, string provider = "alpaca", string? summary = null, bool isRefill = false, DateTimeOffset? published = null) => store.Save(provider,
        new([new(new NewsArticle(provider, id, headline, published ?? Start.AddMinutes(-1), [symbol], summary, Source: "Benzinga"), clock.Now)], null, null), isRefill, "");

    private BadNewsFlagger FlaggerOf(ArticleStore articles) => new(articles, collector, companies, clock, NullLogger<BadNewsFlagger>.Instance);

    private BadNewsReader Reader(string pipe) => new(pipe, pipe, true, clock, NullLogger<BadNewsReader>.Instance);

    // Runs requests on a pipe of this test's own.
    private async Task<WebApplication> StartAsync(string pipe, Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipe));
        builder.Services.AddSingleton(store).AddSingleton(collector).AddSingleton(flagger).AddSingleton(settings).AddSingleton(new StockHeadlines(store, collector, companies, clock, NullLogger<StockHeadlines>.Instance));
        builder.Services.AddSingleton(new NewsPipe(store, collector, null!, clock, Moq.Mock.Of<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()));
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        // Gives the present answer whatever was asked.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer());
    }
}
