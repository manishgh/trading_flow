using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Tests;

/// <summary>How the site asks both services for the view before the open.</summary>
public sealed class BeforeOpenClientTests
{
    private static readonly DateTimeOffset Open = new(2026, 12, 29, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ALongList_IsAskedInParts_AndEveryStockComesBackOnce()
    {
        var stocks = Enumerable.Range(0, 149).Select(number => $"S{number}").Append("BRK-B").ToArray();
        var parts = new List<int>();
        await using var service = await StartAsync(parts);
        using var client = new BeforeOpenClient(service.Pipe, service.Pipe, new(true, true), NullLogger<BeforeOpenClient>.Instance);

        var facts = await client.ReadAsync(stocks, ["XLK"], default);

        Assert.Empty(facts.Problems);
        Assert.Equal([50, 100], parts.Order());
        Assert.Equal(stocks.Order(StringComparer.Ordinal), facts.Candles!.Stocks.Keys.Order(StringComparer.Ordinal));
        // The fund is asked with every part, and is kept once.
        Assert.Equal(stocks.Append("XLK").Order(StringComparer.Ordinal), facts.Headlines!.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AServiceThatIsOffOrRefuses_IsNamed_AndItsPartStaysUnknown()
    {
        await using var service = await StartAsync([], refuses: true);
        using var client = new BeforeOpenClient(service.Pipe, service.Pipe, new(true, false), NullLogger<BeforeOpenClient>.Instance);

        var facts = await client.ReadAsync(["AAPL"], [], default);

        Assert.Null(facts.Candles);
        Assert.Null(facts.Headlines);
        Assert.Contains("The candle service refused: No files yet.", facts.Problems[0]);
        Assert.Contains("switched off", facts.Problems[1]);
    }

    // One small program on a pipe of its own that answers like both services; it notes how many stocks each volume question names.
    private static async Task<Service> StartAsync(List<int> parts, bool refuses = false)
    {
        var pipe = $"before-open-tests-{Guid.NewGuid():N}";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipe));
        var app = builder.Build();
        app.MapGet("/v1/before-open", (string symbols) =>
        {
            if (refuses) return Results.Text("No files yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
            var names = symbols.Split(',');
            lock (parts) parts.Add(names.Length);
            return Results.Json(new BeforeOpenAnswer(new(2026, 12, 29), Open, names.ToDictionary(name => name, _ => (StockBeforeOpen?)null)),
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        });
        app.MapGet("/v1/headlines", (string stocks, string funds) => new StockHeadlineAnswer([.. $"{stocks},{funds}".Split(',').Select(Headline)], null));
        await app.StartAsync();
        return new(app, pipe);
    }

    // A good headline about one stock.
    private static StockHeadline Headline(string name) => new(name, name + " raises its outlook", "Fixture", Open, Open, 0.8m);

    private sealed record Service(WebApplication App, string Pipe) : IAsyncDisposable
    {
        /// <summary>Stops the small program.</summary>
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }
}
