using Microsoft.Extensions.Logging;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TradingFlow.Alpaca;

/// <summary>Reads the readable text of an article's own web page.</summary>
public sealed partial class ArticleTextFetcher
{
    private const int MaxTextCharacters = 6000;
    private const int PreviewCharacters = 700;
    // Shorter ones are captions, names and addresses.
    private const int ShortestParagraph = 60;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    private readonly HttpClient httpClient;
    private readonly ILogger<ArticleTextFetcher> logger;

    public ArticleTextFetcher(ILogger<ArticleTextFetcher> logger)
    {
        this.logger = logger;
        httpClient = new HttpClient
        {
            Timeout = RequestTimeout,
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 TradingFlow.News/1.0");
    }

    public async Task<string?> FetchTextAsync(string? url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            using var response = await httpClient.GetAsync(uri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null &&
                !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("text", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            return IsFinviz(uri) ? ExtractPressRelease(html) : ExtractReadableText(html);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(exception, "Article text fetch timed out for {Url}.", url);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Article text fetch failed for {Url}.", url);
            return null;
        }
    }

    /// <summary>The text a page shows under a headline: the provider's summary and the start of the linked article.</summary>
    public static string? Preview(string? summary, string? linkedText)
    {
        var parts = new[] { summary?.Trim(), linkedText?.Trim() is { Length: > PreviewCharacters } text ? $"{text[..PreviewCharacters]}..." : linkedText?.Trim() }
            .Where(part => !String.IsNullOrEmpty(part)).ToArray();
        return parts.Length == 0 ? null : String.Join(" - ", parts);
    }

    // Finviz shows press releases on pages of its own. Their description is Finviz's slogan and not the article.
    private static bool IsFinviz(Uri uri) => uri.Host.Equals("finviz.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".finviz.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>The paragraphs of a press release up to the company's description of itself and the legal remarks, or null when there are none.</summary>
    internal static string? ExtractPressRelease(string html)
    {
        var paragraphs = Paragraphs(html).TakeWhile(text => !ReleaseEndRegex().IsMatch(text)).Where(text => text.Length >= ShortestParagraph).ToArray();
        return paragraphs.Length == 0 ? null : Clamp(String.Join(" ", paragraphs));
    }

    private static string? ExtractReadableText(string html)
    {
        if (String.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var articleBody = ExtractJsonLdArticleBody(html);
        if (!String.IsNullOrWhiteSpace(articleBody))
        {
            return Clamp(articleBody);
        }

        var metaDescription = ExtractMetaDescription(html);
        if (!String.IsNullOrWhiteSpace(metaDescription))
        {
            return Clamp(metaDescription);
        }

        var paragraphText = ExtractParagraphText(html);
        if (!String.IsNullOrWhiteSpace(paragraphText))
        {
            return Clamp(paragraphText);
        }

        return WithoutHtml(html) is { } text ? Clamp(text) : null;
    }

    /// <summary>The whole text without its HTML, or null when nothing is left.</summary>
    internal static string? WithoutHtml(string? html) =>
        html is null || NormalizeText(HtmlTagRegex().Replace(ScriptAndStyleRegex().Replace(html, " "), " ")) is not { Length: > 0 } text ? null : text;

    private static string? ExtractJsonLdArticleBody(string html)
    {
        foreach (Match match in ArticleBodyRegex().Matches(html))
        {
            var raw = match.Groups["body"].Value;
            try
            {
                var decoded = JsonSerializer.Deserialize<string>($"\"{raw}\"");
                decoded = NormalizeText(decoded);
                if (!String.IsNullOrWhiteSpace(decoded) && decoded.Length >= 80)
                {
                    return decoded;
                }
            }
            catch (JsonException)
            {
                // Some publishers emit non-standard JSON-LD; fall back to meta/paragraph extraction.
            }
        }

        return null;
    }

    private static string? ExtractMetaDescription(string html)
    {
        foreach (Match match in MetaTagRegex().Matches(html))
        {
            var tag = match.Value;
            if (!tag.Contains("description", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = ContentAttributeRegex().Match(tag);
            if (!content.Success)
            {
                continue;
            }

            var text = NormalizeText(content.Groups["content"].Value);
            if (!String.IsNullOrWhiteSpace(text) && text.Length >= 40)
            {
                return text;
            }
        }

        return null;
    }

    private static string? ExtractParagraphText(string html)
    {
        var paragraphs = Paragraphs(html).Where(text => text.Length >= ShortestParagraph).Take(8).ToArray();
        return paragraphs.Length == 0 ? null : String.Join(" ", paragraphs);
    }

    // The text of each paragraph without its formatting; empty ones are left out.
    private static IEnumerable<string> Paragraphs(string html) =>
        ParagraphRegex().Matches(html).Select(match => NormalizeText(HtmlTagRegex().Replace(match.Groups["text"].Value, " "))).OfType<string>().Where(text => text.Length > 0);

    private static string? NormalizeText(string? value)
    {
        if (String.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return WhitespaceRegex().Replace(WebUtility.HtmlDecode(value), " ").Trim();
    }

    private static string Clamp(string text)
    {
        return text.Length <= MaxTextCharacters ? text : text[..MaxTextCharacters];
    }

    [GeneratedRegex("<script[\\s\\S]*?</script>|<style[\\s\\S]*?</style>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptAndStyleRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("\\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex("\"articleBody\"\\s*:\\s*\"(?<body>(?:\\\\.|[^\"\\\\])*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ArticleBodyRegex();

    [GeneratedRegex("<meta\\s+[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex("content\\s*=\\s*[\"'](?<content>[^\"']+)[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex ContentAttributeRegex();

    // Where a release ends: the company's standard text, the legal remarks, or Finviz's own advertisement.
    [GeneratedRegex("^(?:about (?!\\d|half |an? |one |two )(?:\\S+ ?){1,8}$|(?:cautionary |safe harbor|forward.looking)[^.]{0,120}$|this (?:press |news )?release (?:contains|includes|may contain) .{0,20}forward.looking|our premium service offers)", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseEndRegex();

    [GeneratedRegex("<p\\b[^>]*>(?<text>[\\s\\S]*?)</p>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphRegex();
}
