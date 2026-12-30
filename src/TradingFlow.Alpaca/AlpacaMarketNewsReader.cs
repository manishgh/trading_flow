using System.Globalization;
using System.Text.Json;
using TradingFlow.Domain.Market;

namespace TradingFlow.Alpaca;

/// <summary>One page of market-wide Alpaca news. Skipped counts articles without an id, headline or valid time.</summary>
public sealed record AlpacaMarketNewsPage(
    IReadOnlyList<NewsArticle> Articles, int Skipped, string? NextPageToken, DateTimeOffset ReceivedAtUtc);

/// <summary>
/// Reads Alpaca news for all stocks at once, or for some by name, oldest first. The endpoint allows leaving
/// out the stock filter; checked on 23 December 2026, when it returned every article the site had stored for two hours.
/// </summary>
public sealed class AlpacaMarketNewsReader(HttpClient httpClient, AlpacaCredentialProvider credentials, TimeProvider clock)
{
    private const int PageLimit = 50;

    public bool IsConfigured => credentials.IsConfigured;

    /// <summary>Reads one page; a failed answer throws, so a missing page can never look like an empty one.</summary>
    public async Task<AlpacaMarketNewsPage> ReadPageAsync(
        DateTimeOffset startUtc, DateTimeOffset endUtc, string? pageToken, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? symbols = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(startUtc, endUtc, pageToken, symbols));
        request.Headers.TryAddWithoutValidation("APCA-API-KEY-ID", credentials.KeyId);
        request.Headers.TryAddWithoutValidation("APCA-API-SECRET-KEY", credentials.SecretKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        return ParsePage(document.RootElement, clock.GetUtcNow());
    }

    /// <summary>Reads an article from the live connection, which sends the same fields; null for its other messages.</summary>
    public static NewsArticle? ReadLiveArticle(JsonElement message) =>
        message.TryGetProperty("T", out var kind) && kind.ValueEquals("n") ? AlpacaNewsProvider.ParseArticle(null, message, out _) : null;

    // Requires the news list to be present; an answer without it is an error, not an empty page.
    private static AlpacaMarketNewsPage ParsePage(JsonElement root, DateTimeOffset receivedAtUtc)
    {
        var parsed = root.GetProperty("news").EnumerateArray()
            .Select(item => AlpacaNewsProvider.ParseArticle(null, item, out _)).ToArray();
        var articles = parsed.OfType<NewsArticle>().ToArray();
        var next = root.TryGetProperty("next_page_token", out var token) ? token.GetString() : null;
        return new(articles, parsed.Length - articles.Length, String.IsNullOrWhiteSpace(next) ? null : next, receivedAtUtc);
    }

    // Oldest first, so an interrupted read still leaves an unbroken period behind it.
    private static Uri BuildUrl(DateTimeOffset startUtc, DateTimeOffset endUtc, string? pageToken, IReadOnlyCollection<string>? symbols)
    {
        var query = $"/v1beta1/news?start={Time(startUtc)}&end={Time(endUtc)}&limit={PageLimit}&sort=asc&include_content=true" +
            (symbols is null ? null : "&symbols=" + Uri.EscapeDataString(String.Join(',', symbols)));
        return new(AlpacaEndpointResolver.Resolve(TradingFlow.Engine.Configuration.ProductionProfile.Paper).MarketDataRest,
            pageToken is null ? query : $"{query}&page_token={Uri.EscapeDataString(pageToken)}");
    }

    // The endpoint's time format, whole seconds in UTC.
    private static string Time(DateTimeOffset time) =>
        Uri.EscapeDataString(time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
}
