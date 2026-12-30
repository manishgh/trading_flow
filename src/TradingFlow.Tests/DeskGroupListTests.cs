using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Data.Wishlists;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.LocalServices;
using TradingFlow.Web.Services.Signals;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Tests;

/// <summary>The desk's short group list, its order, and that its stocks are collected without anyone opening it.</summary>
public sealed partial class DeskGroupListTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-29T15:00:00Z");
    private static readonly string[] SwingScreens = ["Bollinger - near 20-day high (long)", "Bollinger - near 20-day low (short)", "Minervini - price trend", "Minervini - growing companies",
        "Calm breakout - quiet near the high (long)", "Parabolic - up over 20% in a week, above 15 dollars (short)", "O'Neil - growing companies", "O'Neil - near breakout",
        "Rubber band - below the 20-day average (long)", "21-EMA - close to the 20-day average (long)"];

    [Fact]
    public async Task TheShortList_HasTenEntries_AndHidesNothingForGood()
    {
        await using var desk = await Desk.CreateAsync();
        var catalog = await desk.Sources.CatalogAsync(default);
        Assert.Equal(["Market Predictor", "long", "volatile", "Swing 1 · Bollinger squeeze", "Swing 2 · Minervini", "Swing 3 · Calm breakout and parabolic short", "Swing 4 · O'Neil",
            "Swing 5 · Rubber band and 21-EMA", "Intraday 1 · Opening range", "Intraday 2 · Busiest stocks"],
            catalog.Where(source => source.IsOnShortList).Select(source => source.Name));
        Assert.Contains(catalog, source => source.Key == "all" && !source.IsOnShortList);
        Assert.Equal(SwingScreens.Order(), catalog.Where(source => source.Key.StartsWith("saved:")).Select(source => source.Name).Order());
        Assert.Equal(catalog.Count, catalog.Select(source => source.Key).Distinct().Count());
    }

    [Fact]
    public async Task Entries_JoinTheirLists_AndMarkEachStock()
    {
        await using var desk = await Desk.CreateAsync();
        desk.Screens["Bollinger - near 20-day high (long)"] = ["AAPL", "NVDA"];
        desk.Screens["Bollinger - near 20-day low (short)"] = ["NVDA", "NKE"];
        desk.Screens["Minervini - price trend"] = ["TSLA"];
        desk.Predictor.Shortlists["midcap_liquid"] = ["CROX", "NVDA"];
        desk.SpPicks = ["NVDA", "BRK-B"];

        var swing = await desk.Sources.ResolveAsync("group:bollinger-squeeze", default);
        Assert.Null(swing.Error);
        Assert.Equal(["AAPL: long", "NVDA: long, short", "NKE: short"], swing.AllMembers.Select(Marks));
        Assert.Equal(3, swing.TotalCount);
        Assert.Equal(SwingScreens[..2], (await desk.Sources.ScreensOfGroupAsync("group:bollinger-squeeze", default)).Select(screen => screen.Name));
        Assert.Equal(["QQQ", "TQQQ"], (await desk.Sources.ResolveAsync("group:opening-range", default)).AllSymbols);

        // The combined entry has every stock once, also the operator's groups, but not Market Predictor's.
        var busiest = await desk.Sources.ResolveAsync("group:busiest", default);
        Assert.Equal(["AAPL", "BRK.B", "GLD", "MU", "NKE", "NVDA", "QQQ", "SLV", "TQQQ", "TSLA", "USO"], busiest.AllSymbols.Order(StringComparer.Ordinal));

        // The mid-cap list comes with its ranks; S&P 500 picks are found among the known stocks and keep the site's spelling.
        var predictor = await desk.Sources.ResolveAsync("group:market-predictor", default);
        Assert.Null(predictor.Error);
        Assert.Equal(["CROX: Mid-cap", "NVDA: Mid-cap, S&P 500", "BRK.B: S&P 500"], predictor.AllMembers.Select(Marks));

        static string Marks(DeskMembership member) => $"{member.Symbol}: {String.Join(", ", member.Tags)}";
    }

    [Fact]
    public async Task AnUnreadablePart_IsNamed_AndTheOtherStocksStay()
    {
        await using var desk = await Desk.CreateAsync();
        desk.Screens["Bollinger - near 20-day high (long)"] = ["AAPL"];
        desk.Screens["Bollinger - near 20-day low (short)"] = null;
        var swing = await desk.Sources.ResolveAsync("group:bollinger-squeeze", default);
        Assert.Contains("not saved", swing.Error);
        Assert.Equal(["AAPL"], swing.AllSymbols);

        // A joined list without an error would end the collection of the picks it cannot see.
        var predictor = await desk.Sources.ResolveAsync("group:market-predictor", default);
        Assert.Contains("these saved lists could not be read: Bollinger - near 20-day low (short)", predictor.Error);
        desk.Screens["Bollinger - near 20-day low (short)"] = [];
        desk.ForgetLists();
        Assert.Null((await desk.Sources.ResolveAsync("group:market-predictor", default)).Error);
        desk.SpPicks = null;
        desk.ForgetLists();
        desk.Clock.Now = Now.AddMinutes(10);
        Assert.Contains("No snapshot tonight.", (await desk.Sources.ResolveAsync("group:market-predictor", default)).Error);

        await desk.Presets.DeleteAsync((await desk.Presets.ListAsync(ScreenerScope.Swing, default)).Single(screen => screen.Name == SwingScreens[2]).Id, default);
        Assert.Contains("\"Minervini - price trend\" no longer exists", (await desk.Sources.ResolveAsync("group:minervini", default)).Error);
    }

    [Fact]
    public async Task ShortListStocks_AreCollectedWithoutOpeningAList()
    {
        await using var desk = await Desk.CreateAsync();
        desk.Screens["Minervini - price trend"] = ["TSLA"];
        desk.Screens["Bollinger - near 20-day low (short)"] = null;
        desk.Predictor.Shortlists["midcap_liquid"] = ["CROX"];
        var lists = new Dictionary<string, string[]>();
        var service = new Mock<IStockListClient>();
        service.Setup(client => client.ReadListsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new Dictionary<string, string[]>(lists));
        service.Setup(client => client.SaveListAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((string name, IReadOnlyCollection<string> symbols, CancellationToken _) => lists[name] = [.. symbols]).Returns(Task.CompletedTask);
        using var sender = new StockListSender(desk.Sources, desk.Account.Object, service.Object, new("candle", IsOn: true), NullLogger<StockListSender>.Instance);

        Assert.Null(await sender.UpdateAsync(default));
        Assert.Equal(["TSLA"], lists["group:minervini"]);
        Assert.Equal(["CROX"], lists["group:market-predictor"]);
        Assert.Equal(["QQQ", "TQQQ"], lists["group:opening-range"]);
        Assert.DoesNotContain("group:bollinger-squeeze", lists.Keys);
        Assert.DoesNotContain("all", lists.Keys);

        // The next night's stocks replace the old ones. An incomplete entry adds its new stocks and keeps the ones it may only be missing.
        desk.Screens["Minervini - price trend"] = ["CRWD"];
        desk.Screens["Bollinger - near 20-day high (long)"] = ["AAPL"];
        lists["group:bollinger-squeeze"] = ["NKE"];
        desk.ForgetLists();
        Assert.Null(await sender.UpdateAsync(default));
        Assert.Equal(["CRWD"], lists["group:minervini"]);
        Assert.Equal(["AAPL", "NKE"], lists["group:bollinger-squeeze"].Order());
    }

    [Fact]
    public async Task TheWholeListIsSorted_HeldStocksComeFirst_AndPagesKeepTheirStocks()
    {
        await using var desk = await Desk.CreateAsync();
        // 60 stocks fill two pages. S59 trades most against its normal day; the held stock is on no list.
        var symbols = Enumerable.Range(0, 60).Select(number => $"S{number:00}").ToArray();
        desk.Holdings = [new DeskHolding("ABNB", 15, null, null, null, null)];
        foreach (var symbol in symbols) desk.Volumes[symbol] = Int32.Parse(symbol[1..]);
        desk.Volumes["ABNB"] = 1;
        var list = DeskSources.Window(new("saved:1", "Test", "", ""), symbols.Select(symbol => new DeskMembership(symbol, null, [])).ToArray(), 60, null, null, 0, "");
        var view = new DeskListView(Guid.NewGuid(), DeskStockOrder.Busiest, 0, "");

        var first = await desk.Order.ArrangeAsync(list, view, addHeld: true, default);
        Assert.Equal(["ABNB", "S59", "S58"], first.Members.Take(3).Select(member => member.Symbol));
        Assert.Equal(["held"], first.Members[0].Tags);
        Assert.Equal((61, 2, 50), (first.TotalCount, first.PageCount, first.Members.Count));

        // S00 becomes the busiest. It stays on page two of this view, first there, and leads after sorting again.
        desk.Volumes["S00"] = 1000;
        desk.Clock.Now = Now.AddSeconds(31);
        var second = await desk.Order.ArrangeAsync(list, view with { Page = 1 }, addHeld: true, default);
        Assert.Equal("S00", second.Members[0].Symbol);
        Assert.Equal(first.SortedAtUtc, second.SortedAtUtc);
        var again = await desk.Order.ArrangeAsync(list, view with { ViewId = Guid.NewGuid() }, addHeld: true, default);
        Assert.Equal(["ABNB", "S00", "S59"], again.Members.Take(3).Select(member => member.Symbol));

        // A stock bought while the list is open leads at once, with the group it belongs to.
        desk.Holdings = [new DeskHolding("BRK.B", 3, null, null, null, null)];
        var groupId = Guid.NewGuid();
        var bought = await desk.Order.ArrangeAsync(list with { Followed = [new("BRK.B", null, [new(groupId, "long", false)])] }, view, addHeld: true, default);
        Assert.Equal(("BRK.B", groupId), (bought.Members[0].Symbol, bought.Members[0].Wishlists.Single().Id));
        // Finviz writes the same share class differently; it stays one row.
        var finviz = await desk.Order.ArrangeAsync(DeskSources.Window(list.Source, [new("S01", null, []), new("BRK-B", null, [])], 2, null, null, 0, ""), view with { ViewId = Guid.NewGuid() }, addHeld: true, default);
        Assert.Equal(["BRK-B", "S01"], finviz.AllSymbols);

        // An unreadable account adds nobody; a frozen reviewed list never gets a held stock.
        Assert.DoesNotContain((await desk.Order.ArrangeAsync(list, view, addHeld: false, default)).AllSymbols, symbol => symbol == "ABNB");
        desk.Holdings = null;
        Assert.DoesNotContain((await desk.Order.ArrangeAsync(list, view, addHeld: true, default)).AllSymbols, symbol => symbol == "ABNB");
    }

    // CROX, 30 December 2026 before the open: the middle of 134.69 and 169.01 was 7.7% above the close, although the last trade was near it.
    [Fact]
    public async Task ALargeMove_ComesFromTheLastTrade_WhenBidAndAskAreFarApart()
    {
        await using var desk = await Desk.CreateAsync();
        desk.Yesterday.UnionWith(["CROX", "FTNT", "XMTR"]);
        desk.Quotes["CROX"] = (9m, 13m);
        desk.Trades["CROX"] = 10.01m;
        desk.Quotes["FTNT"] = (10.40m, 10.42m);
        desk.Trades["FTNT"] = 30m;
        desk.Quotes["XMTR"] = (5m, 20m);
        var list = DeskSources.Window(new("saved:1", "Test", "", ""), [new("XMTR", null, []), new("CROX", null, []), new("FTNT", null, [])], 3, null, null, 0, "");

        // Without a last trade XMTR's move is not known, so it comes last.
        var sorted = await desk.Order.ArrangeAsync(list, new DeskListView(Guid.NewGuid(), "change", 0, ""), addHeld: true, default);
        Assert.Equal(["FTNT", "CROX", "XMTR"], sorted.AllSymbols);
    }

    [Fact]
    public async Task AFailedReadLeavesTheListAsItIs_AndIsSortedOnceItWorks()
    {
        await using var desk = await Desk.CreateAsync();
        desk.Volumes["AAPL"] = 5;
        desk.Volumes["TSLA"] = 50;
        var list = DeskSources.Window(new("saved:1", "Test", "", ""), [new("AAPL", null, []), new("TSLA", null, [])], 2, null, null, 0, "");
        var view = new DeskListView(Guid.NewGuid(), "volume", 0, "");
        desk.QuotesTimeOut = true;
        Assert.Equal(["AAPL", "TSLA"], (await desk.Order.ArrangeAsync(list, view, addHeld: true, default)).AllSymbols);
        // Alpaca's refusal arrives as an empty answer, not as an error.
        desk.QuotesTimeOut = false;
        desk.QuotesRefused = true;
        desk.Clock.Now = Now.AddSeconds(31);
        Assert.Equal(["AAPL", "TSLA"], (await desk.Order.ArrangeAsync(list, view, addHeld: true, default)).AllSymbols);
        desk.QuotesRefused = false;
        desk.Clock.Now = Now.AddSeconds(62);
        Assert.Equal(["TSLA", "AAPL"], (await desk.Order.ArrangeAsync(list, view, addHeld: true, default)).AllSymbols);

        // Before a stock's first trade of the day its last volume is yesterday's, which counts as nothing.
        desk.Yesterday.Add("TSLA");
        desk.Clock.Now = Now.AddSeconds(93);
        Assert.Equal(["AAPL", "TSLA"], (await desk.Order.ArrangeAsync(list, view with { ViewId = Guid.NewGuid() }, addHeld: true, default)).AllSymbols);
    }

    [Fact]
    public void VolumeIsComparedWithTheUsualDay_AndUnknownWithoutOne()
    {
        var today = new AlpacaSessionVolume("MU", 340m, Now, new(2026, 12, 29), Now, "sip");
        Assert.Equal(0.34m, DeskStockOrder.VolumeAgainstNormal(today, Daily("MU", 1000m)));
        Assert.Null(DeskStockOrder.VolumeAgainstNormal(null, Daily("MU", 1000m)));
        Assert.Null(DeskStockOrder.VolumeAgainstNormal(today, Daily("MU", null)));
        Assert.Equal(DeskStockOrder.Busiest, DeskStockOrder.KnownSort("held"));
    }

    [Fact]
    public async Task AnOrderMadeWhileNewsAndCandlesAreMissing_IsMadeAgain_AndEveryOrderEndsBeforeTheFirstTrades()
    {
        await using var desk = await Desk.CreateAsync();
        var list = DeskSources.Window(new("saved:1", "Test", "", ""), [new("MU", null, []), new("TSLA", null, [])], 2, null, null, 0, "");
        var morning = new DeskListView(Guid.NewGuid(), DeskStockOrder.BeforeOpen, 0, "");
        var first = await desk.Order.ArrangeAsync(list, morning, addHeld: true, default);
        desk.Clock.Now = Now.AddSeconds(31);
        Assert.Equal(desk.Clock.Now, (await desk.Order.ArrangeAsync(list, morning, addHeld: true, default)).SortedAtUtc);
        Assert.Equal(Now, first.SortedAtUtc);

        Assert.Equal(new DateOnly(2026, 12, 29), DeskStockOrder.MarketDay(DateTimeOffset.Parse("2026-12-30T08:59:59Z")));
        Assert.Equal(new DateOnly(2026, 12, 30), DeskStockOrder.MarketDay(DateTimeOffset.Parse("2026-12-30T09:00:00Z")));

        // 03:50 and 04:00 New York.
        var alphabet = new DeskListView(Guid.NewGuid(), "symbol", 0, "");
        desk.Clock.Now = DateTimeOffset.Parse("2026-12-30T08:50:00Z");
        var night = await desk.Order.ArrangeAsync(list, alphabet, addHeld: true, default);
        desk.Clock.Now = desk.Clock.Now.AddMinutes(5);
        Assert.Equal(night.SortedAtUtc, (await desk.Order.ArrangeAsync(list, alphabet, addHeld: true, default)).SortedAtUtc);
        desk.Clock.Now = desk.Clock.Now.AddMinutes(5);
        Assert.NotEqual(night.SortedAtUtc, (await desk.Order.ArrangeAsync(list, alphabet, addHeld: true, default)).SortedAtUtc);
    }

    // One completed day whose usual volume is given.
    private static IndicatorSnapshot Daily(string symbol, decimal? usual) =>
        new(symbol, Now.AddDays(-1), "1d", 10m, 900m, null, null, null, null, null, null, null, null, null, null, null, null, null, CumulativeSameTimeMedianVolume: usual);

    /// <summary>The desk with the project's own short list, two stock groups and stand-ins for Finviz, Alpaca and Market Predictor.</summary>
    private sealed class Desk : HttpMessageHandler, IHttpClientFactory, IAsyncDisposable, Microsoft.Extensions.Internal.ISystemClock
    {
        // Kept orders and values expire by the test's clock.
        private Desk() => orders = new(new MemoryCacheOptions { Clock = this });

        public DateTimeOffset UtcNow => Clock.Now;

        private readonly CandidateWorkflowTestDatabase db = new();
        private readonly MemoryCache lists = new(new MemoryCacheOptions());
        private readonly MemoryCache orders;
        // Both services are switched off.
        private readonly BeforeOpenClient services = new("unused", "unused", new(false, false), NullLogger<BeforeOpenClient>.Instance);

        public Dictionary<string, string[]?> Screens { get; } = SwingScreens.ToDictionary(name => name, _ => (string[]?)[]);

        public Dictionary<string, decimal> Volumes { get; } = [];

        public Dictionary<string, (decimal Bid, decimal Ask)> Quotes { get; } = [];

        /// <summary>The price of each stock's last trade.</summary>
        public Dictionary<string, decimal> Trades { get; } = [];

        public FakeMarketPredictor Predictor { get; } = new();

        /// <summary>Ranked picks, or null when Market Predictor has no S&P 500 result that night.</summary>
        public string[]? SpPicks { get; set; } = [];

        /// <summary>Stocks whose last trade was the day before.</summary>
        public HashSet<string> Yesterday { get; } = [];

        public bool QuotesTimeOut { get; set; }

        public bool QuotesRefused { get; set; }

        public DeskHolding[]? Holdings { get; set; } = [];

        /// <summary>When the evening lists were saved.</summary>
        public DateTimeOffset SavedAt { get; set; } = Now;

        public SignalFactReader Facts { get; private set; } = null!;

        public CandidateWorkflowTestClock Clock { get; } = new(Now);

        public Mock<IDeskAccountReader> Account { get; } = new();

        public ScreenerPresetService Presets { get; private set; } = null!;

        public DeskSources Sources { get; private set; } = null!;

        public DeskStockOrder Order { get; private set; } = null!;

        public static async Task<Desk> CreateAsync()
        {
            var desk = new Desk();
            await desk.db.InitializeAsync();
            desk.Presets = new ScreenerPresetService(desk.db, TimeProvider.System);
            var groups = new SqliteWishlistRepository(desk.db);
            foreach (var (name, stock) in new[] { ("volatile", "MU"), ("long", "BRK.B") })
                await groups.SaveAsync(new Wishlist { Name = name, Items = [new() { Ticker = stock, Active = true }] }, default);
            foreach (var name in SwingScreens) await desk.Presets.SaveAsync(name, ScreenerScope.Swing, "f" + Array.IndexOf(SwingScreens, name), default);
            var finviz = new Mock<IScreenerSnapshotSource>();
            finviz.Setup(source => source.PreviewAsync(It.IsAny<string>(), ScreenerScope.Swing, null, It.IsAny<CancellationToken>())).ReturnsAsync((string query, ScreenerScope _, string? _, CancellationToken _) =>
                desk.Screens[SwingScreens[query[^1] - '0']] is { } stocks
                    ? new ScreenerSyncResult(ScreenerScope.Swing, "", query, stocks, [], desk.SavedAt, null, null) { AllSymbols = stocks, TotalCount = stocks.Length }
                    : ScreenerSyncResult.Failed(ScreenerScope.Swing, "", query, "not saved") with { Notice = "The list was not saved." });
            desk.Account.Setup(reader => reader.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new DeskAccount(desk.Holdings is not null, "", Now, desk.Holdings ?? []));
            var predictor = new MarketPredictorHttpClient(new HttpClient(new Predictions(desk) { InnerHandler = desk.Predictor }) { BaseAddress = new("http://predictor.test/") },
                new MarketPredictorOptions(new("http://predictor.test/"), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(15), "test-token"), desk.Clock, NullLogger<MarketPredictorHttpClient>.Instance);
            var shortList = DeskGroupList.Load(Path.Combine(TestRepository.FindRoot(), DeskGroupList.RelativePath));
            desk.Sources = new DeskSources(desk.db, groups, desk.Presets, finviz.Object, desk.lists, marketPredictor: predictor, shortList: shortList);
            var daily = new Mock<IDailyObservationService>();
            daily.Setup(service => service.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string symbol, CancellationToken _) => new DailyObservationResult("ready", "", Daily(symbol, 100m)));
            var quotes = new AlpacaQuoteService(new AlpacaCredentialProvider(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Alpaca:KeyId"] = "fixture", ["Alpaca:SecretKey"] = "fixture" }).Build()), desk, NullLogger<AlpacaQuoteService>.Instance, clock: desk.Clock);
            var funds = SectorFundList.Load(Path.Combine(TestRepository.FindRoot(), SectorFundList.RelativePath));
            var morning = new MorningReader(desk.services, desk.Sources, funds, quotes, desk.orders, desk.Clock, NullLogger<MorningReader>.Instance);
            desk.Facts = new SignalFactReader(quotes, morning, desk.Clock, NullLogger<SignalFactReader>.Instance);
            desk.Order = new DeskStockOrder(desk.Account.Object, quotes, daily.Object, null!, morning, desk.orders, desk.Clock, NullLogger<DeskStockOrder>.Instance);
            return desk;
        }

        // The minute after which saved lists are read again.
        public void ForgetLists() => lists.Clear();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("https://data.alpaca.markets") };

        // Alpaca's snapshot with today's volume and the last trade of each asked stock, or its newest quotes.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (QuotesTimeOut) throw new TaskCanceledException("Alpaca did not answer in time.");
            if (QuotesRefused) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("") });
            var asked = Uri.UnescapeDataString(request.RequestUri!.Query.TrimStart('?').Split('&').Single(part => part.StartsWith("symbols="))[8..]).Split(',');
            if (request.RequestUri.AbsolutePath.EndsWith("quotes/latest", StringComparison.Ordinal))
            {
                var quotes = new JsonObject(asked.Where(Quotes.ContainsKey).Select(symbol => KeyValuePair.Create(symbol, (JsonNode?)new JsonObject { ["bp"] = Quotes[symbol].Bid, ["ap"] = Quotes[symbol].Ask, ["t"] = Clock.Now })));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["quotes"] = quotes }.ToJsonString()) });
            }

            var body = new JsonObject(asked.Select(symbol => KeyValuePair.Create(symbol, (JsonNode?)new JsonObject
                { ["latestTrade"] = Trades.TryGetValue(symbol, out var trade) ? new JsonObject { ["p"] = trade, ["t"] = Clock.Now } : null, ["dailyBar"] = new JsonObject { ["t"] = Yesterday.Contains(symbol) ? "2026-12-28T05:00:00Z" : "2026-12-29T05:00:00Z", ["c"] = 10, ["v"] = Volumes.GetValueOrDefault(symbol) } })));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) });
        }

        public async ValueTask DisposeAsync()
        {
            lists.Dispose();
            orders.Dispose();
            services.Dispose();
            await db.DisposeAsync();
        }

        /// <summary>Answers Market Predictor's per-stock predictions; every other request goes to the shared stand-in.</summary>
        private sealed class Predictions(Desk desk) : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/v1/research/predictions/models")
                    return Json(new JsonObject { ["research_only"] = true, ["actionable"] = false, ["models"] = new JsonArray(new[] { "midcap", "sp500", "earnings", "general" }
                        .Select(name => (JsonNode)new JsonObject { ["model"] = name, ["trust"] = "trust" }).ToArray()) });
                if (path != "/v1/research/predictions") return await base.SendAsync(request, cancellationToken);
                var source = """{"decision_date":"2026-12-28","next_session":"2026-12-29","is_latest_session":true,"problem":null}""";
                var asked = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["tickers"]!.AsArray().Select(ticker => ticker!.GetValue<string>());
                return Json(new JsonObject
                {
                    ["research_only"] = true, ["actionable"] = false,
                    ["sources"] = new JsonObject { ["midcap_and_sp500"] = JsonNode.Parse(source), ["earnings_and_general"] = JsonNode.Parse(source) },
                    ["predictions"] = new JsonArray(asked.Select(Stock).ToArray())
                });
            }

            // A stock that is one of the S&P 500 picks, or covered by no model.
            private JsonNode Stock(string ticker)
            {
                static JsonNode None() => new JsonObject { ["status"] = "not_covered", ["reason"] = "Not in this list." };
                if (desk.SpPicks is null)
                    return new JsonObject { ["ticker"] = ticker, ["midcap"] = None(), ["earnings"] = None(), ["general"] = None(), ["sp500"] = new JsonObject { ["status"] = "unavailable", ["reason"] = "No snapshot tonight." } };
                var rank = Array.IndexOf(desk.SpPicks, ticker) + 1;
                return new JsonObject
                {
                    ["ticker"] = ticker, ["midcap"] = None(), ["earnings"] = None(), ["general"] = None(),
                    ["sp500"] = rank == 0 ? None() : new JsonObject { ["status"] = "predicted", ["rank"] = rank, ["companies_ranked"] = 174, ["rule"] = "may_buy", ["explanation"] = "Strong.", ["picked"] = true, ["scored_ticker"] = ticker }
                };
            }

            private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
