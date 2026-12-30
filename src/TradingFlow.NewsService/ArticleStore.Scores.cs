using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>An article version that has no FinBERT score yet; its summary is the shown text when a simpler score already exists.</summary>
public sealed record UnscoredArticle(long Sequence, NewsArticle Article);

public sealed partial class ArticleStore
{
    // A score belongs to one article version. A better scorer adds a row, so an earlier score stays known with its time.
    private const string ScoreSchema = """
        CREATE TABLE IF NOT EXISTS scores (
            sequence INTEGER PRIMARY KEY,
            article_sequence INTEGER NOT NULL REFERENCES article_versions (sequence),
            score REAL NOT NULL,
            scorer TEXT NOT NULL,
            shown_text TEXT NULL,
            scored_at_utc TEXT NOT NULL,
            UNIQUE (article_sequence, scorer));
        CREATE INDEX IF NOT EXISTS ix_article_versions_time ON article_versions (published_at_utc);
        CREATE TRIGGER IF NOT EXISTS scores_keep_values BEFORE UPDATE ON scores
            BEGIN SELECT RAISE(ABORT, 'Scores are never changed.'); END;
        CREATE TRIGGER IF NOT EXISTS scores_keep_rows BEFORE DELETE ON scores
            BEGIN SELECT RAISE(ABORT, 'Scores are never deleted.'); END;
        """;

    private const string IsLatestVersion = """
        NOT EXISTS (SELECT 1 FROM article_versions later WHERE later.provider = a.provider AND later.article_id = a.article_id AND later.version > a.version)
        """;

    /// <summary>
    /// Latest article versions published since a time that have no score, or, when <paramref name="scorer"/> is given, only a score by that
    /// scorer. Stocks on a list come first, then the newest.
    /// </summary>
    public IReadOnlyList<UnscoredArticle> ListUnscored(DateTimeOffset publishedSinceUtc, string? scorer, int limit)
    {
        using var connection = Connect();
        using var command = Command(connection, null, $"""
            SELECT a.sequence, a.provider, a.article_id, a.headline, a.published_at_utc, a.symbols, COALESCE(s.shown_text, a.summary), a.body, a.publisher, a.link
            FROM article_versions a LEFT JOIN scores s ON s.article_sequence = a.sequence
            WHERE a.published_at_utc >= $since AND {IsLatestVersion} AND ((s.sequence IS NULL AND $scorer IS NULL) OR (s.scorer = $scorer
                AND NOT EXISTS (SELECT 1 FROM scores better WHERE better.article_sequence = a.sequence AND better.scorer <> $scorer)))
            ORDER BY EXISTS (SELECT 1 FROM json_each(a.symbols) named JOIN list_stocks l ON l.symbol = named.value) DESC, a.sequence DESC LIMIT $limit
            """, ("$since", Text(publishedSinceUtc)), ("$scorer", scorer), ("$limit", limit));
        return ReadAll(command, ReadUnscored);
    }

    // Maps the columns of an article with its text.
    private static UnscoredArticle ReadUnscored(SqliteDataReader row) => new(row.GetInt64(0), new(row.GetString(1), row.GetString(2), row.GetString(3), Time(row.GetString(4)),
        Symbols(row.GetString(5)), Optional(row, 6), Optional(row, 7), Optional(row, 8), Optional(row, 9)));


    /// <summary>Adds one score; the same scorer is stored only once for an article version.</summary>
    public void SaveScore(long articleSequence, decimal score, string scorer, string? shownText, DateTimeOffset scoredAtUtc)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            INSERT OR IGNORE INTO scores (sequence, article_sequence, score, scorer, shown_text, scored_at_utc)
            VALUES ($sequence, $article, $score, $scorer, $text, $at)
            """, ("$sequence", NextSequence(transaction)), ("$article", articleSequence), ("$score", (double)score), ("$scorer", scorer),
            ("$text", shownText), ("$at", Text(scoredAtUtc)));
        command.ExecuteNonQuery();
        var newest = ReadCounter(transaction);
        transaction.Commit();
        RememberNewest(newest);
    }

    /// <summary>
    /// The number a new reader starts after to get everything published since a time. The same for a reader whose number this store never
    /// gave out, because then the store was made anew.
    /// </summary>
    public long StartAfter(long? lastHandled, DateTimeOffset publishedSinceUtc)
    {
        using var connection = Connect();
        using var command = Command(connection, null, """
            SELECT value, (SELECT COALESCE(MIN(sequence), 0) FROM article_versions WHERE published_at_utc >= $since) FROM sequence_counter WHERE id = 1
            """, ("$since", Text(publishedSinceUtc)));
        var (newest, first) = ReadAll(command, row => (row.GetInt64(0), row.GetInt64(1))).Single();
        return lastHandled is { } last && last <= newest ? last : first;
    }

    /// <summary>
    /// The next scored articles after a number, oldest score first, published since a time. Only the latest version with its latest score is
    /// given, so a reader never sees an old text after a new one.
    /// </summary>
    public IReadOnlyList<ScoredArticle> ReadScored(long after, DateTimeOffset publishedSinceUtc, int limit)
    {
        using var connection = Connect();
        using var command = Command(connection, null, $"""
            SELECT s.sequence, a.provider, a.article_id, a.version, a.headline, COALESCE(s.shown_text, a.summary), a.publisher, a.link, a.symbols,
                a.published_at_utc, a.received_at_utc, s.score, s.scorer
            FROM scores s JOIN article_versions a ON a.sequence = s.article_sequence
            WHERE s.sequence > $after AND a.published_at_utc >= $since AND {IsLatestVersion}
                AND NOT EXISTS (SELECT 1 FROM scores newer WHERE newer.article_sequence = a.sequence AND newer.sequence > s.sequence)
            ORDER BY s.sequence LIMIT $limit
            """, ("$after", after), ("$since", Text(publishedSinceUtc)), ("$limit", limit));
        return ReadAll(command, row => new ScoredArticle(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetInt32(3), row.GetString(4), Optional(row, 5),
            Optional(row, 6), Optional(row, 7), Symbols(row.GetString(8)), Time(row.GetString(9)), Time(row.GetString(10)), (decimal)row.GetDouble(11), row.GetString(12)));
    }

    // Reads the stored stock names.
    private static string[] Symbols(string json) => JsonSerializer.Deserialize<string[]>(json) ?? [];

    // Reads a text column that can be empty.
    private static string? Optional(Microsoft.Data.Sqlite.SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);
}
