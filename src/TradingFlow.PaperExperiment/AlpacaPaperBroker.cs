using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.PaperExperiment;

/// <summary>Only Alpaca's paper host is reachable; redirects, custom base URLs and automatic write retries are absent.</summary>
public sealed class AlpacaPaperBroker : IPaperBroker, IDisposable
{
    private static readonly Uri PaperTradingRest = AlpacaEndpointResolver.Resolve(ProductionProfile.Paper).TradingRest;
    // Exposes the centralized paper HTTPS origin without duplicating the broker hostname literal.
    public static string PaperOrigin => PaperTradingRest.GetLeftPart(UriPartial.Authority);
    private readonly HttpClient client;
    private readonly string keyId;
    private readonly string secretKey;
    internal string? EvidenceDirectory { get; set; }
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Credentials never enter persisted receipts, headers in reports, or exception text.
    public AlpacaPaperBroker(string keyId, string secretKey)
        : this(keyId, secretKey, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    // Internal transport injection lets regression tests exercise actual HTTP evidence gates without a network.
    // The public constructor and every request still use the fixed paper HTTPS origin.
    internal AlpacaPaperBroker(string keyId, string secretKey, HttpMessageHandler handler)
    {
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(secretKey))
            throw new ArgumentException("Explicit paper credentials are required.");
        this.keyId = keyId;
        this.secretKey = secretKey;
        client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    // Cash and cash-only buying power are independent admission limits; no margin capacity is assumed to be cash.
    public async Task<AccountSnapshot> GetAccountAsync(CancellationToken cancellationToken)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/account", null, false, cancellationToken))!.Value;
        return new AccountSnapshot(Text(e, "id"), Text(e, "status"), Number(e, "cash"),
            Number(e, "non_marginable_buying_power"), Number(e, "buying_power"), Bool(e, "account_blocked"),
            Bool(e, "trading_blocked"), Bool(e, "trade_suspended_by_user"));
    }

    // The broker clock is checked separately from the exchange calendar and local wall clock.
    public async Task<BrokerClock> GetClockAsync(CancellationToken cancellationToken)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/clock", null, false, cancellationToken))!.Value;
        return new BrokerClock(DateTimeOffset.Parse(Text(e, "timestamp"), CultureInfo.InvariantCulture), Bool(e, "is_open"));
    }

    // Empty calendar arrays mean closed dates; duplicated/mismatched session dates fail closed.
    public async Task<MarketSession?> GetSessionAsync(DateOnly date, CancellationToken cancellationToken)
    {
        var e = (await SendAsync(HttpMethod.Get, FormattableString.Invariant($"/v2/calendar?start={date:yyyy-MM-dd}&end={date:yyyy-MM-dd}"), null, false, cancellationToken))!.Value;
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() > 1) throw new InvalidDataException("Calendar is not one session or a closed date.");
        if (e.GetArrayLength() == 0) return null;
        var item = e[0];
        if (Text(item, "date") != date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) throw new InvalidDataException("Calendar date differs from request.");
        return new MarketSession(date, ToUtc(date, Text(item, "open")), ToUtc(date, Text(item, "close")));
    }

    // Admission requires explicit active, fractionable US-equity eligibility for each frozen symbol.
    public async Task<AssetSnapshot> GetAssetAsync(string symbol, CancellationToken cancellationToken)
    {
        var e = (await SendAsync(HttpMethod.Get, $"/v2/assets/{Uri.EscapeDataString(symbol)}", null, false, cancellationToken))!.Value;
        return new AssetSnapshot(Text(e, "symbol"), Bool(e, "tradable"), Bool(e, "fractionable"), Text(e, "status"), Text(e, "class"));
    }

    // Positions are read account-wide so external changes cannot be mistaken for experiment-owned shares.
    public async Task<IReadOnlyList<PositionSnapshot>> GetPositionsAsync(CancellationToken cancellationToken)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/positions", null, false, cancellationToken))!.Value;
        RequireArray(e);
        return e.EnumerateArray().Select(p => new PositionSnapshot(Text(p, "symbol"), Number(p, "qty"))).ToArray();
    }

    // Alpaca's maximum open-order page is bounded; a full page is ambiguous and requires operator reconciliation.
    public async Task<IReadOnlyList<OrderObservation>> GetOpenOrdersAsync(CancellationToken cancellationToken)
    {
        var e = (await SendAsync(HttpMethod.Get, "/v2/orders?status=open&limit=500&nested=true", null, false, cancellationToken))!.Value;
        RequireArray(e);
        if (e.GetArrayLength() >= 500) throw new InvalidDataException("Open-order response reached its limit; complete conflict checks cannot be proved.");
        return e.EnumerateArray().Select(ParseOrder).ToArray();
    }

    // Only an explicit 404 means absent; outages, redirects and malformed responses never authorize another order.
    public async Task<OrderObservation?> FindOrderAsync(string clientOrderId, CancellationToken cancellationToken)
    {
        var e = await SendAsync(HttpMethod.Get, $"/v2/orders:by_client_order_id?client_order_id={Uri.EscapeDataString(clientOrderId)}", null, true, cancellationToken);
        return e.HasValue ? ParseOrder(e.Value) : null;
    }

    // Every entry is a simple regular-hours DAY market notional; exits specify exact owned fractional shares.
    public async Task<OrderObservation> SubmitOrderAsync(OrderIntent intent, CancellationToken cancellationToken)
    {
        if (intent.Side is not ("buy" or "sell") || (intent.Notional.HasValue == intent.Quantity.HasValue) ||
            (intent.Side == "buy" && (intent.Notional is not > 0 or > 2000 || intent.Quantity.HasValue)) ||
            (intent.Side == "sell" && (intent.Quantity is not > 0 || intent.Notional.HasValue)))
            throw new InvalidDataException("Paper order intent is not an allowed cash-notional buy or fill-owned quantity sell.");
        var payload = new Dictionary<string, object> { ["symbol"] = intent.Symbol, ["side"] = intent.Side,
            ["type"] = "market", ["time_in_force"] = "day", ["extended_hours"] = false,
            ["order_class"] = "simple", ["client_order_id"] = intent.ClientOrderId };
        if (intent.Notional.HasValue) payload["notional"] = intent.Notional.Value.ToString(CultureInfo.InvariantCulture);
        if (intent.Quantity.HasValue) payload["qty"] = intent.Quantity.Value.ToString(CultureInfo.InvariantCulture);
        var e = await SendAsync(HttpMethod.Post, "/v2/orders", JsonSerializer.Serialize(payload), false, cancellationToken);
        return ParseOrder(e!.Value);
    }

    // Cancel only a specific known order; no account-wide liquidation or cancel endpoint exists here.
    public async Task CancelOrderAsync(string orderId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(orderId, out _)) throw new InvalidDataException("A broker order UUID is required for cancellation.");
        await SendAsync(HttpMethod.Delete, $"/v2/orders/{Uri.EscapeDataString(orderId)}", null, false, cancellationToken);
    }

    // Pin each absolute URI, reject redirects, archive raw responses before parsing, and perform no automatic retry.
    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, string? body, bool allowNotFound, CancellationToken ct)
    {
        if (EvidenceDirectory is null) throw new InvalidOperationException("An evidence directory must be bound by the paper runner before HTTP calls.");
        if (!path.StartsWith("/v2/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal)) throw new InvalidDataException("Unsupported paper request path.");
        var uri = new Uri(PaperOrigin + path, UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, PaperTradingRest.Host, StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("Only the pinned Alpaca paper HTTPS host is permitted.");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("APCA-API-KEY-ID", keyId);
        request.Headers.Add("APCA-API-SECRET-KEY", secretKey);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var requestedAt = DateTimeOffset.UtcNow;
        Archive(new { Kind = "request", RequestedAtUtc = requestedAt, Method = method.Method, Uri = uri.AbsoluteUri, Body = body });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        var payload = await response.Content.ReadAsStringAsync(ct);
        Archive(new { Kind = "response", RequestedAtUtc = requestedAt, ReceivedAtUtc = DateTimeOffset.UtcNow,
            Method = method.Method, Uri = uri.AbsoluteUri, RequestBody = body, StatusCode = (int)response.StatusCode, Body = payload });
        if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Pinned Alpaca paper {method.Method} {uri.AbsolutePath} returned HTTP {(int)response.StatusCode}; raw receipt preserved.", null, response.StatusCode);
        if (string.IsNullOrWhiteSpace(payload))
        {
            if (method == HttpMethod.Delete) return null;
            throw new InvalidDataException("Paper broker returned an empty JSON response.");
        }
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    // Append immutable request/response evidence before any related state transition; omit all credential headers.
    private void Archive<T>(T receipt)
    {
        Directory.CreateDirectory(EvidenceDirectory!);
        var path = Path.Combine(EvidenceDirectory!, $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}.json");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(file, receipt, PaperStateStore.JsonOptions);
        file.Flush(true);
    }

    // Preserve broker cumulative fill evidence and reject advanced/nested orders from the simple-order experiment.
    private static OrderObservation ParseOrder(JsonElement e)
    {
        if (e.TryGetProperty("legs", out var legs) && legs.ValueKind == JsonValueKind.Array && legs.GetArrayLength() != 0)
            throw new InvalidDataException("Nested broker orders are not supported by the isolated experiment.");
        var orderClass = Text(e, "order_class");
        return new OrderObservation(Text(e, "id"), Text(e, "client_order_id"), Text(e, "symbol"), Text(e, "side"),
            Text(e, "status"), Number(e, "filled_qty"), OptionalNumber(e, "filled_avg_price"), OptionalNumber(e, "notional"),
            OptionalNumber(e, "qty"), Text(e, "type"), Text(e, "time_in_force"), Bool(e, "extended_hours"), orderClass == "" ? "simple" : orderClass);
    }

    // Required values fail closed; omitted booleans are never interpreted as safe false values.
    private static string Text(JsonElement e, string name) => e.GetProperty(name).GetString() ?? throw new InvalidDataException($"Missing broker {name}.");
    // Account and quantity decimals retain provider precision rather than binary floating-point rounding.
    private static decimal Number(JsonElement e, string name) => OptionalNumber(e, name) ?? throw new InvalidDataException($"Missing broker {name}.");
    // Null price/notional fields are legitimate only where the caller explicitly models optionality.
    private static decimal? OptionalNumber(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return decimal.Parse(text!, NumberStyles.Number, CultureInfo.InvariantCulture);
    }
    // Safety fields must be actual JSON booleans, rather than absent or truthy strings.
    private static bool Bool(JsonElement e, string name) => e.GetProperty(name).GetBoolean();
    // Every account collection must be explicitly an array, including the empty case.
    private static void RequireArray(JsonElement e) { if (e.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Broker collection must be an array."); }
    // Calendar local exchange times are converted with New York DST rules for their actual source date.
    private static DateTimeOffset ToUtc(DateOnly date, string time)
    {
        var local = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, NewYork.GetUtcOffset(local)).ToUniversalTime();
    }
    // Close the owned handler and its connection pool when the Windows cycle process exits.
    public void Dispose() => client.Dispose();
}
