namespace TradingFlow.Domain.News;

/// <summary>
/// The newest scored headline that speaks about a stock, with a clearly good or bad tone. For a fund it is the newest one its provider filed
/// under the fund. It informs only and is never an order signal.
/// </summary>
public sealed record StockHeadline(
    string Symbol, string Headline, string? Source, DateTimeOffset PublishedAtUtc, DateTimeOffset ReceivedAtUtc, decimal Score);

/// <summary>The headlines that were found. Problem says why new ones are not arriving, or is null.</summary>
public sealed record StockHeadlineAnswer(IReadOnlyList<StockHeadline> Headlines, string? Problem)
{
    /// <summary>A score beyond this, up or down, counts as good or bad; the same limit as everywhere on the site.</summary>
    public const decimal ClearTone = 0.15m;
}
