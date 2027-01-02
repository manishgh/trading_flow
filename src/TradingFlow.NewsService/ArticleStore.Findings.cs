using System.Text.Json;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>One good headline with the time from which it was known.</summary>
public sealed record StoredGoodNews(string Symbol, GoodNewsKind Kind, string Headline, string? Publisher, DateTimeOffset PublishedAtUtc, DateTimeOffset ReceivedAtUtc, string? Link);

public sealed partial class ArticleStore
{
    // Kept apart from the flags, because Market Predictor gets every flag and has agreed on the kinds of bad news only.
    private const string FindingSchema = """
        CREATE TABLE IF NOT EXISTS rule_findings (
            article_sequence INTEGER NOT NULL REFERENCES article_versions (sequence),
            rules TEXT NOT NULL,
            symbol TEXT NOT NULL,
            kind TEXT NOT NULL,
            sentence TEXT NOT NULL,
            found_at_utc TEXT NOT NULL,
            PRIMARY KEY (article_sequence, rules, symbol, kind)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_rule_findings_symbol ON rule_findings (rules, symbol);
        CREATE TRIGGER IF NOT EXISTS rule_findings_keep_values BEFORE UPDATE ON rule_findings
            BEGIN SELECT RAISE(ABORT, 'Findings are never changed.'); END;
        CREATE TRIGGER IF NOT EXISTS rule_findings_keep_rows BEFORE DELETE ON rule_findings
            BEGIN SELECT RAISE(ABORT, 'Findings are never deleted.'); END;
        """;

    /// <summary>Stores what rules found in some articles and, when given, how far they have read, together. A finding is stored once.</summary>
    public void SaveFindings(string rules, long? readUntil, IEnumerable<(long Article, RuleFinding Finding)> findings, DateTimeOffset foundAtUtc)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        foreach (var (article, finding) in findings)
        {
            using var command = Command(connection, transaction, """
                INSERT OR IGNORE INTO rule_findings (article_sequence, rules, symbol, kind, sentence, found_at_utc) VALUES ($article, $rules, $symbol, $kind, $sentence, $at)
                """, ("$article", article), ("$rules", rules), ("$symbol", finding.Symbol), ("$kind", finding.Kind), ("$sentence", finding.Sentence), ("$at", Text(foundAtUtc)));
            command.ExecuteNonQuery();
        }

        if (readUntil is { } until)
        {
            using var progress = Command(connection, transaction, "INSERT OR REPLACE INTO flag_progress (rules, article_sequence) VALUES ($rules, $until)", ("$rules", ProgressOf(rules)), ("$until", until));
            progress.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>The good news of some stocks published since a time, first published first. Only an article's latest headline counts; its times are those of its first version.</summary>
    public IReadOnlyList<StoredGoodNews> ReadGoodNews(IReadOnlyCollection<string> symbols, DateTimeOffset publishedSinceUtc)
    {
        using var connection = Connect();
        // The "+" makes SQLite start with the few findings of the asked stocks, as for the flags.
        using var command = Command(connection, null, $"""
            SELECT f.symbol, f.kind, a.headline, a.publisher, a.published_at_utc, MIN(first.received_at_utc), a.link
            FROM rule_findings f JOIN article_versions a ON a.sequence = f.article_sequence
            JOIN article_versions first ON first.provider = a.provider AND first.article_id = a.article_id
            WHERE f.rules = $rules AND f.symbol IN (SELECT value FROM json_each($symbols)) AND +a.published_at_utc >= $since AND {IsLatestVersion}
            GROUP BY f.article_sequence, f.symbol, f.kind ORDER BY a.published_at_utc
            """, ("$rules", GoodNewsRules.Version), ("$symbols", JsonSerializer.Serialize(symbols)), ("$since", Text(publishedSinceUtc)));
        return ReadAll(command, row => new StoredGoodNews(row.GetString(0), Enum.Parse<GoodNewsKind>(row.GetString(1)), row.GetString(2), Optional(row, 3), Time(row.GetString(4)), Time(row.GetString(5)), Optional(row, 6)));
    }

    /// <summary>One stored article version, or null.</summary>
    public UnscoredArticle? ReadArticle(long sequence)
    {
        using var connection = Connect();
        using var command = Command(connection, null, "SELECT sequence, provider, article_id, headline, published_at_utc, symbols, summary, body, publisher, link FROM article_versions WHERE sequence = $sequence", ("$sequence", sequence));
        return ReadAll(command, ReadUnscored).FirstOrDefault();
    }
}
