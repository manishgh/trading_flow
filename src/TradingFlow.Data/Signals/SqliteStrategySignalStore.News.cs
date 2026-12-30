using TradingFlow.Domain.News;

namespace TradingFlow.Data.Signals;

/// <summary>The part of the record about prices after bad news. It uses the same file, the same guards and the same way of writing values.</summary>
public sealed partial class SqliteStrategySignalStore : INewsPriceMoveStore
{
    private const string NewsSchema = """
        CREATE TABLE IF NOT EXISTS NewsPriceMoves (
            Symbol TEXT NOT NULL, Kind TEXT NOT NULL, IsLive INTEGER NOT NULL, Headline TEXT NOT NULL, PublishedAtUtc TEXT NOT NULL, KnownAtUtc TEXT NOT NULL, Rules TEXT NOT NULL,
            StartAtUtc TEXT NULL, StartPrice TEXT NULL, Hour TEXT NULL, Day TEXT NULL, FiveDays TEXT NULL, Fund TEXT NOT NULL, FundHour TEXT NULL, FundDay TEXT NULL, FundFiveDays TEXT NULL,
            SavedAtUtc TEXT NOT NULL, PRIMARY KEY (Symbol, Kind, PublishedAtUtc));
        """;

    /// <inheritdoc />
    public async Task<int> SaveNewsMovesAsync(IReadOnlyCollection<NewsPriceMove> moves, CancellationToken cancellationToken)
    {
        if (moves.Count == 0) return 0;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (Microsoft.Data.Sqlite.SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var added = 0;
        foreach (var move in moves)
            added += await ExecuteAsync(connection, transaction, """
                INSERT INTO NewsPriceMoves VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14, @p15, @p16) ON CONFLICT DO NOTHING;
                """, cancellationToken, move.Symbol, move.Kind.ToString(), move.IsLive, move.Headline, Write(move.PublishedAtUtc), Write(move.KnownAtUtc), move.Rules,
                move.StartAtUtc is { } start ? Write(start) : null, Write(move.StartPrice), Write(move.Hour), Write(move.Day), Write(move.FiveDays), move.Fund, Write(move.FundHour), Write(move.FundDay),
                Write(move.FundFiveDays), Write(move.SavedAtUtc));
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NewsPriceMove>> ReadNewsMovesAsync(DateOnly since, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await QueryAsync(connection, "SELECT * FROM NewsPriceMoves WHERE PublishedAtUtc >= @p0 ORDER BY PublishedAtUtc DESC, Symbol;", row => new NewsPriceMove(
            row.GetString(0), Enum.Parse<BadNewsKind>(row.GetString(1)), row.GetBoolean(2), row.GetString(3), Time(row.GetString(4)), Time(row.GetString(5)), row.GetString(6),
            Text(row, 7) is { } start ? Time(start) : null, Maybe(row, 8), Maybe(row, 9), Maybe(row, 10), Maybe(row, 11), row.GetString(12), Maybe(row, 13), Maybe(row, 14), Maybe(row, 15),
            Time(row.GetString(16))), since, cancellationToken);
    }
}
