using Microsoft.Data.Sqlite;

namespace TradingFlow.NewsService;

/// <summary>What the rules said about one article version. Without findings the rules took too long, so nothing is known about it.</summary>
public sealed record CheckedArticle(long Sequence, IReadOnlyList<BadNewsFinding>? Findings);

/// <summary>A period of one source that is proven to be missing, or that was read later.</summary>
public sealed record CoverageHole(string Source, DateTimeOffset FromUtc, DateTimeOffset UntilUtc, string Reason);

public sealed partial class ArticleStore
{
    /// <summary>The state of a check whose rules came to an end.</summary>
    public const string Finished = "finished";

    /// <summary>The state of a check whose rules took too long.</summary>
    public const string NotFinished = "not finished";

    // Every check gets a row, so that "no bad news" and "not checked" are different. A hole in a source's news and its later filling are rows too, because a
    // reader that asks for new numbers would not see them in the coverage table, whose rows grow in place.
    private const string CheckSchema = """
        CREATE TABLE IF NOT EXISTS checks (
            sequence INTEGER PRIMARY KEY,
            article_sequence INTEGER NOT NULL REFERENCES article_versions (sequence),
            rules TEXT NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('finished', 'not finished')),
            checked_at_utc TEXT NOT NULL,
            UNIQUE (article_sequence, rules, state));
        CREATE TRIGGER IF NOT EXISTS checks_keep_values BEFORE UPDATE ON checks
            BEGIN SELECT RAISE(ABORT, 'Checks are never changed.'); END;
        CREATE TRIGGER IF NOT EXISTS checks_keep_rows BEFORE DELETE ON checks
            BEGIN SELECT RAISE(ABORT, 'Checks are never deleted.'); END;
        CREATE TABLE IF NOT EXISTS coverage_changes (
            sequence INTEGER PRIMARY KEY,
            source TEXT NOT NULL,
            from_utc TEXT NOT NULL,
            until_utc TEXT NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('gap', 'read later')),
            reason TEXT NOT NULL,
            recorded_at_utc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS store_name (id INTEGER PRIMARY KEY CHECK (id = 1), name TEXT NOT NULL);
        INSERT OR IGNORE INTO store_name (id, name) VALUES (1, lower(hex(randomblob(16))));
        """;

    /// <summary>
    /// Stores what the rules found, a check for each article they were made for, and how far they have read, together, so a crash can neither lose nor repeat one.
    /// Without <paramref name="readUntil"/> earlier articles were checked again and the place stays.
    /// </summary>
    public void SaveChecks(string rules, long? readUntil, IReadOnlyList<CheckedArticle> articles, DateTimeOffset checkedAtUtc)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        foreach (var article in articles)
        {
            foreach (var finding in article.Findings ?? [])
            {
                using var flag = Command(connection, transaction, """
                    INSERT OR IGNORE INTO flags (sequence, article_sequence, symbol, kind, rules, matched_text, flagged_at_utc) VALUES ($sequence, $article, $symbol, $kind, $rules, $text, $at)
                    """, ("$sequence", NextSequence(transaction)), ("$article", article.Sequence), ("$symbol", finding.Symbol), ("$kind", finding.Kind.ToString()), ("$rules", rules),
                    ("$text", finding.MatchedText), ("$at", Text(checkedAtUtc)));
                flag.ExecuteNonQuery();
            }

            using var check = Command(connection, transaction, """
                INSERT OR IGNORE INTO checks (sequence, article_sequence, rules, state, checked_at_utc) VALUES ($sequence, $article, $rules, $state, $at)
                """, ("$sequence", NextSequence(transaction)), ("$article", article.Sequence), ("$rules", rules), ("$state", article.Findings is null ? NotFinished : Finished), ("$at", Text(checkedAtUtc)));
            check.ExecuteNonQuery();
        }

        if (readUntil is { } until)
        {
            using var progress = Command(connection, transaction, "INSERT OR REPLACE INTO flag_progress (rules, article_sequence) VALUES ($rules, $until)", ("$rules", ProgressOf(rules)), ("$until", until));
            progress.ExecuteNonQuery();
        }

        var newest = ReadCounter(transaction);
        transaction.Commit();
        RememberNewest(newest);
    }

    /// <summary>The latest article versions for which these rules took too long and have not come to an end since.</summary>
    public IReadOnlyList<UncheckedArticle> ListUnfinished(string rules, int limit)
    {
        using var connection = Connect();
        using var command = Command(connection, null, $"""
            SELECT {UncheckedColumns} FROM article_versions a JOIN checks c ON c.article_sequence = a.sequence AND c.rules = $rules AND c.state = '{NotFinished}'
            WHERE NOT EXISTS (SELECT 1 FROM checks done WHERE done.article_sequence = a.sequence AND done.rules = $rules AND done.state = '{Finished}') ORDER BY a.sequence DESC LIMIT $limit
            """, ("$rules", rules), ("$limit", limit));
        return ReadAll(command, ReadUnchecked);
    }

    /// <summary>
    /// The holes in a source's news from a moment until its latest read, without those that were read later. The time before its first read is one too.
    /// </summary>
    public IReadOnlyList<CoverageHole> FindHoles(string source, DateTimeOffset fromUtc)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction(deferred: true);
        return FindHoles(ReadCoverage(transaction, source), source, fromUtc);
    }

    /// <summary>Stores news of a hole that was read later, with the part of the hole it fills. An article that is already stored stays as it is when <paramref name="keepStored"/> is set.</summary>
    public int SaveReadLater(CoverageHole filled, IReadOnlyList<ReceivedArticle> articles, bool keepStored, DateTimeOffset nowUtc)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var added = articles.Count(received => AddWhenNew(transaction, received, "refill", keepEarlierStocks: false, keepStored));
        AddCoverageChange(transaction, filled, ReadLater, nowUtc);
        var newest = ReadCounter(transaction);
        transaction.Commit();
        RememberNewest(newest);
        return added;
    }

    private const string ReadLater = "read later";

    // Checks began later than the flags, so their place is counted apart. The first run reads all stored news once more; the flags it finds again keep their first time.
    private static string ProgressOf(string rules) => $"{rules} checks";

    // Notes the holes that were there before holes were noted.
    private static void AddEarlierHoles(SqliteTransaction transaction, DateTimeOffset nowUtc)
    {
        using var any = Command(transaction.Connection!, transaction, "SELECT EXISTS (SELECT 1 FROM coverage_changes)");
        if ((long)any.ExecuteScalar()! == 1) return;
        using var command = Command(transaction.Connection!, transaction, "SELECT source, from_utc, until_utc, skipped_articles, gap_reason FROM coverage ORDER BY source, id");
        foreach (var gap in ServiceHealth.FindGaps(ReadAll(command, ReadPeriod))) AddCoverageChange(transaction, new(gap.Source, gap.FromUtc, gap.UntilUtc, gap.Reason), "gap", nowUtc);
    }

    // Adds one change with its own number.
    private static void AddCoverageChange(SqliteTransaction transaction, CoverageHole hole, string state, DateTimeOffset nowUtc)
    {
        using var command = Command(transaction.Connection!, transaction, """
            INSERT INTO coverage_changes (sequence, source, from_utc, until_utc, state, reason, recorded_at_utc) VALUES ($sequence, $source, $from, $until, $state, $reason, $at)
            """, ("$sequence", NextSequence(transaction)), ("$source", hole.Source), ("$from", Text(hole.FromUtc)), ("$until", Text(hole.UntilUtc)), ("$state", state),
            ("$reason", hole.Reason), ("$at", Text(nowUtc)));
        command.ExecuteNonQuery();
    }

    // Every covered period of a source, those read later included, by their start. How many articles were unusable in a period read later is only in its reason.
    private static IReadOnlyList<CoveredPeriod> ReadCoverage(SqliteTransaction transaction, string source)
    {
        using var command = Command(transaction.Connection!, transaction, $"""
            SELECT source, from_utc, until_utc, skipped_articles, gap_reason FROM coverage WHERE source = $source
            UNION ALL SELECT source, from_utc, until_utc, 0, NULL FROM coverage_changes WHERE source = $source AND state = '{ReadLater}' ORDER BY 2, 3
            """, ("$source", source));
        return ReadAll(command, ReadPeriod);
    }

    // Walks through the periods in their order and names what lies between them.
    private static List<CoverageHole> FindHoles(IReadOnlyList<CoveredPeriod> covered, string source, DateTimeOffset fromUtc)
    {
        List<CoverageHole> holes = [];
        var reached = fromUtc;
        foreach (var period in covered)
        {
            if (period.FromUtc > reached) holes.Add(new(source, reached, period.FromUtc, period.GapReason ?? "Before the service first read this source."));
            if (period.UntilUtc > reached) reached = period.UntilUtc;
        }

        return holes;
    }
}
