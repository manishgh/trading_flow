using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;

namespace TradingFlow.Engine.Execution;

// Shared rule for which order intent's own order history tracks a protective stop order.
public static class ProtectiveStopOwnership
{
    // True only for a separately placed protective stop: its order history follows the stop order through every
    // replacement. An entry order (strategy or operator) may own a stop attached to it as a bracket leg, but the
    // entry's history describes the filled entry order. The stop's moves are recorded only in the verified
    // replacement commands, and broker updates for a moved leg are not applied to the entry's history.
    public static bool OwnerHistoryFollowsStop(OrderIntentRecord owner) =>
        owner.Kind == OrderIntentKind.ProtectiveStop;
}
