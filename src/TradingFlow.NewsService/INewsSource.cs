using TradingFlow.Domain.Market;

namespace TradingFlow.NewsService;

/// <summary>One provider article and the moment its response reached this computer.</summary>
public sealed record ReceivedArticle(NewsArticle Article, DateTimeOffset ReceivedAtUtc);

/// <summary>
/// What one read delivered. The covered period is the time span the provider's answer reached in full; without
/// one the articles are still kept but no claim about missing news is made. ListsStocksInParts means one read can name
/// only some of an article's stocks, so stocks named earlier stay; otherwise the provider's latest list replaces them.
/// </summary>
public sealed record SourceRead(
    IReadOnlyList<ReceivedArticle> Articles,
    DateTimeOffset? CoveredFromUtc,
    DateTimeOffset? CoveredUntilUtc,
    int SkippedArticles = 0,
    string? Problem = null,
    bool ListsStocksInParts = false);

/// <summary>One place news comes from. A source only reads; storing and gap keeping belong to the collector.</summary>
public interface INewsSource
{
    string Name { get; }

    TimeSpan Interval { get; }

    /// <summary>The setting this source cannot work without, or null when it is ready.</summary>
    string? MissingSetting { get; }

    /// <summary>Reads everything new since <paramref name="coveredUntilUtc"/>, or the first-start period when null.</summary>
    Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken);
}

/// <summary>Rules every source shares.</summary>
public static class NewsSourceRules
{
    /// <summary>How far back a source without any stored coverage starts; the site shows the same 72 hours.</summary>
    public static readonly TimeSpan FirstStartPeriod = TimeSpan.FromHours(72);

    /// <summary>Repeated on every read, because providers list some articles late. Duplicates are dropped when stored.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The start of the next read for a source that can be asked for a period. A stored end in the future comes from a
    /// computer clock that was wrong and has been set back, so it never counts for more than the present moment.
    /// </summary>
    public static DateTimeOffset ReadFrom(DateTimeOffset? coveredUntilUtc, DateTimeOffset nowUtc) =>
        coveredUntilUtc is { } covered ? (covered < nowUtc ? covered : nowUtc) - Overlap : nowUtc - FirstStartPeriod;

    /// <summary>Describes a failure without the provider's own message, which can contain a link with a key in it.</summary>
    public static string DescribeFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"The provider answered HTTP {(int)status}.",
        HttpRequestException => "The provider could not be reached.",
        OperationCanceledException => "The request timed out.",
        IOException or Microsoft.Data.Sqlite.SqliteException => "The news file could not be read or written.",
        _ => "The provider's answer could not be read."
    };
}
