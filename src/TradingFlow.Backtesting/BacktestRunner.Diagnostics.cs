using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Backtesting;

// Result assembly, diagnostics, and portfolio construction for BacktestRunner: missed-move
// audits, strategy selection, per-strategy portfolio trades (sizing, fees, per-ticker loss
// guard, universe gate), diagnostic reports, and drawdown/daily-return metrics. Split into a
// partial file for readability; behavior is identical to the inline version.
public sealed partial class BacktestRunner
{
    // Compare hindsight move windows with actual entry fills using bounded per-series sliding buffers (<= lookaheadBars + 1)
    // and a top-100 selector so full history is never grouped or materialized in RAM.
    internal static IReadOnlyList<MissedMoveAudit> BuildMissedMoveAudits(
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestTrade> completedTrades,
        IReadOnlyCollection<OhlcvBar> allBars,
        BacktestPortfolioState? portfolioState = null)
    {
        const decimal majorMoveThresholdPct = 8m;
        const int maxAudits = 100;
        var filledEntriesByTicker = ResolveMissedMoveEntries(strategies, completedTrades, portfolioState)
            .GroupBy(entry => entry.Ticker, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var strategyNames = strategies
            .Select(strategy => strategy.StrategyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var executionTimeframes = strategies
            .Select(strategy => strategy.Execution.Timeframe)
            .Where(timeframe => !String.IsNullOrWhiteSpace(timeframe))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var topAudits = new BoundedTopMissedMoveSelector(maxAudits);
        var scanners = new Dictionary<string, MissedMoveSeriesScanner>(StringComparer.OrdinalIgnoreCase);
        var seriesOrder = 0;
        var requiresFullUnsortedFallback = false;

        foreach (var bar in ExecutionCandleSpool.SelectFrames(allBars, executionTimeframes))
        {
            var ticker = bar.Ticker.ToUpperInvariant();
            var key = $"{ticker}|{bar.Timeframe}";
            if (!scanners.TryGetValue(key, out var scanner))
            {
                var lookaheadBars = ResolveMissedMoveLookaheadBars(bar.Timeframe);
                var timeframeDuration = TimeframeParser.Parse(bar.Timeframe);
                filledEntriesByTicker.TryGetValue(ticker, out var tickerEntries);
                scanner = new MissedMoveSeriesScanner(
                    ticker,
                    bar.Timeframe,
                    timeframeDuration,
                    lookaheadBars,
                    majorMoveThresholdPct,
                    seriesOrder++,
                    strategyNames,
                    tickerEntries ?? Array.Empty<MissedMoveEntry>(),
                    topAudits);
                scanners.Add(key, scanner);
            }

            if (!scanner.Append(bar))
            {
                // Mid-stream out-of-order bar arrived after window eviction; rebuild cleanly from scratch.
                requiresFullUnsortedFallback = true;
                break;
            }
        }

        if (requiresFullUnsortedFallback)
        {
            return BuildMissedMoveAuditsUnsortedFallback(
                allBars,
                executionTimeframes,
                strategyNames,
                filledEntriesByTicker,
                majorMoveThresholdPct,
                maxAudits);
        }

        foreach (var scanner in scanners.Values)
        {
            scanner.Complete();
        }

        return topAudits.ToSortedArray();
    }

    // Exact unsorted fallback invoked only when an arbitrary synthetic caller emits an out-of-order timestamp after window eviction.
    private static MissedMoveAudit[] BuildMissedMoveAuditsUnsortedFallback(
        IReadOnlyCollection<OhlcvBar> allBars,
        IReadOnlySet<string> executionTimeframes,
        string[] strategyNames,
        Dictionary<string, MissedMoveEntry[]> filledEntriesByTicker,
        decimal majorMoveThresholdPct,
        int maxAudits)
    {
        var topAudits = new BoundedTopMissedMoveSelector(maxAudits);
        var seriesOrder = 0;
        foreach (var group in ExecutionCandleSpool.SelectFrames(allBars, executionTimeframes)
            .GroupBy(bar => $"{bar.Ticker.ToUpperInvariant()}|{bar.Timeframe}", StringComparer.OrdinalIgnoreCase))
        {
            var keyParts = group.Key.Split('|', 2);
            var ticker = keyParts[0];
            var timeframe = keyParts.Length > 1 ? keyParts[1] : String.Empty;
            var bars = group.OrderBy(bar => bar.Timestamp).ToList();
            filledEntriesByTicker.TryGetValue(ticker, out var tickerEntries);
            var scanner = new MissedMoveSeriesScanner(
                ticker,
                timeframe,
                TimeframeParser.Parse(timeframe),
                ResolveMissedMoveLookaheadBars(timeframe),
                majorMoveThresholdPct,
                seriesOrder++,
                strategyNames,
                tickerEntries ?? Array.Empty<MissedMoveEntry>(),
                topAudits);
            scanner.EvaluateSortedArray(bars);
        }
        return topAudits.ToSortedArray();
    }

    // Streams one (ticker, timeframe) series with a bounded sliding buffer of lookaheadBars + 1 candles (returning false if
    // an out-of-order timestamp arrives after head eviction so the caller can run a clean full unsorted fallback).
    private sealed class MissedMoveSeriesScanner(
        string ticker,
        string timeframe,
        TimeSpan timeframeDuration,
        int lookaheadBars,
        decimal majorMoveThresholdPct,
        int seriesOrder,
        string[] strategyNames,
        MissedMoveEntry[] tickerEntries,
        BoundedTopMissedMoveSelector selector)
    {
        private readonly Queue<OhlcvBar> window = new(lookaheadBars + 1);
        private List<OhlcvBar>? unsortedFallback;
        private DateTimeOffset? lastTimestamp;
        private int pendingSkipCount;
        private int barOrdinal;

        // Accepts the next bar in the series; returns false if a late out-of-order bar arrives after earlier bars were already dequeued.
        public bool Append(OhlcvBar bar)
        {
            if (unsortedFallback is not null)
            {
                unsortedFallback.Add(bar);
                return true;
            }

            if (lastTimestamp is { } previous && bar.Timestamp < previous)
            {
                if (barOrdinal > 0)
                {
                    return false;
                }

                // Out-of-order before any bar left the window: retain this series' full bars and sort cleanly on Complete().
                unsortedFallback = new List<OhlcvBar>(window.Count + 1);
                unsortedFallback.AddRange(window);
                unsortedFallback.Add(bar);
                window.Clear();
                return true;
            }

            lastTimestamp = bar.Timestamp;
            window.Enqueue(bar);
            if (window.Count > lookaheadBars)
            {
                EvaluateWindowHead();
            }
            return true;
        }

        // Drains any remaining trailing bars (< lookaheadBars + 1) at end of stream.
        public void Complete()
        {
            if (unsortedFallback is not null)
            {
                var ordered = unsortedFallback.OrderBy(bar => bar.Timestamp).ToList();
                EvaluateSortedArray(ordered);
                unsortedFallback = null;
                return;
            }

            while (window.Count >= 2)
            {
                EvaluateWindowHead();
            }
            window.Clear();
        }

        // Evaluates the oldest buffered bar against its available lookahead window (1..lookaheadBars ahead) and applies peak skip semantics.
        private void EvaluateWindowHead()
        {
            var startBar = window.Dequeue();
            var startOrdinal = barOrdinal++;
            if (pendingSkipCount > 0)
            {
                pendingSkipCount--;
                return;
            }

            if (startBar.Close <= 0m || window.Count == 0)
            {
                return;
            }

            var offset = 0;
            var peakOffset = 1;
            var peakHigh = decimal.MinValue;
            DateTimeOffset peakTimestamp = default;
            foreach (var candidate in window)
            {
                offset++;
                if (offset == 1 || candidate.High > peakHigh)
                {
                    peakHigh = candidate.High;
                    peakOffset = offset;
                    peakTimestamp = candidate.Timestamp;
                }
            }

            var movePct = ((peakHigh - startBar.Close) / startBar.Close) * 100m;
            if (movePct < majorMoveThresholdPct)
            {
                return;
            }

            selector.Add(CreateAudit(startBar, peakTimestamp, peakHigh, movePct, peakOffset), seriesOrder, startOrdinal);
            pendingSkipCount = Math.Max(0, peakOffset - 1);
        }

        // Exact fallback evaluation when a single series arrived out of timestamp order.
        public void EvaluateSortedArray(List<OhlcvBar> bars)
        {
            if (bars.Count < 2) return;
            for (var startIndex = 0; startIndex < bars.Count - 1; startIndex++)
            {
                var startBar = bars[startIndex];
                if (startBar.Close <= 0m) continue;
                var endIndex = Math.Min(bars.Count - 1, startIndex + lookaheadBars);
                var peakIndex = startIndex + 1;
                var peakHigh = bars[peakIndex].High;
                for (var index = startIndex + 2; index <= endIndex; index++)
                {
                    if (bars[index].High > peakHigh)
                    {
                        peakHigh = bars[index].High;
                        peakIndex = index;
                    }
                }

                var movePct = ((peakHigh - startBar.Close) / startBar.Close) * 100m;
                if (movePct < majorMoveThresholdPct) continue;
                selector.Add(CreateAudit(startBar, bars[peakIndex].Timestamp, peakHigh, movePct, peakIndex - startIndex),
                    seriesOrder, startIndex);
                startIndex = Math.Max(startIndex, peakIndex - 1);
            }
        }

        // Builds one MissedMoveAudit and resolves captured vs missing strategy entries for this ticker window.
        private MissedMoveAudit CreateAudit(OhlcvBar startBar, DateTimeOffset peakTimestamp, decimal peakHigh, decimal movePct, int barsToPeak)
        {
            var minEntry = startBar.Timestamp.Add(timeframeDuration);
            var maxEntry = peakTimestamp.Add(timeframeDuration);
            var entries = tickerEntries.Length == 0
                ? Array.Empty<string>()
                : tickerEntries
                    .Where(candidate => candidate.EntryTimestamp >= minEntry && candidate.EntryTimestamp <= maxEntry)
                    .Select(candidate => candidate.StrategyName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            var missing = entries.Length == 0
                ? strategyNames
                : strategyNames.Where(strategy => !entries.Contains(strategy, StringComparer.OrdinalIgnoreCase)).ToArray();
            return new MissedMoveAudit(
                ticker,
                timeframe,
                startBar.Timestamp,
                peakTimestamp,
                Decimal.Round(startBar.Close, 4),
                Decimal.Round(peakHigh, 4),
                Decimal.Round(movePct, 4),
                barsToPeak,
                entries,
                missing);
        }
    }

    // Retains only the top capacity MissedMoveAudit items ordered by MovePct desc, Ticker asc, and discovery order.
    private sealed class BoundedTopMissedMoveSelector(int capacity)
    {
        private readonly PriorityQueue<RankedAudit, RankedAuditKey> minHeap = new(capacity + 1, WorstFirstComparer.Instance);

        // Inserts an audit candidate and evicts the worst ranked element whenever capacity is exceeded.
        public void Add(MissedMoveAudit audit, int seriesOrder, int barOrdinal)
        {
            var key = new RankedAuditKey(audit.MovePct, audit.Ticker, seriesOrder, barOrdinal);
            minHeap.Enqueue(new RankedAudit(audit, key), key);
            if (minHeap.Count > capacity)
            {
                minHeap.Dequeue();
            }
        }

        // Returns the retained top audits sorted best-first to match OrderByDescending(MovePct).ThenBy(Ticker).Take(100).
        public MissedMoveAudit[] ToSortedArray()
        {
            var items = new List<RankedAudit>(minHeap.Count);
            while (minHeap.TryDequeue(out var item, out _))
            {
                items.Add(item);
            }
            items.Sort((left, right) => BestFirstCompare(left.Key, right.Key));
            var result = new MissedMoveAudit[items.Count];
            for (var i = 0; i < items.Count; i++) result[i] = items[i].Audit;
            return result;
        }

        // Orders better audits first: higher MovePct, then ordinal-ignore-case Ticker, then original series/bar order.
        private static int BestFirstCompare(RankedAuditKey left, RankedAuditKey right)
        {
            var cmp = right.MovePct.CompareTo(left.MovePct);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Ticker, right.Ticker);
            if (cmp != 0) return cmp;
            cmp = left.SeriesOrder.CompareTo(right.SeriesOrder);
            return cmp != 0 ? cmp : left.BarOrdinal.CompareTo(right.BarOrdinal);
        }

        // Pairs a MissedMoveAudit payload with its deterministic ranking key inside the bounded min-heap.
        private readonly record struct RankedAudit(MissedMoveAudit Audit, RankedAuditKey Key);

        // Deterministic sort key preserving MovePct desc, Ticker asc, and discovery order across ties.
        private readonly record struct RankedAuditKey(decimal MovePct, string Ticker, int SeriesOrder, int BarOrdinal);

        // Min-heap priority comparer that places the worst ranked audit at the head for O(log K) eviction.
        private sealed class WorstFirstComparer : IComparer<RankedAuditKey>
        {
            public static readonly WorstFirstComparer Instance = new();
            // Inverts BestFirstCompare so PriorityQueue dequeues the lowest-priority audit when capacity is exceeded.
            public int Compare(RankedAuditKey left, RankedAuditKey right) => BestFirstCompare(right, left);
        }
    }

    // Native books expose authoritative fills; older and SIP books retain their completed-fill evidence.
    private static IReadOnlyList<MissedMoveEntry> ResolveMissedMoveEntries(
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestTrade> completedTrades,
        BacktestPortfolioState? portfolioState)
    {
        if (portfolioState is null)
        {
            return completedTrades.Where(trade => trade.ShareQuantity > 0)
                .Select(trade => new MissedMoveEntry(trade.Ticker, trade.StrategyName, trade.EntryTimestamp))
                .ToArray();
        }

        var namesById = strategies.ToDictionary(strategy => strategy.StrategyId,
            strategy => strategy.StrategyName, StringComparer.OrdinalIgnoreCase);
        return portfolioState.Fills
            .Where(fill => fill.IsEntry && fill.Quantity > 0 && namesById.ContainsKey(fill.StrategyId))
            .Select(fill => new MissedMoveEntry(fill.Ticker, namesById[fill.StrategyId], fill.TimestampUtc))
            .ToArray();
    }

    private sealed record MissedMoveEntry(string Ticker, string StrategyName, DateTimeOffset EntryTimestamp);

    private static int ResolveMissedMoveLookaheadBars(string timeframe)
    {
        var duration = TimeframeParser.Parse(timeframe);
        if (duration >= TimeSpan.FromDays(1))
        {
            return 20;
        }

        if (duration >= TimeSpan.FromHours(1))
        {
            return 16;
        }

        var bars = (int)Math.Ceiling(TimeSpan.FromHours(4).TotalMinutes / Math.Max(1.0, duration.TotalMinutes));
        return Math.Clamp(bars, 12, 240);
    }
    private static StrategyBacktestResult? SelectBestActiveStrategy(IReadOnlyList<StrategyBacktestResult> strategyResults)
    {
        var activeResults = strategyResults
            .Where(x => x.EconomicResultsComplete && x.AcceptedTradeCount > 0)
            .ToArray();
        if (activeResults.Length == 0)
        {
            return null;
        }

        return activeResults
            .OrderByDescending(x => x.NetProfit)
            .ThenBy(x => x.MaxDrawdownPct)
            .ThenByDescending(x => x.AcceptedTradeCount)
            .First();
    }
    // Replay each independent strategy book with its own clock and capital, reusing the equivalent single-strategy outcome.
    private static IReadOnlyList<StrategyBacktestResult> BuildStrategyResults(
        PortfolioConfig portfolio,
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        IReadOnlyCollection<OhlcvBar> allBars,
        IReadOnlyCollection<StrategyCandidateDiagnostics> candidateDiagnostics,
        UniverseMembership? universeMembership = null,
        IReadOnlyDictionary<string, RegimeCalendar>? regimeCalendars = null,
        PortfolioBuildOutcome? eventOutcome = null,
        NativeDailyAccountingContext? accounting = null,
        BacktestAccountLossInputs? accountLoss = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
    {
        return strategies
            .Select(strategy =>
            {
                var strategyCandidates = candidates
                    .Where(x => x.StrategyName.Equals(strategy.StrategyName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.EntryTimestamp)
                    .ThenBy(x => x.Ticker, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var regimeCalendar = regimeCalendars is not null && regimeCalendars.TryGetValue(strategy.StrategyId, out var calendar)
                    ? calendar
                    : null;
                var portfolioOutcome = eventOutcome is not null
                    ? new PortfolioBuildOutcome(eventOutcome.Trades.Where(x => x.StrategyId == strategy.StrategyId).ToArray(),
                        eventOutcome.AdmissionAudit, eventOutcome.ExecutionFailures.Where(x => x.StrategyId == strategy.StrategyId).ToArray())
                        { State = eventOutcome.State, AccountLoss = eventOutcome.AccountLoss }
                    : BuildPortfolioTradesWithAudit(
                    portfolio,
                    strategy,
                    strategyCandidates,
                    universeMembership,
                    regimeCalendar,
                    allBars, accounting, accountLoss, confirmedQuietIntervals);
                var diagnosticsTarget = candidateDiagnostics.FirstOrDefault(diagnostic =>
                    diagnostic.StrategyId.Equals(strategy.StrategyId, StringComparison.OrdinalIgnoreCase));
                diagnosticsTarget?.MergeRejections(portfolioOutcome.AdmissionAudit);
                var trades = portfolioOutcome.Trades;
                var economicResultsComplete = portfolioOutcome.ExecutionFailures.Count == 0;
                var state = portfolioOutcome.State;
                var lastEquity = state?.Sessions.LastOrDefault()?.Equity;
                economicResultsComplete &= state is null || lastEquity is not null;
                var netProfit = state is null ? trades.Sum(x => x.NetProfit) : (lastEquity ?? portfolio.StartingCapital) - portfolio.StartingCapital;
                var endingCapital = portfolio.StartingCapital + netProfit;
                var totalReturnPct = portfolio.StartingCapital == 0 ? 0 : (netProfit / portfolio.StartingCapital) * 100m;
                var maxDrawdownPct = state is null ? CalculateMaxDrawdown(portfolio.StartingCapital, trades) : CalculateCloseDrawdown(portfolio.StartingCapital, state);
                var dailyMetrics = state is null ? CalculateDailyMetrics(portfolio.StartingCapital, strategy, trades, allBars)
                    : new DailyReturnMetrics(portfolio.StartingCapital > 0 && state.Sessions.Count > 0
                        ? Decimal.Round(netProfit / portfolio.StartingCapital / state.Sessions.Count * 100m, 4) : 0m,
                        state.Sessions.Count);

                return new StrategyBacktestResult(
                    strategy.StrategyId,
                    strategy.StrategyName,
                    strategy.Source,
                    portfolio.StartingCapital,
                    economicResultsComplete ? Decimal.Round(endingCapital, 4) : portfolio.StartingCapital,
                    economicResultsComplete ? Decimal.Round(netProfit, 4) : 0m,
                    economicResultsComplete ? Decimal.Round(totalReturnPct, 4) : 0m,
                    economicResultsComplete ? dailyMetrics.AverageDailyReturnPct : 0m,
                    dailyMetrics.TradingDayCount,
                    economicResultsComplete ? Decimal.Round(maxDrawdownPct, 4) : 0m,
                    strategyCandidates.Length,
                    state?.AdmittedOrderCount ?? trades.Count,
                    Math.Max(
                        0,
                        state is null ? strategyCandidates.Length - trades.Count - portfolioOutcome.ExecutionFailures.Count
                            : strategyCandidates.Length - state.AdmittedOrderCount),
                    economicResultsComplete ? trades.Count(x => x.NetProfit > 0) : 0,
                    economicResultsComplete ? trades.Count(x => x.NetProfit < 0) : 0,
                    economicResultsComplete || state is not null ? trades : Array.Empty<BacktestTrade>(),
                    portfolioOutcome.ExecutionFailures,
                    economicResultsComplete) { PortfolioState = state, AccountLoss = portfolioOutcome.AccountLoss };
            })
            .ToArray();
    }

    // Project the unified portfolio with its own account-loss observations when sampling was enabled.
    private static UnifiedPortfolioBacktestResult BuildUnifiedPortfolioResult(
        PortfolioConfig portfolio,
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        IReadOnlyCollection<OhlcvBar> allBars,
        UniverseMembership? universeMembership,
        IReadOnlyDictionary<string, RegimeCalendar>? regimeCalendars,
        IExecutionEventSink? executionEvidence = null,
        PortfolioBuildOutcome? eventOutcome = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
    {
        var portfolioOutcome = eventOutcome ?? BuildUnifiedPortfolioTradesWithAudit(
            portfolio,
            strategies,
            candidates,
            universeMembership,
            regimeCalendars,
            allBars,
            executionEvidence,
            confirmedQuietIntervals: confirmedQuietIntervals);
        var trades = portfolioOutcome.Trades;
        var economicResultsComplete = portfolioOutcome.ExecutionFailures.Count == 0;
        var state = portfolioOutcome.State;
        var lastEquity = state?.Sessions.LastOrDefault()?.Equity;
        economicResultsComplete &= state is null || lastEquity is not null;
        var netProfit = state is null ? trades.Sum(trade => trade.NetProfit) : (lastEquity ?? portfolio.StartingCapital) - portfolio.StartingCapital;
        var endingCapital = portfolio.StartingCapital + netProfit;
        var totalReturnPct = portfolio.StartingCapital <= 0m
            ? 0m
            : netProfit / portfolio.StartingCapital * 100m;

        return new UnifiedPortfolioBacktestResult(
            portfolio.StartingCapital,
            economicResultsComplete ? Decimal.Round(endingCapital, 4) : portfolio.StartingCapital,
            economicResultsComplete ? Decimal.Round(netProfit, 4) : 0m,
            economicResultsComplete ? Decimal.Round(totalReturnPct, 4) : 0m,
            economicResultsComplete
                ? Decimal.Round(state is null ? CalculateMaxDrawdown(portfolio.StartingCapital, trades) : CalculateCloseDrawdown(portfolio.StartingCapital, state), 4)
                : 0m,
            candidates.Count,
            state?.AdmittedOrderCount ?? trades.Count,
            Math.Max(0, state is null ? candidates.Count - trades.Count - portfolioOutcome.ExecutionFailures.Count
                : candidates.Count - state.AdmittedOrderCount),
            economicResultsComplete ? trades.Count(trade => trade.NetProfit > 0m) : 0,
            economicResultsComplete ? trades.Count(trade => trade.NetProfit < 0m) : 0,
            trades,
            portfolioOutcome.AdmissionAudit.RejectionCounts,
            portfolioOutcome.AdmissionAudit.RejectionExamples,
            portfolioOutcome.ExecutionFailures,
            economicResultsComplete) { PortfolioState = state, AccountLoss = portfolioOutcome.AccountLoss };
    }

    private static IReadOnlyList<StrategyDiagnosticReport> BuildDiagnostics(
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyCollection<StrategyBacktestResult> strategyResults,
        IReadOnlyCollection<StrategyCandidateDiagnostics> candidateDiagnostics)
    {
        return strategies
            .Select(strategy =>
            {
                var result = strategyResults.Single(x => x.StrategyId.Equals(strategy.StrategyId, StringComparison.OrdinalIgnoreCase));
                var diagnostics = candidateDiagnostics
                    .Where(x => x.StrategyId.Equals(strategy.StrategyId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var rejectionCounts = diagnostics
                    .SelectMany(x => x.RejectionCounts)
                    .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Key, x => x.Sum(y => y.Value), StringComparer.OrdinalIgnoreCase);
                var rejectionExamples = diagnostics
                    .SelectMany(x => x.RejectionExamples)
                    .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        x => x.Key,
                        x => (IReadOnlyList<string>)x.SelectMany(y => y.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                var evaluatedBarCount = diagnostics.Sum(x => x.EvaluatedBarCount);
                var exitReasonCounts = result.CompletedTrades
                    .GroupBy(x => x.ExitReason, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);
                var wins = result.CompletedTrades.Where(x => x.NetProfit > 0).ToArray();
                var losses = result.CompletedTrades.Where(x => x.NetProfit < 0).ToArray();
                var averageWin = wins.Length == 0 ? 0 : wins.Average(x => x.NetProfit);
                var averageLoss = losses.Length == 0 ? 0 : Math.Abs(losses.Average(x => x.NetProfit));
                var realizedRewardRiskRatio = averageLoss == 0
                    ? (averageWin > 0 ? 999m : 0m)
                    : averageWin / averageLoss;
                var closedCount = result.PortfolioState?.ClosedTradeCount ?? result.AcceptedTradeCount;
                var winRatePct = closedCount == 0
                    ? 0
                    : ((decimal)result.WinningTradeCount / closedCount) * 100m;
                var dailyPnl = BuildDailyPnlSummary(result);
                var directionPnl = BuildDirectionPnlSummary(result);

                return new StrategyDiagnosticReport(
                    strategy.StrategyId,
                    strategy.StrategyName,
                    evaluatedBarCount,
                    result.CandidateTradeCount,
                    result.AcceptedTradeCount,
                    Decimal.Round(winRatePct, 4),
                    Decimal.Round(averageWin, 4),
                    Decimal.Round(averageLoss, 4),
                    Decimal.Round(realizedRewardRiskRatio, 4),
                    dailyPnl,
                    directionPnl,
                    exitReasonCounts,
                    rejectionCounts
                        .OrderByDescending(x => x.Value)
                        .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase),
                    rejectionExamples
                        .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase),
                    BuildDiagnosticSuggestions(result, rejectionCounts, exitReasonCounts, realizedRewardRiskRatio, winRatePct),
                    result.ExecutionFailures?.Count ?? 0,
                    result.EconomicResultsComplete);
            })
            .ToArray();
    }

    private static IReadOnlyList<DirectionPnlSummary> BuildDirectionPnlSummary(StrategyBacktestResult result)
    {
        return result.CompletedTrades
            .GroupBy(trade => String.IsNullOrWhiteSpace(trade.Direction) ? "long" : trade.Direction, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var trades = group.ToArray();
                return new DirectionPnlSummary(
                    group.Key,
                    trades.Length,
                    trades.Count(trade => trade.NetProfit > 0),
                    trades.Count(trade => trade.NetProfit < 0),
                    Decimal.Round(trades.Sum(trade => trade.NetProfit), 4),
                    Decimal.Round(trades.Average(trade => trade.NetProfit), 4),
                    Decimal.Round(trades.Max(trade => trade.NetProfit), 4),
                    Decimal.Round(trades.Min(trade => trade.NetProfit), 4));
            })
            .OrderByDescending(summary => summary.NetProfit)
            .ToArray();
    }

    private static DailyPnlSummary BuildDailyPnlSummary(StrategyBacktestResult result)
    {
        var profitByDay = result.CompletedTrades
            .GroupBy(trade => ToExchangeDate(trade.ExitTimestamp, "America/New_York"))
            .Select(group => new
            {
                Day = group.Key,
                NetProfit = group.Sum(trade => trade.NetProfit)
            })
            .OrderBy(x => x.Day)
            .ToArray();

        var activeDayCount = profitByDay.Length;
        var winningDayCount = profitByDay.Count(x => x.NetProfit > 0);
        var losingDayCount = profitByDay.Count(x => x.NetProfit < 0);
        var averagePerTradingDay = result.TradingDayCount <= 0
            ? 0m
            : result.NetProfit / result.TradingDayCount;
        var averagePerActiveDay = activeDayCount == 0
            ? 0m
            : profitByDay.Average(x => x.NetProfit);
        var bestDay = profitByDay.OrderByDescending(x => x.NetProfit).FirstOrDefault();
        var worstDay = profitByDay.OrderBy(x => x.NetProfit).FirstOrDefault();

        return new DailyPnlSummary(
            result.TradingDayCount,
            activeDayCount,
            winningDayCount,
            losingDayCount,
            Decimal.Round(result.NetProfit, 4),
            Decimal.Round(averagePerTradingDay, 4),
            Decimal.Round(averagePerActiveDay, 4),
            Decimal.Round(bestDay?.NetProfit ?? 0m, 4),
            bestDay?.Day,
            Decimal.Round(worstDay?.NetProfit ?? 0m, 4),
            worstDay?.Day);
    }

    private static IReadOnlyList<string> BuildDiagnosticSuggestions(
        StrategyBacktestResult result,
        IReadOnlyDictionary<string, int> rejectionCounts,
        IReadOnlyDictionary<string, int> exitReasonCounts,
        decimal realizedRewardRiskRatio,
        decimal winRatePct)
    {
        var suggestions = new List<string>();
        if (!result.EconomicResultsComplete)
        {
            suggestions.Add(
                $"Economic analysis is unavailable because {result.ExecutionFailures?.Count ?? 0} execution(s) ended with unresolved exposure.");
            return suggestions;
        }

        var closedCount = result.PortfolioState?.ClosedTradeCount ?? result.AcceptedTradeCount;
        if (result.AcceptedTradeCount == 0)
        {
            if (rejectionCounts.Count == 0)
            {
                suggestions.Add("No evaluated bars were available for this strategy timeframe. Check market_data.download_timeframes, market_data.derive_from, and selected strategy timeframes.");
                return suggestions;
            }

            var top = rejectionCounts.OrderByDescending(x => x.Value).First();
            suggestions.Add($"No trades executed. Top blocker was {top.Key} ({top.Value} bars).");
            if (top.Key.Contains("setup_", StringComparison.OrdinalIgnoreCase))
            {
                suggestions.Add("Review setup_type-specific filters; the setup may be too strict for this ticker universe and window.");
            }

            if (top.Key.StartsWith("confluence_", StringComparison.OrdinalIgnoreCase))
            {
                suggestions.Add("Strategy confluence gate rejected most bars. Consider testing with a looser confluence EMA, different confluence timeframe, or disabling confluence for this strategy version.");
            }

            if (top.Key.Equals("relative_volume_below_minimum", StringComparison.OrdinalIgnoreCase))
            {
                suggestions.Add("Volume filter rejected most bars. Consider lowering min_volume_spike or using a session-relative volume window.");
            }

            return suggestions;
        }

        if (closedCount == 0)
        {
            suggestions.Add("Orders were admitted, but no position has completed its exit. Open holdings and pending orders are reported separately.");
            return suggestions;
        }

        if (realizedRewardRiskRatio < 1m && winRatePct < 50m)
        {
            suggestions.Add("Average loss exceeds average win with sub-50% win rate. Attribute actual exit causes and costs before testing a separately frozen variant.");
        }

        if (exitReasonCounts.TryGetValue("stop_loss", out var stopLossCount) &&
            stopLossCount > closedCount / 2m)
        {
            suggestions.Add("More than half of trades hit stop loss. Consider widening stop_atr_multiple or adding stronger trend/setup confirmation.");
        }

        if (exitReasonCounts.TryGetValue("max_hold", out var maxHoldCount) &&
            maxHoldCount > closedCount * 0.4m)
        {
            suggestions.Add("Many trades are timing out at max_hold. Consider tightening entries, extending max_hold_hours, or adding technical exits.");
        }

        if (result.TotalReturnPct > 0 && result.MaxDrawdownPct <= 2m)
        {
            suggestions.Add(result.PortfolioState is null
                ? "Positive realized net return. Drawdown here uses closed trades only; measure marked-to-market equity and broader sample stability before drawing risk conclusions."
                : "Positive source-session equity return. The reported close drawdown does not measure intraday losses; a broader independent sample remains necessary.");
        }

        if (suggestions.Count == 0)
        {
            suggestions.Add("No obvious single blocker. Review ticker universe, sample length, and walk-forward stability.");
        }

        return suggestions;
    }

    private static IReadOnlyList<BacktestTrade> BuildPortfolioTrades(
        PortfolioConfig portfolio,
        StrategyDefinition strategy,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        UniverseMembership? universeMembership = null,
        RegimeCalendar? regimeCalendar = null)
    {
        return BuildPortfolioTradesWithAudit(
            portfolio,
            strategy,
            candidates,
            universeMembership,
            regimeCalendar).Trades;
    }

    // Replay a single strategy using the same chronological book and optional account-loss policy as the unified result.
    private static PortfolioBuildOutcome BuildPortfolioTradesWithAudit(
        PortfolioConfig portfolio,
        StrategyDefinition strategy,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        UniverseMembership? universeMembership = null,
        RegimeCalendar? regimeCalendar = null,
        IReadOnlyCollection<OhlcvBar>? marketBars = null,
        NativeDailyAccountingContext? accounting = null,
        BacktestAccountLossInputs? accountLoss = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
    {
        return BuildPortfolioTradesCore(
            portfolio,
            candidates,
            _ => strategy,
            universeMembership,
            _ => regimeCalendar,
            marketBars ?? BuildSyntheticExecutionBars(candidates, _ => strategy), accounting: accounting, accountLoss: accountLoss,
            confirmedQuietIntervals: confirmedQuietIntervals);
    }

    private static IReadOnlyList<BacktestTrade> BuildUnifiedPortfolioTrades(
        PortfolioConfig portfolio,
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        UniverseMembership? universeMembership = null,
        IReadOnlyDictionary<string, RegimeCalendar>? regimeCalendars = null)
    {
        return BuildUnifiedPortfolioTradesWithAudit(
            portfolio,
            strategies,
            candidates,
            universeMembership,
            regimeCalendars).Trades;
    }

    // Pool all strategies in one account and preserve the enabled loss policy across their common admission order.
    private static PortfolioBuildOutcome BuildUnifiedPortfolioTradesWithAudit(
        PortfolioConfig portfolio,
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        UniverseMembership? universeMembership = null,
        IReadOnlyDictionary<string, RegimeCalendar>? regimeCalendars = null,
        IReadOnlyCollection<OhlcvBar>? marketBars = null,
        IExecutionEventSink? executionEvidence = null,
        NativeDailyAccountingContext? accounting = null,
        BacktestAccountLossInputs? accountLoss = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
    {
        var strategiesById = strategies.ToDictionary(
            strategy => strategy.StrategyId,
            StringComparer.Ordinal);
        return BuildPortfolioTradesCore(
            portfolio,
            candidates,
            candidate => strategiesById.TryGetValue(candidate.StrategyId, out var strategy)
                ? strategy
                : throw new InvalidOperationException(
                    $"Candidate references unknown strategy ID '{candidate.StrategyId}'."),
            universeMembership,
            strategy => regimeCalendars is not null &&
                regimeCalendars.TryGetValue(strategy.StrategyId, out var calendar)
                    ? calendar
                    : null,
            marketBars ?? BuildSyntheticExecutionBars(
                candidates,
                candidate => strategiesById.TryGetValue(candidate.StrategyId, out var strategy)
                    ? strategy
                    : throw new InvalidOperationException(
                        $"Candidate references unknown strategy ID '{candidate.StrategyId}'.")),
            executionEvidence, accounting, accountLoss, confirmedQuietIntervals);
    }

    // Advance the actual portfolio to each admission time, then apply the calendar-backed loss gate before reserving capital.
    private static PortfolioBuildOutcome BuildPortfolioTradesCore(
        PortfolioConfig portfolio,
        IReadOnlyList<BacktestCandidateTrade> candidates,
        Func<BacktestCandidateTrade, StrategyDefinition> resolveStrategy,
        UniverseMembership? universeMembership,
        Func<StrategyDefinition, RegimeCalendar?> resolveRegimeCalendar,
        IReadOnlyCollection<OhlcvBar> marketBars,
        IExecutionEventSink? executionEvidence = null,
        NativeDailyAccountingContext? accounting = null,
        BacktestAccountLossInputs? accountLoss = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
    {
        var admissionAudit = new PortfolioAdmissionAudit();
        var holdingRules = accounting is { ResearchScreenHoldingRules: true }
            ? new HoldingDataRules(NativeDailySessionLedger.ResolveSessions(accounting), accounting.SplitExDates) { Schedules = accounting.Sessions }
            : null;
        using var execution = new ChronologicalBacktestExecutionCoordinator(
            portfolio, marketBars, executionEvidence: executionEvidence, holdingRules: holdingRules,
            decisionHour: DecisionHourInputs(candidates, accounting), fillSchedules: accounting?.Sessions, accountLoss: accountLoss,
            marketTimeIndex: marketBars as IExecutionMarketTimeIndex, confirmedQuietIntervals: confirmedQuietIntervals);
        var sessionAdmittedEntries = new Dictionary<DateOnly, int>();

        foreach (var entryGroup in candidates
                     .OrderBy(candidate => candidate.EntryTimestamp.ToUniversalTime())
                     .ThenByDescending(candidate => candidate.SelectionScore)
                     .ThenBy(candidate => candidate.Ticker, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(candidate => candidate.StrategyId, StringComparer.Ordinal)
                     .ThenBy(candidate => candidate.Direction, StringComparer.Ordinal)
                     .ThenBy(candidate => candidate.StopLossPrice)
                     .ThenBy(candidate => candidate.TakeProfitPrice)
                     .ThenBy(candidate => candidate.ExitTimestamp)
                     .ThenBy(candidate => candidate.CandidateId, StringComparer.Ordinal)
                     .GroupBy(candidate => candidate.EntryTimestamp.ToUniversalTime()))
        {
            execution.AdvanceThrough(entryGroup.Key);
            if (execution.AccountLossRefusalAt(entryGroup.Key) is { } lossRefusal)
            {
                foreach (var candidate in entryGroup)
                    admissionAudit.Reject(candidate, lossRefusal.Code, lossRefusal.Detail);
                if (execution.Failures.Count > 0) break;
                continue;
            }
            if (execution.Failures.Count > 0) break;
            foreach (var candidate in entryGroup)
            {
                var strategy = resolveStrategy(candidate);
                var regimeCalendar = resolveRegimeCalendar(strategy);
                // Membership follows the stock's actual New York entry session.
                if (universeMembership is not null && !universeMembership.IsMemberAt(candidate.Ticker, candidate.EntryTimestamp))
                {
                    admissionAudit.Reject(candidate, "universe_membership_missing");
                    continue;
                }

                // Layer-2 regime gate: evaluate benchmark, optional Nasdaq home-market, and optional VIX sizing once per entry.
                var regimeDecision = regimeCalendar is null
                    ? RegimeEntryDecision.Allowed
                    : regimeCalendar.EntryDecisionFor(candidate.EntryTimestamp, candidate.Ticker);
                if (regimeDecision.Rejection is { } regimeRejection)
                {
                    admissionAudit.Reject(candidate, regimeRejection);
                    continue;
                }

                // A decision-hour entry on the eve of a split would be sold at once by the split rule; it is not admitted.
                if (candidate.FillTimeframe is not null && holdingRules is not null && NextSessionIsExDate(candidate, holdingRules))
                {
                    admissionAudit.Reject(candidate, SplitEveEntryRefusedReason);
                    continue;
                }

                var completedTrades = execution.CompletedTrades;
                var equity = portfolio.StartingCapital + completedTrades.Sum(trade => trade.NetProfit);
                var activePositions = execution.ActiveExecutions;

                if (portfolio.PreventOverlappingTickerPositions &&
                    activePositions.Any(position => position.Ticker.Equals(candidate.Ticker, StringComparison.OrdinalIgnoreCase)))
                {
                    admissionAudit.Reject(candidate, "overlapping_ticker_position");
                    continue;
                }

                var capacity = MeasureAdmissionCapacity(portfolio, equity, activePositions, entryGroup.Key);
                if (capacity.HeldCount >= portfolio.MaxConcurrentPositions)
                {
                    admissionAudit.Reject(
                        candidate,
                        "max_concurrent_positions_reached",
                        $"Actual: {capacity.HeldCount}, Allowed: {portfolio.MaxConcurrentPositions}");
                    continue;
                }

                DateOnly? entrySessionDate = null;
                if (portfolio.MaxNewEntriesPerSession is { } maxEntriesPerSession)
                {
                    entrySessionDate = ToExchangeDate(candidate.EntryTimestamp, "America/New_York");
                    var sessionEntries = sessionAdmittedEntries.GetValueOrDefault(entrySessionDate.Value);
                    if (sessionEntries >= maxEntriesPerSession)
                    {
                        admissionAudit.Reject(
                            candidate,
                            "max_new_entries_per_session_reached",
                            $"SessionEntries: {sessionEntries}, Allowed: {maxEntriesPerSession}");
                        continue;
                    }
                }

                var requestedNotional = Math.Min(capacity.SlotValue, capacity.AvailableValue);
                var side = candidate.Direction.Equals("short", StringComparison.OrdinalIgnoreCase)
                    ? PlannedOrderSide.Short
                    : PlannedOrderSide.Long;
                var planningRequest = new OrderPlanningRequest(
                    candidate.Ticker,
                    side,
                    capacity.SizingEquity,
                    candidate.PlanningReferencePrice ?? candidate.EntryPrice,
                    candidate.InitialStopKind.Equals(ExitRules.NoStop, StringComparison.OrdinalIgnoreCase)
                        ? PlannedStopRequest.NoStop()
                        : PlannedStopRequest.FromResolvedPrice(
                            candidate.InitialStopKind.Equals("atr", StringComparison.OrdinalIgnoreCase)
                                ? PlannedStopKind.Atr
                                : PlannedStopKind.Structural,
                            candidate.StopLossPrice),
                    new OrderPlanningRiskLimits(
                        portfolio.AccountRiskBudgetPct,
                        portfolio.MaxPositionNotionalPct,
                        // VIX sizing: half risk between the thresholds, full risk otherwise (evaluated once above).
                        regimeDecision.RiskScale),
                    new EstimatedOrderExecutionCosts(
                        SlippageBps: 0m,
                        FixedEntryFee: portfolio.FixedBuyFee,
                        FixedExitFee: portfolio.FixedSellFee),
                    requestedNotional);
                var orderPlan = new SharedOrderRiskPlanner().Plan(planningRequest);
                if (!orderPlan.IsAccepted || orderPlan.Order is null)
                {
                    admissionAudit.Reject(
                        candidate,
                        $"order_plan_{ToSnakeCase(orderPlan.Rejection?.Code.ToString() ?? "unknown")}",
                        orderPlan.Rejection?.Reason);
                    continue;
                }

                if (!execution.TrySchedule(
                        new ChronologicalExecutionPlan(candidate, strategy, orderPlan.Order.Quantity),
                        out var executionRejection))
                {
                    admissionAudit.Reject(candidate, executionRejection ?? "execution_schedule_rejected");
                    continue;
                }

                if (entrySessionDate is { } admittedSessionDate)
                {
                    sessionAdmittedEntries[admittedSessionDate] = sessionAdmittedEntries.GetValueOrDefault(admittedSessionDate) + 1;
                }
            }
        }

        execution.Complete(accounting?.AllowOpenAtCutoff == true ? accounting.CutoffUtc : null);
        RequireMatchingProgressExitFillBasis(candidates, resolveStrategy, execution.PortfolioFills);
        // Native failed executions are already admitted orders, and remain separate from admission rejections.
        foreach (var failure in accounting is null ? execution.Failures : Array.Empty<BacktestExecutionFailure>())
        {
            admissionAudit.Reject(
                failure.Ticker,
                failure.StrategyName,
                failure.EntryTimestamp,
                failure.Reason,
                $"Candidate: {failure.CandidateId}, Open signed quantity: {failure.OpenSignedQuantity}");
        }

        return new PortfolioBuildOutcome(
            execution.CompletedTrades
                .OrderBy(trade => trade.EntryTimestamp)
                .ThenBy(trade => trade.Ticker, StringComparer.OrdinalIgnoreCase)
                .ThenBy(trade => trade.StrategyName, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            admissionAudit,
            execution.Failures)
        {
            AccountLoss = execution.AccountLossSummary,
            State = accounting is null ? null
                : BuildNativePortfolioState(portfolio.StartingCapital, execution, marketBars, accounting),
            DecisionHourCounts = execution.DecisionHourCounts
                .Append(new(SplitEveEntryRefusedReason, admissionAudit.RejectionCounts.GetValueOrDefault("portfolio_" + SplitEveEntryRefusedReason)))
                .Where(pair => pair.Value > 0)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
        };
    }

    // A precomputed progress exit is credible only when its assumed entry price and session match every actual portfolio
    // entry fill. Reject the result before publishing whenever later fills or quantity-based costs changed that basis.
    internal static void RequireMatchingProgressExitFillBasis(IReadOnlyCollection<BacktestCandidateTrade> candidates,
        Func<BacktestCandidateTrade, StrategyDefinition> resolveStrategy, IReadOnlyList<BacktestPortfolioFill> fills)
    {
        var progressCandidates = candidates.Where(candidate => TechnicalExecutionEngine.UsesOriginalRiskForProgress(resolveStrategy(candidate)))
            .ToDictionary(candidate => candidate.CandidateId, StringComparer.Ordinal);
        foreach (var fill in fills)
        {
            if (!fill.IsEntry || !progressCandidates.TryGetValue(fill.CandidateId, out var candidate)) continue;
            var session = ToExchangeDate(candidate.EntryTimestamp, resolveStrategy(candidate).Session.ExchangeTimezone);
            if (fill.Price != candidate.EntryPrice || fill.SourceSessionDate != session)
                throw new InvalidDataException($"Progress exit for {candidate.Ticker} candidate {candidate.CandidateId} assumed {candidate.EntryPrice} on {session}; portfolio entry filled at {fill.Price} on {fill.SourceSessionDate}. Actual fill-dependent exits cannot be published from this candidate.");
        }
    }

    /// <summary>Admission refusal of a decision-hour entry whose next trading session is a split ex-date of the stock.</summary>
    internal const string SplitEveEntryRefusedReason = "split_ex_date_next_session";

    // The decision-hour inputs of a native book (session schedules and the symbols of sub-daily-fill candidates), or null
    // when no candidate fills on sub-daily bars, so every other book is built exactly as before.
    private static DecisionHourExecution? DecisionHourInputs(IReadOnlyList<BacktestCandidateTrade> candidates, NativeDailyAccountingContext? accounting)
    {
        var symbols = candidates.Where(candidate => candidate.FillTimeframe is not null)
            .Select(candidate => candidate.Ticker.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        if (symbols.Count == 0) return null;
        return new DecisionHourExecution(accounting?.Sessions
            ?? throw new InvalidDataException("Decision-hour fills need the native daily book's session schedules."), symbols);
    }

    // True when the trading session after the candidate's New York entry session is a split ex-date of its stock.
    private static bool NextSessionIsExDate(BacktestCandidateTrade candidate, HoldingDataRules rules)
    {
        var entrySession = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(candidate.EntryTimestamp,
            TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).DateTime);
        var next = rules.Sessions.FirstOrDefault(session => session > entrySession);
        return next != default && rules.SplitExDates.Contains((candidate.Ticker.Trim().ToUpperInvariant(), next));
    }

    // An execution failure cannot be turned into apparently complete later monthly marks.
    private static BacktestPortfolioState BuildNativePortfolioState(decimal capital,
        ChronologicalBacktestExecutionCoordinator execution, IReadOnlyCollection<OhlcvBar> bars,
        NativeDailyAccountingContext accounting)
    {
        var snapshot = execution.Snapshot(accounting.CutoffUtc);
        if (accounting.ExecutionUnavailableFromSession is { } missingWork)
            snapshot = NativeDailySessionLedger.MarkUnavailableFrom(snapshot, missingWork,
                "Selected work items failed; admissions and executions cannot be established.");
        var state = NativeDailySessionLedger.Analyze(capital, snapshot, bars, accounting);
        if (execution.Failures.Count == 0) return NativeDailyCashCheck.Apply(state, accounting);
        var first = execution.Failures.Min(f => ToExchangeDate(f.EntryTimestamp, "America/New_York"));
        return NativeDailyCashCheck.Apply(NativeDailySessionLedger.MarkUnavailableFrom(state, first,
            "Required execution evidence is unavailable from an admitted candidate's entry session."), accounting);
    }

    private static IReadOnlyCollection<OhlcvBar> BuildSyntheticExecutionBars(
        IReadOnlyCollection<BacktestCandidateTrade> candidates,
        Func<BacktestCandidateTrade, StrategyDefinition> resolveStrategy)
    {
        const decimal unconstrainedSyntheticVolume = 1_000_000_000m;
        return candidates
            .SelectMany(candidate =>
            {
                var timeframe = resolveStrategy(candidate).Execution.Timeframe;
                var entryVolume = candidate.EntryLiquidityEvidenceVolume > 0m
                    ? candidate.EntryLiquidityEvidenceVolume
                    : unconstrainedSyntheticVolume;
                return new[]
                {
                    new OhlcvBar(
                        candidate.Ticker,
                        candidate.EntryTimestamp.ToUniversalTime(),
                        timeframe,
                        candidate.EntryPrice,
                        candidate.EntryPrice,
                        candidate.EntryPrice,
                        candidate.EntryPrice,
                        entryVolume),
                    new OhlcvBar(
                        candidate.Ticker,
                        candidate.ExitTimestamp?.ToUniversalTime() ?? throw new InvalidDataException("Synthetic fixture bars require a declared exit."),
                        timeframe,
                        candidate.ExitPrice ?? throw new InvalidDataException("Synthetic fixture exit price is missing."),
                        candidate.ExitPrice.Value,
                        candidate.ExitPrice.Value,
                        candidate.ExitPrice.Value,
                        unconstrainedSyntheticVolume)
                };
            })
            .ToArray();
    }

    private static string ToSnakeCase(string value)
    {
        if (String.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var result = new System.Text.StringBuilder(value.Length + 8);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (Char.IsUpper(character) && index > 0)
            {
                result.Append('_');
            }

            result.Append(Char.ToLowerInvariant(character));
        }

        return result.ToString();
    }

    // Report drawdown on supported session closes without reclassifying open holdings as closed trades.
    private static decimal CalculateCloseDrawdown(decimal startingCapital, BacktestPortfolioState state)
    {
        var high = startingCapital; var drawdown = 0m;
        foreach (var observation in state.Sessions.TakeWhile(s => s.Equity is not null))
        {
            var equity = observation.Equity!.Value; high = Math.Max(high, equity);
            if (high > 0) drawdown = Math.Max(drawdown, (high - equity) / high * 100m);
        }
        return drawdown;
    }

    /// <summary>Computes peak-to-trough realized drawdown percentage using the exact publication exit-timestamp ordering so backtest metrics reconcile with manifest verification on equal-exit ties.</summary>
    internal static decimal CalculateMaxDrawdown(decimal startingCapital, IReadOnlyList<BacktestTrade> completedTrades)
    {
        var equity = startingCapital;
        var highWaterMark = startingCapital;
        var maxDrawdown = 0m;

        foreach (var trade in OrderCompletedTradesForPublication(completedTrades))
        {
            equity += trade.NetProfit;
            highWaterMark = Math.Max(highWaterMark, equity);
            if (highWaterMark > 0)
            {
                maxDrawdown = Math.Max(maxDrawdown, ((highWaterMark - equity) / highWaterMark) * 100m);
            }
        }

        return maxDrawdown;
    }

    private static DailyReturnMetrics CalculateDailyMetrics(
        decimal startingCapital,
        StrategyDefinition strategy,
        IReadOnlyList<BacktestTrade> completedTrades,
        IReadOnlyCollection<OhlcvBar> allBars)
    {
        var tradingDays = ExecutionCandleSpool.SelectFrames(allBars, [strategy.Execution.Timeframe])
            .Select(bar => ToExchangeDate(bar.Timestamp, strategy.Session.ExchangeTimezone))
            .Distinct()
            .OrderBy(day => day)
            .ToArray();

        if (tradingDays.Length == 0 && completedTrades.Count > 0)
        {
            tradingDays = completedTrades
                .Select(trade => ToExchangeDate(trade.ExitTimestamp, strategy.Session.ExchangeTimezone))
                .Distinct()
                .OrderBy(day => day)
                .ToArray();
        }

        if (startingCapital <= 0 || tradingDays.Length == 0)
        {
            return new DailyReturnMetrics(0, tradingDays.Length);
        }

        var profitByDay = completedTrades
            .GroupBy(trade => ToExchangeDate(trade.ExitTimestamp, strategy.Session.ExchangeTimezone))
            .ToDictionary(group => group.Key, group => group.Sum(trade => trade.NetProfit));
        var averageDailyReturnPct = tradingDays
            .Select(day => profitByDay.TryGetValue(day, out var netProfit) ? (netProfit / startingCapital) * 100m : 0m)
            .Average();

        return new DailyReturnMetrics(Decimal.Round(averageDailyReturnPct, 4), tradingDays.Length);
    }

    private static DateOnly ToExchangeDate(DateTimeOffset timestamp, string timezoneId)
    {
        var zone = ResolveTimezone(timezoneId);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, zone).DateTime);
    }

    private static TimeZoneInfo ResolveTimezone(string timezoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
        }
        catch (TimeZoneNotFoundException) when (timezoneId.Equals("America/New_York", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }
}

internal sealed record PortfolioBuildOutcome(
    IReadOnlyList<BacktestTrade> Trades,
    PortfolioAdmissionAudit AdmissionAudit,
    IReadOnlyList<BacktestExecutionFailure> ExecutionFailures)
{
    public EventPortfolioReplayOutcome? EventReplay { get; init; }
    public BacktestPortfolioState? State { get; init; }
    public BacktestAccountLossBookSummary? AccountLoss { get; init; }

    // Decision-hour execution counts (resting-order touches, fill-bar exits, cancelled remainders, ex-date-eve refusals).
    public IReadOnlyDictionary<string, int> DecisionHourCounts { get; init; } = new Dictionary<string, int>();
}

internal sealed class PortfolioAdmissionAudit
{
    private readonly Dictionary<string, int> _rejectionCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _rejectionExamples = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, int> RejectionCounts => _rejectionCounts;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> RejectionExamples =>
        _rejectionExamples.ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlyList<string>)entry.Value,
            StringComparer.OrdinalIgnoreCase);

    public void Reject(BacktestCandidateTrade candidate, string reason, string? detail = null)
        => Reject(candidate.Ticker, candidate.StrategyName, candidate.EntryTimestamp, reason, detail);

    public void Reject(
        string ticker,
        string strategyName,
        DateTimeOffset entryTimestamp,
        string reason,
        string? detail = null)
    {
        var normalizedReason = $"portfolio_{reason.Trim().ToLowerInvariant()}";
        _rejectionCounts[normalizedReason] = _rejectionCounts.TryGetValue(normalizedReason, out var count)
            ? count + 1
            : 1;

        if (!_rejectionExamples.TryGetValue(normalizedReason, out var examples))
        {
            examples = [];
            _rejectionExamples[normalizedReason] = examples;
        }

        if (examples.Count >= 5)
        {
            return;
        }

        var explanation =
            $"{normalizedReason} (Ticker: {ticker}, Strategy: {strategyName}, " +
            $"Entry: {entryTimestamp:O}" +
            (String.IsNullOrWhiteSpace(detail) ? ")" : $", Detail: {detail})");
        if (!examples.Contains(explanation, StringComparer.OrdinalIgnoreCase))
        {
            examples.Add(explanation);
        }
    }
}
