using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using TradingFlow.Domain.Market;

namespace TradingFlow.NewsService;

/// <summary>One official public news feed.</summary>
public sealed record PublicFeed(string Name, string Publisher, string Url, TimeSpan Interval);

/// <summary>Reads one official RSS feed: the Federal Reserve, the US government's documents or the United Nations.</summary>
public sealed partial class PublicFeedSource(HttpClient httpClient, PublicFeed feed, TimeProvider clock) : INewsSource
{
    /// <summary>Every public feed the service reads.</summary>
    public static readonly PublicFeed[] Feeds =
    [
        new("federal_reserve", "Federal Reserve", "https://www.federalreserve.gov/feeds/press_monetary.xml", TimeSpan.FromMinutes(5)),
        new("un_news", "UN News", "https://news.un.org/feed/subscribe/en/news/all/rss.xml", TimeSpan.FromMinutes(5)),
        new("us_government", "US Government Publishing Office", "https://www.govinfo.gov/rss/dcpd.xml", TimeSpan.FromHours(1))
    ];

    public string Name => feed.Name;

    public TimeSpan Interval => feed.Interval;

    public string? MissingSetting => null;

    /// <summary>Reads the current feed. It covers the time from its oldest item until now.</summary>
    public async Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken)
    {
        var xml = await httpClient.GetStringAsync(feed.Url, cancellationToken);
        var receivedAt = clock.GetUtcNow();
        var (articles, skipped) = Parse(xml, receivedAt);
        return articles.Count == 0
            ? new([], null, null, skipped, "The feed contained no usable items.")
            : new(articles, articles.Min(received => received.Article.CreatedAt), receivedAt, skipped);
    }

    // Keeps items with a headline, a link and a full publication time; a date alone cannot say when news became public.
    internal (IReadOnlyList<ReceivedArticle> Articles, int Skipped) Parse(string xml, DateTimeOffset receivedAtUtc)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var items = XDocument.Load(reader).Descendants("item").Select(item => ParseItem(item, receivedAtUtc)).ToArray();
        var articles = items.OfType<ReceivedArticle>().DistinctBy(received => received.Article.Id).ToArray();
        return (articles, items.Count(item => item is null));
    }

    // Reads one feed item, or null when it lacks what a stored article needs.
    private ReceivedArticle? ParseItem(XElement item, DateTimeOffset receivedAtUtc)
    {
        var headline = PlainText(item.Element("title")?.Value);
        var link = item.Element("link")?.Value.Trim();
        var published = item.Element("pubDate")?.Value;
        if (String.IsNullOrEmpty(headline) || published?.Contains(':') != true ||
            !Uri.TryCreate(link, UriKind.Absolute, out var address) || address.Scheme is not ("https" or "http") ||
            !DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var publishedAt) || publishedAt > receivedAtUtc)
            return null;
        var id = item.Element("guid")?.Value.Trim();
        return new(new NewsArticle(feed.Name, String.IsNullOrEmpty(id) ? address.AbsoluteUri : id, headline, publishedAt.ToUniversalTime(), [],
            PlainText(item.Element("description")?.Value), Source: feed.Publisher, Url: address.AbsoluteUri), receivedAtUtc);
    }

    // Removes markup from feed text.
    private static string? PlainText(string? html) =>
        html is null ? null : WhiteSpacePattern().Replace(WebUtility.HtmlDecode(TagPattern().Replace(html, " ")), " ").Trim();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpacePattern();
}
