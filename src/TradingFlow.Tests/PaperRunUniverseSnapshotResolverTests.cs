using Moq;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Tests;

public sealed class PaperRunUniverseSnapshotResolverTests
{
    [Fact]
    public async Task ResolveAsync_ScreenerOnly_FreezesNormalizedSymbolsAndProvenance()
    {
        var repoRoot = TestRepository.FindRoot();
        var resolvedAt = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screener
            .Setup(source => source.PreviewAsync(
                "large movers",
                ScreenerScope.Swing,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScreenerSyncResult(
                ScreenerScope.Swing,
                "large movers",
                "f=cap_large,sh_relvol_o2",
                [" nvda ", "MU", "NVDA"],
                ["NVDA", "MU"],
                resolvedAt,
                "2026-08-27",
                null));
        var resolver = CreateResolver(screener.Object);

        var snapshot = await resolver.ResolveAsync(
            [],
            includeSelectedTickers: false,
            selectedTickerSource: "wishlist",
            screenerInput: "large movers",
            includeScreener: true,
            wishlistId: null,
            strategyPath: Path.Combine(
                repoRoot,
                "src",
                "TradingFlow.Tests", "Fixtures", "Strategies",
                "daily-trailing-swing.fixture.yaml"),
            CancellationToken.None);

        Assert.Equal(["MU", "NVDA"], snapshot.Tickers);
        Assert.Empty(snapshot.SelectedSourceTickers);
        Assert.Equal(["MU", "NVDA"], snapshot.ScreenerTickers);
        Assert.Equal("finviz", snapshot.Source);
        Assert.Equal("f=cap_large,sh_relvol_o2", snapshot.ScreenerQuery);
        Assert.Equal(resolvedAt, snapshot.ResolvedAtUtc);
        screener.VerifyAll();
    }

    [Fact]
    public async Task ResolveAsync_WishlistAndSwingScreen_DeduplicatesTheFrozenUnion()
    {
        var repoRoot = TestRepository.FindRoot();
        var wishlistId = Guid.NewGuid();
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screener
            .Setup(source => source.PreviewAsync(
                "swing leaders",
                ScreenerScope.Swing,
                wishlistId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScreenerSyncResult(
                ScreenerScope.Swing,
                "swing leaders",
                "f=cap_large,ta_sma20_pa",
                ["MSFT", "MU"],
                ["MSFT"],
                DateTimeOffset.UtcNow,
                null,
                null));
        var resolver = CreateResolver(screener.Object);

        var snapshot = await resolver.ResolveAsync(
            ["mu", "NVDA"],
            includeSelectedTickers: true,
            selectedTickerSource: "wishlist",
            screenerInput: "swing leaders",
            includeScreener: true,
            wishlistId,
            strategyPath: Path.Combine(
                repoRoot,
                "src",
                "TradingFlow.Tests", "Fixtures", "Strategies",
                "daily-trailing-swing.fixture.yaml"),
            CancellationToken.None);

        Assert.Equal(["MSFT", "MU", "NVDA"], snapshot.Tickers);
        Assert.Equal(["MU", "NVDA"], snapshot.SelectedSourceTickers);
        Assert.Equal(["MSFT", "MU"], snapshot.ScreenerTickers);
        Assert.Equal("wishlist+finviz", snapshot.Source);
        screener.VerifyAll();
    }

    [Fact]
    public async Task ResolveAsync_FailedScreen_RejectsBeforeRunArtifactCreation()
    {
        var repoRoot = TestRepository.FindRoot();
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screener
            .Setup(source => source.PreviewAsync(
                "bad screen",
                ScreenerScope.Swing,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ScreenerSyncResult.Failed(
                ScreenerScope.Swing,
                "bad screen",
                String.Empty,
                "Finviz read failed: timeout"));
        var resolver = CreateResolver(screener.Object);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(
            [],
            includeSelectedTickers: false,
            selectedTickerSource: "ephemeral",
            screenerInput: "bad screen",
            includeScreener: true,
            wishlistId: null,
            strategyPath: Path.Combine(
                repoRoot,
                "src",
                "TradingFlow.Tests", "Fixtures", "Strategies",
                "daily-trailing-swing.fixture.yaml"),
            CancellationToken.None));

        Assert.Equal("Finviz read failed: timeout", exception.Message);
        screener.VerifyAll();
    }

    [Fact]
    public async Task AttachMarketPredictorEod_UnionsFeedsWithProvenance_AndRecordsDirectionalLandminesWithoutChangingTickers()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["NVDA", "AAPL"];
        fake.Shortlists["midcap_liquid"] = ["CRWD"];
        fake.Cohorts["sp500"] = new()
        {
            ["NVDA"] = new(),
            ["AAPL"] = new(Action: "AVOID_OVERNIGHT_BINARY", OvernightBinary: true, EarningsDate: "2026-12-10"),
            ["MSFT"] = new(Action: "VETO_HIGH_DTC", DaysToCover: 12m, DtcVeto: true),
            ["TSLA"] = new(Action: "VETO_NEGATIVE_CATALYST", DaysToCover: 16m, DtcVeto: true, CatalystState: "NEGATIVE_VETO")
        };
        fake.Cohorts["midcap_liquid"] = new() { ["CRWD"] = new(DaysToCover: null) };
        var snapshot = FinvizSnapshot("MSFT", "NVDA", "TSLA", "ZZZZ");

        var result = await CreateResolver(fake).AttachMarketPredictorEodAsync(snapshot, ["sp500", "midcap_liquid"], 10, CancellationToken.None);

        Assert.Equal(snapshot.Tickers, result.Tickers);
        Assert.Equal(["AAPL", "CRWD", "NVDA"], result.MarketPredictorTickers);
        Assert.Equal(["AAPL", "CRWD", "MSFT", "NVDA", "TSLA", "ZZZZ"], result.EodUnionTickers);
        Assert.Equal("both", result.DiscoveryProvenance["NVDA"]);
        Assert.Equal("market_predictor", result.DiscoveryProvenance["AAPL"]);
        Assert.Equal("market_predictor", result.DiscoveryProvenance["CRWD"]);
        Assert.Equal("finviz_elite", result.DiscoveryProvenance["MSFT"]);
        Assert.Equal("finviz_elite", result.DiscoveryProvenance["ZZZZ"]);
        Assert.Equal(["AAPL", "MSFT", "TSLA"], result.VetoedLongTickers);
        Assert.Equal(["AAPL", "TSLA"], result.VetoedShortTickers);
        var tsla = result.LandmineAudit.Single(item => item.Ticker == "TSLA");
        Assert.Equal(["VETO_NEGATIVE_CATALYST", "VETO_HIGH_DTC"], tsla.LongVetoes);
        Assert.Equal(["VETO_SHORT_SQUEEZE_DTC"], tsla.ShortVetoes);
        Assert.Empty(result.LandmineAudit.Single(item => item.Ticker == "MSFT").ShortVetoes);
        var crwd = result.LandmineAudit.Single(item => item.Ticker == "CRWD");
        Assert.Equal(("monitored", "midcap_liquid"), (crwd.Status, crwd.Cohort));
        Assert.Contains("finra_days_to_cover", crwd.MissingFields);
        var unknown = result.LandmineAudit.Single(item => item.Ticker == "ZZZZ");
        Assert.Equal("out_of_universe", unknown.Status);
        Assert.Empty(unknown.LongVetoes);
        Assert.Equal("available", result.MarketPredictorFeed!.Status);
        Assert.Equal(FakeMarketPredictor.SnapshotSha, result.MarketPredictorFeed.MonitorSnapshotSha256);
        Assert.All(result.MarketPredictorFeed.Cohorts, feed => Assert.Equal("2026-12-09", feed.DecisionDate));
        Assert.DoesNotContain(fake.Requests, request => request.PathAndQuery.Contains("orders", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttachMarketPredictorEod_MonitorFailureLeavesEveryTickerUncheckedNotClean()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["NVDA"];
        fake.Failures["/v1/research/cohorts/monitor"] = System.Net.HttpStatusCode.ServiceUnavailable;

        var result = await CreateResolver(fake).AttachMarketPredictorEodAsync(FinvizSnapshot("MSFT"), ["sp500"], 5, CancellationToken.None);

        Assert.Equal(["MSFT", "NVDA"], result.EodUnionTickers);
        Assert.Empty(result.VetoedLongTickers);
        Assert.Empty(result.VetoedShortTickers);
        Assert.All(result.LandmineAudit, item => Assert.Equal("unavailable", item.Status));
        Assert.Equal("partial", result.MarketPredictorFeed!.Status);
        Assert.Contains("HTTP 503", result.MarketPredictorFeed.Reason);

        var unconfigured = await CreateResolver(new Mock<IScreenerSnapshotSource>().Object)
            .AttachMarketPredictorEodAsync(FinvizSnapshot("MSFT"), ["sp500"], 5, CancellationToken.None);
        Assert.Equal("unavailable", unconfigured.MarketPredictorFeed!.Status);
        Assert.Empty(unconfigured.EodUnionTickers);
        Assert.Equal(["MSFT"], unconfigured.Tickers);
    }

    [Fact]
    public async Task AttachMarketPredictorEod_DoesNotQueryUnrequestedCohorts_AndFlagsHistoricalFallbackAsPartial()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["NVDA"];
        fake.Cohorts["sp500"] = new() { ["NVDA"] = new() };

        var singleCohort = await CreateResolver(fake).AttachMarketPredictorEodAsync(FinvizSnapshot("OUTSIDE"), ["sp500"], 5, CancellationToken.None);
        Assert.Equal("available", singleCohort.MarketPredictorFeed!.Status);
        Assert.Equal(2, fake.Requests.Count);
        Assert.DoesNotContain(fake.Requests, req => req.Body?.Contains("midcap_liquid", StringComparison.Ordinal) == true ||
                                                    req.Body?.Contains("catalyst_earnings", StringComparison.Ordinal) == true);
        Assert.Equal("out_of_universe", singleCohort.LandmineAudit.Single(item => item.Ticker == "OUTSIDE").Status);

        var historicalFake = new FakeMarketPredictor { SourceMode = "" };
        historicalFake.Shortlists["sp500"] = ["NVDA"];
        historicalFake.Cohorts["sp500"] = new() { ["NVDA"] = new() };
        var historical = await CreateResolver(historicalFake).AttachMarketPredictorEodAsync(FinvizSnapshot("MSFT"), ["sp500"], 5, CancellationToken.None);
        Assert.Equal("partial", historical.MarketPredictorFeed!.Status);
        Assert.All(historical.LandmineAudit, item => Assert.Equal("no_live_snapshot", item.Status));
        Assert.Contains("historical bundle", historical.MarketPredictorFeed.Reason);
    }

    [Fact]
    public async Task AttachMarketPredictorEod_VetoesSellNegativeNewsAndWarnsOnMacroPanicWithoutMislabeling()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["DILU", "SHCK", "VIXP"];
        fake.Cohorts["sp500"] = new()
        {
            ["DILU"] = new(Action: "SELL_NEGATIVE_NEWS", CatalystState: "NEGATIVE_SELL", NegativeNewsOrFilingTrigger: true),
            ["SHCK"] = new(Action: "HOLD", CatalystState: "NEGATIVE_SELL", NegativeShockTrigger: true),
            ["VIXP"] = new(Action: "SELL_MACRO_PANIC", CatalystState: "NEGATIVE_SELL", MacroVixPanicTrigger: true)
        };

        var result = await CreateResolver(fake).AttachMarketPredictorEodAsync(FinvizSnapshot("DILU", "SHCK", "VIXP"), ["sp500"], 5, CancellationToken.None);

        Assert.Equal(["DILU", "SHCK"], result.VetoedLongTickers);
        Assert.Contains("VETO_NEGATIVE_CATALYST", result.LandmineAudit.Single(item => item.Ticker == "DILU").LongVetoes);
        Assert.Contains("VETO_NEGATIVE_CATALYST", result.LandmineAudit.Single(item => item.Ticker == "SHCK").LongVetoes);
        var vixp = result.LandmineAudit.Single(item => item.Ticker == "VIXP");
        Assert.Empty(vixp.LongVetoes);
        var guardrailService = new MarketPredictorGuardrailService(
            fake.CreateClient(),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketPredictorGuardrailService>.Instance);
        var view = await guardrailService.ResolveAsync(["VIXP"], [], ["sp500"], CancellationToken.None);
        var ticketWarning = MarketPredictorGuardrails.ComposeTicketWarning("VIXP", view.ByTicker["VIXP"], liveMid: 100m, quoteTimestampUtc: DateTimeOffset.UtcNow);
        Assert.Equal("warning", ticketWarning.Status);
        Assert.Contains(ticketWarning.Warnings, w => w.Contains("SELL_MACRO_PANIC", StringComparison.Ordinal));
    }

    private static PaperRunUniverseSnapshot FinvizSnapshot(params string[] tickers) =>
        new(tickers, [], tickers, "finviz", "cap_largeover,idx_sp500", new DateTimeOffset(2026, 12, 9, 21, 25, 0, TimeSpan.Zero));

    private static PaperRunUniverseSnapshotResolver CreateResolver(FakeMarketPredictor fake)
    {
        var client = fake.CreateClient();
        return new(new Mock<IScreenerSnapshotSource>(MockBehavior.Strict).Object, new SimpleYamlReader(), TimeProvider.System, client,
            new MarketPredictorGuardrailService(client, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketPredictorGuardrailService>.Instance));
    }

    private static PaperRunUniverseSnapshotResolver CreateResolver(IScreenerSnapshotSource screener) =>
        new(screener, new SimpleYamlReader(), TimeProvider.System);
}
