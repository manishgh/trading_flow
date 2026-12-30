using Moq;
using System.Text.Json;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Discovery;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.News;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Discovery;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Tests;

public sealed class DiscoverySourceAdapterTests
{
    // Runtime screening retains the exact provider observation and symbol metadata.
    [Fact]
    public async Task FinvizSource_PreservesVendorRvolAndProviderProvenanceAsDiscoveryMetadata()
    {
        var syncedAt = Utc(2026, 8, 27, 14, 0);
        var providerTimestamp = syncedAt.AddSeconds(-2);
        var readAt = syncedAt.AddHours(16);
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screener
            .Setup(source => source.ReadMembershipAsync(
                "f=sh_relvol_o2",
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScreenerSyncResult(
                ScreenerScope.Swing,
                "relative-volume screen",
                "f=sh_relvol_o2",
                ["RGTI", "POET"],
                ["RGTI", "POET"],
                syncedAt,
                "2026-08-27",
                null)
            {
                SymbolDetails =
                [
                    new ScreenerSymbolResult("RGTI", 2.75m),
                    new ScreenerSymbolResult("POET", null)
                ],
                ProviderTimestampUtc = providerTimestamp,
                RawReference = "finviz:v=111&f=sh_relvol_o2|raw-archive:finviz-snapshot-42"
            });
        var source = new FinvizDiscoverySource(
            "f=sh_relvol_o2",
            "swing",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(3),
            screener.Object,
            new FixedTimeProvider(readAt));

        var capture = await source.CaptureAsync(default);

        Assert.Equal(readAt, capture.ObservedAtUtc);
        Assert.Equal(providerTimestamp, capture.ProviderTimestampUtc);
        Assert.Equal(
            "finviz:v=111&f=sh_relvol_o2|raw-archive:finviz-snapshot-42",
            capture.RawReference);
        var rgti = Assert.Single(capture.Symbols, item => item.Symbol == "RGTI");
        using var rgtiMetadata = JsonDocument.Parse(rgti.MetadataJson);
        Assert.Equal(2.75m, rgtiMetadata.RootElement.GetProperty("vendor_reported_rvol").GetDecimal());
        var poet = Assert.Single(capture.Symbols, item => item.Symbol == "POET");
        using var poetMetadata = JsonDocument.Parse(poet.MetadataJson);
        Assert.Equal(JsonValueKind.Null, poetMetadata.RootElement.GetProperty("vendor_reported_rvol").ValueKind);
        screener.VerifyAll();
    }

    // Startup cannot assign a new observation timestamp to a frozen preview during a provider failure.
    [Fact]
    public async Task FinvizSource_ProviderFailureDoesNotProduceAnObservation()
    {
        var now = Utc(2026, 8, 27, 14, 0);
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screener.Setup(source => source.ReadMembershipAsync("f=test-query", false, default))
            .ReturnsAsync(ScreenerSyncResult.Failed(ScreenerScope.Swing, "Test", "f=test-query", "Provider unavailable"));
        var source = new FinvizDiscoverySource(
            "f=test-query", "swing", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), screener.Object,
            new FixedTimeProvider(now));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => source.CaptureAsync(default));
        Assert.Equal("Provider unavailable", failure.Message);
    }

    // A list from an earlier night must reach neither Preparation nor a paper run as if it were the newest one.
    [Fact]
    public async Task OutdatedNightlyListIsRefusedByPreparationAndPaper()
    {
        var now = Utc(2026, 8, 27, 14, 0);
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screener.Setup(source => source.PreviewAsync("f=test-query", ScreenerScope.Swing, null, default))
            .ReturnsAsync(new ScreenerSyncResult(ScreenerScope.Swing, "Test", "f=test-query", ["AAPL"], [], now.AddDays(-2), null, null)
                { Notice = "The list for 26 Aug 2026 has not been saved." });
        var resolver = new UniverseSourceResolver(Mock.Of<IWishlistRepository>(), screener.Object, new FixedTimeProvider(now));
        var source = new UniverseSourceSelectionRequest(DiscoverySourceKinds.Finviz, "test", Query: "f=test-query");

        foreach (var refused in new[]
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(source, "swing")),
            await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolvePaperAsync(source, "fixed"))
        })
            Assert.Contains("has not been saved", refused.Message);
    }

    [Fact]
    public async Task NewsSource_RefreshesOnlyAllowedTickerAndPreservesArticleEvidence()
    {
        var now = Utc(2026, 8, 27, 14, 0);
        var clock = new FixedTimeProvider(now);
        var repository = new Mock<INewsFeedRepository>();
        repository.Setup(value => value.GetIngestedSinceForTickersAsync(
                It.IsAny<DateTimeOffset>(),
                It.IsAny<int>(),
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PersistedNewsItem
                {
                    Id = "alpaca-42",
                    Ticker = "POET",
                    Provider = "alpaca",
                    Timestamp = now.AddSeconds(-30),
                    IngestedAt = now.AddSeconds(-20),
                    Url = "https://example.test/news/42",
                    Headline = "POET wins contract"
                },
                new PersistedNewsItem { Id = "f1", Ticker = "NVDA", Provider = "sec_edgar", Timestamp = now.AddMinutes(-5), IngestedAt = now.AddMinutes(-2), Headline = "8-K" },
                new PersistedNewsItem { Id = "f2", Ticker = "AMD", Provider = "sec_edgar", Timestamp = now.AddMinutes(-5), IngestedAt = now.AddMinutes(-2), Headline = "8-K" }
            ]);
        // Only AMD is about to report, so only its filing counts.
        var earnings = new Mock<IEarningsRepository>();
        earnings.Setup(value => value.GetCalendarAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EarningsCalendarEvent { Ticker = "AMD" }]);
        var source = new NewsDiscoverySource(
            ["POET", "NVDA", "AMD"],
            "swing",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(3),
            repository.Object,
            earnings.Object,
            clock);

        var capture = await source.CaptureAsync(default);

        Assert.Equal(["AMD", "POET"], capture.Symbols.Select(item => item.Symbol).Order());
        var observation = capture.Symbols.Single(item => item.Symbol == "POET");
        Assert.Equal("POET", observation.Symbol);
        Assert.Contains("alpaca-42", observation.MetadataJson, StringComparison.Ordinal);
        Assert.Equal(now.AddSeconds(-30), capture.ProviderTimestampUtc);
        Assert.Equal("news:alpaca-42", capture.RawReference);
    }

    [Fact]
    public async Task AlertSource_ExpiresOldPulseAndPreservesLatestAlertIdentity()
    {
        var clock = new MutableTimeProvider(Utc(2026, 8, 27, 14, 0));
        var pulses = new StockPulseReceiverService(clock);
        pulses.RegisterPulse("RGTI", "breakout", "RGTI accelerating");
        var source = new AlertDiscoverySource(
            ["RGTI"],
            "swing",
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(3),
            pulses,
            clock);

        var current = await source.CaptureAsync(default);
        Assert.Contains("breakout", Assert.Single(current.Symbols).MetadataJson, StringComparison.Ordinal);
        Assert.Equal(Utc(2026, 8, 27, 14, 0), current.ObservedAtUtc);

        clock.Advance(TimeSpan.FromMinutes(4));
        await Assert.ThrowsAsync<DiscoveryNoObservationException>(() => source.CaptureAsync(default));
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan duration) => current = current.Add(duration);
    }
}
