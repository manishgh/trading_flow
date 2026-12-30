using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class MarketPredictorHttpClientTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetAsync_WhenEndpointIsNotConfigured_DoesNotSendRequest()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Request was not expected."));
        var client = CreateClient(handler, configured: false);

        var result = await client.GetAsync("MU", "auto", CancellationToken.None);

        Assert.Equal("not_configured", result.AvailabilityStatus);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task GetAsync_MapsValidPromotedSwingEvidence()
    {
        var handler = new StubHandler(_ => JsonResponse(ValidSwingPayload(Now.AddSeconds(-5))));
        var client = CreateClient(handler);

        var result = await client.GetAsync("mu", "auto", CancellationToken.None);

        Assert.Equal("available", result.AvailabilityStatus);
        Assert.True(result.IsValidPromotedEvidence);
        Assert.Equal("MU", result.Ticker);
        Assert.NotNull(result.Swing);
        Assert.Equal("10b", result.ResolvedHorizon);
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData("5d")]
    [InlineData("30m")]
    [InlineData("10d")]
    public async Task GetAsync_RejectsWrongSwingHorizon(string horizon)
    {
        var payload = ValidSwingPayload(Now.AddSeconds(-5)).Replace("\"10b\"", $"\"{horizon}\"", StringComparison.Ordinal);
        var client = CreateClient(new StubHandler(_ => JsonResponse(payload)));
        var result = await client.GetAsync("MU", "auto", CancellationToken.None);
        Assert.Equal("incompatible", result.AvailabilityStatus);
        Assert.False(result.IsValidPromotedEvidence);
    }

    [Fact]
    public async Task GetAsync_DoesNotInferHorizonFromAnotherModel()
    {
        var payload = ValidSwingPayload(Now.AddSeconds(-5)).Replace(
            "\"resolved_horizons\": {\"swing\":\"10b\"}",
            "\"resolved_horizons\": {\"other\":\"10b\"}", StringComparison.Ordinal);
        var client = CreateClient(new StubHandler(_ => JsonResponse(payload)));
        var result = await client.GetAsync("MU", "auto", CancellationToken.None);
        Assert.Equal("incompatible", result.AvailabilityStatus);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"swing\":null}")]
    [InlineData("{\"other\":{\"status\":\"promoted\"}}")]
    public async Task GetAsync_RejectsMissingOrNullSwingModel(string models)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(ValidSwingPayload(Now.AddSeconds(-5)))!;
        payload["models"] = System.Text.Json.Nodes.JsonNode.Parse(models);
        var client = CreateClient(new StubHandler(_ => JsonResponse(payload.ToJsonString())));
        var result = await client.GetAsync("MU", "auto", CancellationToken.None);
        Assert.Equal("incompatible", result.AvailabilityStatus);
        Assert.False(result.IsValidPromotedEvidence);
    }

    [Fact]
    public async Task GetAsync_RejectsMissingSwingEvidence()
    {
        var payload = ValidSwingPayload(Now.AddSeconds(-5)).Replace(
            "\"swing\": {",
            "\"swing_removed\": {",
            StringComparison.Ordinal);
        var handler = new StubHandler(_ => JsonResponse(payload));
        var client = CreateClient(handler);

        var result = await client.GetAsync("MU", "auto", CancellationToken.None);

        Assert.Equal("invalid", result.AvailabilityStatus);
        Assert.Contains("Swing prediction", result.AvailabilityReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetAsync_RejectsStaleEvidence()
    {
        var handler = new StubHandler(_ => JsonResponse(ValidSwingPayload(Now.AddMinutes(-16))));
        var client = CreateClient(handler);

        var result = await client.GetAsync("MU", "auto", CancellationToken.None);

        Assert.Equal("stale", result.AvailabilityStatus);
        Assert.False(result.IsValidPromotedEvidence);
    }

    [Fact]
    public async Task GetAsync_RejectsIncompatiblePayload()
    {
        var handler = new StubHandler(_ => JsonResponse("{not-json"));
        var client = CreateClient(handler);

        var result = await client.GetAsync("MU", "auto", CancellationToken.None);

        Assert.Equal("incompatible", result.AvailabilityStatus);
    }

    [Fact]
    public async Task GetHealthAsync_MapsReadyAndNotConfiguredStates()
    {
        var readyHandler = new StubHandler(_ => JsonResponse("{\"status\":\"ready\",\"reason\":\"models promoted\"}"));
        var readyClient = CreateClient(readyHandler);
        var notConfiguredClient = CreateClient(new StubHandler(_ => throw new InvalidOperationException()), configured: false);

        var ready = await readyClient.GetHealthAsync(CancellationToken.None);
        var notConfigured = await notConfiguredClient.GetHealthAsync(CancellationToken.None);

        Assert.Equal("ready", ready.Status);
        Assert.Equal("not configured", notConfigured.Status);
    }

    [Fact]
    public async Task GetHealthAsync_WhenLegacyReadyReturns503_VerifiesThreeCohortCatalogAndAllLatestShadows()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["NVDA"];
        fake.Shortlists["midcap_liquid"] = ["ANET"];
        fake.Shortlists["catalyst_earnings"] = ["CRM"];

        var health = await fake.CreateClient().GetHealthAsync(CancellationToken.None);

        Assert.Equal("ready", health.Status);
        Assert.Contains("Verified 3-cohort research service ready", health.Detail);
        Assert.Contains("2026-12-09 -> entry 2026-12-10", health.Detail);
        Assert.Contains("snapshot aaaaaaaaaaaa", health.Detail);
        Assert.All(fake.Requests.Where(r => r.PathAndQuery.StartsWith("/v1/research/", StringComparison.Ordinal)),
            req => Assert.Equal("Bearer test-token", req.Authorization));
        Assert.Contains(fake.Requests, r => r.PathAndQuery == "/v1/research/cohorts");
        foreach (var cohort in MarketPredictorCohorts.All)
        {
            Assert.Contains(fake.Requests, r => r.PathAndQuery == $"/v1/research/cohorts/latest-shadow?cohort={cohort}&top_k=1");
        }

        // Plain-text 503 with Content-Type: text/plain must not throw NotSupportedException.
        fake.LegacyHealthBody = "503 Service Unavailable";
        fake.LegacyHealthMediaType = "text/plain";
        var plainText503 = await fake.CreateClient().GetHealthAsync(CancellationToken.None);
        Assert.Equal("ready", plainText503.Status);

        var shadow = await fake.CreateClient().GetLatestShadowAsync("midcap_liquid", 5, CancellationToken.None);
        Assert.Equal(482, shadow.MacroRegime?.FinraDtcCoveredSymbols);
        Assert.Equal(9, shadow.MacroRegime?.FinraDtcVetoCount);
        Assert.Equal(14, shadow.MacroRegime?.ActiveExclusionsCount);
        Assert.Equal(499, shadow.MacroRegime?.BarsAudit?.SymbolsReturned);
        Assert.Equal(312, shadow.MacroRegime?.NewsAudit?.ArticlesReturned);
    }

    [Fact]
    public async Task GetHealthAsync_WhenCohortIntegrityBoundaryParityOrShadowFails_FailsClosedToAttention()
    {
        var brokenCohort = new FakeMarketPredictor { FailingCatalogCohort = "catalyst_earnings" };
        var brokenHealth = await brokenCohort.CreateClient().GetHealthAsync(CancellationToken.None);
        Assert.Equal("attention", brokenHealth.Status);
        Assert.Contains("catalyst_earnings", brokenHealth.Detail);
        Assert.Contains("manifest_hash_mismatch", brokenHealth.Detail);

        var badBoundary = new FakeMarketPredictor { CatalogBoundary = "actionable_live" };
        var badBoundaryHealth = await badBoundary.CreateClient().GetHealthAsync(CancellationToken.None);
        Assert.Equal("attention", badBoundaryHealth.Status);
        Assert.Contains("boundary=research_only", badBoundaryHealth.Detail);

        var sp500ShadowFailed = new FakeMarketPredictor();
        sp500ShadowFailed.Failures["cohort=sp500"] = HttpStatusCode.Conflict;
        var sp500FailedHealth = await sp500ShadowFailed.CreateClient().GetHealthAsync(CancellationToken.None);
        Assert.Equal("attention", sp500FailedHealth.Status);
        Assert.Contains("sp500", sp500FailedHealth.Detail);
        Assert.Contains("HTTP 409", sp500FailedHealth.Detail);

        var unauthorized = new FakeMarketPredictor();
        unauthorized.Failures["/v1/research/cohorts"] = HttpStatusCode.Unauthorized;
        var unauthorizedHealth = await unauthorized.CreateClient().GetHealthAsync(CancellationToken.None);
        Assert.Equal("attention", unauthorizedHealth.Status);
        Assert.Contains("HTTP 401", unauthorizedHealth.Detail);
    }

    [Fact]
    public async Task GetBatchAsync_ScoresEveryRequestedSymbolFromOneRequest()
    {
        var handler = new StubHandler(_ => JsonResponse(ValidSwingPayload(Now.AddSeconds(-5), "MU", "NVDA")));
        var client = CreateClient(handler);

        var results = await client.GetBatchAsync(["mu", "NVDA"], "auto", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("available", results["MU"].AvailabilityStatus);
        Assert.Equal("available", results["NVDA"].AvailabilityStatus);
    }

    [Fact]
    public async Task GetBatchAsync_ReturnsUnavailableForASymbolTheServiceOmitted()
    {
        // A symbol the service did not answer for must come back as unavailable
        // evidence, not be missing: an absent row would read as "no signal"
        // rather than "no answer".
        var handler = new StubHandler(_ => JsonResponse(ValidSwingPayload(Now.AddSeconds(-5), "MU")));
        var client = CreateClient(handler);

        var results = await client.GetBatchAsync(["MU", "NVDA"], "auto", CancellationToken.None);

        Assert.Equal("available", results["MU"].AvailabilityStatus);
        Assert.Equal("invalid", results["NVDA"].AvailabilityStatus);
        Assert.Contains("No prediction", results["NVDA"].AvailabilityReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetBatchAsync_ChunksToTheServiceTickerCap()
    {
        var tickers = Enumerable.Range(0, 150).Select(index => $"AA{index:D3}").ToArray();
        var handler = new StubHandler(_ => JsonResponse(ValidSwingPayload(Now.AddSeconds(-5), "AA000")));
        var client = CreateClient(handler);

        var results = await client.GetBatchAsync(tickers, "auto", CancellationToken.None);

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(150, results.Count);
    }

    [Fact]
    public async Task GetBatchAsync_WhenABatchFails_DegradesThatBatchRatherThanThrowing()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var client = CreateClient(handler);

        var results = await client.GetBatchAsync(["MU", "NVDA"], "auto", CancellationToken.None);

        Assert.All(results.Values, result => Assert.Equal("unavailable", result.AvailabilityStatus));
    }

    [Fact]
    public async Task GetBatchAsync_RecordsAnUnusableSymbolWithoutCallingTheService()
    {
        var handler = new StubHandler(_ => JsonResponse(ValidSwingPayload(Now.AddSeconds(-5), "MU")));
        var client = CreateClient(handler);

        var results = await client.GetBatchAsync(["MU", "not a ticker"], "auto", CancellationToken.None);

        Assert.Equal("available", results["MU"].AvailabilityStatus);
        Assert.Equal("invalid", results["NOT A TICKER"].AvailabilityStatus);
    }

    private const string FixtureSha256 = "59288471c249b0422443f0a68ce7623f4b03956826877ad1158dc79ebf1fea51";
    private static readonly DateTimeOffset FixtureTime = new(2026, 7, 8, 22, 5, 5, TimeSpan.Zero);

    private static string FixturePath => Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "Contracts", "swing_prediction_response.json");

    // Market Predictor removed its copy when it retired this response (its commit d52370f), so only our copy is checked.
    [Fact]
    public void GoldenFixture_MatchesPublishedHash()
    {
        var copy = File.ReadAllBytes(FixturePath);
        Assert.Equal(FixtureSha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(copy)));
    }

    [Theory]
    [InlineData("T000", "positive_setup", null, null)]
    [InlineData("T059", "ranked_candidate", null, null)]
    [InlineData("T060", "abstain", "live_inputs_incomplete", "inputs incomplete at the decision")]
    [InlineData("T061", "abstain", "sector_peer_floor", "too few eligible sector peers for ranking")]
    [InlineData("MISSING", "abstain", "out_of_universe", "not in the point-in-time universe")]
    public async Task GetAsync_GoldenFixtureRetainsEachOutcome(
        string ticker, string signal, string? reason, string? displayReason)
    {
        var payload = await File.ReadAllTextAsync(FixturePath);
        var handler = new StubHandler(_ => JsonResponse(payload));
        var client = CreateClient(handler, now: FixtureTime);

        var result = await client.GetAsync(ticker, "auto", CancellationToken.None);

        AssertGoldenOutcome(result, ticker, signal, reason, displayReason);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task GetBatchAsync_GoldenFixtureRetainsAllFiveOutcomes()
    {
        var payload = await File.ReadAllTextAsync(FixturePath);
        var handler = new StubHandler(_ => JsonResponse(payload));
        var client = CreateClient(handler, now: FixtureTime);
        var results = await client.GetBatchAsync(["T000", "T059", "T060", "T061", "MISSING"], "auto", CancellationToken.None);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(5, results.Count);
        AssertGoldenOutcome(results["T000"], "T000", "positive_setup", null, null);
        AssertGoldenOutcome(results["T059"], "T059", "ranked_candidate", null, null);
        AssertGoldenOutcome(results["T060"], "T060", "abstain", "live_inputs_incomplete", "inputs incomplete at the decision");
        AssertGoldenOutcome(results["T061"], "T061", "abstain", "sector_peer_floor", "too few eligible sector peers for ranking");
        AssertGoldenOutcome(results["MISSING"], "MISSING", "abstain", "out_of_universe", "not in the point-in-time universe");
    }

    private static void AssertGoldenOutcome(
        MarketPredictorResult result, string ticker, string signal, string? reason, string? displayReason)
    {
        Assert.Equal("available", result.AvailabilityStatus);
        Assert.Equal("market_predictor.prediction.v1", result.Contract);
        Assert.Equal(ticker, result.Ticker);
        Assert.Equal("10b", result.ResolvedHorizon);
        Assert.Equal(signal, result.FinalSignal);
        var swing = Assert.IsType<PredictorSwingPrediction>(result.Swing);
        Assert.Equal(signal, swing.Signal);
        Assert.NotNull(result.Model);
        Assert.Equal("2026-01-05", result.Model.TrainingDataEnd);
        if (reason is null)
        {
            Assert.True(result.IsValidPromotedEvidence);
            Assert.Empty(result.Errors);
            Assert.Equal(0.72m, swing.Probability);
            Assert.Equal(ticker == "T000" ? 1 : 60, swing.Rank);
        }
        else
        {
            Assert.False(result.IsValidPromotedEvidence);
            Assert.Equal("invalid", result.ReadinessStatus);
            Assert.Equal(reason, Assert.Single(result.Errors));
            Assert.Null(swing.Probability);
            Assert.Null(swing.DecisionScore);
            Assert.Null(swing.Rank);
            Assert.Equal(displayReason, result.ErrorSummary);
            // The Android API retains the exact code and nullable evidence;
            // its reason view uses the shared presentation formatter.
            var mobile = SymbolIntelligenceService.MapEvidence(result);
            Assert.Equal("available", mobile.AvailabilityStatus);
            Assert.Contains(reason, mobile.ReadinessReasons);
            Assert.Contains(displayReason!, mobile.ReadinessReasons.Select(
                TradingFlow.Contracts.Evidence.PredictorEvidenceDisplay.FormatReason));
            Assert.NotNull(mobile.Swing);
            Assert.Null(mobile.Swing.Probability);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("market_predictor.other")]
    [InlineData("market_predictor.prediction")]
    [InlineData("market_predictor.prediction.v4")]
    [InlineData("market_predictor.prediction.v3")]
    [InlineData("MARKET_PREDICTOR.PREDICTION.V4")]
    [InlineData("MARKET_PREDICTOR.PREDICTION")]
    public async Task BothRequestPaths_RejectUnsupportedContracts(string? contract)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(ValidSwingPayload(Now))!;
        payload["contract_version"] = contract;
        await AssertIncompatibleContractAsync(payload.ToJsonString());
    }

    [Fact]
    public async Task BothRequestPaths_RejectMissingContract()
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(ValidSwingPayload(Now))!.AsObject();
        Assert.True(payload.Remove("contract_version"));
        await AssertIncompatibleContractAsync(payload.ToJsonString());
    }

    private static async Task AssertIncompatibleContractAsync(string payload)
    {
        var client = CreateClient(new StubHandler(_ => JsonResponse(payload)));
        var single = await client.GetAsync("MU", "auto", CancellationToken.None);
        var batch = await client.GetBatchAsync(["MU"], "auto", CancellationToken.None);
        foreach (var result in new[] { single, batch["MU"] })
        {
            Assert.Equal("incompatible", result.AvailabilityStatus);
            Assert.Empty(result.Contract);
            Assert.Null(result.Swing);
            Assert.False(result.IsValidPromotedEvidence);
        }
    }

    [Theory]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task BothRequestPaths_RejectWrongContractType(string value)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(ValidSwingPayload(Now))!;
        payload["contract_version"] = System.Text.Json.Nodes.JsonNode.Parse(value);
        await AssertIncompatibleContractAsync(payload.ToJsonString());
    }

    [Fact]
    public async Task BothRequestPaths_DoNotAcceptTheRetiredContractField()
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(ValidSwingPayload(Now))!.AsObject();
        Assert.True(payload.Remove("contract_version"));
        payload["contract"] = "market_predictor.prediction.v1";
        await AssertIncompatibleContractAsync(payload.ToJsonString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{not-json")]
    public async Task BothRequestPaths_RejectMalformedResponse(string payload)
    {
        await AssertIncompatibleContractAsync(payload);
    }

    [Fact]
    public async Task GoldenFixture_ProjectsTheContractNameToMobileJson()
    {
        var payload = await File.ReadAllTextAsync(FixturePath);
        var client = CreateClient(new StubHandler(_ => JsonResponse(payload)), now: FixtureTime);
        var result = await client.GetAsync("T060", "auto", CancellationToken.None);
        var mobile = SymbolIntelligenceService.MapEvidence(result);
        var json = System.Text.Json.JsonSerializer.Serialize(mobile,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("market_predictor.prediction.v1", root.GetProperty("contract").GetString());
        Assert.False(root.TryGetProperty("contractVersion", out _));
        Assert.Equal("available", root.GetProperty("availabilityStatus").GetString());
        Assert.Equal("abstain", root.GetProperty("finalSignal").GetString());
        Assert.Contains("live_inputs_incomplete", root.GetProperty("readinessReasons").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, root.GetProperty("swing").GetProperty("probability").ValueKind);
    }

    [Fact]
    public async Task BothRequestPaths_SendOnlyPublishedSwingRequestFields()
    {
        var payload = await File.ReadAllTextAsync(FixturePath);
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/predictions/swing", request.RequestUri!.AbsolutePath);
            return JsonResponse(payload);
        });
        var client = CreateClient(handler, now: FixtureTime);
        await client.GetAsync("t000", "auto", CancellationToken.None);
        await client.GetBatchAsync(["T000", "T059", "T060", "T061", "MISSING"], "auto", CancellationToken.None);

        var bodies = handler.RequestBodies;
        Assert.Equal(2, bodies.Count);
        for (var index = 0; index < bodies.Count; index++)
        {
            using var document = System.Text.Json.JsonDocument.Parse(bodies[index]);
            var root = document.RootElement;
            Assert.Equal(["as_of", "horizon", "mode", "tickers"], root.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal));
            Assert.Equal("swing", root.GetProperty("mode").GetString());
            Assert.Equal("auto", root.GetProperty("horizon").GetString());
            Assert.Equal(FixtureTime, root.GetProperty("as_of").GetDateTimeOffset());
            Assert.Equal(index == 0 ? ["T000"] : ["T000", "T059", "T060", "T061", "MISSING"],
                root.GetProperty("tickers").EnumerateArray().Select(item => item.GetString()));
        }
    }

    [Fact]
    public async Task GetBatchAsync_IncompatibleBatchDoesNotDiscardLaterEvidence()
    {
        var calls = 0;
        var client = CreateClient(new StubHandler(_ => JsonResponse(++calls == 1
            ? "{not-json"
            : ValidSwingPayload(Now, "AA100"))));
        var tickers = Enumerable.Range(0, 101).Select(index => $"AA{index:D3}").ToArray();
        var results = await client.GetBatchAsync(tickers, "auto", CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(101, results.Count);
        Assert.All(tickers.Take(100), ticker => Assert.Equal("incompatible", results[ticker].AvailabilityStatus));
        Assert.Equal("available", results["AA100"].AvailabilityStatus);
    }

    [Fact]
    public async Task GetLatestShadowAsync_ReadsVerifiedShortlistWithBearerAndKeepsNullsAsNull()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["nvda", "MSFT"];
        fake.Cohorts["sp500"] = new() { ["MSFT"] = new(DaysToCover: null, OvernightBinary: null, CatalystState: null, AtrPct: null) };

        var shortlist = await fake.CreateClient().GetLatestShadowAsync("sp500", 2, CancellationToken.None);

        Assert.True(shortlist.IsAvailable, shortlist.AvailabilityReason);
        Assert.True(shortlist.ResearchOnly);
        Assert.False(shortlist.Actionable);
        Assert.Equal(["NVDA", "MSFT"], shortlist.Candidates!.Select(candidate => candidate.Ticker));
        var msft = shortlist.Candidates![1];
        Assert.Null(msft.FinraDaysToCover);
        Assert.Null(msft.OvernightEarningsBinary);
        Assert.Null(msft.CatalystNewsSignal);
        Assert.Null(msft.Atr14Pct);
        Assert.Equal(-0.05m, msft.MaxUnfavorableGapPct);
        Assert.Equal(0.04m, msft.MaxChaseGapPct);
        var request = Assert.Single(fake.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/v1/research/cohorts/latest-shadow?cohort=sp500&top_k=2", request.PathAndQuery);
        Assert.Equal("Bearer test-token", request.Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized", "HTTP 401")]
    [InlineData(HttpStatusCode.Forbidden, "unauthorized", "HTTP 403")]
    [InlineData(HttpStatusCode.Conflict, "unavailable", "HTTP 409")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unavailable", "HTTP 503")]
    public async Task GetLatestShadowAsync_FailsClosedOnHttpErrors(HttpStatusCode status, string expectedStatus, string reason)
    {
        var fake = new FakeMarketPredictor();
        fake.Failures["latest-shadow"] = status;

        var shortlist = await fake.CreateClient().GetLatestShadowAsync("midcap_liquid", 5, CancellationToken.None);

        Assert.False(shortlist.IsAvailable);
        Assert.Equal(expectedStatus, shortlist.AvailabilityStatus);
        Assert.Contains(reason, shortlist.AvailabilityReason);
        Assert.Empty(shortlist.Candidates!);
    }

    [Theory]
    [InlineData("\"actionable\":false,\"bundle", "\"actionable\":true,\"bundle", "research_only=true and actionable=false")]
    [InlineData("\"research_only\":true", "\"research_only\":false", "research_only=true and actionable=false")]
    [InlineData("\"recorded_at_utc\":\"2026-12-09T21:30:00Z\"", "\"recorded_at_utc\":\"2026-12-10T15:00:00Z\"", "not a pre-entry snapshot")]
    [InlineData("\"cohort\":\"sp500\"", "\"cohort\":\"midcap_liquid\"", "not the requested")]
    [InlineData("\"snapshot_manifest_sha256\":\"aaaa", "\"snapshot_manifest_sha256\":\"zzzz", "SHA-256")]
    public async Task GetLatestShadowAsync_RejectsResponsesOutsideTheResearchContract(string find, string replace, string reason)
    {
        var payload = FakeMarketPredictor.ShortlistJson("sp500", ("NVDA", new FakeMarketPredictor.MonitorSpec()));
        Assert.Contains(find, payload);
        var client = CreateClient(new StubHandler(_ => JsonResponse(payload.Replace(find, replace, StringComparison.Ordinal))), now: new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero));

        var shortlist = await client.GetLatestShadowAsync("sp500", 5, CancellationToken.None);

        Assert.Equal("incompatible", shortlist.AvailabilityStatus);
        Assert.Contains(reason, shortlist.AvailabilityReason);
    }

    [Fact]
    public async Task GetLatestShadowAsync_MalformedJsonAndTimeoutAreUnavailableNotEmpty()
    {
        var malformed = await CreateClient(new StubHandler(_ => JsonResponse("{\"cohort\": [")))
            .GetLatestShadowAsync("sp500", 5, CancellationToken.None);
        Assert.Equal("incompatible", malformed.AvailabilityStatus);

        var timedOut = await new MarketPredictorHttpClient(
                new HttpClient(new DelayHandler()) { BaseAddress = new Uri("http://predictor.test/") },
                new MarketPredictorOptions(new Uri("http://predictor.test/"), TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(15)),
                new FixedTimeProvider(Now), NullLogger<MarketPredictorHttpClient>.Instance)
            .GetLatestShadowAsync("catalyst_earnings", 5, CancellationToken.None);
        Assert.Equal("unavailable", timedOut.AvailabilityStatus);
        Assert.Contains("did not answer", timedOut.AvailabilityReason);
        Assert.Empty(timedOut.Candidates!);
    }

    [Fact]
    public async Task GetLatestShadowAsync_RefusesUnknownCohortAndUnconfiguredEndpointWithoutRequest()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Request was not expected."));
        Assert.Equal("invalid_request", (await CreateClient(handler).GetLatestShadowAsync("nasdaq", 5, CancellationToken.None)).AvailabilityStatus);
        Assert.Equal("invalid_request", (await CreateClient(handler).GetLatestShadowAsync("sp500", 101, CancellationToken.None)).AvailabilityStatus);
        Assert.Equal("not_configured", (await CreateClient(handler, configured: false).GetLatestShadowAsync("sp500", 5, CancellationToken.None)).AvailabilityStatus);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task MonitorAsync_BatchesAtOneHundredUniqueTickersHeldFirstAndKeepsEveryTicker()
    {
        var fake = new FakeMarketPredictor();
        var watch = Enumerable.Range(0, 150).Select(index => $"W{index:D3}").ToArray();
        fake.Cohorts["sp500"] = watch.Concat(["HELD"]).ToDictionary(ticker => ticker, _ => new FakeMarketPredictor.MonitorSpec());

        var result = await fake.CreateClient().MonitorAsync("sp500",
            [new CohortMonitorPosition("held", new DateOnly(2026, 12, 1))], [.. watch, "HELD", "W000", "bad symbol"], CancellationToken.None);

        Assert.True(result.IsAvailable, result.AvailabilityReason);
        Assert.True(result.IsLive);
        Assert.Equal(2, fake.Requests.Count);
        var first = System.Text.Json.Nodes.JsonNode.Parse(fake.Requests[0].Body!)!;
        Assert.Equal("HELD", first["positions"]![0]!["ticker"]!.GetValue<string>());
        Assert.Equal("2026-12-01", first["positions"]![0]!["entry_date"]!.GetValue<string>());
        Assert.Equal(99, first["watchlist"]!.AsArray().Count);
        Assert.True(first["exclude_binary_biotech"]!.GetValue<bool>());
        Assert.Equal(51, System.Text.Json.Nodes.JsonNode.Parse(fake.Requests[1].Body!)!["watchlist"]!.AsArray().Count);
        Assert.Equal(152, result.Items.Count);
        Assert.True(result.Items.Single(item => item.Ticker == "HELD").CurrentlyHeld);
        Assert.Equal("invalid_ticker", result.Items.Single(item => item.Ticker == "BAD SYMBOL").Status);
        Assert.All(fake.Requests, request => Assert.Equal("Bearer test-token", request.Authorization));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task MonitorAsync_AnyFailedBatchMakesTheWholeResultUnavailable(HttpStatusCode status)
    {
        var calls = 0;
        StubHandler handler = null!;
        handler = new StubHandler(_ =>
        {
            if (++calls == 2) return new HttpResponseMessage(status);
            var body = System.Text.Json.Nodes.JsonNode.Parse(handler.RequestBodies[^1])!;
            return JsonResponse(MonitorBody(body["watchlist"]!.AsArray().Select(node => node!.GetValue<string>())));
        });
        var client = CreateClient(handler);

        var result = await client.MonitorAsync("sp500", [], Enumerable.Range(0, 120).Select(index => $"T{index:D3}").ToArray(), CancellationToken.None);

        Assert.False(result.IsAvailable);
        Assert.Contains($"HTTP {(int)status}", result.AvailabilityReason);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task MonitorAsync_RejectsBatchesFromDifferentSnapshotsAndMarksOmittedTickers()
    {
        var calls = 0;
        StubHandler mixedHandler = null!;
        mixedHandler = new StubHandler(_ =>
        {
            var body = System.Text.Json.Nodes.JsonNode.Parse(mixedHandler.RequestBodies[^1])!;
            var json = MonitorBody(body["watchlist"]!.AsArray().Select(node => node!.GetValue<string>()));
            return JsonResponse(++calls == 2 ? json.Replace("2026-12-09", "2026-12-10", StringComparison.Ordinal) : json);
        });
        var mixed = await CreateClient(mixedHandler).MonitorAsync("sp500", [], Enumerable.Range(0, 101).Select(index => $"T{index:D3}").ToArray(), CancellationToken.None);
        Assert.Equal("incompatible", mixed.AvailabilityStatus);
        Assert.Contains("different sessions or snapshots", mixed.AvailabilityReason);

        var omitted = await CreateClient(new StubHandler(_ => JsonResponse(MonitorBody(["AAPL"]))))
            .MonitorAsync("sp500", [], ["AAPL", "MSFT"], CancellationToken.None);
        Assert.True(omitted.IsAvailable);
        var missing = omitted.Items.Single(item => item.Ticker == "MSFT");
        Assert.Equal("not_returned", missing.Status);
        Assert.Null(missing.FinraDaysToCover);
        Assert.Null(missing.OvernightEarningsBinary);

        var unverifiedSha = await CreateClient(new StubHandler(_ => JsonResponse(
                MonitorBody(["AAPL"]).Replace(FakeMarketPredictor.SnapshotSha, "not-a-sha256", StringComparison.Ordinal))))
            .MonitorAsync("sp500", [], ["AAPL"], CancellationToken.None);
        Assert.Equal("incompatible", unverifiedSha.AvailabilityStatus);
        Assert.Contains("SHA-256", unverifiedSha.AvailabilityReason);

        var unconfiguredEmpty = await CreateClient(new StubHandler(_ => throw new InvalidOperationException("No call expected.")), configured: false)
            .MonitorAsync("sp500", [], [], CancellationToken.None);
        Assert.Equal("not_configured", unconfiguredEmpty.AvailabilityStatus);
    }

    // Market Predictor's real answer of 28 December 2026: one stock of its list and one it no longer follows. The reader must
    // find every field the automatic buyer decides on, and the missing parity mark must stay "unknown", never "yes".
    [Fact]
    public async Task MonitorAsync_ReadsMarketPredictorsRealAnswer()
    {
        var body = await File.ReadAllTextAsync(Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Tests", "Fixtures", "market-predictor-monitor-2026-12-28.json"));

        var answer = await CreateClient(new StubHandler(_ => JsonResponse(body))).MonitorAsync("midcap_liquid",
            [new("GEO", new DateOnly(2026, 12, 28)), new("ABNB", new DateOnly(2026, 12, 17))], [], CancellationToken.None);

        Assert.True(answer.IsLive, answer.AvailabilityReason);
        Assert.Equal(("2026-12-28", "2026-12-29"), (answer.SessionDate, answer.IntendedEntryDate));
        Assert.Equal((true, false), (answer.MacroRegime!.Available, answer.MacroRegime.Macro2Of3Stress));
        var followed = answer.Items.Single(item => item.Ticker == "GEO");
        Assert.Equal((true, "BUY", (bool?)false, (bool?)false),
            (followed.IsMonitored, followed.CombinedSignalAction, followed.FinraDtcVeto, followed.CatalystNewsSignal!.NegativeNewsOrFilingTrigger));
        var dropped = answer.Items.Single(item => item.Ticker == "ABNB");
        Assert.Equal(("out_of_universe", "UNAVAILABLE", (bool?)null), (dropped.Status, dropped.CombinedSignalAction, dropped.FinraDtcVeto));
    }

    // Two answers for one stock, a stock nobody asked about, or a changed entry day in a later part: none of it is used.
    [Theory]
    [InlineData("twice", "AAPL more than once")]
    [InlineData("foreign", "TSLA, which was not requested")]
    [InlineData("other_entry_day", "different sessions or snapshots")]
    public async Task MonitorAsync_RejectsAnswersThatDoNotFitTheQuestion(string fault, string problem)
    {
        var calls = 0;
        StubHandler handler = null!;
        handler = new StubHandler(_ =>
        {
            var asked = System.Text.Json.Nodes.JsonNode.Parse(handler.RequestBodies[^1])!["watchlist"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
            var last = ++calls == 2;
            var body = MonitorBody(last && fault == "twice" ? [.. asked, "AAPL"] : last && fault == "foreign" ? [.. asked, "TSLA"] : asked);
            return JsonResponse(last && fault == "other_entry_day" ? body.Replace("2026-12-10", "2026-12-11", StringComparison.Ordinal) : body);
        });

        var result = await CreateClient(handler).MonitorAsync("sp500", [],
            [.. Enumerable.Range(0, 100).Select(index => $"T{index:D3}"), "AAPL"], CancellationToken.None);

        Assert.Equal("incompatible", result.AvailabilityStatus);
        Assert.Contains(problem, result.AvailabilityReason);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task ClientFactoryCtor_RotatesPerCallWrappersAndAttachesBearerHeader()
    {
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["NVDA"];
        var created = 0;
        var baseUri = new Uri("http://predictor.test/");
        var client = new MarketPredictorHttpClient(
            () => { created++; return new HttpClient(fake, disposeHandler: false); },
            new MarketPredictorOptions(baseUri, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(15), "rotating-token"),
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)),
            NullLogger<MarketPredictorHttpClient>.Instance);

        var first = await client.GetLatestShadowAsync("sp500", 1, CancellationToken.None);
        var second = await client.GetLatestShadowAsync("sp500", 1, CancellationToken.None);
        Assert.True(first.IsAvailable);
        Assert.True(second.IsAvailable);
        Assert.Equal(2, created);
        Assert.All(fake.Requests, req => Assert.Equal("Bearer rotating-token", req.Authorization));
    }

    [Fact]
    public void Options_ToStringNeverPrintsTheBearerToken()
    {
        var options = new MarketPredictorOptions(new Uri("http://127.0.0.1:8000/"), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15), "super-secret-token");
        Assert.DoesNotContain("super-secret-token", options.ToString());
        Assert.Contains("BearerToken = (set)", options.ToString());
    }

    [Fact]
    public async Task MonitorAsync_SendsExactPydanticExtraForbidKeys_AndRejectsMissingActionableOrAllInvalid()
    {
        var fake = new FakeMarketPredictor();
        fake.Cohorts["sp500"] = new() { ["NVDA"] = new(), ["AAPL"] = new() };
        var ok = await fake.CreateClient().MonitorAsync("sp500",
            [new CohortMonitorPosition("NVDA", new DateOnly(2026, 12, 1))], ["AAPL"], CancellationToken.None);
        Assert.True(ok.IsAvailable);

        using var doc = System.Text.Json.JsonDocument.Parse(fake.Requests.Single().Body!);
        var rootKeys = doc.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["cohort", "exclude_binary_biotech", "positions", "watchlist"], rootKeys);
        var posKeys = doc.RootElement.GetProperty("positions")[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["entry_date", "ticker"], posKeys);

        var allInvalid = await fake.CreateClient().MonitorAsync("sp500", [], ["bad symbol"], CancellationToken.None);
        Assert.Equal("invalid_request", allInvalid.AvailabilityStatus);
        Assert.Single(allInvalid.Items);

        var missingActionable = MonitorBody(["AAPL"]).Replace("\"actionable\":false}]}", "}]}", StringComparison.Ordinal);
        var rejected = await CreateClient(new StubHandler(_ => JsonResponse(missingActionable)))
            .MonitorAsync("sp500", [], ["AAPL"], CancellationToken.None);
        Assert.Equal("incompatible", rejected.AvailabilityStatus);
    }

    private static string MonitorBody(IEnumerable<string> watchlist) =>
        $$"""
        {"cohort":"sp500","session_date":"2026-12-09","intended_entry_date":"2026-12-10","source_mode":"live_shadow_snapshot",
         "research_only":true,"actionable":false,"snapshot_manifest_sha256":"{{FakeMarketPredictor.SnapshotSha}}",
         "macro_regime_summary":null,"monitored_positions":[],
         "monitored_watchlist":[{{String.Join(",", watchlist.Select(ticker => $$"""{"ticker":"{{ticker}}","status":"monitored","currently_held":false,"combined_signal_action":"HOLD","finra_days_to_cover":null,"actionable":false}"""))}}]}
        """;

    private sealed class DelayHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static MarketPredictorHttpClient CreateClient(StubHandler handler, bool configured = true, DateTimeOffset? now = null)
    {
        var resolvedBaseUri = new Uri("http://predictor.test/");
        var options = new MarketPredictorOptions(
            configured ? resolvedBaseUri : null,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromMinutes(15));
        return new MarketPredictorHttpClient(
            new HttpClient(handler) { BaseAddress = resolvedBaseUri },
            options,
            new FixedTimeProvider(now ?? Now),
            NullLogger<MarketPredictorHttpClient>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload, Encoding.UTF8, "application/json")
    };

    private static string ValidSwingPayload(DateTimeOffset generatedAtUtc, params string[] tickers)
    {
        var predictions = String.Join(",", (tickers.Length == 0 ? ["MU"] : tickers).Select(PredictionFor));
        return $$$"""
        {
          "contract_version": "market_predictor.prediction.v1",
          "request_id": "req-1",
          "generated_at_utc": "{{{generatedAtUtc:O}}}",
          "mode": "swing",
          "horizon": "auto",
          "resolved_horizons": {"swing":"10b"},
          "models": {"swing":{"status":"promoted","model_type":"classifier","schema_version":"1","target":"return_10_sessions"}},
          "predictions": [{{{predictions}}}],
          "errors": [],
          "snapshot_id": "snapshot-1"
        }
        """;
    }

    private static string PredictionFor(string ticker) => $$"""
      {
        "ticker": "{{ticker}}",
        "final_signal": "positive_setup",
        "readiness_status": "valid",
        "errors": [],
        "swing": {
          "probability": 0.61, "decision_score": 0.61, "signal": "positive_setup", "rank": 4,
          "return_1d": 0.01, "volume_z20": 1.2,
          "global_context": {"net_impact":0.1,"active_flashpoints":[]},
          "catalyst": {"status":"confirmed","direction":"positive","score":0.7,"event_count":1,"relevance":0.9,"minutes_since_latest":12,"reasons":[]},
          "readiness": {"status":"valid","reasons":[],"latest_price_date":"2026-07-22","price_feed":"sip","benchmark_status":"valid","market_context_status":"valid","model_status":"promoted","source_status":"valid"}
        }
      }
      """;

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.Content is not null)
            {
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return responseFactory(request);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
