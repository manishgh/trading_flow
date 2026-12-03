using Microsoft.Data.Sqlite;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Persistence;

namespace TradingFlow.Data.Backtesting;

/// <summary>Run-local indexed state; bounded SQLite page caching replaces retained candidate dictionaries.</summary>
public sealed class SqliteBacktestCandidateStateStore : IDisposable
{
    public const int MaximumRecordCharacters = 4 * 1024 * 1024;
    private readonly SqliteConnection connection;
    public CandidateEvidenceIndex Evidence { get; }

    public SqliteBacktestCandidateStateStore(string path, bool readOnly = false, bool initialize = true,
        int cacheKiB = 2048)
    {
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        try
        {
            connection.Open();
            connection.CreateCollation("SYMBOL_ORDER", StringComparer.OrdinalIgnoreCase.Compare);
            connection.CreateCollation("GUID_ORDER", (left, right) => Guid.Parse(left!).CompareTo(Guid.Parse(right!)));
            Execute($"PRAGMA cache_size=-{(readOnly ? 64 : Math.Clamp(cacheKiB, 16, 2048))}; PRAGMA temp_store=FILE;");
            if (!readOnly && initialize)
            {
                Execute("""
                    PRAGMA journal_mode=DELETE;
                    PRAGMA synchronous=FULL;
                    CREATE TABLE candidates(id TEXT PRIMARY KEY, at INTEGER NOT NULL, symbol TEXT NOT NULL, payload TEXT NOT NULL);
                    CREATE INDEX candidates_time ON candidates(at, symbol COLLATE SYMBOL_ORDER, id COLLATE GUID_ORDER);
                    CREATE TABLE transitions(candidate_id TEXT NOT NULL, sequence INTEGER NOT NULL, payload TEXT NOT NULL,
                        PRIMARY KEY(candidate_id, sequence));
                    """);
            }
            Evidence = new CandidateEvidenceIndex(connection, create: !readOnly && initialize);
        }
        catch { connection.Dispose(); throw; }
    }

    public CandidateRecord? Get(Guid id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM candidates WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<CandidateRecord>(json) ?? throw new InvalidDataException("Null candidate in audit index.")
            : null;
    }

    public IReadOnlyList<CandidateTransitionRecord> GetTransitions(Guid id)
        => ReadTransitions(id).ToArray();

    /// <summary>Preserves the repository's exact inline evidence contract while reading its deduplicated disk representation.</summary>
    public IEnumerable<CandidateTransitionRecord> ReadTransitions(Guid id) => ReadEncodedTransitions(id).Select(Evidence.Hydrate);

    /// <summary>Streams stored references for publication; ordinary strategy consumers use the hydrated reader.</summary>
    public IEnumerable<CandidateTransitionRecord> ReadEncodedTransitions(Guid id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM transitions WHERE candidate_id=$id ORDER BY sequence";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return JsonSerializer.Deserialize<CandidateTransitionRecord>(reader.GetString(0))
            ?? throw new InvalidDataException("Null candidate transition in audit index.");
    }

    /// <summary>Commits fragments, transitions and candidate version together, returning references for the durable journal.</summary>
    public IReadOnlyList<CandidateTransitionRecord> Save(CandidateRecord candidate, IReadOnlyList<CandidateTransitionRecord> appended)
    {
        using var transaction = connection.BeginTransaction();
        if (appended.Any(item => item.EvidenceJson.Length > MaximumRecordCharacters))
            throw new InvalidDataException("Candidate audit record exceeds the supported size; evidence was not truncated.");
        var encoded = appended.Select(item => Evidence.Encode(item, transaction)).ToArray();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO candidates(id,at,symbol,payload) VALUES($id,$at,$symbol,$payload)
            ON CONFLICT(id) DO UPDATE SET payload=excluded.payload;
            """;
        command.Parameters.AddWithValue("$id", candidate.CandidateId.ToString("D"));
        command.Parameters.AddWithValue("$at", candidate.DiscoveredAtUtc.UtcTicks);
        command.Parameters.AddWithValue("$symbol", candidate.Symbol);
        command.Parameters.AddWithValue("$payload", SerializeBounded(candidate));
        command.ExecuteNonQuery();
        foreach (var item in encoded)
        {
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO transitions(candidate_id,sequence,payload) VALUES($id,$sequence,$payload)";
            command.Parameters.AddWithValue("$id", candidate.CandidateId.ToString("D"));
            command.Parameters.AddWithValue("$sequence", item.Sequence);
            command.Parameters.AddWithValue("$payload", SerializeBounded(item));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return encoded;
    }

    /// <summary>Reads one candidate at a time using the chronology index, without sorting history in memory.</summary>
    public IEnumerable<CandidateRecord> ReadCandidates(CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM candidates ORDER BY at,symbol COLLATE SYMBOL_ORDER,id COLLATE GUID_ORDER";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = JsonSerializer.Deserialize<CandidateRecord>(reader.GetString(0))
                ?? throw new InvalidDataException("Null candidate in audit index.");
            yield return candidate;
        }
    }

    private void Execute(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string SerializeBounded<T>(T value)
    {
        var json = JsonSerializer.Serialize(value);
        if (json.Length > MaximumRecordCharacters)
            throw new InvalidDataException("Candidate audit record exceeds the supported size; evidence was not truncated.");
        return json;
    }

    public void Dispose() => connection.Dispose();
}
