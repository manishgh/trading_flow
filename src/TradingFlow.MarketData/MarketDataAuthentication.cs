using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using TradingFlow.Alpaca;

namespace TradingFlow.MarketData;

internal sealed record AuthorizedPage(string Url, IReadOnlyDictionary<string, string> Headers, string[] Secrets);

internal sealed class MarketDataAuthentication(AlpacaCredentialProvider alpaca, IConfiguration configuration, Func<string, string?> readSetting)
{
    // Attach only the selected provider's own settings. The incoming pipe headers never reach this method.
    internal AuthorizedPage Authorize(ProviderPage page) => page.Provider switch
    {
        MarketDataProvider.Alpaca => AuthorizeAlpaca(page),
        MarketDataProvider.Sec => AuthorizeSec(page),
        MarketDataProvider.Fred => AuthorizeFred(page),
        MarketDataProvider.Finviz => AuthorizeFinviz(page),
        _ => Public(page.Url)
    };

    // The existing Alpaca credential provider supplies the same account settings as the candle and news readers.
    private AuthorizedPage AuthorizeAlpaca(ProviderPage page)
    {
        var key = Required(alpaca.KeyId);
        var secret = Required(alpaca.SecretKey);
        return new(page.Url, new Dictionary<string, string> { ["APCA-API-KEY-ID"] = key, ["APCA-API-SECRET-KEY"] = secret },
            [key, secret]);
    }

    // SEC requires an identifiable service-owned contact with every request to either SEC host.
    private AuthorizedPage AuthorizeSec(ProviderPage page)
    {
        var contact = Required(readSetting("SEC_USER_AGENT") ?? configuration["SEC_USER_AGENT"] ?? configuration["Sec:UserAgent"]);
        return new(page.Url, new Dictionary<string, string> { ["User-Agent"] = contact }, [contact]);
    }

    // Public CSV is allowed for ordinary FRED data. Vintage requests always require an authenticated JSON observation page.
    private AuthorizedPage AuthorizeFred(ProviderPage page)
    {
        var key = readSetting("FRED_API_KEY") ?? configuration["FRED_API_KEY"] ?? configuration["Fred:ApiKey"];
        if (!String.IsNullOrWhiteSpace(key))
            return AddQuerySecret(page.Url, "api_key", key);

        var parameters = QueryHelpers.ParseQuery(new Uri(page.Url).Query);
        if (parameters.ContainsKey("realtime_start") || parameters.ContainsKey("realtime_end") || parameters.ContainsKey("output_type"))
            throw Unavailable();
        return Public(MarketDataRoutes.WithQuery("https://fred.stlouisfed.org/graph/fredgraph.csv",
            [new("id", parameters["series_id"].ToString()), .. CsvDates(parameters)]));
    }

    // The public file names the asked first and last day in its own way; without them it would give the whole series.
    private static IEnumerable<KeyValuePair<string, string>> CsvDates(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> parameters) =>
        new[] { (Asked: "observation_start", Csv: "cosd"), (Asked: "observation_end", Csv: "coed") }.Where(day => parameters.ContainsKey(day.Asked))
            .Select(day => new KeyValuePair<string, string>(day.Csv, parameters[day.Asked].ToString()));

    // Finviz services already use FINVIZ_API_KEY; the Elite-specific setting can supply a distinct export account.
    private AuthorizedPage AuthorizeFinviz(ProviderPage page) =>
        AddQuerySecret(page.Url, "auth", readSetting("FINVIZ_ELITE_AUTH") ?? configuration["FINVIZ_ELITE_AUTH"] ??
            readSetting("FINVIZ_API_KEY") ?? configuration["FINVIZ_API_KEY"] ?? configuration["Finviz:AuthToken"]);

    // Query credentials are appended after route and parameter checks. Keep both spellings available for leak checks.
    private static AuthorizedPage AddQuerySecret(string url, string parameter, string? value)
    {
        var secret = Required(value);
        return new(MarketDataRoutes.WithQuery(url, [new(parameter, secret)]), new Dictionary<string, string>(),
            [secret, Uri.EscapeDataString(secret)]);
    }

    // Public providers receive neither an account secret nor a pipe identity.
    private static AuthorizedPage Public(string url) => new(url, new Dictionary<string, string>(), []);

    // Only well-formed settings may be added to an upstream request.
    private static string Required(string? value) =>
        String.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Any(Char.IsControl) ? throw Unavailable() : value.Trim();

    // Configuration refusals disclose no setting values.
    private static MarketDataRefused Unavailable() => new(503, "The service has no usable credentials for the requested market data.");
}
