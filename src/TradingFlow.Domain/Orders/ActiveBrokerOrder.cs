using System;

namespace TradingFlow.Domain.Orders;

public sealed record ActiveBrokerOrder(
    string OrderId,
    string Ticker,
    string Side,
    string Status,
    string OrderType,
    decimal? LimitPrice,
    decimal? StopPrice,
    decimal? Qty,
    DateTimeOffset CreatedAt,
    string ClientOrderId,
    decimal FilledQuantity,
    decimal? FilledAveragePrice,
    DateTimeOffset UpdatedAt,
    string? ParentClientOrderId = null,
    string? TimeInForce = null,
    string? OrderClass = null,
    bool? ExtendedHours = null,
    decimal? BracketTakeProfitPrice = null,
    decimal? BracketStopPrice = null,
    string? ReplacesOrderId = null,
    string? ReplacedByOrderId = null,
    string? PositionIntent = null,
    string? ParentOrderId = null,
    System.Collections.Generic.IReadOnlyList<string>? NestedLegOrderIds = null,
    string? GroupId = null,
    string? GroupRole = null)
{
    /// <summary>The attached stop and target orders with their fills; only an exact order lookup fills this in.</summary>
    public System.Collections.Generic.IReadOnlyList<ActiveBrokerOrder> Legs { get; init; } = [];
}
