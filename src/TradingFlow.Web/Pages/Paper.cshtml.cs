using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using TradingFlow.Domain.Strategies;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Web.Models;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Pages;

public sealed class PaperModel : PageModel
{
    private readonly ConfigCatalogService catalog;
    private readonly PaperEnvironmentService paperEnvironment;
    private readonly RunConfigWriter configWriter;
    private readonly PaperJobService paperJobs;
    private readonly IWishlistRepository wishlistRepository;
    private readonly ScreenerPresetService screenerPresets;
    private readonly IPaperRunUniverseSnapshotResolver universeSnapshots;
    private readonly StrategyCatalogViewService? strategyCatalogView;
    private readonly ExperimentSleeveReadService? experimentSleeves;
    private readonly TradingFlow.Web.Services.ScreenCaptures.AfterCloseStrategyScreenService? afterCloseScreen;
    private readonly CohortPaperHostedService? cohortPaperService;
    private readonly CohortPaperOptions? cohortPaperOptions;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<PaperModel> logger;

    public PaperModel(
        ConfigCatalogService catalog,
        PaperEnvironmentService paperEnvironment,
        RunConfigWriter configWriter,
        PaperJobService paperJobs,
        IWishlistRepository wishlistRepository,
        ScreenerPresetService screenerPresets,
        IPaperRunUniverseSnapshotResolver universeSnapshots,
        ILogger<PaperModel> logger,
        StrategyCatalogViewService? strategyCatalogView = null,
        ExperimentSleeveReadService? experimentSleeves = null,
        TradingFlow.Web.Services.ScreenCaptures.AfterCloseStrategyScreenService? afterCloseScreen = null,
        TimeProvider? timeProvider = null,
        CohortPaperHostedService? cohortPaperService = null,
        CohortPaperOptions? cohortPaperOptions = null)
    {
        this.catalog = catalog;
        this.paperEnvironment = paperEnvironment;
        this.configWriter = configWriter;
        this.paperJobs = paperJobs;
        this.wishlistRepository = wishlistRepository;
        this.screenerPresets = screenerPresets;
        this.universeSnapshots = universeSnapshots;
        this.logger = logger;
        this.strategyCatalogView = strategyCatalogView;
        this.experimentSleeves = experimentSleeves;
        this.afterCloseScreen = afterCloseScreen;
        this.cohortPaperService = cohortPaperService;
        this.cohortPaperOptions = cohortPaperOptions;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    [BindProperty] public string ConfigPath { get; set; } = String.Empty;
    [BindProperty] public string SelectedStrategyPath { get; set; } = String.Empty;
    [BindProperty(SupportsGet = true)] public string? PaperExecutionMode { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? WishlistId { get; set; }
    [BindProperty(SupportsGet = true)] public string? OrderExpiration { get; set; } = "gtc";
    [BindProperty(SupportsGet = true)] public string? EntryOrderType { get; set; } = "limit";
    [BindProperty(SupportsGet = true)] public bool AllowExtendedHoursTrading { get; set; }
    [BindProperty(SupportsGet = true)] public bool NewsEnabled { get; set; } = true;
    [BindProperty(SupportsGet = true)] public string? ScreenerFilter { get; set; }

    /// <summary>
    /// Where the candidate universe comes from: <c>wishlist</c>, <c>screener</c>
    /// or <c>both</c>.
    /// </summary>
    /// <remarks>
    /// A screener is a universe in its own right, not an addition to a wishlist.
    /// Selecting <c>screener</c> runs against exactly what the screen returns and
    /// ignores the wishlist entirely, so an operator can trade a screen without
    /// first promoting its symbols into a curated list.
    /// </remarks>
    [BindProperty(SupportsGet = true)] public string? UniverseSource { get; set; } = "wishlist";

    /// <summary>
    /// Saved screens, offered by name. Finviz exposes no endpoint that lists the
    /// screens saved in its own UI, so the catalogue is local.
    /// </summary>
    public IReadOnlyList<TradingFlow.Domain.Wishlists.ScreenerPreset> ScreenerPresets { get; private set; } = [];
    public IReadOnlyList<RunConfigSummary> Configs { get; private set; } = [];
    public IReadOnlyList<StrategyOption> Strategies { get; private set; } = [];
    public IReadOnlyList<Wishlist> Wishlists { get; private set; } = [];
    public IReadOnlyList<BacktestJobSnapshot> LiveJobs { get; private set; } = [];
    public IReadOnlyList<PaperSleeveConfigSummary> DiskPaperSleeves { get; private set; } = [];
    public ExperimentSleeveOverview ExternalSleeves { get; private set; } =
        new([], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    public TradingFlow.Engine.Universe.SealedAfterCloseScreen? LatestAfterCloseScreen { get; private set; }
    public TradingFlow.Engine.Universe.VerifiedAfterCloseScreen? AfterCloseScreenReview { get; private set; }
    public string? AfterCloseScreenInspectionError { get; private set; }
    public CohortPaperStatus? CohortPaper { get; private set; }
    public CohortPaperOptions? CohortPaperConfig => cohortPaperOptions;
    public RunConfigSummary Selected { get; private set; } = null!;
    public Wishlist? SelectedWishlist { get; private set; }
    public PaperEnvironmentSnapshot? PaperSnapshot { get; private set; }
    public string AlpacaCheckJson { get; private set; } = String.Empty;
    public string SuggestedRunName { get; private set; } = String.Empty;
    public bool SelectedStrategyUsesNews { get; private set; }
    public string WishlistTickersCsv => SelectedWishlist is null
        ? String.Empty
        : String.Join(", ", SelectedWishlist.Items.Where(item => item.Active).Select(item => item.Ticker).OrderBy(ticker => ticker));

    public async Task OnGetAsync(string? configPath, string? strategyPath, Guid? wishlistId, CancellationToken cancellationToken)
    {
        SuggestedRunName = $"paper_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}";
        if (!string.IsNullOrEmpty(configPath)) ConfigPath = configPath;
        if (!string.IsNullOrEmpty(strategyPath)) SelectedStrategyPath = strategyPath;
        WishlistId = wishlistId ?? WishlistId;
        PaperExecutionMode = NormalizePaperExecutionModeForDisplay(PaperExecutionMode);

        await LoadAsync(ConfigPath, SelectedStrategyPath, cancellationToken);
        await LoadWishlistsAsync(WishlistId, cancellationToken);

        if (string.IsNullOrEmpty(OrderExpiration))
        {
            var selectedConfig = Configs.FirstOrDefault(c => c.Path == ConfigPath);
            OrderExpiration = selectedConfig?.Config.Execution.OrderExpiration ?? "gtc";
        }

        var selectedExecutionConfig = Configs.FirstOrDefault(c => c.Path == ConfigPath);
        if (string.IsNullOrEmpty(EntryOrderType))
        {
            EntryOrderType = selectedExecutionConfig?.Config.Execution.EntryOrderType ?? "limit";
        }

        AllowExtendedHoursTrading = selectedExecutionConfig?.Config.Execution.AllowExtendedHoursTrading ?? false;
        ScreenerFilter ??= String.Empty;
        UniverseSource = NormalizeUniverseSource(UniverseSource);

        var selectedStrategy = Strategies.FirstOrDefault(s => s.Path == SelectedStrategyPath);
        SelectedStrategyUsesNews = selectedStrategy is not null && StrategyCapabilityInspector.UsesNews(selectedStrategy.Definition);
        NewsEnabled = (selectedExecutionConfig?.Config.News.Enabled ?? true) && SelectedStrategyUsesNews;
    }

    public string FormatLocalTime(DateTimeOffset timestamp)
    {
        return UiDisplayFormatter.FormatLocalTime(timestamp);
    }

    public async Task OnPostAsync(CancellationToken cancellationToken)
    {
        var formConfigPath = Request.Form["BaseConfigPath"].ToString();
        if (!string.IsNullOrEmpty(formConfigPath)) ConfigPath = formConfigPath;
        if (Guid.TryParse(Request.Form["WishlistId"].ToString(), out var wishlistId)) WishlistId = wishlistId;

        await LoadAsync(ConfigPath, SelectedStrategyPath, cancellationToken);
        await LoadWishlistsAsync(WishlistId, cancellationToken);

        PaperSnapshot = await paperEnvironment.InspectAsync(ConfigPath, cancellationToken);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        AlpacaCheckJson = JsonSerializer.Serialize(PaperSnapshot.AlpacaReadOnlyCheck, jsonOptions);
    }

    public async Task<IActionResult> OnPostRunLive(CancellationToken cancellationToken)
    {
        var form = Request.Form;
        var runName = form["RunName"].ToString();
        var baseConfigPath = form["BaseConfigPath"].ToString();
        var strategyPath = form["SelectedStrategyPath"].ToString();
        if (!TryNormalizePaperExecutionMode(
                form["PaperExecutionMode"].ToString(),
                out var normalizedPaperMode))
        {
            ModelState.AddModelError(String.Empty, "paper_execution_mode_invalid");
            PaperExecutionMode = "shadow";
            await LoadAsync(baseConfigPath, strategyPath, cancellationToken);
            await LoadWishlistsAsync(null, cancellationToken);
            return Page();
        }

        PaperExecutionMode = normalizedPaperMode;
        var wishlistIdText = form["WishlistId"].ToString();
        var orderExpiration = form["OrderExpiration"].ToString();
        var entryOrderType = form["EntryOrderType"].ToString();
        var allowExtendedHoursTrading = form.TryGetValue("AllowExtendedHoursTrading", out var extendedHoursValue) &&
            extendedHoursValue.ToString().Contains("true", StringComparison.OrdinalIgnoreCase);
        var newsEnabled = EffectiveNewsEnabled(strategyPath, form.TryGetValue("NewsEnabled", out var ne) && ne.ToString().Contains("true", StringComparison.OrdinalIgnoreCase));
        var screenerFilter = form["ScreenerFilter"].ToString();

        if (String.IsNullOrWhiteSpace(runName))
            runName = "paper_" + DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");

        OrderExpiration = orderExpiration;
        EntryOrderType = entryOrderType;
        AllowExtendedHoursTrading = allowExtendedHoursTrading;
        NewsEnabled = newsEnabled;
        ScreenerFilter = screenerFilter;
        SuggestedRunName = runName;

        await LoadAsync(baseConfigPath, strategyPath, cancellationToken);
        await LoadWishlistsAsync(Guid.TryParse(wishlistIdText, out var parsedWishlistId) ? parsedWishlistId : null, cancellationToken);
        PopulateSelectedStrategyState();
        var selectedPaperStrategy = Strategies.SingleOrDefault(strategy =>
                Path.GetFullPath(strategy.Path).Equals(
                    Path.GetFullPath(strategyPath),
                    StringComparison.OrdinalIgnoreCase));
        if (selectedPaperStrategy is null)
        {
            var failureCode = PaperExecutionMode == "experiment"
                ? "no_paper_experiment_strategy"
                : "no_paper_shadow_strategy";
            ModelState.AddModelError(
                String.Empty,
                $"{failureCode}: no exact strategy artifact is authorized for the selected paper mode.");
            return Page();
        }

        ModelState.AddModelError(String.Empty, "reviewed_run_required: Use the reviewed run workflow.");
        return Page();
    }

    /// <summary>Runs the after-close Finviz Elite + Alpaca strategy screen on demand and reloads /Paper.</summary>
    public async Task<IActionResult> OnPostRunAfterCloseScreenAsync(CancellationToken cancellationToken)
    {
        if (afterCloseScreen is not null)
        {
            var result = await afterCloseScreen.RunAfterCloseAsync(cancellationToken: cancellationToken);
            if (!result.Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) &&
                !String.IsNullOrWhiteSpace(result.FailureReason))
            {
                TempData["AfterCloseScreenNotice"] = $"{result.Status}: {result.FailureReason}";
            }
        }
        return RedirectToPage();
    }

    private void PopulateSelectedStrategyState()
    {
        var selectedStrategy = Strategies.FirstOrDefault(strategy => strategy.Path == SelectedStrategyPath);
        SelectedStrategyUsesNews = selectedStrategy is not null && StrategyCapabilityInspector.UsesNews(selectedStrategy.Definition);
    }

    // Loads the normal Paper page state and uses the order-review verifier for the screen shown to the operator.
    private async Task LoadAsync(
        string? configPath,
        string? strategyPath,
        CancellationToken cancellationToken)
    {
        Configs = catalog.GetPaperConfigs();
        Strategies = await catalog.GetStrategiesAsync(
            ResolvePaperSelectionMode(),
            cancellationToken);
        LiveJobs = paperJobs.List().Take(10).ToArray();
        DiskPaperSleeves = strategyCatalogView?.ReadPaperSleeveConfigs() ?? [];
        ExternalSleeves = experimentSleeves?.ReadOverview()
            ?? new ExperimentSleeveOverview([], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        CohortPaper = cohortPaperService?.LatestStatus;
        if (afterCloseScreen is not null)
        {
            await LoadAfterCloseScreenAsync(afterCloseScreen, cancellationToken);
        }

        if (Configs.Count == 0)
        {
            throw new InvalidOperationException("No paper configs found.");
        }

        Selected = String.IsNullOrWhiteSpace(configPath)
            ? Configs.FirstOrDefault(config => config.FileName.Equals("alpaca-paper.yaml", StringComparison.OrdinalIgnoreCase)) ?? Configs.First()
            : catalog.GetConfig(configPath);
        ConfigPath = Selected.Path;
        SelectedStrategyPath = String.IsNullOrWhiteSpace(strategyPath)
            ? String.Empty
            : Strategies.Any(strategy => Path.GetFullPath(strategy.Path).Equals(
                Path.GetFullPath(strategyPath),
                StringComparison.OrdinalIgnoreCase))
                ? strategyPath
                : String.Empty;
    }

    // Keeps a screen refusal visible when an optional read of older attempts also fails.
    private async Task LoadAfterCloseScreenAsync(
        TradingFlow.Web.Services.ScreenCaptures.AfterCloseStrategyScreenService service, CancellationToken cancellationToken)
    {
        AfterCloseScreenReview = await service.LoadAsync(timeProvider.GetUtcNow(), true, cancellationToken);
        LatestAfterCloseScreen = AfterCloseScreenReview.Screen;
        if (LatestAfterCloseScreen is not null) return;
        try
        {
            LatestAfterCloseScreen = await service.GetLatestAsync(cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The Paper page could not read previous after-close screen attempts.");
            AfterCloseScreenInspectionError = $"Could not read the previous saved screen attempts. {exception.Message}";
        }
    }

    private async Task LoadWishlistsAsync(Guid? wishlistId, CancellationToken cancellationToken)
    {
        ScreenerPresets = await screenerPresets.ListAsync(null, cancellationToken);
        Wishlists = await wishlistRepository.ListAsync(cancellationToken);
        SelectedWishlist = wishlistId.HasValue
            ? Wishlists.FirstOrDefault(wishlist => wishlist.Id == wishlistId.Value)
            : Wishlists.FirstOrDefault(wishlist => wishlist.IsDefault) ?? Wishlists.FirstOrDefault();
        WishlistId = SelectedWishlist?.Id;
    }

    public async Task<IActionResult> OnGetStrategyDetailsAsync(
        string strategyPath,
        string? paperExecutionMode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(strategyPath) || !System.IO.File.Exists(strategyPath))
            return new JsonResult(new { success = false });

        if (!TryNormalizePaperExecutionMode(paperExecutionMode, out var normalizedMode))
        {
            return BadRequest(new { success = false, error = "paper_execution_mode_invalid" });
        }

        var strategies = await catalog.GetStrategiesAsync(
            normalizedMode == "experiment"
                ? StrategySelectionMode.RunPaperExperiment
                : StrategySelectionMode.RunPaperShadow,
            cancellationToken);
        var strategy = strategies.FirstOrDefault(x =>
            Path.GetFullPath(x.Path).Equals(Path.GetFullPath(strategyPath), StringComparison.OrdinalIgnoreCase));
        if (strategy is null)
        {
            return new JsonResult(new { success = false });
        }

        var usesNews = StrategyCapabilityInspector.UsesNews(strategy.Definition);

        return new JsonResult(new {
            success = true,
            usesNews
        });
    }

    private bool EffectiveNewsEnabled(string strategyPath, bool requestedNewsEnabled)
    {
        if (!requestedNewsEnabled)
        {
            return false;
        }

        var strategy = Strategies.FirstOrDefault(x => Path.GetFullPath(x.Path).Equals(Path.GetFullPath(strategyPath), StringComparison.OrdinalIgnoreCase));
        return strategy is not null && StrategyCapabilityInspector.UsesNews(strategy.Definition);
    }

    private static string NormalizeUniverseSource(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "screener" => "screener",
            "both" => "both",
            _ => "wishlist"
        };

    private StrategySelectionMode ResolvePaperSelectionMode() =>
        PaperExecutionMode == "experiment"
            ? StrategySelectionMode.RunPaperExperiment
            : StrategySelectionMode.RunPaperShadow;

    private static string NormalizePaperExecutionModeForDisplay(string? value) =>
        TryNormalizePaperExecutionMode(value, out var normalized) ? normalized : "shadow";

    private static bool TryNormalizePaperExecutionMode(string? value, out string normalized)
    {
        normalized = value?.Trim().ToLowerInvariant() ?? String.Empty;
        return normalized is "experiment" or "shadow";
    }
}
