using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Execution;
using System.Text.Json;

namespace TradingFlow.Backtesting;

/// <summary>
/// Owns one immutable execution book for an entire portfolio replay. Candidate
/// decisions are submitted at their point-in-time entry timestamps; fills then
/// consume the real volume of each chronological market bar exactly once.
/// </summary>
internal sealed partial class ChronologicalBacktestExecutionCoordinator : IDisposable
{
    private readonly PortfolioConfig _portfolio;
    private readonly IDeterministicExecutionSimulator _simulator;
    private readonly IExecutionMarketTimeIndex _marketIndex;
    private readonly IExecutionTimelineCursor _timelineCursor;
    private readonly List<ExecutionTracker> _active = [];
    private readonly List<BacktestTrade> _completed = [];
    private readonly List<BacktestExecutionFailure> _failures = [];
    private readonly List<ExecutionTracker> _scheduled = [];
    private readonly List<BacktestPortfolioFill> _fills = [];
    private readonly Dictionary<string, ExecutionTimelineBar> _lastBarsBySymbol = new(StringComparer.OrdinalIgnoreCase);
    private ExecutionBookState _state = ExecutionBookState.Empty;
    private long _nextCommandSequence;
    private readonly Dictionary<string, long> _sourceSequences = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownIdentities = new(StringComparer.Ordinal);
    private readonly IExecutionEventSink? _executionEvidence;
    private readonly HoldingDataRules? _holdingRules;
    private readonly IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? _fillSchedules;
    private readonly IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? _confirmedQuietIntervals;
    private readonly SampledBacktestAccountLoss? _accountLoss;
    private readonly IEnumerator<AccountLossReplayBoundary>? _lossBoundaries;
    private readonly Func<string, DateTimeOffset, decimal?> _exactLossMark;
    private AccountLossReplayBoundary? _nextLossBoundary;
    private bool _lossExecutionStopped;
    private readonly Dictionary<string, DateOnly> _lastDailySessionBySymbol = new(StringComparer.OrdinalIgnoreCase);
    private int _nextHoldingSession;
    private readonly Dictionary<DateOnly, int> _holdingSessionIndex = [];
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Exit reason of a holding closed at its last real close because its daily bars stopped.</summary>
    public const string DataEndedExitReason = "data_ended_last_close";

    /// <summary>Exit reason of a holding closed at the last close before a split's ex-date.</summary>
    public const string SplitExitReason = "split_exit_before_ex_date";

    // Decision-hour execution (sub-daily fills of daily strategies): session schedules, the unresolved window of each session
    // by (symbol, window start) with its kind, and the published counts of the resting-order and remainder rules.
    private readonly DecisionHourExecution? _decisionHour;
    private readonly Dictionary<(string Symbol, DateTimeOffset Start), string> _windowKinds = [];
    private readonly SortedDictionary<string, int> _decisionHourCounts = new(StringComparer.Ordinal);

    // A verified disk index supplies bounded timeline pages while this one book retains account and order state.
    public ChronologicalBacktestExecutionCoordinator(
        PortfolioConfig portfolio,
        IExecutionMarketTimeIndex marketTimeIndex,
        IDeterministicExecutionSimulator? simulator = null,
        IExecutionEventSink? executionEvidence = null,
        HoldingDataRules? holdingRules = null,
        DecisionHourExecution? decisionHour = null,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? fillSchedules = null,
        BacktestAccountLossInputs? accountLoss = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
        : this(portfolio, Array.Empty<OhlcvBar>(), simulator, executionEvidence, holdingRules,
            decisionHour, fillSchedules, accountLoss, marketTimeIndex, confirmedQuietIntervals)
    {
    }

    /// <summary>Published decision-hour execution counts (gap and first-half-hour touches, fill-bar exits, cancelled remainders).</summary>
    public IReadOnlyDictionary<string, int> DecisionHourCounts => _decisionHourCounts;

    // holdingRules (research-screen daily runs only): the run's trading sessions and split ex-dates, so a holding is closed at
    // its last real close before a split or when its bars never resume; null keeps the original behaviour exactly.
    // decisionHour: the schedules and symbols of decision-hour candidates, whose unresolved windows (DecisionHourDailyBars)
    // join the bar stream for resting orders; null (every other run) adds nothing.
    // Fill schedules are reporting evidence. Account loss uses its own authoritative regular-session boundary stream.
    public ChronologicalBacktestExecutionCoordinator(
        PortfolioConfig portfolio,
        IReadOnlyCollection<OhlcvBar> marketBars,
        IDeterministicExecutionSimulator? simulator = null,
        IExecutionEventSink? executionEvidence = null,
        HoldingDataRules? holdingRules = null,
        DecisionHourExecution? decisionHour = null,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? fillSchedules = null,
        BacktestAccountLossInputs? accountLoss = null,
        IExecutionMarketTimeIndex? marketTimeIndex = null,
        IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>>? confirmedQuietIntervals = null)
    {
        _portfolio = portfolio;
        _simulator = simulator ?? new DeterministicExecutionSimulator();
        _executionEvidence = executionEvidence;
        _holdingRules = holdingRules;
        _decisionHour = decisionHour;
        _fillSchedules = fillSchedules ?? holdingRules?.Schedules ?? decisionHour?.Schedules;
        _confirmedQuietIntervals = confirmedQuietIntervals;
        _exactLossMark = ExactLossMark;
        if (accountLoss?.Settings.Enabled == true)
        {
            if (decisionHour is not null || holdingRules is not null)
                throw new InvalidOperationException("Sampled account loss only supports the five-minute IOC replay book.");
            _accountLoss = new(accountLoss, portfolio.StartingCapital);
            _lossBoundaries = _accountLoss.Boundaries().GetEnumerator();
            MoveLossClock();
        }
        for (var index = 0; index < (holdingRules?.Sessions.Count ?? 0); index++) _holdingSessionIndex[holdingRules!.Sessions[index]] = index;
        _marketIndex = marketTimeIndex ?? new MaterializedMarketTimeIndex(
            marketBars, BuildTimeline(marketBars, UnresolvedWindows(marketBars)), _windowKinds);
        if (holdingRules is { Sessions.Count: > 0 })
            foreach (var pair in _marketIndex.LastDailySessionsThrough(holdingRules.Sessions[^1]))
                _lastDailySessionBySymbol[pair.Key] = pair.Value;
        foreach (var pair in _marketIndex.WindowKinds) _windowKinds[pair.Key] = pair.Value;
        _timelineCursor = _marketIndex.OpenTimeline();
    }

    public IReadOnlyList<BacktestTrade> CompletedTrades => _completed;

    // Exposes observed portfolio fills for checking any precomputed entry-dependent exit against its actual fill basis.
    internal IReadOnlyList<BacktestPortfolioFill> PortfolioFills => _fills;

    public IReadOnlyList<BacktestExecutionFailure> Failures => _failures;

    public BacktestAccountLossBookSummary? AccountLossSummary => _accountLoss?.Summary;

    // Used before reserving capacity and again when the simulator issues the opening IOC.
    public AccountLossReplayRefusal? AccountLossRefusalAt(DateTimeOffset commandUtc) => _accountLoss?.Refusal(commandUtc);

    /// <summary>
    /// The live positions as admission sees them: planned cost, the planned exit (for same-open swaps) and the close of the
    /// latest bar processed since this position's own entry bar (for marked equity); no close yet means none is reported.
    /// </summary>
    public IReadOnlyList<ActiveBacktestExecution> ActiveExecutions => _active
        .Where(tracker => !tracker.IsTerminal)
        .Select(tracker => new ActiveBacktestExecution(
            tracker.Plan.Candidate.Ticker,
            tracker.Plan.Candidate.StrategyName,
            tracker.Plan.Strategy.StrategyId,
            tracker.Plan.Candidate.EntryTimestamp,
            tracker.Plan.RequestedQuantity,
            tracker.Plan.RequestedQuantity * (tracker.Plan.Candidate.PlanningReferencePrice ?? tracker.Plan.Candidate.EntryPrice))
        {
            PlannedExitTimestamp = tracker.Plan.Candidate.ExitTimestamp,
            PlannedExitReason = tracker.Plan.Candidate.ExitReason,
            LastClose = CloseSinceEntry(tracker)
        })
        .ToArray();

    // The latest processed close of the tracker's ticker, only when that bar is its entry bar or later: a fund bought again
    // must never be marked at the close left over from an earlier holding.
    private decimal? CloseSinceEntry(ExecutionTracker tracker) =>
        _lastBarsBySymbol.TryGetValue(NormalizeSymbol(tracker.Plan.Candidate.Ticker), out var last) &&
        last.StartUtc >= tracker.Plan.Candidate.EntryTimestamp.ToUniversalTime()
            ? last.Bar.Close
            : null;

    // Advance every causal five-minute risk boundary when enabled, otherwise keep the original bar-driven replay.
    public void AdvanceThrough(DateTimeOffset timestamp)
    {
        var cutoff = timestamp.ToUniversalTime();
        if (_accountLoss is not null)
        {
            AdvanceLossThrough(cutoff);
            return;
        }
        if (_active.Count == 0)
        {
            _timelineCursor.SkipThrough(cutoff);
            return;
        }

        while (_timelineCursor.TryPeek(out var next) && next.AvailableAtUtc <= cutoff)
        {
            if (_failures.Count > 0) return;
            ForceExitsThrough(next.AvailableAtUtc, inclusive: false);
            _timelineCursor.MoveNext();
            AdvanceBar(next);
        }
        ForceExitsThrough(cutoff, inclusive: true);
    }

    // Admit only an evidenced opening plan; an enabled loss replay also requires the supported IOC timing and direction.
    public bool TrySchedule(ChronologicalExecutionPlan plan, out string? rejectionReason)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (String.IsNullOrWhiteSpace(plan.Candidate.CandidateId))
        {
            rejectionReason = "candidate_id_missing";
            return false;
        }

        var entryTimestamp = plan.Candidate.EntryTimestamp.ToUniversalTime();
        if (_accountLoss is not null)
        {
            if (plan.Candidate.ExecutionReplay?.PolicyId != ExecutionReplayPolicy.DailyRthFiveMinuteV1 ||
                plan.Candidate.Direction != "long" || plan.Strategy.Direction != "long" || plan.Strategy.EntryRules.EnableShort)
                throw new InvalidOperationException("Sampled account loss only supports long-only five-minute IOC execution plans.");
            if (AccountLossRefusalAt(entryTimestamp) is { } refusal)
            {
                rejectionReason = refusal.Code;
                return false;
            }
        }
        if (plan.Candidate.ExitTimestamp < plan.Candidate.EntryTimestamp ||
            (plan.Candidate.ExitTimestamp == plan.Candidate.EntryTimestamp &&
             !(plan.Strategy.ExitRules.CheckProtectiveStopsOnFillDay &&
               plan.Candidate.ExitReason.Equals("stop_loss", StringComparison.OrdinalIgnoreCase))))
        {
            rejectionReason = "same_bar_entry_exit_is_ambiguous";
            return false;
        }

        if (plan.Candidate.ExecutionReplay is { } replay &&
            (replay.PolicyId != ExecutionReplayPolicy.DailyRthFiveMinuteV1 || replay.RequiredSliceStarts.Count == 0 ||
             replay.RequiredSliceStarts[0] != entryTimestamp))
            throw new InvalidOperationException("Unknown or mismatched execution replay policy.");
        if (!HasExecutionBar(plan.Candidate.Ticker, plan.ExecutionTimeframe, entryTimestamp))
        {
            if (plan.Candidate.ExecutionReplay is not null)
                Fail(new ExecutionTracker(plan.Candidate.CandidateId, plan,
                    $"entry-{plan.Candidate.CandidateId}", $"exit-{plan.Candidate.CandidateId}"), "entry_execution_bar_missing");
            rejectionReason = "entry_execution_bar_missing";
            return false;
        }

        var identity = plan.Candidate.CandidateId;
        var slippageBps = Math.Max(0m, plan.Strategy.Execution.SlippageBps);
        var hasMixedExecutionPolicy = _active.Any(tracker =>
            !tracker.IsTerminal &&
            tracker.Plan.Candidate.Ticker.Equals(plan.Candidate.Ticker, StringComparison.OrdinalIgnoreCase) &&
            Math.Max(0m, tracker.Plan.Strategy.Execution.SlippageBps) != slippageBps);
        if (hasMixedExecutionPolicy)
        {
            rejectionReason = "mixed_execution_slippage_policy_requires_separate_run";
            return false;
        }

        var hasMixedTimeframeExposure = _active.Any(tracker =>
            !tracker.IsTerminal &&
            tracker.Plan.Candidate.Ticker.Equals(plan.Candidate.Ticker, StringComparison.OrdinalIgnoreCase) &&
            !tracker.Plan.ExecutionTimeframe.Equals(
                plan.ExecutionTimeframe,
                StringComparison.OrdinalIgnoreCase));
        if (hasMixedTimeframeExposure)
        {
            rejectionReason = "mixed_execution_timeframe_requires_explicit_normalization";
            return false;
        }

        if (_knownIdentities.Contains(identity))
        {
            rejectionReason = "duplicate_execution_candidate";
            return false;
        }

        if (_portfolio.MaxExecutionOrderHistory <= 0 ||
            _knownIdentities.Count >= _portfolio.MaxExecutionOrderHistory)
        {
            throw new InvalidOperationException(
                $"Execution candidates exceed portfolio.max_execution_order_history ({_portfolio.MaxExecutionOrderHistory:N0}).");
        }
        _knownIdentities.Add(identity);

        var tracker = new ExecutionTracker(
            identity,
            plan,
            $"entry-{identity}",
            $"exit-{identity}");
        _active.Add(tracker);
        _scheduled.Add(tracker);
        rejectionReason = null;
        return true;
    }

    // A bounded study can retain known open state; the original unbounded completion still requires liquidation.
    public void Complete(DateTimeOffset? cutoffUtc = null)
    {
        if (_accountLoss is not null)
        {
            AdvanceLossThrough(cutoffUtc ?? DateTimeOffset.MaxValue);
            if (_lossExecutionStopped) return;
            FinalizeIncompleteTrackers(cutoffUtc);
            return;
        }
        if (_active.Count == 0)
        {
            return;
        }

        while (_timelineCursor.TryPeek(out var next))
        {
            if (cutoffUtc is { } cutoff && next.AvailableAtUtc > cutoff) break;
            if (_failures.Count > 0) return;
            ForceExitsThrough(next.AvailableAtUtc, inclusive: false);
            _timelineCursor.MoveNext();
            AdvanceBar(next);
        }
        ForceExitsThrough(DateTimeOffset.MaxValue, inclusive: true);

        FinalizeIncompleteTrackers(cutoffUtc);
    }

    // Preserve unresolved exposure and never report a study as complete without its required exit evidence.
    private void FinalizeIncompleteTrackers(DateTimeOffset? cutoffUtc)
    {
        foreach (var tracker in _active.Where(item => !item.IsTerminal).ToArray())
        {
            if (cutoffUtc is not null && tracker.Plan.Candidate.ExecutionReplay is null) continue;
            // Kept-gap as-traded 5m studies without a precommitted terminal open retain still-open positions at study cutoff.
            if (cutoffUtc is not null &&
                tracker.Plan.Candidate.ExecutionReplay is { TerminalOpenUtc: var terminal } &&
                terminal == DateTimeOffset.MaxValue &&
                tracker.EntryFilledQuantity > 0 &&
                tracker.Plan.Candidate.ExitReason.Equals("open_at_study_end", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            Fail(tracker, tracker.EntryFilledQuantity == 0
                ? "entry_not_filled_before_end_of_data"
                : "exit_not_filled_before_end_of_data");
        }

        _active.RemoveAll(item => item.IsTerminal && !HasWorkingOrders(item));
    }

    // Export the admitted book without mutating or cancelling its still-working orders.
    public BacktestPortfolioState Snapshot(DateTimeOffset cutoffUtc)
    {
        var positions = _scheduled.Where(t => t.EntryFilledQuantity > t.ExitFilledQuantity).Select(t =>
        {
            var candidate = t.Plan.Candidate;
            var quantity = (t.EntryFilledQuantity - t.ExitFilledQuantity) * (t.IsShort ? -1 : 1);
            var basis = t.EntryFilledNotional / t.EntryFilledQuantity;
            _lastBarsBySymbol.TryGetValue(NormalizeSymbol(candidate.Ticker), out var mark);
            return new BacktestOpenPosition(candidate.CandidateId, candidate.StrategyId, candidate.Ticker,
                quantity, basis, mark?.Bar.Close, mark?.AvailableAtUtc,
                mark is null ? null : quantity * (mark.Bar.Close - basis));
        }).ToArray();
        var orders = _state.WorkingOrders.Values.Select(order =>
        {
            var owner = _active.Single(t => t.OwnsOrder(order.Command.ClientOrderId));
            var c = owner.Plan.Candidate;
            var entry = order.Command.ClientOrderId == owner.EntryClientOrderId;
            return new BacktestPendingOrder(c.CandidateId, c.StrategyId, c.Ticker, order.Command.ClientOrderId,
                order.Command.Side.ToString(), order.Command.OrderType.ToString(), order.RemainingQuantity,
                order.FilledQuantity == 0 ? "working" : "partially_filled", entry ? order.RemainingQuantity * c.EntryPrice : 0,
                order.Command.KnownAtUtc);
        }).ToArray();
        var pending = _scheduled.Where(t => !t.IsTerminal && t.EntryFilledQuantity > t.ExitFilledQuantity &&
                t.Plan.Candidate.PendingExitDecision is { } exit && exit.KnownAtUtc <= cutoffUtc)
            .Select(t => DescribePendingExit(t, t.Plan.Candidate.PendingExitDecision!, cutoffUtc)).ToArray();
        var snapshot = new BacktestPortfolioState(NativeDailySessionLedger.ValuationBasis, cutoffUtc.ToUniversalTime(), _scheduled.Count,
            _scheduled.Count(t => t.EntryFilledQuantity > 0), _completed.Count, _fills.ToArray(), positions, orders, pending, [])
        {
            AdmittedOrders = _scheduled.Select(t => new BacktestAdmittedOrder(t.Identity, t.Plan.Candidate.StrategyId,
                t.Plan.Candidate.Ticker, t.Plan.RequestedQuantity, t.Plan.Candidate.EntryPrice,
                t.Plan.Candidate.Direction, t.Plan.Candidate.EntryTimestamp)
                { DecisionStrategyId = t.Plan.Candidate.DecisionStrategyId }).ToArray()
        };
        AppendCutoffEvidence(snapshot);
        return snapshot;
    }

    // Copy the observed conditions only when the admitted position actually reached the decision close.
    private static BacktestPendingExit DescribePendingExit(ExecutionTracker tracker, BacktestPendingExitDecision exit,
        DateTimeOffset cutoffUtc) =>
        new(tracker.Identity, tracker.Plan.Candidate.StrategyId, tracker.Plan.Candidate.Ticker, exit.KnownAtUtc, exit.Reason)
        {
            ExitEvidence = BacktestDecisionTiming.EvidenceWhileHeld(exit.ExitEvidence,
                tracker.EntryTiming?.EconomicTimestampUtc ?? tracker.EntrySourceTimestampUtc, cutoffUtc)
        };

    // Retain actual command state independently of later result projection for artifact reconciliation.
    private void AppendCutoffEvidence(BacktestPortfolioState snapshot)
    {
        var pendingOrders = snapshot.PendingOrders.ToLookup(p => p.CandidateId, StringComparer.Ordinal);
        var pendingExits = snapshot.PendingExits.ToLookup(p => p.CandidateId, StringComparer.Ordinal);
        var quantities = snapshot.OpenPositions.ToDictionary(p => p.CandidateId, p => p.SignedQuantity, StringComparer.Ordinal);
        for (var index = 0; index < snapshot.AdmittedOrders.Count; index++)
        {
            var order = snapshot.AdmittedOrders[index];
            var candidate = _scheduled[index].Plan.Candidate;
            _executionEvidence?.Append(new ExecutionEvent(order.Ticker, candidate.StrategyName, snapshot.CutoffUtc,
                ExecutionState.OrderStateChanged, "Known native book state at study cutoff", "portfolio_execution",
                order.CandidateId, JsonSerializer.Serialize(new
                {
                    snapshot.CutoffUtc,
                    AdmittedOrder = order,
                    PendingOrders = pendingOrders[order.CandidateId].ToArray(),
                    PendingExits = pendingExits[order.CandidateId].ToArray(),
                    TerminalSignedQuantity = quantities.GetValueOrDefault(order.CandidateId)
                })));
        }
    }

    private bool HasWorkingOrders(ExecutionTracker tracker) => _state.WorkingOrders.Keys.Any(tracker.OwnsOrder);

    // Step all executable symbols before sampling the account. Flat time skips market rows and only advances the calendar.
    private void AdvanceLossThrough(DateTimeOffset cutoff)
    {
        while (!_lossExecutionStopped && _nextLossBoundary is { } boundary && boundary.TimestampUtc <= cutoff)
        {
            AdvanceLossBoundary(boundary);
            if (!_lossExecutionStopped) MoveLossClock();
        }
    }

    // The official open has no completed slice. At every other boundary, apply the prior slice for every symbol first.
    private void AdvanceLossBoundary(AccountLossReplayBoundary boundary)
    {
        var timestamp = boundary.TimestampUtc;
        if (boundary.IsOpen || _active.Count == 0)
            _timelineCursor.SkipThrough(timestamp);
        else
        {
            while (_timelineCursor.TryPeek(out var bar) && bar.AvailableAtUtc <= timestamp)
            {
                _timelineCursor.MoveNext();
                if (bar.AvailableAtUtc == timestamp && bar.EndUtc == timestamp &&
                    bar.StartUtc == timestamp - BacktestAccountLossReplayConfig.MaximumSnapshotAge &&
                    bar.Bar.Timeframe.Equals(ExecutionReplayPolicy.Timeframe, StringComparison.OrdinalIgnoreCase))
                    AdvanceBar(bar);
            }
            RecordMissingLossSlices(timestamp);
        }

        var openingOrdersTerminal = _state.WorkingOrders.Values.All(order => order.Command.IsRiskReducing);
        _accountLoss!.Observe(boundary, _exactLossMark, openingOrdersTerminal, _failures.Count > 0);
        if (_active.Any(item => !item.IsTerminal && !item.EntrySubmitted) && AccountLossRefusalAt(timestamp) is { } refusal)
        {
            foreach (var tracker in _active.Where(item => !item.IsTerminal && !item.EntrySubmitted))
                SuppressUnissuedEntry(tracker, timestamp, refusal);
            _active.RemoveAll(item => item.IsTerminal && !HasWorkingOrders(item));
        }
        if (!openingOrdersTerminal)
        {
            foreach (var tracker in _active.Where(item => _state.WorkingOrders.ContainsKey(item.EntryClientOrderId)).ToArray())
                Fail(tracker, "loss_ioc_terminal_unproved");
        }
        if (_failures.Count == 0 && openingOrdersTerminal) return;

        // Missing executable coverage leaves later fills unknown. Preserve other valid fills from this same boundary.
        foreach (var tracker in _active.Where(item => !item.IsTerminal).ToArray())
            Fail(tracker, "treatment_aborted_after_missing_or_invalid_execution_evidence");
        _lossExecutionStopped = true;
    }

    // Missing or late slices cannot be marked or interpreted as no stop touch.
    private void RecordMissingLossSlices(DateTimeOffset timestamp)
    {
        foreach (var tracker in _active.Where(item => !item.IsTerminal).ToArray())
        {
            var required = tracker.Plan.Candidate.ExecutionReplay!.RequiredSliceStarts;
            if (tracker.NextRequiredSlice < required.Count &&
                required[tracker.NextRequiredSlice] + BacktestAccountLossReplayConfig.MaximumSnapshotAge <= timestamp)
                Fail(tracker, $"required_execution_slice_missing_or_late:{required[tracker.NextRequiredSlice]:O}");
        }
    }

    // Expose the validated close of the just-completed slice only, never an overnight or earlier mark.
    private decimal? ExactLossMark(string symbol, DateTimeOffset boundaryUtc) =>
        _lastBarsBySymbol.TryGetValue(NormalizeSymbol(symbol), out var mark) && mark.EndUtc == boundaryUtc &&
        mark.AvailableAtUtc == boundaryUtc && mark.Bar.Timeframe.Equals(ExecutionReplayPolicy.Timeframe, StringComparison.OrdinalIgnoreCase)
            ? mark.Bar.Close : null;

    // The enumerator consumes the authoritative calendar in one pass per isolated book.
    private void MoveLossClock() => _nextLossBoundary = _lossBoundaries!.MoveNext() ? _lossBoundaries.Current : null;

    // Process one symbol's market slice and report only actual fills to the book. Enabled replay validates missing slices after the batch.
    private void AdvanceBar(ExecutionTimelineBar timelineBar)
    {
        if (_accountLoss is null)
        foreach (var active in _active.Where(t => !t.IsTerminal && t.Plan.Candidate.ExecutionReplay is not null).ToArray())
        {
            var required = active.Plan.Candidate.ExecutionReplay!.RequiredSliceStarts;
            while (active.NextRequiredSlice < required.Count)
            {
                var expected = required[active.NextRequiredSlice];
                if (expected.AddMinutes(5) > timelineBar.AvailableAtUtc ||
                    HasExecutionBar(active.Plan.Candidate.Ticker, ExecutionReplayPolicy.Timeframe, expected))
                {
                    break;
                }

                if (CanSkipAsConfirmedQuietSlice(active, expected))
                {
                    active.NextRequiredSlice++;
                    continue;
                }

                Fail(active, $"required_execution_slice_missing:{expected:O}");
                return;
            }
        }
        var symbol = NormalizeSymbol(timelineBar.Bar.Ticker);
        var trackers = _active
            .Where(tracker => !tracker.IsTerminal || HasWorkingOrders(tracker))
            .Where(tracker => NormalizeSymbol(tracker.Plan.Candidate.Ticker).Equals(
                symbol,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (trackers.Length == 0 || !IsExecutionTimeframe(timelineBar, trackers))
        {
            return;
        }

        // A fine-policy order requires every authoritative regular-session slice while active, except slices
        // whose sealed SIP trade-print archive proved zero price-setting trades. Never turn an unproved gap into no-touch.
        var fineTrackers = trackers.Where(t => !t.IsTerminal && t.Plan.Candidate.ExecutionReplay is not null).ToArray();
        foreach (var tracker in fineTrackers)
        {
            var required = tracker.Plan.Candidate.ExecutionReplay!.RequiredSliceStarts;
            SkipConfirmedQuietSlicesBefore(tracker, timelineBar.StartUtc);
            if (tracker.NextRequiredSlice >= required.Count) { Fail(tracker, "execution_past_terminal_boundary"); return; }
            var expected = required[tracker.NextRequiredSlice];
            if (timelineBar.StartUtc < expected) return; // extended hours, never executable under this policy
            if (timelineBar.StartUtc != expected) { Fail(tracker, $"required_execution_slice_missing:{expected:O}"); return; }
            var observed = timelineBar.Bar;
            if (observed.Volume <= 0 || observed.Low <= 0 || observed.Low > observed.High ||
                observed.Open < observed.Low || observed.Open > observed.High ||
                observed.Close < observed.Low || observed.Close > observed.High ||
                _marketIndex.HasDuplicateBar(symbol, ExecutionReplayPolicy.Timeframe, expected))
            { Fail(tracker, $"required_execution_slice_invalid:{expected:O}"); return; }
            if (timelineBar.AvailableAtUtc != timelineBar.EndUtc)
            { Fail(tracker, "delayed_execution_evidence_unsupported"); return; }
            tracker.NextRequiredSlice++;
        }
        var bar = timelineBar.Bar;
        var terminalOpen = trackers.Any(tracker => !tracker.IsTerminal && tracker.Plan.Candidate.ExitReason == "scheduled_study_exit" &&
            tracker.Plan.Candidate.ExitTimestamp?.ToUniversalTime() == timelineBar.StartUtc) ||
            fineTrackers.Any(tracker => tracker.Plan.Candidate.ExecutionReplay!.TerminalOpenUtc == timelineBar.StartUtc);
        if (terminalOpen)
        {
            if (!_lastBarsBySymbol.TryGetValue(symbol, out var previous) || previous.AvailableAtUtc > timelineBar.StartUtc || previous.Bar.Volume <= 0)
            {
                foreach (var tracker in trackers) Fail(tracker, "terminal_open_prior_liquidity_unavailable");
                _active.RemoveAll(item=>item.IsTerminal);
                return;
            }
            // Opening-point execution proxy: final HL/C/volume are unavailable to this scheduled action.
            // Capacity uses the prior completed slice, not hindsight final-session volume.
            bar = bar with { High = bar.Open, Low = bar.Open, Close = bar.Open, Volume = previous.Bar.Volume };
        }
        _lastBarsBySymbol[symbol] = timelineBar;
        SellBeforeSplitAtLastHour(symbol, trackers, timelineBar);
        var commands = BuildCommands(timelineBar.StartUtc, trackers);
        var hasWorkingOrder = _state.WorkingOrders.Values.Any(order =>
            NormalizeSymbol(order.Command.Symbol).Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (commands.Count == 0 && !hasWorkingOrder)
        {
            return;
        }

        var sequence = _sourceSequences.TryGetValue(symbol, out var priorSequence)
            ? priorSequence + 1
            : 0;
        _sourceSequences[symbol] = sequence;

            var policy = SlicePolicy(symbol, trackers);
            var step = _simulator.Advance(new ExecutionStepRequest(
                _state,
                new ExecutionMarketSlice(
                    symbol,
                    timelineBar.StartUtc,
                    timelineBar.EndUtc,
                    timelineBar.AvailableAtUtc,
                    sequence,
                    IsCompleted: true,
                    bar.Open,
                    bar.High,
                    bar.Low,
                    bar.Close,
                    bar.Volume),
                commands,
                policy));
            _state = step.State;
            ApplyEvents(step.Events, bar, timelineBar.AvailableAtUtc);
            if (_windowKinds.TryGetValue((symbol, timelineBar.StartUtc), out var windowKind))
                CountProtectiveFills(step.Events, windowKind, bar.Open);
            var consumedQuantity = step.Events.Sum(e => e.LastFillQuantity);
            FinalizeTerminalTrackers();
            CheckFillBarProtection(symbol, trackers, timelineBar, consumedQuantity);
            CloseNextDayStopSlice(symbol, trackers, timelineBar);
            foreach (var tracker in fineTrackers.Where(t => !t.IsTerminal))
            {
                if (tracker.EntrySubmitted && tracker.EntryFilledQuantity == 0)
                    tracker.IsTerminal = true; // IOC non-fill is a recorded observation, not an open position
                else if (timelineBar.StartUtc == tracker.Plan.Candidate.ExecutionReplay!.TerminalOpenUtc)
                    Fail(tracker, "terminal_open_quantity_unresolved");
            }
        _active.RemoveAll(item => item.IsTerminal && !HasWorkingOrders(item));
    }

    // Holdings whose entry first filled on this bar: for decision-hour runs (FillTimeframe != null) both stop and target
    // are placed just after the fill; for native daily runs (ExecutionReplay is null) with CheckProtectiveStopsOnFillDay
    // (and not already gapped through the stop at the open), ONLY the initial protective stop is placed on the fill bar;
    // next-day stop orders follow AddNextDayStopExits instead.
    // Restricts the simulator sub-pass exclusively to the newly submitted protective order IDs (so pre-existing working
    // entry/sibling orders cannot re-execute or zombie-reopen) and caps fills to the bar's exact remaining participation budget.
    private void CheckFillBarProtection(string symbol, IReadOnlyCollection<ExecutionTracker> trackers, ExecutionTimelineBar bar, int consumedQuantity)
    {
        var hasSymbolMarketOrder = _state.WorkingOrders.Values.Any(order =>
            order.Command.OrderType == SimulatedOrderType.Market &&
            NormalizeSymbol(order.Command.Symbol) == symbol);
        var filled = trackers.Where(t =>
            !t.IsTerminal &&
            t.FirstEntryFillUtc == bar.EndUtc &&
            t.EntryFilledQuantity > t.ExitFilledQuantity &&
            ((t.Plan.Candidate.FillTimeframe is not null && !hasSymbolMarketOrder) ||
             (t.Plan.Candidate.ExecutionReplay is null &&
              (t.Plan.Strategy.ExitRules.CheckProtectiveStopsOnFillDay || t.Plan.Candidate.NextDayStop is not null) &&
              !t.Plan.Candidate.ExitReason.Equals("gap_fill_through_structural_stop", StringComparison.OrdinalIgnoreCase)))).ToArray();
        if (filled.Length == 0) return;
        var policy = SlicePolicy(symbol, filled);
        int? remainingSliceFillQuantity = null;
        if (policy.MaxParticipationPct > 0m)
        {
            var totalBarCapacity = DeterministicExecutionSimulator.CalculateFillableQuantity(
                Int32.MaxValue,
                bar.Bar.Volume,
                policy.MaxParticipationPct,
                missingVolumeFailsClosed: true);
            var remainingCapacity = Math.Max(0, totalBarCapacity - consumedQuantity);
            if (remainingCapacity <= 0) return;
            remainingSliceFillQuantity = remainingCapacity;
        }
        var start = bar.StartUtc.AddTicks(1);
        var commands = new List<SimulatedOrderCommand>();
        foreach (var tracker in filled)
        {
            var includeTarget = tracker.Plan.Candidate.FillTimeframe is not null;
            if (tracker.Plan.Candidate.NextDayStop is { } nextDayStop) AddNextDayStopExits(start, tracker, nextDayStop, commands, bar.Bar);
            else AddProtectiveOrderCommands(start, tracker, commands, includeTarget);
        }
        if (commands.Count == 0) return;
        var protectiveOrderIds = new HashSet<string>(commands.Select(c => c.ClientOrderId), StringComparer.Ordinal);
        var sequence = _sourceSequences.TryGetValue(symbol, out var prior) ? prior + 1 : 0;
        _sourceSequences[symbol] = sequence;
        var step = _simulator.Advance(new ExecutionStepRequest(_state, new ExecutionMarketSlice(symbol, start, bar.EndUtc,
            bar.AvailableAtUtc, sequence, IsCompleted: true, FillDayOpen(filled, bar.Bar.Open), bar.Bar.High, bar.Bar.Low, bar.Bar.Close, bar.Bar.Volume),
            commands, policy, remainingSliceFillQuantity, protectiveOrderIds));
        _state = step.State;
        ApplyEvents(step.Events, bar.Bar, bar.AvailableAtUtc);
        CountProtectiveFills(step.Events, "fill_bar", null);
        // If a partially filled native daily entry hit its fill-day protective stop (even partially), cancel any unfilled entry remainder immediately.
        CancelAtSliceEnd(symbol, bar, filled, filled
            .Where(tracker => tracker.Plan.Candidate.FillTimeframe is null && tracker.ExitFilledQuantity > 0)
            .Select(tracker => _state.WorkingOrders.GetValueOrDefault(tracker.EntryClientOrderId)).OfType<SimulatedWorkingOrder>().ToArray());
        FinalizeTerminalTrackers();
    }

    // Cancels working orders in the last instant of a completed bar, in a step without volume so that nothing can fill.
    private void CancelAtSliceEnd(string symbol, ExecutionTimelineBar bar, IReadOnlyCollection<ExecutionTracker> trackers, IReadOnlyCollection<SimulatedWorkingOrder> orders)
    {
        if (orders.Count == 0) return;
        var start = bar.EndUtc.AddTicks(-1);
        var sequence = _sourceSequences[symbol] + 1;
        _sourceSequences[symbol] = sequence;
        var close = bar.Bar.Close;
        var step = _simulator.Advance(new ExecutionStepRequest(_state, new ExecutionMarketSlice(symbol, start, bar.EndUtc, bar.AvailableAtUtc, sequence, IsCompleted: true, close, close, close, close, 0m),
            orders.Select(order => CancelCommand(order, start)).ToArray(), SlicePolicy(symbol, trackers), MaximumSliceFillQuantity: 0, RestrictToClientOrderIds: new HashSet<string>(StringComparer.Ordinal)));
        _state = step.State;
        ApplyEvents(step.Events, bar.Bar, bar.AvailableAtUtc);
    }

    // Counts the stop and target fills of decision-hour holdings in one step as "{kind}_stop" / "{kind}_target"; when the
    // slice opens (open) already through the level, the fill is a gap and counts as "gap_open_stop" / "gap_open_target".
    private void CountProtectiveFills(IReadOnlyCollection<SimulatedExecutionEvent> events, string kind, decimal? open)
    {
        foreach (var fill in events.Where(item => item.LastFillQuantity > 0))
        {
            var tracker = _active.FirstOrDefault(item => item.OwnsOrder(fill.ClientOrderId));
            if (tracker?.Plan.Candidate.FillTimeframe is null || tracker.ProtectiveKindOf(fill.ClientOrderId) is not { } level) continue;
            var candidate = tracker.Plan.Candidate;
            var gap = open is { } price && (level == "stop"
                ? tracker.IsShort ? price >= candidate.StopLossPrice : price <= candidate.StopLossPrice
                : tracker.IsShort ? price <= candidate.TakeProfitPrice : price >= candidate.TakeProfitPrice);
            Count($"{(gap ? "gap_open" : kind)}_{level}");
        }
    }

    // Adds one to a published decision-hour count.
    private void Count(string name) => _decisionHourCounts[name] = _decisionHourCounts.GetValueOrDefault(name) + 1;

    // Build the shared cost policy for one symbol slice; every tracker on a symbol must carry one slippage setting.
    private ExecutionSimulationPolicy SlicePolicy(string symbol, IReadOnlyCollection<ExecutionTracker> trackers)
    {
        var executionSlippagePolicies = trackers
            .Select(tracker => Math.Max(0m, tracker.Plan.Strategy.Execution.SlippageBps))
            .Distinct()
            .ToArray();
        if (executionSlippagePolicies.Length != 1)
            throw new InvalidOperationException($"Symbol '{symbol}' has mixed execution slippage policies in one market slice.");
        var baseSlippageBps = executionSlippagePolicies[0];
        return new ExecutionSimulationPolicy(
            _portfolio.MaxBarParticipationPct,
            baseSlippageBps,
            SyntheticSpreadBps: 0m,
            _portfolio.ImpactBpsAtMaxParticipation,
            _portfolio.FixedBuyFee,
            _portfolio.FixedSellFee,
            _portfolio.SecFeeRate,
            _portfolio.FinraTafPerShare,
            _portfolio.FinraTafCap,
            InputPriceIncludesExecutionFriction: baseSlippageBps == 0m,
            MaximumTrackedOrderContracts: _portfolio.MaxExecutionOrderHistory);
    }

    // Walk every trading session whose New York start is before (or, when inclusive, at) the clock, once each, and close
    // the holdings that must not be carried into it. Called before a bar is processed (exclusive: the bars available at a
    // session's start belong to the previous session) and after an advance to an admission time (inclusive), so a freed
    // slot is visible to that session's admissions.
    private void ForceExitsThrough(DateTimeOffset clock, bool inclusive)
    {
        if (_holdingRules is null) return;
        while (_nextHoldingSession < _holdingRules.Sessions.Count && _failures.Count == 0)
        {
            var session = _holdingRules.Sessions[_nextHoldingSession];
            var start = SessionStartUtc(session);
            if (inclusive ? start > clock : start >= clock) return;
            _nextHoldingSession++;
            foreach (var group in HoldingsToClose(session).GroupBy(item => NormalizeSymbol(item.Tracker.Plan.Candidate.Ticker)))
                CloseAtLastClose(group.Key, group.ToArray());
        }
    }

    // Holdings entering this session that must close at their last real close: a split takes effect on it (ex-date), or the
    // stock has no bar on it or on any later session of the run (its data ended). A gap after which bars resume is held.
    private (ExecutionTracker Tracker, string Reason)[] HoldingsToClose(DateOnly session) => _active
        .Where(t => !t.IsTerminal && t.EntryFilledQuantity > t.ExitFilledQuantity)
        .Where(t => _lastBarsBySymbol.TryGetValue(NormalizeSymbol(t.Plan.Candidate.Ticker), out var last) && SessionOf(last.StartUtc) < session)
        .Select(t => (Tracker: t, Reason: ForcedExitReason(NormalizeSymbol(t.Plan.Candidate.Ticker), session)))
        .Where(item => item.Reason is not null)
        .OrderBy(item => item.Tracker.Identity, StringComparer.Ordinal)
        .Select(item => (item.Tracker, item.Reason!)).ToArray();

    // The forced-exit reason for a held stock entering a session, or null to keep holding it.
    private string? ForcedExitReason(string symbol, DateOnly session) =>
        _holdingRules!.SplitExDates.Contains((symbol, session)) ? SplitExitReason
        : !_lastDailySessionBySymbol.TryGetValue(symbol, out var lastSession) || lastSession < session ? DataEndedExitReason
        : null;

    // Sell (or cover) each holding at its last real close through the shared simulator. The slice reuses that bar's close and
    // volume and ends at the bar's own completion time, so the fill belongs to the last real session and no bar enters the bar
    // stream.
    private void CloseAtLastClose(string symbol, IReadOnlyList<(ExecutionTracker Tracker, string Reason)> holdings)
    {
        var last = _lastBarsBySymbol[symbol];
        ForceExitAt(symbol, holdings, new ExecutionMarketSlice(symbol, last.EndUtc.AddTicks(-1), last.EndUtc, last.AvailableAtUtc, 0,
            IsCompleted: true, last.Bar.Close, last.Bar.Close, last.Bar.Close, last.Bar.Close, last.Bar.Volume), last.Bar,
            "forced_last_close_exit_not_filled", priceAtClose: true);
    }

    // Sub-daily holdings (decision-hour timing) whose next session is a split's ex-date are sold (or covered) at the open of
    // this session's last-hour bar, the timing's exit point, before the bar's own orders run; the one-tick slice at the open
    // ends inside this session. Daily holdings keep the last-close rule above.
    private void SellBeforeSplitAtLastHour(string symbol, IReadOnlyCollection<ExecutionTracker> trackers, ExecutionTimelineBar bar)
    {
        if (!IsLastHourBeforeExDate(symbol, bar.StartUtc)) return;
        var holdings = trackers
            .Where(t => !t.IsTerminal && t.Plan.Candidate.FillTimeframe is not null && t.EntryFilledQuantity > t.ExitFilledQuantity)
            .OrderBy(t => t.Identity, StringComparer.Ordinal).Select(t => (t, SplitExitReason)).ToArray();
        if (holdings.Length == 0) return;
        var open = bar.Bar.Open;
        var end = bar.StartUtc.AddTicks(1);
        ForceExitAt(symbol, holdings, new ExecutionMarketSlice(symbol, bar.StartUtc, end, end, 0, IsCompleted: true,
            open, open, open, open, bar.Bar.Volume), bar.Bar, "forced_split_exit_not_filled", priceAtClose: false);
    }

    // True when the bar starting at barStart is the last-hour bar (DecisionHourDailyBars) of a session whose next trading
    // session is a split ex-date of the symbol; false without the session schedules.
    private bool IsLastHourBeforeExDate(string symbol, DateTimeOffset barStart)
    {
        if (_holdingRules?.Schedules is not { } schedules) return false;
        var session = SessionOf(barStart);
        if (!schedules.TryGetValue(session, out var schedule) || !schedule.IsTradingDay ||
            TradingFlow.Engine.Indicators.DecisionHourDailyBars.DecisionTimeUtc(schedule, NewYork) != barStart ||
            !_holdingSessionIndex.TryGetValue(session, out var index) || index + 1 >= _holdingRules.Sessions.Count)
            return false;
        return _holdingRules.SplitExDates.Contains((symbol, _holdingRules.Sessions[index + 1]));
    }

    // Run the forced exits of the given holdings on one price-point slice through the shared simulator: working entry, exit and
    // protective orders are cancelled first and a market order closes the rest. No participation cap applies, as the position
    // must close; impact keeps the configured rate per unit of participation, so a larger exit costs proportionally more. A
    // holding still open afterwards fails with failureReason. The pricing point is used only in reporting.
    private void ForceExitAt(string symbol, IReadOnlyList<(ExecutionTracker Tracker, string Reason)> holdings,
        ExecutionMarketSlice slice, OhlcvBar source, string failureReason, bool priceAtClose)
    {
        var commands = new List<SimulatedOrderCommand>();
        foreach (var (tracker, reason) in holdings) AddForcedExit(tracker, reason, slice.StartUtc, commands);
        var sequence = _sourceSequences.TryGetValue(symbol, out var prior) ? prior + 1 : 0;
        _sourceSequences[symbol] = sequence;
        var trackers = holdings.Select(item => item.Tracker).ToArray();
        var policy = SlicePolicy(symbol, trackers);
        policy = policy with
        {
            MaxParticipationPct = 0m,
            ImpactBpsAtMaxParticipation = policy.MaxParticipationPct > 0m
                ? policy.ImpactBpsAtMaxParticipation * 100m / policy.MaxParticipationPct : policy.ImpactBpsAtMaxParticipation
        };
        var step = _simulator.Advance(new ExecutionStepRequest(_state, slice with { SourceSequence = sequence }, commands, policy));
        _state = step.State;
        ApplyEvents(step.Events, source, slice.AvailableAtUtc, priceAtClose);
        FinalizeTerminalTrackers();
        foreach (var tracker in trackers.Where(t => !t.IsTerminal)) Fail(tracker, failureReason);
        _active.RemoveAll(item => item.IsTerminal && !HasWorkingOrders(item));
    }

    // Queue the cancellations and the risk-reducing market exit for one holding, under the client order ID naming its reason.
    private void AddForcedExit(ExecutionTracker tracker, string reason, DateTimeOffset knownAt, ICollection<SimulatedOrderCommand> commands)
    {
        CancelProtectiveOrders(knownAt, tracker, commands);
        foreach (var orderId in new[] { tracker.EntryClientOrderId, tracker.ExitClientOrderId }
                     .Where(id => _state.WorkingOrders.ContainsKey(id)))
        {
            var order = _state.WorkingOrders[orderId];
            commands.Add(new SimulatedOrderCommand(ExecutionCommandKind.Cancel, $"cancel-{orderId}-{_nextCommandSequence}",
                tracker.Plan.Candidate.Ticker, order.Command.Side, order.Command.OrderType, 0, knownAt, _nextCommandSequence++,
                order.Command.IsRiskReducing, TargetClientOrderId: orderId));
        }
        tracker.ExitSubmitted = true;
        tracker.MarketExitSubmitted = true;
        commands.Add(new SimulatedOrderCommand(ExecutionCommandKind.Submit, tracker.ForcedExitClientOrderId(reason),
            tracker.Plan.Candidate.Ticker, tracker.IsShort ? SimulatedOrderSide.Buy : SimulatedOrderSide.Sell,
            SimulatedOrderType.Market, tracker.EntryFilledQuantity - tracker.ExitFilledQuantity, knownAt, _nextCommandSequence++,
            IsRiskReducing: true, SimulatedTimeInForce.Day,
            FixedFeeGroupId: $"exit-fee-{tracker.Identity}", OcoGroupId: tracker.Identity));
    }

    // The UTC instant a New York trading date starts (midnight), when its admissions are decided.
    private static DateTimeOffset SessionStartUtc(DateOnly session) =>
        new(TimeZoneInfo.ConvertTimeToUtc(session.ToDateTime(TimeOnly.MinValue), NewYork), TimeSpan.Zero);

    // New York trading date of a bar opening or execution stamp.
    private static DateOnly SessionOf(DateTimeOffset timestamp) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, NewYork).DateTime);

    // Preserve the simulator event, attaching the same source timing used by the reported fill.
    private void AppendExecutionEvidence(SimulatedExecutionEvent item, ExecutionTracker tracker, BacktestFillTiming? timing)
    {
        if (_executionEvidence is null) return;
        string evidence;
        if (timing is null)
        {
            evidence = JsonSerializer.Serialize(item);
        }
        else
        {
            var payload = JsonSerializer.SerializeToNode(item)!.AsObject();
            payload[nameof(BacktestPortfolioFill.FillTiming)] = JsonSerializer.SerializeToNode(timing);
            evidence = payload.ToJsonString();
        }
        _executionEvidence.Append(new ExecutionEvent(
            item.Symbol,
            tracker.Plan.Candidate.StrategyName,
            item.OccurredAtUtc,
            item.LastFillQuantity > 0 ? ExecutionState.OrderFilled : ExecutionState.OrderStateChanged,
            $"Portfolio simulator order {item.ClientOrderId} is {item.State}: {item.Reason}.",
            "portfolio_execution",
            tracker.Plan.Candidate.CandidateId,
            evidence));
    }

    // Convert already admitted plans into causal commands, with a final loss check before each opening IOC.
    private List<SimulatedOrderCommand> BuildCommands(
        DateTimeOffset timestamp,
        IReadOnlyCollection<ExecutionTracker> trackers)
    {
        var commands = new List<SimulatedOrderCommand>();
        foreach (var tracker in trackers
                     .OrderBy(item => item.Plan.Candidate.EntryTimestamp)
                     .ThenBy(item => item.Identity, StringComparer.Ordinal))
        {
            if (tracker.IsTerminal)
            {
                // A flattened trade retains ownership until every remaining order is cancelled.
                // Cancellation precedes any new entry on the next source slice and consumes no liquidity.
                foreach (var order in _state.WorkingOrders.Where(order => tracker.OwnsOrder(order.Key)))
                    commands.Add(new SimulatedOrderCommand(ExecutionCommandKind.Cancel,
                        $"retire-{order.Key}-{_nextCommandSequence}",order.Value.Command.Symbol,order.Value.Command.Side,
                        order.Value.Command.OrderType,0,timestamp,_nextCommandSequence++,true,TargetClientOrderId:order.Key));
                continue;
            }

            if (ExpireSessionMarketOrders(timestamp, tracker, commands)) continue;
            if (!tracker.EntrySubmitted && tracker.Plan.Candidate.EntryTimestamp.ToUniversalTime() <= timestamp)
            {
                if (AccountLossRefusalAt(timestamp) is { } refusal)
                {
                    SuppressUnissuedEntry(tracker, timestamp, refusal);
                    continue;
                }
                tracker.EntrySubmitted = true;
                commands.Add(EntryCommand(tracker));
            }

            var priceTriggeredExitIsDue = IsPriceTriggeredExit(tracker.Plan.Candidate.ExitReason) &&
                tracker.Plan.Candidate.ExitTimestamp?.ToUniversalTime() <= timestamp;
            if (priceTriggeredExitIsDue && _state.WorkingOrders.ContainsKey(tracker.EntryClientOrderId))
            {
                commands.Add(new SimulatedOrderCommand(
                    ExecutionCommandKind.Cancel,
                    $"cancel-{tracker.EntryClientOrderId}",
                    tracker.Plan.Candidate.Ticker,
                    tracker.IsShort ? SimulatedOrderSide.Sell : SimulatedOrderSide.Buy,
                    SimulatedOrderType.Market,
                    0,
                    timestamp,
                    _nextCommandSequence++,
                    IsRiskReducing: false,
                    TargetClientOrderId: tracker.EntryClientOrderId));
                if (tracker.EntryFilledQuantity == 0)
                {
                    tracker.ExitSubmitted = true;
                    Fail(tracker, "entry_not_filled_before_planned_exit");
                    continue;
                }
            }

            if (tracker.MarketExitSubmitted)
            {
                CancelProtectiveOrders(timestamp, tracker, commands);
                continue;
            }
            if (IsPriceTriggeredExit(tracker.Plan.Candidate.ExitReason) ||
                tracker.Plan.Candidate.ExitTimestamp is null ||
                tracker.Plan.Candidate.ExitTimestamp.Value.ToUniversalTime() > timestamp ||
                tracker.ExitRetryAtUtc > timestamp)
            {
                AddProtectiveOrderCommands(timestamp, tracker, commands);
                continue;
            }


            CancelProtectiveOrders(timestamp, tracker, commands);

            if (_state.WorkingOrders.ContainsKey(tracker.EntryClientOrderId))
            {
                commands.Add(new SimulatedOrderCommand(
                    ExecutionCommandKind.Cancel,
                    $"cancel-{tracker.EntryClientOrderId}",
                    tracker.Plan.Candidate.Ticker,
                    tracker.IsShort ? SimulatedOrderSide.Sell : SimulatedOrderSide.Buy,
                    SimulatedOrderType.Market,
                    0,
                    tracker.Plan.Candidate.ExitTimestamp.Value.ToUniversalTime(),
                    _nextCommandSequence++,
                    IsRiskReducing: false,
                    TargetClientOrderId: tracker.EntryClientOrderId));
            }

            tracker.ExitSubmitted = true;
            tracker.MarketExitSubmitted = true;
            if (tracker.EntryFilledQuantity == 0)
            {
                Fail(tracker, "entry_not_filled_before_planned_exit");
                continue;
            }

            commands.Add(new SimulatedOrderCommand(
                ExecutionCommandKind.Submit,
                tracker.ExitClientOrderId,
                tracker.Plan.Candidate.Ticker,
                tracker.IsShort ? SimulatedOrderSide.Buy : SimulatedOrderSide.Sell,
                SimulatedOrderType.Market,
                tracker.EntryFilledQuantity - tracker.ExitFilledQuantity,
                tracker.ExitRetryAtUtc ?? tracker.Plan.Candidate.ExitTimestamp.Value.ToUniversalTime(),
                _nextCommandSequence++,
                IsRiskReducing: true,
                SimulatedTimeInForce.Day,
                FixedFeeGroupId: $"exit-fee-{tracker.Identity}", OcoGroupId: tracker.Identity));
        }

        return commands;
    }

    // Retire only a plan whose opening command was never issued. Existing fills and protection stay in the book.
    private void SuppressUnissuedEntry(ExecutionTracker tracker, DateTimeOffset timestamp, AccountLossReplayRefusal refusal)
    {
        tracker.IsTerminal = true;
        _executionEvidence?.Append(new ExecutionEvent(tracker.Plan.Candidate.Ticker,
            tracker.Plan.Candidate.StrategyName, timestamp, ExecutionState.OrderStateChanged,
            $"Opening IOC refused: {refusal.Detail}", "portfolio_execution", tracker.Identity,
            JsonSerializer.Serialize(refusal)));
    }

    // Decision-hour market orders are day orders of their session: a remainder still working when a later session's first
    // slice arrives is cancelled at that boundary (no fill happened after the close) and counted. An entry that never filled
    // ends without a position (returns true); an exit remainder gets a new order submitted at this session's last hour.
    private bool ExpireSessionMarketOrders(DateTimeOffset timestamp, ExecutionTracker tracker, ICollection<SimulatedOrderCommand> commands)
    {
        if (tracker.Plan.Candidate.FillTimeframe is null || _decisionHour is null) return false;
        var session = SessionOf(timestamp);
        if (_state.WorkingOrders.TryGetValue(tracker.EntryClientOrderId, out var entry) && SessionOf(entry.Command.KnownAtUtc) < session)
        {
            commands.Add(CancelCommand(entry, timestamp));
            Count("entry_remainder_cancelled");
            if (tracker.EntryFilledQuantity == 0)
            {
                tracker.IsTerminal = true;
                return true;
            }
        }
        if (_state.WorkingOrders.TryGetValue(tracker.ExitClientOrderId, out var exit) && SessionOf(exit.Command.KnownAtUtc) < session)
        {
            commands.Add(CancelCommand(exit, timestamp));
            Count("exit_remainder_cancelled");
            tracker.RenewExitOrder(_decisionHour.Schedules.TryGetValue(session, out var schedule) && schedule.IsTradingDay
                ? TradingFlow.Engine.Indicators.DecisionHourDailyBars.DecisionTimeUtc(schedule, NewYork) : timestamp);
        }
        return false;
    }

    // A cancel command for one working order, known at the given instant.
    private SimulatedOrderCommand CancelCommand(SimulatedWorkingOrder order, DateTimeOffset knownAt) =>
        new(ExecutionCommandKind.Cancel, $"expire-{order.Command.ClientOrderId}-{_nextCommandSequence}", order.Command.Symbol,
            order.Command.Side, order.Command.OrderType, 0, knownAt, _nextCommandSequence++, order.Command.IsRiskReducing,
            TargetClientOrderId: order.Command.ClientOrderId);

    /// <summary>
    /// Installs stop and target orders only after an entry fill has become known.
    /// Commands created at a bar boundary cannot consume the bar that produced the
    /// fill, so same-bar high/low information can never manufacture an exit.
    /// </summary>
    private void AddProtectiveOrderCommands(
        DateTimeOffset timestamp,
        ExecutionTracker tracker,
        ICollection<SimulatedOrderCommand> commands,
        bool includeTarget = true)
    {
        var openQuantity = tracker.EntryFilledQuantity - tracker.ExitFilledQuantity;
        if (openQuantity <= 0)
        {
            return;
        }

        if (tracker.Plan.Candidate.NextDayStop is { } nextDayStop)
        {
            AddNextDayStopExits(timestamp, tracker, nextDayStop, commands);
            return;
        }

        var exitSide = tracker.IsShort ? SimulatedOrderSide.Buy : SimulatedOrderSide.Sell;
        // A price of 0 means the strategy declares no protective order of that kind (published no-stop rules).
        if (tracker.Plan.Candidate.StopLossPrice > 0m)
            UpsertProtectiveOrder(
                tracker,
                ProtectiveOrderKind.Stop,
                timestamp,
                exitSide,
                SimulatedOrderType.Stop,
                openQuantity,
                stopPrice: ResolveEffectiveStopPrice(tracker, timestamp),
                commands: commands);
        if (includeTarget && tracker.Plan.Candidate.TakeProfitPrice > 0m)
            UpsertProtectiveOrder(
            tracker,
            ProtectiveOrderKind.Target,
            timestamp,
            exitSide,
            SimulatedOrderType.Limit,
            openQuantity,
            limitPrice: tracker.Plan.Candidate.TakeProfitPrice,
            commands: commands);
    }

    private void UpsertProtectiveOrder(
        ExecutionTracker tracker,
        ProtectiveOrderKind kind,
        DateTimeOffset timestamp,
        SimulatedOrderSide side,
        SimulatedOrderType orderType,
        int openQuantity,
        decimal? limitPrice = null,
        decimal? stopPrice = null,
        ICollection<SimulatedOrderCommand>? commands = null)
    {
        var currentOrderId = tracker.GetProtectiveOrderId(kind);
        if (currentOrderId is not null &&
            _state.WorkingOrders.TryGetValue(currentOrderId, out var current) &&
            current.RemainingQuantity == openQuantity &&
            current.Command.LimitPrice == limitPrice &&
            current.Command.StopPrice == stopPrice)
        {
            return;
        }

        var nextOrderId = tracker.NextProtectiveOrderId(kind);
        var commandKind = currentOrderId is not null && _state.WorkingOrders.ContainsKey(currentOrderId)
            ? ExecutionCommandKind.Replace
            : ExecutionCommandKind.Submit;
        var totalQuantity = openQuantity;
        if (commandKind == ExecutionCommandKind.Replace)
        {
            totalQuantity += _state.WorkingOrders[currentOrderId!].FilledQuantity;
        }

        commands!.Add(new SimulatedOrderCommand(
            commandKind,
            nextOrderId,
            tracker.Plan.Candidate.Ticker,
            side,
            orderType,
            totalQuantity,
            timestamp,
            _nextCommandSequence++,
            IsRiskReducing: true,
            SimulatedTimeInForce.GoodTillCanceled,
            LimitPrice: limitPrice,
            StopPrice: stopPrice,
            TargetClientOrderId: commandKind == ExecutionCommandKind.Replace ? currentOrderId : null,
            // The order for one half is charged on its own, and filling it must not cancel the stop or the order for the rest.
            FixedFeeGroupId: kind == ProtectiveOrderKind.Half ? $"exit-half-fee-{tracker.Identity}" : $"exit-fee-{tracker.Identity}",
            OcoGroupId: tracker.Plan.Candidate.NextDayStop is null ? tracker.Identity : null));
        tracker.SetProtectiveOrderId(kind, nextOrderId);
        if (kind == ProtectiveOrderKind.Stop && stopPrice != tracker.Plan.Candidate.StopLossPrice)
        {
            tracker.MarkTrailingStop(nextOrderId);
        }
    }

    // Resolves the active protective stop price at timestamp: for DailyRthFiveMinuteV1 candidates carrying causal
    // end-of-day stepped trailing stops, tightens monotonically at the start of each New York session S without ever
    // loosening past the active protective stop; otherwise retains existing daily trailing-stop behavior.
    private static decimal ResolveEffectiveStopPrice(ExecutionTracker tracker, DateTimeOffset timestamp)
    {
        var candidate = tracker.Plan.Candidate;
        if (candidate.ExecutionReplay?.PolicyId == ExecutionReplayPolicy.DailyRthFiveMinuteV1 &&
            candidate.SteppedStopPricesBySession is { Count: > 0 } stepped)
        {
            var effective = tracker.ActiveProtectiveStopPrice;
            var session = SessionOf(timestamp);
            if (stepped.TryGetValue(session, out var steppedStop))
            {
                effective = tracker.IsShort
                    ? Math.Min(effective, steppedStop)
                    : Math.Max(effective, steppedStop);
                tracker.ActiveProtectiveStopPrice = effective;
            }

            return effective;
        }

        return candidate.ExitReason.Equals("trailing_stop", StringComparison.OrdinalIgnoreCase) &&
            candidate.ExitTimestamp?.ToUniversalTime() <= timestamp
                ? candidate.ExitPrice ?? throw new InvalidDataException("A price-triggered exit requires its price.")
                : candidate.StopLossPrice;
    }

    private void CancelProtectiveOrders(
        DateTimeOffset timestamp,
        ExecutionTracker tracker,
        ICollection<SimulatedOrderCommand> commands)
    {
        foreach (var orderId in tracker.ProtectiveOrderIds)
        {
            if (!_state.WorkingOrders.TryGetValue(orderId, out var order))
            {
                continue;
            }

            commands.Add(new SimulatedOrderCommand(
                ExecutionCommandKind.Cancel,
                $"cancel-{orderId}-{_nextCommandSequence}",
                tracker.Plan.Candidate.Ticker,
                order.Command.Side,
                order.Command.OrderType,
                0,
                timestamp,
                _nextCommandSequence++,
                IsRiskReducing: true,
                TargetClientOrderId: orderId));
        }
    }

    private static bool IsPriceTriggeredExit(string exitReason) =>
        exitReason.Equals("take_profit", StringComparison.OrdinalIgnoreCase) ||
        exitReason.Equals("trailing_stop", StringComparison.OrdinalIgnoreCase) ||
        exitReason.StartsWith("stop_loss", StringComparison.OrdinalIgnoreCase);

    // Journal in simulator order, retaining the source intervals for fills whose intrabar time is unavailable.
    // Apply simulator fills and fees (including closing-fill short borrow fees) to the trade tracker, evidence sink,
    // sampled account-loss book, and native fill ledger so every consumer observes identical closing fees.
    private void ApplyEvents(IReadOnlyCollection<SimulatedExecutionEvent> events, OhlcvBar bar,
        DateTimeOffset availableAtUtc, bool priceAtClose = false)
    {
        foreach (var rawExecutionEvent in events)
        {
            var executionEvent = rawExecutionEvent;
            if (_executionEvidence is null && executionEvent.LastFillQuantity <= 0)
                continue;
            var tracker = _active.FirstOrDefault(item => item.OwnsOrder(executionEvent.ClientOrderId));
            if (tracker is null)
            {
                if (_executionEvidence is not null)
                    throw new InvalidOperationException($"Execution event references unknown order '{executionEvent.ClientOrderId}'.");
                continue;
            }

            var timing = executionEvent.LastFillQuantity > 0
                ? DescribeFill(tracker, executionEvent, bar, availableAtUtc, priceAtClose)
                : null;
            if (timing is null)
            {
                AppendExecutionEvidence(executionEvent, tracker, timing: null);
                continue;
            }

            if (executionEvent.ClientOrderId.Equals(tracker.EntryClientOrderId, StringComparison.Ordinal))
            {
                tracker.EntryTiming ??= timing;
                tracker.EntrySourceTimestampUtc ??= bar.Timestamp;
                tracker.EntryFilledQuantity += executionEvent.LastFillQuantity;
                tracker.EntryFilledNotional += executionEvent.LastFillQuantity * executionEvent.FillPrice!.Value;
                tracker.EntryLiquidityVolume += bar.Volume;
                tracker.FirstEntryFillUtc ??= executionEvent.OccurredAtUtc;
            }
            else
            {
                tracker.RecordExitFill(executionEvent.ClientOrderId, executionEvent.LastFillQuantity);
                tracker.ExitSubmitted = true;
                tracker.ExitFilledQuantity += executionEvent.LastFillQuantity;
                tracker.ExitFilledNotional += executionEvent.LastFillQuantity * executionEvent.FillPrice!.Value;
                tracker.LastExitFillUtc = executionEvent.OccurredAtUtc;
                tracker.ExitTiming = timing;
                tracker.ExitSourceTimestampUtc = bar.Timestamp;

                // Accrue strategy-configured annualized short-borrow fees once on the final closing fill before
                // publishing execution evidence, updating sampled account-loss cash, and recording the native fill.
                if (tracker.IsShort &&
                    !tracker.BorrowFeeCharged &&
                    tracker.EntryFilledQuantity > 0 &&
                    tracker.ExitFilledQuantity == tracker.EntryFilledQuantity &&
                    tracker.Plan.Strategy.Execution.ShortBorrowAprPct is > 0m)
                {
                    var candidate = tracker.Plan.Candidate;
                    var entryDate = tracker.EntryTiming?.SourceSessionDate
                        ?? SessionOf(tracker.EntrySourceTimestampUtc ?? tracker.FirstEntryFillUtc ?? candidate.EntryTimestamp);
                    var exitDate = tracker.ExitTiming?.SourceSessionDate
                        ?? SessionOf(tracker.ExitSourceTimestampUtc ?? tracker.LastExitFillUtc ?? candidate.ExitTimestamp ?? candidate.EntryTimestamp);
                    var borrowFee = ShortBorrowCostCalculator.Calculate(
                        tracker.EntryFilledNotional,
                        tracker.Plan.Strategy.Execution.ShortBorrowAprPct,
                        entryDate,
                        exitDate);
                    tracker.BorrowFeeCharged = true;
                    if (borrowFee > 0m)
                    {
                        executionEvent = executionEvent with { Fees = executionEvent.Fees + borrowFee };
                    }
                }
            }

            AppendExecutionEvidence(executionEvent, tracker, timing);
            _accountLoss?.RecordFill(executionEvent);

            tracker.ExecutionFees += executionEvent.Fees;
            // Fine-replay (5m) and decision-hour (sub-daily) fills belong to their own New York session; daily fills keep the daily convention.
            var fillTimeframe = tracker.Plan.Candidate.ExecutionReplay is not null
                ? ExecutionReplayPolicy.Timeframe
                : tracker.Plan.Candidate.FillTimeframe;
            _fills.Add(new(tracker.Identity, tracker.Plan.Candidate.StrategyId, tracker.Plan.Candidate.Ticker,
                executionEvent.Side == SimulatedOrderSide.Buy,
                executionEvent.ClientOrderId == tracker.EntryClientOrderId, executionEvent.LastFillQuantity,
                executionEvent.FillPrice!.Value, executionEvent.Fees, executionEvent.OccurredAtUtc,
                NativeDailySessionLedger.FillSessionDate(executionEvent.OccurredAtUtc, fillTimeframe, NativeDailySessionLedger.ValuationBasis))
                { FillTimeframe = fillTimeframe, FillTiming = timing });
        }
    }

    // Market orders use a modeled point. The audit exposes stop and limit fills as range evidence.
    // A protective price that looks like an opening gap needs explicit simulator price-reference evidence to establish its time.
    private BacktestFillTiming DescribeFill(ExecutionTracker tracker, SimulatedExecutionEvent fill, OhlcvBar bar,
        DateTimeOffset availableAtUtc, bool priceAtClose)
    {
        var session = SessionOf(bar.Timestamp);
        var processing = fill.OccurredAtUtc;
        if (!_state.KnownOrderContracts.TryGetValue(fill.ClientOrderId, out var order))
            return new(session, null, "execution_order_basis_unavailable", processing, availableAtUtc);
        if (order.OrderType != SimulatedOrderType.Market)
            return new(session, null, "source_bar_range", processing, availableAtUtc);
        if (!TimeframeParser.IsDailyOrHigher(bar.Timeframe))
        {
            var point = priceAtClose ? bar.Timestamp.Add(TimeframeParser.Parse(bar.Timeframe)) : bar.Timestamp;
            return new(session, point.ToUniversalTime(), priceAtClose ? "source_bar_close" : "source_bar_open",
                processing, availableAtUtc);
        }
        var exchange = tracker.Plan.Strategy.Session;
        if (TimeframeParser.Parse(bar.Timeframe) != TimeSpan.FromDays(1) || exchange.IsContinuousMarket ||
            exchange.ExchangeTimezone != "America/New_York" || _fillSchedules is null ||
            !_fillSchedules.TryGetValue(session, out var schedule) || !schedule.IsTradingDay ||
            schedule.TradeDate != session || schedule.RegularClose <= schedule.RegularOpen)
            return new(session, null, "daily_session_schedule_unavailable", processing, availableAtUtc);

        var localPoint = session.ToDateTime(priceAtClose ? schedule.RegularClose : schedule.RegularOpen);
        var timestamp = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localPoint, NewYork), TimeSpan.Zero);
        return new(session, timestamp, priceAtClose ? "regular_session_close" : "regular_session_open",
            processing, availableAtUtc);
    }

    // Publish actual fill clocks and any completed-close decision observed during the holding.
    private void FinalizeTerminalTrackers()
    {
        foreach (var tracker in _active
                     .Where(item => !item.IsTerminal)
                     .Where(item => item.ExitSubmitted &&
                         item.EntryFilledQuantity > 0 &&
                         item.ExitFilledQuantity == item.EntryFilledQuantity)
                     .OrderBy(item => item.Identity, StringComparer.Ordinal)
                     .ToArray())
        {
            var entryPrice = tracker.EntryFilledNotional / tracker.EntryFilledQuantity;
            var exitPrice = tracker.ExitFilledNotional / tracker.ExitFilledQuantity;
            var grossProfit = tracker.IsShort
                ? tracker.EntryFilledNotional - tracker.ExitFilledNotional
                : tracker.ExitFilledNotional - tracker.EntryFilledNotional;
            var participation = tracker.EntryLiquidityVolume > 0m
                ? tracker.EntryFilledQuantity / tracker.EntryLiquidityVolume * 100m
                : 0m;
            var candidate = tracker.Plan.Candidate;
            var exitReason = tracker.FilledExitReason ?? candidate.ExitReason;

            tracker.IsTerminal = true;
            _completed.Add(new BacktestTrade(
                candidate.Ticker,
                candidate.StrategyName,
                candidate.Direction,
                tracker.FirstEntryFillUtc ?? candidate.EntryTimestamp.ToUniversalTime(),
                tracker.LastExitFillUtc ?? candidate.ExitTimestamp?.ToUniversalTime() ?? throw new InvalidDataException("A completed position requires an actual exit fill."),
                tracker.EntryFilledQuantity,
                Decimal.Round(entryPrice, 6),
                Decimal.Round(exitPrice, 6),
                candidate.StopLossPrice,
                candidate.TakeProfitPrice,
                exitReason,
                Decimal.Round(grossProfit, 4),
                Decimal.Round(tracker.ExecutionFees, 4),
                Decimal.Round(grossProfit - tracker.ExecutionFees, 4),
                tracker.Plan.RequestedQuantity,
                tracker.EntryFilledQuantity == tracker.Plan.RequestedQuantity
                    ? "filled"
                    : "partial_fill_remainder_canceled",
                Decimal.Round(participation, 6),
                candidate.StrategyId,
                candidate.CandidateId)
            {
                EntryFillTiming = tracker.EntryTiming,
                ExitFillTiming = tracker.ExitTiming,
                ExitEvidence = BacktestDecisionTiming.EvidenceWhileHeld(
                    candidate.ExitEvidence ?? candidate.PendingExitDecision?.ExitEvidence,
                    tracker.EntryTiming?.EconomicTimestampUtc ?? tracker.EntrySourceTimestampUtc,
                    tracker.ExitTiming?.EconomicTimestampUtc ?? tracker.ExitSourceTimestampUtc)
            });
        }
    }

    // Preserve unresolved exposure. Sampled replay completes the current symbol batch before propagating the failure.
    private void Fail(ExecutionTracker tracker, string reason)
    {
        if (tracker.IsTerminal)
        {
            return;
        }

        tracker.IsTerminal = true;
        var symbol = NormalizeSymbol(tracker.Plan.Candidate.Ticker);
        _lastBarsBySymbol.TryGetValue(symbol, out var lastBar);
        var openQuantity = tracker.EntryFilledQuantity - tracker.ExitFilledQuantity;
        var signedOpenQuantity = tracker.IsShort ? -openQuantity : openQuantity;
        var failure = new BacktestExecutionFailure(
            tracker.Plan.Candidate.CandidateId,
            tracker.Plan.Candidate.Ticker,
            tracker.Plan.Candidate.StrategyName,
            tracker.Plan.Candidate.StrategyId,
            tracker.Plan.Candidate.Direction,
            tracker.Plan.Candidate.EntryTimestamp,
            reason,
            tracker.Plan.RequestedQuantity,
            tracker.EntryFilledQuantity,
            tracker.ExitFilledQuantity,
            signedOpenQuantity,
            Decimal.Round(tracker.EntryFilledNotional, 6),
            Decimal.Round(tracker.ExitFilledNotional, 6),
            Decimal.Round(tracker.ExecutionFees, 6),
            lastBar?.Bar.Close,
            lastBar?.AvailableAtUtc);
        _failures.Add(failure);
        // Preserve every open exposure when a fine treatment aborts globally.
        if (_accountLoss is null && tracker.Plan.Candidate.ExecutionReplay is not null)
            foreach (var other in _active.Where(item => !item.IsTerminal).ToArray())
                Fail(other, "treatment_aborted_after_missing_or_invalid_execution_evidence");
        _executionEvidence?.Append(new ExecutionEvent(
            failure.Ticker,
            failure.StrategyName,
            failure.LastMarketTimestampUtc ?? DateTimeOffset.UtcNow,
            ExecutionState.OrderStateChanged,
            $"Portfolio execution ended incomplete: {reason}; open signed quantity {signedOpenQuantity}.",
            "portfolio_execution",
            failure.CandidateId,
            JsonSerializer.Serialize(failure)));
    }

    // Coverage is a source-identity lookup; it exposes no future price to admission.
    private bool HasExecutionBar(string ticker, string timeframe, DateTimeOffset timestamp) =>
        _marketIndex.ContainsBar(NormalizeSymbol(ticker), timeframe.Trim().ToLowerInvariant(), timestamp);

    // Advances NextRequiredSlice across slices strictly before boundaryUtc that carry a verified SIP quiet-interval proof
    // (zero price-setting trades), stopping immediately at the first observed bar or unproved missing slice.
    private void SkipConfirmedQuietSlicesBefore(ExecutionTracker tracker, DateTimeOffset boundaryUtc)
    {
        var replay = tracker.Plan.Candidate.ExecutionReplay;
        if (replay is null)
        {
            return;
        }

        var required = replay.RequiredSliceStarts;
        while (tracker.NextRequiredSlice < required.Count)
        {
            var expected = required[tracker.NextRequiredSlice];
            if (expected >= boundaryUtc || !CanSkipAsConfirmedQuietSlice(tracker, expected))
            {
                break;
            }

            tracker.NextRequiredSlice++;
        }
    }

    // Allows skipping a missing five-minute holding slice only when sampled account loss is off, the slice is neither
    // the opening entry slice nor a scheduled exit/terminal open requiring a market fill, no 5m bar exists, and a sealed
    // SIP trade-print archive confirmed zero price-setting trades for that exact interval.
    private bool CanSkipAsConfirmedQuietSlice(ExecutionTracker tracker, DateTimeOffset sliceStartUtc)
    {
        if (_accountLoss is not null || tracker.NextRequiredSlice == 0 || _confirmedQuietIntervals is null)
        {
            return false;
        }

        var replay = tracker.Plan.Candidate.ExecutionReplay;
        if (replay is null || sliceStartUtc == replay.TerminalOpenUtc)
        {
            return false;
        }

        if (tracker.Plan.Candidate.ExitTimestamp is { } exitTimestamp &&
            exitTimestamp.ToUniversalTime() == sliceStartUtc.ToUniversalTime())
        {
            return false;
        }

        var ticker = tracker.Plan.Candidate.Ticker;
        return !HasExecutionBar(ticker, ExecutionReplayPolicy.Timeframe, sliceStartUtc) &&
            _confirmedQuietIntervals.TryGetValue(NormalizeSymbol(ticker), out var quietSlices) &&
            quietSlices.Contains(sliceStartUtc.ToUniversalTime());
    }

    // Release only the cursor owned by this book; the caller retains the verified shared market index.
    public void Dispose() => _timelineCursor.Dispose();

    private static bool IsExecutionTimeframe(
        ExecutionTimelineBar bar,
        IReadOnlyCollection<ExecutionTracker> trackers)
    {
        var executionTimeframes = trackers
            .Select(tracker => tracker.Plan.ExecutionTimeframe.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (executionTimeframes.Length != 1)
        {
            throw new InvalidOperationException(
                "A symbol execution slice requires one explicit normalized timeframe.");
        }

        var executionTimeframe = executionTimeframes[0];
        return bar.Bar.Timeframe.Trim().Equals(executionTimeframe, StringComparison.OrdinalIgnoreCase);
    }

    // The unresolved window of every session of each decision-hour symbol (DecisionHourDailyBars.OpeningWindow over its daily
    // bar and regular-session hourly bars), as timeline slices from the regular open to the first hourly bar or the close; each
    // window's kind is kept to classify the resting-order fills on it. Empty without decision-hour candidates.
    private List<ExecutionTimelineBar> UnresolvedWindows(IReadOnlyCollection<OhlcvBar> marketBars)
    {
        var windows = new List<ExecutionTimelineBar>();
        if (_decisionHour is not { } decisionHour) return windows;
        var bySymbol = marketBars.Where(bar => decisionHour.Symbols.Contains(NormalizeSymbol(bar.Ticker)))
            .GroupBy(bar => NormalizeSymbol(bar.Ticker));
        foreach (var symbol in bySymbol)
        {
            var hourly = symbol.Where(bar => bar.Timeframe.Trim().Equals(ExecutionRules.DecisionHourFillTimeframe, StringComparison.OrdinalIgnoreCase))
                .ToLookup(bar => SessionOf(bar.Timestamp));
            foreach (var daily in symbol.Where(bar => bar.Timeframe.Trim().Equals("1d", StringComparison.OrdinalIgnoreCase)))
            {
                var session = SessionOf(daily.Timestamp);
                if (!decisionHour.Schedules.TryGetValue(session, out var schedule) || !schedule.IsTradingDay) continue;
                var regular = hourly[session].Where(bar => TradingFlow.Engine.Indicators.DecisionHourDailyBars.IsRegularSessionHour(bar, schedule, NewYork)).ToArray();
                if (TradingFlow.Engine.Indicators.DecisionHourDailyBars.OpeningWindow(daily, regular, schedule, NewYork) is not { } window) continue;
                windows.Add(new ExecutionTimelineBar(window.Bar, window.Bar.Timestamp, window.EndUtc, window.EndUtc));
                _windowKinds[(symbol.Key, window.Bar.Timestamp)] = window.Kind;
            }
        }
        return windows;
    }

    private static ExecutionTimelineBar[] BuildTimeline(
        IReadOnlyCollection<OhlcvBar> marketBars, IReadOnlyCollection<ExecutionTimelineBar> windows)
    {
        var timeline = marketBars
            .Where(bar => !String.IsNullOrWhiteSpace(bar.Ticker) && !String.IsNullOrWhiteSpace(bar.Timeframe))
            .GroupBy(bar => new
            {
                Symbol = NormalizeSymbol(bar.Ticker),
                Timeframe = bar.Timeframe.Trim().ToLowerInvariant(),
                Timestamp = bar.Timestamp.ToUniversalTime()
            })
            .Select(group => group
                .OrderByDescending(bar => bar.KnownAtUtc)
                .ThenBy(bar => bar.DataFeed, StringComparer.OrdinalIgnoreCase)
                .First())
            .Select(bar =>
            {
                var startUtc = bar.Timestamp.ToUniversalTime();
                var endUtc = startUtc.Add(TimeframeParser.Parse(bar.Timeframe));
                var knownAtUtc = bar.KnownAtUtc?.ToUniversalTime() ?? endUtc;
                return new ExecutionTimelineBar(bar, startUtc, endUtc, knownAtUtc > endUtc ? knownAtUtc : endUtc);
            })
            .Concat(windows)
            .OrderBy(item => item.AvailableAtUtc)
            .ThenBy(item => item.StartUtc)
            .ThenBy(item => NormalizeSymbol(item.Bar.Ticker), StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => TimeframeParser.Parse(item.Bar.Timeframe))
            .ToArray();

        foreach (var stream in timeline.GroupBy(item => new
                 {
                     Symbol = NormalizeSymbol(item.Bar.Ticker),
                     Timeframe = item.Bar.Timeframe.Trim().ToLowerInvariant()
                 }))
        {
            var lastStartUtc = DateTimeOffset.MinValue;
            foreach (var item in stream)
            {
                if (item.StartUtc <= lastStartUtc)
                {
                    throw new InvalidDataException(
                        $"Market bars for {stream.Key.Symbol} {stream.Key.Timeframe} become available out of event-time order at {item.StartUtc:O}.");
                }

                lastStartUtc = item.StartUtc;
            }
        }

        return timeline;
    }

    private static string NormalizeSymbol(string value) => value.Trim().ToUpperInvariant();

    // Keep the existing collection API as a deterministic reference; normal bounded runs supply their disk index instead.
    private sealed class MaterializedMarketTimeIndex : IExecutionMarketTimeIndex
    {
        private readonly IReadOnlyCollection<OhlcvBar> bars;
        private readonly ExecutionTimelineBar[] timeline;
        private readonly HashSet<MarketBarIdentity> identities;
        private readonly HashSet<MarketBarIdentity> duplicates;

        // Materialize only the legacy input contract; no such arrays are constructed for an externally supplied index.
        public MaterializedMarketTimeIndex(IReadOnlyCollection<OhlcvBar> bars, ExecutionTimelineBar[] timeline,
            IReadOnlyDictionary<(string Symbol, DateTimeOffset Start), string> windowKinds)
        {
            this.bars = bars;
            this.timeline = timeline;
            WindowKinds = new Dictionary<(string Symbol, DateTimeOffset Start), string>(windowKinds);
            var grouped = bars.GroupBy(bar => Identity(bar.Ticker, bar.Timeframe, bar.Timestamp));
            identities = grouped.Select(group => group.Key).ToHashSet();
            duplicates = grouped.Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        }

        public IReadOnlyDictionary<(string Symbol, DateTimeOffset Start), string> WindowKinds { get; }

        // Match source identities using the same normalized symbol, timeframe and instant as the legacy hash sets.
        private static MarketBarIdentity Identity(string symbol, string timeframe, DateTimeOffset start) =>
            new(NormalizeSymbol(symbol), timeframe.Trim().ToLowerInvariant(), start.ToUniversalTime());

        // Test admissible source coverage without reading its price fields.
        public bool ContainsBar(string symbol, string timeframe, DateTimeOffset startUtc) =>
            identities.Contains(Identity(symbol, timeframe, startUtc));

        // Preserve invalid-duplicate failure timing at the consumed execution slice.
        public bool HasDuplicateBar(string symbol, string timeframe, DateTimeOffset startUtc) =>
            duplicates.Contains(Identity(symbol, timeframe, startUtc));

        // Only dates are retained for data-ended exits, never future prices.
        public IReadOnlyDictionary<string, DateOnly> LastDailySessionsThrough(DateOnly finalSession) => bars
            .Where(bar => bar.Timeframe.Trim().Equals("1d", StringComparison.OrdinalIgnoreCase) && SessionOf(bar.Timestamp) <= finalSession)
            .GroupBy(bar => NormalizeSymbol(bar.Ticker), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(bar => SessionOf(bar.Timestamp)), StringComparer.OrdinalIgnoreCase);

        // Give each independent portfolio its own forward cursor over the shared immutable timeline.
        public IExecutionTimelineCursor OpenTimeline() => new MaterializedTimelineCursor(timeline);
    }

    private sealed class MaterializedTimelineCursor(ExecutionTimelineBar[] timeline) : IExecutionTimelineCursor
    {
        private int position;

        // Peek without consuming so all candidates at one clock observe the same completed prefix.
        public bool TryPeek(out ExecutionTimelineBar bar)
        {
            bar = position < timeline.Length ? timeline[position] : null!;
            return position < timeline.Length;
        }

        // The book advances exactly once per observed source slice.
        public void MoveNext() { if (position < timeline.Length) position++; }

        // Preserve the original binary-search skip when the account has no active exposure.
        public void SkipThrough(DateTimeOffset availableAtUtc)
        {
            var low = position;
            var high = timeline.Length;
            while (low < high)
            {
                var middle = low + ((high - low) / 2);
                if (timeline[middle].AvailableAtUtc <= availableAtUtc) low = middle + 1;
                else high = middle;
            }
            position = low;
        }

        // The materialized reference cursor owns no file or database handle.
        public void Dispose() { }
    }

    private sealed record MarketBarIdentity(
        string Symbol,
        string Timeframe,
        DateTimeOffset StartUtc);

    private sealed class ExecutionTracker(
        string identity,
        ChronologicalExecutionPlan plan,
        string entryClientOrderId,
        string exitClientOrderId)
    {
        public string Identity { get; } = identity;
        public ChronologicalExecutionPlan Plan { get; } = plan;
        public string EntryClientOrderId { get; } = entryClientOrderId;
        public string ExitClientOrderId { get; private set; } = exitClientOrderId;
        private readonly HashSet<string> exitOrderIds = new(StringComparer.Ordinal) { exitClientOrderId };
        private int exitRetries;

        // When a decision-hour market exit whose remainder was cancelled at the session close may be submitted again.
        public DateTimeOffset? ExitRetryAtUtc { get; private set; }

        // A fresh client order ID for the remainder of a cancelled market exit, submitted again at retryAtUtc.
        public void RenewExitOrder(DateTimeOffset retryAtUtc)
        {
            ExitClientOrderId = $"exit-{Identity}-retry-{++exitRetries}";
            exitOrderIds.Add(ExitClientOrderId);
            ExitRetryAtUtc = retryAtUtc;
            MarketExitSubmitted = false;
        }
        private string DataEndedClientOrderId => $"data-ended-{Identity}";
        private string SplitExitClientOrderId => $"split-exit-{Identity}";

        // The client order ID of a forced exit, which names its reason so the filled trade carries it.
        public string ForcedExitClientOrderId(string reason) =>
            reason == SplitExitReason ? SplitExitClientOrderId : DataEndedClientOrderId;
        private readonly ProtectiveOrderSlot stop = new("stop"), target = new("target"), half = new("half");
        private HashSet<string> TrailingStopOrderIds { get; } = new(StringComparer.Ordinal);
        public bool IsShort => Plan.Candidate.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
        public decimal ActiveProtectiveStopPrice { get; set; } = plan.Candidate.StopLossPrice;
        public bool EntrySubmitted { get; set; }
        public bool ExitSubmitted { get; set; }
        public bool MarketExitSubmitted { get; set; }
        public int NextRequiredSlice { get; set; }
        public bool IsTerminal { get; set; }
        public int EntryFilledQuantity { get; set; }
        public decimal EntryFilledNotional { get; set; }
        public decimal EntryLiquidityVolume { get; set; }
        public int ExitFilledQuantity { get; set; }
        public decimal ExitFilledNotional { get; set; }
        public decimal ExecutionFees { get; set; }
        public bool BorrowFeeCharged { get; set; }
        public DateTimeOffset? FirstEntryFillUtc { get; set; }
        public BacktestFillTiming? EntryTiming { get; set; }
        public BacktestFillTiming? ExitTiming { get; set; }
        public DateTimeOffset? EntrySourceTimestampUtc { get; set; }
        public DateTimeOffset? ExitSourceTimestampUtc { get; set; }
        public DateTimeOffset? LastExitFillUtc { get; set; }
        public string? FilledExitReason { get; private set; }

        // Shares already closed by the order for one half, and the highest price since the entry day (next-day stop orders only).
        public int HalfFilledQuantity { get; private set; }
        public decimal HighestHigh { get; set; }

        // The newest order of each kind that was ever placed.
        public IEnumerable<string> ProtectiveOrderIds => new[] { stop.CurrentId, target.CurrentId, half.CurrentId }.OfType<string>();

        public bool OwnsOrder(string clientOrderId)
        {
            if (EntryClientOrderId.Equals(clientOrderId, StringComparison.Ordinal) ||
                exitOrderIds.Contains(clientOrderId) ||
                DataEndedClientOrderId.Equals(clientOrderId, StringComparison.Ordinal) ||
                SplitExitClientOrderId.Equals(clientOrderId, StringComparison.Ordinal))
            {
                return true;
            }

            return ProtectiveKindOf(clientOrderId) is not null;
        }

        // "stop" or "target" for one of this holding's protective orders; null for any other order.
        public string? ProtectiveKindOf(string clientOrderId) =>
            stop.Owns(clientOrderId) ? "stop" : target.Owns(clientOrderId) || half.Owns(clientOrderId) ? "target" : null;

        public string? GetProtectiveOrderId(ProtectiveOrderKind kind) => Slot(kind).CurrentId;

        public string NextProtectiveOrderId(ProtectiveOrderKind kind) => Slot(kind).NextId(Identity);

        public void SetProtectiveOrderId(ProtectiveOrderKind kind, string orderId) => Slot(kind).Use(orderId);

        // The bookkeeping of one kind of exit order.
        private ProtectiveOrderSlot Slot(ProtectiveOrderKind kind) => kind switch
        {
            ProtectiveOrderKind.Stop => stop,
            ProtectiveOrderKind.Half => half,
            _ => target
        };

        public void MarkTrailingStop(string orderId) => TrailingStopOrderIds.Add(orderId);

        // Keeps why the position was closed (the last exit counts) and how much the order for one half has closed.
        public void RecordExitFill(string clientOrderId, int quantity)
        {
            if (half.Owns(clientOrderId)) HalfFilledQuantity += quantity;
            if (stop.Owns(clientOrderId))
            {
                FilledExitReason = TrailingStopOrderIds.Contains(clientOrderId)
                    ? "trailing_stop"
                    : "stop_loss";
            }
            else if (ProtectiveKindOf(clientOrderId) is not null)
            {
                FilledExitReason = "take_profit";
            }
            else if (DataEndedClientOrderId.Equals(clientOrderId, StringComparison.Ordinal))
            {
                FilledExitReason = DataEndedExitReason;
            }
            else if (SplitExitClientOrderId.Equals(clientOrderId, StringComparison.Ordinal))
            {
                FilledExitReason = SplitExitReason;
            }
        }
    }

    // The orders of one kind that a position has placed: each replacement gets a new number, and older ones stay recognisable.
    private sealed class ProtectiveOrderSlot(string prefix)
    {
        private readonly HashSet<string> ids = new(StringComparer.Ordinal);
        private int version;
        public string? CurrentId { get; private set; }

        public bool Owns(string orderId) => ids.Contains(orderId);
        public string NextId(string identity) => $"{prefix}-{identity}-{++version}";
        public void Use(string orderId)
        {
            CurrentId = orderId;
            ids.Add(orderId);
        }
    }

    private enum ProtectiveOrderKind
    {
        Stop,
        Target,
        // One half of the position at its own price.
        Half
    }
}

internal sealed record ChronologicalExecutionPlan(
    BacktestCandidateTrade Candidate,
    StrategyDefinition Strategy,
    int RequestedQuantity)
{
    // The bars this plan's orders fill on: the fine replay slices, the candidate's own fill timeframe (decision-hour: hourly
    // bars), or the strategy's execution timeframe.
    public string ExecutionTimeframe => Candidate.ExecutionReplay is not null
        ? ExecutionReplayPolicy.Timeframe : Candidate.FillTimeframe ?? Strategy.Execution.Timeframe;
}

/// <summary>
/// Research-screen daily holding rules: the run's ordered trading sessions (as the native ledger resolves them) and each
/// stock's split ex-dates (symbol upper case). A holding is closed at its last real close before an ex-date, or when its
/// bars never resume within these sessions. A holding that fills on sub-daily bars (decision-hour timing) is instead sold
/// at the open of the last-hour bar of the session before the ex-date, which needs the session schedules.
/// </summary>
internal sealed record HoldingDataRules(IReadOnlyList<DateOnly> Sessions, IReadOnlySet<(string Symbol, DateOnly ExDate)> SplitExDates)
{
    /// <summary>The exchange schedule of each session (regular or early close); null when no holding fills on sub-daily bars.</summary>
    public IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Indicators.MarketSessionSchedule>? Schedules { get; init; }
}

/// <summary>
/// Decision-hour execution inputs of one book: the exchange schedule of each session and the symbols (upper case) of the
/// candidates that fill on sub-daily bars, whose sessions get unresolved windows and session-close order expiry.
/// </summary>
internal sealed record DecisionHourExecution(IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Indicators.MarketSessionSchedule> Schedules,
    IReadOnlySet<string> Symbols);

internal sealed record ActiveBacktestExecution(
    string Ticker,
    string StrategyName,
    string StrategyId,
    DateTimeOffset EntryTimestamp,
    int RequestedQuantity,
    decimal ReservedNotional)
{
    /// <summary>The candidate's planned exit bar start (an open fill for next-open exits), or null while it is still open.</summary>
    public DateTimeOffset? PlannedExitTimestamp { get; init; }

    /// <summary>The candidate's planned exit reason, used to tell an open-fill sale from a stop or target hit inside a bar.</summary>
    public string? PlannedExitReason { get; init; }

    /// <summary>Close of the latest bar of this ticker the coordinator has processed (known before the admission time).</summary>
    public decimal? LastClose { get; init; }
}
