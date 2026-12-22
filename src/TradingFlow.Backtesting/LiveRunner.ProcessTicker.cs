using System.Collections.Concurrent;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Earnings;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Storage;
using TradingFlow.Data.Catalysts;
using Microsoft.Extensions.Logging;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Risk;
using TradingFlow.Domain.Discovery;
using TradingFlow.Domain.Persistence;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Backtesting;

// Per-ticker live processing (LiveRunner partial split).
public sealed partial class LiveRunner
{
    // Phase 1 per-ticker processing: writes chart state, executes immediate technical/pre-earnings exits and broker
    // trailing-stop updates, evaluates entry qualification, and enqueues qualified live entries for Phase 2 ranked submission.
    private async Task ProcessTickerLiveAsync(
        BacktestRunConfig run,
        StrategyDefinition[] strategies,
        string ticker,
        TickerMarketState marketState,
        CatalystStreamer catalystStreamer,
        EntryMembershipObservation membership,
        EntrySkipAudit entrySkipAudit,
        IReadOnlyCollection<string> activeTickers,
        IReadOnlyCollection<ActiveBrokerOrder> openOrders,
        IReadOnlyCollection<BrokerPosition> openPositions,
        bool brokerStateConfirmedForOrderDecisions,
        bool entriesStopped,
        Lazy<Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>?>> decisionCalendar,
        IEarningsScheduleLookup? pollEarningsLookup,
        ConcurrentBag<PendingRankedLiveEntry> pendingRankedEntries,
        ConcurrentDictionary<string, string> heldTickerLocks,
        CancellationToken cancellationToken,
        IProgress<string>? progress,
        Lazy<Task<VerifiedAfterCloseScreen?>> pollAfterCloseScreen)
    {
        var discoveryAggregate = membership.Eligible;
        var podId = Environment.MachineName;
        var lockAcquired = false;
        var queuedEntryForTicker = false;

        // 0. Acquire Distributed Lock
        if (_lockService != null)
        {
            var acquired = await _lockService.TryAcquireLockAsync(ticker, podId, TimeSpan.FromMinutes(3), cancellationToken);
            if (!acquired)
            {
                logger.LogDebug("Ticker {Ticker} is locked by another pod. Skipping...", ticker);
                return;
            }

            lockAcquired = true;
        }

        try
        {
        var barsByTimeframe = marketState.BarsByTimeframe
            .ToDictionary(
                x => x.Key,
                x => x.Value.OrderBy(bar => bar.Timestamp).ToList(),
                StringComparer.OrdinalIgnoreCase);
        var snapshotsByTimeframe = marketState.SnapshotsByTimeframe
            .ToDictionary(x => x.Key, x => x.Value.ToList(), StringComparer.OrdinalIgnoreCase);

        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<CatalystEvent> catalysts = [];
        CatalystFilterDiagnostics? liveCatalystDiagnostics = null;
        var catalystLoadFailed = false;
        var hasOpenBrokerPosition = openPositions.Any(x =>
            x.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) && x.Qty != 0m);
        var needsHeldPositionNewsMonitoring = hasOpenBrokerPosition &&
            catalystProvider is not null &&
            strategies.Any(s => s.ExitRules.ExitOnAdverseNewsReversal);
        if (run.News.Enabled || needsHeldPositionNewsMonitoring)
        {
            var allBars = barsByTimeframe.Values.SelectMany(x => x).ToArray();
            if (allBars.Length > 0)
            {
                var maxBarTimestamp = allBars.Max(x => x.Timestamp);
                var catalystEndUtc = maxBarTimestamp > now ? maxBarTimestamp : now;
                try
                {
                    catalysts = await catalystStreamer.LoadTickerCatalystsAsync(
                        ticker,
                        allBars.Min(x => x.Timestamp),
                        catalystEndUtc,
                        cancellationToken);
                    liveCatalystDiagnostics = SummarizeAndLogDroppedLiveCatalysts(run.RunName, ticker, catalysts);
                    foreach (var timeframe in snapshotsByTimeframe.Keys)
                    {
                        CatalystSnapshotAttacher.AttachToSnapshots(snapshotsByTimeframe[timeframe], catalysts, cancellationToken);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    catalystLoadFailed = true;
                    catalysts = [];
                    logger.LogWarning(
                        ex,
                        "Live catalyst load failed for {Ticker} on run {RunName}; preserving open-position technical/pre-earnings exits and bracket stops, and blocking news-dependent new entries on this poll.",
                        ticker,
                        run.RunName);
                }
            }
        }
        var completedBarsByTimeframe = barsByTimeframe.ToDictionary(
            pair => pair.Key,
            pair => pair.Value
                .Where(bar => bar.Timestamp.Add(TimeframeParser.Parse(pair.Key)) <= now)
                .ToList(),
            StringComparer.OrdinalIgnoreCase);
        var completedSnapshotsByTimeframe = snapshotsByTimeframe.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<IndicatorSnapshot>)pair.Value
                .Where(snapshot => snapshot.Timestamp.Add(TimeframeParser.Parse(pair.Key)) <= now)
                .ToList(),
            StringComparer.OrdinalIgnoreCase);

        var resultsDir = Path.Combine(run.ResultsRoot, "live", run.RunName, ticker);
        Directory.CreateDirectory(resultsDir);

        // 3. Process Strategies & Write Chart Data
        foreach (var strategy in strategies)
        {
            if (!completedSnapshotsByTimeframe.TryGetValue(strategy.Timeframe, out var snapshots) || snapshots.Count == 0)
                continue;

            if (!completedBarsByTimeframe.TryGetValue(strategy.Timeframe, out var barsList) || barsList.Count == 0)
                continue;

            var lastSnapshot = snapshots[^1];
            var effectiveRelativeVolume = StrategyDecisionBrain.ResolveEntryRelativeVolume(strategy, lastSnapshot);
            var relativeVolumeSource = strategy.EntryRules.MinVolumeSpikeSource.ToConfigValue();

            var chartData = new
            {
                Timestamp = lastSnapshot.Timestamp,
                Ticker = ticker,
                StrategyName = strategy.StrategyName,
                Timeframe = lastSnapshot.Timeframe,
                Close = lastSnapshot.CurrentPrice,
                Atr = lastSnapshot.Atr ?? 0m,
                RelativeVolume = effectiveRelativeVolume,
                SlotRelativeVolume = lastSnapshot.SlotRelativeVolume,
                CalculatedRelativeVolume = lastSnapshot.RelativeVolume,
                RelativeVolumeSource = relativeVolumeSource,
                SlotMedianVolume = lastSnapshot.SlotMedianVolume,
                CumulativeSameTimeMedianVolume = lastSnapshot.CumulativeSameTimeMedianVolume,
                RelativeVolumeSampleCount = lastSnapshot.RelativeVolumeSampleCount,
                SlotRelativeVolumeSampleCount = lastSnapshot.SlotRelativeVolumeSampleCount,
                MarketEvidenceProfileVersion = lastSnapshot.MarketEvidenceProfileVersion,
                RelativeVolumeCohort = lastSnapshot.RelativeVolumeCohort,
                DataFeed = lastSnapshot.DataFeed,
                AdjustmentPolicy = lastSnapshot.AdjustmentPolicy,
                MarketEvidenceReliability = lastSnapshot.MarketEvidenceReliability,
                Volume = lastSnapshot.CurrentVolume,
                Rsi = lastSnapshot.Rsi,
                Vwap = lastSnapshot.Vwap
            };
            var json = System.Text.Json.JsonSerializer.Serialize(chartData);
            await _artifactWriter.WriteTextAsync(Path.Combine(resultsDir, $"{ticker}_chart.json"), json, cancellationToken);

            if (!brokerStateConfirmedForOrderDecisions)
            {
                const string reason = "broker_state_unavailable_for_order_decisions";
                logger.LogWarning(
                    "Skipping order decisions for {Ticker} and {Strategy} because the broker order/position snapshot is incomplete.",
                    ticker,
                    strategy.StrategyName);
                if (_auditRepo is not null)
                {
                    await _auditRepo.SaveAuditAsync(
                        new DecisionAuditRecord
                        {
                            RunName = run.RunName,
                            Ticker = ticker,
                            StrategyName = strategy.StrategyName,
                            Timestamp = DateTimeOffset.UtcNow,
                            Decision = "Skipped",
                            RejectionReason = reason,
                            SignalJson = JsonSerializer.Serialize(new
                            {
                                ticker,
                                strategy = strategy.StrategyName,
                                brokerStateConfirmed = false
                            })
                        },
                        cancellationToken);
                }

                continue;
            }

            IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? loadedSchedulesForExit = null;
            if (strategy.ExitRules.ExitBeforeEarningsClose && !strategy.Session.IsContinuousMarket)
            {
                if (!decisionCalendar.IsValueCreated || !decisionCalendar.Value.IsCompleted)
                {
                    try
                    {
                        loadedSchedulesForExit = await decisionCalendar.Value;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            ex,
                            "Failed to load exchange session schedules for pre-earnings exit checks on {Ticker} {StrategyName}; falling back to weekday session counting.",
                            ticker,
                            strategy.StrategyName);
                    }
                }
                else if (decisionCalendar.Value.IsCompletedSuccessfully)
                {
                    loadedSchedulesForExit = decisionCalendar.Value.Result;
                }
            }
            else if (decisionCalendar.IsValueCreated && decisionCalendar.Value.IsCompletedSuccessfully)
            {
                loadedSchedulesForExit = decisionCalendar.Value.Result;
            }

            var technicalExitHandled = await TrySubmitTechnicalExitAsync(
                run,
                strategy,
                ticker,
                completedBarsByTimeframe,
                completedSnapshotsByTimeframe,
                barsByTimeframe,
                snapshotsByTimeframe,
                catalysts,
                openOrders,
                openPositions,
                pollEarningsLookup,
                loadedSchedulesForExit,
                cancellationToken,
                progress);
            if (technicalExitHandled || entriesStopped)
            {
                continue;
            }

            if (catalystLoadFailed && HistoricalNewsPresenceEvaluation.StrategyUsesNews(strategy))
            {
                const string reason = "catalyst_provider_unavailable";
                logger.LogWarning(
                    "Skipping live entry for {Ticker} {StrategyName}: {Reason}",
                    ticker,
                    strategy.StrategyName,
                    reason);
                progress?.Report($"Skipped {ticker}: {reason}");
                await SaveLiveEntryRejectionAuditAsync(
                    run.RunName,
                    ticker,
                    strategy.StrategyName,
                    now,
                    reason,
                    JsonSerializer.Serialize(new { ticker, strategy = strategy.StrategyName, reason }),
                    cancellationToken);
                continue;
            }

            if (run.News.Enabled &&
                liveCatalystDiagnostics is { TotalLoaded: > 0, UsableCount: 0 } &&
                HistoricalNewsPresenceEvaluation.StrategyUsesNews(strategy))
            {
                var reason = FormatLiveCatalystProvenanceUnavailableReason(liveCatalystDiagnostics);
                logger.LogWarning(
                    "Skipping live entry for {Ticker} {StrategyName}: {Reason}",
                    ticker,
                    strategy.StrategyName,
                    reason);
                progress?.Report($"Skipped {ticker}: {reason}");
                await SaveLiveEntryRejectionAuditAsync(
                    run.RunName,
                    ticker,
                    strategy.StrategyName,
                    now,
                    reason,
                    JsonSerializer.Serialize(new
                    {
                        ticker,
                        strategy = strategy.StrategyName,
                        catalystDiagnostics = liveCatalystDiagnostics
                    }),
                    cancellationToken);
                continue;
            }

            if (!HasEntryMembership(run, ticker, discoveryAggregate, now))
            {
                await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                    new EntryCheck("before_entry_decision", now), cancellationToken);
                continue;
            }

            // Each strategy evaluates only the members of its own reviewed screen. Exposure was handled above.
            var afterCloseScreen = await pollAfterCloseScreen.Value.WaitAsync(cancellationToken);
            var strategyScreenRejection = GetAfterCloseStrategyScreenRejection(run, strategy, ticker, afterCloseScreen, out var screenDetail);
            if (strategyScreenRejection is not null)
            {
                await SaveLiveEntryRejectionAuditAsync(
                    run.RunName,
                    ticker,
                    strategy.StrategyName,
                    now,
                    strategyScreenRejection,
                    JsonSerializer.Serialize(new
                    {
                        ticker,
                        strategy = strategy.StrategyName,
                        strategyId = strategy.StrategyId,
                        reason = strategyScreenRejection,
                        detail = screenDetail,
                        targetSessionDate = afterCloseScreen?.Screen?.TargetSessionDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    }),
                    cancellationToken);
                continue;
            }

            // Check for existing position/order limits
            var activeCount = activeTickers.Count(t => t.Equals(ticker, StringComparison.OrdinalIgnoreCase));
            if (run.Portfolio.MaxOpenTradesPerTicker > 0 && activeCount >= run.Portfolio.MaxOpenTradesPerTicker)
            {
                var reason = $"max_open_trades_per_ticker_reached (Actual: {activeCount}, Allowed: {run.Portfolio.MaxOpenTradesPerTicker})";
                logger.LogDebug("Skipping {Ticker} because {Count} open position(s) or order(s) already exist, hitting the limit of {Max}.", ticker, activeCount, run.Portfolio.MaxOpenTradesPerTicker);
                if (_auditRepo != null)
                {
                    await _auditRepo.SaveAuditAsync(new TradingFlow.Domain.Audit.DecisionAuditRecord
                    {
                        RunName = run.RunName,
                        Ticker = ticker,
                        StrategyName = strategy.StrategyName,
                        Timestamp = DateTimeOffset.UtcNow,
                        Decision = "Skipped",
                        RejectionReason = reason,
                        SignalJson = JsonSerializer.Serialize(new
                        {
                            ticker,
                            strategy = strategy.StrategyName,
                            activeCount,
                            maxOpenTradesPerTicker = run.Portfolio.MaxOpenTradesPerTicker
                        })
                    }, cancellationToken);
                }

                continue;
            }

            // Per stock: the benchmark, under the Nasdaq home-market rule the listing (from the broker's asset record) and QQQ,
            // causal T-1 broad market breadth when required, and with VIX sizing the previous session's VIX close.
            IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Universe.MarketBreadthObservation>? liveBreadth =
                afterCloseScreen?.Screen is { IsUsable: true, Breadth: { } breadthObs }
                    ? new Dictionary<DateOnly, TradingFlow.Engine.Universe.MarketBreadthObservation> { [breadthObs.SessionDate] = breadthObs }
                    : null;
            var regimeDecision = strategy.Regime is not { IsActive: true } regimeRule ? RegimeEntryDecision.Allowed :
                await _regimeGate.EntryDecisionAsync(regimeRule, provider, run.Intervals, now, ticker, _brokerClient, cancellationToken, liveBreadth);
            var regimeRejection = regimeDecision.Rejection;
            var regimeOn = regimeRejection is null;

            if (_candidateDecisions is null || _executionRunContext is null)
            {
                throw new InvalidOperationException(
                    "Live strategy admission requires durable candidate persistence and execution provenance.");
            }

            if (!runtimeStrategies.TryGetValue(strategy, out var runtimeStrategy))
            {
                throw new UnauthorizedAccessException(
                    $"Strategy '{strategy.StrategyId}' has no exact runtime authorization identity.");
            }

            var decisionTimestamp = now;
            var setupAvailableAtUtc = lastSnapshot.Timestamp.Add(ParseTimeframe(strategy.Timeframe));
            IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null;
            if (!strategy.Session.IsContinuousMarket)
            {
                try
                {
                    schedules = await decisionCalendar.Value;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // The poll records the shared calendar failure after all technical exits have run.
                    continue;
                }
            }
            var entryWindow = NextRegularOpenEntryWindow.Resolve(strategy, lastSnapshot.Timestamp, schedules);
            if (entryWindow is not null)
            {
                // Late provider receipt cannot move the opportunity to another session.
                var received = barsList.LastOrDefault(bar => bar.Timestamp == lastSnapshot.Timestamp)?.KnownAtUtc;
                if (received > setupAvailableAtUtc) setupAvailableAtUtc = received.Value;
                if (now >= entryWindow.EndUtc || setupAvailableAtUtc >= entryWindow.EndUtc)
                {
                    await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                        new EntryCheck("entry_window", now, entryWindow.EndUtc, SetupDeadlineElapsed: true,
                            EntryWindow: entryWindow, SetupAvailableAtUtc: setupAvailableAtUtc), cancellationToken);
                    continue;
                }
                if (now < entryWindow.OpenUtc || now < setupAvailableAtUtc) continue;
            }
            var candidateExpiresAtUtc = entryWindow?.EndUtc ??
                PaperDecisionCalendar.ResolveExpiry(setupAvailableAtUtc, strategy, schedules);
            if (candidateExpiresAtUtc <= setupAvailableAtUtc)
            {
                continue;
            }

            var sourceDiscovery = discoveryAggregate is null
                ? StrategyDecisionRequestAssembler.CreateConfiguredLiveDiscovery(
                    _executionRunContext.RunId,
                    ticker,
                    _executionRunContext.StartedAtUtc,
                    candidateExpiresAtUtc)
                : StrategyDecisionRequestAssembler.CreateLiveDiscovery(discoveryAggregate);
            var discovery = sourceDiscovery with
            {
                IsPersisted = false,
                ExpiresAtUtc = candidateExpiresAtUtc
            };
            var universeEvidence = new StrategyEligibilityEvidence(
                discovery.IsActive,
                discoveryAggregate is null ? "configured_run_universe" : "durable_discovery_universe",
                discovery.AggregateId.ToString("N"),
                discovery.ObservedAtUtc,
                JsonSerializer.Serialize(new
                {
                    eligible = discovery.IsActive,
                    discovery.AggregateId,
                    discovery.AggregateVersion,
                    discovery.Sources
                }));
            var regimeEvidence = new StrategyEligibilityEvidence(
                regimeOn,
                "shared_regime_gate",
                strategy.Regime is { IsActive: true }
                    ? $"{strategy.Regime.EvidenceRule}:{now:O}"
                    : $"not-required:{now:O}",
                now,
                // The VIX reading and the market traffic light (with the risk scale they set) are recorded only for
                // strategies that use them, so other strategies' evidence is unchanged.
                SerializeRegimeEvidence(strategy, regimeOn, regimeRejection, regimeDecision));
            var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(
                strategy.StrategyId,
                strategy.Timeframe,
                lastSnapshot.Timestamp);
            IReadOnlyList<OhlcvBar>? factorReference = null;
            IReadOnlyList<DateOnly>? factorSessions = null;
            if (strategy.EntryRules.TechnicalFactor is { Metric: TechnicalFactorRules.RelativeRoc } factor)
            {
                factorReference = await _regimeGate.LoadBenchmarkDailyBarsAsync(provider, factor.BenchmarkSymbol,
                    ["1d"], now.AddDays(-Math.Max(400, factor.LookbackBars * 3)), now, cancellationToken);
                if (provider is not IMarketSessionScheduleProvider calendarProvider)
                    throw new InvalidDataException("Relative strength requires an authoritative calendar.");
                var calendar = await calendarProvider.LoadMarketSessionSchedulesAsync(
                    DateOnly.FromDateTime(now.AddDays(-400).UtcDateTime), DateOnly.FromDateTime(now.UtcDateTime).AddDays(1), cancellationToken);
                factorSessions = TechnicalFactorCalculator.ExpectedCompletedSessions(calendar, now, factor.LookbackBars + 1);
            }
            var earningsContext = ResolveLiveEarningsContext(
                strategy,
                ticker,
                lastSnapshot.Timestamp,
                now,
                pollEarningsLookup,
                schedules);
            var decisionRequest = StrategyDecisionRequestAssembler.Create(
                runtimeStrategy,
                ticker,
                completedBarsByTimeframe.ToDictionary(
                    pair => pair.Key,
                    pair => (IReadOnlyList<OhlcvBar>)pair.Value,
                    StringComparer.OrdinalIgnoreCase),
                completedSnapshotsByTimeframe,
                catalysts,
                now,
                discovery,
                universeEvidence,
                regimeEvidence,
                StrategyCandidateState.Discovered,
                0,
                setupKey,
                setupAvailableAtUtc,
                candidateExpiresAtUtc,
                run.Engine.IndicatorWarmupBars,
                _executionRunContext.RunId, factorReference, factorSessions,
                await StrategyDecisionRequestAssembler.ResolveDrawdownContextAsync(_decisionContextProvider,
                    ticker, now, completedBarsByTimeframe.ToDictionary(pair => pair.Key,
                        pair => (IReadOnlyList<OhlcvBar>)pair.Value, StringComparer.OrdinalIgnoreCase), run.Mode,
                    cancellationToken),
                sessionSchedules: schedules,
                earningsContext: earningsContext);
            // Source membership may expire while loading regime or decision context.
            var evaluationTime = _timeProvider.GetUtcNow();
            if (entryWindow is not null && evaluationTime < entryWindow.OpenUtc) continue;
            if (entryWindow is not null && !entryWindow.Contains(evaluationTime))
            {
                await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                    new EntryCheck("entry_window", evaluationTime, entryWindow.EndUtc, SetupDeadlineElapsed: true,
                        EntryWindow: entryWindow, SetupAvailableAtUtc: setupAvailableAtUtc), cancellationToken);
                continue;
            }
            if (!HasEntryMembership(run, ticker, discoveryAggregate, evaluationTime))
            {
                await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                    new EntryCheck("before_candidate_evaluation", evaluationTime, candidateExpiresAtUtc),
                    cancellationToken);
                continue;
            }

            var persistedDecision = await _candidateDecisions.EvaluateAsync(
                CreateProductionRun(_executionRunContext),
                decisionRequest,
                cancellationToken);
            if (persistedDecision.WasAlreadyTerminal || persistedDecision.Decision is null)
            {
                continue;
            }

            var decision = persistedDecision.Decision;
            var signalJson = decision.CanonicalDecisionJson;
            if (!persistedDecision.IsNewTrigger ||
                decision.Signal is not { } signal ||
                decision.OrderPlan is not { } canonicalOrderPlan)
            {
                var reason = decision.NoEntryReason ?? decision.State.ToString();
                progress?.Report($"Evaluated {strategy.StrategyName} for {ticker}: {reason}.");
                if (_auditRepo is not null)
                {
                    await _auditRepo.SaveAuditAsync(new DecisionAuditRecord
                    {
                        RunName = run.RunName,
                        Ticker = ticker,
                        StrategyName = strategy.StrategyName,
                        Timestamp = decisionTimestamp,
                        Decision = decision.State == StrategyCandidateState.Armed ? "Armed" : "Rejected",
                        RejectionReason = reason,
                        SignalJson = signalJson
                    }, cancellationToken);
                }

                continue;
            }

            if (!canonicalOrderPlan.Direction.Equals("long", StringComparison.OrdinalIgnoreCase))
            {
                var reason = "live_short_execution_not_authorized";
                if (_brokerClient is not null)
                {
                    AssetTradingEligibility? eligibility = null;
                    try
                    {
                        eligibility = await _brokerClient.GetEligibilityAsync(ticker, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            ex,
                            "Broker short-borrow eligibility lookup failed for {Ticker}; failing closed as {Reason}.",
                            ticker,
                            ShortBorrowEligibility.NotEasyToBorrowReason);
                        eligibility = null;
                    }

                    if (!ShortBorrowEligibility.IsShortableAndEasyToBorrow(eligibility))
                    {
                        reason = ShortBorrowEligibility.NotEasyToBorrowReason;
                    }
                }

                if (_auditRepo is not null)
                {
                    await _auditRepo.SaveAuditAsync(new DecisionAuditRecord
                    {
                        RunName = run.RunName,
                        Ticker = ticker,
                        StrategyName = strategy.StrategyName,
                        Timestamp = decisionTimestamp,
                        Decision = "Rejected",
                        RejectionReason = reason,
                        SignalJson = signalJson
                    }, cancellationToken);
                }

                continue;
            }

            var signalDirection = canonicalOrderPlan.Direction;

            var orderSignal = StrategyDecisionRequestAssembler.CreateExecutionSignal(
                signal,
                canonicalOrderPlan,
                completedSnapshotsByTimeframe[strategy.Execution.Timeframe]);

                var msg = $"LIVE SIGNAL: {strategy.StrategyName} {ticker} {signalDirection} at {signal.CurrentPrice} (execution {strategy.Execution.Timeframe}: {orderSignal.CurrentPrice})";
                logger.LogInformation(
                    "Live signal generated for {Ticker} {StrategyName} {Direction} at {SignalPrice}; execution price {ExecutionPrice} from {ExecutionTimeframe}.",
                    ticker,
                    strategy.StrategyName,
                    signalDirection,
                    signal.CurrentPrice,
                    orderSignal.CurrentPrice,
                    strategy.Execution.Timeframe);
                progress?.Report(msg);
                _auditor.LogEvent(ticker, strategy.StrategyName, lastSnapshot.Timestamp, ExecutionState.SignalGenerated, msg);

                if (_auditRepo != null)
                {
                    await _auditRepo.SaveAuditAsync(new TradingFlow.Domain.Audit.DecisionAuditRecord
                    {
                        RunName = run.RunName,
                        Ticker = ticker,
                        StrategyName = strategy.StrategyName,
                        Timestamp = decisionTimestamp,
                        Decision = "Accepted",
                        RejectionReason = null,
                        SignalJson = signalJson
                    }, cancellationToken);
                }

                // Enqueue qualified entry for Phase 2 deterministic ranked submission when broker routing is enabled.
                if (_brokerClient != null && !run.Execution.DryRun && run.Execution.AllowLiveOrders)
                {
                    var selectionScore = PortfolioCandidateRanker.ResolveSelectionScore(strategy, signal);
                    var warmObservation = ResolveLatestWarmMarketObservation(barsByTimeframe, strategy.Execution.Timeframe);
                    var liveMarketPrice = warmObservation?.Price ?? lastSnapshot.CurrentPrice;
                    var liveMarketPriceTimestampUtc = warmObservation?.TimestampUtc;
                    pendingRankedEntries.Add(new PendingRankedLiveEntry(
                        selectionScore,
                        runtimeStrategy,
                        strategy,
                        ticker,
                        lastSnapshot,
                        completedBarsByTimeframe,
                        completedSnapshotsByTimeframe,
                        canonicalOrderPlan,
                        orderSignal,
                        regimeDecision,
                        discovery,
                        discoveryAggregate,
                        membership,
                        entryWindow,
                        setupAvailableAtUtc,
                        candidateExpiresAtUtc,
                        decisionTimestamp,
                        persistedDecision,
                        signalJson,
                        liveMarketPrice,
                        liveMarketPriceTimestampUtc));
                    queuedEntryForTicker = true;
                }
        }
        }
        finally
        {
            if (lockAcquired && _lockService != null)
            {
                if (queuedEntryForTicker)
                {
                    heldTickerLocks[ticker] = podId;
                }
                else
                {
                    await ReleaseTickerLockSafeAsync(ticker, podId);
                }
            }
        }
    }

    // Phase 2 ranked live submission: sorts all qualified entries from Phase 1 by PortfolioCandidateRanker score
    // descending, then ticker (OrdinalIgnoreCase) and strategy ID (Ordinal) ascending — matching backtest admission
    // order identically — rechecks strategy-screen membership right before broker submission, and submits sequentially.
    private async Task SubmitRankedLiveEntriesAsync(
        BacktestRunConfig run,
        ConcurrentBag<PendingRankedLiveEntry> pendingEntries,
        IReadOnlyCollection<string> activeTickers,
        EntrySkipAudit entrySkipAudit,
        LiveSessionEntryQuota sessionEntryQuota,
        LiveCashReserveTracker cashReserveTracker,
        PendingOpenEntryNotionalEstimate pendingOpenBuyNotional,
        ConcurrentDictionary<string, string> tickerFailures,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        if (pendingEntries.IsEmpty)
        {
            return;
        }

        var intraPollActiveCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var activeTicker in activeTickers)
        {
            intraPollActiveCounts[activeTicker] = intraPollActiveCounts.GetValueOrDefault(activeTicker) + 1;
        }

        var rankedEntries = pendingEntries
            .OrderByDescending(entry => entry.SelectionScore)
            .ThenBy(entry => entry.Ticker, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Strategy.StrategyId, StringComparer.Ordinal)
            .ToArray();

        // Read after ranking on the actual clock. Each durable dispatch then checks once more before a broker POST.
        var submitAfterCloseScreen = await LoadPollAfterCloseScreenAsync(_timeProvider.GetUtcNow(), cancellationToken);
        foreach (var entry in rankedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var preSubmitScreenRejection = GetAfterCloseStrategyScreenRejection(
                run, entry.Strategy, entry.Ticker, submitAfterCloseScreen, out var screenDetail);
            if (preSubmitScreenRejection is not null)
            {
                logger.LogInformation(
                    "Blocked live entry for {Ticker} {StrategyName} at pre-submit screen recheck: {Reason}. {Detail}",
                    entry.Ticker,
                    entry.Strategy.StrategyName,
                    preSubmitScreenRejection,
                    screenDetail);
                await SaveLiveEntryRejectionAuditAsync(
                    run.RunName,
                    entry.Ticker,
                    entry.Strategy.StrategyName,
                    entry.DecisionTimestamp,
                    preSubmitScreenRejection,
                    JsonSerializer.Serialize(new { detail = screenDetail, targetSessionDate = submitAfterCloseScreen?.Screen?.TargetSessionDate,
                        reviewedSessionDate = _reviewedScreen?.TargetSessionDate }),
                    cancellationToken);
                continue;
            }

            var currentTickerActiveCount = intraPollActiveCounts.GetValueOrDefault(entry.Ticker);
            if (run.Portfolio.MaxOpenTradesPerTicker > 0 &&
                currentTickerActiveCount >= run.Portfolio.MaxOpenTradesPerTicker)
            {
                var reason = $"max_open_trades_per_ticker_reached (Actual: {currentTickerActiveCount}, Allowed: {run.Portfolio.MaxOpenTradesPerTicker})";
                logger.LogDebug(
                    "Skipping queued entry for {Ticker} {StrategyName} because {Count} open/submitted position(s) reached the per-ticker limit of {Max}.",
                    entry.Ticker,
                    entry.Strategy.StrategyName,
                    currentTickerActiveCount,
                    run.Portfolio.MaxOpenTradesPerTicker);
                await SaveLiveEntryRejectionAuditAsync(
                    run.RunName,
                    entry.Ticker,
                    entry.Strategy.StrategyName,
                    entry.DecisionTimestamp,
                    reason,
                    entry.SignalJson,
                    cancellationToken);
                continue;
            }

            try
            {
                var submitted = await SubmitPlannedLiveEntryAsync(
                    run,
                    entry.RuntimeStrategy,
                    entry.Strategy,
                    entry.Ticker,
                    entry.LastSnapshot,
                    entry.CompletedBarsByTimeframe,
                    entry.CompletedSnapshotsByTimeframe,
                    entry.CanonicalOrderPlan,
                    entry.OrderSignal,
                    entry.RegimeDecision,
                    entry.Discovery,
                    entry.DiscoveryAggregate,
                    entry.Membership,
                    entrySkipAudit,
                    entry.EntryWindow,
                    entry.SetupAvailableAtUtc,
                    entry.CandidateExpiresAtUtc,
                    entry.DecisionTimestamp,
                    entry.PersistedDecision,
                    entry.SignalJson,
                    entry.LiveMarketPrice,
                    entry.LiveMarketPriceTimestampUtc,
                    sessionEntryQuota,
                    cashReserveTracker,
                    pendingOpenBuyNotional,
                    cancellationToken,
                    progress);
                if (submitted)
                {
                    intraPollActiveCounts[entry.Ticker] = currentTickerActiveCount + 1;
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var reason = LivePipelineHealth.DescribeFailure(exception);
                tickerFailures[entry.Ticker] = reason;
                logger.LogWarning(exception, "Ranked live entry submission failed for {Ticker}; continuing with remaining entries.", entry.Ticker);
                progress?.Report($"Ticker {entry.Ticker} submission failed: {reason}");
                await SaveTickerPipelineAuditsAsync(run, [entry.Strategy], entry.Ticker, reason, marketEvidenceUnavailable: false, cancellationToken);
            }
        }
    }

    // Performs one async batched earnings schedule prefetch per poll when any active strategy enables earnings rules
    // and the configured lookup supports async batch prefetching, avoiding sync-over-async blocking and N+1 DB reads.
    // On prefetch failure, logs once and returns UnavailableEarningsScheduleLookup so entries fail closed safely.
    private async Task<IEarningsScheduleLookup?> PrefetchPollEarningsScheduleAsync(
        BacktestRunConfig run,
        StrategyDefinition[] strategies,
        IReadOnlyCollection<string> iterationTickers,
        DateTimeOffset pollTimeUtc,
        CancellationToken cancellationToken)
    {
        if (!strategies.Any(EarningsProximityCalculator.StrategyUsesEarningsRules))
        {
            return null;
        }

        if (_earningsScheduleLookup is null)
        {
            return null;
        }

        if (_earningsScheduleLookup is not IPollEarningsSchedulePrefetcher prefetcher)
        {
            return _earningsScheduleLookup;
        }

        var exchangeTimezone = ResolveExchangeTimezone(strategies);
        var pollExchangeDate = EarningsProximityCalculator.ResolveExchangeDate(pollTimeUtc, exchangeTimezone);
        // Start 7 calendar days prior so completed daily setup bars spanning weekends or 3-4 day holidays are always covered.
        var fromDate = pollExchangeDate.AddDays(-7);
        var maxExcludeDays = strategies.Max(strategy => strategy.EntryRules.ExcludeDaysBeforeEarnings ?? 0);
        var anyExitBeforeClose = strategies.Any(strategy => strategy.ExitRules.ExitBeforeEarningsClose);
        var toDate = EarningsProximityCalculator.ResolveLookupEndDate(
            pollExchangeDate,
            maxExcludeDays > 0 ? maxExcludeDays : null,
            anyExitBeforeClose);

        try
        {
            return await prefetcher.PrefetchAsync(iterationTickers, fromDate, toDate, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Per-poll earnings schedule prefetch failed for {RunName} ({TickerCount} ticker(s), {FromDate}..{ToDate}); " +
                "blocking new entries fail-closed with earnings_schedule_unavailable while allowing exits to proceed.",
                run.RunName,
                iterationTickers.Count,
                fromDate,
                toDate);
            return UnavailableEarningsScheduleLookup.Instance;
        }
    }

    // Resolves point-in-time upcoming earnings proximity for a live/paper entry using the shared entry decision clock
    // (aligning completed daily bar D identically with backtest) and the per-poll prefetched earnings lookup.
    // Fails closed (ScheduleUnavailable = true) whenever a strategy enables earnings rules and the lookup is missing or fails.
    private StrategyEarningsContext? ResolveLiveEarningsContext(
        StrategyDefinition strategy,
        string ticker,
        DateTimeOffset setupBarTimestamp,
        DateTimeOffset asOfUtc,
        IEarningsScheduleLookup? pollEarningsLookup,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules)
    {
        if (!EarningsProximityCalculator.StrategyUsesEarningsRules(strategy))
        {
            return null;
        }

        if (pollEarningsLookup is UnavailableEarningsScheduleLookup)
        {
            return new StrategyEarningsContext(null, null, null, ScheduleUnavailable: true);
        }

        if (pollEarningsLookup is null)
        {
            logger.LogError(
                "Earnings schedule lookup is not configured for {Ticker} {StrategyName}; blocking new entries fail-closed with earnings_schedule_unavailable.",
                ticker,
                strategy.StrategyName);
            return new StrategyEarningsContext(null, null, null, ScheduleUnavailable: true);
        }

        try
        {
            var (decisionDate, resolvedAsOfUtc) = EarningsProximityCalculator.ResolveEntryDecisionClock(
                strategy,
                setupBarTimestamp,
                asOfUtc,
                schedules,
                isLive: true);
            var lookupEndDate = EarningsProximityCalculator.ResolveLookupEndDate(
                decisionDate,
                strategy.EntryRules.ExcludeDaysBeforeEarnings,
                strategy.ExitRules.ExitBeforeEarningsClose);
            var events = pollEarningsLookup.GetKnownUpcomingEarnings(ticker, resolvedAsOfUtc, decisionDate, lookupEndDate);
            var proximity = EarningsProximityCalculator.FindNearestKnownUpcoming(decisionDate, resolvedAsOfUtc, events, schedules);
            return new StrategyEarningsContext(
                proximity?.TradingSessionsAway,
                proximity?.ReportDateExchange,
                proximity?.ReleaseWindow,
                ScheduleUnavailable: false);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Earnings schedule lookup failed for {Ticker} {StrategyName}; blocking new entries fail-closed with earnings_schedule_unavailable.",
                ticker,
                strategy.StrategyName);
            return new StrategyEarningsContext(null, null, null, ScheduleUnavailable: true);
        }
    }

    // Sentinel lookup returned for a poll when async earnings prefetch threw, signaling fail-closed entry blocking
    // without repeating per-ticker error stack traces.
    private sealed class UnavailableEarningsScheduleLookup : IEarningsScheduleLookup
    {
        public static readonly UnavailableEarningsScheduleLookup Instance = new();

        public EarningsScheduleCoverage? Coverage => null;

        public IReadOnlyList<EarningsScheduleEntry> GetKnownUpcomingEarnings(
            string ticker,
            DateTimeOffset asOfUtc,
            DateOnly fromExchangeDate,
            DateOnly toExchangeDate) =>
            throw new InvalidOperationException("Per-poll earnings schedule prefetch failed.");
    }

    // Releases all ticker locks retained from Phase 1 after Phase 2 ranked submission completes or aborts.
    private async Task ReleaseHeldTickerLocksAsync(ConcurrentDictionary<string, string> heldTickerLocks)
    {
        if (_lockService is null || heldTickerLocks.IsEmpty)
        {
            return;
        }

        foreach (var (ticker, podId) in heldTickerLocks)
        {
            await ReleaseTickerLockSafeAsync(ticker, podId);
        }
    }

    // Releases one ticker lock best-effort so a transient lock-store error never masks poll results.
    private async Task ReleaseTickerLockSafeAsync(string ticker, string podId)
    {
        if (_lockService is null)
        {
            return;
        }

        try
        {
            await _lockService.ReleaseLockAsync(ticker, podId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release ticker lock for {Ticker}. It will expire by TTL.", ticker);
        }
    }

    // Immutable Phase 1 entry candidate awaiting deterministic Phase 2 ranked submission.
    private sealed record PendingRankedLiveEntry(
        decimal SelectionScore,
        AuthorizedRuntimeStrategy RuntimeStrategy,
        StrategyDefinition Strategy,
        string Ticker,
        IndicatorSnapshot LastSnapshot,
        IReadOnlyDictionary<string, List<OhlcvBar>> CompletedBarsByTimeframe,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> CompletedSnapshotsByTimeframe,
        StrategyOrderPlan CanonicalOrderPlan,
        TradeSignal OrderSignal,
        RegimeEntryDecision RegimeDecision,
        StrategyDiscoveryEvidence Discovery,
        ActiveDiscoveryAggregate? DiscoveryAggregate,
        EntryMembershipObservation Membership,
        NextRegularOpenEntryWindow? EntryWindow,
        DateTimeOffset SetupAvailableAtUtc,
        DateTimeOffset CandidateExpiresAtUtc,
        DateTimeOffset DecisionTimestamp,
        PersistedStrategyDecision PersistedDecision,
        string SignalJson,
        decimal LiveMarketPrice,
        DateTimeOffset? LiveMarketPriceTimestampUtc);

    // The exact same row is checked at startup and when candidate evidence is journaled.
    internal static ProductionRun CreateProductionRun(ExecutionRunContext context) => new()
    {
        RunId = context.RunId,
        SchemaVersion = 1,
        ConfigHash = context.ConfigHash,
        CodeVersion = context.CodeVersion,
        Profile = context.Profile,
        Status = "running",
        StartedAtUtc = context.StartedAtUtc,
        UniverseSnapshotId = context.UniverseSnapshotId,
        DecisionRunId = context.DecisionRunId
    };

    public const string AfterCloseStrategyScreenSource = "after_close_strategy_screen";
    public const string StrategyScreenNotEligibleReason = PaperScreenEntry.NotEligible;
    public const string StrategyScreenUnavailableReason = PaperScreenEntry.Unavailable;

    // Loads the current verified session once per evaluation pass while allowing exits after a failed screen read.
    private async Task<VerifiedAfterCloseScreen?> LoadPollAfterCloseScreenAsync(
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken)
    {
        if (_afterCloseScreenVerifier is null) return null;
        try
        {
            return await _afterCloseScreenVerifier.LoadAsync(asOfUtc, nextSessionForReview: false, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not verify the current New York session's after-close screen at {ObservedAtUtc}.", asOfUtc);
            return new(null, "The after-close screen could not be read. New entries require a verified capture.");
        }
    }

    // Returns true when the paper run explicitly opted into broad-policy per-strategy after-close screening.
    internal static bool IsAfterCloseStrategyScreenRun(BacktestRunConfig run) =>
        run.Universe?.ResolvedSource?.Equals(AfterCloseStrategyScreenSource, StringComparison.OrdinalIgnoreCase) == true ||
        run.Universe?.CandidateSource?.Equals(AfterCloseStrategyScreenSource, StringComparison.OrdinalIgnoreCase) == true;

    // Matches the current proof to the run's approved artifact and review before evaluating or ranking a symbol.
    internal string? GetAfterCloseStrategyScreenRejection(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        string ticker,
        VerifiedAfterCloseScreen? screen,
        out string? detail)
    {
        detail = null;
        runtimeStrategies.TryGetValue(strategy, out var runtime);
        if (!IsAfterCloseStrategyScreenRun(run) && _afterCloseScreenVerifier is null &&
            !HistoricalStrategyScreen.RequiresHistoricalScreen(strategy, runtime?.Identity))
            return null;
        if (runtime is null)
        {
            detail = "The running strategy has no exact authorized version and content hash.";
            return StrategyScreenUnavailableReason;
        }
        var refusal = PaperScreenEntry.Check(screen, _reviewedScreen, runtime.Identity, ticker, out detail);
        if (refusal is not null) return refusal;
        if (_reviewedEligibleTickers?.Contains(ticker) == true) return null;
        detail = $"{ticker} was not in the stock group intersection reviewed for the current trading session.";
        return StrategyScreenNotEligibleReason;
    }

    // A symbol retained for broker exposure has no automatic entry membership.
    // The nightly screen cannot admit a symbol without current approved discovery membership.
    private bool HasEntryMembership(
        BacktestRunConfig run, string ticker, ActiveDiscoveryAggregate? aggregate, DateTimeOffset asOfUtc) =>
        _discoverySession is null
            ? run.Tickers.Contains(ticker, StringComparer.OrdinalIgnoreCase)
            : aggregate is not null && aggregate.Sources.Any(source =>
                !source.IsDiagnostic && source.ObservedAtUtc <= asOfUtc && source.ExpiresAtUtc > asOfUtc);

    private readonly record struct EntryMembershipObservation(
        ActiveDiscoveryAggregate? Current,
        ActiveDiscoveryAggregate? BeforeWarmupRefresh,
        ActiveDiscoveryAggregate? Eligible,
        DateTimeOffset? RefreshedAtUtc,
        bool RefreshFailed,
        IReadOnlyList<DiscoverySourceRefreshFailure> FailedSources)
    {
        // Keep raw membership for audit. Candidate provenance uses only sources
        // that are healthy, non-diagnostic and currently in force.
        public static EntryMembershipObservation Create(
            ActiveDiscoveryAggregate? current,
            ActiveDiscoveryAggregate? beforeWarmupRefresh,
            DateTimeOffset? refreshedAtUtc,
            bool refreshFailed,
            IReadOnlyDictionary<(string Kind, string Key), DiscoverySourceRefreshFailure> failures,
            DateTimeOffset asOfUtc)
        {
            var sources = current?.Sources.Where(source =>
                !source.IsDiagnostic && source.ObservedAtUtc <= asOfUtc && source.ExpiresAtUtc > asOfUtc).ToArray() ?? [];
            var eligible = sources.Where(source => !failures.ContainsKey((source.SourceKind, source.SourceKey))).ToArray();
            var failed = sources.Select(source => failures.GetValueOrDefault((source.SourceKind, source.SourceKey)))
                .OfType<DiscoverySourceRefreshFailure>().ToArray();
            var projection = current is not null && eligible.Length > 0
                ? current with
                {
                    Sources = eligible,
                    LastObservedAtUtc = eligible.Max(source => source.ObservedAtUtc),
                    ExpiresAtUtc = eligible.Max(source => source.ExpiresAtUtc)
                }
                : null;
            return new EntryMembershipObservation(current, beforeWarmupRefresh, projection, refreshedAtUtc, refreshFailed, failed);
        }
    }

    private readonly record struct EntryCheck(
        string Stage,
        DateTimeOffset CheckedAtUtc,
        DateTimeOffset? CandidateExpiresAtUtc = null,
        Guid? CandidateId = null,
        bool SetupDeadlineElapsed = false,
        NextRegularOpenEntryWindow? EntryWindow = null,
        DateTimeOffset? SetupAvailableAtUtc = null,
        string? RefusalReason = null);

    // A single run records the latest skip per symbol, strategy identity and gate.
    private sealed class EntrySkipAudit(
        IDecisionAuditRepository? repository,
        ILogger<LiveRunner> auditLogger,
        string runName,
        Guid? runId,
        IReadOnlyDictionary<StrategyDefinition, AuthorizedRuntimeStrategy> strategies,
        bool usesDiscovery)
    {
        private readonly ConcurrentDictionary<
            (string Ticker, string StrategyId, StrategyArtifactIdentity? Identity, string Stage),
            (DateTimeOffset SetupBarTime, string Reason)> lastSaved = new();

        // Record the gate's actual check time and source evidence after the entry has been skipped.
        public async Task SaveAsync(
            string ticker,
            StrategyDefinition strategy,
            DateTimeOffset setupBarTime,
            EntryMembershipObservation membership,
            EntryCheck check,
            CancellationToken cancellationToken)
        {
            if (repository is null || (!usesDiscovery && !check.SetupDeadlineElapsed && check.RefusalReason is null))
            {
                return;
            }

            var reason = check.RefusalReason ?? (check.SetupDeadlineElapsed && check.EntryWindow is not null ? "entry_window_missed" : check.SetupDeadlineElapsed
                ? "paper_setup_deadline_elapsed_before_order_submission"
                : ResolveMembershipReason(membership, check.CheckedAtUtc));
            var identity = strategies.GetValueOrDefault(strategy)?.Identity;
            var key = (ticker.ToUpperInvariant(), strategy.StrategyId, identity, check.Stage);
            var skip = (setupBarTime, reason);
            // The runner processes a ticker and its strategies sequentially in each poll.
            if (lastSaved.TryGetValue(key, out var previous) && previous == skip)
            {
                return;
            }

            var evidence = membership.Current ?? membership.BeforeWarmupRefresh;
            try
            {
                await repository.SaveAuditAsync(new DecisionAuditRecord
                {
                    RunName = runName,
                    Ticker = ticker,
                    StrategyName = strategy.StrategyName,
                    Timestamp = check.CheckedAtUtc.ToUniversalTime(),
                    Decision = "Skipped",
                    RejectionReason = reason,
                    DeduplicationKey = reason == "entry_window_missed"
                        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                            {
                                runId, runName, ticker = ticker.ToUpperInvariant(), strategy.StrategyId,
                                identity, setup = setupBarTime.ToUniversalTime(), reason
                            })))) : null,
                    SignalJson = JsonSerializer.Serialize(new
                    {
                        runId,
                        ticker,
                        strategyId = strategy.StrategyId,
                        strategyIdentity = identity,
                        stage = check.Stage,
                        checkedAtUtc = check.CheckedAtUtc.ToUniversalTime(),
                        setupBarTimeUtc = setupBarTime.ToUniversalTime(),
                        candidateExpiresAtUtc = check.CandidateExpiresAtUtc,
                        entryWindow = check.EntryWindow,
                        entryWindowPolicy = strategy.Execution.EntryWindow,
                        setupAvailableAtUtc = check.SetupAvailableAtUtc,
                        candidateId = check.CandidateId,
                        membershipRefreshedAtUtc = membership.RefreshedAtUtc,
                        membershipRefreshFailed = membership.RefreshFailed,
                        failedDiscoverySources = membership.FailedSources,
                        membershipPresentAfterRefresh = membership.Current is not null,
                        discoveryAggregateId = evidence?.AggregateId,
                        discoveryAggregateVersion = evidence?.Version,
                        sourceEvidence = evidence?.Sources.Select(source => new
                        {
                            source.SourceKind,
                            source.SourceKey,
                            source.LatestSnapshotId,
                            source.ObservedAtUtc,
                            source.ExpiresAtUtc,
                            source.IsDiagnostic
                        })
                    })
                }, cancellationToken);
                lastSaved[key] = skip;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                auditLogger.LogWarning(exception,
                    "Could not save entry skip for {RunName} {Ticker} {StrategyId} at {EntryStage}: {Reason}.",
                    runName, ticker, strategy.StrategyId, check.Stage, reason);
            }
        }

        // A source dropped from the active projection may have expired before the refresh read.
        private static string ResolveMembershipReason(EntryMembershipObservation membership, DateTimeOffset checkedAtUtc)
        {
            if (membership.RefreshFailed)
            {
                return "paper_discovery_refresh_failed_after_warmup";
            }

            if (membership.FailedSources.Count > 0)
            {
                return "paper_discovery_source_refresh_failed";
            }

            var evidence = membership.Current ?? membership.BeforeWarmupRefresh;
            var asOfUtc = membership.Current is null && membership.RefreshedAtUtc is { } refreshedAtUtc
                ? refreshedAtUtc
                : checkedAtUtc;
            if (evidence is not null)
            {
                if (membership.Current is null && evidence.Sources.Any(source =>
                    !source.IsDiagnostic && source.ObservedAtUtc <= asOfUtc && source.ExpiresAtUtc > asOfUtc))
                {
                    return "paper_discovery_membership_removed_after_warmup";
                }
                if (evidence.Sources.Any(source =>
                    !source.IsDiagnostic && source.ObservedAtUtc <= asOfUtc && source.ExpiresAtUtc <= asOfUtc))
                {
                    return "paper_discovery_membership_expired";
                }
                if (evidence.Sources.Count > 0 && evidence.Sources.All(source => source.IsDiagnostic))
                {
                    return "paper_discovery_membership_diagnostic_only";
                }
            }

            return "paper_discovery_membership_unavailable";
        }
    }

    // Plans position size under atomic cash-reserve and session-entry-quota coordination, submits the entry order,
    // returns true when the broker order was submitted, and guarantees any unconfirmed reservation is released in one finally block.
    private async Task<bool> SubmitPlannedLiveEntryAsync(
        BacktestRunConfig run,
        AuthorizedRuntimeStrategy runtimeStrategy,
        StrategyDefinition strategy,
        string ticker,
        IndicatorSnapshot lastSnapshot,
        IReadOnlyDictionary<string, List<OhlcvBar>> completedBarsByTimeframe,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> completedSnapshotsByTimeframe,
        StrategyOrderPlan canonicalOrderPlan,
        TradeSignal orderSignal,
        RegimeEntryDecision regimeDecision,
        StrategyDiscoveryEvidence discovery,
        ActiveDiscoveryAggregate? discoveryAggregate,
        EntryMembershipObservation membership,
        EntrySkipAudit entrySkipAudit,
        NextRegularOpenEntryWindow? entryWindow,
        DateTimeOffset setupAvailableAtUtc,
        DateTimeOffset candidateExpiresAtUtc,
        DateTimeOffset decisionTimestamp,
        PersistedStrategyDecision persistedDecision,
        string signalJson,
        decimal liveMarketPrice,
        DateTimeOffset? liveMarketPriceTimestampUtc,
        LiveSessionEntryQuota sessionEntryQuota,
        LiveCashReserveTracker cashReserveTracker,
        PendingOpenEntryNotionalEstimate pendingOpenBuyNotional,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        // Enforce the shared opening-gap chase/adverse guard and the setup's pivot-extension / stop-width caps against a fresh
        // live warm market price before reserving cash or slots. Fails closed when a strategy enables either check but no
        // price newer than the completed trigger bar has arrived yet.
        if (strategy.Execution.MaxChaseOpenGapR is not null || strategy.Execution.MaxAdverseOpenGapR is not null ||
            OpeningGapEntryGuard.HasFillCaps(strategy))
        {
            var triggerBarEndUtc = lastSnapshot.Timestamp.Add(TimeframeParser.Parse(strategy.Execution.Timeframe)).ToUniversalTime();
            if (liveMarketPriceTimestampUtc is null || liveMarketPriceTimestampUtc.Value.ToUniversalTime() <= triggerBarEndUtc)
            {
                const string staleReason = "opening_gap_guard_live_price_stale";
                logger.LogWarning(
                    "Live entry rejected by opening-gap guard for {Ticker} {StrategyName}: {Reason} (warmPriceAt={WarmPriceAt}, triggerBarEnd={TriggerBarEnd})",
                    ticker,
                    strategy.StrategyName,
                    staleReason,
                    liveMarketPriceTimestampUtc,
                    triggerBarEndUtc);
                progress?.Report($"Skipped {ticker}: {staleReason}");
                await SaveLiveEntryRejectionAuditAsync(run.RunName, ticker, strategy.StrategyName, decisionTimestamp, staleReason, signalJson, cancellationToken);
                return false;
            }

            var isShortPlan = canonicalOrderPlan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
            var plannedStopDistance = strategy.ExitRules.HasProtectiveStop
                ? (isShortPlan
                    ? canonicalOrderPlan.InitialStopPrice - canonicalOrderPlan.TriggerReferencePrice
                    : canonicalOrderPlan.TriggerReferencePrice - canonicalOrderPlan.InitialStopPrice)
                : canonicalOrderPlan.TriggerReferencePrice;
            var entryPriceRejection = OpeningGapEntryGuard.GetRejectionReason(
                    strategy.Execution,
                    isShortPlan,
                    canonicalOrderPlan.TriggerReferencePrice,
                    liveMarketPrice,
                    plannedStopDistance) ??
                OpeningGapEntryGuard.GetFillCapRejectionReason(
                    strategy,
                    isShortPlan,
                    orderSignal.SetupPivotPrice,
                    liveMarketPrice,
                    canonicalOrderPlan.InitialStopPrice);
            if (entryPriceRejection is { } openingGapRejection)
            {
                logger.LogWarning("Live entry rejected by opening-gap guard for {Ticker} {StrategyName}: {Reason}", ticker, strategy.StrategyName, openingGapRejection);
                progress?.Report($"Skipped {ticker}: {openingGapRejection}");
                await SaveLiveEntryRejectionAuditAsync(run.RunName, ticker, strategy.StrategyName, decisionTimestamp, openingGapRejection, signalJson, cancellationToken);
                return false;
            }
        }

        progress?.Report($"Calculating position size for {ticker}...");
        if (_brokerClient is not IBrokerAccountProvider accountProvider)
        {
            throw new InvalidOperationException(
                "Broker account equity is unavailable; live sizing fails closed.");
        }

        if (!completedBarsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionBars) ||
            !completedSnapshotsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionSnapshots) ||
            executionBars.Count == 0 ||
            executionSnapshots.Count == 0)
        {
            throw new InvalidOperationException(
                $"Execution market state {strategy.Execution.Timeframe} is unavailable for risk planning.");
        }

        var account = await accountProvider.GetAccountSnapshotAsync(cancellationToken);
        var planner = new StrategyOrderPlanner();
        var riskLimits = new OrderPlanningRiskLimits(
            run.Portfolio.AccountRiskBudgetPct,
            run.Portfolio.MaxPositionNotionalPct,
            regimeDecision.RiskScale);
        var cashReserveKey = $"{ticker}:{strategy.StrategyId}:{Guid.NewGuid():N}";
        var planResult = cashReserveTracker.TryPlanAndReserve(
            cashReserveKey,
            account,
            pendingOpenBuyNotional,
            run.Portfolio.CashReservePct,
            requestedNotional => planner.Plan(
                new StrategyOrderPlanningRequest(
                    canonicalOrderPlan,
                    orderSignal,
                    account.Equity,
                    riskLimits,
                    run.Portfolio.FixedBuyFee,
                    run.Portfolio.FixedSellFee,
                    RequestedNotional: requestedNotional)));

        if (planResult.Plan?.Order is not { } order)
        {
            var reason = FormatOrderPlanRejectionReason(run.Portfolio.CashReservePct, planResult);
            logger.LogWarning("Order risk plan rejected for {Ticker} {StrategyName}: {Reason}", ticker, strategy.StrategyName, reason);
            progress?.Report($"Skipped {ticker}: {reason}");
            await SaveLiveEntryRejectionAuditAsync(run.RunName, ticker, strategy.StrategyName, decisionTimestamp, reason, signalJson, cancellationToken);
            return false;
        }

        var reservedCashKey = planResult.ReservedKey;
        DateOnly? reservedSessionDate = null;
        string? sessionReservationKey = null;

        try
        {
            if (_orderSubmissionService is null || _executionRunContext is null)
            {
                throw new InvalidOperationException(
                    "Order submission is not armed because the durable submission service or execution provenance is unavailable.");
            }

            var submissionTime = _timeProvider.GetUtcNow();
            if (entryWindow is not null && submissionTime < entryWindow.OpenUtc)
            {
                return false;
            }

            var setupDeadlineElapsed = submissionTime >= candidateExpiresAtUtc;
            if (setupDeadlineElapsed || !HasEntryMembership(run, ticker, discoveryAggregate, submissionTime))
            {
                await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                    new EntryCheck(entryWindow is not null && setupDeadlineElapsed ? "entry_window" : "before_order_submission",
                        submissionTime, candidateExpiresAtUtc, persistedDecision.Candidate.CandidateId, setupDeadlineElapsed,
                        entryWindow, setupAvailableAtUtc),
                    cancellationToken);
                return false;
            }

            var intentId = OrderIntentIdFactory.Create(
                _executionRunContext.RunId,
                runtimeStrategy.Identity.StrategyId,
                "buy",
                ticker,
                orderSignal.Timestamp);
            if (!await TryReserveSessionEntrySlotAsync(
                    run,
                    strategy,
                    ticker,
                    submissionTime,
                    decisionTimestamp,
                    intentId,
                    signalJson,
                    sessionEntryQuota,
                    progress,
                    cancellationToken))
            {
                return false;
            }

            if (run.Portfolio.MaxNewEntriesPerSession is not null)
            {
                reservedSessionDate = TradingLimitDay.At(submissionTime);
                sessionReservationKey = intentId.ToString("N");
            }

            var shares = order.ShareQuantity;
            progress?.Report($"Submitting Bracket Order: {shares} shares of {ticker}...");
            var submission = await _orderSubmissionService.SubmitEntryOrderAsync(
                new EntryOrderSubmission(
                    intentId,
                    new ValidatedEntryCandidate(
                        persistedDecision.Candidate.CandidateId,
                        DiscoverySource: String.Join(",", discovery.Sources),
                        Horizon: "swing",
                        DiscoveredAtUtc: persistedDecision.Candidate.DiscoveredAtUtc,
                        RevalidatedAtUtc: persistedDecision.Candidate.RevalidatedAtUtc,
                        SetupEvidenceJson: signalJson,
                        CandidateVersion: persistedDecision.Candidate.Version,
                        SemanticDecisionSha256: persistedDecision.Candidate.SemanticDecisionSha256),
                    _executionRunContext,
                    runtimeStrategy.Identity.StrategyId,
                    Side: "buy",
                    OrderType: ResolveEntryOrderType(run),
                    TimeInForce: ResolveEntryTimeInForce(run),
                    ExecutionRunContextFactory.ResolveSessionDate(
                        decisionTimestamp,
                        strategy.Session.ExchangeTimezone),
                    decisionTimestamp,
                    order,
                    AllowExtendedHoursTrading: run.Execution.AllowExtendedHoursTrading,
                    StrategyIdentity: runtimeStrategy.Identity,
                    StrategySelectionMode: runtimeStrategy.SelectionMode)
                {
                    DecisionReference = new(canonicalOrderPlan.TriggerReferencePrice, canonicalOrderPlan.TriggeredAtUtc)
                    {
                        EntryWindow = entryWindow is not null && strategy.Execution.EntryWindow is { } windowPolicy
                            ? new(windowPolicy.Policy, windowPolicy.Version, windowPolicy.GraceSeconds,
                                lastSnapshot.Timestamp.ToUniversalTime(), setupAvailableAtUtc.ToUniversalTime(),
                                strategy.Execution.EffectiveConfirmation.Enabled ? canonicalOrderPlan.TriggeredAtUtc : null,
                                entryWindow.OpenUtc, entryWindow.EndUtc) : null
                    },
                    PaperScreen = _reviewedScreen
                },
                _brokerClient!,
                cancellationToken);

            var orderId = submission.BrokerOrderId;
            if (reservedSessionDate is { } confirmedDate && sessionReservationKey is not null)
            {
                sessionEntryQuota.ConfirmSubmitted(confirmedDate, sessionReservationKey, orderId);
                reservedSessionDate = null;
                sessionReservationKey = null;
            }

            if (reservedCashKey is not null)
            {
                cashReserveTracker.ConfirmSubmitted(reservedCashKey);
                reservedCashKey = null;
            }

            var successMsg = $"Order submitted successfully: ID {orderId}";
            logger.LogInformation(
                "Order submitted for {Ticker} {StrategyName}. OrderId={OrderId} Shares={ShareQuantity}",
                ticker,
                strategy.StrategyName,
                orderId,
                shares);
            progress?.Report(successMsg);
            _auditor.LogEvent(ticker, strategy.StrategyName, DateTimeOffset.UtcNow, ExecutionState.BracketOrderSubmitted, successMsg);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception missed) when (entryWindow is not null &&
            (missed is OrderDispatchExpiredException or ExpiredCandidateOrderIntentException))
        {
            await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                new EntryCheck("entry_window", _timeProvider.GetUtcNow(), entryWindow.EndUtc,
                    persistedDecision.Candidate.CandidateId, true, entryWindow, setupAvailableAtUtc),
                cancellationToken);
            return false;
        }
        catch (PaperEntryDispatchBlockedException refused)
        {
            // Use the actual durable fence outcome when membership or ownership changed after evaluation.
            await entrySkipAudit.SaveAsync(ticker, strategy, lastSnapshot.Timestamp, membership,
                new EntryCheck("durable_entry_fence", _timeProvider.GetUtcNow(), candidateExpiresAtUtc,
                    persistedDecision.Candidate.CandidateId, EntryWindow: entryWindow,
                    SetupAvailableAtUtc: setupAvailableAtUtc, RefusalReason: refused.ReasonCode), cancellationToken);
            progress?.Report(refused.Message);
            return false;
        }
        catch (Exception ex)
        {
            var errMsg = $"Order submission failed: {ex.Message}";
            logger.LogError(
                ex,
                "Order submission failed for {Ticker} {StrategyName}.",
                ticker,
                strategy.StrategyName);
            progress?.Report(errMsg);
            return false;
        }
        finally
        {
            if (reservedSessionDate is { } date && sessionReservationKey is not null)
            {
                sessionEntryQuota.Release(date, sessionReservationKey);
            }

            if (reservedCashKey is not null)
            {
                cashReserveTracker.Release(reservedCashKey);
            }
        }
    }

    // Checks fill-history sync confirmation and reserves one per-session entry slot when MaxNewEntriesPerSession is configured.
    // Fails closed with session_entry_quota_fill_history_unavailable when broker fill history is degraded or incomplete.
    private async Task<bool> TryReserveSessionEntrySlotAsync(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        string ticker,
        DateTimeOffset submissionTime,
        DateTimeOffset decisionTimestamp,
        Guid intentId,
        string signalJson,
        LiveSessionEntryQuota sessionEntryQuota,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (run.Portfolio.MaxNewEntriesPerSession is not { } maxEntriesPerSession)
        {
            return true;
        }

        var nySessionDate = TradingLimitDay.At(submissionTime);
        if (!sessionEntryQuota.IsSyncConfirmed(nySessionDate, out var unavailableDetail))
        {
            var reason = $"session_entry_quota_fill_history_unavailable ({unavailableDetail})";
            logger.LogWarning("Skipping live entry for {Ticker} {StrategyName}: {Reason}", ticker, strategy.StrategyName, reason);
            progress?.Report($"Skipped {ticker}: {reason}");
            await SaveLiveEntryRejectionAuditAsync(run.RunName, ticker, strategy.StrategyName, decisionTimestamp, reason, signalJson, cancellationToken);
            return false;
        }

        var reservationKey = intentId.ToString("N");
        if (!sessionEntryQuota.TryReserve(nySessionDate, reservationKey, maxEntriesPerSession, out var currentSessionEntries))
        {
            var reason = $"max_new_entries_per_session_reached (SessionEntries: {currentSessionEntries}, Allowed: {maxEntriesPerSession})";
            logger.LogWarning("Skipping live entry for {Ticker} {StrategyName}: {Reason}", ticker, strategy.StrategyName, reason);
            progress?.Report($"Skipped {ticker}: {reason}");
            await SaveLiveEntryRejectionAuditAsync(run.RunName, ticker, strategy.StrategyName, decisionTimestamp, reason, signalJson, cancellationToken);
            return false;
        }

        return true;
    }

    // Formats the order planning rejection reason, failing closed on unpriceable pending opening orders and reporting
    // cash_reserve_headroom_insufficient only when cash headroom (not stop distance or AccountRiskBudgetPct) prevented sizing.
    private static string FormatOrderPlanRejectionReason(decimal cashReservePct, LiveCashReservePlanResult planResult)
    {
        if (planResult.UnpriceablePendingOrderTickers is { Count: > 0 } unpriceable)
        {
            return $"cash_reserve_pending_order_price_unavailable (Tickers: {String.Join(", ", unpriceable)}, ReservePct: {cashReservePct:F2})";
        }

        if (planResult.IsCashReserveLimited)
        {
            return $"cash_reserve_headroom_insufficient (AvailableCash: {planResult.EffectiveAvailableCash:F2}, " +
                $"CashReserve: {planResult.CashReserve:F2}, InFlightReserved: {planResult.InFlightBefore:F2}, " +
                $"Headroom: {planResult.Headroom ?? 0m:F2}, ReservePct: {cashReservePct:F2})";
        }

        return planResult.Plan?.RiskRejection?.Reason ??
            planResult.Plan?.StopRejectionReason ??
            "order_risk_plan_rejected";
    }

    // Summarizes loaded live catalysts and logs a structured warning whenever any article fails causal snapshot filtering.
    private CatalystFilterDiagnostics? SummarizeAndLogDroppedLiveCatalysts(string runName, string ticker, IReadOnlyList<CatalystEvent> catalysts)
    {
        if (catalysts.Count == 0)
        {
            return null;
        }

        var diagnostics = StrategyDecisionRequestAssembler.SummarizeCatalystFiltering(catalysts);
        var dropped = diagnostics.TotalLoaded - diagnostics.UsableCount;
        if (dropped > 0)
        {
            logger.LogWarning(
                "Dropped {DroppedCount} of {TotalLoaded} live catalyst article(s) for {RunName} {Ticker} " +
                "(Usable={UsableCount}, MissingReceivedAt={MissingReceivedAt}, MissingDecisionAvailableAt={MissingDecisionAvailableAt}, " +
                "MissingClassificationVersion={MissingClassificationVersion}, MissingAvailabilityEvidence={MissingAvailabilityEvidence}, " +
                "DecisionBeforeReceived={DecisionBeforeReceived}).",
                dropped,
                diagnostics.TotalLoaded,
                runName,
                ticker,
                diagnostics.UsableCount,
                diagnostics.DroppedMissingReceivedAt,
                diagnostics.DroppedMissingDecisionAvailableAt,
                diagnostics.DroppedMissingClassificationVersion,
                diagnostics.DroppedMissingAvailabilityEvidence,
                diagnostics.DroppedDecisionBeforeReceived);
        }

        return diagnostics;
    }

    // Builds the fail-closed audit rejection reason when 100% of loaded live catalysts fail causal provenance checks.
    private static string FormatLiveCatalystProvenanceUnavailableReason(CatalystFilterDiagnostics diagnostics) =>
        $"catalyst_provenance_unavailable (Loaded: {diagnostics.TotalLoaded}, Usable: {diagnostics.UsableCount}, " +
        $"MissingReceivedAt: {diagnostics.DroppedMissingReceivedAt}, " +
        $"MissingDecisionAvailableAt: {diagnostics.DroppedMissingDecisionAvailableAt}, " +
        $"MissingClassificationVersion: {diagnostics.DroppedMissingClassificationVersion}, " +
        $"MissingAvailabilityEvidence: {diagnostics.DroppedMissingAvailabilityEvidence}, " +
        $"DecisionBeforeReceived: {diagnostics.DroppedDecisionBeforeReceived})";

    // Persists a live entry rejection audit record when the optional audit repository is configured.
    private async Task SaveLiveEntryRejectionAuditAsync(
        string runName,
        string ticker,
        string strategyName,
        DateTimeOffset timestamp,
        string reason,
        string signalJson,
        CancellationToken cancellationToken)
    {
        if (_auditRepo is null)
        {
            return;
        }

        await _auditRepo.SaveAuditAsync(
            new DecisionAuditRecord
            {
                RunName = runName,
                Ticker = ticker,
                StrategyName = strategyName,
                Timestamp = timestamp,
                Decision = "Rejected",
                RejectionReason = reason,
                SignalJson = signalJson
            },
            cancellationToken);
    }

    private static string ResolveEntryOrderType(BacktestRunConfig run) =>
        String.IsNullOrWhiteSpace(run.Execution.EntryOrderType)
            ? run.Execution.OrderType.Trim().ToLowerInvariant()
            : run.Execution.EntryOrderType.Trim().ToLowerInvariant();

    private static string ResolveEntryTimeInForce(BacktestRunConfig run) =>
        run.Execution.OrderExpiration.Equals("day", StringComparison.OrdinalIgnoreCase)
            ? "day"
            : "gtc";

    // Regime evidence JSON for a paper decision: the base fields, plus the VIX reading or the SPY/QQQ traffic-light
    // snapshots and the resulting risk scale when the strategy's regime produced them (a Yellow light halves risk).
    private static string SerializeRegimeEvidence(
        StrategyDefinition strategy, bool regimeOn, string? regimeRejection, RegimeEntryDecision regimeDecision)
    {
        if (regimeDecision.Vix is { } vixReading)
            return JsonSerializer.Serialize(new { eligible = regimeOn, strategy.Regime, regimeRejection, vix = vixReading, regimeDecision.RiskScale });
        if (regimeDecision.TrafficLight is not null || regimeDecision.NasdaqTrafficLight is not null)
            return JsonSerializer.Serialize(new
            {
                eligible = regimeOn,
                strategy.Regime,
                regimeRejection,
                trafficLight = regimeDecision.TrafficLight,
                nasdaqTrafficLight = regimeDecision.NasdaqTrafficLight,
                regimeDecision.RiskScale
            });
        return JsonSerializer.Serialize(new { eligible = regimeOn, strategy.Regime, regimeRejection });
    }
}
