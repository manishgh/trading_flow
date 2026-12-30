using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Catalysts;

/// <summary>
/// Tells from which moment a news story may be used in a decision. The provider's published and changed times stay apart from
/// the time this program received the story: a backtest that declares a receipt delay uses the provider's times plus that
/// delay, while the Desk, paper and live never use a story before it was received.
/// </summary>
public static class CatalystAvailability
{
    /// <summary>
    /// Frozen conservative historical research availability timestamp: <c>max(Timestamp, UpdatedAt) + delayMinutes</c>.
    /// Does not modify or backdate observed <see cref="CatalystEvent.ReceivedAt"/> or <see cref="CatalystEvent.DecisionAvailableAt"/>.
    /// </summary>
    public static DateTimeOffset AssumedHistoricalAvailableAtUtc(CatalystEvent catalyst, int receiptDelayMinutes)
    {
        var publishedUtc = catalyst.Timestamp.ToUniversalTime();
        var providerLatestUtc = catalyst.UpdatedAt is { } updated && updated.ToUniversalTime() > publishedUtc
            ? updated.ToUniversalTime()
            : publishedUtc;
        return providerLatestUtc.AddMinutes(Math.Max(0, receiptDelayMinutes));
    }

    /// <summary>
    /// Conservative point-in-time availability timestamp for a catalyst. In historical research mode
    /// (<paramref name="ignoreObservedReceiptForHistoricalResearch"/> = <c>true</c>), applies the explicit frozen
    /// assumption <c>max(created, updated) + delayMinutes</c>. In live/paper/Desk mode (<c>false</c>), enforces
    /// <c>max(max(created, updated) + delayMinutes, observedUtc)</c> without adding delay on top of an already-later
    /// observed <see cref="CatalystEvent.DecisionAvailableAt"/> or <see cref="CatalystEvent.ReceivedAt"/>.
    /// </summary>
    public static DateTimeOffset EffectiveAvailableAtUtc(
        CatalystEvent catalyst,
        int receiptDelayMinutes,
        bool ignoreObservedReceiptForHistoricalResearch = false)
    {
        var assumedUtc = AssumedHistoricalAvailableAtUtc(catalyst, receiptDelayMinutes);
        if (ignoreObservedReceiptForHistoricalResearch)
        {
            return assumedUtc;
        }

        var observed = (catalyst.DecisionAvailableAt ?? catalyst.ReceivedAt)?.ToUniversalTime();
        return observed is { } observedUtc && observedUtc > assumedUtc
            ? observedUtc
            : assumedUtc;
    }
}
