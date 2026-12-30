using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.CandleService;
using TradingFlow.NewsService;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Tests;

/// <summary>What the System page and the phone say about the candle and news services. The small test program answers with the services' own types.</summary>
public sealed class LocalServiceStatusReaderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 30, 11, 36, 0, TimeSpan.Zero);

    [Fact]
    public async Task HealthyServices_AreShownWithStocksAndNewestTimes()
    {
        var shown = await ReadAsync(Candles("ok", Collection()), News("ok", "ok", null));
        Assert.Equal(["Candle service", "News service"], shown.Select(service => service.Name));
        Assert.All(shown, service => Assert.Equal("Running", service.State));
        Assert.Equal("219 stocks · newest candle 2026-12-30 11:36 UTC", shown[0].Detail);
        Assert.Equal("Newest article 2026-12-30 11:36 UTC · live news connected", shown[1].Detail);
    }

    [Fact]
    public async Task Problems_AreNamed()
    {
        var shown = await ReadAsync(Candles("attention", Collection() with { Late = 3, Problem = "Alpaca did not answer." }), News("attention", "failed", "The page is empty."));
        Assert.All(shown, service => Assert.Equal("Needs attention", service.State));
        Assert.EndsWith("3 stocks behind · Alpaca did not answer.", shown[0].Detail);
        Assert.EndsWith("finviz: The page is empty.", shown[1].Detail);
        Assert.EndsWith("not available", (await ReadAsync(Candles("attention", Collection()), News("ok", "ok", null)))[0].Detail);
        Assert.Equal("Preparing", (await ReadAsync(Candles("preparing", Collection() with { Loading = 5 }), News("ok", "ok", null)))[0].State);
    }

    [Fact]
    public async Task NewsThatIsOld_AndAFailedCheck_AreNeverShownAsRunning()
    {
        var healthy = News("ok", "ok", null);
        var old = await ReadAsync(Candles("ok", Collection()), healthy with { Gaps = [new("sec_edgar", Noon.AddHours(-2), Noon, "Still being read.")] });
        Assert.Equal("Needs attention", old[1].State);
        Assert.EndsWith("sec_edgar: no complete news since 2026-12-30 09:36 UTC", old[1].Detail);
        // A hole that was closed again is history.
        Assert.Equal("Running", (await ReadAsync(Candles("ok", Collection()), healthy with { Gaps = [new("sec_edgar", Noon.AddDays(-2), Noon.AddDays(-1), "Restart")] }))[1].State);
        var failed = await ReadAsync(Candles("ok", Collection()), healthy with { BadNewsProblem = "The company names cannot be read." });
        Assert.Equal("Needs attention", failed[1].State);
        var closed = await ReadAsync(Candles("ok", Collection()), healthy with { Status = "the news file is not available", Stored = [] });
        Assert.Equal("Needs attention", closed[1].State);
        Assert.StartsWith("the news file is not available", closed[1].Detail);
    }

    [Fact]
    public async Task AServiceThatDoesNotAnswer_OrIsOff_IsSaidSo()
    {
        using var reader = new LocalServiceStatusReader($"nobody-{Guid.NewGuid():N}", $"nobody-{Guid.NewGuid():N}", new(false, true), TimeProvider.System, NullLogger<LocalServiceStatusReader>.Instance);
        var shown = await reader.ReadAsync(default);
        Assert.Equal(["Off", "Not answering"], shown.Select(service => service.State));
        Assert.StartsWith("It is not running", shown[1].Detail);
    }

    // Starts one program for each service on a pipe of its own and reads both.
    private static async Task<IReadOnlyList<TradingFlow.Contracts.V1.LocalServiceStatus>> ReadAsync(TradingFlow.CandleService.ServiceHealth candles, TradingFlow.NewsService.ServiceHealth news)
    {
        var (candlePipe, newsPipe) = ($"candle-status-{Guid.NewGuid():N}", $"news-status-{Guid.NewGuid():N}");
        await using var candleApp = await StartAsync(candlePipe, Results.Json(candles, CandleFiles.Json));
        await using var newsApp = await StartAsync(newsPipe, Results.Ok(news));
        using var reader = new LocalServiceStatusReader(newsPipe, candlePipe, new(true, true), TimeProvider.System, NullLogger<LocalServiceStatusReader>.Instance);
        return await reader.ReadAsync(default);
    }

    // A program that only answers the question for its health.
    private static async Task<WebApplication> StartAsync(string pipe, IResult health)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipe));
        var app = builder.Build();
        app.MapGet("/v1/health", () => health);
        await app.StartAsync();
        return app;
    }

    private static CollectionHealth Collection() => new(219, 0, 0, 0, Noon, Noon, null, false, null, null, null, 26.5, null);

    private static TradingFlow.CandleService.ServiceHealth Candles(string status, CollectionHealth collection) =>
        new(status, new Dictionary<string, FileInventory.SourceState>(), collection, "test", 100, 400);

    private static TradingFlow.NewsService.ServiceHealth News(string status, string sourceState, string? problem) => new(status, Noon,
        [new("finviz", sourceState, Noon, problem, 10)], [new("finviz", 10, Noon, Noon), new("alpaca", 5, Noon, Noon.AddHours(-1))], [], [], null, true, null, 0, null, null, 100);
}
