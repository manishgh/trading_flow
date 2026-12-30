using System.Net;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Orders;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Tests;

public class AlpacaBrokerClientTests : IDisposable
{
    private readonly string archiveRoot = Path.Combine(
        Path.GetTempPath(),
        "trading-flow-alpaca-broker-archive-tests",
        Guid.NewGuid().ToString("N"));

    private IRawArchiveWriter CreateArchiveWriter() =>
        new FileSystemRawArchiveWriter(new RawArchiveOptions(archiveRoot));

    // An explicitly empty equities class is simple only when there is no group evidence.
    [Theory]
    [InlineData("empty", "simple")]
    [InlineData("missing", null)]
    [InlineData("group", null)]
    [InlineData("legs", null)]
    public async Task OrderClass_PreservesUnknownAndLinkedStructure(string scenario, string? expected)
    {
        var body = new Dictionary<string, object?>
        {
            ["id"] = "parent-1", ["symbol"] = "MSFT", ["side"] = "buy", ["status"] = "new",
            ["type"] = "limit", ["client_order_id"] = "entry", ["qty"] = "10", ["filled_qty"] = "0",
            ["created_at"] = "2026-07-21T14:30:00Z", ["updated_at"] = "2026-07-21T14:30:00Z",
            ["asset_class"] = "us_equity"
        };
        if (scenario != "missing") body["order_class"] = "";
        if (scenario == "group") { body["group_id"] = "group-1"; body["group_role"] = "entry"; }
        if (scenario == "legs") body["legs"] = new[]
        {
            new
            {
                id = "leg-1", symbol = "MSFT", side = "sell", status = "filled", type = "stop", stop_price = "98", client_order_id = "alpaca-own",
                qty = "10", filled_qty = "10", filled_avg_price = "97.9", created_at = "2026-07-21T14:30:00Z", updated_at = "2026-07-21T15:30:00Z"
            }
        };
        using var handler = new CapturingHandler(responseBody: JsonSerializer.Serialize(body));
        using var client = CreateClient(handler);
        var order = await client.GetOrderByClientOrderIdAsync("entry", CancellationToken.None);
        Assert.NotNull(order);
        Assert.Equal(expected, order.OrderClass);
        if (scenario == "group") { Assert.Equal("group-1", order.GroupId); Assert.Equal("entry", order.GroupRole); }
        if (scenario != "legs") { Assert.Empty(order.Legs); return; }
        Assert.Equal("leg-1", Assert.Single(order.NestedLegOrderIds!));
        var leg = Assert.Single(order.Legs);
        Assert.Equal(("filled", 10m, (decimal?)97.9m, "entry"), (leg.Status, leg.FilledQuantity, leg.FilledAveragePrice, leg.ParentClientOrderId));
    }

    [Fact]
    public async Task GetAccountSnapshotAsync_MapsAuthoritativeAccountFields()
    {
        using var handler = new CapturingHandler(
            responseBody: """
            {
              "id":"account-1","status":"ACTIVE","account_blocked":false,
              "trading_blocked":false,"trade_suspended_by_user":false,
              "shorting_enabled":true,"buying_power":"125000.50",
              "regt_buying_power":"95000.25","equity":"100000.25",
              "long_market_value":"25000.00","short_market_value":"-5000.00",
              "last_equity":"101000.00","intraday_adjustments":"0.00"
            }
            """);
        using var client = CreateClient(handler);

        using var origin = TradingFlow.Engine.Execution.BrokerCallOrigin.Begin(TradingFlow.Engine.Execution.BrokerCallOrigin.OrderRecovery);
        var account = await client.GetAccountSnapshotAsync(CancellationToken.None);
        Assert.Contains("\"caller\":\"order-recovery\"", await File.ReadAllTextAsync(Assert.Single(
            Directory.GetFiles(archiveRoot, "*broker-account-snapshot.json.manifest.json", SearchOption.AllDirectories))), StringComparison.Ordinal);

        Assert.Equal("/v2/account", handler.Path);
        Assert.Equal("account-1", account.AccountId);
        Assert.Equal("ACTIVE", account.Status);
        Assert.False(account.AccountBlocked);
        Assert.False(account.TradingBlocked);
        Assert.False(account.TradeSuspendedByUser);
        Assert.True(account.ShortingEnabled);
        Assert.Equal(125000.50m, account.BuyingPower);
        Assert.Equal(95000.25m, account.RegulationTBuyingPower);
        Assert.Equal(100000.25m, account.Equity);
        Assert.Equal(25000m, account.LongMarketValue);
        Assert.Equal(-5000m, account.ShortMarketValue);
        Assert.Equal(101000m, account.LastEquity);
        Assert.Equal(0m, account.IntradayAdjustments);
    }

    // Only the broker's verified exchange dates supply prior-close loss anchors.
    [Theory]
    [InlineData("clean")]
    [InlineData("transfer")]
    [InlineData("missing-cashflow")]
    [InlineData("unproven-current-flow")]
    [InlineData("different-cent")]
    public async Task GetAccountLossEvidenceAsync_UsesActualHolidayWeekCloseAndValidatesFunding(string scenario)
    {
        var thanksgivingWeekClose = new DateTimeOffset(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);
        var wednesdayLabel = new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);
        var fridayLabel = new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
        var history = new Dictionary<string, object>
        {
            ["timeframe"] = "1D",
            ["timestamp"] = new[] { wednesdayLabel.ToUnixTimeSeconds(), fridayLabel.ToUnixTimeSeconds() },
            ["equity"] = new[] { 100_000m, 98_000m }
        };
        if (scenario != "missing-cashflow")
        {
            history["cashflow"] = new Dictionary<string, decimal[]>
            {
                ["DIV"] = [0m, 50m],
                ["CSD"] = [0m, scenario == "transfer" ? 1_000m : 0m]
            };
        }

        using var handler = new RoutingHandler(path => path switch
        {
            "/v2/calendar?start=2026-11-30&end=2026-11-30" =>
                """[{"date":"2026-11-30","open":"09:30","close":"16:00"}]""",
            "/v2/calendar?start=2026-11-16&end=2026-11-29" =>
                """[{"date":"2026-11-25","open":"09:30","close":"16:00"},{"date":"2026-11-27","open":"09:30","close":"13:00"}]""",
            _ when path.StartsWith("/v2/account/portfolio/history?timeframe=1D&cashflow_types=ALL", StringComparison.Ordinal) =>
                JsonSerializer.Serialize(history),
            _ => throw new InvalidOperationException($"Unexpected request: {path}")
        });
        using var client = CreateClient(handler);
        var now = new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
        var account = new BrokerAccountSnapshot("account-1", "ACTIVE", false, false, false, false,
            100_000m, 100_000m, 97_000m, 0m, 0m, now.AddSeconds(-1), now,
            LastEquity: scenario == "different-cent" ? 98_000.011m : 98_000.004m,
            IntradayAdjustments: scenario == "unproven-current-flow" ? null : 0m);

        if (scenario is "missing-cashflow" or "unproven-current-flow" or "different-cent")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => client.GetAccountLossEvidenceAsync(account, null, default));
            return;
        }

        var evidence = await client.GetAccountLossEvidenceAsync(account, new DateOnly(2026, 11, 25), default);
        Assert.Equal(thanksgivingWeekClose, evidence.PriorClose.CloseUtc);
        Assert.Equal(evidence.PriorClose.CloseUtc, evidence.WeekAnchor.CloseUtc);
        Assert.Equal(98_000.004m, evidence.PriorClose.Equity);
        Assert.Equal(98_000m, evidence.WeekAnchor.Equity);
        Assert.NotNull(evidence.HistoryArchiveId);
        Assert.Equal(scenario == "transfer", evidence.FundingIssue is not null);
        await client.GetAccountLossEvidenceAsync(account, new DateOnly(2026, 11, 25), default);
        Assert.Single(handler.Paths, path => path.StartsWith("/v2/account/portfolio/history", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetMarketObservationAsync_MapsConcurrentSipQuoteAndTrade()
    {
        using var marketHandler = new RoutingHandler(path => path switch
        {
            "/v2/stocks/MSFT/quotes/latest?feed=sip" =>
                """{"quote":{"bp":412.10,"ap":412.14,"t":"2026-07-22T14:30:00.100Z"}}""",
            "/v2/stocks/MSFT/trades/latest?feed=sip" =>
                """{"trade":{"p":412.12,"t":"2026-07-22T14:30:00.050Z"}}""",
            _ => throw new InvalidOperationException($"Unexpected market-data path: {path}")
        });
        using var client = new AlpacaBrokerClient(
            CreateUnexpectedRequestClient(),
            new HttpClient(marketHandler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret",
                MarketDataFeed = "sip"
            },
            CreateArchiveWriter());

        var observation = await client.GetMarketObservationAsync(
            "msft",
            EquityTradingSession.Regular,
            CancellationToken.None);

        Assert.Equal("MSFT", observation.Symbol);
        Assert.Equal("sip", observation.Feed);
        Assert.Equal(412.10m, observation.BidPrice);
        Assert.Equal(412.14m, observation.AskPrice);
        Assert.Equal(412.12m, observation.MidPrice);
        Assert.Equal(412.12m, observation.LastTradePrice);
        Assert.False(String.IsNullOrWhiteSpace(observation.QuoteReceipt!.ArchiveId));
        Assert.Equal(64, observation.QuoteReceipt.Sha256.Length);
        Assert.True(observation.QuoteReceipt.ReceivedAtUtc <= observation.ObservedAtUtc);
        Assert.Equal(
            new DateTimeOffset(2026, 7, 22, 14, 30, 0, 100, TimeSpan.Zero),
            observation.QuoteTimestampUtc);
        Assert.Equal(
            new DateTimeOffset(2026, 7, 22, 14, 30, 0, 50, TimeSpan.Zero),
            observation.LastTradeTimestampUtc);
        Assert.Equal(2, marketHandler.Paths.Count);
    }

    [Fact]
    public async Task SubmitProtectiveStopAsync_SendsStandaloneGtcStopWithBindingClientId()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"stop-order-id","created_at":"2026-07-21T15:00:00Z"}""");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var receipt = await client.SubmitProtectiveStopAsync(
            new ProtectiveStopOrder(
                "MSFT", "sell", 10m, 98.123m, "gtc",
                "BACKSTOP-S-MSFT-20260721-001-12345678"),
            CancellationToken.None);

        Assert.Equal("stop-order-id", receipt.BrokerOrderId);
        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.Equal("stop", root.GetProperty("type").GetString());
        Assert.Equal("gtc", root.GetProperty("time_in_force").GetString());
        Assert.Equal("sell", root.GetProperty("side").GetString());
        Assert.Equal("10", root.GetProperty("qty").GetString());
        Assert.Equal("98.12", root.GetProperty("stop_price").GetString());
        Assert.Equal("BACKSTOP-S-MSFT-20260721-001-12345678", root.GetProperty("client_order_id").GetString());
    }

    [Fact]
    public async Task GetOpenOrdersAsync_FlattensOpenBracketLegs_WithParentOwnership()
    {
        const string parentClientId = "SWGA-B-MSFT-20260721-001-12345678";
        var response = $$"""
        [{
          "id":"parent-1","symbol":"MSFT","side":"buy","status":"filled","type":"limit",
          "client_order_id":"{{parentClientId}}","limit_price":"100","stop_price":null,"qty":"10",
          "filled_qty":"10","filled_avg_price":"100","created_at":"2026-07-21T14:30:00Z","updated_at":"2026-07-21T14:31:00Z",
          "legs":[{
            "id":"stop-leg-1","symbol":"MSFT","side":"sell","status":"new","type":"stop",
            "client_order_id":"broker-generated-leg-id","limit_price":null,"stop_price":"98","qty":"10",
            "filled_qty":"0","filled_avg_price":null,"created_at":"2026-07-21T14:31:00Z","updated_at":"2026-07-21T14:31:00Z","legs":null
          }]
        }]
        """;
        using var handler = new CapturingHandler(responseBody: response);
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var order = Assert.Single(await client.GetOpenOrdersAsync(CancellationToken.None));

        Assert.Equal("/v2/orders?status=open&nested=true&limit=500", handler.Path);
        Assert.Equal("stop-leg-1", order.OrderId);
        Assert.Equal(parentClientId, order.ParentClientOrderId);
        Assert.Equal("parent-1", order.ParentOrderId);
        Assert.Equal(98m, order.StopPrice);
    }


    [Fact]
    public async Task SubmitExitOrderAsync_ExtendedLimit_PreservesExactContract()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"exit-order-id","created_at":"2026-07-21T14:30:00Z"}""");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        await client.SubmitExitOrderAsync(
            new BrokerExitOrder(
                "OUST",
                "sell",
                10m,
                "limit",
                "day",
                45.67m,
                null,
                true,
                "TEST-S-OUST-20260721-001-12345678"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("order_class", out _));
        Assert.Equal("45.67", root.GetProperty("limit_price").GetString());
        Assert.Equal("day", root.GetProperty("time_in_force").GetString());
        Assert.True(root.GetProperty("extended_hours").GetBoolean());
        Assert.Equal("TEST-S-OUST-20260721-001-12345678", root.GetProperty("client_order_id").GetString());

        var payloadPath = Assert.Single(
            Directory.EnumerateFiles(archiveRoot, "*.json", SearchOption.AllDirectories),
            path => !path.EndsWith(".manifest.json", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(handler.ResponseBytes, await File.ReadAllBytesAsync(payloadPath));
        var manifest = JsonSerializer.Deserialize<RawArchiveManifest>(
            await File.ReadAllTextAsync(payloadPath + ".manifest.json"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(manifest);
        Assert.Equal("broker-submit-position-exit", manifest.ArtifactType);
        Assert.Equal(200, manifest.Http!.StatusCode);
        var manifestText = await File.ReadAllTextAsync(payloadPath + ".manifest.json");
        Assert.DoesNotContain("test-key", manifestText, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", manifestText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplaceProtectiveOrderAsync_ParsesSuccessorAndSendsDeterministicClientId()
    {
        using var handler = new CapturingHandler(
            responseBody: """
            {
              "id":"stop-leg-2","client_order_id":"TFR-0123456789abcdef0123456789abcdef",
              "symbol":"MSFT","side":"sell","status":"new","type":"stop",
              "limit_price":null,"stop_price":"4.25","qty":"10","filled_qty":"0",
              "filled_avg_price":null,"created_at":"2026-07-21T15:00:00Z",
              "updated_at":"2026-07-21T15:00:01Z","time_in_force":"gtc",
              "order_class":"simple","extended_hours":false,"replaces":"stop-leg-1",
              "replaced_by":null
            }
            """);
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var successor = await client.ReplaceProtectiveOrderAsync(
            new BrokerProtectiveOrderReplacement(
                "stop-leg-1",
                "TFR-0123456789abcdef0123456789abcdef",
                "stop",
                4.25m,
                null),
            CancellationToken.None);

        Assert.Equal("stop-leg-2", successor.OrderId);
        Assert.Equal("stop-leg-1", successor.ReplacesOrderId);
        Assert.Null(successor.ReplacedByOrderId);
        Assert.Equal(HttpMethod.Patch, handler.Method);
        Assert.Equal("/v2/orders/stop-leg-1", handler.Path);
        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.Equal(
            "TFR-0123456789abcdef0123456789abcdef",
            root.GetProperty("client_order_id").GetString());
        Assert.Equal("4.25", root.GetProperty("stop_price").GetString());
        Assert.False(root.TryGetProperty("limit_price", out _));
    }

    [Fact]
    public async Task ReplaceProtectiveOrderAsync_StopLimitPreservesLimitPrice()
    {
        using var handler = new CapturingHandler(
            responseBody: """
            {
              "id":"stop-limit-2","client_order_id":"TFR-1123456789abcdef0123456789abcdef",
              "symbol":"MSFT","side":"sell","status":"new","type":"stop_limit",
              "limit_price":"4.10","stop_price":"4.25","qty":"10","filled_qty":"0",
              "filled_avg_price":null,"created_at":"2026-07-21T15:00:00Z",
              "updated_at":"2026-07-21T15:00:01Z","time_in_force":"gtc",
              "order_class":"simple","extended_hours":false,"replaces":"stop-limit-1"
            }
            """);
        using var client = CreateClient(handler);

        var successor = await client.ReplaceProtectiveOrderAsync(
            new BrokerProtectiveOrderReplacement(
                "stop-limit-1",
                "TFR-1123456789abcdef0123456789abcdef",
                "stop_limit",
                4.25m,
                4.10m),
            CancellationToken.None);

        Assert.Equal(4.10m, successor.LimitPrice);
        using var document = JsonDocument.Parse(handler.RequestJson);
        Assert.Equal("4.25", document.RootElement.GetProperty("stop_price").GetString());
        Assert.Equal("4.10", document.RootElement.GetProperty("limit_price").GetString());
    }

    [Fact]
    public async Task ReplaceProtectiveOrderAsync_SubDollarPricesPreserveFourDecimalPrecision()
    {
        using var handler = new CapturingHandler(
            responseBody: """
            {
              "id":"stop-limit-2","client_order_id":"TFR-2123456789abcdef0123456789abcdef",
              "symbol":"PENNY","side":"sell","status":"new","type":"stop_limit",
              "limit_price":"0.1233","stop_price":"0.1234","qty":"10","filled_qty":"0",
              "filled_avg_price":null,"created_at":"2026-07-21T15:00:00Z",
              "updated_at":"2026-07-21T15:00:01Z","time_in_force":"gtc",
              "order_class":"simple","extended_hours":false,"replaces":"stop-limit-1"
            }
            """);
        using var client = CreateClient(handler);

        await client.ReplaceProtectiveOrderAsync(
            new BrokerProtectiveOrderReplacement(
                "stop-limit-1",
                "TFR-2123456789abcdef0123456789abcdef",
                "stop_limit",
                0.12349m,
                0.12339m),
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestJson);
        Assert.Equal("0.1234", document.RootElement.GetProperty("stop_price").GetString());
        Assert.Equal("0.1233", document.RootElement.GetProperty("limit_price").GetString());
    }

    [Fact]
    public async Task ReplaceProtectiveOrderAsync_BrokerTrailingStopFailsBeforeHttpRequest()
    {
        using var handler = new CapturingHandler();
        using var client = CreateClient(handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ReplaceProtectiveOrderAsync(
                new BrokerProtectiveOrderReplacement(
                    "trailing-1",
                    "TFR-2123456789abcdef0123456789abcdef",
                    "trailing_stop",
                    4.25m,
                    null),
                CancellationToken.None));

        Assert.Contains("cannot be repriced", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task SubmitExitOrderAsync_RegularMarket_OmitsExtendedAndLimitFields()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"exit-market-id","created_at":"2026-07-21T14:30:00Z"}""");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        await client.SubmitExitOrderAsync(
            new BrokerExitOrder(
                "RGTI",
                "sell",
                25m,
                "market",
                "day",
                null,
                null,
                false,
                "TEST-S-RGTI-20260721-001-12345678"),
            CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/v2/orders", handler.Path);
        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.Equal("market", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("limit_price", out _));
        Assert.False(root.TryGetProperty("extended_hours", out _));
    }

    [Fact]
    public async Task SubmitExitOrderAsync_StopOrder_MapsStopPriceWithoutLimitPrice()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"exit-stop-id","created_at":"2026-07-21T14:30:00Z"}""");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        await client.SubmitExitOrderAsync(
            new BrokerExitOrder(
                "RGTI",
                "sell",
                25m,
                "stop",
                "gtc",
                null,
                18.25m,
                false,
                "TEST-S-RGTI-20260721-001-12345678"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.Equal("stop", root.GetProperty("type").GetString());
        Assert.Equal("18.25", root.GetProperty("stop_price").GetString());
        Assert.False(root.TryGetProperty("limit_price", out _));
        Assert.Equal("gtc", root.GetProperty("time_in_force").GetString());
        Assert.False(root.TryGetProperty("extended_hours", out _));
    }

    [Fact]
    public async Task GetOpenOrdersAsync_ArchivesErrorBeforeThrowing()
    {
        using var handler = new CapturingHandler(
            HttpStatusCode.ServiceUnavailable,
            """{"message":"broker\nunavailable"}""");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetOpenOrdersAsync(CancellationToken.None));

        Assert.Contains("broker unavailable", exception.Message, StringComparison.Ordinal);
        Assert.Contains("RawArchiveId=", exception.Message, StringComparison.Ordinal);
        var payloadPath = Assert.Single(
            Directory.EnumerateFiles(archiveRoot, "*.json", SearchOption.AllDirectories),
            path => !path.EndsWith(".manifest.json", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(handler.ResponseBytes, await File.ReadAllBytesAsync(payloadPath));
        var manifest = JsonSerializer.Deserialize<RawArchiveManifest>(
            await File.ReadAllTextAsync(payloadPath + ".manifest.json"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(503, manifest!.Http!.StatusCode);
        Assert.Equal("broker-open-orders", manifest.ArtifactType);
    }

    [Fact]
    public async Task GetOpenOrdersAsync_DoesNotInterpretWhenArchiveCommitFails()
    {
        using var handler = new CapturingHandler(HttpStatusCode.OK, "<invalid-json>");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            new FailingRawArchiveWriter());

        var exception = await Assert.ThrowsAsync<IOException>(
            () => client.GetOpenOrdersAsync(CancellationToken.None));

        Assert.Equal("simulated archive failure", exception.Message);
    }

    [Fact]
    public async Task GetOrderByClientOrderIdAsync_ParsesTerminalOrderAndArchivesResponse()
    {
        const string clientOrderId = "SWGA-B-MSFT-20260721-001-12345678";
        using var handler = new CapturingHandler(
            HttpStatusCode.OK,
            $$"""
            {
              "id":"broker-1","client_order_id":"{{clientOrderId}}","symbol":"MSFT",
              "side":"buy","status":"filled","type":"limit","limit_price":"100.00",
              "stop_price":null,"qty":"10","filled_qty":"10","filled_avg_price":"100.50",
              "created_at":"2026-07-21T14:59:00Z","updated_at":"2026-07-21T15:00:00Z",
              "time_in_force":"day","order_class":"bracket","extended_hours":false
            }
            """);
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var order = await client.GetOrderByClientOrderIdAsync(clientOrderId, CancellationToken.None);

        Assert.NotNull(order);
        Assert.Equal("filled", order.Status);
        Assert.Equal(10m, order.FilledQuantity);
        Assert.Equal(100.50m, order.FilledAveragePrice);
        Assert.Equal(
            $"/v2/orders:by_client_order_id?client_order_id={clientOrderId}&nested=true",
            handler.Path);
        var manifestPath = Assert.Single(
            Directory.EnumerateFiles(archiveRoot, "*.manifest.json", SearchOption.AllDirectories));
        var manifest = JsonSerializer.Deserialize<RawArchiveManifest>(
            await File.ReadAllTextAsync(manifestPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("broker-order-by-client-id", manifest!.ArtifactType);
    }

    [Fact]
    public async Task GetOrderByClientOrderIdAsync_NotFound_ReturnsNullAfterArchiving()
    {
        using var handler = new CapturingHandler(HttpStatusCode.NotFound, """{"message":"order not found"}""");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var order = await client.GetOrderByClientOrderIdAsync(
            "SWGA-B-MSFT-20260721-001-12345678",
            CancellationToken.None);

        Assert.Null(order);
        var manifestPath = Assert.Single(
            Directory.EnumerateFiles(archiveRoot, "*.manifest.json", SearchOption.AllDirectories));
        var manifest = JsonSerializer.Deserialize<RawArchiveManifest>(
            await File.ReadAllTextAsync(manifestPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(404, manifest!.Http!.StatusCode);
    }

    [Fact]
    public async Task SubmitExitOrderAsync_DoesNotInventOrderIdWhenProviderOmitsIt()
    {
        using var handler = new CapturingHandler(HttpStatusCode.OK, "{}");
        using var httpClient = new HttpClient(handler);
        using var client = new AlpacaBrokerClient(
            httpClient,
            CreateUnusedMarketDataClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SubmitExitOrderAsync(
                new BrokerExitOrder(
                    "OUST", "sell", 10m, "market", "day", null, null, false,
                    "TEST-S-OUST-20260721-001-12345678"),
                CancellationToken.None));

        Assert.Contains("returned no order id", exception.Message, StringComparison.Ordinal);
        Assert.Contains("RawArchiveId=", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitOrderAsync_RegularLimitOrder_SendsStandaloneOwnedEntry()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"regular-order","created_at":"2026-07-21T15:00:00Z"}""");
        using var client = CreateClient(handler);

        await client.SubmitOrderAsync(
            CreateEntryOrder(submitOutsideRegularHours: false),
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("order_class", out _));
        Assert.False(root.TryGetProperty("take_profit", out _));
        Assert.False(root.TryGetProperty("stop_loss", out _));
        Assert.False(root.TryGetProperty("extended_hours", out _));
        Assert.Equal("limit", root.GetProperty("type").GetString());
        Assert.Equal("day", root.GetProperty("time_in_force").GetString());
    }

    [Fact]
    public async Task SubmitOrderAsync_RegularMarketOrder_PreservesTypeAndOmitsLimitPrice()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"regular-market-order","created_at":"2026-07-21T15:00:00Z"}""");
        using var client = CreateClient(handler);

        await client.SubmitOrderAsync(
            CreateEntryOrder(submitOutsideRegularHours: false, orderType: "market"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.Equal("market", root.GetProperty("type").GetString());
        Assert.Equal("day", root.GetProperty("time_in_force").GetString());
        Assert.False(root.TryGetProperty("limit_price", out _));
        Assert.False(root.TryGetProperty("extended_hours", out _));
    }

    [Fact]
    public async Task SubmitOrderAsync_ExtendedLimitOrder_SendsExactStandaloneContract()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"id":"extended-order","created_at":"2026-07-21T12:00:00Z"}""");
        using var client = CreateClient(handler);

        await client.SubmitOrderAsync(
            CreateEntryOrder(submitOutsideRegularHours: true),
            CancellationToken.None);

        using var document = JsonDocument.Parse(handler.RequestJson);
        var root = document.RootElement;
        Assert.True(root.GetProperty("extended_hours").GetBoolean());
        Assert.False(root.TryGetProperty("order_class", out _));
        Assert.Equal("limit", root.GetProperty("type").GetString());
        Assert.Equal("day", root.GetProperty("time_in_force").GetString());
        Assert.Equal("100.00", root.GetProperty("limit_price").GetString());
    }

    [Fact]
    public async Task GetSessionAsync_UsesProviderCalendarAndCachesTheTradeDate()
    {
        using var handler = new CapturingHandler(
            responseBody: """[{"date":"2026-07-21","open":"09:30","close":"16:00"}]""");
        using var client = CreateClient(handler);

        var premarket = await client.GetSessionAsync(
            new DateTimeOffset(2026, 7, 21, 12, 0, 0, TimeSpan.Zero),
            CancellationToken.None);
        var regular = await client.GetSessionAsync(
            new DateTimeOffset(2026, 7, 21, 15, 0, 0, TimeSpan.Zero),
            CancellationToken.None);
        var afterHours = await client.GetSessionAsync(
            new DateTimeOffset(2026, 7, 21, 21, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(EquityTradingSession.Premarket, premarket.Session);
        Assert.Equal(EquityTradingSession.Regular, regular.Session);
        Assert.Equal(EquityTradingSession.AfterHours, afterHours.Session);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("/v2/calendar?start=2026-07-21&end=2026-07-21", handler.Path);
    }

    [Fact]
    public async Task GetSessionAsync_AfterEightPm_UsesNextTradeDateForOvernight()
    {
        using var handler = new CapturingHandler(
            responseBody: """[{"date":"2026-07-21","open":"09:30","close":"16:00"}]""");
        using var client = CreateClient(handler);

        var session = await client.GetSessionAsync(
            new DateTimeOffset(2026, 7, 21, 1, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 7, 21), session.TradeDate);
        Assert.Equal(EquityTradingSession.Overnight, session.Session);
        Assert.Equal("/v2/calendar?start=2026-07-21&end=2026-07-21", handler.Path);
    }

    [Fact]
    public async Task GetSessionAsync_UsesProviderEarlyCloseInsteadOfHardcodedClose()
    {
        using var handler = new CapturingHandler(
            responseBody: """[{"date":"2026-07-02","open":"09:30","close":"13:00"}]""");
        using var client = CreateClient(handler);

        var session = await client.GetSessionAsync(
            new DateTimeOffset(2026, 7, 2, 17, 1, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(EquityTradingSession.AfterHours, session.Session);
        Assert.Equal(new DateTimeOffset(2026, 7, 2, 17, 0, 0, TimeSpan.Zero), session.RegularCloseUtc);
    }

    [Fact]
    public async Task GetSessionAsync_EmptyProviderCalendar_FailsClosed()
    {
        using var handler = new CapturingHandler(responseBody: "[]");
        using var client = CreateClient(handler);

        var session = await client.GetSessionAsync(
            new DateTimeOffset(2026, 7, 25, 15, 0, 0, TimeSpan.Zero),
            CancellationToken.None);

        Assert.Equal(EquityTradingSession.Closed, session.Session);
        Assert.Null(session.RegularOpenUtc);
        Assert.Null(session.RegularCloseUtc);
    }

    [Fact]
    public async Task GetEligibilityAsync_MapsOvernightEligibilityAndCachesAsset()
    {
        using var handler = new CapturingHandler(
            responseBody: """{"symbol":"MSFT","class":"us_equity","exchange":"NASDAQ","status":"active","tradable":true,"overnight_tradable":true}""");
        using var client = CreateClient(handler);

        var first = await client.GetEligibilityAsync("msft", CancellationToken.None);
        var second = await client.GetEligibilityAsync("MSFT", CancellationToken.None);

        Assert.NotNull(first);
        Assert.True(first.Active);
        Assert.True(first.Tradable);
        Assert.True(first.OvernightTradable);
        Assert.Equal("us_equity", first.AssetClass);
        Assert.Equal("NASDAQ", first.Exchange);
        Assert.Equal(first, second);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("/v2/assets/MSFT", handler.Path);
    }

    private AlpacaBrokerClient CreateClient(HttpMessageHandler handler) =>
        new(
            new HttpClient(handler, disposeHandler: false),
            CreateUnexpectedRequestClient(),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
            {
                KeyId = "test-key",
                SecretKey = "test-secret"
            },
            CreateArchiveWriter());

    private static HttpClient CreateUnusedMarketDataClient() => CreateUnexpectedRequestClient();

    private static HttpClient CreateUnexpectedRequestClient() => new(new UnexpectedRequestHandler());

    private static BrokerEntryOrder CreateEntryOrder(
        bool submitOutsideRegularHours,
        string orderType = "limit") =>
        new(
            new FinalizedOrder(
                "MSFT",
                "Test Strategy",
                10,
                100m,
                98m,
                104m,
                new DateTimeOffset(2026, 7, 21, 15, 0, 0, TimeSpan.Zero),
                "TEST-B-MSFT-20260721-001-12345678"),
            "buy",
            orderType,
            "day",
            submitOutsideRegularHours);

    private sealed class CapturingHandler(
        HttpStatusCode statusCode = HttpStatusCode.OK,
        string responseBody = """{"id":"oco-order-id"}""") : HttpMessageHandler, IDisposable
    {
        public byte[] ResponseBytes { get; } = Encoding.UTF8.GetBytes(responseBody);

        public string RequestJson { get; private set; } = String.Empty;
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Method = request.Method;
            Path = request.RequestUri?.PathAndQuery;
            RequestJson = request.Content is null
                ? String.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(statusCode)
            {
                Content = new ByteArrayContent(ResponseBytes)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") }
                }
            };
        }
    }

    private sealed class RoutingHandler(Func<string, string> responseFactory) : HttpMessageHandler
    {
        public ConcurrentBag<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery
                ?? throw new InvalidOperationException("Request URI is unavailable.");
            Paths.Add(path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseFactory(path), Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class UnexpectedRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                $"Unexpected HTTP request: {request.Method} {request.RequestUri}.");
    }

    private sealed class FailingRawArchiveWriter : IRawArchiveWriter
    {
        public Task<RawArchiveReceipt> ArchiveAsync(
            RawArchiveRequest request,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            Task.FromException<RawArchiveReceipt>(new IOException("simulated archive failure"));

        public Task<RawArchiveRetentionResult> EnforceRetentionAsync(
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(archiveRoot))
        {
            Directory.Delete(archiveRoot, recursive: true);
        }
    }
}
