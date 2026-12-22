using System.Text.Json;
using TradingFlow.Backtesting.Artifacts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Data.Candles;
using TradingFlow.Data.Csv;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Sessions;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Universe;
using TradingFlow.Data.Catalysts;

namespace TradingFlow.Backtesting;

public sealed record PreparedBacktestMarket(
    CandlePipelineResult MarketState,
    IReadOnlyList<OhlcvBar> BenchmarkBars,
    DateTimeOffset DataStart,
    DateTimeOffset EvaluationStart,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    PreparedMarketDataSummary? PreparedMarketData = null)
{
    internal MarketDataProvenance? SourceProvenance { get; init; }
    internal MarketPriceBasis? PriceBasis { get; init; }
    internal IReadOnlyList<PreparedStrategySnapshots>? StrategySnapshots { get; init; }
}

public sealed partial class BacktestRunner(
    SimpleYamlReader yamlReader,
    StrategyArtifactCatalog strategyArtifacts,
    IArtifactWriter? artifactWriter = null,
    ILogger<BacktestRunner>? logger = null,
    Func<BacktestRunConfig, IMarketDataProvider>? marketDataProviderFactory = null,
    IStrategyDecisionContextProvider? decisionContextProvider = null,
    IBacktestOpportunityObserver? opportunityObserver = null,
    EventPortfolioReplayBinding? eventPortfolioReplay = null,
    ConfiguredDataProviders? dataProviders = null,
    IPreparedMarketDataBindingStore? preparedDataBindingStore = null,
    Func<BacktestRunConfig, IIntervalTradePrintSource?>? intervalTradePrintSourceFactory = null,
    PreparedMarketDataHandle? verifiedPreparedData = null,
    BacktestRunConfig? logicalReplayConfiguration = null)
{
    private readonly ConfiguredDataProviders _dataProviders = dataProviders ?? ConfiguredDataProviders.FromEnvironment();
    private readonly IStrategyDecisionContextProvider? _decisionContextProvider = decisionContextProvider;
    private IHistoricalNewsPresenceProvider? _historicalNewsProvider;
    private FrozenBacktestEvidence? frozenEvidence;
    private Action<EngineConfig>? requireLiveEvidenceScope;
    private readonly IBacktestOpportunityObserver? _opportunityObserver = opportunityObserver;
    private readonly BacktestRunConfig? _logicalReplayConfiguration = logicalReplayConfiguration;
    private bool eventBindingFromConfig;
    private string? reservedExecutionResultPath;
    private readonly IArtifactWriter _artifactWriter = artifactWriter ?? AtomicFileArtifactWriter.Instance;
    private readonly ILogger<BacktestRunner> _logger = logger ?? NullLogger<BacktestRunner>.Instance;
    private IRawArchiveWriter? _rawArchiveWriter;
    private string? _csvSourceRoot;
    private string? _transientArtifactRoot;
    private (string RawRoot, string NormalizedRoot)? logicalInputRoots;
    private PreparedMarketDataRequestReference? preparedDataReference;
    // Explicit replays borrow their already verified source leases; the CLI owner releases them after execution.
    private PreparedMarketDataHandle? preparedData = verifiedPreparedData;
    private bool ownsPreparedData;
    private bool verifiedPreparedReplay = verifiedPreparedData is not null;
    private string? preparedComparisonId;
    private IReadOnlyDictionary<string, AuthorizedRuntimeStrategy> _validatedRuntimeStrategies =
        new Dictionary<string, AuthorizedRuntimeStrategy>(StringComparer.Ordinal);
    private readonly StrategySessionClock _sessionClock = new();
    private CandlePipelineEngine _candlePipeline = new(NullCandleStore.Instance);
    private readonly BacktestValidator _validator = new();

    /// <summary>Runs the selected configuration with a fresh execution identity or an explicitly admitted comparison data request.</summary>
    public async Task<BacktestResult> RunAsync(
        string configPath,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        PreparedMarketDataRequestReference? preparedDataReference = null)
    {
        var run = yamlReader.ReadBacktestRun(configPath);
        return await RunAsync(
            configPath,
            GetResultPath(run),
            DateTimeOffset.UtcNow,
            cancellationToken,
            progress,
            preparedDataReference);
    }

    /// <summary>Validates immutable strategies and forwards the admitted input selection into an isolated execution.</summary>
    public Task<BacktestResult> RunAsync(
        string configPath,
        string resultPath,
        DateTimeOffset evaluationCutoffUtc,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        PreparedMarketDataRequestReference? preparedDataReference = null) =>
        RunSelectedAsync(configPath, resultPath, evaluationCutoffUtc, cancellationToken, progress, preparedDataReference, null, null);

    /// <summary>Executes one worker's already verified graph while its mandatory owner guard remains live through every workspace.</summary>
    public Task<BacktestResult> RunAsync(string configPath, string resultPath, DateTimeOffset evaluationCutoffUtc,
        CancellationToken cancellationToken, FrozenBacktestEvidence verified, Action<EngineConfig> requireLiveScope,
        IProgress<BacktestProgress>? progress = null, PreparedMarketDataRequestReference? preparedDataReference = null)
    {
        ArgumentNullException.ThrowIfNull(verified);
        ArgumentNullException.ThrowIfNull(requireLiveScope);
        return RunSelectedAsync(configPath, resultPath, evaluationCutoffUtc, cancellationToken, progress, preparedDataReference,
            verified, requireLiveScope);
    }

    /// <summary>Reads and authorizes the selected strategies before creating an isolated execution workspace.</summary>
    private async Task<BacktestResult> RunSelectedAsync(string configPath, string resultPath, DateTimeOffset evaluationCutoffUtc,
        CancellationToken cancellationToken, IProgress<BacktestProgress>? progress,
        PreparedMarketDataRequestReference? preparedDataReference, FrozenBacktestEvidence? verified, Action<EngineConfig>? requireLiveScope)
    {
        var startedAt = DateTimeOffset.UtcNow;
        progress?.Report(BacktestProgress.StageOnly("loading_config", $"Loading run config {Path.GetFileName(configPath)}."));
        var run = yamlReader.ReadBacktestRun(configPath);
        if (preparedDataReference is null && run.TimeWindow.Type.Equals("rolling", StringComparison.OrdinalIgnoreCase))
        {
            run = run with { TimeWindow = run.TimeWindow with { End = run.TimeWindow.End ?? evaluationCutoffUtc } };
        }
        progress?.Report(BacktestProgress.StageOnly("loading_strategies", $"Loading {run.Strategies.Count} strategy config(s)."));
        var artifactValidator = new StrategyRunArtifactValidator(yamlReader, strategyArtifacts);
        var runtimeStrategies = run.Strategies
            .Select(path => artifactValidator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest))
            .ToArray();
        return await RunValidatedAsync(run, runtimeStrategies, startedAt, resultPath, cancellationToken, progress, preparedDataReference,
            verified, requireLiveScope);
    }

    /// <summary>Reads a research tool's base strategy and checks the catalog before that tool stages or loads data.</summary>
    public StrategyDefinition ReadResearchStrategy(string strategyPath) =>
        new StrategyRunArtifactValidator(yamlReader, strategyArtifacts).ReadResearchDefinition(strategyPath);

    /// <summary>Keeps the canonical identity of an optimizer's source without removing the diagnostic YAML path.</summary>
    public AuthorizedRuntimeStrategy ReadResearchRuntimeStrategy(string strategyPath)
    {
        var validator = new StrategyRunArtifactValidator(yamlReader, strategyArtifacts);
        if (strategyArtifacts.FindSourcePath(strategyPath) is not null || File.Exists(Path.GetFullPath(strategyPath) + ".artifact.json"))
            return validator.ReadAndAuthorizeRuntimeArtifact(strategyPath, StrategySelectionMode.Backtest);
        return StrategyDecisionRequestAssembler.CreateBacktestRuntimeStrategy(validator.ReadResearchDefinition(strategyPath), strategyArtifacts);
    }

    /// <summary>Checks explicit definitions for disabled catalog matches before creating their execution workspace.</summary>
    public async Task<BacktestResult> RunAsync(
        BacktestRunConfig run,
        StrategyDefinition[] strategies,
        DateTimeOffset startedAt,
        string resultPath,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        PreparedMarketDataRequestReference? preparedDataReference = null)
    {
        foreach (var strategy in strategies)
            strategyArtifacts.RequireEnabledIfKnown(strategy);
        run = await ResolveAdmittedRollingEndAsync(run, preparedDataReference, cancellationToken);
        run = await ResolveNewWarmupAsync(run, strategies, preparedDataReference, cancellationToken);
        var workspace = CreateWorkspace(run, resultPath);
        workspace.Runner.preparedDataReference = preparedDataReference;
        return await workspace.ExecuteAsync(() => workspace.Runner.RunCoreAsync(workspace.Run, strategies, startedAt,
            workspace.ResultPath, cancellationToken, progress));
    }

    /// <summary>Keeps authorized strategy identities and comparison inputs together for the complete durable attempt.</summary>
    internal async Task<BacktestResult> RunValidatedAsync(
        BacktestRunConfig run, AuthorizedRuntimeStrategy[] runtimeStrategies,
        DateTimeOffset startedAt, string resultPath, CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        PreparedMarketDataRequestReference? preparedDataReference = null, FrozenBacktestEvidence? verified = null,
        Action<EngineConfig>? requireLiveScope = null)
    {
        run = await ResolveAdmittedRollingEndAsync(run, preparedDataReference, cancellationToken);
        RequireTechnicalScreen(run, runtimeStrategies);
        run = await ResolveNewWarmupAsync(run, runtimeStrategies.Select(value => value.Definition).ToArray(), preparedDataReference, cancellationToken);
        var validated = runtimeStrategies.ToDictionary(
            artifact => artifact.Definition.StrategyId, StringComparer.Ordinal);
        var workspace = CreateWorkspace(run, resultPath, verified, requireLiveScope);
        workspace.Runner.preparedDataReference = preparedDataReference;
        workspace.Runner._validatedRuntimeStrategies = validated;
        var definitions = runtimeStrategies.Select(artifact => artifact.Definition).ToArray();
        return await workspace.ExecuteAsync(() => workspace.Runner.RunCoreAsync(
            workspace.Run, definitions, startedAt, workspace.ResultPath, cancellationToken, progress));
    }

    /// <summary>Executes an authorized book against an already prepared shared market view without re-reading source candles.</summary>
    internal async Task<BacktestResult> RunValidatedWithSharedMarketAsync(
        BacktestRunConfig run,
        AuthorizedRuntimeStrategy[] runtimeStrategies,
        DateTimeOffset startedAt,
        string resultPath,
        PreparedBacktestMarket sharedMarket,
        UniverseMembership? preResolvedMembership,
        UniversePromotionEvidence? preResolvedPromotionEvidence,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        PreparedMarketDataRequestReference? preparedDataReference = null)
    {
        run = await ResolveAdmittedRollingEndAsync(run, preparedDataReference, cancellationToken);
        RequireTechnicalScreen(run, runtimeStrategies);
        run = await ResolveNewWarmupAsync(run, runtimeStrategies.Select(value => value.Definition).ToArray(), preparedDataReference, cancellationToken);
        var validated = runtimeStrategies.ToDictionary(
            artifact => artifact.Definition.StrategyId, StringComparer.Ordinal);
        var workspace = CreateWorkspace(run, resultPath);
        workspace.Runner.preparedDataReference = preparedDataReference;
        workspace.Runner._validatedRuntimeStrategies = validated;
        var definitions = runtimeStrategies.Select(artifact => artifact.Definition).ToArray();
        return await workspace.ExecuteAsync(() => workspace.Runner.RunCoreAsync(
            workspace.Run,
            definitions,
            startedAt,
            workspace.ResultPath,
            cancellationToken,
            progress,
            sharedMarket,
            preResolvedMembership,
            preResolvedPromotionEvidence));
    }

    // Resolves a book's normalized window, universe membership, and required timeframes using BacktestRunner's own rules.
    internal async Task<(
        BacktestRunConfig ResolvedRun,
        StrategyDefinition[] Strategies,
        UniverseMembership? Membership,
        UniversePromotionEvidence? PromotionEvidence,
        DateTimeOffset DataStart,
        DateTimeOffset EvaluationStart,
        DateTimeOffset WindowEnd,
        string[] RequiredTimeframes)> PrepareBookMetadataAsync(
        BacktestRunConfig run,
        AuthorizedRuntimeStrategy[] runtimeStrategies,
        string resultPath,
        PreparedMarketDataRequestReference? reference,
        CancellationToken cancellationToken)
    {
        foreach (var strategy in runtimeStrategies)
        {
            if (strategy.SelectionMode != StrategySelectionMode.Backtest)
                throw new InvalidDataException("Shared replay requires authorized backtest strategies.");
            strategyArtifacts.RequireEnabledIfKnown(strategy.Definition);
        }
        run = await ResolveAdmittedRollingEndAsync(run, reference, cancellationToken);
        RequireTechnicalScreen(run, runtimeStrategies);
        run = await ResolveNewWarmupAsync(run, runtimeStrategies.Select(item => item.Definition).ToArray(), reference, cancellationToken);
        run = FreezeRollingEnd(run);
        preparedDataReference = reference;
        _validatedRuntimeStrategies = runtimeStrategies.ToDictionary(
            artifact => artifact.Definition.StrategyId, StringComparer.Ordinal);
        var strategies = ApplyRunSessionPolicy(run, runtimeStrategies.Select(item => item.Definition).ToArray());
        // Bind diagnostic news evidence and SIP event source before running BacktestRunner's own pre-flight checks.
        var evidence = FrozenBacktestEvidence.FromConfig(run.Engine);
        var previousEvidence = frozenEvidence;
        var previousNews = _historicalNewsProvider;
        var previousBinding = eventPortfolioReplay;
        try
        {
            if (evidence is not null) frozenEvidence = evidence;
            if (evidence?.HistoricalNewsProvider is not null) _historicalNewsProvider = evidence.HistoricalNewsProvider;
            if (eventPortfolioReplay is null && run.Engine.ExecutionSourceManifestPath is not null)
                eventPortfolioReplay = EventPortfolioSourceBinding.FromConfig(run, resultPath);
            RequireHistoricalDiagnosticEvidence(run.Engine, strategies);
            RequireEventBinding(run);
            ValidateRun(run, strategies);
            RunUniverseValidator.RequireResolved(run);
            var (resolvedRun, membership, promotionEvidence) = await ResolveUniverseAsync(run, strategies, cancellationToken, null);
            var (dataStart, evaluationStart, windowEnd) = ResolveWindow(resolvedRun.TimeWindow);
            var requiredTimeframes = ResolveRequiredTimeframes(strategies);
            if (strategies.Any(IsDecisionHour))
                requiredTimeframes = requiredTimeframes.Append(ExecutionRules.DecisionHourFillTimeframe).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (resolvedRun.Engine.ExecutionReplayPolicyId is ExecutionReplayPolicy.DailyRthFiveMinuteV1 or ExecutionReplayPolicy.DailyRthSipPortfolioV1)
                requiredTimeframes = requiredTimeframes.Append(ExecutionReplayPolicy.Timeframe).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return (resolvedRun, strategies, membership, promotionEvidence, dataStart, evaluationStart, windowEnd, requiredTimeframes);
        }
        finally
        {
            frozenEvidence = previousEvidence;
            _historicalNewsProvider = previousNews;
            eventPortfolioReplay = previousBinding;
        }
    }

    // Exposes BacktestRunner's benchmark loader so a shared partition loads each unique benchmark series once.
    internal Task<IReadOnlyList<OhlcvBar>> LoadSharedBenchmarkBarsAsync(
        BacktestRunConfig run,
        IMarketDataProvider provider,
        DateTimeOffset dataStart,
        DateTimeOffset windowEnd,
        int retainedMarketBarCount,
        CancellationToken cancellationToken) =>
        LoadBenchmarkBarsAsync(run, provider, dataStart, windowEnd, retainedMarketBarCount, run.Engine.MaxRetainedReplayBars, cancellationToken);

    // Exposes BacktestRunner's prepared benchmark resolver so benchmarks already in the cohort are borrowed without re-reading.
    internal static IReadOnlyList<OhlcvBar>? TryResolveSharedBenchmarkBars(BacktestRunConfig run, CandlePipelineResult marketState) =>
        ResolvePreparedBenchmarkBars(run, marketState);

    // Exposes BacktestRunner's canonical exchange timezone resolver for shared partition grouping.
    internal static string ResolveSharedExchangeTimezone(IReadOnlyCollection<StrategyDefinition> strategies) =>
        ResolveExchangeTimezone(strategies);

    // Resolves the bounded lookback cap passed to StrategyDecisionRequestAssembler; returns null for reference replay or full-history strategies.
    internal static int? ResolveDecisionMaxBarsPerTimeframe(StrategyDefinition strategy, bool useReferenceExecutionInputs) =>
        useReferenceExecutionInputs
            ? null
            : StrategySubscriptionPlan.ResolveFeatureSet(strategy).RequiredLookbackBars;

    // Direct callers retain authorized strategy identities after resolving and freezing session history before registration.
    public Task<BacktestResult> RunResolvedAsync(BacktestRunConfig run, AuthorizedRuntimeStrategy[] strategies,
        DateTimeOffset startedAt, string resultPath, CancellationToken token)
    {
        foreach (var strategy in strategies)
        {
            if (strategy.SelectionMode != StrategySelectionMode.Backtest)
                throw new InvalidDataException("Direct historical execution requires authorized backtest strategies.");
            strategyArtifacts.RequireEnabledIfKnown(strategy.Identity);
        }
        return RunValidatedAsync(run, strategies, startedAt, resultPath, token);
    }

    // New session declarations use the same authoritative calendar as plan review; an existing prepared request is never re-resolved.
    private async Task<BacktestRunConfig> ResolveNewWarmupAsync(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies,
        PreparedMarketDataRequestReference? reference, CancellationToken token)
    {
        RequireLocalUniverseResolved(run, reference);
        RequireTechnicalScreen(run, strategies);
        BacktestWarmupResolver.ValidateFrozen(run, strategies);
        if (reference is not null || !BacktestWarmupResolver.NeedsResolution(run, strategies)) return run;
        if (verifiedPreparedReplay)
            throw new InvalidDataException("Verified replay requires its captured warmup window and cannot resolve a new one.");
        run = PreparedMarketDataService.ResolveRun(run, run.TimeWindow.End ?? DateTimeOffset.UtcNow);
        return await BacktestWarmupResolver.ResolveAsync(run, strategies, run.TimeWindow.Start!.Value,
            run.TimeWindow.End!.Value, _dataProviders, token, marketDataProviderFactory);
    }

    internal AuthorizedRuntimeStrategy ResolveRuntimeStrategy(StrategyDefinition strategy)
    {
        if (!_validatedRuntimeStrategies.TryGetValue(strategy.StrategyId, out var artifact))
        {
            if (_validatedRuntimeStrategies.Count > 0)
                throw new InvalidDataException("Backtest strategy has no validated artifact identity.");
            return StrategyDecisionRequestAssembler.CreateBacktestRuntimeStrategy(strategy, strategyArtifacts);
        }
        var actualHash = TradingFlow.Domain.Research.EvidenceCanonicalJson.ComputeSha256(
            new CanonicalStrategyDocument(
                artifact.Identity.StrategyId, artifact.Identity.SemanticVersion, strategy, artifact.AdmissionProfile));
        if (artifact.SelectionMode != StrategySelectionMode.Backtest ||
            !actualHash.Equals(artifact.Identity.ContentSha256, StringComparison.Ordinal))
            throw new InvalidDataException("Backtest execution definition differs from its validated artifact identity.");
        return artifact with { Definition = strategy };
    }

    // Refuse unbound treatments before market preparation; all diagnostic books retain the captured evidence graph.
    private void RequireHistoricalDiagnosticEvidence(EngineConfig engine, IReadOnlyList<StrategyDefinition> strategies)
    {
        if (_historicalNewsProvider is null && !strategies.Any(strategy => strategy.EntryRules.HistoricalNewsDiagnostic is not null)) return;
        if (_historicalNewsProvider is null || frozenEvidence is null ||
            !String.Equals(engine.EvidenceManifestSha256, frozenEvidence.ManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(engine.EvidenceDependencyGraphSha256, frozenEvidence.DependencyGraphSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Historical news diagnostic requires its selected manifest and complete frozen dependency graph before execution.");
        if (strategies.Any(strategy => HistoricalNewsPresenceEvaluation.HasStrictNewsRequirements(strategy.EntryRules)))
            throw new InvalidDataException("A frozen historical news diagnostic package cannot replace a selected strategy's strict news requirements.");
        foreach (var strategy in strategies.Where(strategy => strategy.EntryRules.HistoricalNewsDiagnostic is not null))
        {
            var runtime = ResolveRuntimeStrategy(strategy);
            if (runtime.SelectionMode != StrategySelectionMode.Backtest ||
                !HistoricalCompanyNewsDiagnosticPolicy.IsBoundTreatment(strategy.EntryRules.HistoricalNewsDiagnostic,
                    runtime.AdmissionProfile.HistoricalNewsDiagnosticPolicyId))
                throw new InvalidDataException("Historical diagnostic treatments require an exact registered Research strategy admission profile.");
        }
    }

    /// <summary>Keeps original provider responses at the configured raw root while isolating disposable projections and execution journals.</summary>
    internal BacktestRunWorkspace CreateWorkspace(BacktestRunConfig run, string resultPath,
        FrozenBacktestEvidence? verified = null, Action<EngineConfig>? requireLiveScope = null)
    {
        // Every nested operation uses this same clock; independently started runs get a new cutoff.
        run = FreezeRollingEnd(run);
        var guard = requireLiveScope ?? requireLiveEvidenceScope;
        var reusable = verified ?? (guard is not null ? frozenEvidence : null);
        var evidence = reusable is null ? FrozenBacktestEvidence.FromConfig(run.Engine)
            : FrozenBacktestEvidence.FromConfig(run.Engine, reusable, guard
                ?? throw new InvalidOperationException("Evidence reuse requires its live scope owner."));
        var contextProvider = _decisionContextProvider ?? evidence?.StrictContextProvider;
        if (contextProvider is not null && evidence?.HistoricalNewsProvider is not null)
            throw new InvalidDataException("Historical diagnostic evidence cannot be combined with a strict decision-context provider.");
        if (ExecutionReplayPolicy.IsEventPortfolio(run.Engine.ExecutionReplayPolicyId) &&
            run.Engine.ExecutionSourceManifestPath is not null)
            resultPath = ReserveResultPath(resultPath);
        var owner = Path.GetDirectoryName(Path.GetFullPath(resultPath))!;
        if (eventPortfolioReplay is not null && !eventBindingFromConfig && run.Engine.ExecutionSourceManifestPath is not null)
            throw new InvalidOperationException("Choose one explicit event binding or a configured source manifest; their provenance cannot be substituted silently.");
        // Prepared-market and optimizer children each need their own source pass and result paths.
        var executionBinding = eventBindingFromConfig || eventPortfolioReplay is null
            ? EventPortfolioSourceBinding.FromConfig(run, resultPath) : eventPortfolioReplay;
        var inputRoots = logicalInputRoots ?? (run.RawRoot, run.NormalizedRoot);
        // Nested optimizer/preparation work must reuse the original durable owner, never a parent's disposable spool.
        var archiveWriter = _rawArchiveWriter ?? new FileSystemRawArchiveWriter(new RawArchiveOptions(inputRoots.RawRoot));
        var inputs = Path.Combine(owner, ".run-inputs-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(inputs)) throw new IOException("Run input workspace already exists.");
        Directory.CreateDirectory(inputs);
        var scoped = new BacktestRunner(yamlReader, strategyArtifacts, _artifactWriter, _logger, marketDataProviderFactory,
            contextProvider, _opportunityObserver, executionBinding, _dataProviders, preparedDataBindingStore,
            intervalTradePrintSourceFactory, logicalReplayConfiguration: _logicalReplayConfiguration) {
            _csvSourceRoot = _csvSourceRoot ?? inputRoots.NormalizedRoot,
            _transientArtifactRoot = inputs,
            UseReferenceExecutionInputs = UseReferenceExecutionInputs,
            CompactIntradayAudit = CompactIntradayAudit,
            UseDiskIndicatorProjectionCache = UseDiskIndicatorProjectionCache,
            ReplayMetrics = ReplayMetrics,
            logicalInputRoots = inputRoots,
            _rawArchiveWriter = archiveWriter,
            _historicalNewsProvider = evidence?.HistoricalNewsProvider,
            frozenEvidence = evidence,
            requireLiveEvidenceScope = guard,
            preparedDataReference = preparedDataReference,
            preparedData = preparedData,
            verifiedPreparedReplay = verifiedPreparedReplay,
            preparedComparisonId = preparedComparisonId ?? "run-" + Guid.NewGuid().ToString("N"),
            _candlePipeline = new CandlePipelineEngine(
                preparedData is not null || verifiedPreparedReplay
                    ? NullCandleStore.Instance
                    : new LocalFileCandleStore(Path.Combine(inputs, "candles"))),
            eventBindingFromConfig = executionBinding is not null && (eventPortfolioReplay is null || eventBindingFromConfig),
            reservedExecutionResultPath = executionBinding is not null && run.Engine.ExecutionSourceManifestPath is not null ? resultPath : null
        };
        return new(scoped, run with { RawRoot = inputRoots.RawRoot, NormalizedRoot = Path.Combine(inputs, "normalized") },
            inputs, owner, _logger, resultPath);
    }

    /// <summary>Validates a pinned book and publishes shared-engine results, including actual open entry fills in diagnostics.</summary>
    private async Task<BacktestResult> RunCoreAsync(BacktestRunConfig run, StrategyDefinition[] strategies,
        DateTimeOffset startedAt, string resultPath, CancellationToken cancellationToken, IProgress<BacktestProgress>? progress,
        PreparedBacktestMarket? prePreparedMarket = null, UniverseMembership? preResolvedMembership = null,
        UniversePromotionEvidence? preResolvedPromotionEvidence = null)
    {
        RequireHistoricalDiagnosticEvidence(run.Engine, strategies);
        RequireEventBinding(run);
        strategies = ApplyRunSessionPolicy(run, strategies);
        ValidateRun(run, strategies);
        RunUniverseValidator.RequireResolved(run);
        await EnsurePreparedDataAsync(run, strategies, cancellationToken, progress);
        UniverseMembership? membership;
        UniversePromotionEvidence? promotionEvidence;
        if (prePreparedMarket is not null && !strategies.Any(RequiresTechnicalScreen))
        {
            membership = preResolvedMembership;
            promotionEvidence = preResolvedPromotionEvidence;
        }
        else
        {
            var (resolvedRun, resolvedMembership, resolvedPromotion) =
                await ResolveUniverseAsync(run, strategies, cancellationToken, progress);
            run = resolvedRun;
            membership = resolvedMembership;
            promotionEvidence = resolvedPromotion;
        }
        var preparedMarket = prePreparedMarket ?? await PrepareMarketAsync(run, strategies, cancellationToken, progress);
        return await DispatchPreparedAsync(
            run,
            strategies,
            startedAt,
            resultPath,
            preparedMarket,
            cancellationToken,
            progress,
            membership,
            promotionEvidence,
            resolveTechnicalScreen: false);
    }

    /// <summary>
    /// Resolves dated membership and binds verified screen identity for reporting on this execution.
    /// Frozen input settings remain the source of record for reproducing the request.
    /// </summary>
    private async Task<(
        BacktestRunConfig Run,
        UniverseMembership? Membership,
        UniversePromotionEvidence? PromotionEvidence)> ResolveUniverseAsync(
        BacktestRunConfig run,
        IReadOnlyList<StrategyDefinition> strategies,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress,
        bool classifiedTechnical = false)
    {
        var technical = classifiedTechnical || strategies.Any(RequiresTechnicalScreen);
        RequireLocalUniverseResolved(run);
        RunUniverseValidator.RequireResolved(run);
        if (run.Universe is { IsHistoricalScreener: false, RankedMembership: { } ranked })
        {
            var (resolvedMembership, name, manifestSha256, firstSession, qualifiedCount) =
                await ResolveRankedMembershipAsync(run, ranked, strategies, technical, cancellationToken, progress);
            var reporting = run.Validation.BiasRisk with
            {
                ResolvedScreenName = name,
                ResolvedScreenManifestSha256 = manifestSha256,
                FirstQualifiedScreenSession = firstSession,
                QualifiedScreenSymbols = qualifiedCount
            };
            return (run with { Validation = run.Validation with { BiasRisk = reporting } }, resolvedMembership, null);
        }

        if (run.Universe is { IsHistoricalScreener: false, DailyEligibility: not null } fixedList)
        {
            var (datedMembership, firstSession) = await ResolveDailyEligibilityAsync(run, fixedList,
                technical, cancellationToken, progress);
            var reporting = run.Validation.BiasRisk with
            {
                FirstQualifiedScreenSession = firstSession,
                QualifiedScreenSymbols = datedMembership.Tickers.Count
            };
            return (run with { Validation = run.Validation with { BiasRisk = reporting } }, datedMembership, null);
        }

        if (run.Universe is not { } universe || !universe.IsHistoricalScreener)
        {
            return (run, null, null);
        }

        var provider = CreateProvider(run);
        var (_, evaluationStart, windowEnd) = ResolveWindow(run.TimeWindow);
        var dailyTimeframe = ResolveDailyTimeframe(run);

        // The candidate pool is either the static list or, for a broad honest pool, a Finviz
        // screener export. The Finviz screen is applied here; the no-lookahead price/liquidity
        // screen below still runs on top so within-window selection stays point-in-time.
        var configuredTickers = run.Tickers;
        var effectiveUniverse = universe;
        if (universe.UsesFinvizScreen)
        {
            var pool = await ResolveFinvizCandidatePoolAsync(universe, cancellationToken);
            var merged = universe.MergesCuratedAndFinviz
                ? universe.Candidates.Concat(pool)
                : pool;
            configuredTickers = merged
                .Select(ticker => ticker.Trim().ToUpperInvariant())
                .Where(ticker => ticker.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            progress?.Report(BacktestProgress.StageOnly(
                "finviz_candidates",
                $"Candidate pool: {configuredTickers.Count} ({pool.Count} from Finviz{(universe.MergesCuratedAndFinviz ? $" + {universe.Candidates.Count} curated" : String.Empty)})."));
            effectiveUniverse = universe with { Candidates = Array.Empty<string>() };
        }

        progress?.Report(BacktestProgress.StageOnly(
            "resolving_universe",
            $"Screening point-in-time universe as of {evaluationStart:yyyy-MM-dd} (no-lookahead)."));

        var screener = new HistoricalScreenerUniverseProvider(provider);
        var request = new UniverseRequest(configuredTickers, effectiveUniverse, evaluationStart, dailyTimeframe, windowEnd);

        var resolution = await screener.ResolveAsync(request, cancellationToken);
        if (resolution.Tickers.Count == 0)
        {
            throw new InvalidOperationException(
                $"universe resolved zero tickers as of {resolution.AsOfDate:yyyy-MM-dd}. " +
                "Check the candidate pool (static list or Finviz screener), daily data availability, and screen thresholds.");
        }

        await PersistUniverseSnapshotAsync(run, resolution, cancellationToken);

        // Per-run (default): trade the as-of selection. Per-day: trade the union of every
        // ticker ever eligible, gated day-by-day at trade acceptance.
        UniverseMembership? membership = null;
        IReadOnlyList<string> effectiveTickers = resolution.Tickers;
        if (universe.IsPerDayRescreen)
        {
            membership = await screener.ResolveMembershipAsync(request, cancellationToken);
            var union = membership.Tickers.ToArray();
            if (union.Length == 0)
            {
                throw new InvalidOperationException(
                    "per_day universe has zero eligible tickers across the window. Check the candidate pool and screen thresholds.");
            }

            effectiveTickers = union;
        }

        progress?.Report(BacktestProgress.StageOnly(
            "resolved_universe",
            universe.IsPerDayRescreen
                ? $"Per-day universe: {effectiveTickers.Count} ticker(s) ever eligible from {configuredTickers.Count} candidate(s)."
                : $"Universe: {resolution.Tickers.Count} ticker(s) selected from {configuredTickers.Count} candidate(s), {resolution.Rejections.Count} rejected."));

        var biasRisk = run.Validation.BiasRisk with
        {
            UniverseAsOfDate = resolution.AsOfDate
        };
        var resolvedRun = run with
        {
            Tickers = effectiveTickers,
            Validation = run.Validation with { BiasRisk = biasRisk }
        };
        // Current Finviz exports and static candidate lists are not historical provider
        // snapshots. They are useful for research, but cannot prove point-in-time membership.
        // Promotion therefore remains fail-closed until an archived snapshot ledger is supplied.
        return (resolvedRun, membership, null);
    }

    /// <summary>Prepares shared completed market inputs using the consistent price basis required by exact admitted strategies.</summary>
    public async Task<PreparedBacktestMarket> PrepareMarketAsync(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null)
    {
        run = FreezeRollingEnd(run);
        strategies = ApplyRunSessionPolicy(run, strategies);
        RequireScreenForTechnicalStrategies(run, strategies.Where(RequiresTechnicalScreen).ToArray());
        ValidateRun(run, strategies);
        await EnsurePreparedDataAsync(run, strategies, cancellationToken, progress);
        if (ExecutionReplayPolicy.IsEventPortfolio(run.Engine.ExecutionReplayPolicyId) && eventPortfolioReplay is null)
            throw new InvalidOperationException("The SIP portfolio policy requires a frozen event source binding; candle fallback is forbidden.");

        var evidenceRules = strategies.Select(strategy => MarketEvidenceOperationalRules.ForExecutionTimingPolicy(
            ResolveRuntimeStrategy(strategy).AdmissionProfile.ExecutionTimingPolicy)).Distinct().ToArray();
        if (evidenceRules.Length != 1)
            throw new InvalidOperationException("Shared market preparation requires strategies with the same admitted price-adjustment basis.");
        var (dataStart, evaluationStart, windowEnd) = ResolveWindow(run.TimeWindow);
        // A daily eligible-list research screen reads each stock only from its first eligible day minus the warm-up.
        var source = CreateProvider(run);
        if (HasPreparedReplayInputs() && source is not IMarketSessionScheduleProvider)
            throw new InvalidDataException("Local replay requires exchange sessions from its verified market selection.");
        var provider = CompletedBacktestDataProvider.Wrap(ResearchScreenDataWindows.Apply(source,
            ResearchScreenDataWindows.Starts(run, dataStart, evaluationStart, windowEnd)));

        var totalTickerCount = run.Tickers.Count;
        var requiredTimeframes = ResolveRequiredTimeframes(strategies);
        var indicatorTimeframes = strategies
            .SelectMany(StrategyDecisionRequestAssembler.ResolveIndicatorTimeframes)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(TimeframeParser.Parse)
            .ToArray();
        // Decision-hour strategies decide on and fill on hourly bars beside their daily series.
        if (strategies.Any(IsDecisionHour))
        {
            requiredTimeframes = requiredTimeframes.Append(ExecutionRules.DecisionHourFillTimeframe).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            indicatorTimeframes = indicatorTimeframes.Append(ExecutionRules.DecisionHourFillTimeframe).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        // SIP fills use physical events; observed five-minute bars are also needed for separately verified close valuation.
        if (run.Engine.ExecutionReplayPolicyId is ExecutionReplayPolicy.DailyRthFiveMinuteV1 or ExecutionReplayPolicy.DailyRthSipPortfolioV1)
            requiredTimeframes = requiredTimeframes.Append(ExecutionReplayPolicy.Timeframe).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var rollingExecutionStore = CreateRollingExecutionInputs();
        var verifiedCandles = preparedData is not null;
        var pipelineProgress = progress is null ? null : new MarketPipelineProgress(progress, totalTickerCount);
        progress?.Report(new BacktestProgress(
            "market_pipeline",
            $"Preparing reusable market state for {totalTickerCount} ticker(s), {requiredTimeframes.Length} required timeframe(s).",
            null,
            0,
            totalTickerCount));

        var marketState = await _candlePipeline.RunAsync(
            new CandlePipelineRequest(
                run.Tickers,
                run.Intervals,
                requiredTimeframes,
                run.DerivedTimeframes.Source,
                dataStart,
                windowEnd,
                run.Engine.BoundedCapacity,
                run.Engine.WorkerCount,
                IncludeExtendedHours: true,
                ResolveExchangeTimezone(strategies),
                CreateCandleStoreContext(run),
                run.Engine.MaxRetainedReplayBars, evidenceRules[0],
                BacktestCalendarBounds.IntradayLastRequiredDate(run, windowEnd, ResolveExchangeTimezone(strategies)),
                IndicatorTimeframes: UseReferenceExecutionInputs ? indicatorTimeframes : [],
                RollingSourceStore: rollingExecutionStore,
                PersistCandleArchive: !verifiedCandles,
                UseDeterministicProgress: verifiedCandles),
            provider,
            cancellationToken,
            pipelineProgress);

        // The provider and normalizer run once; consumers share each exact calculation on the completed-candle clock.
        IReadOnlyList<PreparedStrategySnapshots>? strategySnapshots = null;
        if (!UseReferenceExecutionInputs)
            (marketState, strategySnapshots) = await PrepareSubscribedIndicatorsAsync(
                run, strategies, marketState, cancellationToken, progress);

        var retainedMarketBarCount = marketState.TickerStates.Values.Sum(state =>
            state.BarsByTimeframe.Values.Sum(bars => bars.Count));
        EnsureReplayRetentionLimit(
            retainedBars: 0,
            additionalBars: retainedMarketBarCount,
            run.Engine.MaxRetainedReplayBars);

        var benchmarkBars = ResolvePreparedBenchmarkBars(run, marketState) ??
            await LoadBenchmarkBarsAsync(
                run,
                provider,
                dataStart,
                windowEnd,
                retainedMarketBarCount,
                run.Engine.MaxRetainedReplayBars,
                cancellationToken);
        progress?.Report(new BacktestProgress(
            "market_pipeline",
            $"Prepared reusable market state for {marketState.TickerStates.Count}/{totalTickerCount} ticker(s).",
            null,
            totalTickerCount,
            totalTickerCount));

        var provenance = MarketPriceBasis.ReadProvenance(source);
        return new PreparedBacktestMarket(
            marketState,
            benchmarkBars,
            dataStart,
            evaluationStart,
            evaluationStart,
            windowEnd,
            preparedData?.Summary)
        {
            SourceProvenance = provenance,
            StrategySnapshots = strategySnapshots,
            PriceBasis = MarketPriceBasis.FromBases(marketState.TickerStates.Values, provenance)
        };
    }

    /// <summary>Revalidates the frozen screen so a prepared-market caller cannot supply replacement membership.</summary>
    public Task<BacktestResult> RunPreparedAsync(
        BacktestRunConfig run,
        StrategyDefinition[] strategies,
        DateTimeOffset startedAt,
        string resultPath,
        PreparedBacktestMarket preparedMarket,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        UniverseMembership? universeMembership = null,
        UniversePromotionEvidence? universePromotionEvidence = null) =>
        DispatchPreparedAsync(run, strategies, startedAt, resultPath, preparedMarket, cancellationToken, progress,
            universeMembership, universePromotionEvidence, resolveTechnicalScreen: true);

    /// <summary>Verifies one optimizer's frozen screen once, then holds its membership and window for every permutation.</summary>
    internal async Task<Func<StrategyDefinition, string, IProgress<BacktestProgress>?, Task<BacktestResult>>> BindPreparedOptimizationAsync(
        BacktestRunConfig run, AuthorizedRuntimeStrategy baseStrategy, PreparedBacktestMarket market, CancellationToken token)
    {
        UniverseMembership? membership = null;
        var technical = baseStrategy.Definition.RequiresHistoricalScreen(baseStrategy.Identity);
        if (technical)
            (run, membership, _) = await ResolveUniverseAsync(run, [baseStrategy.Definition], token, progress: null, classifiedTechnical: true);
        return (strategy, path, progress) => DispatchPreparedAsync(run, [strategy], DateTimeOffset.UtcNow, path,
            market, token, progress, membership, universePromotionEvidence: null, resolveTechnicalScreen: false, classifiedTechnical: technical);
    }

    /// <summary>Preserves the isolated execution workspace and verifies any membership supplied through the public replay path.</summary>
    private async Task<BacktestResult> DispatchPreparedAsync(
        BacktestRunConfig run, StrategyDefinition[] strategies, DateTimeOffset startedAt, string resultPath,
        PreparedBacktestMarket preparedMarket, CancellationToken cancellationToken, IProgress<BacktestProgress>? progress,
        UniverseMembership? universeMembership, UniversePromotionEvidence? universePromotionEvidence, bool resolveTechnicalScreen,
        bool classifiedTechnical = false)
    {
        run = FreezeRollingEnd(run);
        var technical = classifiedTechnical ? strategies : strategies.Where(RequiresTechnicalScreen).ToArray();
        if (technical.Length > 0)
        {
            RequireScreenForTechnicalStrategies(run, technical);
            var (_, start, end) = ResolveWindow(run.TimeWindow);
            if (preparedMarket.EvaluationStart != start || preparedMarket.WindowStart != start || preparedMarket.WindowEnd != end)
                throw new InvalidDataException("The prepared market window differs from the frozen technical backtest screen window.");
        }
        if (_transientArtifactRoot is null || eventBindingFromConfig)
        {
            var workspace = CreateWorkspace(run, resultPath);
            workspace.Runner._validatedRuntimeStrategies = _validatedRuntimeStrategies;
            return await workspace.ExecuteAsync(() => ExecuteAsync(workspace.Runner, workspace.Run, workspace.ResultPath));
        }
        return await ExecuteAsync(this, run, resultPath);

        // An external caller's membership and promotion evidence never grant technical entry or promotion.
        async Task<BacktestResult> ExecuteAsync(BacktestRunner runner, BacktestRunConfig scopedRun, string scopedResultPath)
        {
            var membership = universeMembership;
            var promotion = universePromotionEvidence;
            if (resolveTechnicalScreen && technical.Length > 0)
                (scopedRun, membership, promotion) = await runner.ResolveUniverseAsync(scopedRun, strategies, cancellationToken, progress);
            return await runner.RunPreparedCoreAsync(scopedRun, strategies, startedAt, scopedResultPath, preparedMarket,
                cancellationToken, progress, membership, promotion);
        }
    }

    /// <summary>Requires retrospective preparation proof before any simulation, then publishes the original selected-data identity.</summary>
    private async Task<BacktestResult> RunPreparedCoreAsync(
        BacktestRunConfig run,
        StrategyDefinition[] strategies,
        DateTimeOffset startedAt,
        string resultPath,
        PreparedBacktestMarket preparedMarket,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress = null,
        UniverseMembership? universeMembership = null,
        UniversePromotionEvidence? universePromotionEvidence = null)
    {
        _ = RetrospectiveWishlistExecution.Current?.RequireResult(preparedData?.Summary ?? preparedMarket.PreparedMarketData);
        RequireEventBinding(run);
        strategies = ApplyRunSessionPolicy(run, strategies);
        ValidateRun(run, strategies);
        preparedStrategySnapshots = preparedMarket.StrategySnapshots?.ToDictionary(
            item => (item.StrategyId, item.Ticker), item => item.Snapshots)
            ?? new();
        var preparedMarketBarCount = preparedMarket.MarketState.TickerStates.Values.Sum(state =>
            state.BarsByTimeframe.Values.Sum(bars => bars.Count));
        var benchmarkAliasesPreparedMarket = preparedMarket.MarketState.TickerStates.Values
            .SelectMany(state => state.BarsByTimeframe.Values)
            .Any(bars => ReferenceEquals(bars, preparedMarket.BenchmarkBars));
        EnsureReplayRetentionLimit(
            preparedMarketBarCount,
            benchmarkAliasesPreparedMarket ? 0 : preparedMarket.BenchmarkBars.Count,
            run.Engine.MaxRetainedReplayBars);
        if (ExecutionReplayPolicy.IsIntradayCandle(run.Engine.ExecutionReplayPolicyId))
        {
            EnsureStrategyWorkItemLimit(run.Tickers.Count, strategies.Length, run.Engine.MaxStrategyWorkItems);
            return await RunIntradayPreparedAsync(run, strategies.Single(), startedAt, resultPath,
                preparedMarket, cancellationToken, progress, universePromotionEvidence, universeMembership);
        }
        using var candidateHypothesisJournal = new ExecutionEventJournal(CreateExecutionJournalPath("candidate"));
        using var portfolioExecutionJournal = new ExecutionEventJournal(CreateExecutionJournalPath("portfolio"), new FirstFillProgress(progress).Report);
        var executionAuditor = new ExecutionAuditor(
            capacity: 1,
            sink: candidateHypothesisJournal,
            evidenceScope: "candidate_hypothesis");
        // Only query live/cached news providers when at least one strategy in this run actually consumes news or catalysts.
        var catalystProvider = strategies.Any(HistoricalNewsPresenceEvaluation.StrategyUsesNews)
            ? CreateNewsProvider(run)
            : null;
        var catalystStreamer = new CatalystStreamer(catalystProvider);
        using var newsHistory = catalystProvider is null ? null : new BacktestCatalystHistory(
            Path.Combine(TransientArtifactRoot, "candles", "news-projection-" + Guid.NewGuid().ToString("N") + ".sqlite"));
        decisionHourIndicators = preparedMarket.MarketState.Indicators;
        decisionHourEvidence = new DecisionHourEvidenceCache();
        decisionHourDroppedHourlyBars = 0;

        var completedTickerCount = 0;
        var totalTickerCount = run.Tickers.Count;
        progress?.Report(new BacktestProgress(
            "preparing_ticker_contexts",
            $"Preparing {totalTickerCount} ticker context(s) with catalysts and indicators.",
            null,
            completedTickerCount,
            totalTickerCount));

        var catalystStart = ResolveCatalystLoadStart(run, strategies, preparedMarket.DataStart, preparedMarket.WindowStart);
        var tickerContexts = await BuildPreparedTickerContextsAsync(
            run,
            preparedMarket.MarketState,
            catalystStreamer,
            newsHistory,
            catalystStart,
            preparedMarket.WindowStart,
            preparedMarket.WindowEnd,
            cancellationToken,
            progress);
        var catalystDiagnostics = newsHistory?.GetFilterDiagnostics();
        ValidateLoadedCatalystAdmissibility(run, strategies, catalystDiagnostics);
        InitializeBacktestEarningsSupport(run, strategies);
        var regimeCalendars = await BuildRegimeCalendarsAsync(
            run,
            strategies,
            preparedMarket.DataStart,
            preparedMarket.WindowEnd,
            cancellationToken, preparedMarket.WindowStart);
        // Decision-hour runs read only regular-session hourly bars (the calendar is loaded with the regime calendars above).
        if (strategies.Any(IsDecisionHour))
            (tickerContexts, decisionHourDroppedHourlyBars) = KeepRegularSessionHourlyBars(tickerContexts);

        foreach (var strategy in strategies)
        {
            progress?.Report(BacktestProgress.StrategyGroup(strategy.StrategyName, totalTickerCount));
        }

        EnsureStrategyWorkItemLimit(
            run.Tickers.Count,
            strategies.Length,
            run.Engine.MaxStrategyWorkItems);
        var retainedCandidateBudget = new RetainedCandidateBudget(run.Engine.MaxRetainedCandidates);
        var workItems = run.Tickers
            .SelectMany(ticker => strategies.Select(strategy => new StrategyTickerWorkItem(ticker, strategy)))
            .ToArray();
        var completedWorkItemCount = 0;
        var totalWorkItemCount = workItems.Length;
        progress?.Report(new BacktestProgress(
            "running_strategy_matrix",
            $"Running {totalWorkItemCount} strategy/ticker evaluation work item(s).",
            null,
            completedWorkItemCount,
            totalWorkItemCount));

        var strategyTickerBatches = new System.Collections.Concurrent.ConcurrentBag<StrategyTickerBacktestBatch>();
        using var decisionClock = UseReferenceExecutionInputs ? null : new BacktestDecisionClock();
        var strategyWorkItemTimeout = ResolveStrategyWorkItemTimeout(run.Engine.TickerTimeoutSeconds);
        // Books suspend at their next decision without occupying a worker thread or hiding later books behind a worker limit.
        var evaluationTasks = workItems.Select((item, rank) => EvaluateWorkItemAsync(item, rank)).ToArray();
        try
        {
            if (decisionClock is not null)
                await DispatchPreparedDecisionClocksAsync(tickerContexts, decisionClock, preparedMarket.WindowEnd, cancellationToken);
            await Task.WhenAll(evaluationTasks);
        }
        catch
        {
            decisionClock?.Cancel();
            try { await Task.WhenAll(evaluationTasks); } catch { /* Preserve the first failure after releasing suspended books. */ }
            throw;
        }

        // Run the existing request, journal and fill adapters once, resuming only after the completed-clock barrier.
        async Task EvaluateWorkItemAsync(StrategyTickerWorkItem workItem, int rank)
        {
            var token = cancellationToken;
            var participant = decisionClock?.CreateParticipant(rank);
            try
            {
                progress?.Report(new BacktestProgress(
                    "running_strategy_ticker",
                    $"Evaluating {workItem.Strategy.StrategyName} on {workItem.Ticker}.",
                    workItem.Ticker,
                    Volatile.Read(ref completedWorkItemCount),
                    totalWorkItemCount,
                    workItem.Strategy.StrategyName));

                using var workItemCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (participant is null) workItemCancellation.CancelAfter(strategyWorkItemTimeout);
                else participant.TrackActiveTimeout(workItemCancellation, strategyWorkItemTimeout);
                var candidateJournalPath = CreateCandidateAuditJournalPath();
                try
                {
                    strategyTickerBatches.Add(await ProcessPreparedStrategyTickerAsync(
                        run,
                        tickerContexts,
                        workItem.Strategy,
                        workItem.Ticker,
                        preparedMarket.WindowStart,
                        preparedMarket.WindowEnd,
                        universeMembership,
                        regimeCalendars.TryGetValue(workItem.Strategy.StrategyId, out var regimeCalendar)
                            ? regimeCalendar
                            : null,
                        executionAuditor,
                        candidateJournalPath,
                        retainedCandidateBudget,
                        workItemCancellation.Token, participant));
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    strategyTickerBatches.Add(StrategyTickerBacktestBatch.Failed(
                        workItem.Ticker,
                        workItem.Strategy,
                        $"strategy_ticker_timeout_after_{(int)strategyWorkItemTimeout.TotalSeconds}s",
                        candidateAuditJournalPath: File.Exists(candidateJournalPath) ? candidateJournalPath : null));
                }

                var completed = Interlocked.Increment(ref completedWorkItemCount);
                progress?.Report(new BacktestProgress(
                    "finished_strategy_ticker",
                    $"Finished {workItem.Strategy.StrategyName} on {workItem.Ticker}.",
                    workItem.Ticker,
                    completed,
                    totalWorkItemCount,
                    workItem.Strategy.StrategyName));

            }
            finally
            {
                participant?.Complete();
            }
        }

        progress?.Report(BacktestProgress.StageOnly("building_results", "Building portfolio, strategy, and analyzer results."));
        var batches = strategyTickerBatches.ToArray();
        var tickerResults = run.Tickers
            .Select(ticker =>
            {
                if (!tickerContexts.TryGetValue(ticker, out var context) || context.ErrorMessage is not null)
                {
                    return TickerBacktestResult.Failed(
                        ticker,
                        new InvalidOperationException(context?.ErrorMessage ?? $"No prepared market state was produced for ticker {ticker}."));
                }

                var candidateCount = batches
                    .Where(batch => batch.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase))
                    .Sum(batch => batch.CandidateTrades.Count);
                return TickerBacktestResult.Completed(ticker, context.TotalPreparedBarCount, candidateCount);
            })
            .ToArray();
        var activeContexts = tickerContexts.Values
            .Where(context => context.ErrorMessage is null)
            .ToArray();
        var useDirectRollingView = !UseReferenceExecutionInputs &&
            run.Engine.ExecutionReplayPolicyId == ExecutionReplayPolicy.DailyRthFiveMinuteV1 &&
            !strategies.Any(IsDecisionHour);
        var rollingMarketView = useDirectRollingView
            ? RollingExecutionMarketView.TryBorrow(
                activeContexts.Select(context => (context.Ticker, context.BarsByTimeframe)),
                preparedMarket.WindowStart,
                preparedMarket.WindowEnd,
                cancellationToken)
            : null;
        var executionBars = activeContexts.SelectMany(context => context.ProcessedBars);
        using var executionSpool = ownedRollingInputs.Count > 0 && useDirectRollingView && rollingMarketView is null
            ? ExecutionCandleSpool.Write(Path.Combine(TransientArtifactRoot, "candles", $"execution-{Guid.NewGuid():N}.db"),
                executionBars, cancellationToken)
            : null;
        IReadOnlyCollection<OhlcvBar> allBars = (IReadOnlyCollection<OhlcvBar>?)rollingMarketView
            ?? (IReadOnlyCollection<OhlcvBar>?)executionSpool
            ?? executionBars.ToArray();
        var candidates = batches
            .SelectMany(x => x.CandidateTrades)
            .OrderBy(x => x.EntryTimestamp)
            .ThenBy(x => x.Ticker, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var fineExecutionQuietIntervals = await ResolveAndPublishFineExecutionQuietIntervalsAsync(
            run, strategies, candidates, tickerContexts, cancellationToken);
        if (_opportunityObserver is not null)
            await _opportunityObserver.ObserveAsync(CaptureOpportunities(run.RunName, run.Portfolio,
                strategies, candidates, allBars, universeMembership, regimeCalendars), cancellationToken);
        var candidateAuditJournals = batches
            .Select(batch => batch.CandidateAuditJournalPath)
            .Where(path => !String.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToArray();
        var candidateDiagnostics = batches.Select(batch => batch.Diagnostics).ToArray();
        var stoppingBatches = StoppingBatches(run, batches);
        // Native daily books and kept-gap 5m as-traded books without a precommitted terminal open retain actual cutoff
        // exposure and produce verified source-session marked-to-market accounting; account-loss and terminal-open runs keep their own paths.
        var usesNativeDailyAccounting = run.Engine.ExecutionReplayPolicyId is null ||
            (run.Engine.ExecutionReplayPolicyId == ExecutionReplayPolicy.DailyRthFiveMinuteV1 &&
             run.Engine.PrecommittedLiquidationSourceUtc is null &&
             run.Engine.AccountLossReplay is not { Enabled: true });
        var accounting = usesNativeDailyAccounting && strategies.All(s => s.Execution.Timeframe == "1d" &&
            s.Session.ExchangeTimezone == "America/New_York" && !s.Session.IsContinuousMarket)
            ? new NativeDailyAccountingContext(preparedMarket.WindowStart.ToUniversalTime(), preparedMarket.WindowEnd.ToUniversalTime(),
                candidateSessionSchedules ?? throw new InvalidDataException("Native daily accounting requires authoritative sessions."),
                run.Engine.PrecommittedLiquidationSourceUtc is null)
                { ExecutionUnavailableFromSession = stoppingBatches.Count > 0
                        ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(preparedMarket.WindowStart,
                            TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).DateTime) : null,
                    ResearchScreenHoldingRules = run.Universe?.RankedMembership is not null,
                    SplitExDates = await ResearchScreenSplitExDatesAsync(run, strategies, cancellationToken) } : null;
        // Each isolated strategy book and the unified book share calendar inputs but own their capital and loss latches.
        var lossInputs = run.Engine.AccountLossReplay is { Enabled: true } loss
            ? new BacktestAccountLossInputs(loss, candidateSessionSchedules
                ?? throw new InvalidDataException("Sampled account loss requires an authoritative exchange calendar."),
                preparedMarket.WindowStart, preparedMarket.WindowEnd) : null;
        var eventOutcome = run.Engine.ExecutionReplayPolicyId == ExecutionReplayPolicy.DailyRthSipPortfolioV1
            ? await ExecuteEventPortfolioAsync(run, strategies, candidates, allBars,
                universeMembership, regimeCalendars, portfolioExecutionJournal, cancellationToken)
            : accounting is not null || lossInputs is not null ? BuildUnifiedPortfolioTradesWithAudit(run.Portfolio, strategies, candidates,
                universeMembership, regimeCalendars, allBars, portfolioExecutionJournal, accounting, lossInputs, fineExecutionQuietIntervals) : null;
        await PublishDataGapsAsync(run, batches, stoppingBatches, eventOutcome?.Trades ?? [], cancellationToken,
            eventOutcome?.DecisionHourCounts);
        if (eventOutcome?.State is { } nativeState && stoppingBatches.Count > 0)
            eventOutcome = eventOutcome with { State = NativeDailySessionLedger.MarkUnavailableFrom(nativeState,
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(preparedMarket.WindowStart,
                    TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).DateTime),
                "Selected work items failed: " + String.Join("; ", stoppingBatches
                    .Select(b => $"{b.Ticker} ({b.StrategyId}): {b.ErrorMessage}")), accounting) };
        var unifiedPortfolio = BuildUnifiedPortfolioResult(
            run.Portfolio,
            strategies,
            candidates,
            allBars,
            universeMembership,
            regimeCalendars,
            portfolioExecutionJournal, eventOutcome, fineExecutionQuietIntervals);
        var unifiedCompletedTradesForAudit = unifiedPortfolio.CompletedTrades;
        var economicResultsComplete = unifiedPortfolio.EconomicResultsComplete && stoppingBatches.Count == 0;
        if (!economicResultsComplete)
        {
            unifiedPortfolio = SuppressUnifiedPortfolioEconomicClaims(unifiedPortfolio);
        }
        var strategyResults = BuildStrategyResults(
            run.Portfolio,
            strategies,
            candidates,
            allBars,
            candidateDiagnostics,
            universeMembership,
            regimeCalendars, strategies.Length == 1 ? eventOutcome : null, accounting, lossInputs, fineExecutionQuietIntervals);
        if (!economicResultsComplete)
        {
            strategyResults = strategyResults
                .Select(SuppressStrategyEconomicClaims)
                .ToArray();
        }
        var diagnostics = BuildDiagnostics(
            strategies,
            strategyResults,
            candidateDiagnostics);
        var bestStrategy = SelectBestActiveStrategy(strategyResults);
        var winner = bestStrategy is null
            ? null
            : new WinnerStrategySummary(
                bestStrategy.StrategyId,
                bestStrategy.StrategyName,
                bestStrategy.EndingCapital,
                bestStrategy.NetProfit,
                bestStrategy.TotalReturnPct,
                bestStrategy.AverageDailyReturnPct,
                bestStrategy.MaxDrawdownPct,
                bestStrategy.AcceptedTradeCount,
                bestStrategy.RejectedTradeCount);
        var validation = _validator.Validate(run, allBars, preparedMarket, strategyResults, candidateSessionSchedules);
        var missedMoves = BuildMissedMoveAudits(strategies, unifiedCompletedTradesForAudit, allBars,
            unifiedPortfolio.PortfolioState);
        var publishedEconomics = BuildPublishedEconomicSummary(
            run.Portfolio.StartingCapital,
            bestStrategy,
            winner,
            economicResultsComplete);
        var universePromotion = new UniversePromotionEligibilityValidator()
            .Validate(universePromotionEvidence);

        progress?.Report(BacktestProgress.StageOnly("writing_result", $"Writing result {Path.GetFileName(resultPath)}."));
        var result = new BacktestResult(
            run.RunName,
            resultPath,
            startedAt,
            DateTimeOffset.UtcNow,
            run.Portfolio.StartingCapital,
            publishedEconomics.EndingCapital,
            publishedEconomics.NetProfit,
            publishedEconomics.TotalReturnPct,
            publishedEconomics.AverageDailyReturnPct,
            bestStrategy?.TradingDayCount ?? 0,
            publishedEconomics.MaxDrawdownPct,
            publishedEconomics.Winner,
            tickerResults.Sum(x => x.ProcessedBarCount),
            bestStrategy?.CandidateTradeCount ?? 0,
            bestStrategy?.AcceptedTradeCount ?? 0,
            bestStrategy?.RejectedTradeCount ?? 0,
            publishedEconomics.WinningTradeCount,
            publishedEconomics.LosingTradeCount,
            strategyResults,
            tickerResults,
            validation,
            publishedEconomics.CompletedTrades,
            diagnostics,
            missedMoves,
            Array.Empty<FinalizedOrder>(),
            unifiedPortfolio,
            universePromotion,
            CandidateDecisionAudit: Array.Empty<BacktestCandidateDecisionAudit>(),
            ExecutionAudit: Array.Empty<BacktestExecutionAuditEvent>(),
            EconomicResultsComplete: economicResultsComplete,
            PreparedMarketData: preparedData?.Summary ?? preparedMarket.PreparedMarketData)
        {
            PortfolioState = unifiedPortfolio.PortfolioState,
            AccountLossReplay = BacktestAccountLossReplayReport.From(run.Engine.AccountLossReplay),
            DecisionContextEvidence = frozenEvidence?.Provenance ?? (_decisionContextProvider as FrozenManifestDecisionContextProvider)?.Provenance,
            HistoryEligibility = batches.Where(b => b.HistoryEligibility is not null)
                .Select(b => b.HistoryEligibility!).OrderBy(h => h.StrategyId).ThenBy(h => h.Ticker).ToArray(),
            CatalystDiagnostics = catalystDiagnostics,
            EarningsScheduleDiagnostics = BuildAndLogBacktestEarningsDiagnostics(run)
        };

        result = AttachRetrospectiveProvenance(result, run);
        var artifacts = await WriteResultAsync(
            resultPath,
            result,
            run.Artifacts,
            candidateHypothesisJournal,
            portfolioExecutionJournal,
            unifiedCompletedTradesForAudit,
            candidateAuditJournals,
            totalWorkItemCount,
            batches,
            cancellationToken);
        result = result with
        {
            ResultPath = artifacts.ResultPath,
            CandidateDecisionAuditPath = artifacts.CandidateDecisionAuditPath,
            CandidateDecisionAudit = Array.Empty<BacktestCandidateDecisionAudit>(),
            ExecutionAuditPath = artifacts.PortfolioExecutionAuditPath,
            ExecutionAudit = Array.Empty<BacktestExecutionAuditEvent>(),
            CandidateHypothesisAuditPath = artifacts.CandidateHypothesisAuditPath,
            PortfolioExecutionAuditPath = artifacts.PortfolioExecutionAuditPath,
            ArtifactManifestPath = artifacts.ArtifactManifestPath,
            ArtifactReferences = artifacts.ArtifactReferences
        };
        candidateHypothesisJournal.Dispose();
        portfolioExecutionJournal.Dispose();
        foreach (var journalPath in candidateAuditJournals
                     .SelectMany(path => new[] { path, BacktestCandidateJournal.StatePath(path) })
                     .Append(candidateHypothesisJournal.Path)
                     .Append(portfolioExecutionJournal.Path))
        {
            try
            {
                File.Delete(journalPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                progress?.Report(BacktestProgress.StageOnly(
                    "cleanup_warning",
                    $"Result is complete, but candidate audit spool cleanup failed for {Path.GetFileName(journalPath)}: {exception.Message}"));
            }
        }
        progress?.Report(BacktestProgress.StageOnly("completed", "Backtest completed."));
        return result;
    }

    internal static StrategyBacktestResult SuppressStrategyEconomicClaims(
        StrategyBacktestResult result) =>
        result with
        {
            EndingCapital = result.StartingCapital,
            NetProfit = 0m,
            TotalReturnPct = 0m,
            AverageDailyReturnPct = 0m,
            MaxDrawdownPct = 0m,
            WinningTradeCount = 0,
            LosingTradeCount = 0,
            CompletedTrades = result.PortfolioState is null ? Array.Empty<BacktestTrade>() : result.CompletedTrades,
            EconomicResultsComplete = false
        };

    internal static UnifiedPortfolioBacktestResult SuppressUnifiedPortfolioEconomicClaims(
        UnifiedPortfolioBacktestResult result) =>
        result with
        {
            EndingCapital = result.StartingCapital,
            NetProfit = 0m,
            TotalReturnPct = 0m,
            MaxDrawdownPct = 0m,
            WinningTradeCount = 0,
            LosingTradeCount = 0,
            CompletedTrades = result.PortfolioState is null ? Array.Empty<BacktestTrade>() : result.CompletedTrades,
            EconomicResultsComplete = false
        };

    internal static PublishedBacktestEconomicSummary BuildPublishedEconomicSummary(
        decimal startingCapital,
        StrategyBacktestResult? bestStrategy,
        WinnerStrategySummary? winner,
        bool economicResultsComplete)
    {
        if (!economicResultsComplete)
        {
            return new PublishedBacktestEconomicSummary(
                startingCapital,
                0m,
                0m,
                0m,
                0m,
                null,
                0,
                0,
                Array.Empty<BacktestTrade>());
        }

        return new PublishedBacktestEconomicSummary(
            bestStrategy?.EndingCapital ?? startingCapital,
            bestStrategy?.NetProfit ?? 0m,
            bestStrategy?.TotalReturnPct ?? 0m,
            bestStrategy?.AverageDailyReturnPct ?? 0m,
            bestStrategy?.MaxDrawdownPct ?? 0m,
            winner,
            bestStrategy?.WinningTradeCount ?? 0,
            bestStrategy?.LosingTradeCount ?? 0,
            bestStrategy?.CompletedTrades ?? Array.Empty<BacktestTrade>());
    }

    private static StrategyDefinition[] ApplyRunSessionPolicy(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies)
    {
        _ = run;
        return strategies.ToArray();
    }

    /// <summary>Rejects incompatible run modes and exit policies before collecting or replaying market data.</summary>
    private void ValidateRun(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies)
    {
        foreach (var strategy in strategies) strategy.Execution.EntryWindow?.Validate(strategy);
        if (strategies.Any(strategy => strategy.Execution.EntryWindow is not null) &&
            run.Engine.ExecutionReplayPolicyId != ExecutionReplayPolicy.DailyRthFiveMinuteV1)
            throw new InvalidOperationException("The next-open entry window requires the daily RTH five-minute causal replay adapter.");
        run.Engine.AccountLossReplay?.Validate(run.Mode, run.Engine.ExecutionReplayPolicyId);
        if (ExecutionReplayPolicy.IsIntradayCandle(run.Engine.ExecutionReplayPolicyId))
            ValidateIntradayRun(run, strategies);
        else
            foreach (var strategy in strategies) TechnicalExecutionEngine.RequireSupportedExitPolicy(strategy);
        // Per-share commission and the gross exposure limit are applied only by the intraday candle replay; any other
        // replay would silently ignore them.
        if ((run.Portfolio.CommissionPerShare != 0m || run.Portfolio.MaxGrossExposurePct is not null) &&
            !ExecutionReplayPolicy.IsIntradayCandle(run.Engine.ExecutionReplayPolicyId))
            throw new InvalidOperationException("portfolio.commission_per_share and portfolio.max_gross_exposure_pct need an intraday candle replay policy.");
        if (run.Portfolio.CommissionPerShare < 0m || run.Portfolio.MaxGrossExposurePct is <= 0m)
            throw new InvalidOperationException("portfolio.commission_per_share must be non-negative and portfolio.max_gross_exposure_pct positive.");
        RequireRotationSettingsSupported(run, strategies);
        if (run.Engine.ExecutionReplayPolicyId is not null && !ExecutionReplayPolicy.IsIntradayCandle(run.Engine.ExecutionReplayPolicyId))
            foreach (var strategy in strategies)
                ValidateFineExecutionPolicy(run, ResolveRuntimeStrategy(strategy), strategy);
        foreach (var strategy in strategies)
        {
            if (IsDecisionHour(strategy))
            {
                RequireDecisionHourSupport(run, strategy);
            }
        }
        if (!run.Mode.Equals("backtest", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Expected mode backtest, got {run.Mode}.");
        }

        if (ExecutionReplayPolicy.IsEventPortfolio(run.Engine.ExecutionReplayPolicyId) && strategies.Count != 1)
            throw new InvalidOperationException("Run each SIP strategy/cohort in its own shared-capital portfolio.");
        if (strategies.Count == 0)
        {
            throw new InvalidOperationException("At least one strategy is required.");
        }

        if (strategies.Any(HistoricalNewsPresenceEvaluation.HasStrictNewsRequirements) &&
            (!run.News.Enabled || string.IsNullOrWhiteSpace(run.News.ProviderName) ||
             run.News.ProviderName.Equals("none", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "A selected strategy declares strict news or catalyst rules (for example allowed_catalyst_categories, " +
                "veto_fresh_news_hours, require_positive_news, or exit_on_adverse_news_reversal), which require news.enabled: true and a configured news.provider.name.");
        }

        if (run.Portfolio.MaxNewEntriesPerSession is > 0)
        {
            foreach (var strategy in strategies)
            {
                if (string.IsNullOrWhiteSpace(strategy.EntryRules.PortfolioRankMode) ||
                    strategy.EntryRules.PortfolioRankMode.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    logger?.LogWarning(
                        "Strategy {StrategyName} ({StrategyId}) uses portfolio_rank_mode=none with max_new_entries_per_session={MaxEntries}; " +
                        "same-session admission ties will break alphabetically by ticker.",
                        strategy.StrategyName,
                        strategy.StrategyId,
                        run.Portfolio.MaxNewEntriesPerSession.Value);
                }
            }
        }

        if (!run.Engine.Pipeline.Equals("tpl", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsupported pipeline: {run.Engine.Pipeline}.");
        }

        if (run.Engine.MaxRetainedReplayBars <= 0)
        {
            throw new InvalidOperationException(
                "engine.max_retained_replay_bars must be greater than zero for a backtest.");
        }

        if (run.Engine.MaxStrategyWorkItems <= 0)
        {
            throw new InvalidOperationException(
                "engine.max_strategy_work_items must be greater than zero for a backtest.");
        }

        if (run.Engine.MaxRetainedCandidates <= 0)
        {
            throw new InvalidOperationException(
                "engine.max_retained_candidates must be greater than zero for a backtest.");
        }

        if (run.Portfolio.MaxConcurrentPositions <= 0)
        {
            throw new InvalidOperationException("portfolio.max_concurrent_positions must be greater than zero.");
        }

        if (run.Portfolio.MaxExecutionOrderHistory <= 0)
        {
            throw new InvalidOperationException(
                "portfolio.max_execution_order_history must be greater than zero.");
        }

        run.Portfolio.ValidateControls();

        if (run.Mode.Equals("live", StringComparison.OrdinalIgnoreCase) &&
            run.Execution.AllowLiveOrders &&
            run.Execution.DryRun)
        {
            throw new InvalidOperationException("Live orders cannot be enabled while dry_run is true.");
        }
    }

    // Logs structured warnings for any dropped catalysts and fails closed when a catalyst-dependent run has zero usable articles.
    private void ValidateLoadedCatalystAdmissibility(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies,
        CatalystFilterDiagnostics? diagnostics)
    {
        if (diagnostics is null)
        {
            return;
        }

        var dropped = diagnostics.TotalLoaded - diagnostics.UsableCount;
        if (dropped > 0)
        {
            _logger.LogWarning(
                "Dropped {DroppedCount} of {TotalLoaded} loaded catalyst article(s) during causal snapshot filtering for run {RunName} " +
                "(Usable={UsableCount}, MissingReceivedAt={MissingReceivedAt}, MissingDecisionAvailableAt={MissingDecisionAvailableAt}, " +
                "MissingClassificationVersion={MissingClassificationVersion}, MissingAvailabilityEvidence={MissingAvailabilityEvidence}, " +
                "DecisionBeforeReceived={DecisionBeforeReceived}).",
                dropped,
                diagnostics.TotalLoaded,
                run.RunName,
                diagnostics.UsableCount,
                diagnostics.DroppedMissingReceivedAt,
                diagnostics.DroppedMissingDecisionAvailableAt,
                diagnostics.DroppedMissingClassificationVersion,
                diagnostics.DroppedMissingAvailabilityEvidence,
                diagnostics.DroppedDecisionBeforeReceived);
        }

        if (run.News.Enabled &&
            strategies.Any(HistoricalNewsPresenceEvaluation.StrategyUsesNews) &&
            diagnostics.TotalLoaded > 0 &&
            diagnostics.UsableCount == 0)
        {
            throw new InvalidDataException(
                $"Loaded {diagnostics.TotalLoaded} catalyst article(s) for run '{run.RunName}', but 0 were usable for strategy decisions " +
                $"(missing ReceivedAt: {diagnostics.DroppedMissingReceivedAt}, " +
                $"missing DecisionAvailableAt: {diagnostics.DroppedMissingDecisionAvailableAt}, " +
                $"missing ClassificationVersion: {diagnostics.DroppedMissingClassificationVersion}, " +
                $"missing AvailabilityEvidence: {diagnostics.DroppedMissingAvailabilityEvidence}, " +
                $"DecisionAvailableAt before ReceivedAt: {diagnostics.DroppedDecisionBeforeReceived}). " +
                "Continuing with zero usable catalysts would evaluate catalyst rules as if no news existed. " +
                "Supply classified catalyst records with observed receipt and decision-availability timestamps before retrying.");
        }
    }

    // Collects every timeframe required across the selected strategies via the single shared resolver.
    private static string[] ResolveRequiredTimeframes(IReadOnlyCollection<StrategyDefinition> strategies)
    {
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var strategy in strategies)
        {
            foreach (var timeframe in StrategyDecisionRequestAssembler.ResolveRequiredTimeframes(strategy))
            {
                required.Add(timeframe);
            }
        }

        return required.ToArray();
    }

    private static string ResolveExchangeTimezone(IReadOnlyCollection<StrategyDefinition> strategies)
    {
        return strategies
            .Select(strategy => strategy.Session.ExchangeTimezone)
            .FirstOrDefault(timezone => !String.IsNullOrWhiteSpace(timezone))
            ?? "America/New_York";
    }

    private static CandleStoreContext CreateCandleStoreContext(BacktestRunConfig run)
    {
        return new CandleStoreContext(
            String.IsNullOrWhiteSpace(run.Mode) ? "backtest" : run.Mode,
            run.RunName,
            run.Provider);
    }

    /// <summary>Resolves an absent rolling end once before preparation and replay without changing the logical window policy.</summary>
    private static BacktestRunConfig FreezeRollingEnd(BacktestRunConfig run) =>
        run.TimeWindow.Type.Equals("rolling", StringComparison.OrdinalIgnoreCase) && run.TimeWindow.End is null
            ? run with { TimeWindow = run.TimeWindow with { End = DateTimeOffset.UtcNow } }
            : run;

    /// <summary>Computes evaluation and warmup bounds from the execution's already resolved clock.</summary>
    internal static (DateTimeOffset DataStart, DateTimeOffset EvaluationStart, DateTimeOffset End) ResolveWindow(TimeWindowConfig timeWindow)
    {
        if (timeWindow.Type.Equals("fixed", StringComparison.OrdinalIgnoreCase))
        {
            if (timeWindow.Start is null || timeWindow.End is null)
            {
                throw new InvalidOperationException("Fixed time windows require start and end.");
            }

            var warmupDays = Math.Max(timeWindow.WarmupLookbackDays, 0);
            var dataStart = warmupDays == 0
                ? timeWindow.Start.Value
                : timeWindow.Start.Value.AddDays(-warmupDays);
            return (dataStart, timeWindow.Start.Value, timeWindow.End.Value);
        }

        if (timeWindow.Type.Equals("rolling", StringComparison.OrdinalIgnoreCase))
        {
            var end = timeWindow.End ?? DateTimeOffset.UtcNow;
            var evaluationStart = timeWindow.Start ?? end.AddDays(-timeWindow.LookbackDays);
            var dataStart = timeWindow.WarmupLookbackDays <= 0
                ? evaluationStart
                : evaluationStart.AddDays(-timeWindow.WarmupLookbackDays);

            return (dataStart, evaluationStart, end);
        }

        throw new NotSupportedException($"Unsupported time_window.type: {timeWindow.Type}");
    }

    /// <summary>
    /// Computes the earliest UTC timestamp needed when loading historical catalysts for a backtest run.
    /// Strategies only evaluate catalysts on completed bars inside the evaluation window (starting at or after
    /// <paramref name="windowStart"/>, whose first completed daily bar may be anchored up to 24 hours earlier), so
    /// clamping the candle warmup <paramref name="dataStart"/> to the configured strategy news lookback plus 24-hour
    /// daily-bar slack and <see cref="HistoricalCatalystView"/>'s 3-day attachment window avoids requiring hundreds of
    /// days of unused warmup news. Never returns earlier than <paramref name="dataStart"/> (including when
    /// <paramref name="windowStart"/> is at or before <paramref name="dataStart"/> or when a configured lookback
    /// exceeds the available warmup span).
    /// </summary>
    internal static DateTimeOffset ResolveCatalystLoadStart(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies,
        DateTimeOffset dataStart,
        DateTimeOffset windowStart)
    {
        if (windowStart <= dataStart)
        {
            return dataStart;
        }

        const double DailyBarSlackHours = 24d;
        const double MinimumAttachmentLookbackHours = 72d + DailyBarSlackHours;
        var lookbackHours = MinimumAttachmentLookbackHours;
        if (run.News.VetoTtlMinutes > 0)
        {
            lookbackHours = Math.Max(lookbackHours, (run.News.VetoTtlMinutes / 60d) + DailyBarSlackHours);
        }

        foreach (var strategy in strategies)
        {
            var rules = strategy.EntryRules;
            var delayHours = Math.Max(0, rules.CatalystReceiptDelayMinutes ?? 0) / 60d;
            if (HistoricalNewsPresenceEvaluation.UsesMaxNewsAge(rules) && rules.MaxNewsAgeHours > 0m)
            {
                lookbackHours = Math.Max(lookbackHours, (double)rules.MaxNewsAgeHours + DailyBarSlackHours + delayHours);
            }

            if (rules.UsePreviousSessionCloseNewsWindow)
            {
                // Include shared 120h lookback (96h 3-day holiday + 24h daily-bar slack) plus receipt delay so Friday AMC news is loaded on Monday/Tuesday windowStart.
                lookbackHours = Math.Max(lookbackHours, StrategySubscriptionPlan.PreviousSessionCloseLookbackHours + delayHours);
            }

            if (rules.VetoFreshNewsHours is > 0m)
            {
                lookbackHours = Math.Max(lookbackHours, (double)rules.VetoFreshNewsHours.Value + DailyBarSlackHours);
            }

            if (rules.MaxCatalystConfirmationBars is > 0)
            {
                lookbackHours = Math.Max(lookbackHours, ((double)rules.MaxCatalystConfirmationBars.Value * 96d) + DailyBarSlackHours);
            }

            if (strategy.ExitRules.ExitOnAdverseNewsReversal)
            {
                lookbackHours = Math.Max(lookbackHours, (double)strategy.ExitRules.EffectiveAdverseNewsLookbackHours + DailyBarSlackHours);
            }
        }

        var availableSpanHours = (windowStart - dataStart).TotalHours;
        if (double.IsNaN(lookbackHours) || double.IsInfinity(lookbackHours) || lookbackHours >= availableSpanHours)
        {
            return dataStart;
        }

        return windowStart.AddHours(-lookbackHours);
    }

    /// <summary>Builds per-ticker evaluation contexts, streaming historical catalysts over [<paramref name="catalystStart"/>, <paramref name="windowEnd"/>].</summary>
    private async Task<IReadOnlyDictionary<string, PreparedTickerEvaluationContext>> BuildPreparedTickerContextsAsync(
        BacktestRunConfig run,
        CandlePipelineResult marketState,
        CatalystStreamer catalystStreamer,
        BacktestCatalystHistory? newsHistory,
        DateTimeOffset catalystStart,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken,
        IProgress<BacktestProgress>? progress)
    {
        var contexts = new System.Collections.Concurrent.ConcurrentDictionary<string, PreparedTickerEvaluationContext>(StringComparer.OrdinalIgnoreCase);
        var completedTickerCount = 0;
        await Parallel.ForEachAsync(
            run.Tickers,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = newsHistory is null ? ResolveEvaluationWorkerCount(run.Engine.WorkerCount, run.Tickers.Count) : 1,
                CancellationToken = cancellationToken
            },
            async (ticker, token) =>
            {
                progress?.Report(new BacktestProgress(
                    "preparing_ticker_context",
                    $"Preparing reusable context for {ticker}.",
                    ticker,
                    Volatile.Read(ref completedTickerCount),
                    run.Tickers.Count));

                contexts[ticker] = await BuildPreparedTickerContextAsync(
                    run,
                    marketState,
                    catalystStreamer,
                    newsHistory,
                    ticker,
                    catalystStart,
                    windowStart,
                    windowEnd,
                    token);

                var completed = Interlocked.Increment(ref completedTickerCount);
                progress?.Report(new BacktestProgress(
                    "prepared_ticker_context",
                    $"Prepared reusable context for {ticker}.",
                    ticker,
                    completed,
                    run.Tickers.Count));
            });

        return contexts;
    }

    /// <summary>Builds one ticker's evaluation context, streaming catalysts from <paramref name="catalystStart"/> through <paramref name="windowEnd"/>.</summary>
    private async Task<PreparedTickerEvaluationContext> BuildPreparedTickerContextAsync(
        BacktestRunConfig run,
        CandlePipelineResult marketState,
        CatalystStreamer catalystStreamer,
        BacktestCatalystHistory? newsHistory,
        string ticker,
        DateTimeOffset catalystStart,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!marketState.TickerStates.TryGetValue(ticker, out var tickerState))
            {
                var failure = marketState.Failures.TryGetValue(ticker, out var reason)
                    ? reason
                    : $"No prepared market state was produced for ticker {ticker}.";
                return PreparedTickerEvaluationContext.Failed(ticker, failure);
            }

            var history = newsHistory is null ? null : await newsHistory.AddAsync(ticker,
                catalystStreamer.StreamTickerAsync(ticker, catalystStart, windowEnd, cancellationToken), cancellationToken);
            var overlay = history is { Count: > 0 } ? new HistoricalCatalystView(history.LatestAt) : null;
            var snapshotsByTimeframe = overlay?.Attach(tickerState.SnapshotsByTimeframe, cancellationToken) ?? tickerState.SnapshotsByTimeframe;

            return new PreparedTickerEvaluationContext(
                ticker,
                tickerState.BarsByTimeframe,
                snapshotsByTimeframe,
                tickerState.BarsByTimeframe.Values
                    .SelectMany(bars => bars)
                    .Where(bar => bar.Timestamp >= windowStart && bar.Timestamp <= windowEnd),
                tickerState.BarsByTimeframe.Values.Sum(x => x.Count),
                (IReadOnlyList<CatalystEvent>?)history ?? Array.Empty<CatalystEvent>(),
                null) { CatalystView = overlay };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!run.Engine.FailFast && exception is not AuditPersistenceException)
        {
            return PreparedTickerEvaluationContext.Failed(ticker, exception.Message);
        }
    }

    internal async Task<StrategyTickerBacktestBatch> ProcessPreparedStrategyTickerAsync(
        BacktestRunConfig run,
        IReadOnlyDictionary<string, PreparedTickerEvaluationContext> tickerContexts,
        StrategyDefinition strategy,
        string ticker,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        UniverseMembership? universeMembership,
        RegimeCalendar? regimeCalendar,
        ExecutionAuditor executionAuditor,
        string candidateJournalPath,
        RetainedCandidateBudget retainedCandidateBudget,
        CancellationToken cancellationToken,
        BacktestDecisionClock.Participant? decisionClock = null)
    {
        BacktestCandidateJournal? candidateJournal = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!tickerContexts.TryGetValue(ticker, out var context) || context.ErrorMessage is not null)
            {
                var reason = context?.ErrorMessage ?? $"No prepared market state was produced for ticker {ticker}.";
                return StrategyTickerBacktestBatch.Failed(ticker, strategy, reason);
            }

            // A different declared RVOL profile must never consume another strategy's snapshot set.
            context = context with { SnapshotsByTimeframe = SelectStrategySnapshots(strategy, ticker,
                context.SnapshotsByTimeframe, context.CatalystView, cancellationToken) };

            if (!context.BarsByTimeframe.TryGetValue(strategy.Timeframe, out var strategyBars) ||
                !context.SnapshotsByTimeframe.TryGetValue(strategy.Timeframe, out var strategySnapshots))
            {
                return StrategyTickerBacktestBatch.Failed(ticker, strategy,
                    $"missing_signal_timeframe: required {strategy.Timeframe} bars or indicator snapshots are absent.");
            }

            if (!context.BarsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionBars) ||
                !context.SnapshotsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionSnapshots))
            {
                return StrategyTickerBacktestBatch.Failed(ticker, strategy,
                    $"missing_execution_timeframe: required {strategy.Execution.Timeframe} bars or indicator snapshots are absent.");
            }

            var requiredWarmupBars = DecisionWarmupBars(run, strategy);
            if (requiredWarmupBars < 2)
                throw new InvalidOperationException("Strategy decision warm-up must require at least two completed observations.");
            var historyEligibility = DescribeObservedHistoryEligibility(ticker, strategy.StrategyId, strategy.Timeframe,
                strategyBars, requiredWarmupBars, windowStart, windowEnd);
            var availableWarmupBars = historyEligibility.AvailableAtStart;
            if (availableWarmupBars < requiredWarmupBars &&
                !run.Engine.AllowLateWarmup)
            {
                return StrategyTickerBacktestBatch.Failed(
                    ticker,
                    strategy,
                    $"insufficient_indicator_warmup: {ticker} {strategy.Timeframe} has " +
                    $"{availableWarmupBars} completed pre-evaluation bars; " +
                    $"{requiredWarmupBars} required. Increase time_window.warmup_lookback_days.");
            }

            candidateJournal = new BacktestCandidateJournal(candidateJournalPath);

            var evaluation = await CreateStrategyCandidatesAsync(
                run,
                strategy,
                strategyBars,
                strategySnapshots,
                executionBars,
                executionSnapshots,
                context.BarsByTimeframe,
                context.SnapshotsByTimeframe,
                context.Catalysts,
                windowStart,
                windowEnd,
                universeMembership,
                regimeCalendar,
                candidateJournal,
                executionAuditor,
                retainedCandidateBudget,
                cancellationToken, decisionClock);

            return new StrategyTickerBacktestBatch(
                ticker,
                strategy.StrategyId,
                strategy.StrategyName,
                true,
                null,
                evaluation.Candidates,
                evaluation.CandidateDecisionAudit,
                candidateJournal.DurableJournalPath,
                evaluation.Diagnostics) { HistoryEligibility = historyEligibility };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            !run.Engine.FailFast &&
            exception is not (AuditPersistenceException or BacktestCandidateRetentionLimitExceededException))
        {
            return StrategyTickerBacktestBatch.Failed(
                ticker,
                strategy,
                exception.Message,
                candidateJournal?.DurableJournalPath is null ? candidateJournal?.Snapshot() ?? [] : [],
                candidateJournal?.DurableJournalPath);
        }
        finally
        {
            candidateJournal?.Dispose();
        }
    }

    private static TimeSpan ParseTimeframe(string timeframe) => TimeframeParser.Parse(timeframe);

    // Count real completed/available history only; this audit does not assert that all dependent indicator evidence is usable.
    internal static BacktestHistoryEligibility DescribeObservedHistoryEligibility(string ticker, string strategyId, string timeframe,
        IReadOnlyList<OhlcvBar> bars, int requiredBars, DateTimeOffset start, DateTimeOffset cutoff)
    {
        if (requiredBars < 2) throw new ArgumentOutOfRangeException(nameof(requiredBars));
        var duration = ParseTimeframe(timeframe);
        var availability = bars.Select(bar => bar.KnownAtUtc is { } known && known > bar.Timestamp.Add(duration)
            ? known : bar.Timestamp.Add(duration)).Order().ToArray();
        var before = availability.Count(time => time <= start);
        var completed = availability.Count(time => time <= cutoff);
        DateTimeOffset? first = completed >= requiredBars
            ? availability.FirstOrDefault(time => time >= start && time >= availability[requiredBars - 1] && time <= cutoff) : null;
        if (first == default(DateTimeOffset)) first = null;
        return new(ticker, strategyId, requiredBars, before, completed, first,
            first is null ? "still_warming_at_study_end" : "history_eligible");
    }

    private static bool IsDailyOrHigher(string timeframe)
    {
        return TimeframeParser.IsDailyOrHigher(timeframe);
    }

    private static int ResolveEvaluationWorkerCount(int configuredWorkerCount, int workItemCount)
    {
        if (workItemCount <= 0)
        {
            return 1;
        }

        if (configuredWorkerCount > 0)
        {
            return Math.Min(configuredWorkerCount, workItemCount);
        }

        return Math.Min(32, workItemCount);
    }

    private static TimeSpan ResolveStrategyWorkItemTimeout(int tickerTimeoutSeconds)
    {
        var configured = tickerTimeoutSeconds <= 0 ? 120 : tickerTimeoutSeconds;
        return TimeSpan.FromSeconds(Math.Max(configured, 30));
    }

    private static int FindFirstBarIndexAtOrAfter(IReadOnlyList<OhlcvBar> bars, DateTimeOffset timestamp)
    {
        for (var i = 0; i < bars.Count; i++)
        {
            if (bars[i].Timestamp >= timestamp)
            {
                return i;
            }
        }

        return bars.Count;
    }

    private int FindNextValidExecutionBarIndex(
        IReadOnlyList<OhlcvBar> bars,
        int startIndex,
        StrategyDefinition strategy)
    {
        var index = Math.Max(startIndex, 0);
        while (index < bars.Count &&
               !_sessionClock.ValidateExecutionWindow(bars[index].Timestamp, strategy.Execution.Timeframe, strategy.Session))
        {
            index++;
        }

        return index;
    }

    // Returns true when an evidence_catalog run's capped calendar ends on closed weekend/holiday dates with no open
    // trading session in [signalAvailableTimestamp, evaluationEnd), leaving uncapped calendars (lastDate+1 present) untouched.
    private bool HasNoRemainingTradingSessionInCappedCalendar(
        StrategyDefinition strategy,
        DateTimeOffset signalAvailableTimestamp,
        DateTimeOffset evaluationEnd)
    {
        if (candidateSessionSchedules is not { } schedules ||
            !strategy.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase) ||
            strategy.Session.IsContinuousMarket ||
            evaluationEnd <= signalAvailableTimestamp)
        {
            return false;
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(strategy.Session.ExchangeTimezone);
        var firstDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(signalAvailableTimestamp, zone).DateTime);
        var lastDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(evaluationEnd.AddTicks(-1), zone).DateTime);
        if (firstDate > lastDate || schedules.ContainsKey(lastDate.AddDays(1)))
        {
            return false;
        }

        for (var date = firstDate; date <= lastDate; date = date.AddDays(1))
        {
            if (!schedules.TryGetValue(date, out var known) || known.TradeDate != date || known.IsTradingDay)
            {
                return false;
            }
        }

        return true;
    }

    // Resolve the same completed-bar count for preview, per-symbol admission and the decision kernel.
    private static int DecisionWarmupBars(BacktestRunConfig run, StrategyDefinition strategy) =>
        StrategySubscriptionPlan.DecisionWarmupBars(strategy, run.Engine.IndicatorWarmupBars);

    /// <summary>Evaluates completed evidence through the shared kernel and retains stable candidate identities for the chosen execution policy.</summary>
    private async Task<StrategyCandidateEvaluation> CreateStrategyCandidatesAsync(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        IReadOnlyList<OhlcvBar> executionBars,
        IReadOnlyList<IndicatorSnapshot> executionSnapshots,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> barsByTimeframe,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> snapshotsByTimeframe,
        IReadOnlyCollection<CatalystEvent> catalysts,
        DateTimeOffset evaluationStart,
        DateTimeOffset evaluationEnd,
        UniverseMembership? universeMembership,
        RegimeCalendar? regimeCalendar,
        BacktestCandidateJournal candidateJournal,
        ExecutionAuditor executionAuditor,
        RetainedCandidateBudget retainedCandidateBudget,
        CancellationToken cancellationToken,
        BacktestDecisionClock.Participant? decisionClock = null)
    {
        RequireScheduledRulesSupported(run, strategy, IsDecisionHour(strategy));
        if (IsDecisionHour(strategy))
            return await CreateDecisionHourCandidatesAsync(run, ResolveRuntimeStrategy(strategy), bars, snapshots, barsByTimeframe,
                snapshotsByTimeframe, catalysts, evaluationStart, evaluationEnd, universeMembership, regimeCalendar, candidateJournal,
                executionAuditor, retainedCandidateBudget, cancellationToken, decisionClock);
        var candidates = new List<BacktestCandidateTrade>();
        var diagnostics = new StrategyCandidateDiagnostics(strategy.StrategyId, strategy.StrategyName);
        var indexedExecutionClocks = (executionBars as ICandleAvailabilitySeries)?.AvailabilityClocks;
        // Prepared inputs can cover a larger comparison window; never inspect its later execution suffix.
        (executionBars, executionSnapshots) = CompletedExecutionEvidence(executionBars, executionSnapshots,
            ParseTimeframe(strategy.Execution.Timeframe), evaluationEnd);
        // The snapshot at index n-1 already contains n completed bars when its availability time arrives.
        var startIndex = Math.Max(DecisionWarmupBars(run, strategy) - 1, 1);
        var runtimeStrategy = ResolveRuntimeStrategy(strategy);
        var terminal = run.Engine.PrecommittedLiquidationSourceUtc;
        var terminalProfile = runtimeStrategy.AdmissionProfile.ExecutionTimingPolicy is "completed-bar-precommitted-terminal-open-v4" or "completed-bar-precommitted-terminal-owned-v5";
        if (terminal.HasValue != terminalProfile)
            throw new InvalidOperationException("Terminal-open policy and immutable timing profile must agree.");
        if (terminal is { } requested)
        {
            if (run.TimeWindow.Type != "fixed") throw new InvalidOperationException("Terminal-open research needs a frozen fixed window.");
            BacktestDecisionTiming.ValidateTerminalOpen(requested, evaluationStart, evaluationEnd,
                strategy.Execution.Timeframe, strategy.Session, candidateSessionSchedules);
            if (!executionBars.Any(bar => bar.Timestamp == requested))
                throw new InvalidOperationException("Prerecorded terminal source slice is missing; complete economics are unavailable.");
        }
        var candidateDecisions = new StrategyCandidateDecisionOrchestrator(
            new StrategyDecisionKernel(),
            candidateJournal);
        var simulationRun = BacktestCandidateJournal.CreateRun(
            new { Run = CandidateIdentityConfiguration(run), Strategy = runtimeStrategy.Identity, Ticker = snapshots[0].Ticker },
            $"{run.RunName}:{runtimeStrategy.Identity.StrategyId}:{snapshots[0].Ticker}",
            evaluationStart);
        // Index source receipts once; checking a window must not rescan the complete price history per setup.
        var setupReceipts = strategy.Execution.EntryWindow is not null
            ? barsByTimeframe[strategy.Timeframe].ToDictionary(bar => bar.Timestamp, bar => bar.KnownAtUtc)
            : null;
        var entryOpenIndices = strategy.Execution.EntryWindow is not null
            ? BacktestDecisionTiming.IndexEconomicOpens(executionBars, strategy.Session.ExchangeTimezone,
                candidateSessionSchedules ?? throw new InvalidDataException("Entry window calendar is unavailable."))
            : null;
        // Index the actual availability once, including propagated indicator dependencies from delayed source receipts.
        IReadOnlyList<DateTimeOffset> executionDecisionTimes = indexedExecutionClocks ?? executionBars.Select((bar, index) =>
        {
            var completed = bar.Timestamp.Add(ParseTimeframe(strategy.Execution.Timeframe));
            var receipt = bar.KnownAtUtc is { } known && known > completed ? known : completed;
            return executionSnapshots[index].AvailableAtUtc is { } available && available > receipt ? available : receipt;
        }).Distinct().Order().ToArray();

        for (var i = startIndex; i < snapshots.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = snapshots[i];
            var signalAvailableTimestamp = snapshot.Timestamp.Add(ParseTimeframe(strategy.Timeframe));
            // Source order is monotonic; provider receipt times are not.
            if (signalAvailableTimestamp > evaluationEnd) break;
            if (snapshot.AvailableAtUtc is { } available && available > signalAvailableTimestamp)
                signalAvailableTimestamp = available;
            if (signalAvailableTimestamp == evaluationEnd ||
                HasNoRemainingTradingSessionInCappedCalendar(strategy, signalAvailableTimestamp, evaluationEnd))
            {
                // At the exclusive evaluation cutoff (or when a capped evidence_catalog calendar ends on closed
                // weekend/holiday dates) no executable entry window can open before evaluationEnd; avoid querying
                // candidateSessionSchedules past the frozen cutoff while preserving diagnostics.
                if (strategy.Execution.EntryWindow is not null)
                {
                    var received = setupReceipts!.GetValueOrDefault(snapshot.Timestamp);
                    if (received > signalAvailableTimestamp)
                    {
                        diagnostics.IncrementRejection("entry_window_missed");
                        continue;
                    }
                }

                if (signalAvailableTimestamp < evaluationStart)
                {
                    continue;
                }

                if (strategy.EntryRules.DecisionSchedule is not null &&
                    NextExitSession(snapshot.Timestamp, requireCalendar: false) is not null &&
                    IsOffDecisionSchedule(strategy, snapshot))
                {
                    diagnostics.IncrementRejection("not_on_decision_schedule");
                    continue;
                }

                diagnostics.EvaluatedBarCount++;
                diagnostics.IncrementRejection(strategy.Execution.EntryWindow is not null
                    ? "entry_window_missed"
                    : "candidate_window_not_available");
                continue;
            }
            var entryWindow = NextRegularOpenEntryWindow.Resolve(strategy, snapshot.Timestamp, candidateSessionSchedules);
            if (entryWindow is not null)
            {
                // Preserve receipt delays only for this explicit policy; never move its source-bound open.
                var received = setupReceipts!.GetValueOrDefault(snapshot.Timestamp);
                if (received > signalAvailableTimestamp) signalAvailableTimestamp = received.Value;
            }
            if (signalAvailableTimestamp < evaluationStart)
            {
                continue;
            }

            if (signalAvailableTimestamp > evaluationEnd)
            {
                diagnostics.IncrementRejection("entry_window_missed");
                continue;
            }

            if (IsOffDecisionSchedule(strategy, snapshot))
            {
                diagnostics.IncrementRejection("not_on_decision_schedule");
                continue;
            }

            diagnostics.EvaluatedBarCount++;
            var discoveryExpiry = entryWindow?.EndUtc ?? BacktestDecisionTiming.ResolveExpiry(
                signalAvailableTimestamp, strategy.Timeframe, strategy.Session, candidateSessionSchedules);
            if (discoveryExpiry > evaluationEnd)
            {
                discoveryExpiry = evaluationEnd;
            }

            if (discoveryExpiry <= signalAvailableTimestamp)
            {
                diagnostics.IncrementRejection(entryWindow is not null ? "entry_window_missed" : "candidate_window_not_available");
                continue;
            }

            var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(
                strategy.StrategyId,
                strategy.Timeframe,
                snapshot.Timestamp);
            var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery(
                snapshot.Ticker,
                setupKey,
                signalAvailableTimestamp,
                discoveryExpiry);
            var decisionTimes = EnumerateDecisionClocks(executionDecisionTimes,
                    FirstDecisionClockAtOrAfter(executionDecisionTimes, signalAvailableTimestamp))
                .TakeWhile(timestamp => timestamp < discoveryExpiry && timestamp <= evaluationEnd)
                .Prepend(signalAvailableTimestamp)
                .Distinct()
                .OrderBy(timestamp => timestamp)
                .ToArray();
            var candidateState = StrategyCandidateState.DataWarming;
            string? lastReason = null;
            var candidateCreated = false;
            var earningsCoverageRecordedForSetup = false;
            var maxBarsPerTimeframe = ResolveDecisionMaxBarsPerTimeframe(strategy, UseReferenceExecutionInputs);

            foreach (var decisionTime in decisionTimes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (decisionClock is not null) await decisionClock.WaitAsync(decisionTime, cancellationToken);
                var (universeEvidence, regimeEvidence) = EligibilityEvidence(snapshot.Ticker, strategy, decisionTime,
                    universeMembership, regimeCalendar);
                var earningsContext = ResolveBacktestEarningsContext(
                    strategy,
                    snapshot.Ticker,
                    snapshot.Timestamp,
                    decisionTime,
                    recordCoverage: !earningsCoverageRecordedForSetup);
                earningsCoverageRecordedForSetup = true;
                var request = StrategyDecisionRequestAssembler.Create(
                    runtimeStrategy,
                    snapshot.Ticker,
                    barsByTimeframe,
                    snapshotsByTimeframe,
                    catalysts,
                    decisionTime,
                    discovery,
                    universeEvidence,
                    regimeEvidence,
                    candidateState,
                    0,
                    setupKey,
                    signalAvailableTimestamp,
                    discoveryExpiry,
                    DecisionWarmupBars(run, strategy),
                    simulationRun.RunId,
                    strategy.EntryRules.TechnicalFactor is { Metric: TechnicalFactorRules.RelativeRoc } factor &&
                        factorReferenceBars.TryGetValue(factor.BenchmarkSymbol, out var reference) ? reference : null,
                    strategy.EntryRules.TechnicalFactor is { Metric: TechnicalFactorRules.RelativeRoc } expectedFactor
                        ? TechnicalFactorCalculator.ExpectedCompletedSessions(candidateSessionSchedules
                            ?? throw new InvalidDataException("Relative strength requires an authoritative calendar."),
                            decisionTime, expectedFactor.LookbackBars + 1) : null,
                    await StrategyDecisionRequestAssembler.ResolveDrawdownContextAsync(_decisionContextProvider,
                        snapshot.Ticker, decisionTime, barsByTimeframe, "backtest", cancellationToken),
                    strategy.EntryRules.HistoricalNewsDiagnostic is not null && _historicalNewsProvider is not null
                        ? await _historicalNewsProvider.ResolveAsync(snapshot.Ticker, decisionTime, cancellationToken) : null,
                    sessionSchedules: candidateSessionSchedules,
                    maxBarsPerTimeframe: maxBarsPerTimeframe,
                    earningsContext: earningsContext);
                request = WithNextExchangeSession(request, strategy);
                var persistedDecision = await candidateDecisions.EvaluateAsync(
                    simulationRun,
                    request,
                    cancellationToken);
                // No suspended book retains an immutable history prefix while another book owns the next clock action.
                request = null!;
                var decision = persistedDecision.Decision
                    ?? throw new InvalidOperationException(
                        "Backtest candidate became terminal before its current decision was evaluated.");
                candidateState = persistedDecision.Candidate.State;
                lastReason = decision.NoEntryReason;
                if (!decision.IsTriggered ||
                    decision.OrderPlan is not { } canonicalOrderPlan ||
                    decision.Signal is not { } signal)
                {
                    if (decision.State is StrategyCandidateState.Rejected or
                        StrategyCandidateState.Expired or
                        StrategyCandidateState.DataError)
                    {
                        break;
                    }

                    continue;
                }

                var plannedEntryIndex = FindNextValidExecutionBarIndex(
                    executionBars,
                    entryWindow is null ? FindFirstBarIndexAtOrAfter(executionBars, canonicalOrderPlan.TriggeredAtUtc)
                        : BacktestDecisionTiming.FindWindowEntryIndex(entryWindow, canonicalOrderPlan.TriggeredAtUtc, discoveryExpiry,
                            entryOpenIndices!, executionBars.Count),
                    strategy);
                if (plannedEntryIndex >= executionBars.Count ||
                    executionBars[plannedEntryIndex].Timestamp >= discoveryExpiry)
                {
                    lastReason = entryWindow is not null ? "entry_window_missed" : "no_next_executable_bar_before_expiry";
                    break;
                }

                if (terminal is { } cutoff && executionBars[plannedEntryIndex].Timestamp >= cutoff)
                {
                    lastReason = "precommitted_terminal_entry_cutoff";
                    break;
                }

                if (entryWindow is not null && !entryWindow.Contains(FineExecutionTiming.SessionOpen(
                        executionBars[plannedEntryIndex].Timestamp, strategy.Session.ExchangeTimezone,
                        candidateSessionSchedules ?? throw new InvalidDataException("Entry window calendar is unavailable."))))
                {
                    lastReason = "entry_window_missed";
                    break;
                }

                // SEC Rule 201: if the D+1 opening print itself gaps down >= 10% from session D's close, Rule 201 is
                // immediately active at the open so a next-open market short entry is refused.
                if (strategy.Execution.EnforceSecRule201 &&
                    canonicalOrderPlan.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) &&
                    plannedEntryIndex > 0 &&
                    IsSecRule201OpeningGapTriggered(run, strategy, executionBars, barsByTimeframe, plannedEntryIndex))
                {
                    lastReason = "sec_rule_201_short_restriction";
                    break;
                }

                if (GetBacktestOpeningGapRejection(run, strategy, canonicalOrderPlan, signal.SetupPivotPrice, executionBars, barsByTimeframe, plannedEntryIndex) is { } openingGapRejection)
                {
                    lastReason = openingGapRejection;
                    break;
                }

                var candidate = run.Engine.ExecutionReplayPolicyId == ExecutionReplayPolicy.DailyRthSipPortfolioV1
                    ? CreateEventExecutionCandidate(persistedDecision.Candidate.CandidateId.ToString("D"), run, runtimeStrategy, strategy,
                        signal, canonicalOrderPlan, executionBars, executionSnapshots, plannedEntryIndex, executionAuditor, catalysts)
                    : run.Engine.ExecutionReplayPolicyId is not null
                    ? CreateFineExecutionCandidate(persistedDecision.Candidate.CandidateId.ToString("D"), run, runtimeStrategy, strategy,
                        signal, canonicalOrderPlan, executionBars, executionSnapshots,
                        barsByTimeframe[ExecutionReplayPolicy.Timeframe], plannedEntryIndex, executionAuditor, catalysts)
                    : CreateCandidate(
                    persistedDecision.Candidate.CandidateId.ToString("D"),
                    run,
                    strategy,
                    signal,
                    canonicalOrderPlan,
                    executionBars,
                    executionSnapshots,
                    executionAuditor,
                    cancellationToken,
                    plannedEntryIndex,
                    universeMembership,
                    catalysts);
                if (candidate is null)
                {
                    lastReason = "no_next_bar_or_invalid_stop";
                    break;
                }

                retainedCandidateBudget.Reserve();
                // Bind execution evidence to the persisted canonical decision identity rather than a display/definition alias.
                var decisionStrategyId = persistedDecision.Candidate.SelectedStrategy;
                if (String.IsNullOrWhiteSpace(decisionStrategyId))
                    throw new InvalidDataException("Triggered candidate is missing its persisted decision strategy identity.");
                var finalized = candidate.Value.Candidate with { DecisionStrategyId = decisionStrategyId };
                if (run.Engine.ExecutionReplayPolicyId is null && terminal is { } boundary && finalized.ExitTimestamp == boundary && !IsPriceTriggeredExitReason(finalized.ExitReason))
                    finalized = finalized with { ExitReason = "scheduled_study_exit", ExitPrice = executionBars[candidate.Value.ExitIndex].Open };
                candidates.Add(finalized);
                candidateCreated = true;
                break;
            }

            if (!candidateCreated)
            {
                diagnostics.IncrementRejection(lastReason ?? "execution_trigger_not_ready");
                RecordBacktestEarningsEntryBlocked(lastReason);
            }
        }

        diagnostics.CandidateTradeCount = candidates.Count;
        return new StrategyCandidateEvaluation(
            candidates,
            candidateJournal.DurableJournalPath is null ? candidateJournal.Snapshot() : [],
            diagnostics);
    }

    private static string GetResultPath(BacktestRunConfig run)
    {
        var owner = Environment.GetEnvironmentVariable("TRADINGFLOW_RESULT_OWNER");
        var safeOwner = String.IsNullOrWhiteSpace(owner) ? "shared" : SanitizePathSegment(owner);
        return Path.Combine(run.ResultsRoot, safeOwner, "portfolio", $"{run.RunName}.json");
    }

    /// <summary>Hashes accepted logical fields and actual resolved membership, excluding disposable spools and replacement output roots.</summary>
    private BacktestRunConfig CandidateIdentityConfiguration(BacktestRunConfig run)
    {
        var logical = logicalInputRoots is { } roots
            ? run with { RawRoot = roots.RawRoot, NormalizedRoot = roots.NormalizedRoot } : run;
        return _logicalReplayConfiguration is { } original
            ? logical with { RunName = original.RunName, RawRoot = original.RawRoot,
                NormalizedRoot = original.NormalizedRoot, ResultsRoot = original.ResultsRoot }
            : logical;
    }

    private string TransientArtifactRoot => _transientArtifactRoot
        ?? throw new InvalidOperationException("Audit spools require an owned run workspace.");

    internal string CreateExecutionJournalPath(string kind) =>
        Path.Combine(TransientArtifactRoot,
            ".execution-journal", $"{kind}-{Guid.NewGuid():N}.ndjson");

    internal string CreateCandidateAuditJournalPath()
    {
        // The records contain the strategy and ticker. Keep the private SQLite filename short for nested Windows attempts.
        var directory = Path.Combine(TransientArtifactRoot, ".candidate-journal");
        return Path.Combine(directory, $"s-{Guid.NewGuid():N}.ndjson");
    }

    /// <summary>
    /// Orders completed trades chronologically by exit timestamp with deterministic tie-breakers so published
    /// <c>unified_completed_trades</c> journals satisfy manifest integrity and closed-trade drawdown verification.
    /// </summary>
    internal static IReadOnlyList<BacktestTrade> OrderCompletedTradesForPublication(IReadOnlyList<BacktestTrade> trades) =>
        trades
            .OrderBy(trade => trade.ExitTimestamp.ToUniversalTime())
            .ThenBy(trade => trade.EntryTimestamp.ToUniversalTime())
            .ThenBy(trade => trade.Ticker, StringComparer.OrdinalIgnoreCase)
            .ThenBy(trade => trade.StrategyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(trade => trade.CandidateId, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Publishes immutable results and journals, including SIP source evidence, into one hashed artifact set.</summary>
    private async Task<BacktestArtifactWriteResult> WriteResultAsync(
        string resultPath,
        BacktestResult result,
        ArtifactRetentionConfig artifacts,
        ExecutionEventJournal candidateHypothesisJournal,
        ExecutionEventJournal portfolioExecutionJournal,
        IReadOnlyList<BacktestTrade> unifiedCompletedTrades,
        IReadOnlyList<string> candidateAuditJournals,
        int expectedWorkItemCount,
        IReadOnlyList<StrategyTickerBacktestBatch> batches,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
        var exclusivePath = reservedExecutionResultPath == resultPath ? resultPath : ReserveResultPath(resultPath);
        var artifactRoot = Path.GetDirectoryName(exclusivePath)!;
        var artifactSetId = Guid.NewGuid().ToString("D");
        var persistedResult = BacktestArtifactProjector.Project(
            result with { ResultPath = exclusivePath },
            artifacts);
        var candidateAuditPath = Path.ChangeExtension(exclusivePath, ".candidate-decisions.json");
        var candidateEvidencePath = Path.ChangeExtension(exclusivePath, ".candidate-evidence.sqlite");
        var candidateEvidenceStage = Path.Combine(TransientArtifactRoot, $"candidate-evidence-{artifactSetId}.sqlite");
        long candidateAuditCount = 0;
        long candidateEvidenceCount;
        using (var evidence = new TradingFlow.Data.Backtesting.CandidateEvidenceIndex(candidateEvidenceStage, artifactSetId, create: true))
        {
            await _artifactWriter.WriteStreamExclusiveAsync(
                candidateAuditPath,
                async (stream, token) =>
                {
                    candidateAuditCount = await CandidateAuditExporter.WriteAsync(
                        stream, candidateAuditJournals, evidence, token);
                },
                cancellationToken);
            candidateEvidenceCount = evidence.Count();
            evidence.Complete();
        }
        await _artifactWriter.WriteStreamExclusiveAsync(candidateEvidencePath, async (stream, token) =>
        {
            await using var input = File.OpenRead(candidateEvidenceStage);
            await input.CopyToAsync(stream, token);
        }, cancellationToken);
        var candidateHypothesisAuditPath = Path.ChangeExtension(exclusivePath, ".candidate-hypotheses.json");
        await _artifactWriter.WriteStreamExclusiveAsync(
            candidateHypothesisAuditPath,
            (stream, token) => JsonSerializer.SerializeAsync(stream,
                candidateHypothesisJournal.ReadAsync(token),
                cancellationToken: token),
            cancellationToken);
        var portfolioExecutionAuditPath = Path.ChangeExtension(exclusivePath, ".portfolio-execution.json");
        await _artifactWriter.WriteStreamExclusiveAsync(
            portfolioExecutionAuditPath,
            (stream, token) => JsonSerializer.SerializeAsync(stream,
                portfolioExecutionJournal.ReadAsync(token),
                cancellationToken: token),
            cancellationToken);
        var orderedUnifiedCompletedTrades = OrderCompletedTradesForPublication(unifiedCompletedTrades);
        var unifiedCompletedTradesPath = Path.ChangeExtension(exclusivePath, ".unified-completed-trades.json");
        await _artifactWriter.WriteStreamExclusiveAsync(
            unifiedCompletedTradesPath,
            (stream, token) => JsonSerializer.SerializeAsync(
                stream,
                orderedUnifiedCompletedTrades,
                cancellationToken: token),
            cancellationToken);
        var manifestPath = Path.ChangeExtension(exclusivePath, ".manifest.json");
        var evidenceReferences = new List<BacktestArtifactReference>
        {
            await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, "candidate_decisions", candidateAuditPath, candidateAuditCount, cancellationToken),
            await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, "candidate_evidence", candidateEvidencePath, candidateEvidenceCount, cancellationToken),
            await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, "candidate_hypotheses", candidateHypothesisAuditPath, candidateHypothesisJournal.Count, cancellationToken),
            await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, "unified_portfolio_execution", portfolioExecutionAuditPath, portfolioExecutionJournal.Count, cancellationToken),
            await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, "unified_completed_trades", unifiedCompletedTradesPath, orderedUnifiedCompletedTrades.Count, cancellationToken)
        };
        // Preserve the independent valuation grid alongside native fills and source-session marks.
        if (result.PortfolioState is not null)
        {
            var calendarPath = Path.ChangeExtension(exclusivePath, ".native-daily-calendar.json");
            await _artifactWriter.WriteStreamExclusiveAsync(calendarPath,
                (stream, token) => JsonSerializer.SerializeAsync(stream,
                    candidateSessionSchedules ?? throw new InvalidDataException("Native accounting calendar is missing."),
                    cancellationToken: token), cancellationToken);
            evidenceReferences.Add(await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot,
                "native_daily_calendar", calendarPath, 1, cancellationToken));
        }
        // Preserve SIP inputs and source/outcome proof in the same hashed artifact set as ordinary execution journals.
        var eventArtifacts = new[] {
            ("event_source_manifest", ".event-source-manifest.json"),
            ("event_exchange_calendar_receipt", ".event-calendar.receipt.json"),
            ("event_exchange_calendar", ".event-calendar.json"),
            ("event_portfolio_request", ".event-portfolio-request.json"),
            ("event_portfolio_source_audit", ".event-portfolio-source-audit.json"),
            ("event_portfolio_outcome", ".event-portfolio-outcome.json") };
        if (eventArtifacts.Any(item => File.Exists(Path.ChangeExtension(resultPath, item.Item2))))
        {
            foreach (var (kind, extension) in eventArtifacts)
            {
                var path = Path.ChangeExtension(resultPath, extension);
                if (!File.Exists(path)) throw new InvalidDataException("SIP source evidence is incomplete; result publication is withheld.");
                long count = 1;
                if (kind == "event_exchange_calendar")
                {
                    using var calendar = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken));
                    count = calendar.RootElement.GetArrayLength();
                }
                evidenceReferences.Add(await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, kind, path, count, cancellationToken));
            }
        }
        var rawJournalDirectory = Path.Combine(
            artifactRoot,
            $"{Path.GetFileNameWithoutExtension(exclusivePath)}.artifacts",
            "candidate-raw");
        Directory.CreateDirectory(rawJournalDirectory);
        for (var index = 0; index < candidateAuditJournals.Count; index++)
        {
            var journalPath = candidateAuditJournals[index];
            var archivedJournalPath = Path.Combine(
                rawJournalDirectory,
                $"{index:0000}-{Path.GetFileName(journalPath)}");
            await _artifactWriter.WriteStreamExclusiveAsync(
                archivedJournalPath,
                async (stream, token) =>
                {
                    await using var input = new FileStream(
                        journalPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await input.CopyToAsync(stream, token);
                },
                cancellationToken);
            evidenceReferences.Add(await BacktestArtifactIntegrity.CreateReferenceAsync(
                artifactRoot,
                "candidate_raw_journal",
                archivedJournalPath,
                await CountLinesAsync(archivedJournalPath, cancellationToken),
                cancellationToken));
        }
        persistedResult = persistedResult with
        {
            CandidateDecisionAuditPath = candidateAuditPath,
            CandidateDecisionAudit = Array.Empty<BacktestCandidateDecisionAudit>(),
            ExecutionAuditPath = portfolioExecutionAuditPath,
            ExecutionAudit = Array.Empty<BacktestExecutionAuditEvent>(),
            CandidateHypothesisAuditPath = candidateHypothesisAuditPath,
            PortfolioExecutionAuditPath = portfolioExecutionAuditPath,
            ArtifactManifestPath = manifestPath,
            ArtifactReferences = evidenceReferences
        };
        await _artifactWriter.WriteStreamExclusiveAsync(
            exclusivePath,
            (stream, token) => JsonSerializer.SerializeAsync(stream, persistedResult,
                cancellationToken: token),
            cancellationToken);
        var manifestArtifacts = evidenceReferences.Append(
            await BacktestArtifactIntegrity.CreateReferenceAsync(artifactRoot, "backtest_result", exclusivePath, 1, cancellationToken)).ToArray();
        var failedWorkItems = batches
            .Where(batch => !batch.Succeeded)
            .Select(batch => $"{batch.StrategyId}:{batch.Ticker}:{batch.ErrorMessage}")
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var coverage = new BacktestArtifactCoverage(
            expectedWorkItemCount,
            batches.Count(batch => batch.Succeeded),
            failedWorkItems.Length,
            failedWorkItems,
            result.UnifiedPortfolio?.ExecutionFailures?.Count ?? 0,
            result.UnifiedPortfolio?.ExecutionFailures?
                .OrderBy(failure => failure.CandidateId, StringComparer.Ordinal)
                .ToArray());
        await _artifactWriter.WriteStreamExclusiveAsync(
            manifestPath,
            (stream, token) => JsonSerializer.SerializeAsync(stream,
                new BacktestArtifactManifest(
                    1,
                    artifactSetId,
                    result.RunName,
                    DateTimeOffset.UtcNow,
                    true,
                    coverage,
                    manifestArtifacts,
                    TradingFlow.Data.Backtesting.CandidateEvidenceCodec.EncodingId) { AccountLossReplay = result.AccountLossReplay },
                cancellationToken: token),
            cancellationToken);
        return new BacktestArtifactWriteResult(
            exclusivePath,
            candidateAuditPath,
            candidateHypothesisAuditPath,
            portfolioExecutionAuditPath,
            manifestPath,
            evidenceReferences);
    }

    private sealed record BacktestArtifactWriteResult(
        string ResultPath,
        string CandidateDecisionAuditPath,
        string CandidateHypothesisAuditPath,
        string PortfolioExecutionAuditPath,
        string ArtifactManifestPath,
        IReadOnlyList<BacktestArtifactReference> ArtifactReferences);

    private static async Task<long> CountLinesAsync(string path, CancellationToken cancellationToken)
    {
        long count = 0;
        using var reader = new StreamReader(path);
        while (await reader.ReadLineAsync(cancellationToken) is not null) count++;
        return count;
    }

    /// <summary>Chooses one unused prefix before SIP execution and otherwise preserves the ordinary immutable result suffixing.</summary>
    private static string ReserveResultPath(string resultPath)
    {
        if (IsResultPathAvailable(resultPath))
        {
            return resultPath;
        }

        var directory = Path.GetDirectoryName(resultPath)!;
        var fileName = Path.GetFileNameWithoutExtension(resultPath);
        var extension = Path.GetExtension(resultPath);
        for (var index = 1; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{fileName}-{index:0000}{extension}");
            if (IsResultPathAvailable(candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"Could not reserve a unique result path for {resultPath}.");
    }

    /// <summary>A prior result or any partial SIP publication owns its prefix and must never be overwritten.</summary>
    private static bool IsResultPathAvailable(string path) =>
        !File.Exists(path) &&
        !File.Exists(Path.ChangeExtension(path, ".candidate-decisions.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".candidate-evidence.sqlite")) &&
        !File.Exists(Path.ChangeExtension(path, ".candidate-hypotheses.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".portfolio-execution.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".unified-completed-trades.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".manifest.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".event-source-manifest.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".event-portfolio-request.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".event-portfolio-source-audit.json")) &&
        !File.Exists(Path.ChangeExtension(path, ".event-portfolio-outcome.json"));

    private static string SanitizePathSegment(string value)
    {
        var cleaned = new string(value
            .Trim()
            .Select(ch => Char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-')
            .ToArray());
        return String.IsNullOrWhiteSpace(cleaned) ? "shared" : cleaned;
    }

    // Keep supplementary benchmark/valuation candles on the same bounded canonical storage as native preparation.
    private async Task<IReadOnlyList<OhlcvBar>> LoadTickerBarsAsync(
        IMarketDataProvider provider,
        string ticker,
        IReadOnlyCollection<string> intervals,
        DateTimeOffset start,
        DateTimeOffset end,
        int retainedBars,
        int configuredReplayBarLimit,
        CancellationToken cancellationToken)
    {
        var store = CreateRollingExecutionInputs();
        var bars = store is null ? new List<OhlcvBar>() : null;
        var count = 0;
        try
        {
            await foreach (var bar in provider.GetBarsAsync([ticker], intervals, start, end, cancellationToken))
            {
                EnsureReplayRetentionLimit(
                    retainedBars,
                    count + 1,
                    configuredReplayBarLimit);
                if (store is null) { bars!.Add(bar); count++; }
                else
                {
                    var admitted = store.Add(bar, cancellationToken);
                    if (admitted == RollingCandleAddResult.Added) count++;
                    else if (admitted == RollingCandleAddResult.Conflict)
                        throw new InvalidDataException($"Conflicting supplementary candle for {ticker} at {bar.Timestamp:O}.");
                }
            }
        }
        catch (BacktestReplayRetentionLimitExceededException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var details = String.IsNullOrWhiteSpace(exception.Message)
                ? exception.GetType().Name
                : exception.Message;
            throw new InvalidOperationException(
                $"Failed loading market data for ticker {ticker} with intervals [{String.Join(", ", intervals)}]. Provider error: {details}",
                exception);
        }

        if (count == 0)
        {
            throw new InvalidOperationException(
                $"No market data bars were returned for ticker {ticker} with intervals [{String.Join(", ", intervals)}] between {start:O} and {end:O}.");
        }

        return store is null ? bars! : store.OpenSeries(ticker, intervals.Single(), cancellationToken);
    }

    private async Task<IReadOnlyList<OhlcvBar>> LoadBenchmarkBarsAsync(
        BacktestRunConfig run,
        IMarketDataProvider provider,
        DateTimeOffset start,
        DateTimeOffset end,
        int retainedBars,
        int configuredReplayBarLimit,
        CancellationToken cancellationToken)
    {
        if (!run.Validation.Benchmark.Enabled || String.IsNullOrWhiteSpace(run.Validation.Benchmark.Ticker))
        {
            return Array.Empty<OhlcvBar>();
        }

        // Prefer a daily benchmark bar; otherwise use whatever timeframe the benchmark actually
        // has available. LoadTickerBarsAsync throws when a timeframe has no data, so each interval
        // is tried independently — loading only Intervals[0] previously produced a null benchmark
        // return whenever the benchmark lacked that exact timeframe.
        var intervals = run.Intervals
            .OrderBy(interval => TimeframeParser.IsDailyOrHigher(interval) ? 0 : 1)
            .ToArray();
        foreach (var interval in intervals)
        {
            try
            {
                var bars = await LoadTickerBarsAsync(
                    provider,
                    run.Validation.Benchmark.Ticker,
                    [interval],
                    start,
                    end,
                    retainedBars,
                    configuredReplayBarLimit,
                    cancellationToken);
                if (bars.Count > 0)
                {
                    return bars;
                }
            }
            catch (InvalidOperationException exception)
                when (exception is not BacktestReplayRetentionLimitExceededException)
            {
                // This timeframe has no data for the benchmark; try the next.
            }
        }

        return Array.Empty<OhlcvBar>();
    }

    internal static IReadOnlyList<OhlcvBar>? ResolvePreparedBenchmarkBars(
        BacktestRunConfig run,
        CandlePipelineResult marketState)
    {
        if (!run.Validation.Benchmark.Enabled || String.IsNullOrWhiteSpace(run.Validation.Benchmark.Ticker) ||
            !marketState.TickerStates.TryGetValue(run.Validation.Benchmark.Ticker, out var tickerState))
        {
            return null;
        }

        foreach (var interval in run.Intervals.OrderBy(
                     interval => TimeframeParser.IsDailyOrHigher(interval) ? 0 : 1))
        {
            if (tickerState.BarsByTimeframe.TryGetValue(interval, out var bars) && bars.Count > 0)
            {
                return bars;
            }
        }

        return null;
    }

    internal static void EnsureReplayRetentionLimit(
        int retainedBars,
        int additionalBars,
        int maximumBars)
    {
        if (retainedBars < 0 || additionalBars < 0 || maximumBars <= 0 ||
            (long)retainedBars + additionalBars > maximumBars)
        {
            throw new BacktestReplayRetentionLimitExceededException(maximumBars);
        }
    }

    internal static void EnsureStrategyWorkItemLimit(
        int tickerCount,
        int strategyCount,
        int maximumWorkItems)
    {
        if (tickerCount < 0 || strategyCount < 0 || maximumWorkItems <= 0 ||
            (long)tickerCount * strategyCount > maximumWorkItems)
        {
            throw new BacktestWorkItemLimitExceededException(maximumWorkItems);
        }
    }
}

internal sealed record DailyReturnMetrics(
    decimal AverageDailyReturnPct,
    int TradingDayCount);

internal sealed record PublishedBacktestEconomicSummary(
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal AverageDailyReturnPct,
    decimal MaxDrawdownPct,
    WinnerStrategySummary? Winner,
    int WinningTradeCount,
    int LosingTradeCount,
    IReadOnlyList<BacktestTrade> CompletedTrades);

internal sealed class BacktestReplayRetentionLimitExceededException(int maximumBars)
    : InvalidOperationException(
        $"Backtest replay exceeds engine.max_retained_replay_bars ({maximumBars:N0}) across market and benchmark data.");

internal sealed class BacktestWorkItemLimitExceededException(int maximumWorkItems)
    : InvalidOperationException(
        $"Backtest strategy/ticker matrix exceeds engine.max_strategy_work_items ({maximumWorkItems:N0}).");

internal sealed class BacktestCandidateRetentionLimitExceededException(int maximumCandidates)
    : InvalidOperationException(
        $"Backtest candidate retention exceeds engine.max_retained_candidates ({maximumCandidates:N0}).");

internal sealed class RetainedCandidateBudget(int maximumCandidates)
{
    private int retainedCandidateCount;

    public void Reserve()
    {
        if (maximumCandidates <= 0 || Interlocked.Increment(ref retainedCandidateCount) > maximumCandidates)
        {
            throw new BacktestCandidateRetentionLimitExceededException(maximumCandidates);
        }
    }
}

internal sealed record PreparedTickerEvaluationContext(
    string Ticker,
    IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> BarsByTimeframe,
    IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> SnapshotsByTimeframe,
    IEnumerable<OhlcvBar> ProcessedBars,
    int TotalPreparedBarCount,
    IReadOnlyList<CatalystEvent> Catalysts,
    string? ErrorMessage)
{
    internal HistoricalCatalystView? CatalystView { get; init; }

    public static PreparedTickerEvaluationContext Failed(string ticker, string errorMessage)
    {
        return new PreparedTickerEvaluationContext(
            ticker,
            new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<OhlcvBar>(),
            0,
            Array.Empty<CatalystEvent>(),
            errorMessage);
    }
}

internal sealed record StrategyTickerWorkItem(
    string Ticker,
    StrategyDefinition Strategy);

internal sealed record StrategyTickerBacktestBatch(
    string Ticker,
    string StrategyId,
    string StrategyName,
    bool Succeeded,
    string? ErrorMessage,
    IReadOnlyList<BacktestCandidateTrade> CandidateTrades,
    IReadOnlyList<BacktestCandidateDecisionAudit> CandidateDecisionAudit,
    string? CandidateAuditJournalPath,
    StrategyCandidateDiagnostics Diagnostics)
{
    public BacktestHistoryEligibility? HistoryEligibility { get; init; }
    public DateTimeOffset? IntradayUnavailableFromUtc { get; init; }
    public QuietIntervalResolution? IntradayQuietIntervals { get; init; }
    public static StrategyTickerBacktestBatch Failed(
        string ticker,
        StrategyDefinition strategy,
        string errorMessage,
        IReadOnlyList<BacktestCandidateDecisionAudit>? candidateDecisionAudit = null,
        string? candidateAuditJournalPath = null)
    {
        var diagnostics = StrategyCandidateDiagnostics.MissingTimeframe(strategy, $"strategy_ticker_failed ({errorMessage})");
        return new StrategyTickerBacktestBatch(
            ticker,
            strategy.StrategyId,
            strategy.StrategyName,
            false,
            errorMessage,
            Array.Empty<BacktestCandidateTrade>(),
            candidateDecisionAudit ?? Array.Empty<BacktestCandidateDecisionAudit>(),
            candidateAuditJournalPath,
            diagnostics);
    }
}

internal sealed record StrategyCandidateEvaluation(
    IReadOnlyList<BacktestCandidateTrade> Candidates,
    IReadOnlyList<BacktestCandidateDecisionAudit> CandidateDecisionAudit,
    StrategyCandidateDiagnostics Diagnostics);

internal sealed class StrategyCandidateDiagnostics(
    string strategyId,
    string strategyName)
{
    public string StrategyId { get; } = strategyId;

    public string StrategyName { get; } = strategyName;

    public int EvaluatedBarCount { get; set; }

    public int CandidateTradeCount { get; set; }

    public Dictionary<string, int> RejectionCounts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, List<string>> RejectionExamples { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static StrategyCandidateDiagnostics MissingTimeframe(StrategyDefinition strategy, string reason)
    {
        var diagnostics = new StrategyCandidateDiagnostics(strategy.StrategyId, strategy.StrategyName);
        diagnostics.IncrementRejection(reason);
        return diagnostics;
    }

    public void IncrementRejection(string reason)
    {
        var normalizedReason = NormalizeReason(reason);
        RejectionCounts[normalizedReason] = RejectionCounts.TryGetValue(normalizedReason, out var count) ? count + 1 : 1;
        if (!reason.Equals(normalizedReason, StringComparison.OrdinalIgnoreCase))
        {
            if (!RejectionExamples.TryGetValue(normalizedReason, out var examples))
            {
                examples = new List<string>();
                RejectionExamples[normalizedReason] = examples;
            }

            if (examples.Count < 5 && !examples.Contains(reason, StringComparer.OrdinalIgnoreCase))
            {
                examples.Add(reason);
            }
        }
    }

    public void MergeRejections(PortfolioAdmissionAudit admissionAudit)
    {
        foreach (var rejection in admissionAudit.RejectionCounts)
        {
            RejectionCounts[rejection.Key] = RejectionCounts.TryGetValue(rejection.Key, out var existing)
                ? existing + rejection.Value
                : rejection.Value;
        }

        foreach (var rejection in admissionAudit.RejectionExamples)
        {
            if (!RejectionExamples.TryGetValue(rejection.Key, out var examples))
            {
                examples = [];
                RejectionExamples[rejection.Key] = examples;
            }

            foreach (var example in rejection.Value)
            {
                if (examples.Count >= 5)
                {
                    break;
                }

                if (!examples.Contains(example, StringComparer.OrdinalIgnoreCase))
                {
                    examples.Add(example);
                }
            }
        }
    }

    private static string NormalizeReason(string reason)
    {
        var trimmed = reason.Trim();
        var detailStart = trimmed.IndexOf(" (", StringComparison.Ordinal);
        return detailStart > 0
            ? trimmed[..detailStart]
            : trimmed;
    }
}
