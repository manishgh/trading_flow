using System.Globalization;
using System.Net;
using System.Text.Json;

namespace TradingFlow.Alpaca;

/// <summary>One candle exactly as Alpaca sent it, with the average price and number of trades. Start is the beginning of its period.</summary>
public sealed record AlpacaBar(
    string Symbol, DateTimeOffset StartUtc, double Open, double High, double Low, double Close, long Volume, double? Vwap, long? TradeCount);

/// <summary>One page of candles and the moment it arrived on this computer.</summary>
public sealed record AlpacaBarPage(IReadOnlyList<AlpacaBar> Bars, string? NextPageToken, DateTimeOffset ReceivedAtUtc);

/// <summary>Alpaca refuses a whole request when one of its stocks has an impossible name; this says which one.</summary>
public sealed class InvalidStockException(string symbol) : Exception($"Alpaca does not accept the stock {symbol}.")
{
    public string Symbol => symbol;
}

/// <summary>
/// Reads candles of all US exchanges page by page. It sends market-data requests only and has no way to send an order.
/// Unlike <see cref="AlpacaMarketDataProvider"/> it keeps the average price, the number of trades and the time of arrival.
/// </summary>
public sealed class AlpacaBarReader(HttpClient httpClient, AlpacaCredentialProvider credentials, TimeProvider clock)
{
    private const string InvalidStock = "invalid symbol: ";

    public bool IsConfigured => credentials.IsConfigured;

    /// <summary>
    /// Reads one page for up to 200 stocks. Start and end are the first and last candle start wanted, both included.
    /// Any failed answer throws, so a missing page can never look like minutes without trades. NamesOf is the day on which the stocks had these names; without it
    /// Alpaca takes today.
    /// </summary>
    public async Task<AlpacaBarPage> ReadPageAsync(IEnumerable<string> symbols, string timeframe, string adjustment,
        DateTimeOffset startUtc, DateTimeOffset endUtc, string? pageToken, CancellationToken cancellationToken, DateOnly? namesOf = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(symbols, timeframe, adjustment, startUtc, endUtc, pageToken, namesOf));
        request.Headers.TryAddWithoutValidation("APCA-API-KEY-ID", credentials.KeyId);
        request.Headers.TryAddWithoutValidation("APCA-API-SECRET-KEY", credentials.SecretKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest) ThrowIfInvalidStock(await response.Content.ReadAsStringAsync(cancellationToken));
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var next = document.RootElement.GetProperty("next_page_token").GetString();
        var bars = document.RootElement.GetProperty("bars");
        var parsed = bars.ValueKind == JsonValueKind.Null ? []
            : bars.EnumerateObject().Select(stock => (stock.Name, stock.Value)).SelectMany(stock => stock.Value.EnumerateArray().Select(bar => Parse(stock.Name, bar))).ToArray();
        return new(parsed, String.IsNullOrWhiteSpace(next) ? null : next, clock.GetUtcNow());
    }

    /// <summary>Reads every page. A repeated page mark is an error, because the answer would then never be complete.</summary>
    public async Task<(IReadOnlyList<AlpacaBar> Bars, DateTimeOffset ReceivedAtUtc)> ReadAllAsync(IReadOnlyCollection<string> symbols, string timeframe,
        string adjustment, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken, DateOnly? namesOf = null)
    {
        var bars = new List<AlpacaBar>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AlpacaBarPage page;
        string? token = null;
        do
        {
            page = await ReadPageAsync(symbols, timeframe, adjustment, startUtc, endUtc, token, cancellationToken, namesOf);
            bars.AddRange(page.Bars);
            token = page.NextPageToken;
            if (token is not null && !seen.Add(token)) throw new InvalidDataException("Alpaca repeated a page mark, so the answer is incomplete.");
        } while (token is not null);
        return (bars, page.ReceivedAtUtc);
    }

    // Finds the refused stock in Alpaca's message, if that is what the message is about.
    private static void ThrowIfInvalidStock(string answer)
    {
        var at = answer.IndexOf(InvalidStock, StringComparison.Ordinal);
        if (at >= 0) throw new InvalidStockException(answer[(at + InvalidStock.Length)..].Split('"', ',', ' ')[0]);
    }

    // Maps Alpaca's one-letter names. A volume with decimals is rounded, because one odd number must not stop all stocks.
    private static AlpacaBar Parse(string symbol, JsonElement bar) => new(
        symbol, bar.GetProperty("t").GetDateTimeOffset(), bar.GetProperty("o").GetDouble(), bar.GetProperty("h").GetDouble(),
        bar.GetProperty("l").GetDouble(), bar.GetProperty("c").GetDouble(), (long)Math.Round(bar.GetProperty("v").GetDecimal()),
        bar.TryGetProperty("vw", out var average) && average.ValueKind == JsonValueKind.Number ? average.GetDouble() : null,
        bar.TryGetProperty("n", out var trades) && trades.ValueKind == JsonValueKind.Number ? (long)trades.GetDecimal() : null);

    // Builds the request; the feed is always all US exchanges (sip).
    private static Uri BuildUrl(IEnumerable<string> symbols, string timeframe, string adjustment, DateTimeOffset startUtc, DateTimeOffset endUtc, string? pageToken, DateOnly? namesOf)
    {
        var length = timeframe switch { "1m" => "1Min", "1d" => "1Day", _ => throw new ArgumentOutOfRangeException(nameof(timeframe), timeframe, "Only 1m and 1d candles are read.") };
        var query = $"/v2/stocks/bars?symbols={Uri.EscapeDataString(String.Join(',', symbols))}&timeframe={length}&adjustment={adjustment}" +
            $"&feed=sip&limit=10000&sort=asc&start={Time(startUtc)}&end={Time(endUtc)}{(namesOf is { } day ? $"&asof={day:yyyy-MM-dd}" : String.Empty)}";
        return new(AlpacaEndpointResolver.Resolve(TradingFlow.Engine.Configuration.ProductionProfile.Paper).MarketDataRest,
            pageToken is null ? query : $"{query}&page_token={Uri.EscapeDataString(pageToken)}");
    }

    // The endpoint's time format, whole seconds in UTC.
    private static string Time(DateTimeOffset time) =>
        Uri.EscapeDataString(time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
}
