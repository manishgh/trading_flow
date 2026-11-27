using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.Fills;
using QuantConnect.Securities;

namespace LeanOrbComparison;

/// <summary>Produces genuine LEAN partial/filled order events from the independently implemented observed-bar execution policy.</summary>
public sealed class ReplayFillModel(OrbComparisonAlgorithm owner) : FillModel
{
    private readonly Dictionary<int, int> filled = [];

    /// <summary>Never fills immediately from LEAN's default cached last price; waits for a policy quote backed by a delivered source interval.</summary>
    public override OrderEvent MarketFill(Security asset, MarketOrder order)
    {
        var result = new OrderEvent(order, owner.UtcTime, OrderFee.Zero);
        if (!owner.TryTakeQuote(order.Tag, out var quote)) return result;
        var previous = filled.GetValueOrDefault(order.Id);
        if (previous + quote.Quantity > Math.Abs(order.Quantity)) throw new InvalidDataException("Independent fill exceeds its real LEAN parent quantity.");
        filled[order.Id] = previous + quote.Quantity;
        result.FillPrice = quote.Price;
        result.FillQuantity = quote.Buy ? quote.Quantity : -quote.Quantity;
        result.Status = filled[order.Id] == Math.Abs(order.Quantity) ? OrderStatus.Filled : OrderStatus.PartiallyFilled;
        result.OrderFee = new(new CashAmount(quote.Fees.Total, "USD"));
        result.Message = quote.Reason;
        owner.ExpectOrderEvent(order.Id, quote);
        return result;
    }
}
