using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Web;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

/// <summary>The display-only predictions: how they are asked for, when they are refused, and the words the pages show.</summary>
public sealed class StockPredictionTests
{
    [Fact]
    public async Task Client_SendsEachStockOnce_InBatchesOf100_AndKeepsAnswersForFiveMinutes()
    {
        var fake = new FakePredictions();
        var client = fake.CreateClient();
        var symbols = Enumerable.Range(0, 150).Select(number => $"T{number}").Append("brk.b").Append("BRK-B").Append("not a ticker").ToArray();

        var first = await client.GetStockPredictionsAsync(symbols, default);
        Assert.Equal("available", first.Status);
        Assert.Equal(151, first.Stocks.Count);
        Assert.Contains("BRK-B", first.Stocks.Keys);
        Assert.Equal([100, 51], fake.Batches.Select(batch => batch.Length));

        fake.Clock.Now += TimeSpan.FromMinutes(4);
        await client.GetStockPredictionsAsync(["T1", "BRK.B"], default);
        Assert.Equal(2, fake.Batches.Count);
        fake.Clock.Now += TimeSpan.FromMinutes(2);
        await client.GetStockPredictionsAsync(["T1"], default);
        Assert.Equal(["T1"], fake.Batches[2]);
    }

    [Fact]
    public async Task Client_ReportsAStoppedService_AndAsksAgainOnlyAfter30Seconds()
    {
        var fake = new FakePredictions { Status = HttpStatusCode.ServiceUnavailable };
        var client = fake.CreateClient();

        var failed = await client.GetStockPredictionsAsync(["NVDA"], default);
        Assert.Equal("unavailable", failed.Status);
        Assert.Contains("HTTP 503", failed.Reason);
        Assert.Empty(failed.Stocks);

        fake.Status = HttpStatusCode.OK;
        Assert.Equal("unavailable", (await client.GetStockPredictionsAsync(["NVDA"], default)).Status);
        Assert.Equal(1, fake.Calls);
        fake.Clock.Now += TimeSpan.FromSeconds(31);
        Assert.Equal("available", (await client.GetStockPredictionsAsync(["NVDA"], default)).Status);
    }

    [Theory]
    [InlineData("actionable")]
    [InlineData("research_only")]
    [InlineData("sources")]
    [InlineData("other_stock")]
    [InlineData("models_without_trust")]
    public async Task Client_RefusesAnAnswerThatIsNotResearchOnlyOrIsForOtherStocks(string defect)
    {
        var fake = new FakePredictions
        {
            Change = answer =>
            {
                switch (defect)
                {
                    case "actionable": answer["actionable"] = true; break;
                    case "research_only": answer.AsObject().Remove("research_only"); break;
                    case "sources": answer.AsObject().Remove("sources"); break;
                    case "other_stock": answer["predictions"]![0]!["ticker"] = "AMD"; break;
                }
            },
            WithoutTrust = defect == "models_without_trust"
        };
        var result = await fake.CreateClient().GetStockPredictionsAsync(["NVDA"], default);
        Assert.Equal("incompatible", result.Status);
        Assert.Empty(result.Stocks);
    }

    [Fact]
    public async Task Client_MarksOnlyTheIncompletePartOfOneStockUnavailable()
    {
        var fake = new FakePredictions
        {
            Change = answer =>
            {
                var stock = answer["predictions"]![0]!;
                stock["earnings"]!["expected_move_pct"] = null;
                stock["sp500"] = new JsonObject { ["status"] = "not_covered" };
            }
        };
        var result = await fake.CreateClient().GetStockPredictionsAsync(["NVDA", "AMD"], default);
        Assert.Equal("available", result.Status);
        var broken = result.Stocks["NVDA"].Prediction;
        Assert.Equal(["unavailable", "unavailable", "predicted", "predicted"],
            [broken.Earnings!.Status!, broken.Sp500!.Status!, broken.Midcap!.Status!, result.Stocks["AMD"].Prediction.Earnings!.Status!]);
    }

    [Fact]
    public async Task Client_AfterAFailure_KeepsFreshStocks_AndPausesFromTheMomentItFailed()
    {
        var fake = new FakePredictions();
        var client = fake.CreateClient();
        await client.GetStockPredictionsAsync(["NVDA"], default);

        fake.Status = HttpStatusCode.ServiceUnavailable;
        fake.BeforeAnswer = () => { fake.Clock.Now += TimeSpan.FromSeconds(15); return Task.CompletedTask; };
        var mixed = await client.GetStockPredictionsAsync(["NVDA", "AMD"], default);
        Assert.Equal("unavailable", mixed.Status);
        Assert.Equal(["NVDA"], mixed.Stocks.Keys);

        var calls = fake.Calls;
        fake.Clock.Now += TimeSpan.FromSeconds(29);
        await client.GetStockPredictionsAsync(["AMD"], default);
        Assert.Equal(calls, fake.Calls);
    }

    [Fact]
    public async Task Client_AnswersFullyKeptStocksAtOnce_DuringAFailureAndAnotherSlowRead()
    {
        var fake = new FakePredictions();
        var client = fake.CreateClient();
        await client.GetStockPredictionsAsync(["NVDA"], default);
        var release = new TaskCompletionSource();
        fake.BeforeAnswer = () => release.Task;
        var slow = client.GetStockPredictionsAsync(["AMD"], default);
        Assert.Equal("available", (await client.GetStockPredictionsAsync(["NVDA"], default).WaitAsync(TimeSpan.FromSeconds(5))).Status);

        fake.Status = HttpStatusCode.ServiceUnavailable;
        release.SetResult();
        Assert.Equal("unavailable", (await slow).Status);
        Assert.Equal("available", (await client.GetStockPredictionsAsync(["NVDA"], default)).Status);
    }

    [Fact]
    public async Task Client_KeepsAStockInTheAnswer_WhenItsTimeRunsOutDuringTheRead()
    {
        var fake = new FakePredictions();
        var client = fake.CreateClient();
        await client.GetStockPredictionsAsync(["NVDA"], default);
        fake.Clock.Now += TimeSpan.FromSeconds(299);
        fake.BeforeAnswer = () => { fake.Clock.Now += TimeSpan.FromSeconds(5); return Task.CompletedTask; };
        Assert.Equal(["AMD", "NVDA"], (await client.GetStockPredictionsAsync(["NVDA", "AMD"], default)).Stocks.Keys.Order());
    }

    [Fact]
    public async Task Client_AnswersPagesOpenedTogetherWithOneRequest_AndACancelledPageIsNotAFailure()
    {
        var release = new TaskCompletionSource();
        var fake = new FakePredictions { BeforeAnswer = () => release.Task };
        var client = fake.CreateClient();
        using var closed = new CancellationTokenSource();
        var cancelled = client.GetStockPredictionsAsync(["NVDA"], closed.Token);
        var others = Enumerable.Range(0, 5).Select(_ => client.GetStockPredictionsAsync(["NVDA"], default)).ToArray();
        await closed.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        release.SetResult();
        Assert.All(await Task.WhenAll(others), result => Assert.Equal("available", result.Status));
        Assert.Single(fake.Batches);
    }

    [Fact]
    public async Task Client_LeavesHalfOfTheMinutesRequestsToOtherReaders()
    {
        var fake = new FakePredictions();
        var client = fake.CreateClient();
        StockPredictionResult result = await client.GetStockPredictionsAsync(["A"], default);
        for (var number = 0; number < 40; number++) result = await client.GetStockPredictionsAsync([$"T{number}"], default);
        Assert.Equal("unavailable", result.Status);
        Assert.Equal(MarketPredictorHttpClient.PredictionRequestsPerMinute, fake.Calls);
        fake.Clock.Now += TimeSpan.FromSeconds(61);
        Assert.Equal("available", (await client.GetStockPredictionsAsync(["AMD"], default)).Status);
    }

    [Fact]
    public async Task Client_WithoutAnAddress_SendsNothing()
    {
        var fake = new FakePredictions();
        var client = new MarketPredictorHttpClient(new HttpClient(fake), new MarketPredictorOptions(null, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)),
            fake.Clock, NullLogger<MarketPredictorHttpClient>.Instance);
        Assert.Equal("not_configured", (await client.GetStockPredictionsAsync(["NVDA"], default)).Status);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task Presenter_WritesBadgesPanelLinesAndEarningsText()
    {
        var view = await PresentAsync(_ => { });

        Assert.Equal(["Mid-cap 12/480", "S&P 1/174", "Earnings 5 Jan ±6.9%"], view.Badges.Select(badge => badge.Label));
        Assert.Equal(["good", "good", "muted"], view.Badges.Select(badge => badge.Tone));
        Assert.All(view.Badges, badge => Assert.Contains("not an order signal", badge.Detail));
        Assert.Equal(4, view.Lines.Count);
        Assert.Equal("−15.2% to +15.9% against SPY over 21 trading days", view.Lines[3].Headline);
        Assert.Equal(["trust midcap", "trust sp500", "trust earnings", "trust general"], view.Lines.Select(line => line.Trust));
        Assert.Equal("2027-01-05", view.Earnings.ReportDate);
        Assert.Equal("Expected move ±6.9% · likely range 2.3% to 14.1% · average past move 10.4% · last reports +12.9%, −3.1%" +
            " · up or down: coin toss · data from 22 Dec", view.Earnings.Summary);
    }

    [Fact]
    public async Task Presenter_NeverTurnsMissingValuesIntoNumbers_AndSaysWhenDataIsOld()
    {
        var view = await PresentAsync(answer =>
        {
            answer["sources"]!["earnings_and_general"]!["is_latest_session"] = false;
            var stock = answer["predictions"]![0]!;
            stock["midcap"] = new JsonObject { ["status"] = "not_covered", ["reason"] = "Not one of the liquid mid-caps." };
            stock["sp500"]!["rank"] = null;
            stock["sp500"]!["rule"] = "sell";
            stock["sp500"]!["picked"] = false;
            stock["earnings"]!["report_date"] = null;
            stock["earnings"]!["usual_move_pct"] = null;
            stock["earnings"]!["last_reports"] = new JsonArray();
            stock["general"]!["beat_spy_share_pct"] = null;
        });

        Assert.Equal(["S&P weak"], view.Badges.Select(badge => badge.Label));
        Assert.EndsWith("Data from 22 Dec, not yet updated for the latest session.", view.Lines[2].Detail);
        Assert.Equal("Not covered", view.Lines[0].Headline);
        Assert.Equal("Not one of the liquid mid-caps.", view.Lines[0].Detail);
        Assert.DoesNotContain("SPY 0%", view.Lines[3].Detail);
        Assert.Null(view.Earnings.ReportDate);
        Assert.Equal("Expected move ±6.9% · likely range 2.3% to 14.1% · up or down: coin toss" +
            " · data from 22 Dec, not yet updated for the latest session", view.Earnings.Summary);
    }

    [Theory]
    [InlineData("PARK_SPY_STRESS", "the model picks no mid-caps while the market is stressed")]
    [InlineData("AVOID_OVERNIGHT_BINARY", "ruled out by the model: earnings report due")]
    [InlineData("SOME_NEW_CODE", "no plain description for the model's decision")]
    public async Task Presenter_NeverShowsInternalCodesOrAnInstruction(string action, string words)
    {
        var view = await PresentAsync(answer =>
        {
            answer["predictions"]![0]!["midcap"]!["action"] = action;
            answer["predictions"]![0]!["midcap"]!["explanation"] = "Market stress rule is active; hold SPY instead.";
        });
        Assert.Equal("Rank 12 of 480 · " + words, view.Lines[0].Headline);
        Assert.DoesNotContain("hold SPY", view.Lines[0].Detail + view.Badges[0].Detail);
        Assert.Equal("muted", view.Badges[0].Tone);
    }

    [Fact]
    public async Task Presenter_PutsTheDateOnABadgeFromAnOlderNight()
    {
        var view = await PresentAsync(answer => answer["sources"]!["midcap_and_sp500"]!["is_latest_session"] = false);
        Assert.Equal("Mid-cap 12/480 (from 22 Dec)", view.Badges[0].Label);
        Assert.Equal(["muted", "muted"], view.Badges.Take(2).Select(badge => badge.Tone));
    }

    // The host asks for sign-in by default, as the site does, so this fails if the route loses its exception.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_GivesThePublicPageEarningsOnly_ReportsFailureAsNormalAnswer_AndLimitsTheList(bool signedIn)
    {
        var fake = new FakePredictions();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("Cookies").AddCookie("Cookies");
        builder.Services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);
        builder.Services.AddSingleton(fake.CreateClient());
        await using var app = builder.Build();
        app.UseAuthentication();
        if (signedIn)
            app.Use((context, next) =>
            {
                context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"));
                return next(context);
            });
        app.UseAuthorization();
        app.MapStockPredictionEndpoints();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var answer = await http.GetFromJsonAsync<JsonElement>("/api/stock-predictions?tickers=NVDA,BRK.B");
        Assert.Equal("available", answer.GetProperty("status").GetString());
        Assert.Equal(["BRK-B", "NVDA"], answer.GetProperty("stocks").EnumerateArray().Select(stock => stock.GetProperty("ticker").GetString()).Order());
        var first = answer.GetProperty("stocks")[0];
        Assert.Equal(signedIn ? 3 : 0, first.GetProperty("badges").GetArrayLength());
        Assert.Equal(signedIn ? 4 : 0, first.GetProperty("lines").GetArrayLength());
        Assert.StartsWith("Expected move", first.GetProperty("earnings").GetProperty("summary").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/stock-predictions")).StatusCode);
        var tooMany = String.Join(',', Enumerable.Range(0, 101).Select(number => $"T{number}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/stock-predictions?tickers=" + tooMany)).StatusCode);

        fake.Status = HttpStatusCode.Unauthorized;
        var refused = await http.GetFromJsonAsync<JsonElement>("/api/stock-predictions?tickers=AMD");
        Assert.Equal("unauthorized", refused.GetProperty("status").GetString());
        Assert.Equal(0, refused.GetProperty("stocks").GetArrayLength());
        Assert.Equal(!signedIn, refused.GetProperty("reason").GetString() == "Market Predictor gives no predictions right now.");
    }

    private static async Task<StockPredictionView> PresentAsync(Action<JsonNode> change)
    {
        var result = await new FakePredictions { Change = change }.CreateClient().GetStockPredictionsAsync(["NVDA"], default);
        Assert.Equal("available", result.Status);
        return StockPredictionPresenter.Present(result.Stocks["NVDA"], result.Trust);
    }

    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>In-memory stand-in for the two prediction routes; the numbers are invented.</summary>
    private sealed class FakePredictions : HttpMessageHandler
    {
        public MovableClock Clock { get; } = new();
        public List<string[]> Batches { get; } = [];
        public int Calls { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Func<Task> BeforeAnswer { get; set; } = () => Task.CompletedTask;
        public bool WithoutTrust { get; init; }
        public Action<JsonNode> Change { get; init; } = _ => { };

        public MarketPredictorHttpClient CreateClient() => new(new HttpClient(this),
            new MarketPredictorOptions(new Uri("http://predictor.test/"), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(15), "test-token"),
            Clock, NullLogger<MarketPredictorHttpClient>.Instance);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            await BeforeAnswer().WaitAsync(cancellationToken);
            if (Status != HttpStatusCode.OK) return new HttpResponseMessage(Status);
            if (request.RequestUri!.AbsolutePath == "/v1/research/predictions/models")
                return Json(new JsonObject
                {
                    ["research_only"] = true, ["actionable"] = false,
                    ["models"] = new JsonArray(new[] { "midcap", "sp500", "earnings", "general" }.Take(WithoutTrust ? 3 : 4)
                        .Select(name => (JsonNode)new JsonObject { ["model"] = name, ["trust"] = "trust " + name }).ToArray())
                });
            Assert.Equal("/v1/research/predictions", request.RequestUri.AbsolutePath);
            var tickers = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["tickers"]!.AsArray()
                .Select(ticker => ticker!.GetValue<string>()).ToArray();
            Batches.Add(tickers);
            var answer = JsonNode.Parse("""
                {"research_only":true,"actionable":false,"sources":{
                  "midcap_and_sp500":{"decision_date":"2026-12-22","next_session":"2026-12-23","is_latest_session":true,"problem":null},
                  "earnings_and_general":{"decision_date":"2026-12-22","next_session":"2026-12-23","is_latest_session":true,"problem":null}}}
                """)!;
            answer["predictions"] = new JsonArray(tickers.Select(Stock).ToArray());
            Change(answer);
            return Json(answer);
        }

        private static JsonNode Stock(string ticker)
        {
            var stock = JsonNode.Parse("""
                {"midcap":{"status":"predicted","rank":12,"stocks_ranked":480,"score":1.2,"action":"BUY","explanation":"Rank #12 is within the top 15.","close_usd":12.98,"next_report_date":null},
                 "sp500":{"status":"predicted","rank":1,"companies_ranked":174,"score":1.9,"rule":"may_buy","explanation":"Strong enough to be bought.","picked":true,"scored_ticker":"PANW","close_usd":492.88},
                 "earnings":{"status":"predicted","report_date":"2027-01-05","report_time":"after_close","reaction_session":"2027-01-06","expected_move_pct":6.9,"move_low_pct":2.3,"move_high_pct":14.1,"usual_move_pct":10.4,"past_reports":4,"up_share_pct":49.3,
                   "last_reports":[{"session":"2026-10-27","move_against_spy_pct":12.86},{"session":"2026-07-28","move_against_spy_pct":-3.1}]},
                 "general":{"status":"predicted","close_usd":12.98,"range_low_pct":-15.2,"range_high_pct":15.9,"rank_pct":64.8,"beat_spy_share_pct":47.5,"volatility_20d_pct":2.76}}
                """)!;
            stock["ticker"] = ticker;
            return stock;
        }

        private static HttpResponseMessage Json(JsonNode body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
