using Microsoft.Extensions.DependencyInjection;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class AlpacaQuoteServiceTests
{
    [Fact]
    public async Task GetLatestQuotesAsync_IsolatesInvalidSymbolWithoutDroppingValidQuotes()
    {
        var handler = new InvalidSymbolQuoteHandler();
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://data.alpaca.markets") };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Alpaca:KeyId"] = "test-key",
                ["Alpaca:SecretKey"] = "test-secret"
            })
            .Build();
        var service = new AlpacaQuoteService(
            new AlpacaCredentialProvider(configuration),
            new StubHttpClientFactory(client),
            NullLogger<AlpacaQuoteService>.Instance);

        var results = await service.GetLatestQuotesAsync(["RGTI", "UI2T"], "sip", CancellationToken.None);

        Assert.Equal(16.23m, results["RGTI"].BidPrice);
        Assert.Equal(16.24m, results["RGTI"].AskPrice);
        Assert.Null(results["UI2T"].MidPrice);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task GetPreviousClosesAsync_ReadsSnapshotsOnceADayAndDropsInvalidSymbols()
    {
        var handler = new SnapshotHandler();
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://data.alpaca.markets") };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Alpaca:KeyId"] = "test-key",
                ["Alpaca:SecretKey"] = "test-secret"
            })
            .Build();
        var service = new AlpacaQuoteService(
            new AlpacaCredentialProvider(configuration),
            new StubHttpClientFactory(client),
            NullLogger<AlpacaQuoteService>.Instance);
        var now = DateTimeOffset.Parse("2026-09-29T15:00:00Z");

        var first = await service.GetPreviousClosesAsync(["MU", "UI2T"], "sip", now, CancellationToken.None);
        Assert.Equal(100m, first["MU"].Close);
        Assert.False(first.ContainsKey("UI2T"));
        Assert.All(handler.Paths, path => Assert.StartsWith("/v2/stocks/snapshots", path));
        var requestsAfterFirst = handler.Paths.Count;

        // Same New York day: MU comes from the cache, so no request is made.
        var second = await service.GetPreviousClosesAsync(["MU"], "sip", now.AddHours(1), CancellationToken.None);
        Assert.Equal(100m, second["MU"].Close);
        Assert.Equal(requestsAfterFirst, handler.Paths.Count);
    }

    private sealed class SnapshotHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri?.PathAndQuery ?? String.Empty);
            var query = request.RequestUri?.Query ?? String.Empty;
            if (query.Contains("UI2T", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"message\":\"code=400, message=invalid symbol: UI2T\"}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"MU\":{\"dailyBar\":{\"t\":\"2026-09-29T04:00:00Z\",\"c\":110}," +
                    "\"prevDailyBar\":{\"t\":\"2026-09-28T04:00:00Z\",\"c\":100}}}")
            });
        }
    }

    [Fact]
    public async Task ProductionRegistration_ResolvesAbsoluteProviderRequest()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new AlpacaCredentialProvider(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["Alpaca:KeyId"] = "test-key", ["Alpaca:SecretKey"] = "test-secret"
            }).Build()));
        services.AddAlpacaQuotes();
        services.AddHttpClient(AlpacaQuoteService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new InvalidSymbolQuoteHandler());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        Assert.Equal("https://data.alpaca.markets/", factory.CreateClient(AlpacaQuoteService.HttpClientName).BaseAddress!.AbsoluteUri);
        var result = await provider.GetRequiredService<AlpacaQuoteService>()
            .GetLatestQuotesAsync(["RGTI"], "sip", CancellationToken.None);
        Assert.Equal(16.23m, result["RGTI"].BidPrice);
    }

    [Fact]
    public async Task ShareClassHyphenTickers_MapToAlpacaDotNotationForQuotesSnapshotsAndLiveBook()
    {
        var handler = new ShareClassQuoteAndSnapshotHandler();
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://data.alpaca.markets") };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Alpaca:KeyId"] = "test-key",
                ["Alpaca:SecretKey"] = "test-secret"
            })
            .Build();
        var liveBook = new LiveQuoteBook();
        var now = DateTimeOffset.Parse("2026-12-10T16:00:00Z");
        liveBook.Update(new TradingFlow.Alpaca.AlpacaStreamQuote("BRK-B", 450.10m, 450.20m, 10, 12, now), 1, 1, now);
        Assert.Equal(450.10m, liveBook.Find("BRK.B")?.BidPrice);
        Assert.Equal(450.10m, liveBook.Find("BRK-B")?.BidPrice);

        var service = new AlpacaQuoteService(
            new AlpacaCredentialProvider(configuration),
            new StubHttpClientFactory(client),
            NullLogger<AlpacaQuoteService>.Instance);

        var quotes = await service.GetLatestQuotesAsync(["BRK-B", "BF-B"], "sip", CancellationToken.None, allowStreamed: false);
        Assert.Equal(450.10m, quotes["BRK-B"].BidPrice);
        Assert.Equal("BRK-B", quotes["BRK-B"].Ticker);
        Assert.Equal(41.25m, quotes["BF-B"].AskPrice);
        Assert.Equal("BF-B", quotes["BF-B"].Ticker);
        Assert.Contains(handler.Paths, p => p.StartsWith("/v2/stocks/quotes/latest?", StringComparison.Ordinal) && p.Contains("BRK.B") && p.Contains("BF.B") && !p.Contains("BRK-B"));

        var snapshots = await service.GetDisplaySnapshotsAsync(["BRK-B", "BF-B"], "sip", now, CancellationToken.None);
        Assert.Equal(448.00m, snapshots["BRK-B"].PreviousClose?.Close);
        Assert.Equal("BRK-B", snapshots["BRK-B"].PreviousClose?.Ticker);
        Assert.Equal(40.80m, snapshots["BF-B"].PreviousClose?.Close);
        Assert.Equal("BF-B", snapshots["BF-B"].PreviousClose?.Ticker);
        Assert.Contains(handler.Paths, p => p.StartsWith("/v2/stocks/snapshots?", StringComparison.Ordinal) && p.Contains("BRK.B") && p.Contains("BF.B") && !p.Contains("BRK-B"));
    }

    private sealed class ShareClassQuoteAndSnapshotHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery ?? String.Empty;
            Paths.Add(path);
            if (path.StartsWith("/v2/stocks/quotes/latest", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"quotes\":{\"BRK.B\":{\"bp\":450.10,\"ap\":450.20,\"bs\":10,\"as\":12,\"t\":\"2026-12-10T16:00:00Z\"}," +
                        "\"BF.B\":{\"bp\":41.20,\"ap\":41.25,\"bs\":5,\"as\":8,\"t\":\"2026-12-10T16:00:00Z\"}}}")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"BRK.B\":{\"dailyBar\":{\"t\":\"2026-12-10T05:00:00Z\",\"c\":450.15,\"v\":123456}," +
                    "\"prevDailyBar\":{\"t\":\"2026-12-09T05:00:00Z\",\"c\":448.00}}," +
                    "\"BF.B\":{\"dailyBar\":{\"t\":\"2026-12-10T05:00:00Z\",\"c\":41.22,\"v\":98765}," +
                    "\"prevDailyBar\":{\"t\":\"2026-12-09T05:00:00Z\",\"c\":40.80}}}")
            });
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class InvalidSymbolQuoteHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var query = request.RequestUri?.Query ?? String.Empty;
            if (query.Contains("UI2T", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"message\":\"code=400, message=invalid symbol: UI2T\"}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"quotes\":{\"RGTI\":{\"ap\":16.24,\"as\":1900,\"bp\":16.23,\"bs\":600," +
                    "\"t\":\"2026-08-03T14:51:53.975650128Z\"}}}")
            });
        }
    }
}
