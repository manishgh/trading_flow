namespace TradingFlow.Web.Services.Desk;

/// <summary>
/// The price the desk shows, sorts and compares by, with the time it is from. It is for display only: orders keep using the bid and the ask.
/// </summary>
public readonly record struct DeskPrice(decimal? Price, DateTimeOffset? At, bool IsLastTrade = false)
{
    /// <summary>
    /// The middle between bid and ask, or Alpaca's last trade when those two are too far apart. Without a last trade the price is then unknown,
    /// because that middle would show a move that never happened. The page follows the same rule from the quote's <c>isWide</c> mark.
    /// </summary>
    public static DeskPrice Of(AlpacaLatestQuote? quote, AlpacaLastTrade? lastTrade) =>
        quote is { IsWide: true } ? new(lastTrade?.Price, lastTrade?.TradedAtUtc, true) : new(quote?.MidPrice, quote?.Timestamp);
}
