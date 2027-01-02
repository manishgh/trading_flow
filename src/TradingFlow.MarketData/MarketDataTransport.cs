using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using TradingFlow.Data.Reference;

namespace TradingFlow.MarketData;

internal sealed record ProviderReceipt(int Status, ReadOnlyMemory<byte> Body, string Sha256, DateTime ReceivedUtc, string ProviderPath,
    IReadOnlyDictionary<string, string> Headers);

internal sealed class MarketDataTransport(IHttpClientFactory clients, MarketDataAuthentication authentication, TimeProvider clock)
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxInlineRetry = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly Dictionary<MarketDataProvider, MarketDataProviderPace> pace = Enum.GetValues<MarketDataProvider>()
        .ToDictionary(provider => provider, provider => new MarketDataProviderPace(clock, Interval(provider)));

    /// <summary>Whether FRED's public file is read with Windows' own curl first; tests switch it off, because it goes around their HTTP client.</summary>
    internal bool UsesSystemCurl { get; init; } = true;

    // Each provider has a separate connection pool and the page collector has no shared queue with live subscriptions.
    internal static string ClientName(MarketDataProvider provider) => "market-data-pages-" + provider;

    // Retains one real HTTP result or reports that no usable response arrived within the service deadline.
    internal async Task<ProviderReceipt> FetchAsync(ProviderPage page, CancellationToken cancellationToken)
    {
        var authorized = authentication.Authorize(page);
        using var client = clients.CreateClient(ClientName(page.Provider));
        var providerPace = pace[page.Provider];
        if (page.Provider == MarketDataProvider.Fred && authorized.Secrets.Length == 0)
        {
            await providerPace.WaitAsync(cancellationToken);
            return await ReadFredFileAsync(client, page, authorized, cancellationToken);
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await providerPace.WaitAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AttemptTimeout);
            using var request = BuildRequest(page, authorized);
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!Retry(response, providerPace, attempt))
                    return await CaptureAsync(response, page.MaxBodyBytes, authorized, timeout.Token);
            }
            catch (Exception error) when ((error is HttpRequestException or IOException or OperationCanceledException) &&
                !cancellationToken.IsCancellationRequested)
            {
                if (attempt == 3)
                    break;
                providerPace.BackOff(attempt * RetryPause);
            }
        }

        throw Unavailable();
    }

    // .NET's connection to FRED's public file often hangs, so TradingFlow's own FRED reader is used, which knows a second way.
    private async Task<ProviderReceipt> ReadFredFileAsync(HttpClient client, ProviderPage page, AuthorizedPage authorized, CancellationToken cancellationToken)
    {
        ProviderReceipt Receipt(int status, byte[] body) => new(status, body, Hash(body), clock.GetUtcNow().UtcDateTime,
            new Uri(authorized.Url).GetLeftPart(UriPartial.Path), new Dictionary<string, string>());
        try
        {
            var file = await FredSeriesFile.DownloadAsync(client, new Uri(authorized.Url), clock.GetUtcNow(), UsesSystemCurl, UsesSystemCurl, cancellationToken);
            return file.Bytes.Length > page.MaxBodyBytes ? throw Oversized() : Receipt(file.HttpStatus, file.Bytes);
        }
        catch (HttpRequestException error) when (error.StatusCode is { } status)
        {
            return Receipt((int)status, []);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw Unavailable();
        }
    }

    // Reads only the request's fixed data endpoint. Credentials are scoped to this request.
    private static HttpRequestMessage BuildRequest(ProviderPage page, AuthorizedPage authorized)
    {
        var request = new HttpRequestMessage(page.PostBody is null ? HttpMethod.Get : HttpMethod.Post, authorized.Url);
        foreach (var header in authorized.Headers)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (!authorized.Headers.ContainsKey("User-Agent"))
            request.Headers.UserAgent.ParseAdd("TradingFlow/1.0");
        if (page.Provider == MarketDataProvider.Alpaca)
            request.Headers.AcceptEncoding.ParseAdd("identity");
        if (page.PostBody is not null)
        {
            request.Content = new StringContent(page.PostBody, Encoding.UTF8, "application/json");
            request.Headers.Accept.ParseAdd("application/json");
        }

        return request;
    }

    // Retry transient outcomes only, and pass through the final HTTP status even when a provider asks for a long pause.
    private bool Retry(HttpResponseMessage response, MarketDataProviderPace providerPace, int attempt)
    {
        if (response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
            return false;

        var delay = RetryDelay(response.Headers.RetryAfter, attempt);
        providerPace.BackOff(delay);
        return attempt < 3 && delay <= MaxInlineRetry;
    }

    // Honor provider Retry-After dates and seconds without allowing an unbounded service pause.
    private TimeSpan RetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        var requested = retryAfter?.Delta ?? retryAfter?.Date - clock.GetUtcNow() ?? TimeSpan.Zero;
        if (requested > MaxBackoff) return MaxBackoff;
        return requested > attempt * RetryPause ? requested : attempt * RetryPause;
    }

    // Alpaca uses identity HTTP entity bytes. Other providers may be decoded by the client. Never disclose error bodies.
    private async Task<ProviderReceipt> CaptureAsync(HttpResponseMessage response, int maximum, AuthorizedPage authorized, CancellationToken token)
    {
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentEncoding.Any(encoding => !String.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)))
            throw new MarketDataRefused(502, "The provider response used an unsupported content encoding.");

        var body = response.IsSuccessStatusCode
            ? await ReadBoundedAsync(response.Content, maximum, token)
            : ReadOnlyMemory<byte>.Empty;
        var now = clock.GetUtcNow().UtcDateTime;
        if (ContainsSecret(body.Span, authorized.Secrets))
            throw new MarketDataRefused(502, "The provider response was withheld because it contained service credentials.");

        var providerPath = new Uri(authorized.Url).GetLeftPart(UriPartial.Path);
        return new((int)response.StatusCode, body, Hash(body.Span), now, providerPath, SafeHeaders(response, authorized.Secrets));
    }

    // Read without trusting an upstream Content-Length or allocating memory for more than this dataset permits.
    private static async Task<ReadOnlyMemory<byte>> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum) throw Oversized();
        using var input = await content.ReadAsStreamAsync(token);
        using var output = new MemoryStream((int)(content.Headers.ContentLength ?? 0));
        var chunk = new byte[64 * 1024];
        int size;
        while ((size = await input.ReadAsync(chunk, token)) > 0)
        {
            var nextSize = checked((int)output.Length + size);
            if (nextSize > maximum) throw Oversized();
            if (nextSize > output.Capacity)
                output.Capacity = Math.Min(maximum, Math.Max(nextSize, 2 * output.Capacity));
            output.Write(chunk, 0, size);
        }

        return output.GetBuffer().AsMemory(0, (int)output.Length);
    }

    // Use typed, bounded header values. Redirects, cookies and upstream diagnostic headers are never returned.
    private static IReadOnlyDictionary<string, string> SafeHeaders(HttpResponseMessage response, string[] secrets)
    {
        Dictionary<string, string> safe = new(StringComparer.Ordinal)
        {
            ["date"] = HttpDate(response.Headers.Date),
            ["retry-after"] = response.Headers.RetryAfter?.ToString() ?? ""
        };
        if (response.IsSuccessStatusCode)
        {
            safe["content-type"] = response.Content.Headers.ContentType?.ToString() ?? "";
            safe["last-modified"] = HttpDate(response.Content.Headers.LastModified);
            safe["etag"] = response.Headers.ETag?.ToString() ?? "";
        }
        foreach (var header in safe.Keys.ToArray())
        {
            var value = safe[header];
            if (value.Length is 0 or > 2048 || value.Any(Char.IsControl) || ContainsSecret(Encoding.UTF8.GetBytes(value), secrets))
                safe.Remove(header);
        }

        return safe;
    }

    // Discloses no credential even when the provider echoes it verbatim in a successful body or header.
    private static bool ContainsSecret(ReadOnlySpan<byte> bytes, string[] secrets)
    {
        foreach (var secret in secrets)
            if (bytes.IndexOf(Encoding.UTF8.GetBytes(secret)) >= 0)
                return true;
        return false;
    }

    // The hash describes exactly the body representation sent through the pipe.
    internal static string Hash(ReadOnlySpan<byte> body) => Convert.ToHexStringLower(SHA256.HashData(body));

    // An RFC HTTP date contains only the parsed timestamp, never upstream header text.
    private static string HttpDate(DateTimeOffset? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "";

    // SEC stays below its 10 requests/second guidance even while ordinary news uses its own client.
    private static TimeSpan Interval(MarketDataProvider provider) => provider switch
    {
        MarketDataProvider.Sec => TimeSpan.FromMilliseconds(250),
        MarketDataProvider.Alpaca => TimeSpan.FromMilliseconds(600),
        MarketDataProvider.Fred => TimeSpan.FromMilliseconds(700),
        MarketDataProvider.Finviz => TimeSpan.FromSeconds(1),
        _ => TimeSpan.FromMilliseconds(500)
    };

    // Transport failures disclose neither the request URL nor a provider-supplied error message.
    internal static MarketDataRefused Unavailable() => new(503, "The requested market data provider did not respond within the service deadline.");

    // A provider body beyond the declared dataset limit is never partially returned.
    private static MarketDataRefused Oversized() => new(502, "The provider response exceeded the market data service's page size limit.");
}
