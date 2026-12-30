namespace TradingFlow.Domain.Signals;

/// <summary>A price sign against a held stock as it was seen first. It is saved once; that it ended, or was sent to the phone, is an entry of its own.</summary>
public sealed record HeldTurn(string Id, string Symbol, bool IsLong, string Rule, string Anchor, decimal Level, DateTimeOffset SeenAtUtc, string Text);

/// <summary>Remembers price signs and phone messages, so that neither is repeated after a restart. No order reads it.</summary>
public interface IHeldTurnStore
{
    /// <summary>The signs that have not ended.</summary>
    Task<IReadOnlyList<HeldTurn>> ReadOpenTurnsAsync(CancellationToken cancellationToken);

    /// <summary>Saves new signs and the ends of others. An ended sign does not come back under the same id.</summary>
    Task SaveTurnsAsync(IReadOnlyCollection<HeldTurn> turns, IReadOnlyCollection<string> ended, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The alerts sent to the phone since a day.</summary>
    Task<IReadOnlySet<string>> ReadSentAsync(DateOnly since, CancellationToken cancellationToken);

    /// <summary>Notes that alerts were sent to the phone.</summary>
    Task SaveSentAsync(IReadOnlyCollection<string> alerts, DateTimeOffset now, CancellationToken cancellationToken);
}
