using System.Text.Json;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>An article version the bad-news rules have not read yet.</summary>
public sealed record UncheckedArticle(long Sequence, NewsArticle Article);

/// <summary>One recognised headline with the times that decide when it counts as known.</summary>
public sealed record StoredFlag(
    string Symbol, BadNewsKind Kind, string Headline, string? Publisher, DateTimeOffset PublishedAtUtc, DateTimeOffset ReceivedAtUtc,
    DateTimeOffset FlaggedAtUtc, bool ArrivedLive, long Article);

public sealed partial class ArticleStore
{
    // A flag names the version of the rules that made it, so changed rules add their own flags and earlier ones stay known.
    private const string FlagSchema = """
        CREATE TABLE IF NOT EXISTS flags (
            sequence INTEGER PRIMARY KEY,
            article_sequence INTEGER NOT NULL REFERENCES article_versions (sequence),
            symbol TEXT NOT NULL,
            kind TEXT NOT NULL,
            rules TEXT NOT NULL,
            matched_text TEXT NOT NULL,
            flagged_at_utc TEXT NOT NULL,
            UNIQUE (article_sequence, symbol, kind, rules));
        CREATE INDEX IF NOT EXISTS ix_flags_symbol ON flags (symbol, rules);
        CREATE TABLE IF NOT EXISTS flag_progress (rules TEXT PRIMARY KEY, article_sequence INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TRIGGER IF NOT EXISTS flags_keep_values BEFORE UPDATE ON flags
            BEGIN SELECT RAISE(ABORT, 'Flags are never changed.'); END;
        CREATE TRIGGER IF NOT EXISTS flags_keep_rows BEFORE DELETE ON flags
            BEGIN SELECT RAISE(ABORT, 'Flags are never deleted.'); END;
        """;

    /// <summary>The next stored article versions these rules have not read, oldest first.</summary>
    public IReadOnlyList<UncheckedArticle> ListUnchecked(string rules, int limit)
    {
        using var connection = Connect();
        using var command = Command(connection, null, $"""
            SELECT {UncheckedColumns} FROM article_versions a
            WHERE a.sequence > COALESCE((SELECT article_sequence FROM flag_progress WHERE rules = $rules), 0) ORDER BY a.sequence LIMIT $limit
            """, ("$rules", ProgressOf(rules)), ("$limit", limit));
        return ReadAll(command, ReadUnchecked);
    }

    /// <summary>How many flags each version of the rules made of each kind.</summary>
    public IReadOnlyList<(BadNewsKind Kind, string Rules, long Count)> CountFlags()
    {
        using var connection = Connect();
        using var command = Command(connection, null, "SELECT kind, rules, COUNT(*) FROM flags GROUP BY kind, rules ORDER BY kind, rules");
        return ReadAll(command, row => (Enum.Parse<BadNewsKind>(row.GetString(0)), row.GetString(1), row.GetInt64(2)));
    }

    private const string UncheckedColumns = "a.sequence, a.provider, a.article_id, a.headline, a.published_at_utc, a.symbols, a.summary";

    // Maps the columns the rules need.
    private static UncheckedArticle ReadUnchecked(Microsoft.Data.Sqlite.SqliteDataReader row) => new(row.GetInt64(0),
        new(row.GetString(1), row.GetString(2), row.GetString(3), Time(row.GetString(4)), Symbols(row.GetString(5)), Optional(row, 6)));

    /// <summary>
    /// The flags of some stocks, or of all when none are named, published since a time, first known first. Only an article's latest text counts, so a corrected headline takes its flag
    /// back. The times are those of the first version that gave the same flag, because a provider often repeats an unchanged headline as a new version.
    /// </summary>
    public IReadOnlyList<StoredFlag> ReadFlags(string rules, IReadOnlyCollection<string>? symbols, DateTimeOffset publishedSinceUtc)
    {
        using var connection = Connect();
        // With MIN in the list, SQLite takes the times from that same first version. The "+" keeps it from searching all articles since that time again for
        // every flag, which took minutes with 118,000 articles: it must start with the few flags of the asked stocks.
        using var command = Command(connection, null, $"""
            SELECT f.symbol, f.kind, a.headline, a.publisher, a.published_at_utc, first.received_at_utc, known.flagged_at_utc, first.arrival, a.sequence, MIN(first.version)
            FROM flags f JOIN article_versions a ON a.sequence = f.article_sequence
            JOIN article_versions first ON first.provider = a.provider AND first.article_id = a.article_id
            JOIN flags known ON known.article_sequence = first.sequence AND known.symbol = f.symbol AND known.kind = f.kind AND known.rules = f.rules
            WHERE f.rules = $rules {(symbols is null ? "" : "AND f.symbol IN (SELECT value FROM json_each($symbols))")} AND +a.published_at_utc >= $since AND {IsLatestVersion}
            GROUP BY f.sequence ORDER BY first.received_at_utc, f.sequence
            """, ("$rules", rules), ("$symbols", JsonSerializer.Serialize(symbols)), ("$since", Text(publishedSinceUtc)));
        return ReadAll(command, row => new StoredFlag(row.GetString(0), Enum.Parse<BadNewsKind>(row.GetString(1)), row.GetString(2), Optional(row, 3),
            Time(row.GetString(4)), Time(row.GetString(5)), Time(row.GetString(6)), row.GetString(7) == "live", row.GetInt64(8)));
    }
}
