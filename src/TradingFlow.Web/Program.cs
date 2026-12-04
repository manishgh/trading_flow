using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TradingFlow.Data.Identity;
using TradingFlow.Backtesting.StrategyEvaluation;
using TradingFlow.Data.Backups;
using TradingFlow.Data.Candles;
using TradingFlow.Data.Context;
using TradingFlow.Data.News;
using TradingFlow.Data.Earnings;
using TradingFlow.Data.Discovery;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Data.Reference;
using TradingFlow.Data.Wishlists;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Research;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.News;
using TradingFlow.Domain.Strategies;
using TradingFlow.Domain.Discovery;
using TradingFlow.Earnings;
using TradingFlow.Finviz;
using TradingFlow.Web;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Wishlists;
using TradingFlow.Web.Services.Discovery;
using TradingFlow.Application.Candidates;

var cultureInfo = new CultureInfo("en-US");
CultureInfo.DefaultThreadCurrentCulture = cultureInfo;
CultureInfo.DefaultThreadCurrentUICulture = cultureInfo;

var webContentRoot = ResolveWebContentRoot(Directory.GetCurrentDirectory());
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = webContentRoot,
    WebRootPath = ResolveWebRootPath(webContentRoot, Environment.GetEnvironmentVariable("ASPNETCORE_WEBROOT"))
});
// Console JSON is the portable production sink for local runs, containers,
// Azure Monitor, Logstash, and Elastic. The ASP.NET Windows default includes
// Event Log, which requires machine-level privileges and must not be able to
// crash a background service merely because it cannot write an event.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    options.UseUtcTimestamp = true;
});
// No log levels are configured anywhere else, so every category logs from Information. Entity Framework logs
// each SQL command it runs at Information: on 5 Nov 2026 that was 136 MB of a 141 MB log in 18 minutes
// (about 74,000 lines). Failed commands are logged at Error and still appear.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
// SignalR writes invocation arguments (including one-use Desk quote capabilities) only at Debug; never log below Information.
builder.Logging.AddFilter("Microsoft.AspNetCore.SignalR", LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore.Http.Connections", LogLevel.Information);
var uiTestMode = String.Equals(
    Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_MODE"),
    "true",
    StringComparison.OrdinalIgnoreCase);
var runtimePaused = String.Equals(Environment.GetEnvironmentVariable("TRADINGFLOW_DISABLE_RUNTIME"), "true", StringComparison.OrdinalIgnoreCase);
var runtimeEnabled = !uiTestMode && !runtimePaused;
var chartAcceptanceEnabled =
    Boolean.TryParse(builder.Configuration["ChartAcceptance:Enabled"], out var enableChartAcceptance) && enableChartAcceptance;
var marketFeedsEnabled = !uiTestMode &&
    String.Equals(Environment.GetEnvironmentVariable("TRADINGFLOW_ENABLE_MARKET_FEEDS"), "true", StringComparison.OrdinalIgnoreCase);
var finvizCaptureRequested = String.Equals(
    Environment.GetEnvironmentVariable("TRADINGFLOW_ENABLE_FINVIZ_SCREEN_CAPTURE"), "true", StringComparison.OrdinalIgnoreCase);
var finvizApiKey = Environment.GetEnvironmentVariable("FINVIZ_API_KEY") ??
    (OperatingSystem.IsWindows()
        ? Environment.GetEnvironmentVariable("FINVIZ_API_KEY", EnvironmentVariableTarget.User)
        : null) ??
    String.Empty;
if (builder.Environment.IsDevelopment())
{
    builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
    builder.Configuration.AddEnvironmentVariables();
}
Environment.SetEnvironmentVariable(
    "TRADINGFLOW_RESULT_OWNER",
    Environment.GetEnvironmentVariable("TRADINGFLOW_RESULT_OWNER") ?? "web");

// Every operator screen requires a signed-in principal. Authorising the folder
// rather than each page means a page added later is protected by default: the
// failure mode of forgetting an attribute is a locked screen, not an open one.
// Earnings stays anonymous because it is an advisory monitor that cannot route
// an order, which is stated on the screen itself.
builder.Services.AddApiMutationSecurity();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IWorkflowRunConfiguration, WorkflowRunConfiguration>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.RunWorkflowService>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.BacktestPlanService>();
builder.Services.AddSingleton(TradingFlow.Engine.Configuration.TradingLimitDefaultsFactory.FromRegistry());
builder.Services.AddSingleton<TradingFlow.Domain.Execution.IOperationalTradingLimitStore, TradingFlow.Data.Orders.SqliteOperationalTradingLimitStore>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.TradingLimitsService>();
// Resolve admission budgets from the same host settings used by existing workers.
builder.Services.AddSingleton(services => new TradingFlow.Application.Jobs.RunQueueLimits(
    services.GetRequiredService<BacktestJobServiceOptions>().MaximumPendingJobs,
    services.GetRequiredService<PaperJobServiceOptions>().MaximumPendingJobs));
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.DeskStrategyAssessmentService>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.IStockStrategyEvidenceLoader, TradingFlow.Web.Services.Desk.StockStrategyEvidenceLoader>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.CurrentStockStrategyAssessmentService>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IDurableJobHandler>(sp =>
    sp.GetRequiredService<TradingFlow.Web.Services.Desk.CurrentStockStrategyAssessmentService>());
builder.Services.AddRazorPages(razor =>
{
    razor.Conventions.AuthorizeFolder("/");
    razor.Conventions.AllowAnonymousToPage("/Login");
    razor.Conventions.AllowAnonymousToPage("/AccessDenied");
    razor.Conventions.AllowAnonymousToPage("/Earnings");
    razor.Conventions.AllowAnonymousToPage("/News");
    razor.Conventions.AllowAnonymousToPage("/Index");
});
var repositoryRoot = ResolveRepositoryRoot(builder.Environment.ContentRootPath);
var dataRoot = RuntimeDataRootResolver.Resolve(
    repositoryRoot,
    uiTestMode,
    RuntimeDataRootResolver.SelectConfigured(
        Environment.GetEnvironmentVariable("TRADINGFLOW_DATA_ROOT"),
        builder.Configuration[RuntimeDataRootResolver.DataRootSettingKey],
        uiTestMode));
var cacheRoot = uiTestMode
    ? Path.Combine(dataRoot, "cache")
    : ResolveRootFromEnvironment("TRADINGFLOW_CACHE_ROOT", Path.Combine(dataRoot, "cache"));
var dataProtectionKeyRoot = Path.Combine(dataRoot, "security", "data-protection-keys");
Directory.CreateDirectory(dataProtectionKeyRoot);
builder.Services
    .AddDataProtection()
    .SetApplicationName("TradingFlow.Web")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeyRoot));
var backupRoot = uiTestMode
    ? Path.Combine(dataRoot, "backups")
    : ResolveRootFromEnvironment("TRADINGFLOW_BACKUP_ROOT", Path.Combine(dataRoot, "backups"));
var projectPaths = new ProjectPaths(repositoryRoot, dataRoot, cacheRoot);
builder.Services.AddSingleton(projectPaths);
builder.Services.AddSingleton<TradingFlow.Domain.Research.IResearchStartRegistry>(_ => uiTestMode
    ? new SqliteResearchTrialRegistry(new ResearchTrialRegistryOptions(Path.Combine(dataRoot, "research", "research-trials.db"),
        ResearchTrialRegistryOpenMode.OpenOrCreate))
    : SqliteResearchTrialRegistry.OpenLocal(dataRoot, builder.Configuration["Research:RegistryPath"], builder.Configuration["Research:ReviewsPath"]));
builder.Services.AddSingleton(services => new TradingFlow.Application.Jobs.ResearchQueue(
    services.GetRequiredService<TradingFlow.Domain.Research.IResearchStartRegistry>(),
    services.GetRequiredService<TradingFlow.Domain.Jobs.IDurableJobRepository>(),
    TradingFlow.Backtesting.ResearchFileStart.EngineCodeSha256(typeof(WorkflowRunConfiguration).Assembly,
        typeof(TradingFlow.Application.Jobs.RunWorkflowService).Assembly)));
builder.Services.AddSingleton<SimpleYamlReader>();
// Browser-test hosts (TRADINGFLOW_UI_TEST_MODE) may read a test-owned catalog copy named by
// TRADINGFLOW_UI_STRATEGY_CATALOG, so tests can exercise strategies the operator has switched off. Every other host,
// including the operator site, always reads the repository catalog; the variable is ignored outside UI test mode.
var strategyCatalogPath = uiTestMode &&
    Environment.GetEnvironmentVariable("TRADINGFLOW_UI_STRATEGY_CATALOG") is { Length: > 0 } uiTestCatalog
        ? Path.GetFullPath(uiTestCatalog)
        : Path.Combine(repositoryRoot, "configs", "strategy-catalog.json");
builder.Services.AddSingleton(serviceProvider => new StrategyArtifactCatalog(
    repositoryRoot,
    strategyCatalogPath,
    serviceProvider.GetRequiredService<SimpleYamlReader>()));
builder.Services.AddSingleton<IArtifactWriter>(AtomicFileArtifactWriter.Instance);
builder.Services.AddSingleton(serviceProvider => new StrategyExperimentArtifactStore(
    Path.Combine(dataRoot, "strategy-artifacts", "paper-experiments"),
    serviceProvider.GetRequiredService<StrategyArtifactCatalog>(),
    serviceProvider.GetRequiredService<SimpleYamlReader>(),
    serviceProvider.GetRequiredService<IArtifactWriter>()));
var evidenceCatalogPath = projectPaths.EvidenceCatalogPath;
var evidenceObjectRoot = projectPaths.EvidenceObjectRoot;
var promotionRegistryPath = Path.Combine(projectPaths.EvidenceRoot, "strategy-authorizations.db");
builder.Services.AddSingleton<IImmutableArtifactStore>(new FileSystemImmutableArtifactStore(
    new ImmutableArtifactStoreOptions(evidenceObjectRoot)));
builder.Services.AddSingleton(serviceProvider => new SqliteEvidenceCatalog(
    new EvidenceCatalogOptions(
        evidenceCatalogPath,
        File.Exists(evidenceCatalogPath)
            ? EvidenceCatalogOpenMode.OpenExisting
            : EvidenceCatalogOpenMode.BootstrapNew),
    serviceProvider.GetRequiredService<IImmutableArtifactStore>()));
builder.Services.AddSingleton<IEvidenceCatalog>(serviceProvider =>
    serviceProvider.GetRequiredService<SqliteEvidenceCatalog>());
builder.Services.AddSingleton<IEvidenceReferenceSubjectRegistry>(serviceProvider =>
    serviceProvider.GetRequiredService<SqliteEvidenceCatalog>());
builder.Services.AddSingleton<IPromotionPrincipalAuthorizer, DenyAllPromotionPrincipalAuthorizer>();
builder.Services.AddSingleton(serviceProvider => new SqliteStrategyPromotionRegistry(
    new StrategyPromotionRegistryOptions(
        promotionRegistryPath,
        File.Exists(promotionRegistryPath)
            ? StrategyPromotionRegistryOpenMode.OpenExisting
            : StrategyPromotionRegistryOpenMode.BootstrapNew),
    serviceProvider.GetRequiredService<IEvidenceCatalog>(),
    serviceProvider.GetRequiredService<IEvidenceReferenceSubjectRegistry>(),
    serviceProvider.GetRequiredService<IImmutableArtifactStore>(),
    serviceProvider.GetRequiredService<IPromotionPrincipalAuthorizer>(),
    serviceProvider.GetRequiredService<StrategyExperimentArtifactStore>()));
builder.Services.AddSingleton<IPromotionRegistry>(serviceProvider =>
    serviceProvider.GetRequiredService<SqliteStrategyPromotionRegistry>());
builder.Services.AddSingleton<IStrategyAuthorizationPolicy>(serviceProvider =>
    serviceProvider.GetRequiredService<SqliteStrategyPromotionRegistry>());
builder.Services.AddSingleton<IStrategyExperimentAuthorizationCommands>(serviceProvider =>
    serviceProvider.GetRequiredService<SqliteStrategyPromotionRegistry>());
builder.Services.AddSingleton(new RawArchiveOptions(Path.Combine(dataRoot, "raw")));
builder.Services.AddSingleton<IRawArchiveWriter, FileSystemRawArchiveWriter>();
builder.Services.AddSingleton<ICandleStore>(sp =>
{
    var paths = sp.GetRequiredService<ProjectPaths>();
    return new LocalFileCandleStore(Path.Combine(paths.CacheRoot, "candles"));
});
builder.Services.AddSingleton<ConfigCatalogService>();
builder.Services.AddSingleton<RunConfigWriter>();
// Web supplies its own configuration; shared research code never searches Web's local settings.
builder.Services.AddSingleton(services => new TradingFlow.Backtesting.ConfiguredDataProviders(
    () => TradingFlow.Alpaca.AlpacaOptions.Create(ProductionProfile.Paper) with {
        KeyId = services.GetRequiredService<AlpacaCredentialProvider>().KeyId,
        SecretKey = services.GetRequiredService<AlpacaCredentialProvider>().SecretKey
    },
    () => FinvizOptions.CreateDefault() with { AuthToken = finvizApiKey },
    () => Environment.GetEnvironmentVariable("FINBERT_SENTIMENT_URL"),
    newsLogger: services.GetRequiredService<ILogger<TradingFlow.Alpaca.AlpacaNewsProvider>>()));
builder.Services.AddSingleton<TradingFlow.Backtesting.IPreparedMarketDataBindingStore, PreparedMarketDataEventBindingStore>();
builder.Services.AddSingleton<TradingFlow.Backtesting.BacktestRunner>();
builder.Services.AddSingleton<TradingFlow.Backtesting.IMultiBookBacktestExecutor, TradingFlow.Backtesting.SharedMultiBookReplayRunner>();
builder.Services.AddSingleton<IBacktestRunExecutor, BacktestRunExecutor>();
builder.Services.AddSingleton(new BacktestJobServiceOptions(
    MaxConcurrentJobs: ParsePositiveInteger(
        builder.Configuration["Backtests:MaxConcurrentJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_CONCURRENT_BACKTESTS"),
        BacktestJobServiceOptions.Default.MaxConcurrentJobs),
    MaximumPendingJobs: ParsePositiveInteger(
        builder.Configuration["Backtests:MaximumPendingJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_PENDING_BACKTESTS"),
        BacktestJobServiceOptions.Default.MaximumPendingJobs),
    RetainedTerminalJobs: ParseNonNegativeInteger(
        builder.Configuration["Backtests:RetainedTerminalJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_RETAINED_BACKTEST_JOBS"),
        BacktestJobServiceOptions.Default.RetainedTerminalJobs),
    RetainedRecentTrades: ParseNonNegativeInteger(
        builder.Configuration["Backtests:RetainedRecentTrades"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_RETAINED_BACKTEST_TRADES"),
        BacktestJobServiceOptions.Default.RetainedRecentTrades),
    RetainedMissedMoves: ParseNonNegativeInteger(
        builder.Configuration["Backtests:RetainedMissedMoves"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_RETAINED_BACKTEST_MISSED_MOVES"),
        BacktestJobServiceOptions.Default.RetainedMissedMoves),
    SnapshotInterval: TimeSpan.FromMilliseconds(ParsePositiveInteger(
        builder.Configuration["Backtests:SnapshotIntervalMilliseconds"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_BACKTEST_SNAPSHOT_INTERVAL_MS"),
        (int)BacktestJobServiceOptions.Default.SnapshotInterval.TotalMilliseconds))));
builder.Services.AddSingleton<BacktestJobService>();
builder.Services.AddSingleton<TradingFlow.Web.Services.PublishedBacktestTrades>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IDurableJobHandler>(serviceProvider =>
    serviceProvider.GetRequiredService<BacktestJobService>());
builder.Services.AddSingleton<TradingFlow.Data.Evidence.Collection.IEvidenceDatasetCollectionRunner, TradingFlow.Data.Evidence.Collection.EvidenceDatasetCollectionRunner>();
builder.Services.AddSingleton<ResearchEvidenceJobService>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IDurableJobHandler>(serviceProvider =>
    serviceProvider.GetRequiredService<ResearchEvidenceJobService>());
builder.Services.AddSingleton(new OptimizationJobServiceOptions(
    MaximumConcurrentJobs: ParsePositiveInteger(
        builder.Configuration["Optimizations:MaxConcurrentJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_CONCURRENT_OPTIMIZATIONS"),
        OptimizationJobServiceOptions.Default.MaximumConcurrentJobs),
    MaximumPendingJobs: ParsePositiveInteger(
        builder.Configuration["Optimizations:MaximumPendingJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_PENDING_OPTIMIZATIONS"),
        OptimizationJobServiceOptions.Default.MaximumPendingJobs),
    RetainedTerminalJobs: ParseNonNegativeInteger(
        builder.Configuration["Optimizations:RetainedTerminalJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_RETAINED_OPTIMIZATION_JOBS"),
        OptimizationJobServiceOptions.Default.RetainedTerminalJobs),
    SnapshotInterval: TimeSpan.FromMilliseconds(ParsePositiveInteger(
        builder.Configuration["Optimizations:SnapshotIntervalMilliseconds"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_OPTIMIZATION_SNAPSHOT_INTERVAL_MS"),
        (int)OptimizationJobServiceOptions.Default.SnapshotInterval.TotalMilliseconds))));
builder.Services.AddSingleton<OptimizationJobService>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IDurableJobHandler>(serviceProvider =>
    serviceProvider.GetRequiredService<OptimizationJobService>());
builder.Services.AddSingleton<AlpacaCredentialProvider>();
builder.Services.AddSingleton<PaperRuntimeFactory>();
builder.Services.AddSingleton<TradingFlow.Web.Services.WorkspacePulseService>();
builder.Services.AddSingleton<TradingFlow.Web.Services.CatalystOptionsAdrService>();
builder.Services.AddSingleton<MobileAutomationSessionStore>();
builder.Services.AddSingleton<PaperEnvironmentService>();
builder.Services.AddSingleton(new PaperJobServiceOptions(
    MaximumConcurrentJobs: ParsePositiveInteger(
        builder.Configuration["PaperRuns:MaxConcurrentJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_CONCURRENT_PAPER_RUNS"),
        PaperJobServiceOptions.Default.MaximumConcurrentJobs),
    MaximumPendingJobs: ParsePositiveInteger(
        builder.Configuration["PaperRuns:MaximumPendingJobs"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_PENDING_PAPER_RUNS"),
        PaperJobServiceOptions.Default.MaximumPendingJobs),
    SnapshotInterval: TimeSpan.FromMilliseconds(ParsePositiveInteger(
        builder.Configuration["PaperRuns:SnapshotIntervalMilliseconds"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_PAPER_SNAPSHOT_INTERVAL_MS"),
        (int)PaperJobServiceOptions.Default.SnapshotInterval.TotalMilliseconds)),
    RecoveryReadinessTimeout: TimeSpan.FromSeconds(ParsePositiveInteger(
        builder.Configuration["PaperRuns:RecoveryReadinessTimeoutSeconds"]
            ?? Environment.GetEnvironmentVariable("TRADINGFLOW_PAPER_RECOVERY_READY_TIMEOUT_S"),
        (int)PaperJobServiceOptions.Default.RecoveryReadinessTimeout.TotalSeconds))));
builder.Services.AddSingleton<IPaperJobRecoveryService, PaperJobRecoveryService>();
// FRED's latest VIX closes for paper trading and the Desk (strategies with VIX sizing); one cached reader per host.
builder.Services.AddHttpClient(FredVixCloseSource.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TradingFlow/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All
});
builder.Services.AddSingleton<IVixCloseSource>(serviceProvider =>
{
    var clients = serviceProvider.GetRequiredService<IHttpClientFactory>();
    return new FredVixCloseSource(
        () => clients.CreateClient(FredVixCloseSource.HttpClientName),
        serviceProvider.GetRequiredService<TimeProvider>(),
        serviceProvider.GetRequiredService<ILogger<FredVixCloseSource>>(),
        // Windows .NET TLS to FRED can hang past its timeout; Windows' curl.exe answers in about half a second.
        preferSystemCurl: OperatingSystem.IsWindows());
});
// Read-only Alpaca paid OPRA options sentiment context for Desk display.
builder.Services.AddHttpClient(TradingFlow.Alpaca.AlpacaOptionsSnapshotClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TradingFlow/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All
});
builder.Services.AddSingleton<IOptionsSentimentSource>(serviceProvider =>
{
    var credentials = serviceProvider.GetRequiredService<AlpacaCredentialProvider>();
    var options = TradingFlow.Alpaca.AlpacaOptions.Create(ProductionProfile.Paper) with
    {
        KeyId = credentials.IsConfigured ? credentials.KeyId : string.Empty,
        SecretKey = credentials.IsConfigured ? credentials.SecretKey : string.Empty
    };
    var clients = serviceProvider.GetRequiredService<IHttpClientFactory>();
    return new TradingFlow.Alpaca.AlpacaOptionsSnapshotClient(
        () => clients.CreateClient(TradingFlow.Alpaca.AlpacaOptionsSnapshotClient.HttpClientName),
        options,
        serviceProvider.GetRequiredService<TimeProvider>(),
        serviceProvider.GetService<IRawArchiveWriter>(),
        serviceProvider.GetRequiredService<ILogger<TradingFlow.Alpaca.AlpacaOptionsSnapshotClient>>());
});
builder.Services.AddSingleton<PaperJobService>();
builder.Services.AddScoped<PaperRunViewService>();
builder.Services.AddScoped<PaperExecutionComparisonService>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IDurableJobHandler>(serviceProvider =>
    serviceProvider.GetRequiredService<PaperJobService>());
builder.Services.AddSingleton<MobileAutomationService>();
builder.Services.AddSingleton<SqliteNewsFeedRepository>();
builder.Services.AddSingleton<INewsFeedRepository>(serviceProvider =>
    serviceProvider.GetRequiredService<SqliteNewsFeedRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Wishlists.IWishlistRepository, SqliteWishlistRepository>();
builder.Services.AddSingleton<ArticleTextFetcher>();
builder.Services.AddSingleton<TradingFlow.Web.Services.NewsSentimentAnalyzer>();
builder.Services.AddHttpClient<OfficialMarketNewsProvider>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TradingFlow/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    // UN News sends gzip even when the request does not ask for it.
    AutomaticDecompression = System.Net.DecompressionMethods.All
});
builder.Services.AddSingleton<NewsFeedService>();
builder.Services.AddScoped<NewsQueryService>();
builder.Services.AddSingleton<CompanyNewsAssessmentPreviewService>();
builder.Services.AddSingleton<NewsStockSourceService>();
builder.Services.AddScoped<EarningsViewService>();
builder.Services.AddSingleton<WarmupServiceClient>();
builder.Services.AddSingleton<DeskTicketPlanService>();
builder.Services.AddSingleton<OrderTicketPlanService>();
builder.Services.AddSingleton<DailyObservationService>();
builder.Services.AddSingleton<IDailyObservationService>(sp => sp.GetRequiredService<DailyObservationService>());
builder.Services.AddSingleton<WishlistDeskService>();
builder.Services.AddMemoryCache();
// Chart transport is read-only and shares the canonical market source with all hosts.
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 4096;
    options.MaximumParallelInvocationsPerClient = 1;
    options.StreamBufferCapacity = 1;
    options.EnableDetailedErrors = false;
});
builder.Services.AddSingleton<TradingFlow.Web.Services.Charts.ChartAccessPolicy>();
builder.Services.AddOptions<TradingFlow.Web.Services.Charts.ChartTransportOptions>().BindConfiguration("ChartTransport")
    .Validate(options => options.MaximumConnectionsPerUser is >= 1 and <= 8,
        "ChartTransport:MaximumConnectionsPerUser must be between 1 and 8.").ValidateOnStart();
builder.Services.AddSingleton<TradingFlow.Web.Services.Charts.ChartTransportLimits>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Charts.ChartHistoryCursor>();
builder.Services.AddPrivatePaperChart(builder.Configuration);
builder.Services.AddSingleton<TradingFlow.Web.Services.Charts.ChartSeriesService>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Charts.IChartSeriesReader>(services =>
    services.GetRequiredService<TradingFlow.Web.Services.Charts.ChartSeriesService>());
builder.Services.AddSingleton<ResearchScreenSources>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.DeskSources>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.IDeskAccountReader, TradingFlow.Web.Services.Desk.DeskAccountReader>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.DeskReadService>();
builder.Services.AddSingleton<TradingFlow.Web.Services.Desk.DeskQuoteViews>();
builder.Services.AddSingleton<TradingEnvironmentService>();
builder.Services.AddSingleton<OperationalStatusService>();
builder.Services.AddSingleton<WorkspaceStatusService>();
builder.Services.AddSingleton<OperationsHealthService>();
builder.Services.AddSingleton<ScreenerSyncService>();
builder.Services.AddSingleton<IScreenerSnapshotSource>(services => services.GetRequiredService<ScreenerSyncService>());
builder.Services.AddSingleton<IPaperRunUniverseSnapshotResolver, PaperRunUniverseSnapshotResolver>();
builder.Services.AddSingleton<ScreenerPresetService>();
builder.Services.AddSingleton<PositionProtectionService>();
builder.Services.AddSingleton<IPositionProtectionReader>(sp => sp.GetRequiredService<PositionProtectionService>());
builder.Services.AddSingleton<IEarningsRepository, SqliteEarningsRepository>();
builder.Services.AddSingleton(EarningsMonitorOptions.Default);
builder.Services.AddSingleton<EarningsAnalyzer>();
builder.Services.AddSingleton<EarningsMarketStateLoader>();
builder.Services.AddSingleton(serviceProvider => new FinvizClient(
    new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
    FinvizOptions.CreateDefault() with
    {
        AuthToken = finvizApiKey
    },
    serviceProvider.GetRequiredService<IRawArchiveWriter>()));
builder.Services.AddSingleton<FinvizSectorDirectory>();
builder.Services.AddSingleton<EarningsMonitor>();
var predictorBaseUrlText = builder.Configuration["MarketPredictor:BaseUrl"]
    ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MARKET_PREDICTOR_URL");
var predictorBaseUri = Uri.TryCreate(predictorBaseUrlText, UriKind.Absolute, out var configuredPredictorUri)
    ? configuredPredictorUri
    : null;
var predictorTimeoutSeconds = ParsePositiveInteger(
    builder.Configuration["MarketPredictor:RequestTimeoutSeconds"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MARKET_PREDICTOR_TIMEOUT_SECONDS"),
    5);
var predictorMaximumAgeMinutes = ParsePositiveInteger(
    builder.Configuration["MarketPredictor:MaximumEvidenceAgeMinutes"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MARKET_PREDICTOR_MAX_AGE_MINUTES"),
    15);
var predictorOptions = new MarketPredictorOptions(
    predictorBaseUri,
    TimeSpan.FromSeconds(predictorTimeoutSeconds),
    TimeSpan.FromMinutes(predictorMaximumAgeMinutes));
builder.Services.AddSingleton(predictorOptions);
builder.Services.AddHttpClient<MarketPredictorHttpClient>(client =>
{
    if (predictorOptions.BaseUri is not null)
    {
        client.BaseAddress = predictorOptions.BaseUri;
    }
    client.Timeout = Timeout.InfiniteTimeSpan;
});
builder.Services.AddSingleton<TradingFlow.Web.Services.Wishlists.StockPulseReceiverService>();

builder.Services.AddSingleton<TradingFlow.Engine.Execution.IBrokerClient>(serviceProvider =>
{
    var credentials = serviceProvider.GetRequiredService<TradingFlow.Web.Services.AlpacaCredentialProvider>();
    var rawArchiveWriter = serviceProvider.GetRequiredService<TradingFlow.Engine.Storage.IRawArchiveWriter>();
    var alpacaOptions = TradingFlow.Alpaca.AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with
    {
        KeyId = credentials.KeyId,
        SecretKey = credentials.SecretKey
    };
    return new TradingFlow.Alpaca.AlpacaBrokerClient(
        new HttpClient(),
        new HttpClient(),
        alpacaOptions,
        rawArchiveWriter);
});

// Read-only asset lookup (the Desk's "Add stock" check) without handing out the order-capable broker interface.
builder.Services.AddSingleton<TradingFlow.Engine.Execution.IAssetTradingEligibilityProvider>(serviceProvider =>
    serviceProvider.GetRequiredService<TradingFlow.Engine.Execution.IBrokerClient>());
builder.Services.AddTransient<TradingFlow.Data.Catalysts.CatalystStreamer>();
builder.Services.AddTransient<SymbolIntelligenceService>();
builder.Services.AddAlpacaQuotes();
builder.Services.AddSingleton<AlpacaManualOrderService>();
builder.Services.AddSingleton<IReviewedOrderBroker>(services => services.GetRequiredService<AlpacaManualOrderService>());
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IManualOrderMarketGateway, AlpacaManualOrderMarketGateway>();
builder.Services.AddSingleton<ManualOrderTicketService>();

var dbPath = Path.Combine(dataRoot, "tradingflow.db");
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
var backupLocalTime = ResolveBackupLocalTime(builder.Configuration["DatabaseBackup:LocalTime"]);
var backupTimeZone = ResolveMarketTimeZone(builder.Configuration["DatabaseBackup:MarketTimeZone"]);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new DatabaseBackupSchedule(backupLocalTime, backupTimeZone));
builder.Services.AddSingleton(serviceProvider => new SqliteDatabaseBackupService(
    dbPath,
    backupRoot,
    serviceProvider.GetRequiredService<IArtifactWriter>(),
    serviceProvider.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<SqliteDatabaseRestoreService>();
builder.Services.AddSingleton<SqliteConnectionDurabilityInterceptor>();
builder.Services.AddDbContextFactory<TradingFlowDbContext>((serviceProvider, options) =>
    options
        .UseSqlite($"Data Source={dbPath}")
        .AddInterceptors(serviceProvider.GetRequiredService<SqliteConnectionDurabilityInterceptor>()));
// Identity needs a scoped context of its own. AddDbContextFactory registers only
// the factory, so the user and role stores get a scoped context built from it
// rather than sharing one across requests.
builder.Services.AddScoped(serviceProvider =>
    serviceProvider.GetRequiredService<IDbContextFactory<TradingFlowDbContext>>().CreateDbContext());
builder.Services.AddSingleton<TradingFlowDatabaseInitializer>();

// Local operator accounts. Every store, page and endpoint in this app already
// assumes Identity - TradingFlowDbContext derives from IdentityDbContext, the
// login page injects SignInManager, and the layout branches on the signed-in
// principal - so this registration is what makes those work rather than a new
// policy. Accounts are provisioned by `users add` on the CLI; there is no
// public registration route.
builder.Services.AddTrustedProxyTransport(builder.Configuration);
builder.Services.AddOperatorAuthentication(uiTestMode, Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_PASSWORD_MIN_LENGTH"),
    secureTransportRequired: !builder.Environment.IsDevelopment());

builder.Services.AddSingleton<TradingFlow.Domain.Locking.ITickerLockService, TradingFlow.Data.Locking.SqliteTickerLockService>();
builder.Services.AddSingleton<IDiscoveryRepository, SqliteDiscoveryRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Market.IMarketStreamLeaseRepository, TradingFlow.Data.Market.SqliteMarketStreamLeaseRepository>();
var marketStateStreamOptions = new AlpacaMarketStateStreamOptions(
    builder.Configuration["TradingFlow:MarketState:ResourceKey"] ?? AlpacaMarketStateStreamOptions.Default.ResourceKey,
    ParsePositiveInteger(
        builder.Configuration["TradingFlow:MarketState:LeaseSeconds"],
        AlpacaMarketStateStreamOptions.Default.LeaseSeconds),
    ParsePositiveInteger(
        builder.Configuration["TradingFlow:MarketState:RenewEverySeconds"],
        AlpacaMarketStateStreamOptions.Default.RenewEverySeconds));
marketStateStreamOptions.Validate();
builder.Services.AddSingleton(marketStateStreamOptions);
var streamingMarketStateOptions = new TradingFlow.Engine.Pipeline.StreamingMarketStateOptions(
    ParsePositiveInteger(
        builder.Configuration["TradingFlow:MarketState:SymbolPipelineCapacity"],
        TradingFlow.Engine.Pipeline.StreamingMarketStateOptions.Default.SymbolPipelineCapacity),
    ParsePositiveInteger(
        builder.Configuration["TradingFlow:MarketState:RevisionAcceptanceMinutes"],
        TradingFlow.Engine.Pipeline.StreamingMarketStateOptions.Default.RevisionAcceptanceMinutes),
    ParsePositiveInteger(
        builder.Configuration["TradingFlow:MarketState:RecoveryLookbackDays"],
        TradingFlow.Engine.Pipeline.StreamingMarketStateOptions.Default.RecoveryLookbackDays),
    TradingFlow.Engine.Pipeline.StreamingMarketStateOptions.Default.DerivedTimeframes,
    ParsePositiveInteger(
        builder.Configuration["TradingFlow:MarketState:ActiveSessionStalenessMinutes"],
        TradingFlow.Engine.Pipeline.StreamingMarketStateOptions.Default.ActiveSessionStalenessMinutes));
streamingMarketStateOptions.Validate();
builder.Services.AddSingleton(streamingMarketStateOptions);
builder.Services.AddSingleton(serviceProvider => new TradingFlow.Engine.Pipeline.StreamingMarketStateProcessor(
    serviceProvider.GetRequiredService<ICandleStore>(),
    new CandleStoreContext("market-state", "shared", "alpaca-sip"),
    streamingMarketStateOptions,
    serviceProvider.GetRequiredService<TimeProvider>(),
    serviceProvider.GetRequiredService<ILogger<TradingFlow.Engine.Pipeline.StreamingMarketStateProcessor>>()));
builder.Services.AddSingleton<TradingFlow.Engine.Pipeline.IMarketStateSnapshotProvider>(serviceProvider =>
    serviceProvider.GetRequiredService<TradingFlow.Engine.Pipeline.StreamingMarketStateProcessor>());
builder.Services.AddSingleton<IAlpacaMarketStateStreamClientFactory, AlpacaMarketStateStreamClientFactory>();
builder.Services.AddSingleton<TradingFlow.Web.Services.LiveQuoteBook>();
builder.Services.AddSingleton<AlpacaMarketStateStreamService>();
builder.Services.AddSingleton<IDiscoverySubscriptionSink>(serviceProvider =>
    serviceProvider.GetRequiredService<AlpacaMarketStateStreamService>());
builder.Services.AddSingleton<TradingFlow.Web.Services.IDisplayQuoteSubscriptions>(serviceProvider =>
    serviceProvider.GetRequiredService<AlpacaMarketStateStreamService>());
builder.Services.AddSingleton<IPaperDiscoverySessionFactory, PaperDiscoverySessionFactory>();
builder.Services.AddSingleton<TradingFlow.Data.Orders.SqliteOrderIntentRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IOrderIntentRepository>(serviceProvider =>
    serviceProvider.GetRequiredService<TradingFlow.Data.Orders.SqliteOrderIntentRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IOrderDispatchRepository>(serviceProvider =>
    serviceProvider.GetRequiredService<TradingFlow.Data.Orders.SqliteOrderIntentRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IOrderEventRepository, TradingFlow.Data.Orders.SqliteOrderEventRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IProtectiveStopReplacementRepository, TradingFlow.Data.Orders.SqliteProtectiveStopReplacementRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IOrderActivityQuery, TradingFlow.Data.Orders.SqliteOrderActivityQuery>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IPositionLedgerRepository, TradingFlow.Data.Orders.SqlitePositionLedgerRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IReconciliationRepository, TradingFlow.Data.Orders.SqliteReconciliationRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.ICandidateRepository, TradingFlow.Data.Orders.SqliteCandidateRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IGateEvaluationRepository, TradingFlow.Data.Orders.SqliteGateEvaluationRepository>();
builder.Services.AddSingleton<CandidateApplicationService>();
builder.Services.AddSingleton<ICandidateQueryService>(serviceProvider =>
    serviceProvider.GetRequiredService<CandidateApplicationService>());
builder.Services.AddSingleton<IDecisionAuditQuery>(serviceProvider =>
    serviceProvider.GetRequiredService<CandidateApplicationService>());
builder.Services.AddSingleton<ICandidateEventStreamService, CandidateEventStreamService>();
builder.Services.AddSingleton<TradingFlow.Engine.Execution.IOrderLifecycleService, TradingFlow.Engine.Execution.OrderLifecycleService>();
builder.Services.AddSingleton<IEntryAdmissionControl, EntryAdmissionControl>();
var productionConfiguration = new ProductionConfigurationLoader();
T ResolveProductionParameter<T>(string name, string environmentVariable) =>
    productionConfiguration.ResolveParameter<T>(
        ProductionProfile.Paper,
        name,
        builder.Configuration[$"TradingFlow:Production:{name}"]
            ?? Environment.GetEnvironmentVariable(environmentVariable));
var expectedBrokerAccountId = builder.Configuration["Alpaca:ExpectedAccountId"]
    ?? builder.Configuration["TradingFlow:Production:expected_account_id"]
    ?? Environment.GetEnvironmentVariable("TRADINGFLOW_EXPECTED_ACCOUNT_ID")
    ?? String.Empty;
if (!uiTestMode && String.IsNullOrWhiteSpace(expectedBrokerAccountId))
{
    throw new InvalidOperationException(
        "Alpaca:ExpectedAccountId or TRADINGFLOW_EXPECTED_ACCOUNT_ID is required before broker runtime can start.");
}
builder.Services.AddSingleton(new BrokerAccountBindingOptions(
    expectedBrokerAccountId,
    enforcementEnabled: !uiTestMode));
builder.Services.AddSingleton<IBrokerAccountBindingService, BrokerAccountBindingService>();
builder.Services.AddSingleton(new EntryGateOptions(
    ResolveProductionParameter<int>("setup_max_age_s", "TRADINGFLOW_SETUP_MAX_AGE_S"),
    ResolveProductionParameter<int>("quote_max_age_ms", "TRADINGFLOW_QUOTE_MAX_AGE_MS"),
    ResolveProductionParameter<decimal>("max_spread_bps", "TRADINGFLOW_MAX_SPREAD_BPS"),
    ResolveProductionParameter<decimal>("max_expected_slippage_bps", "TRADINGFLOW_MAX_EXPECTED_SLIPPAGE_BPS"),
    ResolveProductionParameter<decimal>("max_notional_per_trade_pct", "TRADINGFLOW_MAX_NOTIONAL_PER_TRADE_PCT"),
    ResolveProductionParameter<decimal>("max_gross_exposure_overnight_pct", "TRADINGFLOW_MAX_GROSS_EXPOSURE_OVERNIGHT_PCT"),
    ResolveProductionParameter<int>("max_positions_swing", "TRADINGFLOW_MAX_POSITIONS_SWING"),
    ResolveProductionParameter<decimal>("per_trade_risk_pct_swing", "TRADINGFLOW_PER_TRADE_RISK_PCT_SWING"),
    ResolveProductionParameter<int>("account_snapshot_max_age_s", "TRADINGFLOW_ACCOUNT_SNAPSHOT_MAX_AGE_S")));
builder.Services.AddSingleton(ManualEntryOptions.Parse(
    ResolveProductionParameter<string>("manual_entry_policy", "TRADINGFLOW_MANUAL_ENTRY_POLICY")));
builder.Services.AddSingleton<ISecurityTradingStatusProvider>(serviceProvider =>
    serviceProvider.GetRequiredService<AlpacaMarketStateStreamService>());
builder.Services.AddSingleton<IEntryGateChain, EntryGateChain>();
var accountLossOptions = new TradingFlow.Domain.Execution.AccountLossGuardOptions(
    "alpaca",
    new TradingFlow.Domain.Execution.AccountLossLimits(
        ResolveProductionParameter<decimal>("max_daily_loss_pct", "TRADINGFLOW_MAX_DAILY_LOSS_PCT"),
        ResolveProductionParameter<decimal>("max_weekly_loss_pct", "TRADINGFLOW_MAX_WEEKLY_LOSS_PCT"),
        ResolveProductionParameter<decimal>("max_peak_to_trough_loss_pct", "TRADINGFLOW_MAX_PEAK_TO_TROUGH_LOSS_PCT")),
    TimeSpan.FromSeconds(ResolveProductionParameter<int>("account_snapshot_max_age_s", "TRADINGFLOW_ACCOUNT_SNAPSHOT_MAX_AGE_S")));
builder.Services.AddSingleton(accountLossOptions);
builder.Services.AddSingleton<TradingFlow.Domain.Execution.IAccountLossStateStore, TradingFlow.Data.Orders.SqliteAccountLossStateStore>();
builder.Services.AddSingleton<AccountLossGuard>();
builder.Services.AddSingleton<TradingFlow.Domain.Execution.IAccountLossReviewStore>(serviceProvider =>
    (TradingFlow.Data.Orders.SqliteAccountLossStateStore)serviceProvider.GetRequiredService<TradingFlow.Domain.Execution.IAccountLossStateStore>());
builder.Services.AddSingleton<IAccountLossReviewService, AccountLossReviewService>();
var orderPollIntervalSeconds = productionConfiguration.ResolveParameter<int>(
    ProductionProfile.Paper,
    "order_poll_interval_s",
    builder.Configuration["TradingFlow:Production:order_poll_interval_s"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_ORDER_POLL_INTERVAL_S"));
builder.Services.AddSingleton(new OrderSynchronizationOptions(orderPollIntervalSeconds));
var reconcileIntervalSeconds = productionConfiguration.ResolveParameter<int>(
    ProductionProfile.Paper,
    "reconcile_interval_s",
    builder.Configuration["TradingFlow:Production:reconcile_interval_s"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_RECONCILE_INTERVAL_S"));
var orphanTimeoutSeconds = productionConfiguration.ResolveParameter<int>(
    ProductionProfile.Paper,
    "order_orphan_timeout_s",
    builder.Configuration["TradingFlow:Production:order_orphan_timeout_s"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_ORDER_ORPHAN_TIMEOUT_S"));
var dispatchLeaseSeconds = ResolveProductionParameter<int>(
    "order_dispatch_lease_s",
    "TRADINGFLOW_ORDER_DISPATCH_LEASE_S");
var dispatchRecoveryIntervalSeconds = ResolveProductionParameter<int>(
    "order_dispatch_recovery_interval_s",
    "TRADINGFLOW_ORDER_DISPATCH_RECOVERY_INTERVAL_S");
var dispatchRecoveryParallelism = ResolveProductionParameter<int>(
    "order_dispatch_recovery_parallelism",
    "TRADINGFLOW_ORDER_DISPATCH_RECOVERY_PARALLELISM");
var exitQuoteMaxAgeMilliseconds = ResolveProductionParameter<int>(
    "quote_max_age_ms",
    "TRADINGFLOW_QUOTE_MAX_AGE_MS");
var reconciliationOptions = new AccountReconciliationOptions(
    reconcileIntervalSeconds,
    orphanTimeoutSeconds);
builder.Services.AddSingleton(reconciliationOptions);
builder.Services.AddSingleton(new OrderDispatchOptions(
    dispatchLeaseSeconds,
    orphanTimeoutSeconds,
    dispatchRecoveryIntervalSeconds,
    dispatchRecoveryParallelism));
builder.Services.AddSingleton(new PositionExitExecutionOptions(exitQuoteMaxAgeMilliseconds));
builder.Services.AddSingleton(new PartialFillExecutionOptions(
    ResolveProductionParameter<decimal>("min_fill_ratio", "TRADINGFLOW_MIN_FILL_RATIO"),
    allowExtendedHoursTrading: ResolveProductionParameter<bool>(
        "allow_extended_hours_trading",
        "TRADINGFLOW_ALLOW_EXTENDED_HOURS_TRADING"),
    swingEntryWindowEnd: ResolveProductionParameter<ProductionTimeWindow>(
        "swga_entry_window",
        "TRADINGFLOW_SWGA_ENTRY_WINDOW").End));
var backstopAtrMultiple = productionConfiguration.ResolveParameter<decimal>(
    ProductionProfile.Paper,
    "backstop_atr_mult",
    builder.Configuration["TradingFlow:Production:backstop_atr_mult"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_BACKSTOP_ATR_MULT"));
builder.Services.AddSingleton(new ProtectiveOrderOptions(
    backstopAtrMultiple,
    orphanTimeoutSeconds));
var shutdownFlattenSwing = ResolveProductionParameter<bool>(
    "shutdown_flatten_swing",
    "TRADINGFLOW_SHUTDOWN_FLATTEN_SWING");
var allowExtendedHoursTrading = ResolveProductionParameter<bool>(
    "allow_extended_hours_trading",
    "TRADINGFLOW_ALLOW_EXTENDED_HOURS_TRADING");
builder.Services.AddSingleton(new ExecutionShutdownOptions(
    shutdownFlattenSwing,
    allowExtendedHoursTrading,
    ResolveProductionParameter<int>("shutdown_timeout_s", "TRADINGFLOW_SHUTDOWN_TIMEOUT_S"),
    ResolveProductionParameter<int>("shutdown_exit_fill_confirmation_s", "TRADINGFLOW_SHUTDOWN_EXIT_FILL_CONFIRMATION_S"),
    ResolveProductionParameter<int>("shutdown_exit_fill_poll_ms", "TRADINGFLOW_SHUTDOWN_EXIT_FILL_POLL_MS"),
    ResolveProductionParameter<int>("shutdown_flat_confirmation_observations", "TRADINGFLOW_SHUTDOWN_FLAT_CONFIRMATION_OBSERVATIONS"),
    ResolveProductionParameter<int>("shutdown_protection_restoration_timeout_s", "TRADINGFLOW_SHUTDOWN_PROTECTION_RESTORATION_TIMEOUT_S"),
    ResolveProductionParameter<int>("shutdown_journal_flush_timeout_s", "TRADINGFLOW_SHUTDOWN_JOURNAL_FLUSH_TIMEOUT_S"),
    ResolveProductionParameter<int>("shutdown_journal_flush_retry_ms", "TRADINGFLOW_SHUTDOWN_JOURNAL_FLUSH_RETRY_MS")));
builder.Services.AddSingleton<IBrokerMutationCoordinator, BrokerMutationCoordinator>();
builder.Services.AddSingleton<IExecutionJournalFlushService, TradingFlow.Data.Orders.SqliteExecutionJournalFlushService>();
builder.Services.AddSingleton<IExecutionShutdownCoordinator, ExecutionShutdownCoordinator>();
var allowMultiStrategySameSymbol = productionConfiguration.ResolveParameter<bool>(
    ProductionProfile.Paper,
    "allow_multi_strategy_same_symbol",
    builder.Configuration["TradingFlow:Production:allow_multi_strategy_same_symbol"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_ALLOW_MULTI_STRATEGY_SAME_SYMBOL"));
builder.Services.AddSingleton(new PositionConflictOptions(allowMultiStrategySameSymbol));
builder.Services.AddSingleton<IPositionConflictGuard, PositionConflictGuard>();
builder.Services.AddSingleton<TradingFlow.Engine.Indicators.IndicatorEngine>();
builder.Services.AddSingleton(serviceProvider => new Lazy<IMarketDataProvider>(() =>
{
    // Share the host's durable raw archive so lazy market responses survive cache cleanup.
    var credentials = serviceProvider.GetRequiredService<AlpacaCredentialProvider>();
    var options = TradingFlow.Alpaca.AlpacaOptions.Create(ProductionProfile.Paper) with
    {
        KeyId = credentials.KeyId,
        SecretKey = credentials.SecretKey
    };
    return new TradingFlow.Alpaca.AlpacaMarketDataProvider(
        new HttpClient(),
        options,
        serviceProvider.GetRequiredService<IRawArchiveWriter>(),
        serviceProvider.GetRequiredService<ILogger<TradingFlow.Alpaca.AlpacaMarketDataProvider>>());
}));
var synchronizationStartedAt = DateTimeOffset.UtcNow;
var synchronizationRunContext = ExecutionRunContextFactory.Create(
    Guid.NewGuid(),
    "paper",
    new
    {
        orderPollIntervalSeconds,
        reconcileIntervalSeconds,
        orphanTimeoutSeconds,
        accountLossOptions
    },
    synchronizationStartedAt);
builder.Services.AddSingleton(new ReconciliationRunContext(new TradingFlow.Domain.Persistence.ProductionRun
{
    RunId = synchronizationRunContext.RunId,
    Profile = synchronizationRunContext.Profile,
    Status = "running",
    StartedAtUtc = synchronizationRunContext.StartedAtUtc,
    ConfigHash = synchronizationRunContext.ConfigHash,
    CodeVersion = synchronizationRunContext.CodeVersion
}));
builder.Services.AddSingleton<IProtectiveOrderInvariantService, ProtectiveOrderInvariantService>();
builder.Services.AddSingleton<IAccountReconciliationService, AccountReconciliationService>();
builder.Services.AddSingleton<IOrderSynchronizationCoordinator, OrderSynchronizationCoordinator>();
builder.Services.AddSingleton<IOrderDispatchService, OrderDispatchService>();
builder.Services.AddSingleton<IOrderSubmissionService, OrderSubmissionService>();
builder.Services.AddSingleton<IOrderCommandService>(serviceProvider =>
    serviceProvider.GetRequiredService<IOrderSubmissionService>());
builder.Services.AddTradingFlowRuntimeHostedServices(new RuntimeHostedServiceOptions(
    Enabled: runtimeEnabled,
    EnableEarningsMonitor: !String.IsNullOrWhiteSpace(finvizApiKey),
    EnableMarketFeeds: marketFeedsEnabled,
    EnableStrategyAssessments: !uiTestMode,
    MutationPause: runtimePaused,
    EnableChartAcceptance: chartAcceptanceEnabled));
builder.Services.AddFinvizScreenCapture(new TradingFlow.Web.Services.ScreenCaptures.FinvizScreenCaptureOptions(
    finvizCaptureRequested, marketFeedsEnabled, !String.IsNullOrWhiteSpace(finvizApiKey), uiTestMode));
// Sealed daily options readings (vix-and-options-plan.md step 4): off unless the host asks for them.
builder.Services.AddOptionsDailyCollection(new OptionsDailyCollectionOptions(
    String.Equals(Environment.GetEnvironmentVariable("TRADINGFLOW_ENABLE_OPTIONS_DAILY"), "true", StringComparison.OrdinalIgnoreCase),
    marketFeedsEnabled,
    new AlpacaCredentialProvider(builder.Configuration).IsConfigured,
    uiTestMode,
    builder.Configuration["OptionsDaily:ScreenName"] ?? Environment.GetEnvironmentVariable("TRADINGFLOW_OPTIONS_DAILY_SCREEN"),
    new TimeOnly(16, 30),
    new TimeOnly(20, 0)));
builder.Services.AddSingleton<TradingFlow.Domain.Audit.IDecisionAuditRepository, TradingFlow.Data.Audit.SqliteDecisionAuditRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.ICandidateAuditEvidenceRepository, TradingFlow.Data.Orders.SqliteCandidateAuditEvidenceRepository>();
builder.Services.AddSingleton<TradingFlow.Data.Application.SqliteApplicationWorkflowRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IUniversePreviewRepository>(services =>
    services.GetRequiredService<TradingFlow.Data.Application.SqliteApplicationWorkflowRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IApplicationEventRepository>(services =>
    services.GetRequiredService<TradingFlow.Data.Application.SqliteApplicationWorkflowRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IOrderPreviewRepository>(services =>
    services.GetRequiredService<TradingFlow.Data.Application.SqliteApplicationWorkflowRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Preparation.IPreparationRepository, TradingFlow.Data.Preparation.SqlitePreparationRepository>();
builder.Services.AddSingleton<TradingFlow.Application.Preparation.IPreparationCalendar, PreparationCalendarAdapter>();
builder.Services.AddSingleton<TradingFlow.Application.Preparation.IPreparationAuthorization, PreparationAuthorization>();
builder.Services.AddSingleton<TradingFlow.Application.Preparation.IPreparationEvidence, PreparationEvidenceAdapter>();
builder.Services.AddSingleton<TradingFlow.Application.Preparation.PreparationService>();
builder.Services.AddSingleton<TradingFlow.Application.Jobs.IDurableJobHandler>(sp => sp.GetRequiredService<TradingFlow.Application.Preparation.PreparationService>());
builder.Services.AddSingleton<TradingFlow.Application.Candidates.IUniverseSourceResolver, UniverseSourceResolver>();
builder.Services.AddSingleton<TradingFlow.Application.Candidates.IStrategyIdentityResolver, StrategyIdentityResolver>();
builder.Services.AddSingleton<TradingFlow.Application.Candidates.IUniverseDiscoveryService, TradingFlow.Application.Candidates.UniverseDiscoveryService>();
builder.Services.AddSingleton<TradingFlow.Application.Candidates.ICandidateWorkflow, TradingFlow.Application.Candidates.CandidateWorkflowService>();
builder.Services.AddSingleton<IOrderWorkflowService, OrderWorkflowService>();
builder.Services.AddSingleton<OrderReplacementReviewService>();
builder.Services.AddSingleton<IAuditEquityReader, AuditEquityReader>();
builder.Services.AddSingleton<IAuditWorkflowReader, AuditWorkflowReader>();
builder.Services.AddSingleton<TradingFlow.Data.Jobs.SqliteJobRepository>();
builder.Services.AddSingleton<TradingFlow.Domain.Jobs.IJobRepository>(services =>
    services.GetRequiredService<TradingFlow.Data.Jobs.SqliteJobRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Jobs.IDurableJobRepository>(services =>
    services.GetRequiredService<TradingFlow.Data.Jobs.SqliteJobRepository>());
builder.Services.AddSingleton<TradingFlow.Domain.Persistence.IPaperRunLifecycleRepository>(services =>
    services.GetRequiredService<TradingFlow.Data.Jobs.SqliteJobRepository>());
builder.Services.AddSingleton<IReadOnlyDictionary<string, TradingFlow.Application.Jobs.DurableJobWorkerOptions>>(services =>
{
    var backtests = services.GetRequiredService<BacktestJobServiceOptions>();
    return new Dictionary<string, TradingFlow.Application.Jobs.DurableJobWorkerOptions>(StringComparer.OrdinalIgnoreCase)
    {
        ["preparation"] = TradingFlow.Application.Jobs.DurableJobWorkerOptions.Default,
        [TradingFlow.Web.Services.Desk.CurrentStockStrategyAssessmentService.Type] = TradingFlow.Application.Jobs.DurableJobWorkerOptions.Default with
        {
            MaximumPendingJobs = services.GetRequiredService<PaperJobServiceOptions>().MaximumPendingJobs,
            MaximumConcurrentWorkers = services.GetRequiredService<PaperJobServiceOptions>().MaximumConcurrentJobs,
            ProjectionRefreshInterval = services.GetRequiredService<PaperJobServiceOptions>().SnapshotInterval
        },
        ["backtest"] = TradingFlow.Application.Jobs.DurableJobWorkerOptions.Default with
        {
            MaximumPendingJobs = backtests.MaximumPendingJobs,
            MaximumConcurrentWorkers = backtests.MaxConcurrentJobs,
            ProjectionRefreshInterval = backtests.SnapshotInterval
        },
        ["optimization"] = TradingFlow.Application.Jobs.DurableJobWorkerOptions.Default with
        {
            MaximumPendingJobs = services.GetRequiredService<OptimizationJobServiceOptions>().MaximumPendingJobs,
            MaximumConcurrentWorkers = services.GetRequiredService<OptimizationJobServiceOptions>().MaximumConcurrentJobs,
            ProjectionRefreshInterval = services.GetRequiredService<OptimizationJobServiceOptions>().SnapshotInterval
        },
        ["paper"] = TradingFlow.Application.Jobs.DurableJobWorkerOptions.Default with
        {
            MaximumPendingJobs = services.GetRequiredService<PaperJobServiceOptions>().MaximumPendingJobs,
            MaximumConcurrentWorkers = services.GetRequiredService<PaperJobServiceOptions>().MaximumConcurrentJobs,
            ProjectionRefreshInterval = services.GetRequiredService<PaperJobServiceOptions>().SnapshotInterval
        },
        [ResearchEvidenceJobService.Type] = TradingFlow.Application.Jobs.DurableJobWorkerOptions.Default with
        {
            MaximumPendingJobs = 8,
            MaximumConcurrentWorkers = 1,
            ProjectionRefreshInterval = TimeSpan.FromSeconds(1)
        }
    };
});
// Keep historical research and explicit stock checks usable while trading is paused; UI tests start no jobs.
builder.Services.AddSingleton(new DurableJobHostOptions(TimeSpan.FromSeconds(ParsePositiveInteger(
    builder.Configuration["DurableJobs:ShutdownDrainSeconds"]
        ?? Environment.GetEnvironmentVariable("TRADINGFLOW_DURABLE_JOB_SHUTDOWN_DRAIN_S"),
    (int)DurableJobHostOptions.Default.ShutdownDrainTimeout.TotalSeconds)),
    AllowedJobTypes: runtimeEnabled ? null : new HashSet<string>(uiTestMode ? [] :
        [TradingFlow.Web.Services.Desk.CurrentStockStrategyAssessmentService.Type, "backtest", ResearchEvidenceJobService.Type], StringComparer.Ordinal),
    ExternalBacktestWorker: builder.Configuration.GetValue<bool>("DurableJobs:ExternalBacktestWorker")));

var app = builder.Build();
// A supervised one-shot worker uses ordinary research admission and never starts HTTP, migrations or broker services.
if (GuardedBacktestJobCommand.SelectJob(args) is { } selectedBacktest)
{
    await using (app)
        Environment.ExitCode = await GuardedBacktestJobCommand.RunAsync(app.Services, selectedBacktest);
    return;
}
// Reject an incomplete production host before starting workers; report missing names without exposing secrets.
if (app.Environment.IsProduction() && !uiTestMode)
    app.Services.GetRequiredService<AlpacaCredentialProvider>().RequireProductionConfiguration();
app.UseTrustedProxyTransport(app.Environment);

var apiProfilerLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TradingFlow.ApiProfiler");
// Failed provider requests are warnings and slow ones (5 seconds or more) information; ordinary successful
// requests go to Debug, which is off by default. The earnings monitor alone makes about 190 requests a minute,
// so logging each success wrote roughly 200 MB a day. The last 100 timings per service stay in memory either way.
TradingFlow.Domain.Logging.ApiProfiler.ConfigureMetricSink(metric =>
{
    var level = !metric.IsSuccess ? LogLevel.Warning
        : metric.DurationMs >= 5000 ? LogLevel.Information
        : LogLevel.Debug;
    apiProfilerLogger.Log(
        level,
        "External API request {Service} {Method} {Endpoint} completed in {DurationMs} ms with success={IsSuccess}. Error={ErrorMessage}",
        metric.Service,
        metric.Method,
        metric.Endpoint,
        Math.Round(metric.DurationMs, 2),
        metric.IsSuccess,
        metric.ErrorMessage);
});

using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TradingFlowDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();
    await scope.ServiceProvider.GetRequiredService<TradingFlowDatabaseInitializer>().InitializeAsync(db);
}

// `dotnet run --project src/TradingFlow.Web users add --username <name> [--admin]`
// creates the first local account and exits without starting the server. It runs
// after the schema is initialised and needs an interactive terminal so the
// password never reaches command history.
if (await LocalUserProvisioningCommand.TryExecuteAsync(args, app.Services))
{
    return;
}

// UI test mode seeds one operator account into the isolated test database so the
// browser suite signs in through the real login form rather than bypassing
// authorisation. Testing the authenticated screens by disabling authentication
// would test a shell the operator never sees.
//
// This runs only under TRADINGFLOW_UI_TEST_MODE, which also points the data root
// at .tmp/ui-tests. It cannot touch a real journal.
if (uiTestMode)
{
    var testUserName = Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_USER") ?? "ui-operator";
    var testPassword = Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_PASSWORD")
        ?? "Ui-Test-Operator-1!";
    using var seedScope = app.Services.CreateScope();
    var userManager = seedScope.ServiceProvider.GetRequiredService<UserManager<TradingFlowUser>>();
    if (await userManager.FindByNameAsync(testUserName) is null)
    {
        var seeded = new TradingFlowUser
        {
            Id = Guid.NewGuid(),
            UserName = testUserName,
            DisplayName = "UI test operator",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        var seedResult = await userManager.CreateAsync(seeded, testPassword);
        if (!seedResult.Succeeded)
        {
            throw new InvalidOperationException(
                "The UI test operator could not be seeded: " +
                String.Join("; ", seedResult.Errors.Select(error => error.Description)));
        }
    }

    // A second, administrator test login covers the operator-override screens real administrators use.
    var testAdminName = Environment.GetEnvironmentVariable("TRADINGFLOW_UI_TEST_ADMIN") ?? "ui-admin";
    if (await userManager.FindByNameAsync(testAdminName) is null)
    {
        var roleManager = seedScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        if (!await roleManager.RoleExistsAsync(TradingFlowRoles.Administrator))
        {
            await roleManager.CreateAsync(new IdentityRole<Guid>(TradingFlowRoles.Administrator));
        }

        var admin = new TradingFlowUser
        {
            Id = Guid.NewGuid(),
            UserName = testAdminName,
            DisplayName = "UI test administrator",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        var adminResult = await userManager.CreateAsync(admin, testPassword);
        if (adminResult.Succeeded) adminResult = await userManager.AddToRoleAsync(admin, TradingFlowRoles.Administrator);
        if (!adminResult.Succeeded)
        {
            throw new InvalidOperationException(
                "The UI test administrator could not be seeded: " +
                String.Join("; ", adminResult.Errors.Select(error => error.Description)));
        }
    }
}

if (runtimeEnabled)
{
    // Resolve before any resumable job starts so entry submission is fail-closed until
    // the account stream and initial REST cross-check have both completed.
    _ = app.Services.GetRequiredService<IOrderSynchronizationCoordinator>();
    _ = app.Services.GetRequiredService<IAccountReconciliationService>();

    app.Services.GetRequiredService<MobileAutomationService>().InitializeAsync().GetAwaiter().GetResult();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseStaticFiles();
app.UseRouting();
// Order matters: routing selects the endpoint, authentication establishes who is
// asking, authorization then reads that endpoint's requirements. Placed before
// UseRouting these two run without an endpoint and enforce nothing.
app.UsePrivatePaperChartNoStore();
app.UseAuthentication();
app.UseAuthorization();
app.UseApiMutationSecurity();
app.UseChartOriginGuard();
app.Use(async (context, next) => {
    if (runtimePaused && (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method)) &&
        (context.Request.Path.StartsWithSegments("/api/v1/orders") || context.Request.Path.StartsWithSegments("/api/v1/positions") ||
         context.Request.Path.StartsWithSegments("/api/v1/paper") || context.Request.Path.StartsWithSegments("/api/v1/paper-runs") ||
         context.Request.Path.StartsWithSegments("/api/v1/automation") || context.Request.Path.StartsWithSegments("/api/v1/runs") ||
         context.Request.Path.StartsWithSegments("/Orders") || context.Request.Path.StartsWithSegments("/RunningTrades") ||
         context.Request.Path.StartsWithSegments("/Paper") || context.Request.Path.StartsWithSegments("/PaperJob") ||
         context.Request.Path.StartsWithSegments("/api/operations/account-loss") || context.Request.Path.StartsWithSegments("/AccountLossReview"))) {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "Runtime is paused; run starts and broker actions are disabled." });
        return;
    }
    await next(context);
});
app.MapRazorPages();
app.MapGet("/api/finviz-screen-capture/status", (
    TradingFlow.Web.Services.ScreenCaptures.FinvizScreenCaptureStatusReader reader,
    CancellationToken token) => reader.ReadAsync(token)).RequireAuthorization();
app.MapTradingFlowAuthApi();
app.MapTradingFlowApiV1();
app.MapDeskEndpoints();
app.MapChartEndpoints();
app.MapChartAcceptance();
app.MapPrivatePaperChart();
app.MapAccountLossReviewEndpoints();
app.MapTradingFlowEarningsApi();
// Health probes stay open: a readiness check that needs a session cannot tell a
// load balancer or a container runtime whether the process is alive. Neither
// reveals operator data.
app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "TradingFlow.Web" }))
    .AllowAnonymous();
app.MapGet("/health/trading-readiness", (
    IOrderSynchronizationCoordinator synchronization,
    IAccountReconciliationService reconciliation,
    IOrderDispatchRecoveryHealth dispatchRecovery,
    IEntryAdmissionControl admission) =>
{
    var synchronizationHealth = synchronization.GetHealth();
    var dispatchRecoveryHealth = dispatchRecovery.GetHealth();
    var admissionSnapshot = admission.GetSnapshot();
    var ready = admissionSnapshot.EntriesAllowed &&
        dispatchRecoveryHealth.InitialCycleCompleted &&
        dispatchRecoveryHealth.Healthy;
    var response = new
    {
        status = ready ? "ready" : "blocked",
        entriesAllowed = admissionSnapshot.EntriesAllowed,
        orderSynchronization = synchronizationHealth,
        orderDispatchRecovery = dispatchRecoveryHealth,
        accountReconciliation = reconciliation.GetHealth(),
        blocks = admissionSnapshot.Blocks
    };
    return ready
        ? Results.Ok(response)
        : Results.Json(response, statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();
app.MapGet("/api/profiler/alpaca", () => Results.Ok(TradingFlow.Domain.Logging.ApiProfiler.GetSummary("Alpaca")));
app.MapPost("/api/operations/reconciliations/{reconciliationId:guid}/ack", async (
    Guid reconciliationId,
    ReconciliationAcknowledgementRequest request,
    IAccountReconciliationService reconciliation,
    CancellationToken cancellationToken) =>
{
    await reconciliation.AcknowledgeAsync(
        reconciliationId,
        request.Actor,
        request.Reason,
        cancellationToken);
    return Results.Ok(reconciliation.GetHealth());
});
app.MapGet("/api/v1/wishlists/{wishlistId:guid}/quotes/stream", async (
    Guid wishlistId,
    IWishlistRepository wishlists,
    AlpacaQuoteService quoteService,
    ConfigCatalogService catalog,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var wishlist = await wishlists.GetByIdAsync(wishlistId, cancellationToken);
    if (wishlist is null)
    {
        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var tickers = wishlist.Items
        .Where(item => item.Active)
        .Select(item => item.Ticker)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    await WriteQuoteStreamAsync(tickers, quoteService, ResolveDefaultQuoteFeed(catalog), httpContext, cancellationToken);
}).RequireAuthorization();
app.MapGet("/api/v1/wishlists/{wishlistId:guid}/activity/stream", async (
    Guid wishlistId,
    IWishlistRepository wishlists,
    NewsFeedService newsFeed,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var wishlist = await wishlists.GetByIdAsync(wishlistId, cancellationToken);
    if (wishlist is null)
    {
        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var tickerSet = wishlist.Items
        .Where(item => item.Active)
        .Select(item => item.Ticker.Trim().ToUpperInvariant())
        .Where(ticker => ticker.Length > 0)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    await WriteActivityStreamAsync(wishlistId, tickerSet, wishlists, newsFeed, httpContext, cancellationToken);
}).RequireAuthorization();
// The desk's universe is not always one wishlist - it can be every wishlist plus
// held positions, or a screener result - so the desk streams by the exact symbol
// set it rendered. Same payloads as the wishlist streams above.
app.MapGet("/api/v1/desk/quotes/stream", async (
    string? tickers,
    AlpacaQuoteService quoteService,
    ConfigCatalogService catalog,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var tickerSet = DeskStreamTickers.Parse(tickers);
    if (tickerSet.Count == 0)
    {
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    await WriteQuoteStreamAsync(tickerSet.ToArray(), quoteService, ResolveDefaultQuoteFeed(catalog), httpContext, cancellationToken);
}).RequireAuthorization();
app.MapGet("/api/v1/desk/activity/stream", async (
    string? tickers,
    IWishlistRepository wishlists,
    NewsFeedService newsFeed,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var tickerSet = DeskStreamTickers.Parse(tickers);
    if (tickerSet.Count == 0)
    {
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    await WriteActivityStreamAsync(null, tickerSet, wishlists, newsFeed, httpContext, cancellationToken);
}).RequireAuthorization();
app.Run();

static string ResolveRepositoryRoot(string contentRoot)
{
    var directory = new DirectoryInfo(contentRoot);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TradingFlow.slnx")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? contentRoot;
}

static string ResolveRootFromEnvironment(string variableName, string fallback)
{
    var value = Environment.GetEnvironmentVariable(variableName);
    return String.IsNullOrWhiteSpace(value)
        ? Path.GetFullPath(fallback)
        : Path.GetFullPath(value);
}

static TimeOnly ResolveBackupLocalTime(string? value)
{
    const string fallback = "20:30";
    var configured = String.IsNullOrWhiteSpace(value) ? fallback : value;
    if (!TimeOnly.TryParseExact(
            configured,
            "HH:mm",
            CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var localTime))
    {
        throw new InvalidOperationException(
            $"DatabaseBackup:LocalTime must use 24-hour HH:mm format; received '{configured}'.");
    }

    return localTime;
}

static TimeZoneInfo ResolveMarketTimeZone(string? value)
{
    var configured = String.IsNullOrWhiteSpace(value) ? "America/New_York" : value;
    var candidates = configured.Equals("America/New_York", StringComparison.OrdinalIgnoreCase)
        || configured.Equals("Eastern Standard Time", StringComparison.OrdinalIgnoreCase)
        ? new[] { configured, "America/New_York", "Eastern Standard Time" }.Distinct()
        : [configured];
    foreach (var candidate in candidates)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(candidate);
        }
        catch (TimeZoneNotFoundException)
        {
        }
        catch (InvalidTimeZoneException)
        {
        }
    }

    throw new InvalidOperationException(
        $"DatabaseBackup:MarketTimeZone '{configured}' could not be resolved on this host.");
}

static string ResolveWebContentRoot(string currentDirectory)
{
    if (File.Exists(Path.Combine(currentDirectory, "TradingFlow.Web.csproj")) &&
        Directory.Exists(Path.Combine(currentDirectory, "wwwroot")))
    {
        return currentDirectory;
    }

    var nestedWebRoot = Path.Combine(currentDirectory, "src", "TradingFlow.Web");
    if (File.Exists(Path.Combine(nestedWebRoot, "TradingFlow.Web.csproj")) &&
        Directory.Exists(Path.Combine(nestedWebRoot, "wwwroot")))
    {
        return nestedWebRoot;
    }

    return currentDirectory;
}

// Honors an explicit ASPNETCORE_WEBROOT override so published hosts serve matched bin\wwwroot assets alongside compiled Razor DLLs.
static string ResolveWebRootPath(string webContentRoot, string? configuredWebRoot)
{
    return String.IsNullOrWhiteSpace(configuredWebRoot)
        ? Path.Combine(webContentRoot, "wwwroot")
        : configuredWebRoot.Trim();
}


static async Task<IReadOnlyDictionary<string, AlpacaLatestQuote>> GetLiveQuotesWithExtendedFallbackAsync(
    AlpacaQuoteService quoteService,
    IReadOnlyCollection<string> tickers,
    string feed,
    CancellationToken cancellationToken) =>
    feed.Equals("sip", StringComparison.OrdinalIgnoreCase)
        ? await quoteService.GetNewestQuotesAsync(tickers, cancellationToken)
        : await quoteService.GetLatestQuotesAsync(tickers, feed, cancellationToken);

static string ResolveDefaultQuoteFeed(ConfigCatalogService catalog) => catalog.DefaultQuoteFeed();

static void PrepareEventStream(HttpContext httpContext)
{
    httpContext.Response.Headers.CacheControl = "no-cache";
    httpContext.Response.Headers.Connection = "keep-alive";
    httpContext.Response.Headers["X-Accel-Buffering"] = "no";
    httpContext.Response.ContentType = "text/event-stream";
}

static async Task WriteQuoteStreamAsync(
    IReadOnlyList<string> tickers,
    AlpacaQuoteService quoteService,
    string feed,
    HttpContext httpContext,
    CancellationToken cancellationToken)
{
    PrepareEventStream(httpContext);
    // The streamed symbols join the shared Alpaca SIP connection for as long as this view is open.
    var subscriptions = httpContext.RequestServices.GetRequiredService<TradingFlow.Web.Services.IDisplayQuoteSubscriptions>();
    var streamed = httpContext.RequestServices.GetRequiredService<TradingFlow.Web.Services.LiveQuoteBook>();
    var scope = Guid.NewGuid();
    await subscriptions.ReplaceDisplayQuotesAsync(scope, tickers, cancellationToken);
    try
    {
        IReadOnlyDictionary<string, AlpacaLatestQuote> quotes = new Dictionary<string, AlpacaLatestQuote>(StringComparer.OrdinalIgnoreCase);
        for (var tick = 0; !cancellationToken.IsCancellationRequested; tick++)
        {
            // Every second from the stream; every fifth second the shared service also fills,
            // over REST, only the symbols the stream has not quoted.
            quotes = tick % 5 == 0
                ? await GetLiveQuotesWithExtendedFallbackAsync(quoteService, tickers, feed, cancellationToken)
                : quotes.Values.Select(quote => streamed.Newest(quote.Ticker, quote)!)
                    .ToDictionary(quote => quote.Ticker, StringComparer.OrdinalIgnoreCase);
            await WriteQuotesEventAsync(quotes, httpContext, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }
    finally
    {
        await subscriptions.RemoveDisplayQuotesAsync(scope, CancellationToken.None);
    }
}

static async Task WriteQuotesEventAsync(
    IReadOnlyDictionary<string, AlpacaLatestQuote> quotes,
    HttpContext httpContext,
    CancellationToken cancellationToken)
{
    var payload = quotes.Values
        .OrderBy(quote => quote.Ticker)
        .Select(quote => new
        {
            ticker = quote.Ticker,
            bidPrice = quote.BidPrice,
            askPrice = quote.AskPrice,
            midPrice = quote.MidPrice,
            bidText = quote.DisplayBid,
            askText = quote.DisplayAsk,
            midText = quote.DisplayPrice,
            buyCaption = quote.BuyCaption,
            sellCaption = quote.SellCaption,
            timestamp = quote.Timestamp
        });

    await httpContext.Response.WriteAsync("event: quotes\n", cancellationToken);
    await httpContext.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload)}\n\n", cancellationToken);
    await httpContext.Response.Body.FlushAsync(cancellationToken);
}

// Signals are read for the one wishlist when there is one, otherwise across all
// lists; either way only the streamed symbols reach the client.
static async Task WriteActivityStreamAsync(
    Guid? wishlistId,
    IReadOnlySet<string> tickerSet,
    IWishlistRepository wishlists,
    NewsFeedService newsFeed,
    HttpContext httpContext,
    CancellationToken cancellationToken)
{
    PrepareEventStream(httpContext);
    while (!cancellationToken.IsCancellationRequested)
    {
        var signalSince = DateTimeOffset.UtcNow.AddMinutes(-20);
        var newsSince = DateTimeOffset.UtcNow.AddHours(-4);
        var signals = (await wishlists.GetSignalsAsync(wishlistId, null, signalSince, wishlistId is null ? 200 : 30, cancellationToken))
            .Where(signal => tickerSet.Contains(signal.Ticker))
            .Take(30)
            .Select(signal => new
            {
                id = signal.Id,
                ticker = signal.Ticker,
                signalType = signal.SignalType,
                reason = signal.Reason,
                detectedAt = signal.DetectedAtUtc,
                detectedAtText = signal.DetectedAtUtc.ToLocalTime().ToString("dd/MM HH:mm")
            });
        var rollingNews = await newsFeed.GetRollingAsync(4, null, cancellationToken);
        var news = rollingNews.Items
            .Where(item => SplitTickerDisplay(item.Ticker).Any(tickerSet.Contains))
            .Where(item => item.Timestamp >= newsSince)
            .OrderByDescending(item => item.Timestamp)
            .Take(80)
            .Select(item => new
            {
                ticker = item.Ticker,
                headline = item.Headline,
                summary = item.Summary,
                provider = item.Provider,
                source = item.Source,
                url = item.Url,
                timestamp = item.Timestamp,
                timestampText = item.Timestamp.ToLocalTime().ToString("dd/MM HH:mm")
            });

        await httpContext.Response.WriteAsync("event: activity\n", cancellationToken);
        await httpContext.Response.WriteAsync($"data: {JsonSerializer.Serialize(new { signals, news })}\n\n", cancellationToken);
        await httpContext.Response.Body.FlushAsync(cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
    }
}

static IEnumerable<string> SplitTickerDisplay(string tickerDisplay)
{
    return tickerDisplay
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(ticker => ticker.Trim().ToUpperInvariant())
        .Where(ticker => ticker.Length > 0);
}

static int ParsePositiveInteger(string? value, int defaultValue)
{
    return Int32.TryParse(value, out var parsed) && parsed > 0 ? parsed : defaultValue;
}

static int ParseNonNegativeInteger(string? value, int defaultValue)
{
    return Int32.TryParse(value, out var parsed) && parsed >= 0 ? parsed : defaultValue;
}
