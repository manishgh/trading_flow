using System.Globalization;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Models;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.ScreenCaptures;

namespace TradingFlow.Web.Services;

/// <summary>Complete read-only operator diagnostic projection across capital, ML cohorts, nightly screens and technical paper runs.</summary>
public sealed record SystemDiagnosticsReport(
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset NewYorkTime,
    CapitalLedgerDiagnostic Capital,
    IReadOnlyList<CohortDiagnosticPanel> Cohorts,
    AfterCloseScreenDiagnostic AfterCloseScreen,
    IReadOnlyList<PaperJobDiagnostic> PaperJobs);

/// <summary>Section A: live broker cash/equity/margin posture, ML sleeve budget reservation and cross-book symbol isolation.</summary>
public sealed record CapitalLedgerDiagnostic(
    bool AccountAvailable,
    string AccountDetail,
    decimal? CashUsd,
    decimal? InvestedUsd,
    decimal? EquityUsd,
    decimal? BuyingPowerUsd,
    string MarketSession,
    string MarketSessionDetail,
    string AdmissionStatus,
    string AdmissionDetail,
    string CohortPaperMode,
    string CohortMarketWindow,
    decimal ConfiguredMlBudgetUsd,
    decimal DeployedMlUsd,
    decimal StagedMlTargetUsd,
    decimal? ProjectedCashAfterMlUsd,
    string? MarginWarning,
    IReadOnlyList<DeskHolding> BrokerHoldings,
    IReadOnlyList<string> IsolatedSymbols,
    IReadOnlyList<string> SymbolCollisions);

/// <summary>Section B: one Market Predictor research cohort's snapshot integrity, feed audit, sleeve posture and per-candidate disposition.</summary>
public sealed record CohortDiagnosticPanel(
    string Cohort,
    string DisplayName,
    string SleeveRole,
    bool IsAvailable,
    string AvailabilityStatus,
    string? AvailabilityReason,
    string? DecisionDate,
    string? IntendedEntryDate,
    string? SnapshotManifestSha256,
    bool? IsApprovedModel,
    bool MacroStressActive,
    bool? Macro2Of3Stress,
    bool? VixBackwardation,
    int? FinraDtcCoveredSymbols,
    int? FinraDtcVetoCount,
    int? ActiveExclusionsCount,
    CohortBarsAudit? BarsAudit,
    CohortNewsAudit? NewsAudit,
    decimal? ConfiguredBudgetUsd,
    decimal DeployedUsd,
    decimal EstimatedStagedBuyUsd,
    int HeldLotCount,
    int? MaxPositions,
    string? SleeveState,
    string? SleeveDetail,
    IReadOnlyList<CohortHeldLot> HeldLots,
    IReadOnlyList<CohortCandidateDiagnosticRow> Candidates);

/// <summary>One ranked shadow candidate with its guardrail readings and read-only execution or veto disposition.</summary>
public sealed record CohortCandidateDiagnosticRow(
    int? Rank,
    string Ticker,
    string? Sector,
    decimal? Score,
    string? CombinedSignalAction,
    decimal? RefCloseUsd,
    decimal? Atr14Pct,
    decimal? FinraDaysToCover,
    bool? FinraDtcVeto,
    bool? OvernightEarningsBinary,
    string? UpcomingEarningsDate,
    decimal? MaxUnfavorableGapPct,
    decimal? MaxChaseGapPct,
    string? CatalystState,
    string Disposition,
    string DispositionTone,
    string Detail,
    decimal? EstimatedTargetUsd,
    decimal? EstimatedStopUsd);

/// <summary>Section C: sealed after-close Finviz + raw Alpaca SIP strategy screen inspection and profile drill-down.</summary>
public sealed record AfterCloseScreenDiagnostic(
    bool Available,
    string StateLabel,
    DateOnly? SourceSessionDate,
    DateOnly? TargetSessionDate,
    DateTimeOffset? CaptureWindowStartUtc,
    DateTimeOffset? TargetOpenUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? FinvizRequestedAtUtc,
    DateTimeOffset? FinvizReceivedAtUtc,
    int FinvizTotalRows,
    decimal? BreadthPctAboveSma50,
    int? BreadthAboveSma50Count,
    int? BreadthLiquidCount,
    string? EvidenceHash,
    string? RefusalReason,
    IReadOnlyList<AfterCloseProfileDiagnostic> Profiles);

/// <summary>One after-close screening profile's pre-filter/verified counts, refusal reason and ranked verified members.</summary>
public sealed record AfterCloseProfileDiagnostic(
    string ProfileId,
    IReadOnlyList<string> Strategies,
    bool IsVerified,
    string StateLabel,
    int FinvizPreFilterCount,
    int AlpacaVerifiedCount,
    string? RefusalReason,
    IReadOnlyList<RankedScreenCandidate> VerifiedMembers);

/// <summary>Frequency count for one decision-audit rejection reason on a technical paper job.</summary>
public sealed record GateRejectionCount(string Reason, int Count);

/// <summary>Section D: one running or recent technical paper job's warm-up progress, pipeline health, screen review and audit funnel.</summary>
public sealed record PaperJobDiagnostic(
    Guid JobId,
    string RunName,
    string Status,
    string CurrentStage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? ErrorMessage,
    int CompletedTickerCount,
    int TotalTickerCount,
    string? StrategySummary,
    decimal? StartingCapitalUsd,
    int? MaxConcurrentPositions,
    string PipelineHealthSummary,
    bool EntriesStopped,
    string? LastPipelineFailure,
    PaperMembershipReview? MembershipReview,
    IReadOnlyList<string> OpenPositionSymbols,
    int AcceptedAuditCount,
    int RejectedAuditCount,
    int NoSignalAuditCount,
    IReadOnlyList<GateRejectionCount> TopRejections);

/// <summary>
/// Assembles the read-only <c>/Diagnostics</c> projection from live broker state, Market Predictor 3-cohort
/// shadow snapshots, the isolated sleeve symbol ledger, the sealed after-close technical screen, and durable paper jobs.
/// Opening this projection performs reads only; it never mutates state, starts jobs or routes orders.
/// </summary>
public sealed class SystemDiagnosticsReadService(
    IDeskAccountReader deskAccountReader,
    OperationalStatusService operationalStatus,
    MarketPredictorHttpClient marketPredictor,
    TimeProvider timeProvider,
    ILogger<SystemDiagnosticsReadService> logger,
    CohortPaperHostedService? cohortPaperService = null,
    CohortPaperOptions? cohortPaperOptions = null,
    IIsolatedSleeveSymbolLedger? isolatedLedger = null,
    AfterCloseStrategyScreenService? afterCloseScreen = null,
    PaperJobService? paperJobs = null,
    PaperRunViewService? paperRunViews = null,
    ConfigCatalogService? configCatalog = null)
{
    private const int DiagnosticCandidateTopK = 25;
    private static readonly TimeZoneInfo NewYorkTimeZone = ResolveNewYorkTimeZone();

    /// <summary>Immutable per-cohort inputs passed into the pure candidate disposition evaluator.</summary>
    private sealed record CohortProjectionContext(
        CohortSleeveConfig? SleeveConfig,
        string SleeveRole,
        string MarketWindow,
        bool MacroStressActive,
        bool IsApprovedModel,
        decimal PerNameCapUsd,
        IReadOnlySet<string> CurrentSleeveHeldSymbols,
        IReadOnlyDictionary<string, decimal> CurrentSleeveLotNotionalBySymbol,
        IReadOnlyDictionary<string, string> OtherSleeveStockOwners,
        IReadOnlySet<string> SettledBrokerHoldings,
        IReadOnlySet<string> NonIsolatedHoldings);

    /// <summary>Pure assessment outcome for one candidate row plus any budget/slot consumption to apply.</summary>
    private readonly record struct CandidateDispositionAssessment(
        CohortCandidateDiagnosticRow Row,
        decimal StagedNotionalUsd,
        decimal BudgetConsumedUsd,
        int SlotsConsumed);

    /// <summary>Reads all four diagnostic sections concurrently using UTC server time and New York market session time.</summary>
    public async Task<SystemDiagnosticsReport> ReadAsync(CancellationToken cancellationToken)
    {
        var nowUtc = timeProvider.GetUtcNow();
        var nyTime = TimeZoneInfo.ConvertTime(nowUtc, NewYorkTimeZone);

        var deskTask = deskAccountReader.ReadAsync(cancellationToken);
        var statusTask = operationalStatus.GetAsync("sip", [], cancellationToken);
        var screenTask = ReadAfterCloseScreenAsync(nowUtc, cancellationToken);
        var shadowTasks = MarketPredictorCohorts.All.ToDictionary(
            cohort => cohort,
            cohort => marketPredictor.GetLatestShadowAsync(cohort, DiagnosticCandidateTopK, cancellationToken),
            StringComparer.Ordinal);

        await Task.WhenAll([deskTask, statusTask, screenTask, .. shadowTasks.Values]);

        var deskAccount = await deskTask;
        var opStatus = await statusTask;
        var screenReport = await screenTask;
        var shortlists = new Dictionary<string, CohortShadowShortlist>(StringComparer.Ordinal);
        foreach (var (cohort, task) in shadowTasks)
        {
            shortlists[cohort] = await task;
        }

        var isolatedSymbols = (isolatedLedger?.GetOwnedSymbols() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase))
            .OrderBy(symbol => symbol, StringComparer.Ordinal)
            .ToArray();
        var isolatedSet = isolatedSymbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cohortStatus = cohortPaperService?.LatestStatus;

        var jobsReport = await ProjectPaperJobsAsync(deskAccount, cancellationToken);
        var cohortPanels = ProjectCohortPanels(shortlists, cohortStatus, isolatedSet, deskAccount);
        var capitalReport = BuildCapitalLedger(deskAccount, opStatus, cohortStatus, cohortPanels, isolatedSymbols, isolatedSet, jobsReport);

        return new SystemDiagnosticsReport(nowUtc, nyTime, capitalReport, cohortPanels, screenReport, jobsReport);
    }

    /// <summary>
    /// Builds Section A capital, cash, ML budget reservation, margin warning and cross-book symbol collision diagnostics.
    /// Live <paramref name="deskAccount"/> cash already reflects settled broker holdings (<c>deployedMl</c>), so only
    /// unsettled staged/working ML buys (<c>stagedMl</c>) reduce projected remaining cash.
    /// </summary>
    private CapitalLedgerDiagnostic BuildCapitalLedger(
        DeskAccount deskAccount,
        OperationalStatusSnapshot opStatus,
        CohortPaperStatus? cohortStatus,
        IReadOnlyList<CohortDiagnosticPanel> cohortPanels,
        IReadOnlyList<string> isolatedSymbols,
        IReadOnlySet<string> isolatedSet,
        IReadOnlyList<PaperJobDiagnostic> jobs)
    {
        var configuredBudget = cohortPaperOptions?.Sleeves.Where(s => s.Enabled)
            // A part that may not buy needs no more money than it already uses.
            .Sum(s => s.AllowNewEntries ? s.BudgetUsd : cohortStatus?.Sleeves.FirstOrDefault(status => status.Cohort == s.Cohort)?.DeployedMarketValueUsd ?? 0m) ?? 0m;
        var holdingsBySymbol = deskAccount.Holdings
            .Where(h => h.Quantity != 0m)
            .GroupBy(h => h.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var deployedMl = ComputeSettledMlDeployedUsd(deskAccount.Available, holdingsBySymbol, cohortStatus);
        var stagedMl = cohortPanels
            .Where(panel => panel.SleeveRole is "PAPER LIVE" or "DRY-RUN")
            .Sum(panel => panel.EstimatedStagedBuyUsd);
        decimal? projectedCash = deskAccount.Cash is { } cash ? cash - stagedMl : null;
        var marginWarning = BuildMarginWarning(deskAccount.Cash, configuredBudget, deployedMl, stagedMl, projectedCash);
        var collisions = DetectSymbolCollisions(deskAccount, cohortStatus, isolatedSet, jobs);

        var mode = cohortPaperOptions is null ? "NOT CONFIGURED"
            : !cohortPaperOptions.Enabled ? "DISABLED"
            : cohortPaperOptions.DryRun ? "DRY-RUN" : "PAPER LIVE";
        var window = cohortStatus?.MarketWindow ?? (cohortPaperOptions?.Enabled == true ? "initializing" : "disabled");
        var buyingPower = deskAccount.Available
            ? (opStatus.BuyingPower ?? cohortStatus?.BuyingPowerUsd)
            : opStatus.BuyingPower;

        return new CapitalLedgerDiagnostic(
            AccountAvailable: deskAccount.Available,
            AccountDetail: deskAccount.Detail,
            CashUsd: deskAccount.Cash,
            InvestedUsd: deskAccount.Invested,
            EquityUsd: opStatus.Equity,
            BuyingPowerUsd: buyingPower,
            MarketSession: opStatus.MarketSession,
            MarketSessionDetail: opStatus.MarketSessionDetail,
            AdmissionStatus: opStatus.AdmissionStatus,
            AdmissionDetail: opStatus.AdmissionDetail,
            CohortPaperMode: mode,
            CohortMarketWindow: window,
            ConfiguredMlBudgetUsd: configuredBudget,
            DeployedMlUsd: deployedMl,
            StagedMlTargetUsd: stagedMl,
            ProjectedCashAfterMlUsd: projectedCash,
            MarginWarning: marginWarning,
            BrokerHoldings: deskAccount.Holdings,
            IsolatedSymbols: isolatedSymbols,
            SymbolCollisions: collisions);
    }

    /// <summary>
    /// Computes settled ML deployed market value from sleeve lots backed by live broker holdings so working unfilled
    /// today-entry limit orders are counted once in <c>StagedMlTargetUsd</c> rather than in both deployed and staged totals.
    /// </summary>
    private static decimal ComputeSettledMlDeployedUsd(
        bool accountAvailable,
        IReadOnlyDictionary<string, DeskHolding> holdingsBySymbol,
        CohortPaperStatus? cohortStatus)
    {
        if (cohortStatus is null) return 0m;
        if (!accountAvailable)
        {
            return cohortStatus.Sleeves.Sum(s => s.DeployedMarketValueUsd);
        }

        decimal total = 0m;
        foreach (var sleeve in cohortStatus.Sleeves)
        {
            foreach (var lot in sleeve.HeldLots)
            {
                if (!holdingsBySymbol.TryGetValue(lot.Symbol, out var holding) || holding.Quantity == 0m)
                    continue;
                var perShare = holding.MarketValue is { } mv && Math.Abs(holding.Quantity) > 0m
                    ? Math.Abs(mv) / Math.Abs(holding.Quantity)
                    : lot.EntryPrice;
                total += Math.Round(perShare * lot.Quantity, 2);
            }
        }
        return total;
    }

    /// <summary>
    /// Returns a plain-English margin warning when unsettled staged ML buys or remaining undeployed configured ML budget
    /// (<c>configuredBudgetUsd - deployedMlUsd</c>) exceeds current settled broker cash.
    /// </summary>
    private static string? BuildMarginWarning(
        decimal? cashUsd,
        decimal configuredBudgetUsd,
        decimal deployedMlUsd,
        decimal stagedMlUsd,
        decimal? projectedCashAfterMlUsd)
    {
        if (cashUsd is not { } cash || configuredBudgetUsd <= 0m) return null;
        var remainingConfiguredBudget = Math.Max(0m, configuredBudgetUsd - deployedMlUsd);
        if (projectedCashAfterMlUsd is < 0m)
        {
            return String.Create(CultureInfo.InvariantCulture,
                $"Unsettled staged/working ML buys (${stagedMlUsd:N2}) exceed available broker cash (${cash:N2}) by ${Math.Abs(projectedCashAfterMlUsd.Value):N2} and would draw margin buying power.");
        }
        if (remainingConfiguredBudget > cash)
        {
            return String.Create(CultureInfo.InvariantCulture,
                $"Configured ML sleeve budgets total ${configuredBudgetUsd:N2} (${remainingConfiguredBudget:N2} remaining undeployed after ${deployedMlUsd:N2} deployed), which exceeds available broker cash (${cash:N2}) by ${remainingConfiguredBudget - cash:N2}. Current unsettled staged ML target is ${stagedMlUsd:N2} (projected cash ${projectedCashAfterMlUsd:N2}), so filling all configured slots would draw margin.");
        }
        return null;
    }

    /// <summary>Detects any ticker overlap across ML cohort sleeves, the isolated ledger, broker holdings and running technical jobs.</summary>
    private static IReadOnlyList<string> DetectSymbolCollisions(
        DeskAccount deskAccount,
        CohortPaperStatus? cohortStatus,
        IReadOnlySet<string> isolatedSet,
        IReadOnlyList<PaperJobDiagnostic> jobs)
    {
        var collisions = new List<string>();
        var sleevesByStockSymbol = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var sleevesByAnyLotSymbol = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var sleeve in cohortStatus?.Sleeves ?? [])
        {
            foreach (var lot in sleeve.HeldLots)
            {
                if (!sleevesByAnyLotSymbol.TryGetValue(lot.Symbol, out var anyOwners))
                {
                    anyOwners = [];
                    sleevesByAnyLotSymbol[lot.Symbol] = anyOwners;
                }
                anyOwners.Add(sleeve.Cohort);

                // Defensive ETF (e.g. SPY) may be co-owned across sleeves during macro stress; individual stock lots must never overlap.
                if (!lot.IsDefensiveAsset)
                {
                    if (!sleevesByStockSymbol.TryGetValue(lot.Symbol, out var stockOwners))
                    {
                        stockOwners = [];
                        sleevesByStockSymbol[lot.Symbol] = stockOwners;
                    }
                    stockOwners.Add(sleeve.Cohort);
                }

                if (!isolatedSet.Contains(lot.Symbol))
                {
                    collisions.Add($"{lot.Symbol} is held by ML sleeve '{sleeve.Cohort}' but is missing from IIsolatedSleeveSymbolLedger.");
                }
            }
        }

        foreach (var (symbol, owners) in sleevesByStockSymbol)
        {
            if (owners.Count > 1)
            {
                collisions.Add($"{symbol} is claimed by multiple ML cohort sleeves ({String.Join(", ", owners)}).");
            }
        }

        foreach (var job in jobs)
        {
            foreach (var posSymbol in job.OpenPositionSymbols)
            {
                if (isolatedSet.Contains(posSymbol))
                {
                    collisions.Add($"{posSymbol} has an open position in technical paper job '{job.RunName}' while reserved in the isolated ML sleeve ledger.");
                }
            }
        }

        foreach (var holding in deskAccount.Holdings)
        {
            if (holding.Quantity != 0m && sleevesByAnyLotSymbol.TryGetValue(holding.Symbol, out var mlOwners) && !isolatedSet.Contains(holding.Symbol))
            {
                collisions.Add(String.Create(CultureInfo.InvariantCulture,
                    $"{holding.Symbol} is held at broker ({holding.Quantity:0.##} sh) and in ML sleeve ({String.Join(", ", mlOwners)}) without isolated-ledger reservation."));
            }
        }

        return collisions.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Projects all three Market Predictor cohorts (<c>sp500</c>, <c>midcap_liquid</c>, <c>catalyst_earnings</c>) for Section B.</summary>
    private IReadOnlyList<CohortDiagnosticPanel> ProjectCohortPanels(
        IReadOnlyDictionary<string, CohortShadowShortlist> shortlists,
        CohortPaperStatus? cohortStatus,
        IReadOnlySet<string> isolatedSet,
        DeskAccount deskAccount)
    {
        var settledBrokerHoldings = deskAccount.Holdings
            .Where(h => h.Quantity != 0m)
            .Select(h => h.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var nonIsolatedHoldings = deskAccount.Holdings
            .Where(h => h.Quantity != 0m && !isolatedSet.Contains(h.Symbol))
            .Select(h => h.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return MarketPredictorCohorts.All
            .Select(cohort => ProjectSingleCohortPanel(cohort, shortlists[cohort], cohortStatus, settledBrokerHoldings, nonIsolatedHoldings))
            .ToArray();
    }

    /// <summary>Builds one cohort panel joining the live shadow snapshot with same-snapshot <c>CohortPaper</c> sleeve state.</summary>
    private CohortDiagnosticPanel ProjectSingleCohortPanel(
        string cohort,
        CohortShadowShortlist shortlist,
        CohortPaperStatus? cohortStatus,
        IReadOnlySet<string> settledBrokerHoldings,
        IReadOnlySet<string> nonIsolatedHoldings)
    {
        var sleeveCfg = cohortPaperOptions?.Sleeves.FirstOrDefault(s => s.Cohort.Equals(cohort, StringComparison.OrdinalIgnoreCase));
        var sleeveStatus = cohortStatus?.Sleeves.FirstOrDefault(s => s.Cohort.Equals(cohort, StringComparison.OrdinalIgnoreCase));
        var displayName = sleeveCfg?.DisplayName ?? DefaultCohortDisplayName(cohort);
        var role = ResolveSleeveRole(sleeveCfg);
        var macro = shortlist.MacroRegime;

        var sameSnapshot = shortlist.IsAvailable &&
            sleeveStatus is not null &&
            String.Equals(sleeveStatus.SnapshotManifestSha256, shortlist.SnapshotManifestSha256, StringComparison.Ordinal);
        var usableSameStatus = sameSnapshot && sleeveStatus!.State is not ("disabled" or "signal_unavailable");

        var macroStress = shortlist.IsAvailable
            ? (usableSameStatus
                ? sleeveStatus!.MacroStressActive
                : CohortPaperExecutionEngine.IsMacroStressActive(cohort, shortlist, null))
            : false;
        var isApprovedModel = cohortPaperOptions?.IsApprovedModel(shortlist);

        var heldLots = sleeveStatus?.HeldLots ?? [];
        var deployedUsd = sleeveStatus?.DeployedMarketValueUsd ?? 0m;
        var otherSleeveStockOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var otherSleeve in cohortStatus?.Sleeves ?? [])
        {
            if (otherSleeve.Cohort.Equals(cohort, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var lot in otherSleeve.HeldLots.Where(l => !l.IsDefensiveAsset))
            {
                otherSleeveStockOwners.TryAdd(lot.Symbol, otherSleeve.Cohort);
            }
        }

        var (rows, stagedUsd) = ProjectCohortCandidates(
            shortlist,
            sleeveCfg,
            sameSnapshot ? sleeveStatus : null,
            heldLots,
            role,
            cohortStatus?.MarketWindow ?? "closed_monitoring_only",
            macroStress,
            isApprovedModel == true,
            deployedUsd,
            settledBrokerHoldings,
            nonIsolatedHoldings,
            otherSleeveStockOwners);

        return new CohortDiagnosticPanel(
            Cohort: cohort,
            DisplayName: displayName,
            SleeveRole: role,
            IsAvailable: shortlist.IsAvailable,
            AvailabilityStatus: shortlist.AvailabilityStatus,
            AvailabilityReason: shortlist.AvailabilityReason,
            DecisionDate: shortlist.IsAvailable ? shortlist.DecisionDate : sleeveStatus?.DecisionDate,
            IntendedEntryDate: shortlist.IsAvailable ? shortlist.IntendedEntryDate : sleeveStatus?.IntendedEntryDate,
            SnapshotManifestSha256: shortlist.IsAvailable ? shortlist.SnapshotManifestSha256 : sleeveStatus?.SnapshotManifestSha256,
            IsApprovedModel: isApprovedModel,
            MacroStressActive: macroStress,
            Macro2Of3Stress: macro?.Macro2Of3Stress,
            VixBackwardation: macro?.VixBackwardation,
            FinraDtcCoveredSymbols: macro?.FinraDtcCoveredSymbols,
            FinraDtcVetoCount: macro?.FinraDtcVetoCount,
            ActiveExclusionsCount: macro?.ActiveExclusionsCount,
            BarsAudit: macro?.BarsAudit,
            NewsAudit: macro?.NewsAudit,
            ConfiguredBudgetUsd: sleeveCfg?.BudgetUsd,
            DeployedUsd: deployedUsd,
            EstimatedStagedBuyUsd: stagedUsd,
            HeldLotCount: heldLots.Count,
            MaxPositions: sleeveCfg?.MaxPositions,
            SleeveState: sleeveStatus?.State,
            SleeveDetail: sleeveStatus is null or { State: "disabled" } ? sleeveStatus?.Detail
                : $"{AutomaticBuyerState.DescribePart(sleeveStatus, cohortStatus!.MarketWindow != "closed_monitoring_only")} {sleeveStatus.Detail}",
            HeldLots: heldLots,
            Candidates: rows);
    }

    /// <summary>Computes read-only candidate rows and unsettled staged BUY capital for one cohort shortlist.</summary>
    private (IReadOnlyList<CohortCandidateDiagnosticRow> Rows, decimal StagedUsd) ProjectCohortCandidates(
        CohortShadowShortlist shortlist,
        CohortSleeveConfig? sleeveCfg,
        CohortSleeveStatus? sameSnapshotStatus,
        IReadOnlyList<CohortHeldLot> currentHeldLots,
        string sleeveRole,
        string marketWindow,
        bool macroStressActive,
        bool isApprovedModel,
        decimal deployedUsd,
        IReadOnlySet<string> settledBrokerHoldings,
        IReadOnlySet<string> nonIsolatedHoldings,
        IReadOnlyDictionary<string, string> otherSleeveStockOwners)
    {
        var candidates = shortlist.Candidates ?? [];
        if (candidates.Count == 0) return ([], 0m);

        var actionsBySymbol = sameSnapshotStatus is not null
            ? sameSnapshotStatus.Actions
                .GroupBy(a => a.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, CohortPlannedAction>(StringComparer.OrdinalIgnoreCase);

        var currentHeldSymbols = currentHeldLots
            .Select(l => l.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentLotNotionals = currentHeldLots
            .GroupBy(l => l.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Math.Round(g.Sum(l => l.Quantity * l.EntryPrice), 2), StringComparer.OrdinalIgnoreCase);
        var heldStockCount = currentHeldLots.Count(l => !l.IsDefensiveAsset);
        var activeSleeve = sleeveCfg is { Enabled: true, MaxPositions: > 0 };
        var openSlots = activeSleeve ? Math.Max(0, sleeveCfg!.MaxPositions - heldStockCount) : 0;
        var remainingBudget = activeSleeve ? Math.Max(0m, sleeveCfg!.BudgetUsd - deployedUsd) : 0m;
        var perNameCap = activeSleeve
            ? Math.Min(sleeveCfg!.BudgetUsd * sleeveCfg.MaxSinglePositionWeight, sleeveCfg.BudgetUsd / sleeveCfg.MaxPositions)
            : 0m;

        var ctx = new CohortProjectionContext(
            SleeveConfig: sleeveCfg,
            SleeveRole: sleeveRole,
            MarketWindow: marketWindow,
            MacroStressActive: macroStressActive,
            IsApprovedModel: isApprovedModel,
            PerNameCapUsd: perNameCap,
            CurrentSleeveHeldSymbols: currentHeldSymbols,
            CurrentSleeveLotNotionalBySymbol: currentLotNotionals,
            OtherSleeveStockOwners: otherSleeveStockOwners,
            SettledBrokerHoldings: settledBrokerHoldings,
            NonIsolatedHoldings: nonIsolatedHoldings);

        var rows = new List<CohortCandidateDiagnosticRow>(candidates.Count);
        var stagedUsd = 0m;

        foreach (var cand in candidates)
        {
            var assessment = AssessCandidateDisposition(
                cand, ctx, actionsBySymbol.GetValueOrDefault(cand.Ticker), openSlots, remainingBudget);
            rows.Add(assessment.Row);
            stagedUsd += assessment.StagedNotionalUsd;
            remainingBudget = Math.Max(0m, remainingBudget - assessment.BudgetConsumedUsd);
            openSlots = Math.Max(0, openSlots - assessment.SlotsConsumed);
        }

        return (rows, stagedUsd);
    }

    /// <summary>Pure evaluator returning one candidate's read-only disposition and any unsettled budget/slot consumption.</summary>
    private CandidateDispositionAssessment AssessCandidateDisposition(
        CohortShadowCandidate cand,
        CohortProjectionContext ctx,
        CohortPlannedAction? liveAction,
        int openSlots,
        decimal remainingBudget)
    {
        if (ctx.SleeveConfig is not { } sleeveCfg)
        {
            return new(BuildCandidateRow(cand, "Advisory only", "neutral",
                "Research-only cohort (not bound to an automated CohortPaper sleeve).", null, null), 0m, 0m, 0);
        }
        if (!sleeveCfg.Enabled || ctx.SleeveRole == "DISABLED" || sleeveCfg.MaxPositions <= 0)
        {
            return new(BuildCandidateRow(cand, "Sleeve disabled", "neutral",
                "CohortPaper automation or this sleeve is disabled in configuration.", null, null), 0m, 0m, 0);
        }

        var inCurrentLots = ctx.CurrentSleeveHeldSymbols.Contains(cand.Ticker);
        var isSettledAtBroker = ctx.SettledBrokerHoldings.Contains(cand.Ticker);

        // 1. Live engine working/submitted/planned BUY action on the exact current snapshot.
        if (liveAction is { Side: "buy", Status: "submitted" or "existing" or "planned", LimitPrice: > 0m })
        {
            var notional = Math.Round(liveAction.WholeQuantity * liveAction.LimitPrice.Value, 2);
            var unsettledNotional = isSettledAtBroker ? 0m : notional;
            var budgetUsed = inCurrentLots ? 0m : notional;
            var slotsUsed = inCurrentLots ? 0 : 1;
            var row = BuildCandidateRow(
                cand,
                $"{liveAction.Status.ToUpperInvariant()} BUY ({liveAction.WholeQuantity} sh)",
                "pass",
                String.Create(CultureInfo.InvariantCulture, $"Limit ${liveAction.LimitPrice:0.00} · {liveAction.Reason}"),
                unsettledNotional > 0m ? unsettledNotional : null,
                liveAction.StopLossPrice);
            return new(row, unsettledNotional, budgetUsed, slotsUsed);
        }

        // 2. Lot held in this sleeve: if settled at broker it has zero remaining cash demand; if still an unfilled working order
        // (e.g. submitted on a prior poll without a matching action on this tick), count its entry notional as unsettled staged demand.
        if (inCurrentLots)
        {
            if (!isSettledAtBroker && ctx.CurrentSleeveLotNotionalBySymbol.TryGetValue(cand.Ticker, out var pendingLotNotional) && pendingLotNotional > 0m)
            {
                return new(BuildCandidateRow(cand, "Working BUY lot (unfilled)", "pass",
                    $"Submitted lot recorded in {sleeveCfg.Cohort}, awaiting broker fill.", pendingLotNotional, null),
                    pendingLotNotional, 0m, 0);
            }
            return new(BuildCandidateRow(cand, "Held in sleeve", "pass",
                $"Active settled lot held in {sleeveCfg.Cohort}.", null, null), 0m, 0m, 0);
        }

        // 3. Cross-sleeve stock reservation (checked after current sleeve so co-owned symbols never misclassify).
        if (ctx.OtherSleeveStockOwners.TryGetValue(cand.Ticker, out var otherOwner))
        {
            return new(BuildCandidateRow(cand, "Skip: owned_by_other_sleeve", "warn",
                $"Reserved by isolated sleeve '{otherOwner}'.", null, null), 0m, 0m, 0);
        }

        if (!sleeveCfg.AllowNewEntries)
        {
            return new(BuildCandidateRow(cand, "No new buys", "neutral",
                "Buying is off for this part of the automatic buyer; it only looks after what it holds.", null, null), 0m, 0m, 0);
        }

        // 4. Macro stress shield and the check for the approved model.
        if (ctx.MacroStressActive)
        {
            return new(BuildCandidateRow(cand, $"Macro shield -> {sleeveCfg.DefensiveAsset}", "warn",
                $"Macro stress shield active; sleeve holds or parks in {sleeveCfg.DefensiveAsset} instead of stock entries.", null, null), 0m, 0m, 0);
        }
        if (!ctx.IsApprovedModel)
        {
            return new(BuildCandidateRow(cand, "Other model", "fail",
                "The list does not come from the approved model, so nothing is bought from it.", null, null), 0m, 0m, 0);
        }

        // 5. Same-snapshot engine hard skips (eligibility/order conflicts, insufficient share budget, or active-window quote/collar skips).
        if (liveAction is { Status: "skipped" } && IsBindingEngineSkip(liveAction, ctx.MarketWindow))
        {
            return new(BuildCandidateRow(cand, $"Skip: {liveAction.Reason}", "warn",
                $"CohortPaper engine skipped entry ({liveAction.Reason}).", null, null), 0m, 0m, 0);
        }

        // 6. Foreign non-isolated broker holding or signal/guardrail veto.
        if (ctx.NonIsolatedHoldings.Contains(cand.Ticker))
        {
            return new(BuildCandidateRow(cand, "Skip: foreign_open_position_conflict", "warn",
                "Symbol is currently held outside isolated ML sleeves at the broker.", null, null), 0m, 0m, 0);
        }
        if (CohortPaperExecutionEngine.EvaluateSignalEligibility(sleeveCfg, cand) is { } rejection)
        {
            return new(BuildCandidateRow(cand, $"Veto / skip: {rejection}", "warn",
                DescribeCandidateRejection(cand, rejection), null, null), 0m, 0m, 0);
        }
        if (openSlots <= 0)
        {
            return new(BuildCandidateRow(cand, "Skip: max_positions_full", "neutral",
                $"All {sleeveCfg.MaxPositions} sleeve slots are already filled or staged.", null, null), 0m, 0m, 0);
        }
        if (remainingBudget < 500m)
        {
            return new(BuildCandidateRow(cand, "Skip: sleeve_budget_exhausted", "neutral",
                "Remaining sleeve budget is below the $500 minimum entry threshold.", null, null), 0m, 0m, 0);
        }

        // 7. Eligible BUY staged for the 09:45 NY opening window.
        var targetUsd = Math.Round(Math.Min(ctx.PerNameCapUsd, remainingBudget), 2);
        var stopDistPct = CohortPaperExecutionEngine.ComputeStopDistancePct(sleeveCfg, cand.Atr14Pct);
        decimal? estStop = cand.RefCloseUsd is > 0m
            ? Math.Floor(cand.RefCloseUsd.Value * (1m - stopDistPct) * 100m) / 100m
            : null;
        var label = ctx.SleeveRole == "PAPER LIVE" ? "Staged BUY (09:45 NY)" : "Preview BUY (dry-run)";
        var preOpenQuoteNote = liveAction is { Status: "skipped" } ? $" · pre-open quote: {liveAction.Reason}" : String.Empty;
        var detail = String.Create(CultureInfo.InvariantCulture,
            $"Target ${targetUsd:N0} · collar {FormatSignedPct(cand.MaxUnfavorableGapPct ?? cohortPaperOptions?.MaxAdverseGapPct)}..{FormatSignedPct(cand.MaxChaseGapPct ?? cohortPaperOptions?.MaxChaseGapPct)} · {sleeveCfg.CatastrophicStopAtrMultiple:0.0}x ATR stop ({stopDistPct:P1}){preOpenQuoteNote}");

        return new(BuildCandidateRow(cand, label, "pass", detail, targetUsd, estStop), targetUsd, targetUsd, 1);
    }

    /// <summary>
    /// Distinguishes binding engine skips (signal/conflict skips, insufficient share budget, or regular-session quote/gap skips)
    /// from closed-market quote checks so pre-open BUY targets remain visible overnight.
    /// </summary>
    private static bool IsBindingEngineSkip(CohortPlannedAction action, string marketWindow) =>
        String.Equals(action.Side, "skip", StringComparison.OrdinalIgnoreCase) ||
        String.Equals(action.Reason, "insufficient_budget_for_whole_share", StringComparison.OrdinalIgnoreCase) ||
        String.Equals(marketWindow, "regular_execution_window", StringComparison.OrdinalIgnoreCase);

    /// <summary>Maps a shadow candidate and computed disposition into a view record without coercing nullable fields.</summary>
    private static CohortCandidateDiagnosticRow BuildCandidateRow(
        CohortShadowCandidate cand,
        string disposition,
        string tone,
        string detail,
        decimal? targetUsd,
        decimal? stopUsd) => new(
            Rank: cand.Rank,
            Ticker: cand.Ticker,
            Sector: cand.Sector,
            Score: cand.Score,
            CombinedSignalAction: cand.CombinedSignalAction,
            RefCloseUsd: cand.RefCloseUsd,
            Atr14Pct: cand.Atr14Pct,
            FinraDaysToCover: cand.FinraDaysToCover,
            FinraDtcVeto: cand.FinraDtcVeto,
            OvernightEarningsBinary: cand.OvernightEarningsBinary,
            UpcomingEarningsDate: cand.UpcomingEarningsDate,
            MaxUnfavorableGapPct: cand.MaxUnfavorableGapPct,
            MaxChaseGapPct: cand.MaxChaseGapPct,
            CatalystState: cand.CatalystNewsSignal?.State,
            Disposition: disposition,
            DispositionTone: tone,
            Detail: detail,
            EstimatedTargetUsd: targetUsd,
            EstimatedStopUsd: stopUsd);

    /// <summary>Formats a human-readable explanation for a candidate's signal or guardrail skip code.</summary>
    private static string DescribeCandidateRejection(CohortShadowCandidate cand, string rejection)
    {
        var reasons = cand.CatalystNewsSignal?.Reasons is { Count: > 0 } list ? $" ({String.Join(", ", list)})" : String.Empty;
        return rejection switch
        {
            "overnight_earnings_binary" => $"Overnight/imminent earnings binary gate ({cand.UpcomingEarningsDate ?? "scheduled"}).{reasons}",
            "negative_catalyst" => $"Negative news, filing or shock trigger ({cand.CatalystNewsSignal?.State ?? "veto"}).{reasons}",
            "binary_biotech" => "Excluded under binary biotech policy.",
            _ => $"Disqualified by {rejection}.{reasons}"
        };
    }

    /// <summary>Reads and projects Section C from <see cref="AfterCloseStrategyScreenService"/> without triggering a capture.</summary>
    private async Task<AfterCloseScreenDiagnostic> ReadAfterCloseScreenAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        if (afterCloseScreen is null)
        {
            return new AfterCloseScreenDiagnostic(false, "not configured", null, null, null, null, null, null, null, 0,
                null, null, null, null, "After-close strategy screen service is not registered.", []);
        }

        var review = await afterCloseScreen.LoadAsync(nowUtc, nextSessionForReview: true, ct);
        var snap = review.Screen;
        string? inspectionError = null;
        if (snap is null)
        {
            try
            {
                snap = await afterCloseScreen.GetLatestAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Diagnostics could not read latest after-close screen attempt.");
                inspectionError = $"Could not read previous saved screen attempts: {ex.Message}";
            }
        }

        if (snap is null)
        {
            return new AfterCloseScreenDiagnostic(
                Available: false,
                StateLabel: "unavailable",
                SourceSessionDate: review.SourceSessionDate,
                TargetSessionDate: review.TargetSessionDate,
                CaptureWindowStartUtc: review.CaptureStartUtc,
                TargetOpenUtc: review.TargetOpenUtc,
                CompletedAtUtc: null,
                FinvizRequestedAtUtc: null,
                FinvizReceivedAtUtc: null,
                FinvizTotalRows: 0,
                BreadthPctAboveSma50: null,
                BreadthAboveSma50Count: null,
                BreadthLiquidCount: null,
                EvidenceHash: null,
                RefusalReason: inspectionError ?? review.RefusalReason ?? "No after-close Finviz + Alpaca SIP screen has been saved yet.",
                Profiles: []);
        }

        var isReviewed = review.Screen?.RunId == snap.RunId;
        var profiles = ProjectAfterCloseProfiles(snap, review, isReviewed);
        var verifiedCount = profiles.Count(p => p.IsVerified);
        var stateLabel = verifiedCount > 0
            ? verifiedCount == profiles.Count ? "verified" : "partial"
            : snap.Status == "failed" ? "failed" : "unverified";

        return new AfterCloseScreenDiagnostic(
            Available: true,
            StateLabel: stateLabel,
            SourceSessionDate: snap.SourceSessionDate ?? review.SourceSessionDate,
            TargetSessionDate: snap.TargetSessionDate == default ? review.TargetSessionDate : snap.TargetSessionDate,
            CaptureWindowStartUtc: review.CaptureStartUtc,
            TargetOpenUtc: review.TargetOpenUtc ?? snap.Evidence?.TargetOpenUtc,
            CompletedAtUtc: snap.CompletedAtUtc ?? (snap.CapturedAtUtc == default ? null : snap.CapturedAtUtc),
            FinvizRequestedAtUtc: snap.Evidence?.FinvizRequestedAtUtc,
            FinvizReceivedAtUtc: snap.Evidence?.FinvizReceivedAtUtc,
            FinvizTotalRows: snap.FinvizTotalRows,
            BreadthPctAboveSma50: snap.Breadth?.PctAboveSma50,
            BreadthAboveSma50Count: snap.Breadth?.AboveSma50Count,
            BreadthLiquidCount: snap.Breadth?.LiquidCount,
            EvidenceHash: snap.EvidenceHash,
            RefusalReason: review.RefusalReason ?? snap.FailureReason ?? snap.RejectedEvidenceReason,
            Profiles: profiles);
    }

    /// <summary>Projects each profile inside a sealed after-close screen with its verification state and ranked members.</summary>
    private static IReadOnlyList<AfterCloseProfileDiagnostic> ProjectAfterCloseProfiles(
        SealedAfterCloseScreen snap,
        VerifiedAfterCloseScreen review,
        bool isReviewed)
    {
        return snap.Profiles.Select(p =>
        {
            var reason = isReviewed ? review.GetProfileRefusal(p) : p.FailureReason ?? review.RefusalReason;
            var verified = isReviewed && reason is null;
            var label = verified ? (p.IsVerifiedEmpty ? "verified empty" : "verified") : "unavailable";
            return new AfterCloseProfileDiagnostic(
                ProfileId: p.ProfileId,
                Strategies: p.Strategies,
                IsVerified: verified,
                StateLabel: label,
                FinvizPreFilterCount: p.FinvizPreFilterCount,
                AlpacaVerifiedCount: p.AlpacaVerifiedCount,
                RefusalReason: reason,
                VerifiedMembers: p.VerifiedMembers);
        }).ToArray();
    }

    /// <summary>Projects up to 10 running or recent durable technical paper jobs for Section D.</summary>
    private async Task<IReadOnlyList<PaperJobDiagnostic>> ProjectPaperJobsAsync(DeskAccount deskAccount, CancellationToken ct)
    {
        if (paperJobs is null) return [];
        var snapshots = paperJobs.List().Take(10).ToArray();
        var results = new List<PaperJobDiagnostic>(snapshots.Length);
        var hasBrokerHoldings = deskAccount.Holdings.Any(h => h.Quantity != 0m);

        foreach (var job in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await ProjectSinglePaperJobAsync(job, hasBrokerHoldings, ct));
        }
        return results;
    }

    /// <summary>Builds one paper job's diagnostic card including config limits, membership review and recent audit counts.</summary>
    private async Task<PaperJobDiagnostic> ProjectSinglePaperJobAsync(
        BacktestJobSnapshot job,
        bool hasBrokerHoldings,
        CancellationToken ct)
    {
        RunConfigSummary? cfg = null;
        try
        {
            cfg = configCatalog?.GetConfig(job.ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Historical generated config may no longer exist on disk; durable job metadata remains authoritative.
        }

        PaperMembershipReview? membership = null;
        try
        {
            membership = paperJobs is not null ? await paperJobs.GetMembershipReviewAsync(job.JobId, ct) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Diagnostics could not read membership review for paper job {JobId}.", job.JobId);
        }

        IReadOnlyList<string> openPositions = [];
        var isActive = String.Equals(job.Status, "running", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(job.Status, "starting", StringComparison.OrdinalIgnoreCase);
        if (hasBrokerHoldings && isActive && paperJobs is not null)
        {
            try
            {
                var positions = await paperJobs.GetOpenPositionsAsync(job.JobId);
                openPositions = positions.Select(p => p.Ticker).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Diagnostics could not read open positions for paper job {JobId}.", job.JobId);
            }
        }

        IReadOnlyList<DecisionAuditRecord> audits = [];
        if (paperRunViews is not null)
        {
            try
            {
                audits = await paperRunViews.LoadRecentAuditsAsync(job, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Diagnostics could not read recent decision audits for paper job {JobId}.", job.JobId);
            }
        }

        var (accepted, rejected, noSignal, topRejections) = SummarizeDecisionAudits(audits);
        var strategySummary = cfg?.Strategies is { Count: > 0 } list
            ? String.Join(", ", list.Select(s => $"{s.Definition.StrategyId}@{s.Identity.SemanticVersion}"))
            : membership?.StrategyScreen?.Strategy is { } stratRef
                ? $"{stratRef.StrategyId}@{stratRef.SemanticVersion}"
                : null;

        return new PaperJobDiagnostic(
            JobId: job.JobId,
            RunName: job.RunName,
            Status: job.Status,
            CurrentStage: job.CurrentStage,
            CreatedAt: job.CreatedAt,
            StartedAt: job.StartedAt,
            FinishedAt: job.FinishedAt,
            ErrorMessage: job.ErrorMessage,
            CompletedTickerCount: job.CompletedTickerCount,
            TotalTickerCount: job.TotalTickerCount,
            StrategySummary: strategySummary,
            StartingCapitalUsd: cfg?.Config.Portfolio.StartingCapital,
            MaxConcurrentPositions: cfg?.Config.Portfolio.MaxConcurrentPositions,
            PipelineHealthSummary: SummarizePipelineHealth(job.PaperPipelineHealth),
            EntriesStopped: job.PaperPipelineHealth?.EntriesStopped == true,
            LastPipelineFailure: job.PaperPipelineHealth?.EntryStopReason ?? job.PaperPipelineHealth?.LastFailure,
            MembershipReview: membership,
            OpenPositionSymbols: openPositions,
            AcceptedAuditCount: accepted,
            RejectedAuditCount: rejected,
            NoSignalAuditCount: noSignal,
            TopRejections: topRejections);
    }

    /// <summary>Summarizes <see cref="LivePipelineHealth"/> into a concise operator status phrase.</summary>
    private static string SummarizePipelineHealth(LivePipelineHealth? health)
    {
        if (health is null) return "normal (no poll failures)";
        if (health.EntriesStopped)
            return $"entries stopped ({health.EntryStopReason ?? "threshold reached"})";
        if (health.ConsecutiveFailingPolls > 0)
            return $"{health.ConsecutiveFailingPolls} consecutive failing poll(s)";
        if (health.FailureCount > 0)
            return $"healthy ({health.FailureCount} prior transient failure(s))";
        return "healthy (0 poll failures)";
    }

    /// <summary>Aggregates the latest 50 decision audit rows into Accepted, Rejected, NoSignal and top 6 rejection reasons.</summary>
    private static (int Accepted, int Rejected, int NoSignal, IReadOnlyList<GateRejectionCount> TopRejections) SummarizeDecisionAudits(
        IReadOnlyList<DecisionAuditRecord> audits)
    {
        var accepted = 0;
        var rejected = 0;
        var noSignal = 0;
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var record in audits)
        {
            if (String.Equals(record.Decision, "Accepted", StringComparison.OrdinalIgnoreCase))
            {
                accepted++;
            }
            else if (String.Equals(record.Decision, "Rejected", StringComparison.OrdinalIgnoreCase))
            {
                rejected++;
                var key = String.IsNullOrWhiteSpace(record.RejectionReason) ? "unspecified_rejection" : record.RejectionReason.Trim();
                reasons[key] = reasons.GetValueOrDefault(key) + 1;
            }
            else
            {
                noSignal++;
            }
        }

        var top = reasons
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(6)
            .Select(kv => new GateRejectionCount(kv.Key, kv.Value))
            .ToArray();

        return (accepted, rejected, noSignal, top);
    }

    /// <summary>Classifies a cohort's automated sleeve role from <see cref="CohortPaperOptions"/>.</summary>
    private string ResolveSleeveRole(CohortSleeveConfig? sleeveCfg)
    {
        if (sleeveCfg is null) return "ADVISORY ONLY";
        if (cohortPaperOptions is null || !cohortPaperOptions.Enabled || !sleeveCfg.Enabled) return "DISABLED";
        if (!sleeveCfg.AllowNewEntries) return "NO NEW BUYS";
        return cohortPaperOptions.DryRun ? "DRY-RUN" : "PAPER LIVE";
    }

    /// <summary>Fallback display title for cohorts that are not configured as automated <c>CohortPaper</c> sleeves.</summary>
    private static string DefaultCohortDisplayName(string cohort) => cohort switch
    {
        MarketPredictorCohorts.Sp500 => "S&P 500 Two-Signal Momentum",
        MarketPredictorCohorts.MidcapLiquid => "Mid-Cap Liquid (Stage-2 SEC+FRED ML + Macro 2-of-3 + DTC)",
        MarketPredictorCohorts.CatalystEarnings => "Post-Earnings Drift & Catalyst Confirmation",
        _ => cohort
    };

    /// <summary>Formats a nullable decimal fraction as a signed percentage string (e.g. +4.0% or -5.0%).</summary>
    private static string FormatSignedPct(decimal? fraction) =>
        fraction is { } v ? v.ToString("+0.0%;-0.0%;0.0%", CultureInfo.InvariantCulture) : "n/a";

    /// <summary>Resolves the New York exchange timezone across Linux/macOS (<c>America/New_York</c>) and Windows (<c>Eastern Standard Time</c>).</summary>
    private static TimeZoneInfo ResolveNewYorkTimeZone()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        throw new InvalidOperationException("Could not resolve 'America/New_York' or 'Eastern Standard Time' timezone on this host.");
    }
}
