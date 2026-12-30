using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Signals;

namespace TradingFlow.Data.Signals;

/// <summary>The part of the record about held stocks. It uses the same file, the same guards and the same way of writing values.</summary>
public sealed partial class SqliteStrategySignalStore : IHeldTurnStore
{
    private const string HeldSchema = """
        CREATE TABLE IF NOT EXISTS HeldTurns (
            Id TEXT PRIMARY KEY, Symbol TEXT NOT NULL, IsLong INTEGER NOT NULL, Rule TEXT NOT NULL, Anchor TEXT NOT NULL, Level TEXT NOT NULL, SeenAtUtc TEXT NOT NULL, Text TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS HeldTurnEnds (Id TEXT PRIMARY KEY REFERENCES HeldTurns (Id), EndedAtUtc TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS HeldAlertMessages (Id TEXT PRIMARY KEY, SentAtUtc TEXT NOT NULL);
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<HeldTurn>> ReadOpenTurnsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await QueryAsync(connection, "SELECT * FROM HeldTurns turn WHERE NOT EXISTS (SELECT 1 FROM HeldTurnEnds ended WHERE ended.Id = turn.Id) AND SeenAtUtc >= @p0;", row => new HeldTurn(
            row.GetString(0), row.GetString(1), row.GetBoolean(2), row.GetString(3), row.GetString(4), Number(row.GetString(5)), Time(row.GetString(6)), row.GetString(7)), DateOnly.MinValue, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SaveTurnsAsync(IReadOnlyCollection<HeldTurn> turns, IReadOnlyCollection<string> ended, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (turns.Count == 0 && ended.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var turn in turns)
            await ExecuteAsync(connection, transaction, "INSERT INTO HeldTurns VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7) ON CONFLICT DO NOTHING;", cancellationToken,
                turn.Id, turn.Symbol, turn.IsLong, turn.Rule, turn.Anchor, Write(turn.Level), Write(turn.SeenAtUtc), turn.Text);
        foreach (var id in ended)
            await ExecuteAsync(connection, transaction, "INSERT INTO HeldTurnEnds VALUES (@p0, @p1) ON CONFLICT DO NOTHING;", cancellationToken, id, Write(now));
        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> ReadSentAsync(DateOnly since, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await QueryAsync(connection, "SELECT Id FROM HeldAlertMessages WHERE SentAtUtc >= @p0;", row => row.GetString(0), since, cancellationToken)).ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task SaveSentAsync(IReadOnlyCollection<string> alerts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (alerts.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var id in alerts) await ExecuteAsync(connection, transaction, "INSERT INTO HeldAlertMessages VALUES (@p0, @p1) ON CONFLICT DO NOTHING;", cancellationToken, id, Write(now));
        await transaction.CommitAsync(cancellationToken);
    }
}
