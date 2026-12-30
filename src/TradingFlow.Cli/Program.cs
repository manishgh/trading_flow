using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Optimization;
using TradingFlow.Backtesting.StrategyEvaluation;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Collection;
using TradingFlow.Data.Evidence.Labeling;
using TradingFlow.Data.Evidence.Normalization;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Data.Evidence.Research;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Research;
using TradingFlow.Engine.Storage;
using TradingFlow.Research;
using TradingFlow.Research.Momentum;
using TradingFlow.Research.Orchestration;
using TradingFlow.Research.Workflows;

var serializerOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNameCaseInsensitive = true
};
serializerOptions.Converters.Add(new JsonStringEnumConverter());

// Packages retained news through existing evidence components; it does not start an economic or trading job.
if (args.Length > 0 && args[0].Equals("evidence-package-historical-news", StringComparison.Ordinal))
{
    await TradingFlow.Cli.HistoricalDiagnosticNewsPackagingCommand.ExecuteAsync(args[1..]);
    return;
}

// Prepared replacements preview their exact source identity before an independently reviewed direct execution.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.ResearchBacktestCommand.PreparedReplayName, StringComparison.Ordinal))
{
    var originalJob = Guid.Parse(ParseStringOption(args, "--original-job")
        ?? throw new ArgumentException("Prepared replay requires --original-job <job-id>."));
    var operatorDatabase = ParseStringOption(args, "--operator-db")
        ?? throw new ArgumentException("Prepared replay requires --operator-db <existing-database>.");
    var previewOnly = args.Contains("--preview", StringComparer.Ordinal);
    var expectedHash = ParseStringOption(args, "--request-sha256");
    if (!previewOnly && expectedHash is null)
        throw new ArgumentException("Preview the exact replay first, then submit with --request-sha256 <reviewed-preview-hash>.");
    using var replayCancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; replayCancellation.Cancel(); };
    var replayReader = new SimpleYamlReader();
    var replayArtifacts = CreateStrategyArtifactCatalog(replayReader);
    var replayRegistry = TradingFlow.Cli.ResearchCliRegistry.Open();
    using var preview = await TradingFlow.Cli.ResearchBacktestCommand.PreviewPreparedReplayAsync(originalJob,
        operatorDatabase, replayReader, replayArtifacts, replayRegistry, replayCancellation.Token);
    if (previewOnly)
        Console.WriteLine(JsonSerializer.Serialize(new { preview.Start, preview.Source }, serializerOptions));
    else
    {
        var replay = await TradingFlow.Cli.ResearchBacktestCommand.RunPreparedReplayAsync(preview, expectedHash!,
            operatorDatabase, replayReader, replayArtifacts, replayRegistry,
            new TradingFlow.Cli.ReplayConsoleProgress(Console.Error), replayCancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { replay.RunName, replay.ResultPath, replay.PreparedMarketData }, serializerOptions));
    }
    return;
}

// Collects and seals Alpaca SIP trade-print archives for unresolved 5m gaps from a run's quiet-intervals.json.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.CollectSipQuietIntervalsCommand.Name, StringComparison.Ordinal))
{
    using var quietCancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, signal) => { signal.Cancel = true; quietCancellation.Cancel(); };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        Environment.ExitCode = await TradingFlow.Cli.CollectSipQuietIntervalsCommand.RunAsync(args[1..], Console.Out, quietCancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
    return;
}

// Cleanup is a saved quant-review operation, independent of strategy promotion or broker execution.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.BacktestInputCleanupCommand.Name, StringComparison.Ordinal))
{
    await TradingFlow.Cli.BacktestInputCleanupCommand.RunAsync(args[1..], Console.Out);
    return;
}

// Operator-approved paper-experiment registration and durable authorization in strategy-authorizations.db.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.PaperExperimentAuthorizeCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.PaperExperimentAuthorizeCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Identity evidence: the full active and inactive equity list and corporate actions, published through the shared identity coordinator.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.IdentityEvidenceCollectionCommand.Name, StringComparison.Ordinal))
{
    using var identityCancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; identityCancellation.Cancel(); };
    Environment.ExitCode = await TradingFlow.Cli.IdentityEvidenceCollectionCommand.RunAsync(args[1..], Console.Out, identityCancellation.Token);
    return;
}

// Daily as-traded bar collection request, built from a published security master.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.DailyBarsCollectionPlanCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.DailyBarsCollectionPlanCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Frozen Alpaca news collection request for a saved backtest plan's stocks; evidence-collect-normalize runs it.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.NewsCollectionPlanCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.NewsCollectionPlanCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Stocks-in-play study: frozen opening five-minute bar request for daily-eligible stocks and their baseline sessions.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.IntradayBarsCollectionPlanCommand.OpeningBarsName, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.IntradayBarsCollectionPlanCommand.RunOpeningBarsAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Stocks-in-play study: frozen one-minute bar request for each session's selected stocks only.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.IntradayBarsCollectionPlanCommand.MinuteBarsName, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.IntradayBarsCollectionPlanCommand.RunMinuteBarsAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Signal study (stage 1 of the research funnel): every declared variant's signals on a research screen's eligible stock-days.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.SignalStudyCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.SignalStudyCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// How useful the price alerts about held stocks were on past candles.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.PriceTurnStudyCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.PriceTurnStudyCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Point-in-time daily screen over a published as-traded bar dataset.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.DailyScreenCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.DailyScreenCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Offline development-only MarketBarsAsTraded slice derived from an existing catalog dataset before a UTC cutoff.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.DevelopmentSliceCommand.Name, StringComparison.Ordinal))
{
    using var sliceCancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, signal) => { signal.Cancel = true; sliceCancellation.Cancel(); };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        Environment.ExitCode = await TradingFlow.Cli.DevelopmentSliceCommand.RunAsync(args[1..], Console.Out, sliceCancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
    return;
}

// Daily options readings for explicit stocks (the site's daily schedule uses the same collector).
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.OptionsDailyCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = await TradingFlow.Cli.OptionsDailyCommand.RunAsync(args[1..], Console.Out, CancellationToken.None);
    return;
}

// Diagnostic inputs are explicit and read-only; never discover or create an operator database by machine path.
if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.DataInspectionCommand.Name, StringComparison.Ordinal))
{
    TradingFlow.Cli.DataInspectionCommand.Run(args[1..], Console.Out);
    return;
}

if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.NewsCategoryPilotCommand.Name, StringComparison.Ordinal))
{
    TradingFlow.Cli.NewsCategoryPilotCommand.Run(args[1..]);
    return;
}

if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.ExecutionSourceAuditCommand.Name, StringComparison.Ordinal))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, signal) => { signal.Cancel = true; cancellation.Cancel(); };
    Console.CancelKeyPress += cancelHandler;
    try { await TradingFlow.Cli.ExecutionSourceAuditCommand.RunAsync(args[1..], cancellation.Token); }
    finally { Console.CancelKeyPress -= cancelHandler; }
    return;
}

if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.NewsAssessmentCommand.Name, StringComparison.Ordinal))
{
    Environment.ExitCode = TradingFlow.Cli.NewsAssessmentCommand.Run(args[1..], Console.Out);
    return;
}

if (args.Length > 0 && args[0].Equals(TradingFlow.Cli.SharedNewsImportCommand.Name, StringComparison.Ordinal))
{
    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, signal) =>
    {
        signal.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        Environment.ExitCode = TradingFlow.Cli.SharedNewsImportCommand.Run(args[1..], Console.Out, Console.Error, cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
    return;
}

if (await TradingFlow.Cli.OpsAndBackupCommands.TryExecuteAsync(args, serializerOptions) ||
    await TradingFlow.Cli.EvidenceCatalogCommands.TryExecuteAsync(args, serializerOptions))
{
    return;
}

if (args.Length > 0 &&
    args[0].Equals("research-momentum", StringComparison.OrdinalIgnoreCase))
{
    var requestPath = Path.GetFullPath(RequireStringOption(args, "--request"));
    var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
    var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
    if (!File.Exists(requestPath))
    {
        throw new FileNotFoundException(
            "The frozen momentum research request was not found.",
            requestPath);
    }

    var request = JsonSerializer.Deserialize<CatalogMomentumWorkflowRequest>(
                      await File.ReadAllTextAsync(requestPath),
                      new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                  ?? throw new InvalidDataException(
                      "The frozen momentum research request is empty.");
    if (request.Phase != CatalogResearchPhase.DevelopmentValidation)
        throw new InvalidOperationException("This CLI command evaluates registered development and validation windows. Protected holdout evaluation needs its separately authorized workflow.");
    var artifactStore = new FileSystemImmutableArtifactStore(
        new ImmutableArtifactStoreOptions(artifactRoot));
    var catalog = new SqliteEvidenceCatalog(
        new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
        artifactStore);
    var partitionReader = new ParquetEvidencePartitionDataReader(
        new EvidenceParquetCodec(),
        artifactStore);
    var workflow = new CatalogResearchWorkflow(
        catalog,
        partitionReader,
        new EvidenceResearchRunArtifactPackager(artifactStore),
        TradingFlow.Cli.ResearchCliRegistry.Open());
    var result = await workflow.RunMomentumAsync(request);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.Manifest.ResearchRunId,
        result.Manifest.StudyId,
        result.Manifest.EvidenceReady,
        result.Manifest.ReadinessFailures,
        result.AlreadyRegistered,
        result.Study.Report.DataEvidenceReady,
        result.Study.Report.PromotionEligible,
        result.Study.Report.PromotionBlockers,
        result.Study.Report.LoadedTickerCount,
        result.Study.Report.DecisionDateCount,
        result.Study.Report.HoldoutDecisionDateCount
    }, serializerOptions));
    return;
}

if (args.Length > 0 &&
    args[0].Equals(
        "research-momentum-static-diagnostic",
        StringComparison.OrdinalIgnoreCase))
{
    var requestPath = Path.GetFullPath(RequireStringOption(args, "--request"));
    var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
    var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
    if (!File.Exists(requestPath))
    {
        throw new FileNotFoundException(
            "The frozen static-universe momentum diagnostic request was not found.",
            requestPath);
    }

    var request = JsonSerializer.Deserialize<CatalogStaticUniverseMomentumRequest>(
                      await File.ReadAllTextAsync(requestPath),
                      new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                  ?? throw new InvalidDataException(
                      "The frozen static-universe momentum diagnostic request is empty.");
    var artifactStore = new FileSystemImmutableArtifactStore(
        new ImmutableArtifactStoreOptions(artifactRoot));
    var catalog = new SqliteEvidenceCatalog(
        new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
        artifactStore);
    var partitionReader = new ParquetEvidencePartitionDataReader(
        new EvidenceParquetCodec(),
        artifactStore);
    var workflow = new CatalogResearchWorkflow(
        catalog,
        partitionReader,
        new EvidenceResearchRunArtifactPackager(artifactStore),
        TradingFlow.Cli.ResearchCliRegistry.Open());
    var result = await workflow.RunStaticUniverseMomentumDiagnosticAsync(request);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.Manifest.ResearchRunId,
        result.Manifest.StudyId,
        result.Manifest.EvidenceReady,
        result.Manifest.ReadinessFailures,
        result.AlreadyRegistered,
        result.Report.DataEvidenceReady,
        result.Report.PromotionEligible,
        result.Report.PromotionBlockers,
        result.Report.LoadedTickerCount,
        result.Report.DecisionDateCount,
        result.Report.HoldoutDecisionDateCount,
        result.Report.ExecutionCosts,
        PrimaryQuantileCohorts = result.Report.Cohorts
            .Where(cohort => cohort.Quantile == 1)
            .OrderBy(cohort => cohort.Cell, StringComparer.Ordinal)
            .ThenBy(cohort => cohort.Segment, StringComparer.Ordinal)
            .ThenBy(cohort => cohort.ForwardHorizonBars)
            .ToArray(),
        result.Report.Comparisons,
        RankObservationCount = result.Report.RankObservations.Count,
        Robustness = result.Audit.Robustness,
        TopTickerContributors = result.Audit.Tickers
            .Where(value =>
                value.Segment == MomentumStudySegment.Full &&
                value.ForwardHorizonBars is 20 or 60)
            .GroupBy(value => new { value.Cell, value.ForwardHorizonBars })
            .SelectMany(group => group
                .OrderByDescending(value => value.TotalNetReturnPct)
                .Take(5))
            .ToArray(),
        BottomTickerContributors = result.Audit.Tickers
            .Where(value =>
                value.Segment == MomentumStudySegment.Full &&
                value.ForwardHorizonBars is 20 or 60)
            .GroupBy(value => new { value.Cell, value.ForwardHorizonBars })
            .SelectMany(group => group
                .OrderBy(value => value.TotalNetReturnPct)
                .Take(5))
            .ToArray(),
        result.FrozenSymbols,
        result.SurvivorshipSelectionBiasWarning
    }, serializerOptions));
    return;
}

if (args.Length > 0 &&
    args[0].Equals(
        "research-momentum-audit",
        StringComparison.OrdinalIgnoreCase))
{
    var researchRunId = RequireStringOption(args, "--run-id");
    var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
    var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
    var auditCell = ParseStringOption(args, "--cell");
    var auditSegment = ParseStringOption(args, "--segment")
        ?? MomentumStudySegment.Full;
    var auditHorizonText = ParseStringOption(args, "--horizon");
    var auditHorizon = auditHorizonText is null
        ? (int?)null
        : Int32.Parse(
            auditHorizonText,
            System.Globalization.CultureInfo.InvariantCulture);
    var auditSummaryOnly = ParseFlag(args, "--summary-only");
    var artifactStore = new FileSystemImmutableArtifactStore(
        new ImmutableArtifactStoreOptions(artifactRoot));
    var catalog = new SqliteEvidenceCatalog(
        new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
        artifactStore);
    var manifest = await catalog.GetResearchRunAsync(researchRunId)
        ?? throw new InvalidDataException(
            $"Research run '{researchRunId}' is not registered.");
    var reportReference = manifest.Outputs.SingleOrDefault(output =>
        output.ObjectNamespace.Value.Equals(
            "research/reports/momentum-report",
            StringComparison.Ordinal))
        ?? throw new InvalidDataException(
            $"Research run '{researchRunId}' has no momentum-report output.");
    await using var reportStream = await artifactStore.OpenReadAsync(reportReference);
    using var reportBuffer = new MemoryStream();
    await reportStream.CopyToAsync(reportBuffer);
    var report = EvidenceCanonicalJson.Deserialize<CrossSectionalMomentumReport>(
        reportBuffer.ToArray());
    var audit = new MomentumResearchAuditAnalyzer().Analyze(
        report.RankObservations,
        report.Options.DecisionCadenceBars);
    bool MatchesAuditFilter(
        string cell,
        string segment,
        int horizon) =>
        (auditCell is null ||
         cell.Equals(auditCell, StringComparison.OrdinalIgnoreCase)) &&
        (auditSegment.Equals("all", StringComparison.OrdinalIgnoreCase) ||
         segment.Equals(auditSegment, StringComparison.OrdinalIgnoreCase)) &&
        (auditHorizon is null || horizon == auditHorizon.Value);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        manifest.ResearchRunId,
        manifest.StudyId,
        manifest.CreatedAtUtc,
        manifest.EvidenceReady,
        manifest.ReadinessFailures,
        report.ExecutionCosts,
        Filters = new
        {
            Cell = auditCell ?? "all",
            Segment = auditSegment,
            Horizon = auditHorizonText ?? "all"
        },
        Robustness = audit.Robustness
            .Where(value => MatchesAuditFilter(
                value.Cell,
                value.Segment,
                value.ForwardHorizonBars))
            .ToArray(),
        TopTickerContributors = audit.Tickers
            .Where(value => MatchesAuditFilter(
                value.Cell,
                value.Segment,
                value.ForwardHorizonBars))
            .GroupBy(value => new { value.Cell, value.ForwardHorizonBars })
            .SelectMany(group => group
                .OrderByDescending(value => value.TotalNetReturnPct)
                .Take(auditSummaryOnly ? 0 : 5))
            .ToArray(),
        BottomTickerContributors = audit.Tickers
            .Where(value => MatchesAuditFilter(
                value.Cell,
                value.Segment,
                value.ForwardHorizonBars))
            .GroupBy(value => new { value.Cell, value.ForwardHorizonBars })
            .SelectMany(group => group
                .OrderBy(value => value.TotalNetReturnPct)
                .Take(auditSummaryOnly ? 0 : 5))
            .ToArray(),
        TopFormations = audit.Formations
            .Where(value => MatchesAuditFilter(
                value.Cell,
                value.Segment,
                value.ForwardHorizonBars))
            .GroupBy(value => new { value.Cell, value.ForwardHorizonBars })
            .SelectMany(group => group
                .OrderByDescending(value => value.MeanNetReturnPct)
                .Take(auditSummaryOnly ? 0 : 5))
            .ToArray(),
        BottomFormations = audit.Formations
            .Where(value => MatchesAuditFilter(
                value.Cell,
                value.Segment,
                value.ForwardHorizonBars))
            .GroupBy(value => new { value.Cell, value.ForwardHorizonBars })
            .SelectMany(group => group
                .OrderBy(value => value.MeanNetReturnPct)
                .Take(auditSummaryOnly ? 0 : 5))
            .ToArray()
    }, serializerOptions));
    return;
}

if (args.Length > 0 &&
    args[0].Equals(
        "research-daily-news-diagnostic",
        StringComparison.OrdinalIgnoreCase))
{
    var requestPath = Path.GetFullPath(RequireStringOption(args, "--request"));
    var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
    var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
    if (!File.Exists(requestPath))
    {
        throw new FileNotFoundException(
            "The frozen provider-updated daily-news diagnostic request was not found.",
            requestPath);
    }

    var request =
        JsonSerializer.Deserialize<CatalogProviderUpdatedDailyNewsDiagnosticRequest>(
            await File.ReadAllTextAsync(requestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException(
            "The frozen provider-updated daily-news diagnostic request is empty.");
    var artifactStore = new FileSystemImmutableArtifactStore(
        new ImmutableArtifactStoreOptions(artifactRoot));
    var catalog = new SqliteEvidenceCatalog(
        new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
        artifactStore);
    var partitionReader = new ParquetEvidencePartitionDataReader(
        new EvidenceParquetCodec(),
        artifactStore);
    var workflow = new CatalogResearchWorkflow(
        catalog,
        partitionReader,
        new EvidenceResearchRunArtifactPackager(artifactStore),
        TradingFlow.Cli.ResearchCliRegistry.Open());
    var result =
        await workflow.RunProviderUpdatedDailyNewsDiagnosticAsync(request);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.Manifest.ResearchRunId,
        result.Manifest.StudyId,
        result.Manifest.EvidenceReady,
        result.Manifest.ReadinessFailures,
        result.AlreadyRegistered,
        result.Report.PromotionEligible,
        result.Report.PromotionBlockers,
        StoryCount = result.Report.StoryClusters.Count,
        EventCount = result.Report.EventObservations.Count,
        IndependentEpisodeCount = result.Report.EventObservations.Count(
            value => value.IsIndependentEpisodeStart),
        ReturnCount = result.Report.HorizonReturns.Count,
        CleanReturnCount = result.Report.HorizonReturns.Count(value => value.IsClean),
        result.Report.Exclusions,
        result.Report.Summaries,
        CategorySummaryCount = result.Report.CategorySummaries.Count,
        result.FrozenSymbols
    }, serializerOptions));
    return;
}

if (args.Length > 0 && args[0].Equals("optimize", StringComparison.OrdinalIgnoreCase))
{
    var optimizeArgs = TradingFlow.Cli.ResearchBacktestCommand.ParseOptimizeArgs(args);

    var reader = new SimpleYamlReader();

    var progress = new Progress<BacktestProgress>(update =>
    {
        Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} {update.Stage}: {update.Message}");
    });
    var optimizationProgress = new Progress<TradingFlow.Domain.Optimization.OptimizationProgress>(update =>
    {
        if (update.Kind.Equals("completed", StringComparison.OrdinalIgnoreCase) && update.CompletedRun is not null)
        {
            Console.WriteLine(
                $"{DateTimeOffset.Now:HH:mm:ss} optimization_result: {update.CurrentPermutation}/{update.TotalPermutations} " +
                $"{update.StrategyName} return={update.CompletedRun.TotalReturnPct:0.00}% daily={update.CompletedRun.AverageDailyReturnPct:0.0000}% net={update.CompletedRun.NetProfit:0.00} " +
                $"drawdown={update.CompletedRun.MaxDrawdownPct:0.00}%");
        }
    });

    var optResult = await TradingFlow.Cli.ResearchBacktestCommand.OptimizeAsync(optimizeArgs.ConfigPath, optimizeArgs.RetryKey,
        reader, CreateStrategyArtifactCatalog(reader), TradingFlow.Cli.ResearchCliRegistry.Open(), progress, optimizationProgress, CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        optResult.RunName,
        optResult.TopRuns.Count,
        TopPermutations = optResult.TopRuns.Select(r => new
        {
            r.Rank,
            r.MetricValue,
            r.TotalReturnPct,
            r.AverageDailyReturnPct,
            r.NetProfit,
            r.MaxDrawdownPct,
            Trades = r.WinningTradeCount + r.LosingTradeCount,
            WinRate = r.WinningTradeCount + r.LosingTradeCount == 0
                ? 0
                : Math.Round((decimal)r.WinningTradeCount / (r.WinningTradeCount + r.LosingTradeCount) * 100, 2),
            r.ParameterValues
        })
    }, serializerOptions));
    return;
}

if (args.Length > 0 && args[0].Equals("warm-candles", StringComparison.OrdinalIgnoreCase))
{
    // Preserve original downloads in the accepted run archive before writing reusable candle projections.
    var configPathForWarmup = RequireRunConfigArgument(args, "warm-candles");
    var reader = new SimpleYamlReader();
    var run = reader.ReadBacktestRun(configPathForWarmup);
    var lookbackDays = ParseIntOption(args, "--days") ?? ResolveWarmupDataDays(run);
    var outputRoot = ParseStringOption(args, "--output") ?? ResolveWarmOutputRoot(run.NormalizedRoot, lookbackDays);
    var end = ParseDateOption(args, "--end") ?? DateTimeOffset.UtcNow;

    var warmer = new TradingFlow.Data.Csv.RollingCandleCacheWarmer();
    var result = await warmer.WarmAsync(
        new TradingFlow.Alpaca.AlpacaMarketDataProvider(
            new HttpClient(),
            ResolveAlpacaOptions(run),
            new FileSystemRawArchiveWriter(new RawArchiveOptions(run.RawRoot))),
        new TradingFlow.Data.Csv.RollingCandleWarmRequest(
            run.Tickers,
            run.Intervals,
            outputRoot,
            lookbackDays,
            end),
        CancellationToken.None);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.OutputRoot,
        result.Start,
        result.End,
        result.LookbackDays,
        result.TickerCount,
        result.TimeframeCount,
        result.BarCount,
        Files = result.Files.Select(file => new
        {
            file.Ticker,
            file.Timeframe,
            file.BarCount,
            file.FirstTimestamp,
            file.LastTimestamp,
            file.Path,
            file.CalculatedPath
        })
    }, serializerOptions));
    return;
}

if (args.Length > 0 && args[0].Equals("warm-catalysts", StringComparison.OrdinalIgnoreCase))
{
    var configPathForWarmup = RequireRunConfigArgument(args, "warm-catalysts");
    var reader = new SimpleYamlReader();
    var run = reader.ReadBacktestRun(configPathForWarmup);
    if (!run.News.Enabled)
    {
        throw new InvalidOperationException("news.enabled must be true to warm catalyst cache.");
    }

    var lookbackDays = ParseIntOption(args, "--days") ?? ResolveWarmupDataDays(run);
    var outputRoot = ParseStringOption(args, "--output") ?? ResolveWarmOutputRoot(run.NormalizedRoot, lookbackDays);
    var end = ParseDateOption(args, "--end") ?? DateTimeOffset.UtcNow;
    var start = end.AddDays(-lookbackDays);
    var tickerTimeoutSeconds = ParseIntOption(args, "--ticker-timeout-seconds") ?? run.Engine.TickerTimeoutSeconds;
    var refresh = ParseFlag(args, "--refresh");
    var rawProvider = CreateRawNewsProvider(run) ??
        throw new InvalidOperationException($"No news provider was created for {run.News.ProviderName}.");
    var provider = new TradingFlow.Data.Catalysts.CachedCatalystProvider(
        rawProvider,
        outputRoot,
        refresh ? "refresh" : run.CachePolicy,
        new FileSystemRawArchiveWriter(new RawArchiveOptions(run.RawRoot)),
        run.RawRoot);

    var warmed = new List<CatalystWarmTickerResult>();
    foreach (var ticker in run.Tickers)
    {
        using var tickerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, tickerTimeoutSeconds)));
        try
        {
            var catalysts = await provider.GetCatalystsAsync(ticker, start, end, tickerTimeout.Token);
            Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} warm_catalysts: {ticker} cached {catalysts.Count} catalyst(s).");
            warmed.Add(new CatalystWarmTickerResult(ticker, true, catalysts.Count, null));
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} warm_catalysts: {ticker} timed out after {tickerTimeoutSeconds}s.");
            warmed.Add(new CatalystWarmTickerResult(ticker, false, 0, $"Timed out after {tickerTimeoutSeconds}s."));
        }
        catch (Exception exception)
        {
            Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss} warm_catalysts: {ticker} failed: {exception.Message}");
            warmed.Add(new CatalystWarmTickerResult(ticker, false, 0, exception.Message));
        }
    }

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        OutputRoot = Path.GetFullPath(outputRoot),
        Provider = rawProvider.ProviderName,
        Start = start,
        End = end,
        LookbackDays = lookbackDays,
        TickerCount = run.Tickers.Count,
        Succeeded = warmed.Count(x => x.Succeeded),
        Failed = warmed.Count(x => !x.Succeeded),
        Tickers = warmed
    }, serializerOptions));
    return;
}

if (args.Length > 0 && args[0].Equals("evaluate-entry", StringComparison.OrdinalIgnoreCase))
{
    var entryConfigPath = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
        ? args[1]
        : throw new ArgumentException("Run config path required.");
    var strategyPath = ParseStringOption(args, "--strategy")
        ?? throw new ArgumentException("--strategy path is required.");
    var tickersCsv = ParseStringOption(args, "--tickers");
    var ticker = ParseStringOption(args, "--ticker");
    var end = ParseDateOption(args, "--end") ?? DateTimeOffset.UtcNow;
    var lookbackDays = ParseIntOption(args, "--days") ?? 0;

    var reader = new SimpleYamlReader();
    var entryRunConfig = reader.ReadBacktestRun(entryConfigPath);
    var runtimeStrategy = new StrategyRunArtifactValidator(
        reader,
        CreateStrategyArtifactCatalog(reader))
        .ReadAndAuthorizeRuntimeArtifact(
            strategyPath,
            TradingFlow.Domain.Strategies.StrategySelectionMode.DiagnosticReplay);
    var requestedTickers = !String.IsNullOrWhiteSpace(ticker)
        ? new[] { ticker.Trim().ToUpperInvariant() }
        : tickersCsv?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToUpperInvariant())
            .ToArray();

    var evaluationEngine = new StrategyEvaluationEngine();
    var response = await evaluationEngine.EvaluateAsync(
        new StrategyEvaluationRequest(
            entryConfigPath,
            strategyPath,
            requestedTickers,
            lookbackDays <= 0 ? Math.Max(entryRunConfig.TimeWindow.LookbackDays, entryRunConfig.TimeWindow.WarmupLookbackDays) : lookbackDays,
            null,
            end),
        CreateProvider(entryRunConfig),
        entryRunConfig,
        runtimeStrategy,
        strategyPath,
        CancellationToken.None);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        response.RunName,
        response.StrategyId,
        response.StrategyName,
        response.StrategyPath,
        response.Start,
        response.End,
        Results = response.Results.Select(result => new
        {
            result.Ticker,
            result.Timeframe,
            result.Decision,
            result.Reason,
            result.Timestamp,
            result.Close,
            result.Rsi,
            result.Atr,
            result.Volume,
            result.SlotMedianVolume,
            result.RelativeVolume,
            result.Vwap,
            result.Ema20,
            result.Ema50,
            result.MacdHistogram,
            result.Signal
        }),
        response.Profiler
    }, serializerOptions));
    return;
}

var backtestArgs = TradingFlow.Cli.ResearchBacktestCommand.ParseBacktestArgs(args);

var readerInstance = new SimpleYamlReader();
var runConfig = readerInstance.ReadBacktestRun(backtestArgs.ConfigPath);
if (runConfig.Mode.Equals("paper", StringComparison.OrdinalIgnoreCase) ||
    runConfig.Mode.Equals("live", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        "Generic CLI paper/live execution is disabled because it cannot establish the authoritative strategy authorization context. Use the Web/API paper workflow.");
}
else if (backtestArgs.PreviewRequest)
{
    var preview = await TradingFlow.Cli.ResearchBacktestCommand.PreviewRequestAsync(backtestArgs.ConfigPath, backtestArgs.RetryKey,
        readerInstance, CreateStrategyArtifactCatalog(readerInstance), CancellationToken.None);
    Console.WriteLine(TradingFlow.Cli.ResearchBacktestCommand.SerializePreview(preview));
}
else
{
    var result = await TradingFlow.Cli.ResearchBacktestCommand.BacktestAsync(backtestArgs.ConfigPath, backtestArgs.RetryKey,
        readerInstance, CreateStrategyArtifactCatalog(readerInstance), TradingFlow.Cli.ResearchCliRegistry.Open(), CancellationToken.None);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result.RunName,
        result.ResultPath,
        result.StartingCapital,
        result.EndingCapital,
        result.NetProfit,
        result.TotalReturnPct,
        result.AverageDailyReturnPct,
        result.TradingDayCount,
        result.MaxDrawdownPct,
        Winner = result.Winner is null
            ? null
            : new
            {
                result.Winner.StrategyName,
                result.Winner.TotalReturnPct,
                result.Winner.AverageDailyReturnPct,
                result.Winner.NetProfit,
                result.Winner.MaxDrawdownPct,
                result.Winner.AcceptedTradeCount,
                result.Winner.RejectedTradeCount
            },
        Strategies = result.StrategyResults.Select(strategy => new
        {
            strategy.StrategyName,
            strategy.TotalReturnPct,
            strategy.AverageDailyReturnPct,
            strategy.TradingDayCount,
            strategy.NetProfit,
            strategy.MaxDrawdownPct,
            strategy.CandidateTradeCount,
            strategy.AcceptedTradeCount,
            strategy.RejectedTradeCount,
            strategy.WinningTradeCount,
            strategy.LosingTradeCount
        }),
        Tickers = new
        {
            Succeeded = result.TickerResults.Count(ticker => ticker.Succeeded),
            Failed = result.TickerResults.Count(ticker => !ticker.Succeeded)
        }
    }, serializerOptions));
}

static string RequireRunConfigArgument(string[] args, string commandName)
{
    if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
    {
        throw new ArgumentException(
            $"A run config path is required. Usage: TradingFlow.Cli {commandName} <config-path> [options].");
    }

    return args[1];
}

// Reuse the shared raw adapters; the standalone CLI reads only its own environment credentials.
static TradingFlow.Engine.Abstractions.ICatalystProvider? CreateRawNewsProvider(TradingFlow.Domain.Backtesting.BacktestRunConfig run) =>
    TradingFlow.Backtesting.ConfiguredDataProviders.FromEnvironment().CreateNews(run, CreateRawArchiveWriter());

// The CLI owns archive location and leaves caching to the command that requested it.
static TradingFlow.Engine.Abstractions.IMarketDataProvider CreateProvider(TradingFlow.Domain.Backtesting.BacktestRunConfig run) =>
    TradingFlow.Backtesting.ConfiguredDataProviders.FromEnvironment().CreateMarket(run, CreateRawArchiveWriter());

static int? ParseIntOption(string[] args, string name)
{
    var value = ParseStringOption(args, name);
    return value is null ? null : Int32.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}

static DateTimeOffset? ParseDateOption(string[] args, string name)
{
    var value = ParseStringOption(args, name);
    return value is null ? null : DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}

static string? ParseStringOption(string[] args, string name)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }

    return null;
}

static string RequireStringOption(string[] args, string name) =>
    ParseStringOption(args, name)
    ?? throw new ArgumentException($"Required option {name} was not provided.");

static bool ParseFlag(string[] args, string name)
{
    return args.Any(arg => arg.Equals(name, StringComparison.OrdinalIgnoreCase));
}

static string ResolveWarmOutputRoot(string normalizedRoot, int lookbackDays)
{
    var fullRoot = Path.GetFullPath(normalizedRoot);
    var leaf = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    var segment = $"{lookbackDays}d";
    if (leaf.Equals(segment, StringComparison.OrdinalIgnoreCase))
    {
        return fullRoot;
    }

    if (leaf.EndsWith("d", StringComparison.OrdinalIgnoreCase) &&
        Int32.TryParse(leaf[..^1], out _))
    {
        return Path.Combine(Path.GetDirectoryName(fullRoot)!, segment);
    }

    return Path.Combine(fullRoot, segment);
}

static int ResolveWarmupDataDays(TradingFlow.Domain.Backtesting.BacktestRunConfig run)
{
    var warmupDays = Math.Max(run.TimeWindow.WarmupLookbackDays, 0);
    if (run.Mode.Equals("backtest", StringComparison.OrdinalIgnoreCase))
    {
        return Math.Max(1, run.TimeWindow.LookbackDays + warmupDays);
    }

    return Math.Max(1, warmupDays > 0 ? warmupDays : run.TimeWindow.LookbackDays);
}

// Calendar and broker commands share the same explicit run feed and standalone credential source.
static TradingFlow.Alpaca.AlpacaOptions ResolveAlpacaOptions(TradingFlow.Domain.Backtesting.BacktestRunConfig run) =>
    TradingFlow.Backtesting.ConfiguredDataProviders.FromEnvironment().AlpacaOptionsFor(run);

static IRawArchiveWriter CreateRawArchiveWriter()
{
    var dataRoot = Environment.GetEnvironmentVariable("TRADINGFLOW_DATA_ROOT");
    if (String.IsNullOrWhiteSpace(dataRoot))
    {
        var solutionPath = FindRepositoryFile("TradingFlow.sln")
            ?? throw new InvalidOperationException(
                "Cannot resolve the raw archive root. Set TRADINGFLOW_DATA_ROOT when running outside the repository.");
        dataRoot = Path.Combine(Path.GetDirectoryName(solutionPath)!, "data");
    }

    return new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(dataRoot, "raw")));
}

static StrategyArtifactCatalog CreateStrategyArtifactCatalog(SimpleYamlReader reader)
{
    var solutionPath = FindRepositoryFile("TradingFlow.sln")
        ?? throw new InvalidOperationException(
            "Cannot resolve the strategy catalog. Run inside the repository or provide a repository checkout containing TradingFlow.sln.");
    var repositoryRoot = Path.GetDirectoryName(solutionPath)!;
    return new StrategyArtifactCatalog(
        repositoryRoot,
        Path.Combine(repositoryRoot, "configs", "strategy-catalog.json"),
        reader);
}

static string? FindRepositoryFile(string relativePath)
{
    foreach (var startPath in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
    {
        var directory = new DirectoryInfo(startPath);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }
    }

    return null;
}

public sealed record CatalystWarmTickerResult(
    string Ticker,
    bool Succeeded,
    int CatalystCount,
    string? Error);
