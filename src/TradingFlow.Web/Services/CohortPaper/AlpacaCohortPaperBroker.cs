using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>
/// Hard-locked Alpaca Paper-ONLY broker client for automated cohort sleeves.
/// Never connects to live trading endpoints, never allows extended hours, never submits
/// fractional or market orders, and disables HTTP redirects/cookies.
/// </summary>
public sealed class AlpacaCohortPaperBroker : ICohortPaperBroker, IDisposable
{
    private static readonly Uri PaperTradingRest = AlpacaEndpointResolver.Resolve(ProductionProfile.Paper).TradingRest;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private readonly AlpacaCredentialProvider credentials;
    private readonly AlpacaQuoteService quoteService;
    private readonly HttpClient client;

    public AlpacaCohortPaperBroker(AlpacaCredentialProvider credentials, AlpacaQuoteService quoteService)
    {
        this.credentials = credentials;
        this.quoteService = quoteService;
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public async Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/account", null, false, ct))!.Value;
        return new CohortAccountSnapshot(
            AccountId: Text(e, "id"),
            Status: Text(e, "status"),
            Cash: Num(e, "cash"),
            BuyingPower: Num(e, "non_marginable_buying_power"),
            Equity: Num(e, "equity"),
            AccountBlocked: Flag(e, "account_blocked"),
            TradingBlocked: Flag(e, "trading_blocked"));
    }

    public async Task<CohortBrokerClock> GetClockAsync(CancellationToken ct)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/clock", null, false, ct))!.Value;
        return new CohortBrokerClock(
            TimestampUtc: DateTimeOffset.Parse(Text(e, "timestamp"), CultureInfo.InvariantCulture),
            IsOpen: Flag(e, "is_open"),
            NextOpenUtc: OptDateTime(e, "next_open"),
            NextCloseUtc: OptDateTime(e, "next_close"));
    }

    public async Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct)
    {
        var path = FormattableString.Invariant($"/v2/calendar?start={date:yyyy-MM-dd}&end={date:yyyy-MM-dd}");
        var e = (await SendAsync(HttpMethod.Get, path, null, false, ct))!.Value;
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() == 0) return null;
        if (e.GetArrayLength() > 1) throw new InvalidDataException("Alpaca calendar returned multiple sessions for one date.");
        var item = e[0];
        var d = DateOnly.ParseExact(Text(item, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (d != date) throw new InvalidDataException("Alpaca calendar date mismatch.");
        return new CohortMarketSession(date, ParseNyClockUtc(date, Text(item, "open")), ParseNyClockUtc(date, Text(item, "close")));
    }

    public async Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/positions", null, false, ct))!.Value;
        if (e.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Positions payload is not an array.");
        return e.EnumerateArray().Select(p => new CohortPositionSnapshot(
            Symbol: AlpacaSymbolMapper.ToCanonicalSymbol(Text(p, "symbol")),
            Quantity: Num(p, "qty"),
            MarketValue: Num(p, "market_value"),
            AverageEntryPrice: Num(p, "avg_entry_price"),
            UnrealizedPl: Num(p, "unrealized_pl"))).ToArray();
    }

    // Keep parent identity for orders that Alpaca includes as nested legs in the open-order snapshot.
    public async Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/orders?status=open&limit=500&nested=true", null, false, ct))!.Value;
        return ParseOpenOrders(e);
    }

    // Query the full order by its exact client identity, including completed conditional legs.
    public async Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct)
    {
        var path = $"/v2/orders:by_client_order_id?client_order_id={Uri.EscapeDataString(clientOrderId)}&nested=true";
        var e = await SendAsync(HttpMethod.Get, path, null, allowNotFound: true, ct);
        return e.HasValue ? ParseOrder(e.Value) : null;
    }

    // Read the original broker order, including its terminal status, before reusing its shares.
    public async Task<CohortOrderSnapshot?> FindOrderByIdAsync(string brokerOrderId, CancellationToken ct)
    {
        if (!Guid.TryParse(brokerOrderId, out _))
            throw new InvalidDataException("A valid broker order UUID is required to look up an order.");
        var e = await SendAsync(HttpMethod.Get, $"/v2/orders/{Uri.EscapeDataString(brokerOrderId)}?nested=true", null, true, ct);
        return e.HasValue ? ParseOrder(e.Value) : null;
    }

    // Read every finished order of one stock sent after the given time, with its attached orders listed separately.
    public async Task<IReadOnlyList<CohortOrderSnapshot>> GetClosedOrdersAsync(
        string symbol, DateTimeOffset submittedAfterUtc, CancellationToken ct)
    {
        var after = Uri.EscapeDataString(submittedAfterUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        var path = $"/v2/orders?status=closed&limit=500&nested=true&after={after}&symbols={Uri.EscapeDataString(AlpacaSymbolMapper.ToProviderSymbol(symbol))}";
        var e = (await SendAsync(HttpMethod.Get, path, null, false, ct))!.Value;
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() >= 500)
            throw new InvalidDataException($"The finished orders of {symbol} are malformed or fill Alpaca's largest page.");
        return e.EnumerateArray().SelectMany(ParseOpenOrderGroup).ToArray();
    }

    public async Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct)
    {
        var canonical = AlpacaSymbolMapper.ToCanonicalSymbol(symbol);
        var quotes = await quoteService.GetLatestQuotesAsync([canonical], "sip", ct, allowStreamed: false);
        var q = quotes.GetValueOrDefault(canonical);
        return q is null
            ? new CohortQuoteSnapshot(canonical, null, null, null)
            : new CohortQuoteSnapshot(canonical, q.BidPrice, q.AskPrice, q.Timestamp);
    }

    public async Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct)
    {
        if (request.Side is not ("buy" or "sell"))
            throw new InvalidDataException($"Unsupported order side '{request.Side}'.");
        if (request.WholeQuantity <= 0)
            throw new InvalidDataException("Whole-share quantity must be positive.");
        if (request.LimitPrice <= 0m)
            throw new InvalidDataException("Limit price must be positive.");
        if (request.AttachedStopLossPrice is { } stop && (request.Side != "buy" || stop <= 0m || stop >= request.LimitPrice))
            throw new InvalidDataException("Attached OTO stop-loss must be positive and strictly below the buy limit price.");

        var providerSymbol = AlpacaSymbolMapper.ToProviderSymbol(request.Symbol);
        var payload = new Dictionary<string, object>
        {
            ["symbol"] = providerSymbol,
            ["side"] = request.Side,
            ["type"] = "limit",
            ["time_in_force"] = "day",
            ["extended_hours"] = false,
            ["qty"] = request.WholeQuantity.ToString(CultureInfo.InvariantCulture),
            ["limit_price"] = request.LimitPrice.ToString("0.00", CultureInfo.InvariantCulture),
            ["client_order_id"] = request.ClientOrderId
        };

        if (request.AttachedStopLossPrice is { } stopPrice)
        {
            payload["order_class"] = "oto";
            payload["stop_loss"] = new Dictionary<string, string>
            {
                ["stop_price"] = stopPrice.ToString("0.00", CultureInfo.InvariantCulture)
            };
        }
        else
        {
            payload["order_class"] = "simple";
        }

        var e = await SendAsync(HttpMethod.Post, "/v2/orders", JsonSerializer.Serialize(payload), false, ct);
        return ParseOrder(e!.Value);
    }

    // Standalone overnight protection is always a whole-share regular-session GTC sell stop.
    public async Task<CohortOrderSnapshot> SubmitStopOrderAsync(CohortStopOrderRequest request, CancellationToken ct)
    {
        if (request.WholeQuantity <= 0 || request.StopPrice <= 0m)
            throw new InvalidDataException("Positive whole-share quantity and stop price are required.");
        var payload = new Dictionary<string, object>
        {
            ["symbol"] = AlpacaSymbolMapper.ToProviderSymbol(request.Symbol),
            ["side"] = "sell",
            ["type"] = "stop",
            ["time_in_force"] = "gtc",
            ["extended_hours"] = false,
            ["qty"] = request.WholeQuantity.ToString(CultureInfo.InvariantCulture),
            ["stop_price"] = request.StopPrice.ToString("0.00", CultureInfo.InvariantCulture),
            ["client_order_id"] = request.ClientOrderId,
            ["order_class"] = "simple"
        };
        var e = await SendAsync(HttpMethod.Post, "/v2/orders", JsonSerializer.Serialize(payload), false, ct);
        return ParseOrder(e!.Value);
    }

    public async Task CancelOrderAsync(string brokerOrderId, CancellationToken ct)
    {
        if (!Guid.TryParse(brokerOrderId, out _))
            throw new InvalidDataException("A valid broker order UUID is required to cancel.");
        await SendAsync(HttpMethod.Delete, $"/v2/orders/{Uri.EscapeDataString(brokerOrderId)}", null, true, ct);
    }

    // Keep HTTP response codes distinguishable from connection failures with unknown POST outcomes.
    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, string? body, bool allowNotFound, CancellationToken ct)
    {
        if (!credentials.IsConfigured)
            throw new InvalidOperationException("Alpaca paper credentials are not configured.");

        var uri = new Uri(PaperTradingRest, path);
        if (!String.Equals(uri.Authority, PaperTradingRest.Authority, StringComparison.OrdinalIgnoreCase) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Refusing request outside pinned Alpaca paper HTTPS host.");

        using var req = new HttpRequestMessage(method, uri);
        req.Headers.Add("APCA-API-KEY-ID", credentials.KeyId);
        req.Headers.Add("APCA-API-SECRET-KEY", credentials.SecretKey);
        if (body is not null)
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await client.SendAsync(req, ct);
        if (allowNotFound && resp.StatusCode == HttpStatusCode.NotFound) return null;
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Alpaca paper {method} {path} failed with HTTP {(int)resp.StatusCode}: {Truncate(raw, 240)}", null, resp.StatusCode);
        if (String.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    // Keep active and pending orders, including nested legs beneath a completed entry.
    internal static IReadOnlyList<CohortOrderSnapshot> ParseOpenOrders(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Open orders payload is not an array.");
        if (response.GetArrayLength() >= 500) throw new InvalidDataException("Open orders page reached 500 cap; manual reconciliation required.");
        return response.EnumerateArray().SelectMany(ParseOpenOrderGroup)
            .Where(order => AlpacaBrokerClient.IsOpenOrderStatus(order.Status)).ToArray();
    }

    // Preserve the broker's exact parent identities when a response contains nested children.
    private static IEnumerable<CohortOrderSnapshot> ParseOpenOrderGroup(JsonElement item)
    {
        var parent = ParseOrder(item);
        yield return parent;
        foreach (var leg in parent.Legs)
        {
            yield return leg;
        }
    }

    // Describes one broker order, including standalone orders that explicitly identify a parent or replacement.
    private static CohortOrderSnapshot ParseOrder(JsonElement e)
    {
        var order = new CohortOrderSnapshot(
        OrderId: Text(e, "id"),
        ClientOrderId: OptText(e, "client_order_id") ?? String.Empty,
        Symbol: AlpacaSymbolMapper.ToCanonicalSymbol(Text(e, "symbol")),
        Side: Text(e, "side"),
        OrderType: OptText(e, "type") ?? "limit",
        OrderClass: OptText(e, "order_class") ?? "simple",
        Status: Text(e, "status"),
        RequestedQuantity: OptNum(e, "qty") ?? 0m,
        FilledQuantity: OptNum(e, "filled_qty") ?? 0m,
        FilledAveragePrice: OptNum(e, "filled_avg_price"),
        LimitPrice: OptNum(e, "limit_price"),
        StopPrice: OptNum(e, "stop_price"))
        {
            ParentOrderId = OptText(e, "parent_order_id"),
            ParentClientOrderId = OptText(e, "parent_client_order_id"),
            ReplacedByOrderId = OptText(e, "replaced_by"),
            TimeInForce = OptText(e, "time_in_force")
        };
        if (!e.TryGetProperty("legs", out var legs) || legs.ValueKind != JsonValueKind.Array)
            return order;
        return order with
        {
            Legs = legs.EnumerateArray().Select(leg => ParseOrder(leg) with
            {
                ParentOrderId = order.OrderId,
                ParentClientOrderId = order.ClientOrderId
            }).ToArray()
        };
    }

    private static DateTimeOffset ParseNyClockUtc(DateOnly date, string hhmm)
    {
        var t = TimeOnly.ParseExact(hhmm, "HH:mm", CultureInfo.InvariantCulture);
        var local = date.ToDateTime(t, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, NewYork), TimeSpan.Zero);
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : throw new InvalidDataException($"Missing '{name}'.");

    private static string? OptText(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False && p.GetBoolean();

    private static decimal Num(JsonElement e, string name) =>
        OptNum(e, name) ?? throw new InvalidDataException($"Missing numeric '{name}'.");

    private static decimal? OptNum(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number) return p.GetDecimal();
        if (p.ValueKind == JsonValueKind.String && Decimal.TryParse(p.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static DateTimeOffset? OptDateTime(JsonElement e, string name) =>
        OptText(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) ? dt : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    public void Dispose() => client.Dispose();
}
