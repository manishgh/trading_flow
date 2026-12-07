using Microsoft.Extensions.Logging;
using TradingFlow.Data.Earnings;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Earnings;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

// Backtest earnings-schedule loading, point-in-time entry/exit checks, and honest coverage diagnostics.
public sealed partial class BacktestRunner
{
    private IEarningsScheduleLookup? _earningsScheduleLookup;
    private BacktestEarningsDiagnosticsTracker? _earningsDiagnosticsTracker;

    // Loads the optional read-only earnings schedule once per run when at least one strategy configures earnings rules.
    private void InitializeBacktestEarningsSupport(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies)
    {
        if (!strategies.Any(EarningsProximityCalculator.StrategyUsesEarningsRules))
        {
            _earningsScheduleLookup = null;
            _earningsDiagnosticsTracker = null;
            return;
        }

        _earningsScheduleLookup = !String.IsNullOrWhiteSpace(run.News.EarningsCalendarPath)
            ? FileEarningsScheduleLookup.Load(run.News.EarningsCalendarPath)
            : null;
        _earningsDiagnosticsTracker = new BacktestEarningsDiagnosticsTracker(_earningsScheduleLookup?.Coverage);
    }

    // Resolves point-in-time upcoming earnings context for a backtest signal using the shared entry decision clock
    // (completed daily bar D's exchange date and regular close UTC for daily next-open strategies; decisionTime for
    // intraday strategies) and updates schedule coverage counters once per setup bar (recordCoverage = true).
    private StrategyEarningsContext? ResolveBacktestEarningsContext(
        StrategyDefinition strategy,
        string ticker,
        DateTimeOffset barTimestamp,
        DateTimeOffset evaluationUtc,
        bool recordCoverage)
    {
        if (!EarningsProximityCalculator.StrategyUsesEarningsRules(strategy))
        {
            return null;
        }

        var (decisionDate, asOfUtc) = EarningsProximityCalculator.ResolveEntryDecisionClock(
            strategy,
            barTimestamp,
            evaluationUtc,
            candidateSessionSchedules,
            isLive: false);
        var lookupEndDate = EarningsProximityCalculator.ResolveLookupEndDate(
            decisionDate,
            strategy.EntryRules.ExcludeDaysBeforeEarnings,
            strategy.ExitRules.ExitBeforeEarningsClose);
        var coverage = _earningsScheduleLookup?.Coverage;
        var hasCoverage = coverage is { } cov &&
            decisionDate >= cov.MinReportDateExchange &&
            decisionDate <= cov.MaxReportDateExchange;
        if (recordCoverage)
        {
            _earningsDiagnosticsTracker?.RecordSignalEvaluation(hasCoverage);
        }

        var events = _earningsScheduleLookup?.GetKnownUpcomingEarnings(ticker, asOfUtc, decisionDate, lookupEndDate)
            ?? Array.Empty<EarningsScheduleEntry>();
        var proximity = EarningsProximityCalculator.FindNearestKnownUpcoming(
            decisionDate,
            asOfUtc,
            events,
            candidateSessionSchedules);
        return new StrategyEarningsContext(
            proximity?.TradingSessionsAway,
            proximity?.ReportDateExchange,
            proximity?.ReleaseWindow,
            ScheduleUnavailable: false);
    }

    // Increments the blocked-entry counter when a setup was rejected by the pre-earnings entry blackout rule.
    private void RecordBacktestEarningsEntryBlocked(string? rejectionReason)
    {
        if (rejectionReason is not null &&
            rejectionReason.StartsWith("upcoming_earnings_blackout", StringComparison.OrdinalIgnoreCase))
        {
            _earningsDiagnosticsTracker?.RecordEntryBlocked();
        }
    }

    // Checks whether a completed daily bar must schedule a next-open pre_earnings_exit using strictly causal schedule rows.
    private string? GetBacktestPreEarningsExitReason(StrategyDefinition strategy, string _, OhlcvBar bar) =>
        TechnicalExecutionEngine.GetCompletedBarPreEarningsExitReason(
            strategy,
            bar,
            _earningsScheduleLookup,
            fillAtNextOpen: true,
            candidateSessionSchedules);

    // Increments the pre-earnings exit counter when a candidate schedules pre_earnings_exit.
    private void RecordBacktestPreEarningsExit() => _earningsDiagnosticsTracker?.RecordPreEarningsExit();

    // Finalizes EarningsScheduleDiagnostics (null when no strategy uses earnings rules) and logs an explicit warning
    // whenever any signal fell outside the loaded earnings schedule's date coverage.
    private EarningsScheduleDiagnostics? BuildAndLogBacktestEarningsDiagnostics(BacktestRunConfig run)
    {
        if (_earningsDiagnosticsTracker is null)
        {
            return null;
        }

        var diagnostics = _earningsDiagnosticsTracker.Build();
        if (diagnostics.SignalsWithoutScheduleCoverage > 0)
        {
            _logger.LogWarning(
                "Backtest {RunName} evaluated {SignalsWithoutCoverage} signal(s) outside earnings schedule coverage " +
                "(WithCoverage={SignalsWithCoverage}, CoverageStart={CoverageStart}, CoverageEnd={CoverageEnd}, " +
                "EntriesBlocked={EntriesBlocked}, PreEarningsExits={PreEarningsExits}, CalendarConfigured={CalendarConfigured}).",
                run.RunName,
                diagnostics.SignalsWithoutScheduleCoverage,
                diagnostics.SignalsEvaluatedWithCoverage,
                diagnostics.CoverageStartDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "none",
                diagnostics.CoverageEndDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "none",
                diagnostics.EntriesBlockedByEarnings,
                diagnostics.ExitsTriggeredBeforeEarnings,
                !String.IsNullOrWhiteSpace(run.News.EarningsCalendarPath));
        }

        return diagnostics;
    }

    // Thread-safe atomic accumulator for backtest earnings schedule diagnostics across parallel work items.
    private sealed class BacktestEarningsDiagnosticsTracker(EarningsScheduleCoverage? coverage)
    {
        private int _signalsWithCoverage;
        private int _signalsWithoutCoverage;
        private int _entriesBlocked;
        private int _preEarningsExits;

        // Increments covered vs uncovered signal evaluation counters atomically across parallel backtest workers.
        public void RecordSignalEvaluation(bool hasCoverage)
        {
            if (hasCoverage)
            {
                Interlocked.Increment(ref _signalsWithCoverage);
            }
            else
            {
                Interlocked.Increment(ref _signalsWithoutCoverage);
            }
        }

        // Increments the count of candidate setups rejected by pre-earnings blackout or pre-earnings close protection.
        public void RecordEntryBlocked() => Interlocked.Increment(ref _entriesBlocked);

        // Increments the count of open positions scheduled to exit via pre_earnings_exit.
        public void RecordPreEarningsExit() => Interlocked.Increment(ref _preEarningsExits);

        // Snapshots the accumulated diagnostics counters alongside the loaded schedule coverage bounds.
        public EarningsScheduleDiagnostics Build() => new(
            coverage?.MinReportDateExchange,
            coverage?.MaxReportDateExchange,
            Volatile.Read(ref _signalsWithCoverage),
            Volatile.Read(ref _signalsWithoutCoverage),
            Volatile.Read(ref _entriesBlocked),
            Volatile.Read(ref _preEarningsExits));
    }
}
