using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Data.ScreenCaptures;

/// <summary>
/// Additive SQLite store for after-close Finviz + Alpaca strategy-specific screen snapshots inside tradingflow.db.
/// Creates only its own two tables (AfterCloseScreenRuns, StrategyScreenMembers) and never modifies existing operator tables.
/// </summary>
public sealed class SqliteAfterCloseScreenStore : IAfterCloseScreenStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string connectionString;
    private volatile bool schemaInitialized;
    private readonly SemaphoreSlim schemaLock = new(1, 1);

    public SqliteAfterCloseScreenStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        connectionString = $"Data Source={Path.GetFullPath(databasePath)}";
    }

    /// <summary>Persists one sealed after-close screen run and its verified per-profile members atomically.</summary>
    public async Task SaveAsync(SealedAfterCloseScreen snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.EvidenceHash is not null && snapshot.GetEvidenceRejection() is { } rejection)
            throw new InvalidDataException(rejection);
        await EnsureSchemaAsync(cancellationToken);

        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await ConfigurePragmasAsync(conn, cancellationToken);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO AfterCloseScreenRuns (
                    RunId, TargetSessionDate, CapturedAtUtc, Status, FailureReason,
                    FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, BreadthJson, ProfilesMetaJson,
                    SourceSessionDate, CompletedAtUtc, EvidenceJson, EvidenceHash)
                VALUES (
                    @runId, @targetDate, @capturedAt, @status, @failureReason,
                    @archiveRef, @payloadSha, @totalRows, @breadthJson, @profilesMetaJson,
                    @sourceDate, @completedAt, @evidenceJson, @evidenceHash);
                """;
            cmd.Parameters.AddWithValue("@runId", snapshot.RunId.ToString("D"));
            cmd.Parameters.AddWithValue("@targetDate", snapshot.TargetSessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@capturedAt", snapshot.CapturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@status", snapshot.Status);
            cmd.Parameters.AddWithValue("@failureReason", (object?)snapshot.FailureReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@archiveRef", (object?)snapshot.FinvizArchiveRef ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@payloadSha", (object?)snapshot.FinvizPayloadSha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@totalRows", snapshot.FinvizTotalRows);
            cmd.Parameters.AddWithValue("@breadthJson", snapshot.Breadth is null ? DBNull.Value : JsonSerializer.Serialize(snapshot.Breadth, JsonOptions));
            var metas = snapshot.Profiles.Select(p => new ProfileMeta(
                p.ProfileId,
                p.Strategies,
                p.FinvizPreFilterCount,
                p.AlpacaVerifiedCount,
                p.Status,
                p.FailureReason,
                p.ProfileHash,
                p.StrategyIdentities,
                p.MembershipHash,
                p.RetryableFailure,
                p.LeftOut)).ToArray();
            cmd.Parameters.AddWithValue("@profilesMetaJson", JsonSerializer.Serialize(metas, JsonOptions));
            cmd.Parameters.AddWithValue("@sourceDate", snapshot.SourceSessionDate is { } src
                ? src.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : DBNull.Value);
            cmd.Parameters.AddWithValue("@completedAt", snapshot.CompletedAtUtc is { } comp
                ? comp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                : DBNull.Value);
            cmd.Parameters.AddWithValue("@evidenceJson", snapshot.Evidence is null
                ? DBNull.Value
                : JsonSerializer.Serialize(snapshot.Evidence, JsonOptions));
            cmd.Parameters.AddWithValue("@evidenceHash", (object?)snapshot.EvidenceHash ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var memberCmd = conn.CreateCommand())
        {
            memberCmd.Transaction = tx;
            memberCmd.CommandText = """
                INSERT INTO StrategyScreenMembers (RunId, ProfileId, Ticker, Rank, Score)
                VALUES (@runId, @profileId, @ticker, @rank, @score);
                """;
            var pRun = memberCmd.Parameters.Add("@runId", SqliteType.Text);
            var pProf = memberCmd.Parameters.Add("@profileId", SqliteType.Text);
            var pTick = memberCmd.Parameters.Add("@ticker", SqliteType.Text);
            var pRank = memberCmd.Parameters.Add("@rank", SqliteType.Integer);
            var pScore = memberCmd.Parameters.Add("@score", SqliteType.Text);

            pRun.Value = snapshot.RunId.ToString("D");
            foreach (var profile in snapshot.Profiles)
            {
                pProf.Value = profile.ProfileId;
                foreach (var member in profile.VerifiedMembers)
                {
                    pTick.Value = member.Ticker.Trim().ToUpperInvariant();
                    pRank.Value = member.Rank;
                    pScore.Value = member.Score.ToString(CultureInfo.InvariantCulture);
                    await memberCmd.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        await tx.CommitAsync(cancellationToken);
    }

    /// <summary>Loads the latest sealed after-close snapshot targeting <paramref name="targetSessionDate"/>, or null if absent.</summary>
    public async Task<SealedAfterCloseScreen?> LoadForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await ConfigurePragmasAsync(conn, cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT RunId, TargetSessionDate, CapturedAtUtc, Status, FailureReason,
                   FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, BreadthJson, ProfilesMetaJson,
                   SourceSessionDate, CompletedAtUtc, EvidenceJson, EvidenceHash
            FROM AfterCloseScreenRuns
            WHERE TargetSessionDate = @targetDate
            ORDER BY (julianday(CapturedAtUtc) IS NULL), CapturedAtUtc DESC, rowid DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@targetDate", targetSessionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return await ReadRunAsync(conn, cmd, cancellationToken);
    }

    /// <summary>Loads the most recently captured after-close screen snapshot regardless of target session date.</summary>
    public async Task<SealedAfterCloseScreen?> LoadLatestAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await ConfigurePragmasAsync(conn, cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT RunId, TargetSessionDate, CapturedAtUtc, Status, FailureReason,
                   FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, BreadthJson, ProfilesMetaJson,
                   SourceSessionDate, CompletedAtUtc, EvidenceJson, EvidenceHash
            FROM AfterCloseScreenRuns
            ORDER BY (julianday(CapturedAtUtc) IS NULL), CapturedAtUtc DESC, rowid DESC
            LIMIT 1;
            """;
        return await ReadRunAsync(conn, cmd, cancellationToken);
    }

    // Hydrates a run for inspection even when its stored clocks or profile metadata cannot authorize use.
    private static async Task<SealedAfterCloseScreen?> ReadRunAsync(
        SqliteConnection conn,
        SqliteCommand runCmd,
        CancellationToken cancellationToken)
    {
        Guid runId;
        DateOnly targetDate;
        DateTimeOffset capturedAt;
        string status;
        string? failureReason;
        string? archiveRef;
        string? payloadSha;
        int totalRows;
        MarketBreadthObservation? breadth;
        ProfileMeta[] metas;
        DateOnly? sourceDate;
        DateTimeOffset? completedAt;
        AfterCloseScreenEvidence? evidence;
        string? evidenceHash;
        string? malformedMetadata = null;

        await using (var reader = await runCmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var rawRunId = reader.GetString(0);
            Guid.TryParse(rawRunId, out runId);
            targetDate = ParseStoredDate(reader.GetString(1)) ?? default;
            capturedAt = ParseStoredTimestamp(reader.GetString(2)) ?? default;
            status = reader.GetString(3);
            failureReason = reader.IsDBNull(4) ? null : reader.GetString(4);
            archiveRef = reader.IsDBNull(5) ? null : reader.GetString(5);
            payloadSha = reader.IsDBNull(6) ? null : reader.GetString(6);
            totalRows = reader.GetInt32(7);
            sourceDate = reader.IsDBNull(10) ? null : ParseStoredDate(reader.GetString(10));
            completedAt = reader.IsDBNull(11) ? null : ParseStoredTimestamp(reader.GetString(11));
            if (runId == Guid.Empty || targetDate == default || capturedAt == default ||
                sourceDate is null && !reader.IsDBNull(10) || completedAt is null && !reader.IsDBNull(11))
                malformedMetadata = $"Stored screen '{rawRunId}' has a malformed run ID, session date or timestamp. Run a fresh capture in the eligible window.";
            evidenceHash = reader.IsDBNull(13) ? null : reader.GetString(13);

            try
            {
                breadth = reader.IsDBNull(8) ? null : JsonSerializer.Deserialize<MarketBreadthObservation>(reader.GetString(8), JsonOptions);
                metas = JsonSerializer.Deserialize<ProfileMeta[]>(reader.GetString(9), JsonOptions) ?? [];
                evidence = reader.IsDBNull(12) ? null : JsonSerializer.Deserialize<AfterCloseScreenEvidence>(reader.GetString(12), JsonOptions);
                if (metas.Any(meta => meta is null || String.IsNullOrWhiteSpace(meta.ProfileId) || meta.Strategies is null))
                    throw new InvalidDataException("A profile header omitted its profile ID or strategy bindings.");
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidDataException)
            {
                breadth = null;
                evidence = null;
                metas = [];
                malformedMetadata ??= "Stored screen metadata is malformed. " + exception.Message;
            }
        }

        var membersByProfile = new Dictionary<string, List<RankedScreenCandidate>>(StringComparer.Ordinal);
        await using (var memCmd = conn.CreateCommand())
        {
            memCmd.CommandText = """
                SELECT ProfileId, Ticker, Rank, Score
                FROM StrategyScreenMembers
                WHERE RunId = @runId
                ORDER BY ProfileId, Rank;
                """;
            memCmd.Parameters.AddWithValue("@runId", runId.ToString("D"));
            await using var reader = await memCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var pid = reader.GetString(0);
                if (!membersByProfile.TryGetValue(pid, out var list))
                {
                    list = [];
                    membersByProfile[pid] = list;
                }
                if (!Decimal.TryParse(reader.GetString(3), NumberStyles.Number, CultureInfo.InvariantCulture, out var score))
                {
                    malformedMetadata ??= $"Stored profile '{pid}' has an invalid member score.";
                    continue;
                }
                list.Add(new RankedScreenCandidate(reader.GetString(1), reader.GetInt32(2), score));
            }
        }

        var profiles = metas.Select(m => new ProfileScreenOutcome(
            m.ProfileId,
            m.Strategies,
            m.FinvizPreFilterCount,
            m.AlpacaVerifiedCount,
            membersByProfile.TryGetValue(m.ProfileId, out var list) ? list : Array.Empty<RankedScreenCandidate>(),
            String.IsNullOrWhiteSpace(m.Status) ? "unverified" : m.Status,
            m.FailureReason,
            m.ProfileHash,
            m.StrategyIdentities,
            m.MembershipHash,
            m.RetryableFailure,
            m.LeftOut)).ToArray();

        var snapshot = new SealedAfterCloseScreen(
            runId, targetDate, capturedAt, status, failureReason,
            archiveRef, payloadSha, totalRows, breadth, profiles,
            sourceDate, completedAt, evidence, evidenceHash);
        var profileIds = profiles.Select(profile => profile.ProfileId).ToHashSet(StringComparer.Ordinal);
        var rejection = malformedMetadata ?? (membersByProfile.Keys.Any(profile => !profileIds.Contains(profile))
            ? "The stored screen contains member rows that do not belong to a profile in its evidence."
            : snapshot.GetEvidenceRejection());
        return snapshot with { RejectedEvidenceReason = rejection };
    }

    // Leaves malformed New York session dates unavailable to callers without losing the row being inspected.
    private static DateOnly? ParseStoredDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;

    // Leaves malformed capture timestamps unavailable while keeping older valid offset timestamps readable.
    private static DateTimeOffset? ParseStoredTimestamp(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value) ? value : null;

    // Configures busy timeout and durable synchronous mode on standalone SQLite connections.
    private static async Task ConfigurePragmasAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
    }

    // Creates additive SQLite tables and upgrades missing nullable columns once per process without touching other tables.
    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (schemaInitialized) return;
        await schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (schemaInitialized) return;
            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync(cancellationToken);
            await ConfigurePragmasAsync(conn, cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS AfterCloseScreenRuns (
                        RunId TEXT PRIMARY KEY,
                        TargetSessionDate TEXT NOT NULL,
                        CapturedAtUtc TEXT NOT NULL,
                        Status TEXT NOT NULL,
                        FailureReason TEXT NULL,
                        FinvizArchiveRef TEXT NULL,
                        FinvizPayloadSha256 TEXT NULL,
                        FinvizTotalRows INTEGER NOT NULL,
                        BreadthJson TEXT NULL,
                        ProfilesMetaJson TEXT NOT NULL,
                        SourceSessionDate TEXT NULL,
                        CompletedAtUtc TEXT NULL,
                        EvidenceJson TEXT NULL,
                        EvidenceHash TEXT NULL
                    );
                    CREATE INDEX IF NOT EXISTS IX_AfterCloseScreenRuns_TargetDate
                        ON AfterCloseScreenRuns (TargetSessionDate, CapturedAtUtc DESC);
                    CREATE TABLE IF NOT EXISTS StrategyScreenMembers (
                        RunId TEXT NOT NULL,
                        ProfileId TEXT NOT NULL,
                        Ticker TEXT NOT NULL,
                        Rank INTEGER NOT NULL,
                        Score TEXT NOT NULL,
                        PRIMARY KEY (RunId, ProfileId, Ticker)
                    );
                    """;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await EnsureAdditiveColumnsAsync(conn, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            schemaInitialized = true;
        }
        finally
        {
            schemaLock.Release();
        }
    }

    // Safely appends new nullable audit columns to existing AfterCloseScreenRuns tables inside the schema transaction,
    // handling concurrent multi-process duplicate-column races idempotently without dropping or rewriting rows.
    private static async Task EnsureAdditiveColumnsAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = conn.CreateCommand())
        {
            info.Transaction = tx;
            info.CommandText = "PRAGMA table_info(AfterCloseScreenRuns);";
            await using var reader = await info.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existing.Add(reader.GetString(1));
            }
        }

        await TryAddColumnAsync(conn, tx, existing, "SourceSessionDate", "TEXT NULL", cancellationToken);
        await TryAddColumnAsync(conn, tx, existing, "CompletedAtUtc", "TEXT NULL", cancellationToken);
        await TryAddColumnAsync(conn, tx, existing, "EvidenceJson", "TEXT NULL", cancellationToken);
        await TryAddColumnAsync(conn, tx, existing, "EvidenceHash", "TEXT NULL", cancellationToken);
    }

    // Executes one additive ALTER TABLE ADD COLUMN if missing, ignoring idempotent duplicate-column races.
    private static async Task TryAddColumnAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> existing,
        string columnName,
        string columnType,
        CancellationToken cancellationToken)
    {
        if (existing.Contains(columnName)) return;
        try
        {
            await using var alter = conn.CreateCommand();
            alter.Transaction = tx;
            alter.CommandText = $"ALTER TABLE AfterCloseScreenRuns ADD COLUMN {columnName} {columnType};";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            // Another process completed the identical additive migration concurrently.
        }
    }

    /// <summary>Releases the schema initialization gate owned by this repository instance.</summary>
    public void Dispose() => schemaLock.Dispose();

    private sealed record ProfileMeta(
        string ProfileId,
        IReadOnlyList<string> Strategies,
        int FinvizPreFilterCount,
        int AlpacaVerifiedCount,
        string? Status = null,
        string? FailureReason = null,
        string? ProfileHash = null,
        IReadOnlyList<StrategyArtifactIdentity>? StrategyIdentities = null,
        string? MembershipHash = null,
        bool RetryableFailure = false,
        string? LeftOut = null);
}
