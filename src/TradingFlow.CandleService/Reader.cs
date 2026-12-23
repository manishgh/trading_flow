using TradingFlow.Domain.Research;

namespace TradingFlow.CandleService;

/// <summary>
/// A program that may ask for candle files, the rule for when it treats a candle as known, and the days it must not see.
/// The delays count from the end of a candle, for daily candles from the real exchange close.
/// A sealed period is kept unseen so that a finished strategy or model can be tested on it honestly.
/// </summary>
public sealed record Reader(string Name, string Clock, IReadOnlyDictionary<string, int> KnownAfterSeconds, DayPeriod Sealed)
{
    /// <summary>TradingFlow's sealed period comes from the shared research rule.</summary>
    public static readonly Reader TradingFlow = new("tradingflow", "tradingflow.v1",
        new Dictionary<string, int> { ["1m"] = 1, ["5m"] = 1, ["1d"] = 30 * 60 }, new(
        ResearchObservationBoundary.DocumentedHoldoutStart, ResearchObservationBoundary.DocumentedHoldoutEndExclusive.AddDays(-1)));

    /// <summary>
    /// Market Predictor keeps 29 May 2024 to 8 July 2026 sealed. It alone may read January to 28 May 2024, which
    /// TradingFlow seals, because its models were already trained on those months (approved on 23 December 2026).
    /// </summary>
    public static readonly Reader MarketPredictor = new("market-predictor", "market-predictor.v1",
        new Dictionary<string, int> { ["1m"] = 30, ["5m"] = 60, ["1d"] = 15 * 60 }, new(new(2024, 5, 29), new(2026, 7, 8)));

    public static readonly Reader[] All = [TradingFlow, MarketPredictor];

    /// <summary>The request header in which a program names itself. Only this Windows user can reach the connection.</summary>
    public const string Header = "X-Reader";

    /// <summary>Finds a reader by the name it gives, or null.</summary>
    public static Reader? Find(string? name) => All.FirstOrDefault(reader => reader.Name == name);

    /// <summary>Whether this reader must not see the day.</summary>
    public bool IsSealed(DateOnly day) => day >= Sealed.From && day <= Sealed.Until;

    /// <summary>Whether every day of the period is open to this reader. A file is only given out when all of it is.</summary>
    public bool MayRead(DateOnly from, DateOnly until) => until < Sealed.From || from > Sealed.Until;
}
