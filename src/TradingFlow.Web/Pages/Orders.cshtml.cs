using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TradingFlow.Application.Jobs;
using TradingFlow.Contracts.Operator;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Pages;

/// <summary>The unified Trading workspace: live positions, risk KPIs, reviewed exits, and the order lifecycle journal.</summary>
public sealed class OrdersModel(
    IOrderActivityQuery orders,
    IOrderWorkflowService workflow,
    IOrderIntentRepository intents,
    TradingEnvironmentService environments,
    TradingFlow.Web.Services.Desk.DeskSources sources,
    TradingFlow.Web.Services.Desk.IDeskAccountReader accountReader,
    OperationalStatusService operationalStatus,
    ConfigCatalogService catalog,
    PaperJobService paperJobs,
    MobileAutomationService automation,
    IPositionProtectionReader protectionReader,
    TradingLimitsService limits,
    RuntimeHostedServiceOptions runtime,
    ExperimentSleeveReadService? externalSleeves = null,
    StrategyCatalogViewService? strategyCatalogView = null,
    CohortPaperStateStore? cohortPaperState = null,
    CohortPaperOptions? cohortPaperOptions = null) : PageModel
{
    public static IReadOnlyList<(string Key, string Label)> Filters { get; } =
    [
        ("all", "All"),
        ("working", "Working"),
        ("filled", "Filled"),
        ("rejected", "Rejected"),
        ("closed", "Cancelled / Expired")
    ];

    /// <summary>Source filters for open account positions; filtering rows never reduces account totals.</summary>
    public static IReadOnlyList<(string Key, string Label)> PositionSources { get; } =
    [
        ("all", "All"),
        ("wishlist", "Strategy / Watchlist"),
        ("manual", "Manual")
    ];

    /// <summary>Columns the journal table can be ordered by.</summary>
    public static IReadOnlyList<(string Key, string Label)> SortColumns { get; } =
    [
        ("updated", "Updated"),
        ("symbol", "Symbol"),
        ("status", "Status"),
        ("requested", "Requested"),
        ("filled", "Filled")
    ];

    [BindProperty(SupportsGet = true)]
    public string Filter { get; set; } = "all";

    /// <summary>Selected position source filter; defaults to all holdings in the bound account.</summary>
    [BindProperty(SupportsGet = true)]
    public string Source { get; set; } = "all";

    [BindProperty(SupportsGet = true)]
    public string? Sort { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Dir { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Env { get; set; }

    /// <summary>A validated symbol that opens the popup from an existing deep link.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Ticker { get; set; }

    /// <summary>Side carried by ticket deep links; the shared server workflow checks position availability.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Side { get; set; }

    /// <summary>Limit a replace carries into the ticket, from the order being replaced.</summary>
    [BindProperty(SupportsGet = true)]
    public decimal? LimitPrice { get; set; }

    /// <summary>Preserve existing strategy query context across journal filters.</summary>
    [BindProperty(SupportsGet = true)]
    public string? StrategyId { get; set; }

    /// <summary>Totals over every open position, as on the desk.</summary>
    public TradingFlow.Web.Services.Desk.DeskAccount Account { get; private set; } = new(false, "Account not read", DateTimeOffset.UtcNow, []);
    public DeskPortfolioSummary Portfolio { get; private set; } = DeskPortfolioSummary.Empty;
    /// <summary>True only when the broker account was read and every open holding reported cost basis, market value, and unrealized P/L.</summary>
    public bool PortfolioAvailable { get; private set; }

    /// <summary>Filtered broker positions projected alongside optional local run metadata and broker protection.</summary>
    public IReadOnlyList<AccountPosition> PositionTrades { get; private set; } = [];
    public decimal? PositionTotalPl { get; private set; }
    public decimal? PositionGrossExposure { get; private set; }
    public int? PositionUnprotectedCount { get; private set; }
    public int? PositionUnknownProtectionCount { get; private set; }
    public int? PositionSlotsUsed { get; private set; }
    public int? PositionMaxConcurrentPositions { get; private set; }
    public bool PositionAccountAvailable { get; private set; }
    public string PositionAccountDetail { get; private set; } = "Account holdings have not been read.";
    public DateTimeOffset? PositionAccountReadAtUtc { get; private set; }
    public IReadOnlyDictionary<string, PositionProtection> PositionProtection { get; private set; } =
        new Dictionary<string, PositionProtection>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Read-only view of CLI PaperExperiment sleeves discovered on disk for position attribution.</summary>
    public ExperimentSleeveOverview ExternalSleeves { get; private set; } =
        new([], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Count of active Web PaperJob runs, ML Cohort sleeves, and configured on-disk paper sleeve YAMLs for the Morning Check strip.</summary>
    public int ActiveWebPaperRunsCount { get; private set; }
    public int CohortActiveSleevesCount { get; private set; }
    public int ConfiguredPaperSleeveCount { get; private set; }
    public IReadOnlyDictionary<string, string> CohortSymbolToSleeve { get; private set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when open positions exceed the saved paper account's concurrent-position cap.</summary>
    public bool PositionSlotsOverCap =>
        PositionMaxConcurrentPositions is > 0 && PositionSlotsUsed is { } used && used > PositionMaxConcurrentPositions.Value;

    /// <summary>Whether the position empty state should offer a link back to all sources.</summary>
    public bool PositionEmptyStateOffersAllSources =>
        !String.IsNullOrWhiteSpace(Source) && !String.Equals(Source, "all", StringComparison.OrdinalIgnoreCase);

    /// <summary>Guidance shown when no open positions match the active source filter.</summary>
    public string PositionEmptyStateHint => Source?.ToLowerInvariant() switch
    {
        "all" or null or "" => "The broker reported no open holdings in the bound paper account.",
        _ => "Switch the source filter to All to see every broker holding."
    };

    public OperationalStatusSnapshot OperationalStatus { get; private set; } = new(
        "UNKNOWN", "unknown", "Status has not loaded.", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
        "disconnected", "No quote has been received.", "UNKNOWN", "not connected",
        "attention", "Broker state has not loaded.", "blocked", "Admission state has not loaded.");

    /// <summary>Symbols offered by the new-order box: every wishlist symbol and every journalled symbol.</summary>
    public IReadOnlyList<string> SymbolChoices { get; private set; } = [];

    /// <summary>Symbols with a working order, streamed for the journal's Last column.</summary>
    public IReadOnlyList<string> StreamSymbols { get; private set; } = [];

    public TradingEnvironmentState EnvironmentState => environments.GetState(environments.Parse(Env));

    public string? StatusMessage { get; private set; }
    public string? ErrorMessage { get; private set; }
    public HashSet<string> ReplacementClientIds { get; } = new(StringComparer.Ordinal);

    /// <summary>True once a cancel round-trip has produced an outcome to announce.</summary>
    public bool HasBanner => !String.IsNullOrWhiteSpace(StatusMessage) || !String.IsNullOrWhiteSpace(ErrorMessage);

    public IReadOnlyList<OrderActivitySnapshot> Items { get; private set; } = [];
    public int WorkingCount { get; private set; }
    public int FilledCount { get; private set; }
    public int RejectedCount { get; private set; }
    public int ClosedCount { get; private set; }

    /// <summary>Loads the order journal, full-account risk KPIs, and source-filtered positions without fetching an unopened ticket.</summary>
    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        if (TempData is not null)
        {
            StatusMessage ??= TempData["Orders.StatusMessage"] as string;
            ErrorMessage ??= TempData["Orders.ErrorMessage"] as string;
        }
        Filter = NormalizeFilter(Filter);
        Source = NormalizePositionSource(Source);
        var all = await orders.ListRecentAsync(limit: 500, cancellationToken: cancellationToken);
        WorkingCount = all.Count(item => IsWorking(item.State));
        FilledCount = all.Count(item => item.State == OrderState.Filled);
        RejectedCount = all.Count(item => item.State == OrderState.Rejected);
        ClosedCount = all.Count(item => IsClosed(item.State));
        Items = SortItems(all.Where(item => MatchesFilter(item.State, Filter))).ToArray();
        ReplacementClientIds.Clear();
        foreach (var item in Items.Where(x => CanCancel(x) && x.FilledQuantity is 0m))
        {
            var intent = await intents.GetByClientOrderIdAsync(item.ClientOrderId, cancellationToken);
            if (intent?.Kind is OrderIntentKind.StrategyEntry or OrderIntentKind.OperatorEntry or OrderIntentKind.PositionExit)
                ReplacementClientIds.Add(item.ClientOrderId);
        }
        StreamSymbols = all
            .Where(item => IsWorking(item.State))
            .Select(item => item.Symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
        await LoadAccountAsync(all, cancellationToken);
    }

    /// <summary>
    /// Reads the broker account once, summarizes portfolio totals, and projects risk KPIs and position rows
    /// with optional local run labels and broker stop protection.
    /// </summary>
    private async Task LoadAccountAsync(IReadOnlyList<OrderActivitySnapshot> all, CancellationToken cancellationToken)
    {
        var lists = await sources.FollowedListsAsync(cancellationToken);
        var symbol = NormalizeSymbol(Ticker);
        if (!String.IsNullOrWhiteSpace(Ticker) && symbol is null)
        {
            ErrorMessage ??= $"{Ticker.Trim()} is not a symbol the ticket can open on.";
        }
        Ticker = symbol;

        var feed = catalog.DefaultQuoteFeed();
        Account = await accountReader.ReadAsync(cancellationToken);
        var summary = TradingFlow.Web.Services.Desk.DeskAccountSummary.Summarize(Account);
        PortfolioAvailable = summary is not null;
        Portfolio = summary ?? DeskPortfolioSummary.Empty;

        var maxPositions = (await limits.GetAsync("paper", cancellationToken)).MaxOpenPositions;
        var positions = await RunningTradesBuilder.ProjectAccountWithMetadataAsync(
            Account,
            _ => RunningTradesBuilder.BuildAsync(paperJobs, automation),
            protectionReader,
            maxPositions,
            Source,
            cancellationToken);
        PositionTrades = positions.Trades;
        PositionTotalPl = positions.TotalUnrealizedPl;
        PositionGrossExposure = positions.GrossExposure;
        PositionSlotsUsed = positions.SlotsUsed;
        PositionMaxConcurrentPositions = positions.MaxConcurrentPositions;
        PositionUnprotectedCount = positions.UnprotectedCount;
        PositionUnknownProtectionCount = positions.UnknownProtectionCount;
        PositionAccountAvailable = positions.Available;
        PositionAccountDetail = positions.Detail;
        PositionAccountReadAtUtc = positions.ReadAtUtc;
        PositionProtection = positions.Trades.ToDictionary(
            item => item.Ticker,
            item => new PositionProtection(item.Ticker, item.HasBrokerStop, item.ProtectionKnown, item.ProtectionSummary),
            StringComparer.OrdinalIgnoreCase);
        ExternalSleeves = externalSleeves?.ReadOverview()
            ?? new ExperimentSleeveOverview([], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        ActiveWebPaperRunsCount = paperJobs.List().Count(job =>
            job.Status.Equals("running", StringComparison.OrdinalIgnoreCase) ||
            job.Status.Equals("queued", StringComparison.OrdinalIgnoreCase));
        CohortActiveSleevesCount = cohortPaperOptions is { Enabled: true }
            ? cohortPaperOptions.Sleeves.Count(sleeve => sleeve.Enabled)
            : 0;
        CohortSymbolToSleeve = BuildCohortSymbolMap(cohortPaperState);
        ConfiguredPaperSleeveCount = strategyCatalogView?.ReadPaperSleeveConfigs().Count ?? 0;

        OperationalStatus = await operationalStatus.GetAsync(
            feed,
            Array.Empty<DateTimeOffset?>(),
            cancellationToken);

        SymbolChoices = lists
            .SelectMany(list => list.Items.Where(item => item.Active).Select(item => item.Ticker))
            .Concat(all.Select(item => item.Symbol))
            .Select(ticker => ticker.Trim().ToUpperInvariant())
            .Where(ticker => ticker.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Returns broker protection state for a ticker, or unknown when the broker has not been read.</summary>
    public PositionProtection ProtectionFor(string ticker) =>
        PositionProtection.TryGetValue(ticker, out var found)
            ? found
            : new PositionProtection(ticker, false, false, "Protection has not been read.");

    private static IReadOnlyDictionary<string, string> BuildCohortSymbolMap(CohortPaperStateStore? store)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (store is null) return map;
        try
        {
            var doc = store.Load();
            foreach (var (cohort, sleeve) in doc.Sleeves)
            {
                foreach (var lot in sleeve.Lots)
                {
                    if (String.IsNullOrWhiteSpace(lot.Symbol)) continue;
                    var sym = lot.Symbol.Trim().ToUpperInvariant();
                    map[sym] = map.TryGetValue(sym, out var existing) && !existing.Equals(cohort, StringComparison.OrdinalIgnoreCase)
                        ? $"{existing} + {cohort}"
                        : cohort;
                }
            }
        }
        catch
        {
            // Attribution is display-only; never block broker account rendering.
        }
        return map;
    }

    /// <summary>
    /// Closes a tracked paper position after the operator confirms the reviewed exit dialog.
    /// Re-checks the environment lock and trading-mutation pause server-side so a direct POST cannot bypass either guard.
    /// Uses <paramref name="exitTicker"/> instead of <c>ticker</c> so closing a position never binds to <see cref="Ticker"/>.
    /// </summary>
    public async Task<IActionResult> OnPostClosePositionAsync(
        string? closeKind,
        Guid? jobId,
        Guid? sessionId,
        string? exitTicker,
        CancellationToken cancellationToken)
    {
        if (!EnvironmentState.IsEnabled)
        {
            ErrorMessage = EnvironmentState.LockReason;
            await OnGetAsync(cancellationToken);
            return Page();
        }
        if (runtime.TradingMutationsPaused)
        {
            ErrorMessage = "Trading is paused. This host rejects exits and order cancellations.";
            await OnGetAsync(cancellationToken);
            return Page();
        }

        var symbol = exitTicker?.Trim().ToUpperInvariant();
        try
        {
            if (String.Equals(closeKind, "paper_job", StringComparison.Ordinal) && jobId is { } job && !String.IsNullOrWhiteSpace(symbol))
            {
                var closed = await paperJobs.ClosePositionAsync(job, symbol);
                SetRedirectFeedback(
                    closed,
                    closed
                        ? $"Paper exit submitted for {symbol}. Positions update once the broker confirms."
                        : $"Could not close {symbol} from the selected paper run. Confirm the run still owns the open position and try again.");
            }
            else if (String.Equals(closeKind, "automation", StringComparison.Ordinal) && sessionId is { } session)
            {
                var closed = await automation.CloseAsync(session, cancellationToken);
                var label = String.IsNullOrWhiteSpace(symbol) ? "the selected automation position" : symbol;
                SetRedirectFeedback(
                    closed,
                    closed
                        ? $"Automation exit submitted for {label}. Positions update once the broker confirms."
                        : $"Could not close {label} from the selected automation session. Confirm the session is still open and try again.");
            }
            else
            {
                SetRedirectFeedback(false, "Exit request did not identify a supported paper run or automation session. Refresh positions and try again.");
            }
        }
        catch (InvalidOperationException exception)
        {
            SetRedirectFeedback(false, exception.Message);
        }

        return RedirectToPage("/Orders", pageHandler: null, RouteWith(("ticker", null)), fragment: "TradingPositions");
    }

    // Records operator feedback on the page model and in TempData so it survives the Post-Redirect-Get round-trip once.
    private void SetRedirectFeedback(bool succeeded, string message)
    {
        if (succeeded)
        {
            StatusMessage = message;
            if (TempData is not null) TempData["Orders.StatusMessage"] = message;
        }
        else
        {
            ErrorMessage = message;
            if (TempData is not null) TempData["Orders.ErrorMessage"] = message;
        }
    }

    /// <summary>
    /// The current view as route values with <paramref name="overrides"/> applied,
    /// so selecting a symbol, sorting or filtering never drops the others.
    /// </summary>
    public Dictionary<string, string> RouteWith(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["env"] = Env,
            ["filter"] = Filter == "all" ? null : Filter,
            ["source"] = Source == "all" ? null : Source,
            ["sort"] = Sort,
            ["dir"] = Dir,
            ["ticker"] = Ticker,
            ["strategyId"] = StrategyId
        };
        foreach (var (key, value) in overrides)
        {
            values[key] = value;
        }

        return values
            .Where(pair => !String.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>One symbol from operator input, or null when it is not a valid equity symbol.</summary>
    internal static string? NormalizeSymbol(string? input)
    {
        var parsed = DeskStreamTickers.Parse(input?.Trim());
        return parsed.Count == 1 ? parsed.First() : null;
    }

    /// <summary>Current sort direction, defaulting to ascending.</summary>
    public bool SortDescending => String.Equals(Dir, "desc", StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>aria-sort</c> value for <paramref name="key"/>, or null when unsorted.</summary>
    public string? AriaSortFor(string key) =>
        String.Equals(Sort, key, StringComparison.OrdinalIgnoreCase)
            ? (SortDescending ? "descending" : "ascending")
            : null;

    /// <summary>Direction a header link should request so clicking it toggles.</summary>
    public string NextDirectionFor(string key) =>
        String.Equals(Sort, key, StringComparison.OrdinalIgnoreCase) && !SortDescending ? "desc" : "asc";

    /// <summary>Headline for the empty state of the active filter.</summary>
    public string EmptyStateTitle => Filter switch
    {
        "working" => "No order is working right now.",
        "filled" => "No order has filled yet.",
        "rejected" => "No order has been rejected.",
        "closed" => "No order has been cancelled or has expired.",
        _ => "The order journal is empty."
    };

    /// <summary>Names the action that puts rows into the active filter.</summary>
    public string EmptyStateHint => Filter switch
    {
        "working" => "Open a ticket under New order, or review one on the desk; it appears here from submission until it fills, cancels, or expires.",
        "filled" or "rejected" or "closed" => "Switch to All to see every order the journal already holds.",
        _ => "Open a ticket under New order, or review one on the desk. Every submitted order is journalled here through to its terminal state."
    };

    /// <summary>Whether the empty state should point back at the unfiltered list.</summary>
    public bool EmptyStateOffersAllFilter => Filter is "filled" or "rejected" or "closed";

    private IEnumerable<OrderActivitySnapshot> SortItems(IEnumerable<OrderActivitySnapshot> items)
    {
        // No sort key means the journal's own recency order, which is what an
        // operator watching a live book expects to see on arrival.
        var descending = SortDescending;
        return Sort?.Trim().ToLowerInvariant() switch
        {
            "updated" => Order(items, item => item.UpdatedAtUtc, descending),
            "symbol" => Order(items, item => item.Symbol, descending, StringComparer.OrdinalIgnoreCase),
            // Status orders by lifecycle position, not by label, so working orders
            // group together instead of scattering alphabetically.
            "status" => Order(items, item => (int)item.State, descending),
            "requested" => Order(items, item => item.RequestedQuantity, descending),
            "filled" => Order(items, item => item.FilledQuantity ?? 0m, descending),
            _ => items
        };
    }

    private static IEnumerable<OrderActivitySnapshot> Order<TKey>(
        IEnumerable<OrderActivitySnapshot> items,
        Func<OrderActivitySnapshot, TKey> key,
        bool descending,
        IComparer<TKey>? comparer = null)
    {
        // Recency is the tiebreaker so equal values keep a stable order instead of
        // shuffling between polls.
        return descending
            ? items.OrderByDescending(key, comparer).ThenByDescending(item => item.UpdatedAtUtc)
            : items.OrderBy(key, comparer).ThenByDescending(item => item.UpdatedAtUtc);
    }

    /// <summary>
    /// Cancels a working broker order.
    /// </summary>
    /// <remarks>
    /// The environment lock is checked here, not only in the view. Hiding a button
    /// does not stop a POST.
    /// </remarks>
    public async Task<IActionResult> OnPostCancelAsync(
        string clientOrderId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!EnvironmentState.IsEnabled)
        {
            ErrorMessage = EnvironmentState.LockReason;
            await OnGetAsync(cancellationToken);
            return Page();
        }
        if (runtime.TradingMutationsPaused)
        {
            ErrorMessage = "Trading is paused. This host rejects exits and order cancellations.";
            await OnGetAsync(cancellationToken);
            return Page();
        }

        try
        {
            var intent = await intents.GetByClientOrderIdAsync(clientOrderId, cancellationToken)
                ?? throw new InvalidOperationException("The journaled order was not found.");
            var result = await workflow.CancelAsync(new CancelOrderRequest(
                ContractVersions.VersionOne, intent.AccountId, intent.IntentId,
                "Operator requested cancellation from the order journal.", idempotencyKey), cancellationToken);
            StatusMessage = $"{result.State}: {result.RejectionReason ?? "Cancellation is recorded; the journal updates when the broker confirms."}";
        }
        catch (InvalidOperationException exception)
        {
            ErrorMessage = exception.Message;
        }

        await OnGetAsync(cancellationToken);
        return Page();
    }

    /// <summary>Whether an order is still working and therefore cancellable.</summary>
    public static bool CanCancel(OrderActivitySnapshot item) =>
        IsWorking(item.State) &&
        item.State != OrderState.CancelPending &&
        !String.IsNullOrWhiteSpace(item.BrokerOrderId);

    public static bool MatchesFilter(OrderState state, string filter) => filter switch
    {
        "working" => IsWorking(state),
        "filled" => state == OrderState.Filled,
        "rejected" => state == OrderState.Rejected,
        "closed" => IsClosed(state),
        _ => true
    };

    private static bool IsWorking(OrderState state) => state is
        OrderState.Intent or
        OrderState.Submitted or
        OrderState.Acked or
        OrderState.PartiallyFilled or
        OrderState.CancelPending;

    private static bool IsClosed(OrderState state) => state is
        OrderState.Canceled or
        OrderState.Expired;

    private static string NormalizeFilter(string? filter)
    {
        var normalized = filter?.Trim().ToLowerInvariant() ?? "all";
        return Filters.Any(item => item.Key == normalized) ? normalized : "all";
    }

    // Normalizes the position source query parameter against the supported source chips.
    private static string NormalizePositionSource(string? source)
    {
        var normalized = source?.Trim().ToLowerInvariant() ?? "all";
        return PositionSources.Any(item => item.Key == normalized) ? normalized : "all";
    }
}
