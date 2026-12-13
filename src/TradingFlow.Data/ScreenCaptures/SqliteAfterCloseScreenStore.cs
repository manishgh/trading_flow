using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Data.ScreenCaptures;

/// <summary>
/// Additive SQLite store for after-close Finviz + Alpaca strategy-specific screen snapshots inside tradingflow.db.
/// Creates only its own two tables (AfterCloseScreenRuns, StrategyScreenMembers) and never modifies existing operator tables.
/// </summary>
public sealed class SqliteAfterCloseScreenStore : IAfterCloseScreenStore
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
                    FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, BreadthJson, ProfilesMetaJson)
                VALUES (
                    @runId, @targetDate, @capturedAt, @status, @failureReason,
                    @archiveRef, @payloadSha, @totalRows, @breadthJson, @profilesMetaJson);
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
            var metas = snapshot.Profiles.Select(p => new ProfileMeta(p.ProfileId, p.Strategies, p.FinvizPreFilterCount, p.AlpacaVerifiedCount)).ToArray();
            cmd.Parameters.AddWithValue("@profilesMetaJson", JsonSerializer.Serialize(metas, JsonOptions));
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
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT RunId, TargetSessionDate, CapturedAtUtc, Status, FailureReason,
                   FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, BreadthJson, ProfilesMetaJson
            FROM AfterCloseScreenRuns
            WHERE TargetSessionDate = @targetDate
            ORDER BY CapturedAtUtc DESC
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
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT RunId, TargetSessionDate, CapturedAtUtc, Status, FailureReason,
                   FinvizArchiveRef, FinvizPayloadSha256, FinvizTotalRows, BreadthJson, ProfilesMetaJson
            FROM AfterCloseScreenRuns
            ORDER BY CapturedAtUtc DESC
            LIMIT 1;
            """;
        return await ReadRunAsync(conn, cmd, cancellationToken);
    }

    // Hydrates one run row plus its ordered StrategyScreenMembers rows.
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

        await using (var reader = await runCmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            runId = Guid.Parse(reader.GetString(0));
            targetDate = DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            capturedAt = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            status = reader.GetString(3);
            failureReason = reader.IsDBNull(4) ? null : reader.GetString(4);
            archiveRef = reader.IsDBNull(5) ? null : reader.GetString(5);
            payloadSha = reader.IsDBNull(6) ? null : reader.GetString(6);
            totalRows = reader.GetInt32(7);
            breadth = reader.IsDBNull(8) ? null : JsonSerializer.Deserialize<MarketBreadthObservation>(reader.GetString(8), JsonOptions);
            metas = JsonSerializer.Deserialize<ProfileMeta[]>(reader.GetString(9), JsonOptions) ?? [];
        }

        var membersByProfile = new Dictionary<string, List<RankedScreenCandidate>>(StringComparer.OrdinalIgnoreCase);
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
                list.Add(new RankedScreenCandidate(
                    reader.GetString(1),
                    reader.GetInt32(2),
                    Decimal.Parse(reader.GetString(3), CultureInfo.InvariantCulture)));
            }
        }

        var profiles = metas.Select(m => new ProfileScreenOutcome(
            m.ProfileId,
            m.Strategies,
            m.FinvizPreFilterCount,
            m.AlpacaVerifiedCount,
            membersByProfile.TryGetValue(m.ProfileId, out var list) ? list : Array.Empty<RankedScreenCandidate>())).ToArray();

        return new SealedAfterCloseScreen(
            runId, targetDate, capturedAt, status, failureReason,
            archiveRef, payloadSha, totalRows, breadth, profiles);
    }

    // Configures busy timeout and durable synchronous mode on standalone SQLite connections.
    private static async Task ConfigurePragmasAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
    }

    // Creates additive SQLite tables once per process without altering any existing operator tables.
    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (schemaInitialized) return;
        await schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (schemaInitialized) return;
            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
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
                    ProfilesMetaJson TEXT NOT NULL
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
            schemaInitialized = true;
        }
        finally
        {
            schemaLock.Release();
        }
    }

    private sealed record ProfileMeta(string ProfileId, IReadOnlyList<string> Strategies, int FinvizPreFilterCount, int AlpacaVerifiedCount);
}
