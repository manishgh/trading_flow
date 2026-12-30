using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Web.Services;

public sealed record AlpacaLatestQuote(
    string Ticker,
    decimal? BidPrice,
    decimal? AskPrice,
    decimal? BidSize,
    decimal? AskSize,
    DateTimeOffset? Timestamp)
{
    /// <summary>The Alpaca feed that supplied the quote: <c>sip</c>, or <c>overnight</c> (Blue Ocean ATS, 8pm-4am New York).</summary>
    public string Feed { get; init; } = "sip";

    public decimal? MidPrice => BidPrice is { } bid && AskPrice is { } ask ? (bid + ask) / 2m : AskPrice ?? BidPrice;

    /// <summary>Whether bid and ask are more than 1% apart, or one of them is missing. The middle then says little about what the stock is worth.</summary>
    public bool IsWide => (BidPrice, AskPrice) switch
    {
        (null, null) => false,
        ({ } bid, { } ask) => Math.Abs(ask - bid) > (bid + ask) / 2m * WidestTrustedSpread,
        _ => true
    };

    // The user's limit of 30 December 2026: 1% of the middle.
    private const decimal WidestTrustedSpread = 0.01m;

    public string DisplayPrice => Format(MidPrice);

    public string DisplayBid => Format(BidPrice);

    public string DisplayAsk => Format(AskPrice);

    public string BuyCaption => AskPrice is { } ask ? $"Buy {Format(ask)}" : "Buy";

    public string SellCaption => BidPrice is { } bid ? $"Sell {Format(bid)}" : "Sell";

    public static string Format(decimal? value)
    {
        if (value is null)
        {
            return "--";
        }

        return value.Value >= 1m
            ? value.Value.ToString("0.00", CultureInfo.InvariantCulture)
            : value.Value.ToString("0.0000", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The last completed regular-session close before today in New York, from
/// Alpaca's daily bars. The desk's Change and Change % read against it.
/// </summary>
/// <param name="Ticker">Upper-case symbol.</param>
/// <param name="Close">That session's closing price.</param>
/// <param name="SessionDate">The New York date of that session.</param>
public sealed record AlpacaPreviousClose(string Ticker, decimal Close, DateOnly SessionDate);

/// <summary>Provider daily-bar volume, including eligible extended-hours trades. The bar boundary identifies its New York date;
/// AsOfUtc is local receipt time, not a provider update timestamp. An older daily bar retains its actual date.</summary>
public sealed record AlpacaSessionVolume(string Ticker, decimal Volume, DateTimeOffset BarTimestamp,
    DateOnly SessionDate, DateTimeOffset AsOfUtc, string Feed);

/// <summary>The last trade Alpaca reports, also outside regular hours.</summary>
public sealed record AlpacaLastTrade(decimal Price, DateTimeOffset TradedAtUtc);

/// <summary>Display facts read together from one provider snapshot; each fact may be unavailable.</summary>
public sealed record AlpacaDisplaySnapshot(AlpacaPreviousClose? PreviousClose, AlpacaSessionVolume? SessionVolume, AlpacaLastTrade? LastTrade = null);

/// <summary>
/// Reads Alpaca's latest stock quotes for the selected wishlist. This is kept
/// separate from the paper runner because watchlist display needs bid/ask now,
/// while strategy execution still owns its own warmed candle pipeline.
/// </summary>
public sealed class AlpacaQuoteService
{
    internal const string HttpClientName = "AlpacaLatestQuotes";

    private readonly AlpacaCredentialProvider credentials;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly ILogger<AlpacaQuoteService> logger;

    /// <summary>
    /// Previous closes by feed, symbol and New York date. A close only changes once a
    /// day, so a symbol is read from Alpaca once per day; failures are not cached.
    /// </summary>
    private readonly ConcurrentDictionary<(string Feed, string Symbol, DateOnly Date), AlpacaPreviousClose> previousCloses = new();
    private readonly SemaphoreSlim snapshotGate = new(1, 1);
    private readonly Dictionary<(string Feed, string Symbol, DateOnly Date), CachedDisplaySnapshot> displaySnapshots = new();
    private sealed record CachedDisplaySnapshot(AlpacaDisplaySnapshot Value, DateTimeOffset ExpiresAtUtc);
    private static readonly TimeSpan DisplaySnapshotLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MissingSnapshotLifetime = TimeSpan.FromSeconds(10);
    private const int MaximumDisplaySnapshots = 4096;

    private const int SnapshotBatchSize = 100;

    // A streamed quote younger than this is used as is; only symbols without one fall back to a REST read.
    private static readonly TimeSpan StreamedQuoteMaximumAge = TimeSpan.FromSeconds(60);
    private readonly LiveQuoteBook streamed;
    private readonly TimeProvider clock;

    public AlpacaQuoteService(
        AlpacaCredentialProvider credentials,
        IHttpClientFactory httpClientFactory,
        ILogger<AlpacaQuoteService> logger,
        LiveQuoteBook? streamed = null,
        TimeProvider? clock = null)
    {
        this.credentials = credentials;
        this.httpClientFactory = httpClientFactory;
        this.logger = logger;
        this.streamed = streamed ?? new LiveQuoteBook();
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Latest quotes for display. Order review and planning pass <paramref name="allowStreamed"/> false so a
    /// price that decides an order always comes from a fresh REST read.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AlpacaLatestQuote>> GetLatestQuotesAsync(
        IReadOnlyCollection<string> tickers,
        string feed,
        CancellationToken cancellationToken,
        bool allowStreamed = true)
    {
        var symbols = tickers
            .Select(ticker => ticker.Trim().ToUpperInvariant())
            .Where(ticker => ticker.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // The shared SIP WebSocket is the source; REST covers only symbols it has not quoted recently.
        var now = clock.GetUtcNow();
        var result = new Dictionary<string, AlpacaLatestQuote>(StringComparer.OrdinalIgnoreCase);
        var useStream = allowStreamed && NormalizeFeed(feed) == "sip";
        foreach (var symbol in symbols)
        {
            if (useStream && streamed.Find(symbol) is { Timestamp: { } at } quote && now - at <= StreamedQuoteMaximumAge)
            {
                result[symbol] = quote;
            }
        }

        var fallback = symbols.Where(symbol => !result.ContainsKey(symbol)).ToArray();
        if (fallback.Length == 0)
        {
            return result;
        }

        if (!credentials.IsConfigured)
        {
            foreach (var symbol in fallback) result[symbol] = Empty(symbol);
            return result;
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var normalizedFeed = NormalizeFeed(feed);
            foreach (var (symbol, quote) in await GetLatestQuotesBatchAsync(client, fallback, normalizedFeed, cancellationToken))
            {
                result[symbol] = quote with { Feed = normalizedFeed };
            }

            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Alpaca latest quotes request failed.");
            foreach (var symbol in fallback) result.TryAdd(symbol, Empty(symbol));
            return result;
        }
    }

    /// <summary>
    /// The newest quote per symbol across feeds: consolidated SIP (streamed first) during pre-market,
    /// regular and after-hours sessions, and Alpaca's overnight feed (Blue Ocean ATS) when SIP has been
    /// silent for 15 minutes, as it is from 8pm to 4am New York time. Each quote carries its feed.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AlpacaLatestQuote>> GetNewestQuotesAsync(
        IReadOnlyCollection<string> tickers,
        CancellationToken cancellationToken,
        bool allowStreamed = true)
    {
        var primary = await GetLatestQuotesAsync(tickers, "sip", cancellationToken, allowStreamed);
        var staleCutoff = clock.GetUtcNow().AddMinutes(-15);
        var silent = primary.Values
            .Where(quote => quote.MidPrice is null || quote.Timestamp is null || quote.Timestamp < staleCutoff)
            .Select(quote => quote.Ticker)
            .ToArray();
        if (silent.Length == 0)
        {
            return primary;
        }

        var overnight = await GetLatestQuotesAsync(silent, "overnight", cancellationToken, allowStreamed: false);
        var merged = new Dictionary<string, AlpacaLatestQuote>(primary, StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, fallback) in overnight)
        {
            var current = merged.GetValueOrDefault(symbol);
            if (fallback.MidPrice is not null &&
                (current?.MidPrice is null || (fallback.Timestamp ?? DateTimeOffset.MinValue) > (current.Timestamp ?? DateTimeOffset.MinValue)))
            {
                merged[symbol] = fallback;
            }
        }

        return merged;
    }

    /// <summary>
    /// Alpaca rejects a multi-symbol request when any symbol is invalid. Isolate the
    /// rejected symbol so one stale wishlist item cannot erase every healthy quote.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, AlpacaLatestQuote>> GetLatestQuotesBatchAsync(
        HttpClient client,
        IReadOnlyList<string> symbols,
        string feed,
        CancellationToken cancellationToken)
    {
        var providerSymbols = symbols
            .Select(AlpacaSymbolMapper.ToProviderSymbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v2/stocks/quotes/latest?symbols={String.Join(",", providerSymbols.Select(Uri.EscapeDataString))}&feed={feed}");
        request.Headers.Add("APCA-API-KEY-ID", credentials.KeyId);
        request.Headers.Add("APCA-API-SECRET-KEY", credentials.SecretKey);

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return ParseQuotes(symbols, body);
        }

        if (response.StatusCode == HttpStatusCode.BadRequest && symbols.Count > 1)
        {
            var invalidSymbol = TryReadInvalidSymbol(body, symbols);
            if (invalidSymbol is not null)
            {
                logger.LogWarning(
                    "Alpaca rejected invalid quote symbol {Ticker}; valid symbols will continue.",
                    invalidSymbol);
                var validSymbols = symbols
                    .Where(symbol => !symbol.Equals(invalidSymbol, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var validResults = await GetLatestQuotesBatchAsync(client, validSymbols, feed, cancellationToken);
                return MergeWithEmpty(validResults, invalidSymbol);
            }

            var midpoint = symbols.Count / 2;
            var left = await GetLatestQuotesBatchAsync(client, symbols.Take(midpoint).ToArray(), feed, cancellationToken);
            var right = await GetLatestQuotesBatchAsync(client, symbols.Skip(midpoint).ToArray(), feed, cancellationToken);
            return left.Concat(right).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        logger.LogWarning(
            "Alpaca latest quotes request failed for {TickerCount} symbol(s) with {StatusCode}: {Body}",
            symbols.Count,
            response.StatusCode,
            body);
        return symbols.ToDictionary(ticker => ticker, Empty, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, AlpacaLatestQuote> ParseQuotes(
        IReadOnlyList<string> symbols,
        string body)
    {
        var results = symbols.ToDictionary(ticker => ticker, Empty, StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("quotes", out var quotes))
        {
            return results;
        }

        var providerToRequested = symbols
            .GroupBy(AlpacaSymbolMapper.ToProviderSymbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        foreach (var quoteProperty in quotes.EnumerateObject())
        {
            var quote = quoteProperty.Value;
            var providerKey = quoteProperty.Name.ToUpperInvariant();
            var bid = ReadDecimal(quote, "bp") is > 0m and var b ? b : (decimal?)null;
            var ask = ReadDecimal(quote, "ap") is > 0m and var a ? a : (decimal?)null;
            var bidSize = ReadDecimal(quote, "bs");
            var askSize = ReadDecimal(quote, "as");
            var timestamp = ReadTimestamp(quote, "t");
            if (providerToRequested.TryGetValue(providerKey, out var targets))
            {
                foreach (var requested in targets)
                {
                    // An empty side of the book is reported as 0; that is no price, not a price of zero.
                    results[requested] = new AlpacaLatestQuote(requested, bid, ask, bidSize, askSize, timestamp);
                }
            }
            else
            {
                results[providerKey] = new AlpacaLatestQuote(providerKey, bid, ask, bidSize, askSize, timestamp);
            }
        }

        return results;
    }

    private static string? TryReadInvalidSymbol(string body, IReadOnlyList<string> requestedSymbols)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("message", out var messageProperty))
            {
                return null;
            }

            const string marker = "invalid symbol:";
            var message = messageProperty.GetString() ?? String.Empty;
            var markerIndex = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                return null;
            }

            var candidate = message[(markerIndex + marker.Length)..].Trim();
            return requestedSymbols.FirstOrDefault(symbol =>
                symbol.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                AlpacaSymbolMapper.ToProviderSymbol(symbol).Equals(candidate, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, AlpacaLatestQuote> MergeWithEmpty(
        IReadOnlyDictionary<string, AlpacaLatestQuote> results,
        string invalidSymbol)
    {
        var merged = results.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        merged[invalidSymbol] = Empty(invalidSymbol);
        return merged;
    }

    private static AlpacaLatestQuote Empty(string ticker) => new(ticker, null, null, null, null, null);

    /// <summary>
    /// The previous close for each symbol, from Alpaca's snapshot endpoint
    /// (<c>/v2/stocks/snapshots</c>, its <c>dailyBar</c> and <c>prevDailyBar</c>).
    /// A symbol Alpaca cannot answer for is simply absent: the desk shows its
    /// change as unknown rather than inventing a reference price.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AlpacaPreviousClose>> GetPreviousClosesAsync(
        IReadOnlyCollection<string> tickers,
        string feed,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var today = NewYorkDate(now);
        var normalizedFeed = NormalizeFeed(feed);
        var symbols = tickers
            .Select(ticker => ticker.Trim().ToUpperInvariant())
            .Where(ticker => ticker.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var results = new Dictionary<string, AlpacaPreviousClose>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in symbols)
        {
            if (previousCloses.TryGetValue((normalizedFeed, symbol, today), out var cached))
            {
                results[symbol] = cached;
            }
        }

        var missing = symbols.Where(symbol => !results.ContainsKey(symbol)).ToArray();
        if (missing.Length == 0 || !credentials.IsConfigured)
        {
            return results;
        }

        foreach (var (symbol, snapshot) in await GetDisplaySnapshotsAsync(missing, normalizedFeed, now, cancellationToken))
        {
            if (snapshot.PreviousClose is { } close) results[symbol] = close;
        }
        return results;
    }

    /// <summary>Read bounded batches for display, sharing a 30-second feed/symbol/date cache. Missing volume is retried after
    /// ten seconds; concurrent readers reuse the same fetch. Previous-close callers keep their separate all-day cache.</summary>
    public async Task<IReadOnlyDictionary<string, AlpacaDisplaySnapshot>> GetDisplaySnapshotsAsync(
        IReadOnlyCollection<string> tickers, string feed, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = NewYorkDate(now);
        var normalizedFeed = NormalizeFeed(feed);
        var symbols = tickers.Select(symbol => symbol.Trim().ToUpperInvariant()).Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await snapshotGate.WaitAsync(cancellationToken);
        try
        {
            TrimDisplaySnapshots(clock.GetUtcNow());
            var missing = symbols.Where(symbol => !displaySnapshots.ContainsKey((normalizedFeed, symbol, today))).ToArray();
            if (credentials.IsConfigured && missing.Length > 0)
            {
                var client = httpClientFactory.CreateClient(HttpClientName);
                foreach (var batch in missing.Chunk(SnapshotBatchSize))
                    await RefreshDisplayBatchAsync(client, batch, normalizedFeed, today, cancellationToken);
            }
            var results = new Dictionary<string, AlpacaDisplaySnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var symbol in symbols)
            {
                var key = (normalizedFeed, symbol, today);
                results[symbol] = displaySnapshots.TryGetValue(key, out var cached) ? cached.Value
                    : new(previousCloses.GetValueOrDefault(key), null);
            }
            TrimDisplaySnapshots(clock.GetUtcNow());
            return results;
        }
        finally { snapshotGate.Release(); }
    }

    // Refresh one batch from one response body; provider failures never make an older volume appear freshly received.
    private async Task RefreshDisplayBatchAsync(HttpClient client, string[] symbols, string feed, DateOnly today,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, AlpacaDisplaySnapshot> fetched = new Dictionary<string, AlpacaDisplaySnapshot>();
        try { fetched = await GetSnapshotBatchAsync(client, symbols, feed, today, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { logger.LogWarning(exception, "Alpaca snapshots request failed; session volume stays unavailable."); }
        var receivedAt = clock.GetUtcNow();
        foreach (var symbol in symbols)
        {
            var key = (feed, symbol, today);
            var value = fetched.GetValueOrDefault(symbol) ?? new AlpacaDisplaySnapshot(null, null);
            if (value.PreviousClose is { } close) previousCloses[key] = close;
            else value = value with { PreviousClose = previousCloses.GetValueOrDefault(key) };
            var lifetime = value.SessionVolume is null ? MissingSnapshotLifetime : DisplaySnapshotLifetime;
            displaySnapshots[key] = new(value, receivedAt + lifetime);
        }
    }

    // Expire obsolete dates and cap retained display entries; all access is protected by snapshotGate.
    private void TrimDisplaySnapshots(DateTimeOffset now)
    {
        foreach (var key in displaySnapshots.Where(pair => pair.Value.ExpiresAtUtc <= now).Select(pair => pair.Key).ToArray())
            displaySnapshots.Remove(key);
        if (displaySnapshots.Count > MaximumDisplaySnapshots)
            foreach (var key in displaySnapshots.OrderBy(pair => pair.Value.ExpiresAtUtc)
                .Take(displaySnapshots.Count - MaximumDisplaySnapshots).Select(pair => pair.Key).ToArray())
                displaySnapshots.Remove(key);
    }

    // Reuse the snapshot endpoint and invalid-symbol isolation for both close and volume display facts.
    private async Task<IReadOnlyDictionary<string, AlpacaDisplaySnapshot>> GetSnapshotBatchAsync(
        HttpClient client,
        IReadOnlyList<string> symbols,
        string feed,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var providerSymbols = symbols
            .Select(AlpacaSymbolMapper.ToProviderSymbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/v2/stocks/snapshots?symbols={String.Join(",", providerSymbols.Select(Uri.EscapeDataString))}&feed={feed}");
        request.Headers.Add("APCA-API-KEY-ID", credentials.KeyId);
        request.Headers.Add("APCA-API-SECRET-KEY", credentials.SecretKey);

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var parsed = ParseDisplaySnapshots(body, today, clock.GetUtcNow(), feed);
            var mapped = new Dictionary<string, AlpacaDisplaySnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var requested in symbols)
            {
                var providerKey = AlpacaSymbolMapper.ToProviderSymbol(requested);
                if (parsed.TryGetValue(requested, out var direct))
                {
                    mapped[requested] = direct;
                }
                else if (parsed.TryGetValue(providerKey, out var viaProvider))
                {
                    mapped[requested] = new AlpacaDisplaySnapshot(
                        viaProvider.PreviousClose is { } close ? close with { Ticker = requested } : null,
                        viaProvider.SessionVolume is { } vol ? vol with { Ticker = requested } : null, viaProvider.LastTrade);
                }
            }
            return mapped;
        }

        // One invalid symbol rejects the whole request; drop it and read the rest.
        if (response.StatusCode == HttpStatusCode.BadRequest && symbols.Count > 1 &&
            TryReadInvalidSymbol(body, symbols) is { } invalidSymbol)
        {
            var valid = symbols.Where(symbol => !symbol.Equals(invalidSymbol, StringComparison.OrdinalIgnoreCase)).ToArray();
            return await GetSnapshotBatchAsync(client, valid, feed, today, cancellationToken);
        }

        logger.LogWarning(
            "Alpaca snapshots request failed for {TickerCount} symbol(s) with {StatusCode}: {Body}",
            symbols.Count,
            response.StatusCode,
            body);
        return new Dictionary<string, AlpacaDisplaySnapshot>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads previous closes from a snapshots response. The multi-symbol response
    /// is keyed by symbol; a <c>snapshots</c> wrapper is accepted too. Either bar
    /// may be null. Pure, so the selection rule is testable against fixtures.
    /// </summary>
    internal static IReadOnlyDictionary<string, AlpacaPreviousClose> ParsePreviousCloses(string body, DateOnly today) =>
        ParseDisplaySnapshots(body, today, null, "sip").Where(pair => pair.Value.PreviousClose is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.PreviousClose!, StringComparer.OrdinalIgnoreCase);

    // Parse both facts once. A null receipt time supports the existing pure close parser without consulting a live clock.
    // Volume is only dailyBar.v: retain its actual date, reject invalid/future timestamps, and never substitute prevDailyBar.
    internal static IReadOnlyDictionary<string, AlpacaDisplaySnapshot> ParseDisplaySnapshots(
        string body, DateOnly today, DateTimeOffset? asOfUtc, string feed)
    {
        var results = new Dictionary<string, AlpacaDisplaySnapshot>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return results;
        if (root.TryGetProperty("snapshots", out var wrapped)) root = wrapped;
        if (root.ValueKind != JsonValueKind.Object) return results;
        foreach (var entry in root.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object) continue;
            var symbol = entry.Name.ToUpperInvariant();
            var bars = new[] { "dailyBar", "prevDailyBar" }
                .Select(name => entry.Value.TryGetProperty(name, out var bar) && bar.ValueKind == JsonValueKind.Object
                    ? (Timestamp: ReadTimestamp(bar, "t"), Close: ReadDecimal(bar, "c"))
                    : (Timestamp: (DateTimeOffset?)null, Close: (decimal?)null))
                .Where(bar => bar.Timestamp is not null && bar.Close is > 0m)
                .Select(bar => (bar.Timestamp!.Value, bar.Close!.Value));
            var previous = SelectPreviousClose(bars, today) is { } selected
                ? new AlpacaPreviousClose(symbol, selected.Close, selected.Date) : null;
            AlpacaSessionVolume? volume = null;
            if (asOfUtc is { } receivedAt && entry.Value.TryGetProperty("dailyBar", out var daily) &&
                daily.ValueKind == JsonValueKind.Object && ReadTimestamp(daily, "t") is { } timestamp &&
                timestamp <= receivedAt && ReadDecimal(daily, "v") is { } shares && shares >= 0m)
                volume = new(symbol, shares, timestamp.ToUniversalTime(), NewYorkDate(timestamp),
                    receivedAt.ToUniversalTime(), NormalizeFeed(feed));
            results[symbol] = new(previous, volume, ReadLastTrade(entry.Value));
        }
        return results;
    }

    // Reads the snapshot's last trade; without a price or a time there is none.
    private static AlpacaLastTrade? ReadLastTrade(JsonElement snapshot) =>
        snapshot.TryGetProperty("latestTrade", out var trade) && trade.ValueKind == JsonValueKind.Object &&
        ReadDecimal(trade, "p") is > 0m and var price && ReadTimestamp(trade, "t") is { } time ? new(price, time.ToUniversalTime()) : null;

    /// <summary>
    /// The most recent daily bar whose New York date is before today. In the
    /// regular session and after hours today's bar is skipped for yesterday's;
    /// before the open the latest bar already is the previous session.
    /// </summary>
    internal static (decimal Close, DateOnly Date)? SelectPreviousClose(
        IEnumerable<(DateTimeOffset Timestamp, decimal Close)> dailyBars,
        DateOnly today)
    {
        return dailyBars
            .Select(bar => (bar.Close, Date: NewYorkDate(bar.Timestamp)))
            .Where(bar => bar.Date < today)
            .OrderByDescending(bar => bar.Date)
            .Select(bar => ((decimal Close, DateOnly Date)?)bar)
            .FirstOrDefault();
    }

    internal static DateOnly NewYorkDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, NewYork).DateTime);

    private static readonly TimeZoneInfo NewYork = ResolveNewYork();

    // Same resolution as the operational strip: IANA id, else the Windows id.
    private static TimeZoneInfo ResolveNewYork()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private static string NormalizeFeed(string feed)
    {
        var normalized = String.IsNullOrWhiteSpace(feed) ? "sip" : feed.Trim().ToLowerInvariant();
        return normalized is "sip" or "iex" or "delayed_sip" or "overnight" or "otc" ? normalized : "sip";
    }

    private static decimal? ReadDecimal(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetDecimal(out var value) => value,
            JsonValueKind.String when Decimal.TryParse(property.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var value) => value,
            _ => null
        };
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(property.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;
    }
}

public static class AlpacaQuoteServiceRegistration
{
    public static IServiceCollection AddAlpacaQuotes(this IServiceCollection services)
    {
        services.AddHttpClient(AlpacaQuoteService.HttpClientName, client =>
        {
            client.BaseAddress = AlpacaEndpointResolver.Resolve(ProductionProfile.Paper).MarketDataRest;
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<AlpacaQuoteService>();
        return services;
    }
}
