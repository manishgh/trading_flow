namespace TradingFlow.Domain.Market;

/// <summary>One finished trading day of a stock, adjusted for splits and dividends until now.</summary>
public sealed record FinishedDay(DateOnly Day, DateTimeOffset ClosedAtUtc, decimal Close, long Volume);

/// <summary>
/// How a stock trades before the open. Volume counts from 04:00 New York time until ReadUntilUtc or the open, whichever comes first. NormalVolume is
/// the average over the same minutes of the last Sessions trading days, at most 20 and only days on which the stock was listed; null when
/// there is none. NormalDayVolume is the median of up to 20 whole days before the last finished one.
/// Days are the last five, oldest first; there are none when the newest one is missing.
/// </summary>
public sealed record StockBeforeOpen(
    DateTimeOffset ReadUntilUtc, bool IsLate, long Volume, decimal? NormalVolume, int Sessions, IReadOnlyList<FinishedDay> Days, decimal? NormalDayVolume);

/// <summary>The newest trading day that has started, its regular open and its stocks. A stock that is still being loaded has no values.</summary>
public sealed record BeforeOpenAnswer(DateOnly Day, DateTimeOffset OpensAtUtc, IReadOnlyDictionary<string, StockBeforeOpen?> Stocks);
