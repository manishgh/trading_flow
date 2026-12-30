namespace TradingFlow.CandleService;

/// <summary>
/// One candle with prices as traded, in the row format of this service. Received is always the real time of arrival.
/// Sequence rises with every stored row; when a stock has two rows for the same start, the higher one is the correction.
/// </summary>
public sealed record Candle(
    string Symbol, string Timeframe, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Received,
    double Open, double High, double Low, double Close, long Volume, double? AveragePrice, long? TradeCount, string Arrival, long? Sequence = null)
{
    /// <summary>The permanent number of the company, where a source file has one.</summary>
    public string? SecurityId { get; init; }

    /// <summary>"raw" for prices as traded, "all" for prices adjusted for splits and dividends.</summary>
    public string Adjustment { get; init; } = "raw";

    /// <summary>Whether another row for the same candle says the same.</summary>
    public bool HasSameValues(Candle other) => (Open, High, Low, Close, Volume, AveragePrice, TradeCount)
        == (other.Open, other.High, other.Low, other.Close, other.Volume, other.AveragePrice, other.TradeCount);
}

/// <summary>How a candle reached this computer.</summary>
public static class Arrival
{
    /// <summary>Shortly after its period ended.</summary>
    public const string Live = "live";

    /// <summary>A later answer changed it.</summary>
    public const string Correction = "correction";

    /// <summary>Read late, after a failure or while the service was off.</summary>
    public const string Refill = "refill";

    /// <summary>Downloaded for a time before the stock was asked for.</summary>
    public const string History = "history";

    /// <summary>Whether the received time says when a program could first have known the candle.</summary>
    public static bool IsReceivedInTime(string arrival) => arrival is Live or Correction;
}

/// <summary>Times are stored as whole microseconds since 1970 in UTC.</summary>
public static class StoredTime
{
    public static long Microseconds(DateTimeOffset time) => (time - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;

    public static DateTimeOffset Time(long microseconds) => DateTimeOffset.UnixEpoch.AddMicroseconds(microseconds);
}
