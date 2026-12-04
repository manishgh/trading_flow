using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    // Build ordinary persisted candidates with bounded previous/current session slices; execution alone observes future prices.
    // With a frozen ranked list (memberSessions) a stock is evaluated only on its member sessions, and its bars are checked
    // only on those sessions plus the earlier sessions their ATR and opening-volume baselines read.
    private async Task<IReadOnlyList<StrategyTickerBacktestBatch>> BuildIntradayCandidatesAsync(
        BacktestRunConfig run, StrategyDefinition strategy, PreparedBacktestMarket preparedMarket,
        CancellationToken cancellationToken, UniverseMembership? memberSessions = null)
    {
        var schedules = candidateSessionSchedules ?? throw new InvalidDataException("Intraday candidates require authoritative exchange sessions.");
        var runtime = ResolveRuntimeStrategy(strategy);
        var openingEvaluator = new OpeningRangeBreakoutEvaluator();
        var recipe = strategy.EntryRules.OpeningRangeBreakout is { IsPublishedRecipe: true } recipeRules ? recipeRules : null;
        var budget = new RetainedCandidateBudget(run.Engine.MaxRetainedCandidates);
        var tickers = run.Tickers.ToArray();
        var batches = new StrategyTickerBacktestBatch[tickers.Length];
        var zone = TimeZoneInfo.FindSystemTimeZoneById(strategy.Session.ExchangeTimezone);
        var priorDates = IntradayPreviousSessionDates(schedules);
        var tradingSessions = schedules.Values.Where(session => session.IsTradingDay).OrderBy(session => session.TradeDate).ToArray();
        var sessionOrdinals = tradingSessions.Select((session, index) => (session.TradeDate, index))
            .ToDictionary(item => item.TradeDate, item => item.index);
        var ranks = PublishedRanks(memberSessions);
        using var clock = UseReferenceExecutionInputs ? null : new BacktestDecisionClock();
        var evaluations = tickers.Select((ticker, rank) => EvaluateTickerAsync(ticker, rank)).ToArray();
        try
        {
            if (clock is not null)
            {
                var sources = preparedMarket.MarketState.TickerStates.Values
                    .SelectMany(state => state.BarsByTimeframe.Select(pair => new CandleFanoutSeries(state.Ticker, pair.Key, pair.Value))).ToArray();
                await DispatchPreparedDecisionClocksAsync(sources, clock, preparedMarket.WindowEnd, cancellationToken);
            }
            await Task.WhenAll(evaluations);
        }
        catch
        {
            clock?.Cancel();
            try { await Task.WhenAll(evaluations); } catch { /* Release every suspended ticker before preserving the original failure. */ }
            throw;
        }
        return batches;

        // Preserve the single shared candidate path, with one pending availability request per independently tracked stock.
        async Task EvaluateTickerAsync(string ticker, int rank)
        {
            var participant = clock?.CreateParticipant(rank);
            try
            {
            cancellationToken.ThrowIfCancellationRequested();
            var features = StrategySubscriptionPlan.ResolveFeatureSet(strategy);
            var memberDays = memberSessions?.EligibleDays(ticker).ToHashSet();
            if (!preparedMarket.MarketState.TickerStates.TryGetValue(ticker, out var state) ||
                !state.BarsByTimeframe.TryGetValue("5m", out var bars))
            {
                batches[rank] = StrategyTickerBacktestBatch.Failed(ticker, strategy, "five_minute_market_evidence_unavailable") with
                    { IntradayUnavailableFromUtc = FirstRequiredOpen(memberDays, schedules, zone, preparedMarket.WindowStart) };
                return;
            }
            var selectedSnapshots = SelectStrategySnapshots(strategy, ticker, state.SnapshotsByTimeframe, null, cancellationToken);
            selectedSnapshots.TryGetValue("5m", out var snapshots);
            if (snapshots is null && features.RequiresFiveMinuteSnapshots)
            {
                batches[rank] = StrategyTickerBacktestBatch.Failed(ticker, strategy, "five_minute_market_evidence_unavailable") with
                    { IntradayUnavailableFromUtc = FirstRequiredOpen(memberDays, schedules, zone, preparedMarket.WindowStart) };
                return;
            }
            var metadataResolver = snapshots is null
                ? new IntradayMetadataSnapshotResolver(bars,
                    preparedMarket.MarketState.Indicators?.EvidenceProfile
                        ?? throw new InvalidDataException("Intraday metadata snapshots require an authoritative evidence profile."),
                    state.BasisByTimeframe.GetValueOrDefault("5m"))
                : null;
            var sessionBars = new IntradaySessionBarWindow(bars, schedules, zone,
                (recipe is null ? 20 : RecipeBaselineSessions(recipe)) + 2);
            var requiredIndicatorBars = Math.Max(strategy.Dependencies?.IndicatorWarmupBars ?? run.Engine.IndicatorWarmupBars,
                strategy.EntryRules.TechnicalFactor?.RequiredCompletedBars ?? 0);
            var candidates = new List<BacktestCandidateTrade>();
            var diagnostics = new StrategyCandidateDiagnostics(strategy.StrategyId, strategy.StrategyName);
            IReadOnlyDictionary<DateOnly, OhlcvBar[]> checkedBars = memberDays is null ? sessionBars : new IntradaySessionBarWindow(
                bars, schedules, zone, 2, IntradayRequiredSessions(memberDays, schedules, priorDates,
                    recipe is null ? 20 : RecipeBaselineSessions(recipe)));
            var quiet = await IntradayQuietIntervals.ResolveAsync(ticker, IntradayQuietIntervals.ListGaps(checkedBars, schedules, zone),
                zone, CreateIntervalTradePrintSource(run), MaximumQuietIntervalGapsPerStock, cancellationToken);
            var quietIntervals = quiet.QuietIntervals.Count > 0 ? quiet.QuietIntervals : null;
            DateTimeOffset? unavailableFrom = FindIntradaySourceGap(sessionBars, schedules, priorDates, zone,
                preparedMarket.WindowStart, preparedMarket.WindowEnd, quietIntervals, memberDays);
            // With member sessions the coverage check above already stops results at the first member session lacking bars.
            if (memberDays is null && !sessionBars.Values.SelectMany(value => value).Any(bar => bar.Timestamp >= preparedMarket.WindowStart &&
                bar.Timestamp.AddMinutes(5) <= preparedMarket.WindowEnd)) unavailableFrom = preparedMarket.WindowStart;
            if (unavailableFrom is not null) diagnostics.IncrementRejection("required_five_minute_setup_source_incomplete");
            using var journal = new BacktestCandidateJournal(CreateCandidateAuditJournalPath());
            var orchestrator = new StrategyCandidateDecisionOrchestrator(new StrategyDecisionKernel(), journal);
            var simulationRun = BacktestCandidateJournal.CreateRun(
                new { Run = CandidateIdentityConfiguration(run), Strategy = runtime.Identity, Ticker = ticker },
                $"{run.RunName}:{runtime.Identity.StrategyId}:{ticker}", preparedMarket.EvaluationStart);
            foreach (var date in sessionBars.Keys)
            {
                var day = new KeyValuePair<DateOnly, OhlcvBar[]>(date, sessionBars[date]);
                if (memberDays is not null && !memberDays.Contains(day.Key)) continue;
                if (!priorDates.TryGetValue(day.Key, out var priorDate) ||
                    !sessionBars.TryGetValue(priorDate, out var priorBars))
                {
                    diagnostics.IncrementRejection("previous_exchange_session_prices_unavailable");
                    continue;
                }
                // The published recipe declares its own volume look-back and ATR history; the earlier policies keep twenty sessions.
                var sessionIndex = sessionOrdinals[day.Key];
                var baselineCount = Math.Min(sessionIndex, recipe is null ? 20 : RecipeBaselineSessions(recipe));
                var baselineSessions = tradingSessions.AsSpan(sessionIndex - baselineCount, baselineCount).ToArray();
                var baselineBars = recipe is null
                    ? OpeningRangeBaselineBars(sessionBars, baselineSessions, zone, 15)
                    : OpeningRangeBaselineBars(sessionBars, baselineSessions.TakeLast(recipe.VolumeLookbackSessions!.Value).ToList(),
                        zone, recipe.RangeMinutes!.Value);
                var dailyBars = recipe is null ? null
                    : PriorSessionDailyBars(sessionBars, baselineSessions.TakeLast(recipe.AtrSessions!.Value + 1).ToList(), zone, quietIntervals);
                var calendarStart = baselineSessions.Length > 0 ? baselineSessions[0].TradeDate : priorDate;
                var boundedCalendar = Enumerable.Range(calendarStart.DayNumber, day.Key.DayNumber - calendarStart.DayNumber + 1)
                    .Select(DateOnly.FromDayNumber).Where(schedules.ContainsKey).ToDictionary(date => date, date => schedules[date]);
                // Grow one exact two-session prefix; a later close can only add to it.
                var prefixBars = new OhlcvBar[priorBars.Length + day.Value.Length];
                var prefixSnapshots = new IndicatorSnapshot[prefixBars.Length];
                priorBars.CopyTo(prefixBars, 0);
                var minimum = priorBars.Min(bar => bar.Low);
                var maximum = priorBars.Max(bar => bar.High);
                var priorOpen = IntradayCalendarAtUtc(priorDate, schedules[priorDate].RegularOpen, zone);
                var recipeClose = recipe is null ? (DateTimeOffset?)null :
                    IntradayCalendarAtUtc(day.Key, schedules[day.Key].RegularOpen, zone).AddMinutes(recipe.RangeMinutes!.Value);
                OhlcvBar? firstMissingPrior = null;
                OhlcvBar? firstMissingCurrent = null;
                var priorSnapshotsLoaded = false;
                for (var index = 0; index < day.Value.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var confirmation = day.Value[index];
                    var prefixLength = priorBars.Length + index + 1;
                    prefixBars[prefixLength - 1] = confirmation;
                    minimum = Math.Min(minimum, confirmation.Low);
                    maximum = Math.Max(maximum, confirmation.High);
                    var asOf = confirmation.Timestamp.AddMinutes(5);
                    // A late prerequisite receipt delays this snapshot and every later dependent observation.
                    var observation = snapshots is not null
                        ? IntradaySnapshotIndex(snapshots, confirmation.Timestamp)
                        : metadataResolver!.FindIndex(confirmation.Timestamp);
                    if (observation < 0) firstMissingCurrent ??= confirmation;
                    else
                    {
                        var snapshot = snapshots is not null
                            ? snapshots[observation]
                            : metadataResolver!.GetSnapshot(confirmation, observation);
                        prefixSnapshots[prefixLength - 1] = snapshot;
                        if (snapshot?.AvailableAtUtc is { } available && available > asOf) asOf = available;
                    }
                    if (confirmation.KnownAtUtc is { } received && received > asOf) asOf = received;
                    if (asOf < preparedMarket.EvaluationStart || asOf > preparedMarket.WindowEnd) continue;
                    if (participant is not null) await participant.WaitAsync(asOf, cancellationToken);
                    var orderDecisionBar = recipe is null ? index >= 1 : index == recipe.RangeBars - 1;
                    if (orderDecisionBar) diagnostics.EvaluatedBarCount++;
                    var increment = UsEquityOrderIncrementResolver.Resolve(day.Key, minimum, maximum);
                    if (increment is null)
                    {
                        if (orderDecisionBar)
                        {
                            unavailableFrom = EarlierIntradayBoundary(unavailableFrom, asOf);
                            diagnostics.IncrementRejection("documented_order_increment_unavailable_for_price_or_date");
                        }
                        continue;
                    }
                    if (!priorSnapshotsLoaded)
                    {
                        for (var position = 0; position < priorBars.Length; position++)
                        {
                            var priorObservation = snapshots is not null
                                ? IntradaySnapshotIndex(snapshots, priorBars[position].Timestamp)
                                : metadataResolver!.FindIndex(priorBars[position].Timestamp);
                            if (priorObservation < 0) firstMissingPrior ??= priorBars[position];
                            else prefixSnapshots[position] = snapshots is not null
                                ? snapshots[priorObservation]
                                : metadataResolver!.GetSnapshot(priorBars[position], priorObservation);
                        }
                        priorSnapshotsLoaded = true;
                    }
                    if ((firstMissingPrior ?? firstMissingCurrent) is { } missing)
                    {
                        var boundary = missing.Timestamp < preparedMarket.WindowStart ? asOf : missing.Timestamp;
                        unavailableFrom = EarlierIntradayBoundary(unavailableFrom, boundary);
                        diagnostics.IncrementRejection("required_completed_snapshot_missing");
                        continue;
                    }
                    if (CompactIntradayAudit && !orderDecisionBar) continue;
                    var context = new IntradayBreakoutContext(boundedCalendar, increment.TickSize,
                        asOf, increment.PolicyId + ":" + increment.SourceUrl + ";" +
                        UsEquityOrderIncrementResolver.EffectiveBoundarySourceUrl + ";" + UsEquityOrderIncrementResolver.EndBoundarySourceUrl,
                        "retrospectively_downloaded_exchange_calendar;scheduled_session_bounds_assumed_available_at_decision;original_receipt_time_not_observed")
                    {
                        OpeningRangeBaselineBars = baselineBars, PriorSessionDailyBars = dailyBars,
                        // Only the previous and current session up to the decision, so audit records hold no later times.
                        ConfirmedQuietIntervalsUtc = IntradayQuietIntervals.Window(quietIntervals, priorOpen, asOf)
                    };
                    var completed = new ArraySegment<OhlcvBar>(prefixBars, 0, prefixLength);
                    var completedSnapshots = new ArraySegment<IndicatorSnapshot>(prefixSnapshots, 0, prefixLength);
                    // Evaluate once and pass the exact precomputed evaluation into the shared kernel to eliminate duplicate work.
                    var preview = UseReferenceExecutionInputs || recipe is null || orderDecisionBar || asOf == recipeClose
                        ? openingEvaluator.Evaluate(strategy, completed, completedSnapshots, context, asOf) : null;
                    var key = StrategyDecisionRequestAssembler.CreateSetupKey(strategy.StrategyId, "5m", completed[^2].Timestamp);
                    var expiry = preview?.Signal?.ExpiresAtUtc ?? asOf.AddMinutes(5);
                    var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery(ticker, key, asOf, expiry);
                    var eligibility = new StrategyEligibilityEvidence(true, "static_run_universe",
                        $"{ticker}:{day.Key:yyyy-MM-dd}", asOf, JsonSerializer.Serialize(new { ticker, sessionDate = day.Key }));
                    var request = StrategyDecisionRequestAssembler.Create(runtime, ticker,
                        new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["5m"] = completed },
                        new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["5m"] = completedSnapshots },
                        Array.Empty<CatalystEvent>(), asOf, discovery, eligibility,
                        eligibility with { Source = "strategy_has_no_regime_gate" }, StrategyCandidateState.DataWarming,
                        0, key, asOf, expiry, 2, simulationRun.RunId, previousSessionContext: context) with
                        {
                            PrecomputedIntradayEvaluation = preview
                        };
                    var persisted = await orchestrator.EvaluateAsync(simulationRun, request, cancellationToken);
                    request = null!;
                    if (!orderDecisionBar) continue;
                    if (observation + 1 < requiredIndicatorBars)
                    {
                        diagnostics.IncrementRejection("insufficient_indicator_warmup");
                        continue;
                    }
                    // A quiet opening interval has no price to form the range: no setup that day, not missing evidence.
                    if (recipe is not null && OpeningRangeHasQuietInterval(day.Key, schedules, zone, recipe.RangeBars, quietIntervals))
                    {
                        diagnostics.IncrementRejection("opening_range_interval_without_price_setting_trade");
                        continue;
                    }
                    // Preserve economic admission and aggregate diagnostics while archiving ordinary non-setups through the actual decision entry point.
                    if (preview?.HasBreakout != true)
                    {
                        if (IntradaySetupEvidenceUnavailable(preview?.RejectionReason))
                            unavailableFrom = EarlierIntradayBoundary(unavailableFrom, asOf);
                        diagnostics.IncrementRejection(preview?.RejectionReason ?? "opening_range_breakout_unavailable");
                        continue;
                    }
                    if (persisted.Decision?.OrderPlan?.PendingEntry is not { } pending)
                    {
                        diagnostics.IncrementRejection(persisted.Decision?.NoEntryReason ?? "opening_range_order_not_triggered");
                        continue;
                    }
                    budget.Reserve();
                    candidates.Add(CreateIntradayPendingCandidate(strategy, ticker,
                        persisted.Candidate.CandidateId.ToString("D"), pending, confirmation.Volume) with
                        { SelectionScore = RankSelectionScore(ranks, ticker, day.Key) });
                    diagnostics.CandidateTradeCount++;
                }
            }
            batches[rank] = new StrategyTickerBacktestBatch(ticker, strategy.StrategyId, strategy.StrategyName,
                unavailableFrom is null, unavailableFrom is null ? null :
                    $"Required previous/current regular-session five-minute setup evidence is incomplete; first affected time {unavailableFrom:O}.",
                candidates, [], journal.DurableJournalPath, diagnostics) { IntradayUnavailableFromUtc = unavailableFrom, IntradayQuietIntervals = quiet };
            }
            finally
            {
                participant?.Complete();
            }
        }
    }

    // Resolve an archived observation by ordinal without retaining one timestamp dictionary for the entire history.
    private static int IntradaySnapshotIndex(IReadOnlyList<IndicatorSnapshot> snapshots, DateTimeOffset timestamp)
    {
        var low = 0;
        var high = snapshots.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var comparison = snapshots[middle].Timestamp.CompareTo(timestamp);
            if (comparison == 0) return middle;
            if (comparison < 0) low = middle + 1;
            else high = middle - 1;
        }
        return -1;
    }

    // Capture only the actual opening-range intervals from each required prior session once; absent records stay absent for the shared evaluator.
    private static IReadOnlyList<OhlcvBar> OpeningRangeBaselineBars(IReadOnlyDictionary<DateOnly, OhlcvBar[]> sessionBars,
        IReadOnlyList<MarketSessionSchedule> sessions, TimeZoneInfo zone, int rangeMinutes)
    {
        var result = new List<OhlcvBar>(sessions.Count * rangeMinutes / 5);
        foreach (var session in sessions)
        {
            if (!sessionBars.TryGetValue(session.TradeDate, out var source)) continue;
            var open = IntradayCalendarAtUtc(session.TradeDate, session.RegularOpen, zone);
            result.AddRange(source.Where(bar => bar.Timestamp >= open && bar.Timestamp < open.AddMinutes(rangeMinutes)));
        }
        return result;
    }

    // One daily bar per prior session built from its complete regular-session five-minute bars (open, high, low, close,
    // volume). A session with any missing interval is omitted, so the evaluator sees too few bars and rejects instead of
    // computing an ATR from partial evidence. A confirmed quiet interval (no price-setting trade) is not missing: the daily
    // open, high, low and close come from the price-setting trades, exactly as the consolidated tape forms them.
    private static IReadOnlyList<OhlcvBar> PriorSessionDailyBars(IReadOnlyDictionary<DateOnly, OhlcvBar[]> sessionBars,
        IReadOnlyList<MarketSessionSchedule> sessions, TimeZoneInfo zone, IReadOnlySet<DateTimeOffset>? quietIntervals = null)
    {
        var result = new List<OhlcvBar>(sessions.Count);
        foreach (var session in sessions)
        {
            if (!sessionBars.TryGetValue(session.TradeDate, out var source) || source.Length == 0) continue;
            var open = IntradayCalendarAtUtc(session.TradeDate, session.RegularOpen, zone);
            var close = IntradayCalendarAtUtc(session.TradeDate, session.RegularClose, zone);
            if (!IntradayFiveMinuteBars.HasCompleteCoverage(source, open, close, quietIntervals)) continue;
            var last = source[^1];
            result.Add(new OhlcvBar(last.Ticker, open, "1d", source[0].Open, source.Max(bar => bar.High),
                source.Min(bar => bar.Low), last.Close, source.Sum(bar => bar.Volume), last.DataFeed, last.AdjustmentPolicy,
                last.KnownAtUtc));
        }
        return result;
    }

    // Distinguish unavailable mandatory evidence from an observed candle that simply fails the approved pattern.
    private static bool IntradaySetupEvidenceUnavailable(string? reason) => reason is
        "current_exchange_session_unavailable" or
        "previous_exchange_session_unavailable" or "previous_session_five_minute_coverage_incomplete" or
        "opening_range_tick_or_calendar_unavailable" or
        "opening_range_completed_bar_evidence_invalid" or "opening_range_current_session_coverage_incomplete" or
        "opening_range_volume_baseline_unavailable" or "opening_range_daily_atr_unavailable";

    // Preserve the earliest unsupported source boundary while retaining later diagnostic candidates and audit evidence.
    private static DateTimeOffset EarlierIntradayBoundary(DateTimeOffset? existing, DateTimeOffset proposed) =>
        existing is { } earlier && earlier < proposed ? earlier : proposed;

    // Mark the first missing mandatory source interval only when it can affect this study; warm-up-only dates do not fail a work item.
    // True when any opening-range interval of the session is a confirmed quiet interval (no price-setting trade in it).
    private static bool OpeningRangeHasQuietInterval(DateOnly date, IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules,
        TimeZoneInfo zone, int rangeBars, IReadOnlySet<DateTimeOffset>? quietIntervals)
    {
        if (quietIntervals is null || !schedules.TryGetValue(date, out var session)) return false;
        var open = IntradayCalendarAtUtc(date, session.RegularOpen, zone);
        return Enumerable.Range(0, rangeBars).Any(slot => quietIntervals.Contains(open.AddMinutes(slot * 5)));
    }

    // Confirmed quiet intervals (no price-setting trade, proven by trade records) count as covered. With memberSessions only
    // those sessions (and each one's previous session) must be complete; other sessions are never checked.
    internal static DateTimeOffset? FindIntradaySourceGap(IReadOnlyDictionary<DateOnly, OhlcvBar[]> sessionBars,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules, IReadOnlyDictionary<DateOnly, DateOnly> priorDates,
        TimeZoneInfo zone, DateTimeOffset start, DateTimeOffset end, IReadOnlySet<DateTimeOffset>? quietIntervals = null,
        IReadOnlySet<DateOnly>? memberSessions = null)
    {
        foreach (var session in schedules.Values.Where(value => value.IsTradingDay).OrderBy(value => value.TradeDate))
        {
            if (memberSessions is not null && !memberSessions.Contains(session.TradeDate)) continue;
            var open = IntradayCalendarAtUtc(session.TradeDate, session.RegularOpen, zone);
            var close = IntradayCalendarAtUtc(session.TradeDate, session.RegularClose, zone);
            if (close <= start || open >= end) continue;
            var boundary = open < start ? start : open;
            if (!priorDates.TryGetValue(session.TradeDate, out var previous) ||
                !schedules.TryGetValue(previous, out var priorSession) ||
                !sessionBars.TryGetValue(previous, out var priorBars)) return boundary;
            var priorOpen = IntradayCalendarAtUtc(previous, priorSession.RegularOpen, zone);
            var priorClose = IntradayCalendarAtUtc(previous, priorSession.RegularClose, zone);
            var priorStarts = priorBars.Select(bar => bar.Timestamp).ToHashSet();
            for (var time = priorOpen; time < priorClose; time = time.AddMinutes(5))
                if (!priorStarts.Contains(time) && quietIntervals?.Contains(time) != true) return boundary;
            if (!sessionBars.TryGetValue(session.TradeDate, out var currentBars)) return boundary;
            var currentStarts = currentBars.Select(bar => bar.Timestamp).ToHashSet();
            for (var time = open; time.AddMinutes(5) <= close && time.AddMinutes(5) <= end; time = time.AddMinutes(5))
                if (time >= start && !currentStarts.Contains(time) && quietIntervals?.Contains(time) != true) return time;
        }
        return null;
    }

    // Earlier exchange sessions the published recipe reads before a decision day: its opening-volume look-back or its ATR
    // sessions plus the one before the first (the true range needs a previous close), whichever is longer.
    private static int RecipeBaselineSessions(OpeningRangeBreakoutRules recipe) =>
        Math.Max(recipe.VolumeLookbackSessions!.Value, recipe.AtrSessions!.Value + 1);

    // A stock's member sessions plus, for each, its previous exchange session and the baseline sessions before it: the only
    // sessions whose five-minute bars a frozen ranked list makes the run read.
    internal static IReadOnlySet<DateOnly> IntradayRequiredSessions(IReadOnlySet<DateOnly> memberSessions,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules, IReadOnlyDictionary<DateOnly, DateOnly> priorDates, int baselineSessions)
    {
        var trading = schedules.Values.Where(session => session.IsTradingDay).Select(session => session.TradeDate).Order().ToArray();
        var required = new HashSet<DateOnly>(memberSessions);
        foreach (var member in memberSessions)
        {
            if (priorDates.TryGetValue(member, out var previous)) required.Add(previous);
            var index = Array.BinarySearch(trading, member);
            if (index < 0) continue;
            for (var earlier = Math.Max(0, index - baselineSessions); earlier < index; earlier++) required.Add(trading[earlier]);
        }
        return required;
    }

    // Each member's published rank by upper-case symbol and session; empty without a frozen ranked list.
    private static IReadOnlyDictionary<(string Symbol, DateOnly Session), int> PublishedRanks(UniverseMembership? members) =>
        (members?.SessionRankings ?? []).SelectMany(session => session.Members)
            .ToDictionary(member => (member.Security.Symbol.ToUpperInvariant(), member.Session), member => member.Rank);

    // The admission priority of a ranked candidate: 1/rank, so rank 1 is admitted first among orders triggering at the same
    // time under the gross exposure limit (higher scores go first). Zero, as before, without a published rank.
    internal static decimal RankSelectionScore(IReadOnlyDictionary<(string Symbol, DateOnly Session), int> ranks, string ticker, DateOnly session) =>
        ranks.TryGetValue((ticker.ToUpperInvariant(), session), out var rank) && rank > 0 ? 1m / rank : 0m;

    // Where a stock without any five-minute bars stops results: the open of its first member session inside the window
    // (that session cannot be evaluated), or the window start when the run has no member sessions.
    private static DateTimeOffset FirstRequiredOpen(IReadOnlySet<DateOnly>? memberDays,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules, TimeZoneInfo zone, DateTimeOffset windowStart)
    {
        var opens = (memberDays ?? new HashSet<DateOnly>()).Where(day => schedules.TryGetValue(day, out var session) && session.IsTradingDay)
            .Select(day => IntradayCalendarAtUtc(day, schedules[day].RegularOpen, zone)).Where(open => open >= windowStart).ToArray();
        return memberDays is null || opens.Length == 0 ? windowStart : opens.Min();
    }

    // Convert calendar wall-clock bounds for explicit interval coverage checks.
    private static DateTimeOffset IntradayCalendarAtUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), zone), TimeSpan.Zero);

    // Preserve completed intent separately from actual fills; target and risk are recomputed from each actual modeled fill.
    private static BacktestCandidateTrade CreateIntradayPendingCandidate(StrategyDefinition strategy, string ticker,
        string candidateId, IntradayBreakoutSignal pending, decimal completedVolume)
    {
        var risk = Math.Abs(pending.LimitPrice - pending.InitialStopPrice);
        // A strategy without a target records 0 ("no target order") rather than a price derived from a zero multiple.
        var target = strategy.ExitRules.HasProfitTarget
            ? pending.LimitPrice + (pending.Direction == "long" ? 1m : -1m) * strategy.ExitRules.TargetRMultiple * risk : 0m;
        return new BacktestCandidateTrade(ticker, strategy.StrategyName, pending.Direction, pending.ActiveAtUtc,
            pending.LimitPrice, pending.InitialStopPrice, target, pending.SessionDeadlineUtc, null,
            "session_deadline_pending", risk, completedVolume, StrategyId: strategy.StrategyId, CandidateId: candidateId)
        {
            DecisionStrategyId = strategy.StrategyId,
            IntradayExecution = new(pending.LimitPrice, pending.TickSize, pending.ActiveAtUtc, pending.ExpiresAtUtc,
                pending.SessionDeadlineUtc, pending.PreviousSessionHigh, pending.PreviousSessionLow,
                pending.BreakoutTimestampUtc, pending.ConfirmationTimestampUtc, pending.EntryPattern)
            {
                EntryOrderMode = pending.EntryOrderMode,
                BreakoutTriggerPrice = pending.BreakoutTriggerPrice,
                OpeningRangeHigh = pending.OpeningRangeHigh, OpeningRangeLow = pending.OpeningRangeLow,
                OpeningRangeOpen = pending.OpeningRangeOpen, OpeningRangeClose = pending.OpeningRangeClose,
                OpeningRangeCompletedAtUtc = pending.OpeningRangeCompletedAtUtc,
                OpeningRelativeVolume = pending.OpeningRelativeVolume,
                OpeningVolumeBaselineSampleCount = pending.OpeningVolumeBaselineSampleCount,
                MaxFilledParentTradesPerSession = pending.MaxFilledParentTradesPerSession,
                RequireRangeReturnBeforeReentry = pending.RequireRangeReturnBeforeReentry
            },
            ExecutionReplay = new(ExecutionReplayPolicy.ForEntryMode(pending.EntryOrderMode), pending.BreakoutTimestampUtc,
                pending.ConfirmationTimestampUtc, pending.SessionDeadlineUtc, [])
        };
    }

    // Index preceding sessions once, requiring explicit closed dates between consecutive trading sessions.
    private static IReadOnlyDictionary<DateOnly, DateOnly> IntradayPreviousSessionDates(IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules)
    {
        var result = new Dictionary<DateOnly, DateOnly>();
        DateOnly? previousTradingDay = null;
        DateOnly? previousCalendarDay = null;
        foreach (var pair in schedules.OrderBy(pair => pair.Key))
        {
            if (previousCalendarDay is { } prior && pair.Key != prior.AddDays(1)) previousTradingDay = null;
            if (pair.Value.IsTradingDay)
            {
                if (previousTradingDay is { } tradingDay) result[pair.Key] = tradingDay;
                previousTradingDay = pair.Key;
            }
            previousCalendarDay = pair.Key;
        }
        return result;
    }

    // Filter regular bars using provider session bounds, including holidays, early closes and historical daylight saving time.
    private static bool IsIntradayRegularBar(OhlcvBar bar,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(bar.Timestamp, zone);
        return schedules.TryGetValue(DateOnly.FromDateTime(local.DateTime), out var session) && session.IsTradingDay &&
            TimeOnly.FromDateTime(local.DateTime) >= session.RegularOpen &&
            TimeOnly.FromDateTime(local.AddMinutes(5).DateTime) <= session.RegularClose;
    }

    // Keep source-session grouping explicit in New York even when UTC and local dates differ.
    private static DateOnly IntradaySessionDate(DateTimeOffset timestamp, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, zone).DateTime);

    // Supplies metadata-only IndicatorSnapshots with exact monotonic receipt availability when numeric 5m indicators are skipped (e.g. ORB 2.x).
    private sealed class IntradayMetadataSnapshotResolver
    {
        private readonly IReadOnlyList<OhlcvBar> bars;
        private readonly IIndexedCandleSeries? indexed;
        private readonly IReadOnlyList<DateTimeOffset>? availabilityClocks;
        private readonly DateTimeOffset[]? materializedClocks;
        private readonly MarketEvidenceProfile profile;
        private readonly MarketSourceBasis? sourceBasis;

        public IntradayMetadataSnapshotResolver(
            IReadOnlyList<OhlcvBar> bars,
            MarketEvidenceProfile profile,
            MarketSourceBasis? sourceBasis)
        {
            this.bars = bars;
            this.profile = profile;
            this.sourceBasis = sourceBasis;
            indexed = bars as IIndexedCandleSeries;
            if (bars is ICandleAvailabilitySeries availability)
            {
                availabilityClocks = availability.AvailabilityClocks;
            }
            else
            {
                var clocks = new DateTimeOffset[bars.Count];
                var clock = DateTimeOffset.MinValue;
                var duration = TimeSpan.FromMinutes(5);
                for (var i = 0; i < bars.Count; i++)
                {
                    var bar = bars[i];
                    var completed = bar.Timestamp.Add(duration);
                    var available = bar.KnownAtUtc is { } received && received > completed ? received : completed;
                    if (available > clock) clock = available;
                    clocks[i] = clock;
                }
                materializedClocks = clocks;
            }
        }

        // Resolves the canonical 0-based ordinal of timestamp in the 5m bar series without retaining a full timestamp dictionary.
        public int FindIndex(DateTimeOffset timestamp)
        {
            if (indexed is not null)
            {
                var position = indexed.LowerBoundTimestamp(timestamp);
                return position < bars.Count && bars[position].Timestamp == timestamp ? position : -1;
            }

            var low = 0;
            var high = bars.Count - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var comparison = bars[middle].Timestamp.CompareTo(timestamp);
                if (comparison == 0) return middle;
                if (comparison < 0) low = middle + 1;
                else high = middle - 1;
            }
            return -1;
        }

        // Constructs the exact metadata-only snapshot for the bar at observation with propagated receipt availability preserved.
        public IndicatorSnapshot GetSnapshot(OhlcvBar bar, int observation)
        {
            var availableAtUtc = availabilityClocks is not null
                ? availabilityClocks[observation]
                : materializedClocks![observation];
            return CandleCloseIndicators.CreateMetadataSnapshot(bar, profile, sourceBasis, availableAtUtc);
        }
    }
}
