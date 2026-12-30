namespace TradingFlow.Domain.News;

/// <summary>
/// The latest version of one article with its score, as the news service sends it to TradingFlow. Sequence is the service's running number
/// of the score, so a reader that was away continues after the last one it handled. Summary is what a page shows, without the full text.
/// </summary>
public sealed record ScoredArticle(
    long Sequence, string Provider, string ArticleId, int Version, string Headline, string? Summary, string? Publisher, string? Link,
    IReadOnlyList<string> Symbols, DateTimeOffset PublishedAtUtc, DateTimeOffset ReceivedAtUtc, decimal Score, string Scorer);

/// <summary>What one news source did last and the latest unbroken period its news was read for.</summary>
public sealed record NewsSourceState(
    string Source, string State, DateTimeOffset? LastReadUtc, string? Problem, int Received, DateTimeOffset? CoveredFromUtc, DateTimeOffset? CoveredUntilUtc);

/// <summary>The news service's own state, sent between the articles. ScoringProblem says why scores come from the simpler word list;
/// WaitingForScore is true while a stored article has not been sent yet, because an article is sent only with its score.</summary>
public sealed record NewsServiceStatus(DateTimeOffset CheckedAtUtc, IReadOnlyList<NewsSourceState> Sources, string? ScoringProblem, bool WaitingForScore);

/// <summary>One message on the open connection: new articles, the service's state, or both.</summary>
public sealed record NewsStreamMessage(IReadOnlyList<ScoredArticle> Articles, NewsServiceStatus? Status)
{
    /// <summary>The Windows named pipe of the news service; programs open \\.\pipe\ followed by this name.</summary>
    public const string Pipe = "tradingflow-news";
}
