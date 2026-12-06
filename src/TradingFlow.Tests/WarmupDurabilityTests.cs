using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingFlow.Web.Pages;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class WarmupDurabilityTests
{
    /// <summary>The actual Web client sends the same command key after an uncertain failure, then rotates it after acceptance.</summary>
    [Fact]
    public async Task WebRunNow_PreservesPostedRetryKeyUntilAccepted()
    {
        var keys = new List<string?>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/api/warmup/run-now", (WarmupRunNowRequestDto request) => {
            keys.Add(request.IdempotencyKey);
            return keys.Count == 1 ? Results.Json(new { message = "fixture uncertain transport" }, statusCode: 503)
                : Results.Json(new { runId = "accepted", queued = true }, statusCode: 202);
        });
        app.MapGet("/api/warmup/watchlist", () => Array.Empty<WarmupTickerIntentDto>());
        app.MapGet("/api/warmup/runs", () => Array.Empty<WarmupRunRecordDto>());
        app.MapGet("/api/warmup/jobs", () => Array.Empty<TradingFlow.Contracts.V1.WarmupQueueStatus>());
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WarmupService:BaseUrl"] = address }).Build();
            var model = new WarmupModel(new WarmupServiceClient(configuration)) { RunNowCommandKey = "same-posted-command" };
            await model.OnPostRunNowAsync(default);
            Assert.Equal("same-posted-command", model.RunNowCommandKey);
            await model.OnPostRunNowAsync(default);
            Assert.Equal(new[] { "same-posted-command", "same-posted-command" }, keys);
            Assert.NotEqual("same-posted-command", model.RunNowCommandKey);
        }
        finally { await app.StopAsync(); }
    }

    /// <summary>The Web add/run client retains its posted key after a failed response and rotates it only after acceptance.</summary>
    [Fact]
    public async Task WebAddAndRun_LostResponseRetriesTheSameCommandKey()
    {
        var keys = new List<string?>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/api/warmup/watchlist", (WarmupWatchRequestDto request) => {
            keys.Add(request.IdempotencyKey);
            return keys.Count == 1
                ? Results.Json(new { message = "fixture lost response after acceptance" }, statusCode: 503)
                : Results.Json(new WarmupAcceptedDto(request.Tickers.Count, request.Tickers.ToArray(), request.RunNow), statusCode: 202);
        });
        app.MapGet("/api/warmup/watchlist", () => Array.Empty<WarmupTickerIntentDto>());
        app.MapGet("/api/warmup/runs", () => Array.Empty<WarmupRunRecordDto>());
        app.MapGet("/api/warmup/jobs", () => Array.Empty<TradingFlow.Contracts.V1.WarmupQueueStatus>());
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["WarmupService:BaseUrl"] = address }).Build();
            var model = new WarmupModel(new WarmupServiceClient(configuration)) { TickersCsv = "MSFT", TimeframesCsv = "1d",
                WarmupDays = 45, IncludeNews = false, RunNow = true, AddCommandKey = "same-add-command" };
            await model.OnPostAddAsync(default);
            Assert.Equal("same-add-command", model.AddCommandKey);
            await model.OnPostAddAsync(default);
            Assert.Equal(new[] { "same-add-command", "same-add-command" }, keys);
            Assert.NotEqual("same-add-command", model.AddCommandKey);
        }
        finally { await app.StopAsync(); }
    }
}
