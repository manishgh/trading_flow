using System.IO.Pipes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using TradingFlow.MarketData;

namespace TradingFlow.Tests;

public sealed class MarketDataPipeTests
{
    // Tests the same handler mapped by both service hosts, including the bytes emitted in the response.
    [Fact]
    public async Task NamedPipeReceiptBindsExactRequestAndProviderBody()
    {
        const string wire = """{ "dataset":"alpaca_quotes","key":"SPY","params":{"start":"2026-03-16T13:30:00Z","end":"2026-03-16T13:31:00Z","feed":"sip","page_token":"YTo="},"payload":null }""";
        const string providerData = """{"quotes":[],"next_page_token":"next"}""";
        using var provider = new StubHandler((request, _) =>
        {
            Assert.Equal("https://data.alpaca.markets/v2/stocks/SPY/quotes?end=2026-03-16T13%3A31%3A00Z&feed=sip&page_token=YTo%3D&start=2026-03-16T13%3A30%3A00Z",
                request.RequestUri!.AbsoluteUri);
            Assert.Equal("service-key", Assert.Single(request.Headers.GetValues("APCA-API-KEY-ID")));
            Assert.Equal("service-secret", Assert.Single(request.Headers.GetValues("APCA-API-SECRET-KEY")));
            Assert.False(request.Headers.Contains("Authorization"));
            Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            return Task.FromResult(Response(HttpStatusCode.OK, providerData));
        });
        using var services = Services(MarketDataPipeKind.Candle, provider);
        var context = Request(services, wire);
        context.Request.Headers["Authorization"] = "Basic reader-credential";
        context.Request.Headers["APCA-API-KEY-ID"] = "reader-key";
        await MarketDataPipe.AnswerAsync(context);

        using var json = JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray());
        var reply = json.RootElement;
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("market-data.v1", reply.GetProperty("contract").GetString());
        Assert.Equal("alpaca_quotes", reply.GetProperty("dataset").GetString());
        Assert.Equal("SPY", reply.GetProperty("key").GetString());
        Assert.Equal("https://data.alpaca.markets/v2/stocks/SPY/quotes", reply.GetProperty("provider_path").GetString());
        Assert.Equal(200, reply.GetProperty("status").GetInt32());
        Assert.Equal(Encoding.UTF8.GetBytes(providerData), reply.GetProperty("body_base64").GetBytesFromBase64());
        Assert.Equal(MarketDataTransport.Hash(Encoding.UTF8.GetBytes(providerData)), reply.GetProperty("sha256").GetString());
        Assert.Equal(MarketDataTransport.Hash(Encoding.UTF8.GetBytes(wire)), reply.GetProperty("request_sha256").GetString());
        Assert.Equal(DateTimeKind.Utc, reply.GetProperty("received_utc").GetDateTime().Kind);
        Assert.Equal("application/json; charset=utf-8", reply.GetProperty("headers").GetProperty("content-type").GetString());
    }

    // TCP, a different pipe reader, duplicate keys and arbitrary destinations all stop before provider access.
    [Theory]
    [InlineData(false, "market-predictor", """{"dataset":"spy_holdings","key":"SPY","params":{},"payload":null}""", 404)]
    [InlineData(true, "another-program", """{"dataset":"spy_holdings","key":"SPY","params":{},"payload":null}""", 401)]
    [InlineData(true, "market-predictor", """{"dataset":"spy_holdings","key":"SPY","key":"SPY","params":{},"payload":null}""", 400)]
    [InlineData(true, "market-predictor", """{"dataset":"spy_holdings","key":"SPY","params":{},"payload":null,"url":"https://example.com"}""", 400)]
    [InlineData(true, "market-predictor", """{"dataset":"alpaca_opra_snapshots","key":"SPY","params":{"feed":"opra"},"payload":null}""", 400)]
    [InlineData(true, "market-predictor", """{"dataset":"sec_filing_document","key":"1/000000000000000001/%2F..%2F","params":{},"payload":null}""", 400)]
    [InlineData(true, "market-predictor", """{"dataset":"finviz_screener","key":"elite","params":{"v":"152","auth":"reader-key"},"payload":null}""", 400)]
    [InlineData(true, "market-predictor", """{"dataset":"finra_short_interest","key":"consolidatedShortInterest","params":{},"payload":{"limit":5001,"offset":0}}""", 400)]
    public async Task RefusalsDoNotContactProvider(bool pipe, string reader, string wire, int status)
    {
        using var provider = new StubHandler((_, _) => throw new InvalidOperationException("No provider request was expected."));
        using var services = Services(MarketDataPipeKind.News, provider);
        var context = Request(services, wire, pipe, reader);

        await MarketDataPipe.AnswerAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0, provider.Calls);
    }

    // Test successful receipt and platform transport status independently, withholding the upstream error body and redirect URL.
    [Fact]
    public async Task ProviderRedirectStatusDoesNotExposeErrorTextOrHeaders()
    {
        const string wire = """{"dataset":"finviz_screener","key":"elite","params":{"v":"152"},"payload":null}""";
        using var provider = new StubHandler((request, _) =>
        {
            Assert.Equal("https://elite.finviz.com/export.ashx?v=152&auth=finviz-owned-key", request.RequestUri!.AbsoluteUri);
            var response = Response(HttpStatusCode.Found, """{"auth":"finviz-owned-key"}""");
            response.Headers.Location = new Uri("https://example.com/?auth=finviz-owned-key");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "auth=finviz-owned-key");
            return Task.FromResult(response);
        });
        using var services = Services(MarketDataPipeKind.News, provider, name => name == "FINVIZ_API_KEY" ? "finviz-owned-key" : null);
        var context = Request(services, wire);
        await MarketDataPipe.AnswerAsync(context);

        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        using var json = JsonDocument.Parse(text);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(302, json.RootElement.GetProperty("status").GetInt32());
        Assert.Empty(json.RootElement.GetProperty("body_base64").GetString()!);
        Assert.Equal("https://elite.finviz.com/export.ashx", json.RootElement.GetProperty("provider_path").GetString());
        Assert.DoesNotContain("finviz-owned-key", text);
        Assert.DoesNotContain("location", text);
        Assert.Equal(1, provider.Calls);
    }

    // Identical requests share an in-flight call, even if the request that started it disconnects.
    [Fact]
    public async Task ConcurrentReadersShareOneReceiptButLaterReaderGetsFreshData()
    {
        using var gate = new SemaphoreSlim(0);
        using var provider = new StubHandler(async (_, token) =>
        {
            await gate.WaitAsync(token);
            return Response(HttpStatusCode.OK, "{}");
        });
        using var services = Services(MarketDataPipeKind.News, provider);
        var pages = services.GetRequiredService<MarketDataPages>();
        var query = new MarketDataQuery("spy_holdings", "SPY", [], null);
        using var cancelled = new CancellationTokenSource();

        var first = pages.ReadAsync(query, cancelled.Token);
        var joined = pages.ReadAsync(query, CancellationToken.None);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.Release();
        await joined;
        Assert.Equal(1, provider.Calls);

        gate.Release();
        await pages.ReadAsync(query, CancellationToken.None);
        Assert.Equal(2, provider.Calls);
    }

    // JSON vintages are read only as of their supplied FRED vintage bounds. Public CSV covers ordinary series.
    [Fact]
    public void VintageDataNeverFallsBackToCurrentCsv()
    {
        var config = new ConfigurationBuilder().Build();
        var publicAccess = new MarketDataAuthentication(new AlpacaCredentialProvider(config, _ => null), config, _ => null);
        var keyedAccess = new MarketDataAuthentication(new AlpacaCredentialProvider(config, _ => null), config,
            name => name == "FRED_API_KEY" ? "fred-owned" : null);
        var vintage = MarketDataRoutes.Resolve(MarketDataPipeKind.News, new("fred", "CPIAUCSL", new()
        {
            ["realtime_start"] = "2024-01-01",
            ["realtime_end"] = "2024-02-01"
        }, null));
        var ordinary = MarketDataRoutes.Resolve(MarketDataPipeKind.News, new("fred", "DFF", [], null));

        Assert.Equal(503, Assert.Throws<MarketDataRefused>(() => publicAccess.Authorize(vintage)).Status);
        Assert.Equal("https://api.stlouisfed.org/fred/series/observations?file_type=json&realtime_end=2024-02-01&realtime_start=2024-01-01&series_id=CPIAUCSL&api_key=fred-owned",
            keyedAccess.Authorize(vintage).Url);
        Assert.Equal("https://fred.stlouisfed.org/graph/fredgraph.csv?id=DFF", publicAccess.Authorize(ordinary).Url);
        // The asked days reach the public file under its own names.
        var days = MarketDataRoutes.Resolve(MarketDataPipeKind.News, new("fred", "DFF", new() { ["observation_start"] = "2024-01-01", ["observation_end"] = "2024-02-01" }, null));
        Assert.Equal("https://fred.stlouisfed.org/graph/fredgraph.csv?coed=2024-02-01&cosd=2024-01-01&id=DFF", publicAccess.Authorize(days).Url);
    }

    // Without a key FRED's public file is read; its status is passed on and an error gives no body.
    [Theory]
    [InlineData(HttpStatusCode.OK, "observation_date,DFF")]
    [InlineData(HttpStatusCode.NotFound, "")]
    public async Task PublicFredFile_IsPassedOnWithItsStatus(HttpStatusCode status, string expected)
    {
        using var provider = new StubHandler((_, _) => Task.FromResult(Response(status, "observation_date,DFF")));
        var config = new ConfigurationBuilder().Build();
        var transport = new MarketDataTransport(new StubFactory(provider), new(AlpacaCredentials(config), config, _ => null), TimeProvider.System) { UsesSystemCurl = false };
        var receipt = await transport.FetchAsync(MarketDataRoutes.Resolve(MarketDataPipeKind.News, new("fred", "DFF", [], null)), CancellationToken.None);
        Assert.Equal(((int)status, expected, "https://fred.stlouisfed.org/graph/fredgraph.csv"), (receipt.Status, Encoding.UTF8.GetString(receipt.Body.Span), receipt.ProviderPath));
        Assert.Equal(1, provider.Calls);
    }

    // The exact approved FINRA body fields are forwarded only to the short-interest endpoint.
    [Fact]
    public async Task FinraReceivesTypedFiltersAndOffset()
    {
        const string payload = """{"limit":5000,"offset":10000,"compareFilters":[{"compareType":"EQUAL","fieldName":"settlementDate","fieldValue":"2026-03-15"}],"domainFilters":[{"fieldName":"symbolCode","values":["ABC","BRK.B"]}]}""";
        const string prefix = """{"dataset":"finra_short_interest","key":"consolidatedShortInterest","params":{},"payload":""";
        using var provider = new StubHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.finra.org/data/group/otcMarket/name/consolidatedShortInterest", request.RequestUri!.AbsoluteUri);
            Assert.Equal(payload, await request.Content!.ReadAsStringAsync(cancellationToken));
            return Response(HttpStatusCode.OK, "[]");
        });
        using var services = Services(MarketDataPipeKind.News, provider);
        var context = Request(services, prefix + payload + "}");

        await MarketDataPipe.AnswerAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(1, provider.Calls);
    }

    // A provider with an oversized response cannot force an allocation or publish a partial receipt.
    [Fact]
    public async Task OversizedBodyAndReflectedCredentialAreWithheld()
    {
        using var oversized = new StubHandler((_, _) =>
        {
            var response = Response(HttpStatusCode.OK, "{}");
            response.Content.Headers.ContentLength = 17 * 1024 * 1024;
            return Task.FromResult(response);
        });
        using var oversizedServices = Services(MarketDataPipeKind.News, oversized);
        var first = Request(oversizedServices, """{"dataset":"spy_holdings","key":"SPY","params":{},"payload":null}""");
        await MarketDataPipe.AnswerAsync(first);

        using var echoed = new StubHandler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, "service-secret")));
        using var echoedServices = Services(MarketDataPipeKind.Candle, echoed);
        var second = Request(echoedServices, """{"dataset":"alpaca_opra_snapshots","key":"SPY","params":{"feed":"opra"},"payload":null}""");
        await MarketDataPipe.AnswerAsync(second);

        Assert.Equal(502, first.Response.StatusCode);
        Assert.Equal(502, second.Response.StatusCode);
        Assert.DoesNotContain("service-secret", Encoding.UTF8.GetString(((MemoryStream)second.Response.Body).ToArray()));
    }

    // Alpaca responses with an unexpected content coding cannot become exact entity-byte evidence.
    [Fact]
    public async Task CompressedAlpacaResponseIsNotPublished()
    {
        const string wire = """{"dataset":"alpaca_opra_snapshots","key":"SPY","params":{"feed":"opra"},"payload":null}""";
        using var provider = new StubHandler((_, _) =>
        {
            var response = Response(HttpStatusCode.OK, "{}");
            response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        });
        using var services = Services(MarketDataPipeKind.Candle, provider);
        var context = Request(services, wire);
        await MarketDataPipe.AnswerAsync(context);

        Assert.Equal(502, context.Response.StatusCode);
        Assert.Equal(1, provider.Calls);
    }


    // Both programs may read, and every way in which Alpaca corrects prices for splits and dividends is passed on.
    [Theory]
    [InlineData("raw")]
    [InlineData("split")]
    [InlineData("dividend")]
    [InlineData("all")]
    public async Task TradingFlowMayReadToo_WithEveryPriceAdjustment(string adjustment)
    {
        using var provider = new StubHandler((request, _) =>
        {
            Assert.Contains("adjustment=" + adjustment, request.RequestUri!.Query);
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        using var services = Services(MarketDataPipeKind.Candle, provider);
        var context = Request(services, $$"""{"dataset":"alpaca_bars","key":"stocks","params":{"symbols":"SPY","timeframe":"1Day","start":"2024-01-02","end":"2024-01-31","adjustment":"{{adjustment}}"},"payload":null}""", reader: "tradingflow");
        await MarketDataPipe.AnswerAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(1, provider.Calls);
    }

    // Exercise each service role on a real named pipe without starting any collectors or reading any databases.
    [Theory]
    [InlineData(MarketDataPipeKind.News)]
    [InlineData(MarketDataPipeKind.Candle)]
    public async Task NamedPipeExposesOnlyItsServiceDataOperations(MarketDataPipeKind kind)
    {
        const string corporateActions = """{"dataset":"alpaca_corporate_actions","key":"stocks","params":{"start":"2024-01-01","end":"2024-12-31","limit":"1000","types":"cash_merger,stock_merger,stock_and_cash_merger,redemption,worthless_removal"},"payload":null}""";
        const string candles = """{"dataset":"alpaca_bars","key":"stocks","params":{"symbols":"SPY","start":"2024-01-01","end":"2024-12-31","limit":"10000","timeframe":"1Day","feed":"sip","adjustment":"all"},"payload":null}""";
        string request = kind == MarketDataPipeKind.News ? corporateActions : candles;
        string refused = kind == MarketDataPipeKind.News ? candles : corporateActions;
        string providerPath = kind == MarketDataPipeKind.News ? "/v1/corporate-actions" : "/v2/stocks/bars";
        using var provider = new StubHandler((message, _) =>
        {
            Assert.Equal(providerPath, message.RequestUri!.AbsolutePath);
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        var pipeName = "market-data-test-" + Guid.NewGuid().ToString("N");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipeName));
        builder.Services.AddSingleton(AlpacaCredentials(builder.Configuration));
        builder.Services.AddMarketDataPages(kind, _ => null);
        builder.Services.AddSingleton<IHttpClientFactory>(new StubFactory(provider));
        await using var application = builder.Build();
        application.MapMarketDataPages();
        await application.StartAsync();

        using var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = (_, ct) => ConnectAsync(pipeName, ct)
        }) { BaseAddress = new Uri("http://localhost"), Timeout = TimeSpan.FromSeconds(4) };
        client.DefaultRequestHeaders.Add("X-Reader", "market-predictor");
        using var validInput = new StringContent(request, new MediaTypeHeaderValue("application/json", "utf-8"));
        using var invalidInput = new StringContent(refused, new MediaTypeHeaderValue("application/json", "utf-8"));
        using var receipt = await client.PostAsync("/v1/market-data", validInput);
        using var rejection = await client.PostAsync("/v1/market-data", invalidInput);

        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, rejection.StatusCode);
        Assert.Equal(1, provider.Calls);
    }

    // Large retry delays are exposed as the upstream throttle status and apply to the rest of that provider's page traffic.
    [Fact]
    public async Task LongRetryAfterPreservesProviderStatusWithoutRetryingImmediately()
    {
        const string wire = """{"dataset":"spy_holdings","key":"SPY","params":{},"payload":null}""";
        using var provider = new StubHandler((_, _) =>
        {
            var response = Response(HttpStatusCode.TooManyRequests, "{}");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
            return Task.FromResult(response);
        });
        using var services = Services(MarketDataPipeKind.News, provider);
        var context = Request(services, wire);
        await MarketDataPipe.AnswerAsync(context);

        using var json = JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(429, json.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("10", json.RootElement.GetProperty("headers").GetProperty("retry-after").GetString());
        Assert.Equal(1, provider.Calls);
    }

    // Only the market-data test host's uniquely named process-local pipe is connected.
    private static async ValueTask<Stream> ConnectAsync(string name, CancellationToken token)
    {
        var connection = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await connection.ConnectAsync(token);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Fake credentials are used for tests even if an operator has set system environment variables.
    private static AlpacaCredentialProvider AlpacaCredentials(IConfiguration config) => new(config, name => name switch
    {
        "ALPACA_KEY_ID" => "service-key",
        "ALPACA_SECRET_KEY" => "service-secret",
        _ => null
    });


    // Isolate all credentials, time, network and host lifetime from production services.
    private static ServiceProvider Services(MarketDataPipeKind pipe, StubHandler provider, Func<string, string?>? read = null)
    {
        var config = new ConfigurationBuilder().Build();
        var credentials = AlpacaCredentials(config);
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(credentials);
        services.AddSingleton(Mock.Of<IHostApplicationLifetime>());
        services.AddMarketDataPages(pipe, read ?? (_ => null));
        services.AddSingleton<IHttpClientFactory>(new StubFactory(provider));
        return services.BuildServiceProvider();
    }

    // Emulates only the documented named pipe connection feature; the production Kestrel transport installs it.
    private static DefaultHttpContext Request(IServiceProvider services, string wire, bool namedPipe = true, string reader = "market-predictor")
    {
        var context = new DefaultHttpContext { RequestServices = services };
        if (namedPipe) context.Features.Set(Mock.Of<IConnectionNamedPipeFeature>());
        context.Request.Headers["X-Reader"] = reader;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(wire));
        context.Response.Body = new MemoryStream();
        return context;
    }

    // Builds deterministic provider response content without contacting any external service.
    private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, new MediaTypeHeaderValue("application/json", "utf-8")) };

    private sealed class StubFactory(StubHandler provider) : IHttpClientFactory
    {
        // Keep the fake handler alive between requests so tests can count real transport attempts.
        public HttpClient CreateClient(string name) => new(provider, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);

        // Count every outbound request independently of its result.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return send(request, token);
        }
    }
}
