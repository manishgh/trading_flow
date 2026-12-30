using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TradingFlow.NewsService;

/// <summary>Which stored records a reader wants. Without stocks or providers it wants all of them; the period is the time of publication, its end not included.</summary>
public sealed record HistoryFilter(DateTimeOffset FromUtc, DateTimeOffset? UntilUtc, IReadOnlyList<string>? Stocks, IReadOnlyList<string>? Providers);

/// <summary>
/// Some stored records in the order of their numbers, the number up to which the store was read for them, whether it holds more, and how complete the asked sources
/// were at that moment.
/// </summary>
public sealed record HistoryPage(IReadOnlyList<HistoryRecord> Records, long ReadUntil, bool HasMore, IReadOnlyList<HistoryCoverage> Coverage);

/// <summary>A source and the longest time that may lie between two of its reads.</summary>
public sealed record NamedPause(string Name, TimeSpan LongestPause);

public sealed partial class ArticleStore
{
    // An article belongs to the asked period and stocks when any of its versions does, or when a version was flagged for an asked stock. So a later
    // correction, a withdrawn stock and a finding about another company than the provider's all reach the reader.
    // The plus signs make SQLite look the article up by its id; by its time it would read every newer article of the provider.
    private const string IsAsked = """
        ($providers IS NULL OR a.provider IN (SELECT value FROM json_each($providers)))
        AND EXISTS (SELECT 1 FROM article_versions v WHERE v.provider = a.provider AND v.article_id = a.article_id AND +v.published_at_utc >= $from AND ($until IS NULL OR +v.published_at_utc < $until))
        AND ($stocks IS NULL OR EXISTS (SELECT 1 FROM article_versions v WHERE v.provider = a.provider AND v.article_id = a.article_id
            AND (EXISTS (SELECT 1 FROM json_each(v.symbols) named WHERE named.value IN (SELECT value FROM json_each($stocks)))
                OR EXISTS (SELECT 1 FROM flags f WHERE f.article_sequence = v.sequence AND f.symbol IN (SELECT value FROM json_each($stocks))))))
        """;

    // The first four columns of every record that belongs to an article version.
    private const string ArticleName = "a.provider, a.article_id, a.version";

    /// <summary>The name of this store. A store made anew has another one, so a bookmark of the old store is recognised.</summary>
    public string ReadName()
    {
        using var connection = Connect();
        using var command = Command(connection, null, "SELECT name FROM store_name WHERE id = 1");
        return (string)command.ExecuteScalar()!;
    }

    /// <summary>
    /// The next records after a number and, when one is given, up to another. All kinds are read at one moment and come in the order of their numbers, so a
    /// reader that continues after the last number has everything before it. As long as the store holds a higher number there is more, so that a source is never
    /// called complete by a last page that lacks what made it complete.
    /// </summary>
    public HistoryPage ReadHistory(HistoryFilter filter, long after, long? upTo, int limit, IReadOnlyList<NamedPause> sources, DateTimeOffset nowUtc)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction(deferred: true);
        var newest = ReadCounter(transaction);
        var last = Math.Min(upTo ?? Int64.MaxValue, newest);
        var coverage = sources.Select(source => ReadHistoryCoverage(transaction, source, filter, nowUtc)).ToArray();
        (string, object?)[] values = [("$after", after), ("$last", last), ("$limit", limit + 1), ("$from", Text(filter.FromUtc)), ("$until", filter.UntilUtc is { } until ? Text(until) : null),
            ("$stocks", filter.Stocks is null ? null : JsonSerializer.Serialize(filter.Stocks)), ("$providers", filter.Providers is null ? null : JsonSerializer.Serialize(filter.Providers))];
        var next = ReadArticles(transaction, values).Concat(ReadScores(transaction, values)).Concat(ReadChecks(transaction, values)).Concat(ReadCoverageChanges(transaction, values))
            .OrderBy(record => record.Sequence).Take(limit + 1).ToArray();
        return next.Length > limit ? new(next[..limit], next[limit - 1].Sequence, true, coverage) : new(next, last, last < newest, coverage);
    }

    /// <summary>When the record with this number was stored, or null when there is none. A bookmark carries it, so that a restored store is recognised.</summary>
    public DateTimeOffset? RecordedAt(long sequence)
    {
        using var connection = Connect();
        using var command = Command(connection, null, """
            SELECT received_at_utc FROM article_versions WHERE sequence = $sequence UNION ALL SELECT scored_at_utc FROM scores WHERE sequence = $sequence
            UNION ALL SELECT checked_at_utc FROM checks WHERE sequence = $sequence UNION ALL SELECT recorded_at_utc FROM coverage_changes WHERE sequence = $sequence
            """, ("$sequence", sequence));
        return command.ExecuteScalar() is string at ? Time(at) : null;
    }

    // What is known about one source for a period: every hole in it, and how far the source was read. A period without an end goes on until now, less the time
    // that lies between two reads of a source that works.
    private static HistoryCoverage ReadHistoryCoverage(SqliteTransaction transaction, NamedPause asked, HistoryFilter filter, DateTimeOffset nowUtc)
    {
        var (source, fromUtc) = (asked.Name, filter.FromUtc);
        var covered = ReadCoverage(transaction, source);
        if (covered.Count == 0) return new(source, false, null, 0, [new(fromUtc, filter.UntilUtc, "The service never read this source.")]);
        var checkedUntil = covered.Max(period => period.UntilUtc);
        var end = filter.UntilUtc ?? (nowUtc - checkedUntil > asked.LongestPause ? nowUtc : checkedUntil);
        List<HistoryHole> holes = [.. FindHoles(covered, source, fromUtc).Where(hole => hole.FromUtc < end).Select(hole => new HistoryHole(hole.FromUtc, hole.UntilUtc < end ? hole.UntilUtc : end, hole.Reason))];
        // A period that begins after the last read is not covered at all, however short ago that read was.
        if (checkedUntil < end || checkedUntil < fromUtc) holes.Add(new(checkedUntil > fromUtc ? checkedUntil : fromUtc, end > fromUtc ? end : null, "Not read yet."));
        return new(source, holes.Count == 0, checkedUntil, covered.Where(period => period.UntilUtc > fromUtc).Max(period => (int?)period.SkippedArticles) ?? 0, holes);
    }

    // The next article versions.
    private static List<HistoryRecord> ReadArticles(SqliteTransaction transaction, (string, object?)[] values)
    {
        using var command = Command(transaction.Connection!, transaction, $"""
            SELECT a.sequence, {ArticleName}, a.text_sha256, a.headline, a.summary, a.publisher, a.link, a.published_at_utc, a.provider_updated_at_utc, a.received_at_utc, a.arrival, a.symbols
            FROM article_versions a WHERE a.sequence > $after AND a.sequence <= $last AND {IsAsked} ORDER BY a.sequence LIMIT $limit
            """, values);
        return ReadAll(command, row => Named(row, "article") with
        {
            TextSha256 = row.GetString(4), Headline = row.GetString(5), Summary = Optional(row, 6), Publisher = Optional(row, 7), Link = Optional(row, 8), PublishedAtUtc = Time(row.GetString(9)),
            ProviderUpdatedAtUtc = Optional(row, 10) is { } updated ? Time(updated) : null, ReceivedAtUtc = Time(row.GetString(11)), Arrival = row.GetString(12),
            Stocks = Symbols(row.GetString(13)).Select(NewsPipe.ToAlpacaName).Distinct(StringComparer.Ordinal).ToArray()
        });
    }

    // The next scores.
    private static List<HistoryRecord> ReadScores(SqliteTransaction transaction, (string, object?)[] values)
    {
        using var command = Command(transaction.Connection!, transaction, $"""
            SELECT s.sequence, {ArticleName}, a.sequence, s.score, s.scorer, s.scored_at_utc FROM scores s JOIN article_versions a ON a.sequence = s.article_sequence
            WHERE s.sequence > $after AND s.sequence <= $last AND {IsAsked} ORDER BY s.sequence LIMIT $limit
            """, values);
        return ReadAll(command, row => Named(row, "score") with { ArticleSequence = row.GetInt64(4), Score = row.GetDouble(5), Scorer = row.GetString(6), ScoredAtUtc = Time(row.GetString(7)) });
    }

    // The next checks, each with everything the same rules had found in that version until then. The first time counts over all rule versions. The headline comes
    // along, because a later version of the rules can name a company whose reader never got the article.
    private static List<HistoryRecord> ReadChecks(SqliteTransaction transaction, (string, object?)[] values)
    {
        using var command = Command(transaction.Connection!, transaction, $"""
            SELECT c.sequence, {ArticleName}, a.sequence, c.rules, c.state, c.checked_at_utc, a.published_at_utc, a.received_at_utc, a.arrival,
                (SELECT json_group_array(json_object('symbol', f.symbol, 'category', f.kind, 'matched_text', f.matched_text, 'flagged_at_utc', f.flagged_at_utc,
                    'first_flagged_at_utc', (SELECT MIN(e.flagged_at_utc) FROM flags e WHERE e.article_sequence = f.article_sequence AND e.symbol = f.symbol AND e.kind = f.kind)))
                 FROM flags f WHERE f.article_sequence = a.sequence AND f.rules = c.rules AND f.sequence < c.sequence),
                a.text_sha256, a.headline
            FROM checks c JOIN article_versions a ON a.sequence = c.article_sequence WHERE c.sequence > $after AND c.sequence <= $last AND {IsAsked} ORDER BY c.sequence LIMIT $limit
            """, values);
        return ReadAll(command, row => Named(row, "check") with
        {
            ArticleSequence = row.GetInt64(4), Rules = row.GetString(5), State = row.GetString(6), CheckedAtUtc = Time(row.GetString(7)), PublishedAtUtc = Time(row.GetString(8)),
            ReceivedAtUtc = Time(row.GetString(9)), Arrival = row.GetString(10), TextSha256 = row.GetString(12), Headline = row.GetString(13),
            Flags = JsonSerializer.Deserialize<HistoryFlag[]>(row.GetString(11), NewsHistory.Json)!.Select(flag => flag with { Serious = TradingFlow.Domain.News.BadNewsWeight.IsSerious(flag.Category) }).ToArray()
        });
    }

    // The next changes of what was read. They are given for every asked provider, whatever the period, because a hole can reach into it.
    private static List<HistoryRecord> ReadCoverageChanges(SqliteTransaction transaction, (string, object?)[] values)
    {
        using var command = Command(transaction.Connection!, transaction, """
            SELECT sequence, source, from_utc, until_utc, state, reason, recorded_at_utc FROM coverage_changes WHERE sequence > $after AND sequence <= $last
                AND ($providers IS NULL OR source IN (SELECT value FROM json_each($providers))) ORDER BY sequence LIMIT $limit
            """, values);
        return ReadAll(command, row => new HistoryRecord(row.GetInt64(0), "coverage", row.GetString(1))
        {
            FromUtc = Time(row.GetString(2)), UntilUtc = Time(row.GetString(3)), State = row.GetString(4), Reason = row.GetString(5), RecordedAtUtc = Time(row.GetString(6))
        });
    }

    // The part that every record of an article version shares.
    private static HistoryRecord Named(SqliteDataReader row, string kind) => new(row.GetInt64(0), kind, row.GetString(1)) { ArticleId = row.GetString(2), Version = row.GetInt32(3) };
}
