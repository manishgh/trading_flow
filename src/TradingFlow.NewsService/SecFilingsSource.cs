using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TradingFlow.Domain.Market;

namespace TradingFlow.NewsService;

/// <summary>
/// Reads the SEC's list of newest filings, one request per form type, for every company with a US ticker. The list
/// reaches back a few business days, so a short downtime can be refilled by reading further pages.
/// </summary>
public sealed partial class SecFilingsSource(HttpClient httpClient, Func<string?> readContact, TimeProvider clock) : INewsSource
{
    internal const string CompanyListUrl = "https://www.sec.gov/files/company_tickers.json";
    private const int PageSize = 100;
    private const int MaximumPages = 10;
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly TimeSpan CompanyListLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan PauseBetweenRequests = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan EveningRelease = TimeSpan.FromHours(6);
    private static readonly TimeSpan EveningReleaseTakesUpTo = TimeSpan.FromHours(1);
    private static readonly TimeSpan LongestHoliday = TimeSpan.FromDays(5);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Company events, periodic reports and the two forms that report a stake of more than 5%.</summary>
    internal static readonly string[] Forms = ["8-K", "10-Q", "10-K", "6-K", "20-F", "SCHEDULE 13D", "SCHEDULE 13G"];

    // Companies file these every business day, so an empty list for one of them is an SEC fault and not a quiet day.
    private static readonly string[] DailyForms = ["8-K", "6-K"];

    private IReadOnlyDictionary<long, string> tickers = new Dictionary<long, string>();
    private DateTimeOffset tickersExpireAtUtc;

    /// <summary>One company's line on a filing: a stake report has one for the owner and one for the company owned.</summary>
    private sealed record FilingLine(string Id, string Form, string Company, long CompanyNumber, string Role,
        string? Link, string? Details, DateTimeOffset AcceptedAtUtc, DateTimeOffset ReceivedAtUtc);

    /// <summary>The lines read for one form, how many could not be used, and whether the SEC's list ended.</summary>
    private sealed record FormRead(IReadOnlyList<FilingLine> Lines, int Skipped, bool ListEnded);

    public string Name => "sec_edgar";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public string? MissingSetting => String.IsNullOrWhiteSpace(readContact()) ? "SEC_USER_AGENT" : null;

    /// <summary>Reads each form back to the last covered moment and joins the lines of the same filing.</summary>
    public async Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken)
    {
        var until = clock.GetUtcNow();
        var from = ReadFrom(coveredUntilUtc, until);
        await RefreshTickersAsync(cancellationToken);
        var forms = new List<FormRead>();
        foreach (var form in Forms) forms.Add(await ReadFormAsync(form, from, cancellationToken));
        var articles = forms.SelectMany(form => form.Lines).GroupBy(line => line.Id, StringComparer.Ordinal)
            .Select(ToArticle).OfType<ReceivedArticle>().ToArray();
        var skipped = forms.Sum(form => form.Skipped);
        return ReachedBackTo(forms) is { } reached
            ? new(articles, reached, until, skipped, ListsStocksInParts: true)
            : new(articles, null, null, skipped, "An SEC list was empty or could not be understood.", ListsStocksInParts: true);
    }

    // The SEC releases most filings accepted after 17:30 New York at about 06:00 on the next business day, still showing the
    // evening time. Until a read after that release is stored, every read therefore goes back over the longest holiday.
    private static DateTimeOffset ReadFrom(DateTimeOffset? coveredUntilUtc, DateTimeOffset nowUtc)
    {
        var from = NewsSourceRules.ReadFrom(coveredUntilUtc, nowUtc);
        var releasedDay = TimeZoneInfo.ConvertTime(nowUtc, NewYork).DateTime.Subtract(EveningRelease).Date;
        var releasedAt = TimeZoneInfo.ConvertTimeToUtc(releasedDay + EveningRelease, NewYork);
        return coveredUntilUtc < releasedAt + EveningReleaseTakesUpTo && nowUtc - LongestHoliday < from ? nowUtc - LongestHoliday : from;
    }

    // Reads further pages until the list reaches the wanted time, ends, or the page limit is hit. An empty page counts
    // as the end only for a form that can be missing for days; otherwise an SEC fault could pass for a complete list.
    private async Task<FormRead> ReadFormAsync(string form, DateTimeOffset from, CancellationToken cancellationToken)
    {
        var lines = new List<FilingLine>();
        var skipped = 0;
        for (var page = 0; page < MaximumPages; page++)
        {
            await Task.Delay(PauseBetweenRequests, clock, cancellationToken);
            var url = $"https://www.sec.gov/cgi-bin/browse-edgar?action=getcurrent&owner=include&count={PageSize}&output=atom" +
                $"&start={page * PageSize}&type={Uri.EscapeDataString(form)}";
            var entries = ParseLines(await GetTextAsync(url, cancellationToken), clock.GetUtcNow());
            lines.AddRange(entries.OfType<FilingLine>());
            skipped += entries.Count(line => line is null);
            if (entries.Length == 0 && (page > 0 || DailyForms.Contains(form))) break;
            if (entries.Length < PageSize) return new(lines, skipped, true);
            if (lines.Count > 0 && lines[^1].AcceptedAtUtc < from) break;
        }

        // The last page can cut a filing between its two companies, so its oldest filing waits for a complete read.
        var cut = lines.LastOrDefault()?.Id;
        return new(lines.Where(line => line.Id != cut).ToArray(), skipped, false);
    }

    // The SEC drops old filings by age for all forms alike, so a list that ended reaches back as far as the oldest one seen.
    private static DateTimeOffset? ReachedBackTo(IReadOnlyList<FormRead> forms)
    {
        if (forms.Any(form => !form.ListEnded && form.Lines.Count == 0)) return null;
        static DateTimeOffset? Oldest(IEnumerable<FilingLine> lines) => lines.Min(line => (DateTimeOffset?)line.AcceptedAtUtc);
        return forms.Where(form => !form.ListEnded).Select(form => Oldest(form.Lines))
            .Append(Oldest(forms.Where(form => form.ListEnded).SelectMany(form => form.Lines))).Max();
    }

    // Builds one article per filing, received when its last line arrived; a filing where no company has a ticker, such as a loan trust's, is left out.
    private ReceivedArticle? ToArticle(IGrouping<string, FilingLine> filing)
    {
        var lines = filing.DistinctBy(line => (line.CompanyNumber, line.Role))
            .OrderBy(line => line.Role == "Subject" ? 0 : 1).ThenBy(line => line.CompanyNumber).ToArray();
        var symbols = lines.Select(line => tickers.GetValueOrDefault(line.CompanyNumber)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (symbols.Length == 0) return null;
        var first = lines[0];
        var companies = String.Join(", ", lines.Select(line => $"{line.Company} ({line.Role})"));
        return new(new NewsArticle("sec_edgar", filing.Key, $"{first.Form} - {companies}", first.AcceptedAtUtc, symbols,
            first.Details, Source: "SEC EDGAR", Url: first.Link), filing.Max(line => line.ReceivedAtUtc));
    }

    // Reads the SEC's list entries; one in an unknown shape becomes null and is counted, so it cannot stop the others.
    private static FilingLine?[] ParseLines(string xml, DateTimeOffset receivedAtUtc)
    {
        var feed = XDocument.Parse(xml).Root!;
        if (feed.Name != Atom + "feed") throw new InvalidDataException("The SEC answered with something other than its filing list.");
        return feed.Elements(Atom + "entry").Select(entry =>
        {
            var title = TitlePattern().Match(entry.Element(Atom + "title")!.Value.Trim());
            if (!title.Success) return null;
            return new FilingLine(
                entry.Element(Atom + "id")!.Value.Split('=')[^1], title.Groups["form"].Value, title.Groups["company"].Value,
                Int64.Parse(title.Groups["number"].Value), title.Groups["role"].Value,
                entry.Element(Atom + "link")?.Attribute("href")?.Value, PlainText(entry.Element(Atom + "summary")?.Value),
                DateTimeOffset.Parse(entry.Element(Atom + "updated")!.Value, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(),
                receivedAtUtc);
        }).ToArray();
    }

    // Loads which company number has which ticker once a day; an older list keeps working when a refresh fails.
    private async Task RefreshTickersAsync(CancellationToken cancellationToken)
    {
        if (tickersExpireAtUtc > clock.GetUtcNow()) return;
        try
        {
            tickers = ParseTickers(await GetTextAsync(CompanyListUrl, cancellationToken));
            tickersExpireAtUtc = clock.GetUtcNow() + CompanyListLifetime;
        }
        catch (Exception) when (tickers.Count > 0 && !cancellationToken.IsCancellationRequested) { }
    }

    // A company can have several share classes; the SEC lists its main one first.
    internal static IReadOnlyDictionary<long, string> ParseTickers(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new Dictionary<long, string>();
        foreach (var company in document.RootElement.EnumerateObject())
            result.TryAdd(company.Value.GetProperty("cik_str").GetInt64(), company.Value.GetProperty("ticker").GetString()!.ToUpperInvariant());
        return result.Count > 0 ? result : throw new InvalidDataException("The SEC's company list was empty.");
    }

    // Sends the contact the SEC requires with every request.
    private async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", readContact()?.Trim());
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    // Turns the SEC's formatted summary, which names the reported items, into one line of text.
    private static string? PlainText(string? html) =>
        html is null ? null : WhiteSpacePattern().Replace(WebUtility.HtmlDecode(TagPattern().Replace(html, " ")), " ").Trim();

    [GeneratedRegex(@"^(?<form>.+?) - (?<company>.+) \((?<number>\d+)\) \((?<role>[^()]+)\)$")]
    private static partial Regex TitlePattern();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpacePattern();
}
