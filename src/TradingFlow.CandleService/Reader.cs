namespace TradingFlow.CandleService;

/// <summary>
/// A program that asks for candles and the rule for when it treats a candle as known. The delays count from the end of a candle, for daily
/// candles from the real exchange close. The service gives every reader all days: which days a test must not see is decided by the program that tests.
/// </summary>
public sealed record Reader(string Name, string Clock, IReadOnlyDictionary<string, int> KnownAfterSeconds)
{
    public static readonly Reader TradingFlow = new("tradingflow", "tradingflow.v1",
        new Dictionary<string, int> { ["1m"] = 1, ["5m"] = 1, ["1d"] = 30 * 60 });

    public static readonly Reader MarketPredictor = new("market-predictor", "market-predictor.v1",
        new Dictionary<string, int> { ["1m"] = 30, ["5m"] = 60, ["1d"] = 15 * 60 });

    public static readonly Reader[] All = [TradingFlow, MarketPredictor];

    /// <summary>The request header in which a program names itself. Only this Windows user can reach the connection.</summary>
    public const string Header = "X-Reader";

    /// <summary>Finds a reader by the name it gives, or null.</summary>
    public static Reader? Find(string? name) => All.FirstOrDefault(reader => reader.Name == name);
}
