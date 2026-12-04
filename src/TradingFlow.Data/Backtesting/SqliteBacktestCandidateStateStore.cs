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
    public IReadOnlyList<CandidateTransitionRecord> Save(CandidateRecord candidate, IReadOnlyList<CandidateTransitionRecord> appended) =>
        SaveBatch([(candidate, appended)])[0];

    /// <summary>Commits an entire batch of candidate mutations inside a single SQLite transaction, preserving exact per-entry evidence encoding.</summary>
    public IReadOnlyList<IReadOnlyList<CandidateTransitionRecord>> SaveBatch(
        IReadOnlyList<(CandidateRecord Candidate, IReadOnlyList<CandidateTransitionRecord> Appended)> batch)
    {
        if (batch.Count == 0) return [];
        using var transaction = connection.BeginTransaction();
        using var candidateCommand = connection.CreateCommand();
        candidateCommand.Transaction = transaction;
        candidateCommand.CommandText = """
            INSERT INTO candidates(id,at,symbol,payload) VALUES($id,$at,$symbol,$payload)
            ON CONFLICT(id) DO UPDATE SET payload=excluded.payload;
            """;
        var idParam = candidateCommand.Parameters.Add("$id", SqliteType.Text);
        var atParam = candidateCommand.Parameters.Add("$at", SqliteType.Integer);
        var symbolParam = candidateCommand.Parameters.Add("$symbol", SqliteType.Text);
        var payloadParam = candidateCommand.Parameters.Add("$payload", SqliteType.Text);
        candidateCommand.Prepare();

        using var transitionCommand = connection.CreateCommand();
        transitionCommand.Transaction = transaction;
        transitionCommand.CommandText = "INSERT INTO transitions(candidate_id,sequence,payload) VALUES($id,$sequence,$payload)";
        var tIdParam = transitionCommand.Parameters.Add("$id", SqliteType.Text);
        var tSeqParam = transitionCommand.Parameters.Add("$sequence", SqliteType.Integer);
        var tPayloadParam = transitionCommand.Parameters.Add("$payload", SqliteType.Text);
        transitionCommand.Prepare();

        var results = new IReadOnlyList<CandidateTransitionRecord>[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            var (candidate, appended) = batch[i];
            if (appended.Any(item => item.EvidenceJson.Length > MaximumRecordCharacters))
                throw new InvalidDataException("Candidate audit record exceeds the supported size; evidence was not truncated.");
            var encoded = appended.Count == 0
                ? Array.Empty<CandidateTransitionRecord>()
                : appended.Select(item => Evidence.Encode(item, transaction)).ToArray();
            var candidateIdText = candidate.CandidateId.ToString("D");
            idParam.Value = candidateIdText;
            atParam.Value = candidate.DiscoveredAtUtc.UtcTicks;
            symbolParam.Value = candidate.Symbol;
            payloadParam.Value = SerializeBounded(candidate);
            candidateCommand.ExecuteNonQuery();

            for (var j = 0; j < encoded.Length; j++)
            {
                var item = encoded[j];
                tIdParam.Value = candidateIdText;
                tSeqParam.Value = item.Sequence;
                tPayloadParam.Value = SerializeBounded(item);
                transitionCommand.ExecuteNonQuery();
            }

            results[i] = encoded;
        }

        transaction.Commit();
        return results;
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
