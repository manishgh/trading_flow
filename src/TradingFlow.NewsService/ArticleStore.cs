using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Market;

namespace TradingFlow.NewsService;

/// <summary>
/// An unbroken period in which a source's news was read, and why the period before it is missing. SkippedArticles is the
/// largest number of unusable articles in one read; reads overlap, so adding them up would count the same ones again.
/// </summary>
public sealed record CoveredPeriod(string Source, DateTimeOffset FromUtc, DateTimeOffset UntilUtc, int SkippedArticles, string? GapReason);

/// <summary>Stored totals for one provider.</summary>
public sealed record ProviderTotals(string Provider, long ArticleVersions, DateTimeOffset NewestPublishedUtc, DateTimeOffset NewestReceivedUtc);

/// <summary>
/// The service's own database. Article versions are only ever added: a changed article becomes a new version and the
/// earlier text keeps its earlier received time. Coverage rows grow while reading continues without a hole, so a hole
/// between two rows is a period whose news may be missing. All times are UTC. Every call opens the file anew, so the
/// store works again by itself after its drive was away; the database itself keeps simultaneous saves apart.
/// </summary>
public sealed partial class ArticleStore(string databasePath)
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        CREATE TABLE IF NOT EXISTS sequence_counter (id INTEGER PRIMARY KEY CHECK (id = 1), value INTEGER NOT NULL);
        INSERT OR IGNORE INTO sequence_counter (id, value) VALUES (1, 0);
        CREATE TABLE IF NOT EXISTS article_versions (
            sequence INTEGER PRIMARY KEY,
            provider TEXT NOT NULL,
            article_id TEXT NOT NULL,
            version INTEGER NOT NULL,
            publisher TEXT NULL,
            headline TEXT NOT NULL,
            summary TEXT NULL,
            body TEXT NULL,
            link TEXT NULL,
            symbols TEXT NOT NULL,
            published_at_utc TEXT NOT NULL,
            provider_updated_at_utc TEXT NULL,
            received_at_utc TEXT NOT NULL,
            arrival TEXT NOT NULL CHECK (arrival IN ('live', 'refill')),
            text_sha256 TEXT NOT NULL,
            UNIQUE (provider, article_id, version));
        CREATE INDEX IF NOT EXISTS ix_article_versions_published ON article_versions (provider, published_at_utc, received_at_utc);
        CREATE TRIGGER IF NOT EXISTS article_versions_keep_text BEFORE UPDATE ON article_versions
            BEGIN SELECT RAISE(ABORT, 'Article versions are never changed.'); END;
        CREATE TRIGGER IF NOT EXISTS article_versions_keep_rows BEFORE DELETE ON article_versions
            BEGIN SELECT RAISE(ABORT, 'Article versions are never deleted.'); END;
        CREATE TABLE IF NOT EXISTS coverage (
            id INTEGER PRIMARY KEY,
            source TEXT NOT NULL,
            from_utc TEXT NOT NULL,
            until_utc TEXT NOT NULL,
            skipped_articles INTEGER NOT NULL,
            gap_reason TEXT NULL);
        """;

    private long newestSequence;

    /// <summary>The last number given to a stored article or score. It is kept in memory, so waiting readers need not open the file.</summary>
    public long NewestSequence => Interlocked.Read(ref newestSequence);

    /// <summary>Creates the database file and its tables when needed. The folder's drive must already be present.</summary>
    public void Create()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = Connect(SqliteOpenMode.ReadWriteCreate);
        using var command = Command(connection, null, Schema + ScoreSchema + ListSchema + FlagSchema + CheckSchema + FindingSchema);
        command.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        AddEarlierHoles(transaction, DateTimeOffset.UtcNow);
        var newest = ReadCounter(transaction);
        transaction.Commit();
        RememberNewest(newest);
    }

    /// <summary>The end of the source's latest unbroken period, or null before its first complete read.</summary>
    public DateTimeOffset? CoveredUntil(string source)
    {
        using var connection = Connect();
        return LatestPeriod(connection, null, source)?.UntilUtc;
    }

    /// <summary>
    /// Stores one read and its covered period together, so a crash can never record coverage without the articles.
    /// Returns how many article versions were new.
    /// </summary>
    public int Save(string source, SourceRead read, bool isRefill, string gapReason)
    {
        using var connection = Connect();
        using var transaction = connection.BeginTransaction();
        var added = read.Articles.Count(received => AddWhenNew(transaction, received, isRefill ? "refill" : "live", read.ListsStocksInParts));
        if (read is { CoveredFromUtc: { } from, CoveredUntilUtc: { } until })
            ExtendCoverage(transaction, new(source, from, until, read.SkippedArticles, gapReason));
        var newest = ReadCounter(transaction);
        transaction.Commit();
        RememberNewest(newest);
        return added;
    }

    // The last number given out. It is read before the commit, so stored news can never stay unnoticed because a later read failed.
    private static long ReadCounter(SqliteTransaction transaction)
    {
        using var command = Command(transaction.Connection!, transaction, "SELECT value FROM sequence_counter WHERE id = 1");
        return (long)command.ExecuteScalar()!;
    }

    // Tells waiting readers about a commit; two writers at once can only move the number forward.
    private void RememberNewest(long value)
    {
        for (var known = NewestSequence; value > known; known = NewestSequence)
            if (Interlocked.CompareExchange(ref newestSequence, value, known) == known) return;
    }

    /// <summary>
    /// Every covered period that reached past <paramref name="sinceUtc"/> and the last one before it, so a hole that began
    /// earlier is still visible. Oldest first within each source.
    /// </summary>
    public IReadOnlyList<CoveredPeriod> ListCoverage(DateTimeOffset sinceUtc)
    {
        using var connection = Connect();
        using var command = Command(connection, null, """
            SELECT source, from_utc, until_utc, skipped_articles, gap_reason FROM coverage
            WHERE until_utc >= $since OR id IN (SELECT MAX(id) FROM coverage WHERE until_utc < $since GROUP BY source)
            ORDER BY source, id
            """, ("$since", Text(sinceUtc)));
        return ReadAll(command, ReadPeriod);
    }

    /// <summary>Counts stored versions and the newest times for each provider.</summary>
    public IReadOnlyList<ProviderTotals> ListTotals()
    {
        using var connection = Connect();
        using var command = Command(connection, null,
            "SELECT provider, COUNT(*), MAX(published_at_utc), MAX(received_at_utc) FROM article_versions GROUP BY provider ORDER BY provider");
        return ReadAll(command, row => new ProviderTotals(row.GetString(0), row.GetInt64(1), Time(row.GetString(2)), Time(row.GetString(3))));
    }

    // Adds a version when the text or the stocks changed; stocks named earlier stay when the source lists them in parts. An older copy of an article must
    // not look like a correction of the stored one, so with keepStored a known article is left alone.
    private static bool AddWhenNew(SqliteTransaction transaction, ReceivedArticle received, string arrival, bool keepEarlierStocks, bool keepStored = false)
    {
        var article = received.Article;
        var (version, storedHash, storedSymbols) = LatestVersion(transaction, article);
        if (keepStored && version > 0) return false;
        var symbols = keepEarlierStocks ? storedSymbols.Union(article.Symbols, StringComparer.Ordinal).ToArray() : article.Symbols;
        var hash = TextHash(article);
        if (version > 0 && storedHash == hash && storedSymbols.ToHashSet(StringComparer.Ordinal).SetEquals(symbols)) return false;

        using var command = Command(transaction.Connection!, transaction, """
            INSERT INTO article_versions (sequence, provider, article_id, version, publisher, headline, summary, body, link,
                symbols, published_at_utc, provider_updated_at_utc, received_at_utc, arrival, text_sha256)
            VALUES ($sequence, $provider, $id, $version, $publisher, $headline, $summary, $body, $link,
                $symbols, $published, $updated, $received, $arrival, $hash)
            """,
            ("$sequence", NextSequence(transaction)), ("$provider", article.Provider), ("$id", article.Id), ("$version", version + 1),
            ("$publisher", article.Source), ("$headline", article.Headline), ("$summary", article.Summary), ("$body", article.Content),
            ("$link", article.Url), ("$symbols", JsonSerializer.Serialize(symbols)), ("$published", Text(article.CreatedAt)),
            ("$updated", article.UpdatedAt is { } updated ? Text(updated) : null), ("$received", Text(received.ReceivedAtUtc)),
            ("$arrival", arrival), ("$hash", hash));
        command.ExecuteNonQuery();
        return true;
    }

    // Reads the newest stored version of an article; version 0 means it was never stored.
    private static (long Version, string? Hash, string[] Symbols) LatestVersion(SqliteTransaction transaction, NewsArticle article)
    {
        using var command = Command(transaction.Connection!, transaction,
            "SELECT version, text_sha256, symbols FROM article_versions WHERE provider = $provider AND article_id = $id ORDER BY version DESC LIMIT 1",
            ("$provider", article.Provider), ("$id", article.Id));
        using var row = command.ExecuteReader();
        return row.Read()
            ? (row.GetInt64(0), row.GetString(1), JsonSerializer.Deserialize<string[]>(row.GetString(2)) ?? [])
            : (0, null, []);
    }

    // One counter for every kind of stored record, so a reader can continue after a single number.
    private static long NextSequence(SqliteTransaction transaction)
    {
        using var command = Command(transaction.Connection!, transaction, "UPDATE sequence_counter SET value = value + 1 WHERE id = 1 RETURNING value");
        return (long)command.ExecuteScalar()!;
    }

    // Extends the unbroken period when the read reached back to it; otherwise starts a new one after a recorded hole.
    // The end always follows the latest read, so an end recorded by a clock running ahead is corrected, not kept.
    private static void ExtendCoverage(SqliteTransaction transaction, CoveredPeriod read)
    {
        var latest = LatestPeriod(transaction.Connection!, transaction, read.Source);
        if (latest is not null && read.FromUtc <= latest.UntilUtc)
        {
            using var extend = Command(transaction.Connection!, transaction, """
                UPDATE coverage SET until_utc = $until, skipped_articles = MAX(skipped_articles, $skipped)
                WHERE id = (SELECT MAX(id) FROM coverage WHERE source = $source)
                """, ("$until", Text(read.UntilUtc)), ("$skipped", read.SkippedArticles), ("$source", read.Source));
            extend.ExecuteNonQuery();
            return;
        }

        using var start = Command(transaction.Connection!, transaction,
            "INSERT INTO coverage (source, from_utc, until_utc, skipped_articles, gap_reason) VALUES ($source, $from, $until, $skipped, $reason)",
            ("$source", read.Source), ("$from", Text(read.FromUtc)), ("$until", Text(read.UntilUtc)),
            ("$skipped", read.SkippedArticles), ("$reason", latest is null ? null : read.GapReason));
        start.ExecuteNonQuery();
        if (latest is not null) AddCoverageChange(transaction, new(read.Source, latest.UntilUtc, read.FromUtc, read.GapReason ?? "Unknown"), "gap", read.UntilUtc);
    }

    // The source's newest covered period, inside the given transaction when there is one.
    private static CoveredPeriod? LatestPeriod(SqliteConnection opened, SqliteTransaction? transaction, string source)
    {
        using var command = Command(opened, transaction,
            "SELECT source, from_utc, until_utc, skipped_articles, gap_reason FROM coverage WHERE source = $source ORDER BY id DESC LIMIT 1",
            ("$source", source));
        return ReadAll(command, ReadPeriod).FirstOrDefault();
    }

    // Maps one coverage row.
    private static CoveredPeriod ReadPeriod(SqliteDataReader row) => new(
        row.GetString(0), Time(row.GetString(1)), Time(row.GetString(2)), row.GetInt32(3), row.IsDBNull(4) ? null : row.GetString(4));

    // Fingerprints everything a reader sees except the stocks, which are compared separately.
    private static string TextHash(NewsArticle article) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new[] { article.Headline, article.Summary, article.Content, article.Source, article.Url, Text(article.CreatedAt),
            article.UpdatedAt is { } updated ? Text(updated) : null })));

    // Opens the existing file; only Create may make a new one. Every commit reaches the disk before it returns.
    private SqliteConnection Connect(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var command = Command(connection, null, "PRAGMA synchronous = FULL");
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Builds a command with its values bound as parameters; null becomes a database null.
    private static SqliteCommand Command(SqliteConnection opened, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = opened.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    // Reads every row with the given mapping.
    private static List<T> ReadAll<T>(SqliteCommand command, Func<SqliteDataReader, T> map)
    {
        var rows = new List<T>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    // Fixed-width UTC text, so text order is time order and Python can read it.
    private static string Text(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture);

    // Reads back a time written by Text.
    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
}
