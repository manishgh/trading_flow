using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TradingFlow.MarketData;

public enum MarketDataPipeKind { News, Candle }

internal sealed record MarketDataQuery(
    [property: JsonRequired] string Dataset,
    [property: JsonRequired] string Key,
    [property: JsonRequired] Dictionary<string, string> Params,
    [property: JsonRequired] JsonElement? Payload);

internal enum MarketDataProvider { Alpaca, Cboe, Finra, Finviz, Fred, Sec, Ssga, Fed }

internal sealed record ProviderPage(MarketDataProvider Provider, string Url, int MaxBodyBytes, string? PostBody = null)
{
    internal string Identity => Url + "\n" + PostBody;
}

internal static partial class MarketDataRoutes
{
    private const int StandardLimit = 16 * 1024 * 1024;
    private const int LargeLimit = 32 * 1024 * 1024;
    private const int SecLimit = 64 * 1024 * 1024;
    private const string Alpaca = "https://data.alpaca.markets";
    private const string SecSubmissions = "https://data.sec.gov/submissions/";
    private const string SecArchive = "https://www.sec.gov/Archives/edgar/data/";

    // Rejects unsupported operations before looking up credentials or contacting any provider.
    internal static ProviderPage Resolve(MarketDataPipeKind pipe, MarketDataQuery query)
    {
        if (String.IsNullOrEmpty(query.Dataset) || query.Dataset.Length > 40 ||
            String.IsNullOrEmpty(query.Key) || query.Key.Length > 240 || query.Params is null ||
            query.Params.Count > 20 || query.Params.Any(p => p.Value is null || p.Value.Length > (p.Key == "symbols" ? 8192 : 2048) || p.Value.Any(Char.IsControl)) ||
            query.Payload is not null && query.Dataset != "finra_short_interest")
            throw Refused();

        return pipe == MarketDataPipeKind.Candle ? ResolveCandle(query) : ResolveNews(query);
    }

    // Only the candle service can request stock prices, prints, quotes and OPRA pages.
    private static ProviderPage ResolveCandle(MarketDataQuery query) => query.Dataset switch
    {
        "alpaca_bars" when query.Key == "stocks" =>
            AlpacaPage(query, "/v2/stocks/bars", 10_000, "symbols timeframe start end feed limit adjustment sort page_token asof",
                "symbols timeframe start end", maxSymbols: 400, maxBytes: LargeLimit),
        "alpaca_quotes" => AlpacaTicks(query, "quotes"),
        "alpaca_trades" => AlpacaTicks(query, "trades"),
        "alpaca_opra_snapshots" when IsSymbol(query.Key) =>
            AlpacaPage(query, "/v1beta1/options/snapshots/" + query.Key, 1000,
                "feed limit page_token", "feed", feed: "opra"),
        _ => throw Refused()
    };

    // News owns event evidence, reference data and government releases.
    private static ProviderPage ResolveNews(MarketDataQuery query) => query.Dataset switch
    {
        "alpaca_news" when query.Key == "news" =>
            AlpacaPage(query, "/v1beta1/news", 50, "symbols start end sort limit include_content exclude_contentless page_token",
                "symbols start end"),
        "alpaca_corporate_actions" when query.Key == "stocks" =>
            AlpacaPage(query, "/v1/corporate-actions", 1000, "symbols types start end limit sort page_token",
                "start end", maxSymbols: 50),
        "fred" when FredSeriesPattern().IsMatch(query.Key) => Fred(query),
        "cboe_vix" when query.Key is "VIX" or "VIX3M" =>
            Fixed(query, MarketDataProvider.Cboe, $"https://cdn.cboe.com/api/global/us_indices/daily_prices/{query.Key}_History.csv"),
        "sec_tickers" when query.Key == "company_tickers" =>
            Fixed(query, MarketDataProvider.Sec, "https://www.sec.gov/files/company_tickers.json", SecLimit),
        "sec_submissions" when CikPattern().IsMatch(query.Key) =>
            Fixed(query, MarketDataProvider.Sec, $"{SecSubmissions}CIK{query.Key.PadLeft(10, '0')}.json", SecLimit),
        "sec_submission_history" when SubmissionPattern().IsMatch(query.Key) =>
            Fixed(query, MarketDataProvider.Sec, SecSubmissions + query.Key, SecLimit),
        "sec_companyfacts" when CikPattern().IsMatch(query.Key) =>
            Fixed(query, MarketDataProvider.Sec, $"https://data.sec.gov/api/xbrl/companyfacts/CIK{query.Key.PadLeft(10, '0')}.json", SecLimit),
        "sec_filing_document" when FilingPattern().IsMatch(query.Key) =>
            Fixed(query, MarketDataProvider.Sec, SecArchive + query.Key, SecLimit),
        "finviz_screener" when query.Key == "elite" => Finviz(query),
        "finra_short_volume" when IsDate(query.Key, "yyyyMMdd") =>
            Fixed(query, MarketDataProvider.Finra, $"https://cdn.finra.org/equity/regsho/daily/CNMSshvol{query.Key}.txt"),
        "finra_short_interest" when query.Key == "consolidatedShortInterest" => Finra(query),
        "spy_holdings" when query.Key == "SPY" =>
            Fixed(query, MarketDataProvider.Ssga, "https://www.ssga.com/library-content/products/fund-data/etfs/us/holdings-daily-us-en-spy.xlsx"),
        "fed_press" when query.Key == "monetary" =>
            Fixed(query, MarketDataProvider.Fed, "https://www.federalreserve.gov/feeds/press_monetary.xml"),
        _ => throw Refused()
    };

    // Single-stock history and multi-stock history have different Alpaca routes.
    private static ProviderPage AlpacaTicks(MarketDataQuery query, string kind)
    {
        const string view = "start end feed limit sort page_token asof";
        if (query.Key == "stocks")
            return AlpacaPage(query, "/v2/stocks/" + kind, 10_000, view + " symbols", "symbols start end");
        if (!IsSymbol(query.Key)) throw Refused();
        return AlpacaPage(query, $"/v2/stocks/{query.Key}/{kind}", 10_000, view, "start end");
    }

    // Accepts only known scalar selectors, at most one page and valid bounded page/symbol counts.
    private static ProviderPage AlpacaPage(MarketDataQuery query, string path, int maxLimit, string allowed, string required,
        int maxSymbols = 50, string feed = "sip", int maxBytes = StandardLimit)
    {
        CheckParameters(query, allowed, required);
        var p = query.Params;
        if (p.TryGetValue("limit", out var limit) && !NumberInRange(limit, 1, maxLimit) ||
            p.TryGetValue("symbols", out var names) && !ValidSymbols(names, maxSymbols) ||
            p.TryGetValue("feed", out var selectedFeed) && selectedFeed != feed ||
            p.TryGetValue("page_token", out var token) && !TokenPattern().IsMatch(token) ||
            p.TryGetValue("sort", out var sort) && sort is not ("asc" or "desc") ||
            p.TryGetValue("adjustment", out var adjust) && adjust is not ("raw" or "split" or "dividend" or "all") ||
            p.TryGetValue("timeframe", out var timeframe) && !TimeframePattern().IsMatch(timeframe) ||
            p.TryGetValue("asof", out var asOf) && asOf != "-" && !IsDate(asOf) ||
            p.TryGetValue("types", out var types) && !NamesPattern().IsMatch(types) ||
            p.TryGetValue("include_content", out var include) && include is not ("true" or "false") ||
            p.TryGetValue("exclude_contentless", out var exclude) && exclude is not ("true" or "false"))
            throw Refused();
        if (p.TryGetValue("start", out var start) && p.TryGetValue("end", out var end) &&
            (!TryBound(start, out var from) || !TryBound(end, out var until) || from > until))
            throw Refused();
        return new(MarketDataProvider.Alpaca, WithQuery(Alpaca + path, p), maxBytes);
    }

    // The series ID is part of the vetted page; credentials are appended by the service later.
    private static ProviderPage Fred(MarketDataQuery query)
    {
        CheckParameters(query, "observation_start observation_end realtime_start realtime_end output_type");
        var p = query.Params;
        if (p.Any(pair => pair.Key == "output_type" ? !NumberInRange(pair.Value, 1, 4) : !IsDate(pair.Value)) ||
            Reversed(p, "observation_start", "observation_end") || Reversed(p, "realtime_start", "realtime_end"))
            throw Refused();
        return new(MarketDataProvider.Fred, WithQuery("https://api.stlouisfed.org/fred/series/observations",
            p.Append(new("series_id", query.Key)).Append(new("file_type", "json"))), StandardLimit);
    }

    // Export parameters are kept distinct from the service's Finviz account key.
    private static ProviderPage Finviz(MarketDataQuery query)
    {
        CheckParameters(query, "v c f", "v");
        var p = query.Params;
        if (!NumberInRange(p["v"], 100, 200) ||
            p.TryGetValue("c", out var columns) && !ColumnsPattern().IsMatch(columns) ||
            p.TryGetValue("f", out var filters) && !FinvizFiltersPattern().IsMatch(filters))
            throw Refused();
        return new(MarketDataProvider.Finviz, WithQuery("https://elite.finviz.com/export.ashx", p), LargeLimit);
    }

    // Only this fixed FINRA query accepts a request body, and only its short-interest selectors are legal.
    private static ProviderPage Finra(MarketDataQuery query)
    {
        CheckParameters(query, "");
        return new(MarketDataProvider.Finra, "https://api.finra.org/data/group/otcMarket/name/consolidatedShortInterest",
            StandardLimit, FinraShortInterest.Parse(query.Payload));
    }

    // Fixed endpoints cannot be parameterized by callers.
    private static ProviderPage Fixed(MarketDataQuery query, MarketDataProvider provider, string url, int maxBytes = StandardLimit)
    {
        CheckParameters(query, "");
        return new(provider, url, maxBytes);
    }

    // Canonical sorting lets differently ordered JSON deduplicate the same provider operation.
    internal static string WithQuery(string url, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        string query = String.Join("&", parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return query.Length == 0 ? url : url + (url.Contains('?') ? "&" : "?") + query;
    }

    // Both bounds are verified as ISO dates before lexical comparison.
    private static bool Reversed(Dictionary<string, string> p, string first, string last) =>
        p.TryGetValue(first, out var from) && p.TryGetValue(last, out var until) && String.CompareOrdinal(from, until) > 0;

    // Restricts the selected operation without adding route-specific parsing to the pipe layer.
    private static void CheckParameters(MarketDataQuery query, string allowed, string required = "")
    {
        var names = allowed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (query.Params.Keys.Any(name => !names.Contains(name, StringComparer.Ordinal)) ||
            required.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(name => !query.Params.ContainsKey(name)))
            throw Refused();
    }

    // Limits are decimal positive integers, written without signs or separators.
    private static bool NumberInRange(string value, int lower, int upper) =>
        Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number >= lower && number <= upper;

    // Dates must match their exact provider spelling.
    internal static bool IsDate(string value, string format = "yyyy-MM-dd") =>
        DateOnly.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    // Time bounds are dates or explicitly offset ISO timestamps; no local time inference.
    private static bool TryBound(string value, out DateTimeOffset bound)
    {
        bound = default;
        return BoundPattern().IsMatch(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out bound);
    }

    // An empty or oversized list cannot fan out a query.
    internal static bool ValidSymbols(string names, int maximum)
    {
        var symbols = names.Split(',');
        return symbols.Length <= maximum && symbols.All(IsSymbol);
    }

    // Only provider stock spelling is allowed, especially when it appears in a path segment.
    internal static bool IsSymbol(string symbol) => SymbolPattern().IsMatch(symbol);

    // Refusals contain no caller text or provider configuration.
    internal static MarketDataRefused Refused() => new(400, "The market data request has an unsupported dataset, key, or parameters.");

    [GeneratedRegex(@"\A[A-Z0-9][A-Z0-9._-]{0,15}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolPattern();
    [GeneratedRegex(@"\A[A-Z0-9][A-Z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FredSeriesPattern();
    [GeneratedRegex(@"\A[0-9]{1,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CikPattern();
    [GeneratedRegex(@"\ACIK[0-9]{10}-submissions-[0-9]{3,6}\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex SubmissionPattern();
    [GeneratedRegex(@"\A[0-9]{1,10}/[0-9]{18}/[a-zA-Z0-9][a-zA-Z0-9._-]{0,159}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FilingPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9_=+/.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
    [GeneratedRegex(@"\A[0-9]{1,2}(Min|Hour|Day|Week|Month)\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeframePattern();
    [GeneratedRegex(@"\A[a-z0-9_,]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamesPattern();
    [GeneratedRegex(@"\A[0-9]+(?:,[0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnsPattern();
    [GeneratedRegex(@"\A[a-zA-Z0-9_.,%+\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex FinvizFiltersPattern();
    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}(?:T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,9})?(?:Z|[+-][0-9]{2}:[0-9]{2}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex BoundPattern();
}
