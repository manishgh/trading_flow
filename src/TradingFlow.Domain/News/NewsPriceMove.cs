namespace TradingFlow.Domain.News;

/// <summary>
/// What the price did after one piece of bad news, in percent, beside a fund for the same time. It is saved once, when the fifth trading day is over,
/// and never changed. It is for looking back only: no order and no strategy reads it.
/// </summary>
/// <param name="IsLive">Recognised as it arrived. For older news nobody could have acted at that price, so its publication stands for the moment it was known.</param>
/// <param name="StartAtUtc">The first 5-minute candle of regular trading after the news was known, or null when the stock did not trade that day.</param>
/// <param name="Hour">The change after 60 minutes, or null when the market closed before.</param>
/// <param name="Day">The change until the close of the next trading day; <paramref name="FiveDays"/> until that of the fifth.</param>
/// <param name="Fund">The fund of the stock's sector, or SPY when the sector is not known.</param>
public sealed record NewsPriceMove(
    string Symbol, BadNewsKind Kind, bool IsLive, string Headline, DateTimeOffset PublishedAtUtc, DateTimeOffset KnownAtUtc, string Rules, DateTimeOffset? StartAtUtc, decimal? StartPrice,
    decimal? Hour, decimal? Day, decimal? FiveDays, string Fund, decimal? FundHour, decimal? FundDay, decimal? FundFiveDays, DateTimeOffset SavedAtUtc);

/// <summary>Keeps what prices did after bad news. Saving the same story twice changes nothing.</summary>
public interface INewsPriceMoveStore
{
    /// <summary>Saves the moves and returns how many were new.</summary>
    Task<int> SaveNewsMovesAsync(IReadOnlyCollection<NewsPriceMove> moves, CancellationToken cancellationToken);

    /// <summary>The moves after news published since a day, newest first.</summary>
    Task<IReadOnlyList<NewsPriceMove>> ReadNewsMovesAsync(DateOnly since, CancellationToken cancellationToken);
}
