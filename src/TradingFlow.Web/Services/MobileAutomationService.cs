using System.Collections.Concurrent;
using System.Text.Json;
using TradingFlow.Application.Candidates;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Models;

namespace TradingFlow.Web.Services;

/// <summary>
/// Handles Android/mobile-triggered swing paper entries while keeping admission,
/// sizing, protection, and exit ownership on the shared TradingFlow strategy engine.
/// </summary>
public sealed partial class MobileAutomationService
{
    private readonly ConcurrentDictionary<Guid, MutableAutomationSession> sessions = new();
    private readonly MobileAutomationSessionCoordinator sessionCoordinator = new();
    private readonly SemaphoreSlim persistenceSync = new(1, 1);
    private readonly SimpleYamlReader yamlReader;
    private readonly PaperRuntimeFactory runtimeFactory;
    private readonly ProjectPaths paths;
    private readonly MobileAutomationSessionStore sessionStore;
    private readonly IDecisionAuditRepository? auditRepo;
    private readonly ILogger<MobileAutomationService> logger;
    private readonly ICandleStore candleStore;
    private readonly PositionGuardianEngine positionGuardianEngine = new();
    private readonly IOrderSubmissionService? orderSubmissionService;
    private readonly IOrderLifecycleService? orderLifecycleService;
    private readonly IProtectiveOrderInvariantService? protectiveOrders;
    private readonly ConfigCatalogService configCatalog;
    private readonly IStrategyCandidateDecisionOrchestrator? candidateDecisions;
    private readonly ManualEntryOptions manualEntryOptions;
    private readonly TimeProvider timeProvider;
    private readonly RegimeGateService regimeGate;
    private readonly PaperScreenReviewService? paperScreens;
    private readonly IUniversePreviewRepository? universePreviews;
    private readonly RunConfigWriter? runConfigWriter;
    private readonly IEarningsScheduleLookup? earnings;

    /// <summary>Composes mobile automation with the same screen reviewer used by paper and reviewed orders.</summary>
    public MobileAutomationService(
        SimpleYamlReader yamlReader,
        PaperRuntimeFactory runtimeFactory,
        ProjectPaths paths,
        MobileAutomationSessionStore sessionStore,
        ConfigCatalogService configCatalog,
        ILogger<MobileAutomationService>? logger = null,
        ICandleStore? candleStore = null,
        IDecisionAuditRepository? auditRepo = null,
        IOrderSubmissionService? orderSubmissionService = null,
        IOrderLifecycleService? orderLifecycleService = null,
        IProtectiveOrderInvariantService? protectiveOrders = null,
        ICandidateRepository? candidateRepository = null,
        ManualEntryOptions? manualEntryOptions = null,
        TimeProvider? timeProvider = null,
        // FRED's latest VIX closes for strategies with VIX sizing; without it their entries are refused as vix_lookup_failed.
        IVixCloseSource? vixCloses = null,
        PaperScreenReviewService? paperScreens = null,
        IUniversePreviewRepository? universePreviews = null,
        RunConfigWriter? runConfigWriter = null,
        // Known earnings dates; without them a strategy with an earnings rule refuses its entries.
        IEarningsScheduleLookup? earnings = null)
    {
        this.yamlReader = yamlReader;
        this.runtimeFactory = runtimeFactory;
        this.paths = paths;
        this.sessionStore = sessionStore;
        this.configCatalog = configCatalog;
        this.logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MobileAutomationService>.Instance;
        this.candleStore = candleStore ?? NullCandleStore.Instance;
        this.auditRepo = auditRepo;
        this.orderSubmissionService = orderSubmissionService;
        this.orderLifecycleService = orderLifecycleService;
        this.protectiveOrders = protectiveOrders;
        candidateDecisions = candidateRepository is null
            ? null
            : new StrategyCandidateDecisionOrchestrator(new StrategyDecisionKernel(), candidateRepository);
        this.manualEntryOptions = manualEntryOptions ?? new ManualEntryOptions(ManualEntryPolicy.StrategyGated);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        regimeGate = new(vixCloses);
        this.paperScreens = paperScreens;
        this.universePreviews = universePreviews;
        this.runConfigWriter = runConfigWriter;
        this.earnings = earnings;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var restored = await sessionStore.LoadAsync(cancellationToken);
        foreach (var snapshot in restored)
        {
            var session = MutableAutomationSession.FromSnapshot(snapshot);
            if (session.Status is "queued" or "starting" or "running")
            {
                session.Update(current =>
                {
                    current.Status = "interrupted";
                    current.FinishedAt = DateTimeOffset.UtcNow;
                    current.Report("interrupted", "Backend restarted before the automation session completed.");
                });
            }

            sessions[session.SessionId] = session;
        }

        await PersistAsync(cancellationToken);
    }

    public IReadOnlyList<MobileAutomationSessionSnapshot> List()
    {
        PruneExpiredSessions();
        return sessions.Values
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => x.ToSnapshot())
            .ToArray();
    }

    public MobileAutomationSessionSnapshot? Get(Guid sessionId)
    {
        return sessions.TryGetValue(sessionId, out var session)
            ? session.ToSnapshot()
            : null;
    }

    /// <summary>Requires a reviewed discovery and screen proof before queuing a strategy-gated notification.</summary>
    public async Task<MobileAutomationSessionSnapshot> StartAsync(MobileAutomationStartRequest request, CancellationToken cancellationToken = default)
    {
        var normalizedTicker = request.Ticker.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(normalizedTicker))
        {
            throw new InvalidOperationException("Ticker is required.");
        }

        var selectedStrategy = await configCatalog.RequireSelectableAsync(
            StrategySelectionMode.RunPaperShadow,
            paths.ResolveRepositoryPath(request.StrategyPath),
            cancellationToken);
        var strategy = selectedStrategy.Definition;
        var entryMode = NormalizeEntryMode(request.EntryMode);
        RequireProgressExitEvidenceSupported(strategy);
        TechnicalExecutionEngine.RequireNoBacktestOnlyRules(strategy);
        RequireSupportedEntryWindow(strategy, entryMode);
        if (!TimeframeParser.IsDailyOrHigher(strategy.Timeframe))
        {
            throw new InvalidOperationException(
                $"Strategy '{strategy.StrategyName}' is not a swing strategy. " +
                "Mobile automation requires a daily setup timeframe.");
        }

        if (!strategy.Direction.Equals("long", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Mobile automation currently supports long swing paper entries only.");
        }

        var review = await ReadAutomationReviewAsync(request.ReviewedUniverseSnapshotId, selectedStrategy.Identity,
            normalizedTicker, entryMode, cancellationToken);
        var configPath = runConfigWriter?.SaveTempConfig(request.ConfigPath, [normalizedTicker],
            selectedStrategy.Artifact, StrategySelectionMode.RunPaperShadow,
            orderExpiration: "day", entryOrderType: request.EntryOrderType,
            allowExtendedHoursTrading: request.AllowExtendedHoursTrading,
            resolvedScreenerQuery: String.Empty,
            runName: String.IsNullOrWhiteSpace(request.RunName) ? $"mobile_auto_{timeProvider.GetUtcNow():yyyyMMdd_HHmmss}" : request.RunName.Trim(),
            newsEnabled: false, universeSource: "alert", selectedSourceTickers: [normalizedTicker]) ?? request.ConfigPath;
        var runConfig = runtimeFactory.ResolveRunPaths(yamlReader.ReadBacktestRun(configPath));
        var session = new MutableAutomationSession(
            Guid.NewGuid(),
            string.IsNullOrWhiteSpace(request.RunName) ? $"mobile_auto_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}" : request.RunName.Trim(),
            configPath,
            request.StrategyPath,
            normalizedTicker,
            request.Source,
            request.SourcePackage,
            request.SourceTitle,
            request.SourceMessage,
            DateTimeOffset.UtcNow) { StrategyScreen = review };

        var ownedCancellation = sessionCoordinator.Reserve(session.SessionId, normalizedTicker);
        if (!sessions.TryAdd(session.SessionId, session))
        {
            sessionCoordinator.Release(session.SessionId);
            throw new InvalidOperationException("Unable to register the reserved automation session.");
        }

        session.Report("queued", $"Queued {request.Source} automation for {normalizedTicker}. EntryMode={entryMode}.");
        try
        {
            await PersistAsync(CancellationToken.None);
        }
        catch
        {
            sessions.TryRemove(session.SessionId, out _);
            sessionCoordinator.Release(session.SessionId);
            throw;
        }

        _ = Task.Run(() => RunAsync(
            session,
            runConfig,
            new AuthorizedRuntimeStrategy(
                selectedStrategy.Identity,
                StrategySelectionMode.RunPaperShadow,
                strategy,
                selectedStrategy.Artifact.AdmissionProfile),
            entryMode,
            request.ReviewedUniverseSnapshotId,
            ownedCancellation), CancellationToken.None);
        return session.ToSnapshot();
    }

    public void Cancel(Guid sessionId)
    {
        if (!sessions.TryGetValue(sessionId, out var session) || !sessionCoordinator.TryCancel(sessionId))
        {
            return;
        }

        session.Update(current =>
        {
            current.Status = "cancelled";
            current.Report("cancelled", "User cancelled the automation session.");
        });
        _ = PersistAsync();
    }

    /// <summary>
    /// Manually closes (sells) the broker position tracked by a session and ends its
    /// monitoring loop. Used by the Running Trades "Sell" action.
    /// </summary>
    public async Task<bool> CloseAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (!sessions.TryGetValue(sessionId, out var session))
        {
            return false;
        }

        var runConfig = runtimeFactory.ResolveRunPaths(yamlReader.ReadBacktestRun(session.ConfigPath));
        var brokerClient = runtimeFactory.CreateBrokerClient(runConfig);
        if (brokerClient is null)
        {
            return false;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(45));
            var quantity = session.ToSnapshot().ShareQuantity ?? 0;
            if (quantity <= 0)
            {
                session.Report("close_rejected", $"Cannot close {session.Ticker}; session quantity is unavailable.");
                await PersistAsync(cancellationToken);
                return false;
            }

            if (orderSubmissionService is null)
            {
                throw new InvalidOperationException(
                    "Manual exits require the durable order command service.");
            }

            var executionRunContext = RequireExecutionRunContext(session);
            var refreshedPosition = (await brokerClient.GetOpenPositionsAsync(cts.Token))
                .FirstOrDefault(position =>
                    position.Ticker.Equals(session.Ticker, StringComparison.OrdinalIgnoreCase) &&
                    position.Qty > 0m &&
                    !position.Side.Equals("short", StringComparison.OrdinalIgnoreCase));
            if (refreshedPosition is null)
            {
                session.Report("completed", $"{session.Ticker} is flat; no additional exit was submitted.");
                await PersistAsync(cancellationToken);
                return true;
            }

            quantity = Math.Min(quantity, (int)Math.Floor(refreshedPosition.Qty));
            var submittedAtUtc = timeProvider.GetUtcNow().ToUniversalTime();
            OrderSubmissionResult submitted;
            try
            {
                submitted = await orderSubmissionService.SubmitPositionExitAsync(
                    new PositionExitSubmission(
                        executionRunContext,
                        session.Ticker,
                        quantity,
                        "manual_sell",
                        submittedAtUtc,
                        runConfig.Execution.AllowExtendedHoursTrading),
                    brokerClient,
                    cts.Token);
            }
            catch (PositionExitNoLongerRequiredException)
            {
                session.Report("completed", $"{session.Ticker} became flat while its owned protection was being resolved.");
                await PersistAsync(cancellationToken);
                return true;
            }
            session.Update(current =>
            {
                current.Status = "running";
                current.ExitSubmittedAt = submittedAtUtc;
                current.ExitReason = "manual_sell";
                current.Report(
                    "exit_submitted",
                    $"Manual exit submitted for {current.Ticker}. ClientOrderId={submitted.ClientOrderId}.");
            });
            await PersistAsync(cancellationToken);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to manually close automation session {SessionId} for {Ticker}.", sessionId, session.Ticker);
            return false;
        }
        finally
        {
            if (brokerClient is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    /// <summary>Revalidates the reviewed notification before evaluating and before requesting a durable entry order.</summary>
    private async Task RunAsync(
        MutableAutomationSession session,
        BacktestRunConfig runConfig,
        AuthorizedRuntimeStrategy runtimeStrategy,
        string entryMode,
        Guid? reviewedUniverseSnapshotId,
        CancellationTokenSource ownedCancellation)
    {
        var strategy = runtimeStrategy.Definition;
        var cancellationToken = ownedCancellation.Token;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireProgressExitEvidenceSupported(strategy);
            TechnicalExecutionEngine.RequireNoBacktestOnlyRules(strategy);
            RequireSupportedEntryWindow(strategy, entryMode);
            session.Update(current =>
            {
                current.Status = "starting";
                current.StartedAt = DateTimeOffset.UtcNow;
                current.Report("starting", $"Preparing market state for {current.Ticker}.");
            });
            await PersistAsync(cancellationToken);

            var marketDataProvider = runtimeFactory.CreateProvider(runConfig);
            var brokerClient = runtimeFactory.CreateBrokerClient(runConfig);
            using var providerDisposable = marketDataProvider as IDisposable;
            using var brokerDisposable = brokerClient as IDisposable;

            if (brokerClient is null)
            {
                throw new InvalidOperationException("No broker client available for automation.");
            }

            var state = await LoadTickerStateAsync(runConfig, strategy, session.Ticker, marketDataProvider, cancellationToken);
            var decisionAtUtc = timeProvider.GetUtcNow();
            var startedAt = session.ToSnapshot().StartedAt ?? decisionAtUtc;
            var executionRunContext = ExecutionRunContextFactory.Create(
                session.SessionId,
                runConfig.Mode,
                new { Run = runConfig, Strategy = strategy, EntryMode = entryMode, session.StrategyScreen },
                startedAt);
            if (session.StrategyScreen is not null)
                executionRunContext = executionRunContext with { UniverseSnapshotId = reviewedUniverseSnapshotId!.Value };
            session.Update(current =>
            {
                current.ExecutionConfigHash = executionRunContext.ConfigHash;
                current.ExecutionCodeVersion = executionRunContext.CodeVersion;
                current.UniverseSnapshotId = executionRunContext.UniverseSnapshotId == Guid.Empty
                    ? null
                    : executionRunContext.UniverseSnapshotId;
            });
            await PersistAsync(cancellationToken);
            await ReadAutomationReviewAsync(reviewedUniverseSnapshotId, runtimeStrategy.Identity,
                session.Ticker, entryMode, cancellationToken);
            var execution = await PrepareAutomationEntryExecutionAsync(
                runConfig,
                runtimeStrategy,
                session,
                state,
                marketDataProvider,
                executionRunContext,
                entryMode,
                decisionAtUtc,
                cancellationToken);

            if (brokerClient is not IBrokerAccountProvider accountProvider)
            {
                throw new InvalidOperationException(
                    "Broker account equity is unavailable; automation sizing fails closed.");
            }

            if (!state.BarsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionBars) ||
                !state.SnapshotsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionSnapshots) ||
                executionBars.Count == 0 ||
                executionSnapshots.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Execution market state {strategy.Execution.Timeframe} is unavailable for {session.Ticker}.");
            }

            var account = await accountProvider.GetAccountSnapshotAsync(cancellationToken);
            var order = execution.OperatorOverride
                ? PrepareOperatorDirectOrder(
                    runConfig,
                    strategy,
                    session.Ticker,
                    account.Equity,
                    execution.OperatorSnapshot
                        ?? throw new InvalidOperationException("Operator entry snapshot is unavailable."))
                : PrepareStrategyOrder(
                    runConfig,
                    session.Ticker,
                    account.Equity,
                    execution);

            if (orderSubmissionService is null)
            {
                throw new InvalidOperationException(
                    "Mobile order submission is not armed because the durable submission service is unavailable.");
            }

            session.Report("submitting_entry", $"Submitting entry for {session.Ticker} from {session.Source}. EntryMode={entryMode}.");
            await ReadAutomationReviewAsync(reviewedUniverseSnapshotId, runtimeStrategy.Identity,
                session.Ticker, entryMode, cancellationToken);
            var submittedAt = timeProvider.GetUtcNow();
            var submission = await orderSubmissionService.SubmitEntryOrderAsync(
                new EntryOrderSubmission(
                    session.SessionId,
                    execution.Candidate,
                    executionRunContext,
                    execution.OperatorOverride ? "OPERATOR-ALERT-ENTRY" : runtimeStrategy.Identity.StrategyId,
                    Side: "buy",
                    OrderType: ResolveEntryOrderType(runConfig),
                    TimeInForce: ResolveEntryTimeInForce(runConfig),
                    ExecutionRunContextFactory.ResolveSessionDate(submittedAt, strategy.Session.ExchangeTimezone),
                    submittedAt,
                    order,
                    AllowExtendedHoursTrading: runConfig.Execution.AllowExtendedHoursTrading,
                    StrategyIdentity: execution.OperatorOverride ? null : runtimeStrategy.Identity,
                    StrategySelectionMode: execution.OperatorOverride ? null : runtimeStrategy.SelectionMode,
                    OperatorOverride: execution.OperatorOverride
                        ? OperatorOverrideAuthorization.Issue(
                            manualEntryOptions,
                            "mobile_automation",
                            $"Explicit operator-direct alert from {session.Source}",
                            submittedAt)
                        : null,
                    ExitPolicyIdentity: execution.OperatorOverride
                        ? runtimeStrategy.Identity
                        : null)
                {
                    DecisionReference = !execution.OperatorOverride && execution.OrderPlan is { } plan
                        ? new(plan.TriggerReferencePrice, plan.TriggeredAtUtc) : null,
                    PaperScreen = PaperScreenReviewService.ToReference(session.StrategyScreen)
                },
                brokerClient,
                cancellationToken);
            var orderId = submission.BrokerOrderId;
            session.Update(current =>
            {
                current.Status = "running";
                current.EntryOrderId = orderId;
                current.EntryPrice = order.LimitPrice;
                current.StopLossPrice = order.StopLossPrice;
                current.TakeProfitPrice = order.TakeProfitPrice;
                current.ShareQuantity = order.ShareQuantity;
                current.EntrySubmittedAt = DateTimeOffset.UtcNow;
                current.ExitSafetyOrdersSubmitted = !submission.SubmittedOutsideRegularHours;
                current.Report("running", $"Entry submitted: {order.ShareQuantity} shares of {current.Ticker} at {order.LimitPrice:F2}.");
            });
            await PersistAsync(cancellationToken);

            await MonitorExitAsync(
                session,
                runConfig,
                strategy,
                executionRunContext,
                marketDataProvider,
                brokerClient,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            session.Update(current =>
            {
                current.Status = "cancelled";
                current.FinishedAt = DateTimeOffset.UtcNow;
                current.Report("cancelled", $"Automation cancelled for {current.Ticker}.");
            });
            await PersistAsync();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Mobile automation session {SessionId} failed for {Ticker}.", session.SessionId, session.Ticker);
            session.Update(current =>
            {
                current.Status = "failed";
                current.ErrorMessage = exception.Message;
                current.FinishedAt = DateTimeOffset.UtcNow;
                current.Report("failed", exception.Message);
            });
            await PersistAsync();
        }
        finally
        {
            sessionCoordinator.Release(session.SessionId);
            await PersistAsync();
        }
    }

    /// <summary>Requires a currently eligible ticker from the immutable paper review. An alert only starts evaluation.</summary>
    private async Task<PaperStrategyScreenReview?> ReadAutomationReviewAsync(
        Guid? snapshotId, StrategyArtifactIdentity strategy, string ticker, string entryMode, CancellationToken cancellationToken)
    {
        if (entryMode == "operator_direct" || (paperScreens is null && !StrategyArtifactIdentity.UsesTechnicalNamespace(strategy.StrategyId)))
            return null;
        if (paperScreens is null || universePreviews is null || snapshotId is not { } id)
            throw new InvalidOperationException("Strategy notifications require the current reviewed paper stock group and screen. Review the strategy on Paper, or use the separately authorized operator-direct workflow.");
        var record = await universePreviews.GetAsync(id, cancellationToken)
            ?? throw new InvalidOperationException("The notification's reviewed paper stock group is missing. Review again on Paper.");
        var universe = UniverseDiscoveryService.ReadPreview(record, id);
        var now = timeProvider.GetUtcNow();
        if (universe.ExpiresAtUtc <= now || universe.ResolvedAtUtc > now ||
            universe.PaperMembership?.StrategyScreen is not { } screen ||
            !universe.Members.Any(member => member.Symbol == ticker && member.Sources.Any(source =>
                !source.IsDiagnostic && source.ExpiresAtUtc > now)) ||
            !screen.EligibleSymbols.Contains(ticker, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{ticker} is absent from the current reviewed paper stock group and strategy screen. Review again on Paper.");
        await paperScreens.RequireCurrentAsync(new StrategyReference(strategy.StrategyId, strategy.SemanticVersion, strategy.ContentSha256),
            screen, cancellationToken, ticker, nextSessionForReview: false);
        return screen;
    }

    private async Task PersistAsync(CancellationToken cancellationToken = default)
    {
        await persistenceSync.WaitAsync(cancellationToken);
        try
        {
            PruneExpiredSessions();
            var snapshot = sessions.Values.Select(x => x.ToSnapshot()).ToArray();
            await sessionStore.SaveAsync(snapshot, cancellationToken);
        }
        finally
        {
            persistenceSync.Release();
        }
    }

    private void PruneExpiredSessions()
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(MobileAutomationSessionStore.RetentionWindow);
        foreach (var item in sessions.ToArray())
        {
            if (!MobileAutomationSessionStore.IsRetained(item.Value.ToSnapshot(), cutoff))
            {
                sessions.TryRemove(item.Key, out _);
            }
        }
    }

    private sealed record PreparedEntryExecution(
        TradeSignal? Signal,
        TradeSignal? ExecutionSignal,
        ValidatedEntryCandidate Candidate,
        bool OperatorOverride,
        IndicatorSnapshot? OperatorSnapshot = null,
        StrategyOrderPlan? OrderPlan = null,
        // The regime's per-entry risk scale (VIX sizing: 0.5 between the thresholds), applied when the order is sized.
        decimal EntryRiskScale = 1m);

    private static string ResolveEntryOrderType(BacktestRunConfig run) =>
        String.IsNullOrWhiteSpace(run.Execution.EntryOrderType)
            ? run.Execution.OrderType.Trim().ToLowerInvariant()
            : run.Execution.EntryOrderType.Trim().ToLowerInvariant();

    private static string ResolveEntryTimeInForce(BacktestRunConfig run) =>
        run.Execution.OrderExpiration.Equals("day", StringComparison.OrdinalIgnoreCase)
            ? "day"
            : "gtc";

    private static ExecutionRunContext RequireExecutionRunContext(
        MutableAutomationSession session)
    {
        var snapshot = session.ToSnapshot();
        if (snapshot.StartedAt is null ||
            snapshot.ExecutionConfigHash is not { Length: 64 } configHash ||
            String.IsNullOrWhiteSpace(snapshot.ExecutionCodeVersion))
        {
            throw new InvalidOperationException(
                $"Automation session {snapshot.SessionId:N} has no durable execution provenance.");
        }

        return new ExecutionRunContext(
            snapshot.SessionId,
            "paper",
            configHash,
            snapshot.ExecutionCodeVersion,
            snapshot.StartedAt.Value.ToUniversalTime(),
            UniverseSnapshotId: snapshot.UniverseSnapshotId ?? Guid.Empty);
    }

    internal sealed class MutableAutomationSession
    {
        private readonly object sync = new();
        private readonly List<string> events = new();

        public MutableAutomationSession(
            Guid sessionId,
            string runName,
            string configPath,
            string strategyPath,
            string ticker,
            string source,
            string? sourcePackage,
            string? sourceTitle,
            string? sourceMessage,
            DateTimeOffset createdAt)
        {
            SessionId = sessionId;
            RunName = runName;
            ConfigPath = configPath;
            StrategyPath = strategyPath;
            Ticker = ticker;
            Source = source;
            SourcePackage = sourcePackage;
            SourceTitle = sourceTitle;
            SourceMessage = sourceMessage;
            CreatedAt = createdAt;
        }

        public Guid SessionId { get; }
        public string RunName { get; }
        public string ConfigPath { get; }
        public string StrategyPath { get; }
        public string Ticker { get; }
        public string Source { get; }
        public string? SourcePackage { get; }
        public string? SourceTitle { get; }
        public string? SourceMessage { get; }
        public DateTimeOffset CreatedAt { get; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public DateTimeOffset? EntrySubmittedAt { get; set; }
        public DateTimeOffset? ExitSubmittedAt { get; set; }
        public string Status { get; set; } = "queued";
        public string CurrentStage { get; private set; } = "queued";
        public string? ErrorMessage { get; set; }
        public string? EntryOrderId { get; set; }
        public decimal? EntryPrice { get; set; }
        public decimal? StopLossPrice { get; set; }
        public decimal? TakeProfitPrice { get; set; }
        public int? ShareQuantity { get; set; }
        public decimal? LastObservedPrice { get; set; }
        public decimal? UnrealizedPl { get; set; }
        public string? ExitReason { get; set; }
        public bool ExitSafetyOrdersSubmitted { get; set; }
        public string? ExecutionConfigHash { get; set; }
        public string? ExecutionCodeVersion { get; set; }
        public PaperStrategyScreenReview? StrategyScreen { get; init; }
        public Guid? UniverseSnapshotId { get; set; }

        public void Update(Action<MutableAutomationSession> mutation)
        {
            ArgumentNullException.ThrowIfNull(mutation);
            lock (sync)
            {
                mutation(this);
            }
        }

        public void Report(string stage, string message)
        {
            lock (sync)
            {
                CurrentStage = stage;
                events.Add($"{DateTimeOffset.Now:HH:mm:ss} {stage}: {message}");
                if (events.Count > 80)
                {
                    events.RemoveAt(0);
                }
            }
        }

        /// <summary>Returns the immutable entry review along with later execution state for this notification.</summary>
        public MobileAutomationSessionSnapshot ToSnapshot()
        {
            lock (sync)
            {
                return new MobileAutomationSessionSnapshot(
                    SessionId,
                    RunName,
                    ConfigPath,
                    StrategyPath,
                    Ticker,
                    Source,
                    SourcePackage,
                    Status,
                    CreatedAt,
                    StartedAt,
                    FinishedAt,
                    EntrySubmittedAt,
                    ExitSubmittedAt,
                    ErrorMessage,
                    CurrentStage,
                    EntryOrderId,
                    EntryPrice,
                    StopLossPrice,
                    TakeProfitPrice,
                    ShareQuantity,
                    LastObservedPrice,
                    UnrealizedPl,
                    ExitReason,
                    events.ToArray(),
                    SourceTitle,
                    SourceMessage,
                    ExitSafetyOrdersSubmitted,
                    ExecutionConfigHash,
                    ExecutionCodeVersion,
                    StrategyScreen,
                    UniverseSnapshotId);
            }
        }

        /// <summary>Restores the captured review for diagnostics when recovering a mobile session.</summary>
        public static MutableAutomationSession FromSnapshot(MobileAutomationSessionSnapshot snapshot)
        {
            var session = new MutableAutomationSession(
                snapshot.SessionId,
                snapshot.RunName,
                snapshot.ConfigPath,
                snapshot.StrategyPath,
                snapshot.Ticker,
                snapshot.Source,
                snapshot.SourcePackage,
                snapshot.SourceTitle,
                snapshot.SourceMessage,
                snapshot.CreatedAt)
            {
                StartedAt = snapshot.StartedAt,
                FinishedAt = snapshot.FinishedAt,
                EntrySubmittedAt = snapshot.EntrySubmittedAt,
                ExitSubmittedAt = snapshot.ExitSubmittedAt,
                Status = snapshot.Status,
                CurrentStage = snapshot.CurrentStage,
                ErrorMessage = snapshot.ErrorMessage,
                EntryOrderId = snapshot.EntryOrderId,
                EntryPrice = snapshot.EntryPrice,
                StopLossPrice = snapshot.StopLossPrice,
                TakeProfitPrice = snapshot.TakeProfitPrice,
                ShareQuantity = snapshot.ShareQuantity,
                LastObservedPrice = snapshot.LastObservedPrice,
                UnrealizedPl = snapshot.UnrealizedPl,
                ExitReason = snapshot.ExitReason,
                ExitSafetyOrdersSubmitted = snapshot.ExitSafetyOrdersSubmitted,
                ExecutionConfigHash = snapshot.ExecutionConfigHash,
                ExecutionCodeVersion = snapshot.ExecutionCodeVersion,
                StrategyScreen = snapshot.StrategyScreen,
                UniverseSnapshotId = snapshot.UniverseSnapshotId
            };

            foreach (var item in snapshot.Events)
            {
                session.events.Add(item);
            }

            return session;
        }
    }
}
