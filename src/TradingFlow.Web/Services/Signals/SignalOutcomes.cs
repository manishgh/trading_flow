using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Risk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>
/// Says what the price did after a signal. It is a simple comparison from the next open, not the strategy's own exit rules: a trailing stop or a
/// time exit is not part of it.
/// </summary>
public static class SignalOutcomes
{
    /// <summary>The number of trading days after which the last value is known.</summary>
    public const int LastDay = 21;
    private static readonly int[] Days = [1, 5, LastDay];
    // Older candles are changed after a dividend or split, and the saved lines are changed with them. From this difference on it is mentioned as a split.
    private const decimal SplitDifference = 0.02m;
    // From this difference on a dividend is mentioned for a stop order, because the real order kept its price.
    private const decimal DividendDifference = 0.002m;
    private const string NoEntry = "the next day did not reach the entry, no trade";

    /// <summary>Whether this value says that the signal's stop order was never reached, so that nothing more follows.</summary>
    public static bool IsWithoutEntry(StrategySignalOutcome outcome) => outcome.Note?.StartsWith(NoEntry, StringComparison.Ordinal) == true;

    /// <summary>Returns every value the finished daily candles already show. <paramref name="candles"/> must begin with the signal's own day.</summary>
    /// <param name="execution">The strategy's entry rules, to say when a backtest would refuse the opening price; null when they are unknown.</param>
    public static IReadOnlyList<StrategySignalOutcome> Calculate(StrategySignal signal, IReadOnlyList<(DateOnly Day, OhlcvBar Bar)> candles, DateTimeOffset now, ExecutionRules? execution = null)
    {
        if (candles.Count < 2 || candles[0].Day != signal.Day || signal.Entry <= 0m) return [];
        var isShort = signal.Direction == "short";
        // The saved price is the signal day's close; with a stop order it is the day's highest or lowest price and the ticks beyond it.
        var stopOrder = execution?.NextDayStopOrder;
        var factor = stopOrder is null ? candles[0].Bar.Close / signal.Entry : stopOrder.PriceFactor(isShort, candles[0].Bar, signal.Entry);
        var isConverted = Math.Abs(factor - 1m) > SplitDifference;
        var after = candles.Skip(1).Take(LastDay).ToArray();
        // A stop order fills at its own price during the day, or at an open that is already beyond it.
        var (first, order) = (after[0].Bar, signal.Entry * factor);
        var isFilledLater = stopOrder is not null && (isShort ? first.Open > order : first.Open < order);
        var entry = isFilledLater ? order : first.Open;
        if (isFilledLater && (isShort ? first.Low > order : first.High < order)) return [Outcome("open", after[0].Day, first.Open, DescribeDividend() is { } dividend ? $"{NoEntry}; {dividend}" : NoEntry)];
        var outcomes = new List<StrategySignalOutcome> { Outcome("open", after[0].Day, entry, DescribeEntry()) };
        outcomes.AddRange(Days.Where(count => after.Length >= count).Select(count => Outcome("day" + count, after[count - 1].Day, after[count - 1].Bar.Close, null)));
        if (FindFirstTouch() is { } touch) outcomes.Add(touch);
        return outcomes;

        // That the prices were lowered after a dividend, which the real order did not follow.
        string? DescribeDividend() => !isConverted && Math.Abs(factor - 1m) > DividendDifference ? "prices converted after a dividend; the real order may have been filled differently" : null;

        // How a stop order was filled, and what may have kept the real one from it; for an entry at the open whether a backtest would refuse it.
        string? DescribeEntry()
        {
            if (stopOrder is null) return DescribeGap();
            var notes = new[]
            {
                isFilledLater ? "filled by the stop order during the day" : null,
                isShort && NextDayStopOrderRules.IsShortSaleLimited(entry, candles[0].Bar.Close) ? "10% below the last close or lower, where short sales are limited; the real order may not have been filled" : null,
                DescribeDividend()
            }.OfType<string>().ToArray();
            return notes.Length == 0 ? null : String.Join("; ", notes);
        }

        // The same rule with which backtests and paper trading refuse an entry whose open is too far from the planned price.
        string? DescribeGap() => execution is not null && OpeningGapEntryGuard.GetRejectionReason(execution, isShort, signal.Entry * factor, entry, Math.Abs(signal.Entry - signal.Stop) * factor) is not null
            ? "a backtest would not enter: the open was too far from the signal's price" : null;

        StrategySignalOutcome? FindFirstTouch()
        {
            var (stop, target) = (signal.Stop * factor, signal.Target * factor);
            // The target of a stop order is the first one of the signal's evening; the strategy would move it with its average.
            var reached = stopOrder is null ? "target" : stopOrder.HalfAt is null ? "target of the signal's evening" : "first target of the signal's evening, for one half only";
            if (target is { } line && (isShort ? entry <= line : entry >= line)) return Outcome("first", after[0].Day, entry, stopOrder is null ? "opened beyond the signal's target" : "opened beyond the target, nothing left to gain");
            foreach (var (day, bar) in after)
            {
                var isStop = isShort ? bar.High >= stop : bar.Low <= stop;
                var isTarget = target is not null && (isShort ? bar.Low <= target : bar.High >= target);
                // On the day of the entry the stop price may have come before the entry; the target lies beyond the entry and cannot.
                if (isFilledLater && day == after[0].Day)
                {
                    if (isStop) return Outcome("first", day, stop, "stop on the day of the entry, order unknown; counted as the stop");
                    if (isTarget) return Outcome("first", day, target!.Value, reached);
                    continue;
                }

                // An open beyond a line decides the order; the price is then the open, not the line.
                if (isStop && (isShort ? bar.Open >= stop : bar.Open <= stop)) return Outcome("first", day, bar.Open, "stop, at the open");
                if (isTarget && (isShort ? bar.Open <= target : bar.Open >= target)) return Outcome("first", day, bar.Open, reached + ", at the open");
                if (isStop && isTarget) return Outcome("first", day, stop, "stop and target on the same day, order unknown; counted as the stop");
                if (isStop) return Outcome("first", day, stop, "stop");
                if (isTarget) return Outcome("first", day, target!.Value, reached);
            }

            return null;
        }

        StrategySignalOutcome Outcome(string kind, DateOnly day, decimal price, string? note) => new(signal.Id, kind, 1, day, Math.Round(price, 4),
            kind == "open" || entry <= 0m ? null : Math.Round((price / entry - 1m) * (isShort ? -100m : 100m), 2),
            isConverted ? String.Join("; ", new[] { note, "saved prices converted, probably after a split" }.OfType<string>()) : note, now);
    }
}
