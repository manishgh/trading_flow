namespace TradingFlow.PaperExperiment;

public sealed record AccountSnapshot(string Id, string Status, decimal Cash,
    decimal NonMarginableBuyingPower, decimal BuyingPower, bool AccountBlocked,
    bool TradingBlocked, bool TradeSuspended);
public sealed record BrokerClock(DateTimeOffset TimestampUtc, bool IsOpen);
public sealed record MarketSession(DateOnly Date, DateTimeOffset OpenUtc, DateTimeOffset CloseUtc);
public sealed record AssetSnapshot(string Symbol, bool Tradable, bool Fractionable, string Status, string AssetClass);
public sealed record PositionSnapshot(string Symbol, decimal Quantity);
public sealed record OrderIntent(string ClientOrderId, string Symbol, string Side, decimal? Notional, decimal? Quantity);
public sealed record OrderObservation(string Id, string ClientOrderId, string Symbol, string Side,
    string Status, decimal FilledQuantity, decimal? FilledAveragePrice, decimal? Notional,
    decimal? Quantity, string Type = "market", string TimeInForce = "day", bool ExtendedHours = false,
    string OrderClass = "simple");
public sealed record CycleResult(string Status, string Message, DateTimeOffset TimestampUtc,
    IReadOnlyList<OrderObservation> Orders);

public interface IExperimentClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemExperimentClock : IExperimentClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Paper-only transport boundary; fakes can exercise every execution gate without network access.</summary>
public interface IPaperBroker
{
    Task<AccountSnapshot> GetAccountAsync(CancellationToken cancellationToken);
    Task<BrokerClock> GetClockAsync(CancellationToken cancellationToken);
    Task<MarketSession?> GetSessionAsync(DateOnly date, CancellationToken cancellationToken);
    Task<AssetSnapshot> GetAssetAsync(string symbol, CancellationToken cancellationToken);
    Task<IReadOnlyList<PositionSnapshot>> GetPositionsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<OrderObservation>> GetOpenOrdersAsync(CancellationToken cancellationToken);
    Task<OrderObservation?> FindOrderAsync(string clientOrderId, CancellationToken cancellationToken);
    Task<OrderObservation> SubmitOrderAsync(OrderIntent intent, CancellationToken cancellationToken);
    Task CancelOrderAsync(string orderId, CancellationToken cancellationToken);
}
