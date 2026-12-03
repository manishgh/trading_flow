using TradingFlow.Domain.Market;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    // IReadOnlyList disk metadata does not have LINQ Skip's array optimization; advance directly from the indexed lower bound.
    private static IEnumerable<DateTimeOffset> EnumerateDecisionClocks(IReadOnlyList<DateTimeOffset> clocks, int first)
    {
        for (var index = first; index < clocks.Count; index++) yield return clocks[index];
    }

    // Cut execution at the frozen end using borrowed ordinals; ordinary completed series allocate no extra history array.
    private static (IReadOnlyList<OhlcvBar> Bars, IReadOnlyList<IndicatorSnapshot> Snapshots) CompletedExecutionEvidence(
        IReadOnlyList<OhlcvBar> bars, IReadOnlyList<IndicatorSnapshot> snapshots, TimeSpan duration, DateTimeOffset end)
    {
        // A fully admitted canonical stream proves the whole prefix using one timestamp lookup, without reading future prices.
        if (bars is ICandleAvailabilitySeries metadata &&
            (bars.Count == 0 || metadata.AvailabilityClocks[^1] <= end)) return (bars, snapshots);
        var count = 0;
        List<int>? included = null;
        for (var index = 0; index < bars.Count; index++)
        {
            var bar = bars[index];
            if (bar.Timestamp.Add(duration) > end || bar.KnownAtUtc > end)
            {
                included ??= Enumerable.Range(0, index).ToList();
                continue;
            }
            included?.Add(index);
            count++;
        }
        return (new BacktestEvidenceWindow<OhlcvBar>(bars, count, included),
            new BacktestEvidenceWindow<IndicatorSnapshot>(snapshots, count, included));
    }

    // Locate a setup's first execution close without scanning all earlier execution history again.
    private static int FirstDecisionClockAtOrAfter(IReadOnlyList<DateTimeOffset> clocks, DateTimeOffset at)
    {
        var first = 0;
        var last = clocks.Count;
        while (first < last)
        {
            var middle = first + ((last - first) >> 1);
            if (clocks[middle] < at) first = middle + 1;
            else last = middle;
        }
        return first;
    }

    // Replay verified source availability once for all books; cached projections are read by the same shared decision adapter.
    private static async Task DispatchPreparedDecisionClocksAsync(
        IReadOnlyDictionary<string, PreparedTickerEvaluationContext> contexts, BacktestDecisionClock clock,
        DateTimeOffset end, CancellationToken token)
    {
        var series = contexts.Values.Where(context => context.ErrorMessage is null)
            .SelectMany(context => context.BarsByTimeframe.Select(pair =>
                new CandleFanoutSeries(context.Ticker, pair.Key, pair.Value))).ToArray();
        await DispatchPreparedDecisionClocksAsync(series, clock, end, token);
    }

    // Both intraday and native daily adapters borrow the same availability merge and decision barrier.
    private static async Task DispatchPreparedDecisionClocksAsync(CandleFanoutSeries[] series, BacktestDecisionClock clock,
        DateTimeOffset end, CancellationToken token)
    {
        await clock.WhenReadyAsync(token);
        var sources = series.Select(source => new CandleAvailabilitySeries(source.Ticker, source.Timeframe,
            (source.Bars is ICandleAvailabilitySeries metadata ? metadata.ReadAvailability(token) : ReadFixtureAvailability(source))
                .TakeWhile(at => at <= end)));
        await CandleCloseFanout.RunAvailabilityClocksAsync(sources,
            (at, cancellation) => clock.DispatchThroughAsync(at <= end ? at : end, cancellation),
            (next, cancellation) => clock.DispatchThroughAsync(next <= end ? next.AddTicks(-1) : end, cancellation), token);
        // Calendar decisions can fall between source closes (for example a skipped decision-hour session).
        await clock.DispatchThroughAsync(end, token);

        // In-memory prepared fixtures preserve the same dependency clock without requiring a disk metadata implementation.
        IEnumerable<DateTimeOffset> ReadFixtureAvailability(CandleFanoutSeries source)
        {
            var previous = DateTimeOffset.MinValue;
            var duration = TimeframeParser.Parse(source.Timeframe);
            foreach (var bar in source.Bars)
            {
                token.ThrowIfCancellationRequested();
                var completed = bar.Timestamp.Add(duration);
                var at = bar.KnownAtUtc is { } known && known > completed ? known : completed;
                previous = at > previous ? at : previous;
                yield return previous;
            }
        }
    }
}
