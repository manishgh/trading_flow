using TradingFlow.Domain.Strategies;

namespace TradingFlow.Domain.Backtesting;

/// <summary>
/// How a simulated position that is entered by a stop order for one day is closed: the strategy's rules, and the averages of the evening before each
/// session, by the start of that session's daily candle. One table is shared by all candidates of a stock.
/// </summary>
public sealed record NextDayStopPlan(NextDayStopOrderRules Rules, IReadOnlyDictionary<DateTimeOffset, EveningAverages> Averages);

/// <summary>A stock's averages after a day's close; null where too few days exist.</summary>
public readonly record struct EveningAverages(decimal? Ema10, decimal? Sma10, decimal? Atr);
