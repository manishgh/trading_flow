using System.Globalization;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>
/// Pure, deterministic, fail-closed cohort paper execution engine.
/// Monitors Market Predictor and owned broker protection 24/7, opens/closes positions only during US regular market hours starting
/// OpeningBufferMinutes (15m -> 09:45 NY) after the bell, uses whole-share collared Day Limit
/// orders with attached OTO protective stops, and isolates each sleeve's capital &amp; symbols.
/// </summary>
public sealed partial class CohortPaperExecutionEngine(
    CohortPaperOptions options,
    ICohortPaperBroker broker,
    ICohortSignalSource signals,
    CohortPaperStateStore stateStore,
    IEntryAdmissionControl admission,
    ICohortEntryLossCheck lossCheck,
    TimeProvider timeProvider,
    ILogger<CohortPaperExecutionEngine> logger,
    CohortDecisionLog? decisions = null)
{
    private const string HoldingsBlockSource = "cohort_paper_holdings";

    // One account read with the lots compared against it, and what does not fit.
    private sealed record HoldingsCheck(CohortAccountSnapshot Account, string WindowName, bool CanSubmitOrders,
        DateOnly SessionDate, IReadOnlyDictionary<string, CohortPositionSnapshot> Positions,
        IReadOnlyList<CohortOrderSnapshot> OpenOrders, CohortPaperStateDocument State,
        List<string> Problems, HashSet<string> UncertainSymbols, CohortMarketSession? Session);

    private readonly SemaphoreSlim cycleGate = new(1, 1);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly HashSet<string> HardExitActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELL_MACRO_PANIC",
        "PARK_SPY_STRESS",
        "SELL_NEGATIVE_NEWS",
        "SELL_TECHNICAL",
        "VETO_NEGATIVE_CATALYST",
        "VETO_HIGH_DTC"
    };

    private static readonly HashSet<string> StressActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELL_MACRO_PANIC",
        "PARK_SPY_STRESS"
    };

    // Manual and hosted polls must never hand off the same protective stop concurrently.
    public async Task<CohortPaperStatus> RunCycleAsync(CancellationToken ct)
    {
        await cycleGate.WaitAsync(ct);
        try
        {
            return await RunExclusiveCycleAsync(ct);
        }
        finally
        {
            cycleGate.Release();
        }
    }

    // Read the bound account and reconcile protection before evaluating sleeve signals.
    private async Task<CohortPaperStatus> RunExclusiveCycleAsync(CancellationToken ct)
    {
        var nowUtc = timeProvider.GetUtcNow();
        if (!options.Enabled)
        {
            return new CohortPaperStatus(false, options.DryRun, nowUtc, "disabled", String.Empty, 0m, [],
                "CohortPaper automation is disabled.");
        }

        if (String.IsNullOrWhiteSpace(options.ExpectedAccountId))
            throw new InvalidOperationException("CohortPaper requires an explicit ExpectedAccountId.");

        BeginDecisionRecord();
        var check = await CheckHoldingsAsync(nowUtc, ct);
        var (account, windowName, canSubmitOrders, nyToday, posBySymbol, openOrders, state, unverifiedProtection, uncertainSymbols, _) = check;
        var heldBefore = state.Sleeves.SelectMany(sleeve => sleeve.Value.Lots.Select(lot => (sleeve.Key, lot))).ToArray();

        var sleeveStatuses = new List<CohortSleeveStatus>();
        var availableBuyingPower = account.BuyingPower;

        foreach (var sleeveCfg in options.Sleeves)
        {
            var sleeveState = GetOrCreateSleeveState(state, sleeveCfg.Cohort);
            if (!sleeveCfg.Enabled)
            {
                sleeveStatuses.Add(BuildStatus(sleeveCfg, sleeveState, posBySymbol, "disabled", false, [],
                    $"Sleeve '{sleeveCfg.Cohort}' is disabled in CohortPaper configuration.", null));
                continue;
            }
            if (!sleeveCfg.AllowNewEntries && !MarketPredictorCohorts.IsStillMade(sleeveCfg.Cohort))
            {
                sleeveStatuses.Add(BuildStatus(sleeveCfg, sleeveState, posBySymbol, "stops_only", false, [],
                    "Market Predictor no longer makes this list. This part buys nothing; its stocks leave only by their stop or by your own sale, a defensive fund only by your own sale.", null));
                continue;
            }
            var status = await ProcessSleeveAsync(
                sleeveCfg,
                sleeveState,
                state,
                posBySymbol,
                openOrders,
                nyToday,
                nowUtc,
                canSubmitOrders && !options.DryRun,
                availableBuyingPower,
                unverifiedProtection,
                uncertainSymbols,
                ct);
            sleeveStatuses.Add(status);
            var newlyPlannedUsd = status.Actions
                .Where(a => a.Side == "buy" && a.Status == "submitted" && a.LimitPrice.HasValue)
                .Sum(a => a.WholeQuantity * a.LimitPrice!.Value);
            availableBuyingPower = Math.Max(0m, availableBuyingPower - newlyPlannedUsd);
        }

        stateStore.Save(state);
        sleeveStatuses = [.. sleeveStatuses.Select(status => AddStopShares(status, state, posBySymbol, openOrders))];
        RecordDecisions(check, sleeveStatuses, heldBefore, nowUtc);

        var totalDeployed = sleeveStatuses.Sum(s => s.DeployedMarketValueUsd);
        var summary = options.DryRun
            ? $"Dry-run ({windowName}): {sleeveStatuses.Count} sleeves evaluated, ${totalDeployed:N0} deployed."
            : $"Live Paper ({windowName}): {sleeveStatuses.Count} sleeves evaluated, ${totalDeployed:N0} deployed.";
        if (unverifiedProtection.Count > 0)
        {
            var detail = String.Join(" ", unverifiedProtection);
            logger.LogWarning("CohortPaper broker share/protection reconciliation: {Detail}", detail);
            summary += $" New buys blocked. {detail}";
        }
        return new CohortPaperStatus(
            Enabled: options.Enabled,
            DryRun: options.DryRun,
            ObservedAtUtc: nowUtc,
            MarketWindow: windowName,
            AccountId: account.AccountId,
            BuyingPowerUsd: account.BuyingPower,
            Sleeves: sleeveStatuses,
            Summary: summary)
        {
            LastCompletedCheckUtc = nowUtc,
            Problems = unverifiedProtection,
            DecisionLogProblem = decisions?.Problem
        };
    }

    // Read the account, then compare every recorded lot and stop with the broker. New entries of the whole site stay
    // blocked while a lot does not fit or the check itself fails, because the main account check skips these stocks.
    private async Task<HoldingsCheck> CheckHoldingsAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        try
        {
            var check = await ReadAndReconcileAsync(nowUtc, ct);
            if (check.Problems.Count > 0)
                BlockEntries("COHORT_PAPER_HOLDINGS_UNVERIFIED", String.Join(" ", check.Problems));
            else
                admission.Clear(HoldingsBlockSource);
            return check;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            BlockEntries("COHORT_PAPER_CHECK_FAILED", $"The automatic buyer could not check its stocks: {ex.Message}");
            throw;
        }
    }

    // Hold new entries until the first check of this process has compared the recorded lots with the broker.
    public void BlockEntriesUntilHoldingsChecked() =>
        BlockEntries("COHORT_PAPER_NOT_CHECKED", "The automatic buyer has not checked its stocks since the site started.");

    // Only automation that keeps its own stops may hold back the rest of the site.
    private void BlockEntries(string code, string detail)
    {
        if (options.Enabled && !options.DryRun)
            admission.Block(HoldingsBlockSource, code, detail, timeProvider.GetUtcNow());
    }

    // Validate the bound paper account, read the session and holdings, and restore missing owned stops.
    private async Task<HoldingsCheck> ReadAndReconcileAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var account = await broker.GetAccountAsync(ct);
        if (!String.Equals(account.AccountId, options.ExpectedAccountId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Account mismatch: expected '{options.ExpectedAccountId}', broker returned '{account.AccountId}'.");
        if (!String.Equals(account.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase) || account.AccountBlocked || account.TradingBlocked)
            throw new InvalidOperationException($"Paper account '{account.AccountId}' is not active/tradable (status={account.Status}).");

        var clock = await broker.GetClockAsync(ct);
        var nyToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.TimestampUtc.UtcDateTime, NewYork));
        var session = await broker.GetSessionAsync(nyToday, ct);
        var (windowName, canSubmitOrders) = ClassifyMarketWindow(clock, session, options.OpeningBufferMinutes, options.ClosingCutoffMinutes);

        var positions = await broker.GetPositionsAsync(ct);
        var openOrders = await broker.GetOpenOrdersAsync(ct);
        var posBySymbol = positions.ToDictionary(p => p.Symbol, StringComparer.OrdinalIgnoreCase);
        var state = stateStore.Load();
        try
        {
            var (unverifiedProtection, uncertainSymbols) = await ReconcileAndProtectAsync(
                state, posBySymbol, openOrders, nyToday, nowUtc, ct);
            return new(account, windowName, canSubmitOrders, nyToday, posBySymbol, openOrders, state,
                unverifiedProtection, uncertainSymbols, session);
        }
        finally
        {
            // Also after a failed check: a stock without a stop must not wait for this automation to recover.
            ReportStocksWithoutStop(state, posBySymbol, openOrders, nowUtc);
        }
    }

    internal static (string WindowName, bool CanSubmitOrders) ClassifyMarketWindow(
        CohortBrokerClock clock,
        CohortMarketSession? session,
        int openingBufferMinutes,
        int closingCutoffMinutes)
    {
        if (!clock.IsOpen || session is null)
            return ("closed_monitoring_only", false);

        var entryStart = session.OpenUtc.AddMinutes(openingBufferMinutes);
        var entryCutoff = session.CloseUtc.AddMinutes(-closingCutoffMinutes);
        if (clock.TimestampUtc < session.OpenUtc || clock.TimestampUtc >= session.CloseUtc)
            return ("outside_session", false);
        if (clock.TimestampUtc < entryStart)
            return ("opening_settlement_buffer_0930_0945", false);
        if (clock.TimestampUtc >= entryCutoff)
            return ("closing_cutoff", false);
        return ("regular_execution_window", true);
    }

    // Evaluate exits first, then apply the same evidence gates to stock and defensive buys.
    private async Task<CohortSleeveStatus> ProcessSleeveAsync(
        CohortSleeveConfig cfg,
        CohortSleeveState sleeveState,
        CohortPaperStateDocument allState,
        IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        DateOnly sessionDate,
        DateTimeOffset nowUtc,
        bool executeWrites,
        decimal availableBuyingPower,
        List<string> unverifiedProtection,
        IReadOnlySet<string> uncertainSymbols,
        CancellationToken ct)
    {
        var shortlist = await signals.GetLatestShadowAsync(cfg.Cohort, Math.Max(cfg.MaxPositions + 10, 25), ct);
        if (!shortlist.IsAvailable)
        {
            return BuildStatus(cfg, sleeveState, posBySymbol, "signal_unavailable", false, [],
                $"Market Predictor {cfg.Cohort} unavailable ({shortlist.AvailabilityStatus}): {shortlist.AvailabilityReason}", null)
                with { UncheckedStocks = WithoutSellCheck(sleeveState, "Market Predictor gave no list") };
        }

        var isApprovedModel = options.IsApprovedModel(shortlist);
        sleeveState.LastListReadAtUtc = nowUtc;
        sleeveState.LastSnapshotManifestSha256 = shortlist.SnapshotManifestSha256;
        sleeveState.LastDecisionDate = shortlist.DecisionDate;
        sleeveState.LastIntendedEntryDate = shortlist.IntendedEntryDate;

        if (shortlist.MacroRegime?.RetrospectiveReplay == true ||
            !String.Equals(shortlist.ObservationMode, "prospective_shadow_only", StringComparison.Ordinal) ||
            !DateOnly.TryParseExact(shortlist.IntendedEntryDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var intendedEntry) ||
            intendedEntry != sessionDate)
        {
            return BuildStatus(cfg, sleeveState, posBySymbol, "entry_session_blocked", false, [],
                $"Cohort orders require a prospective snapshot for {sessionDate:yyyy-MM-dd}. Received {shortlist.ObservationMode ?? "no mode"} for {shortlist.IntendedEntryDate ?? "no session"} (retrospective_replay={shortlist.MacroRegime?.RetrospectiveReplay?.ToString() ?? "null"}).", isApprovedModel)
                with { UncheckedStocks = WithoutSellCheck(sleeveState, $"no list for {sessionDate:yyyy-MM-dd}") };
        }

        var heldStockLots = sleeveState.Lots.Where(l => !l.IsDefensiveAsset).ToList();
        var heldDefLot = sleeveState.Lots.FirstOrDefault(l => l.IsDefensiveAsset);

        // Ask about the held stocks (market stress, negative news, rank drop, short interest)
        var held = await ReadHeldStocksAsync(cfg.Cohort, shortlist, heldStockLots, ct);
        var macroStress = IsMacroStressActive(cfg.Cohort, shortlist, held.Monitor);
        // 1) EXITS FIRST
        var (actions, uncheckedStocks) = await SellHeldStocksAsync(cfg, sleeveState, allState, heldStockLots, held, macroStress, posBySymbol, openOrders,
            sessionDate, nowUtc, executeWrites, unverifiedProtection, uncertainSymbols, ct);

        if (!macroStress && StressValue(cfg.Cohort, shortlist) is null)
        {
            return BuildStatus(cfg, sleeveState, posBySymbol, "risk_unknown", false, actions,
                "The list does not say whether the market is under stress. Nothing is bought and a held defensive fund stays.", isApprovedModel)
                with { UncheckedStocks = uncheckedStocks };
        }

        // 2) DEFENSIVE ASSET ROTATION: If stress cleared, exit defensive SPY before buying stocks
        if (!macroStress && heldDefLot is not null)
        {
            if (uncertainSymbols.Contains(heldDefLot.Symbol) ||
                !posBySymbol.TryGetValue(heldDefLot.Symbol, out var defensivePosition) || defensivePosition.Quantity < heldDefLot.Quantity)
            {
                return BuildStatus(cfg, sleeveState, posBySymbol, "defensive_exit_pending", false, actions,
                    $"Awaiting broker confirmation of the held {cfg.DefensiveAsset} shares before exiting.", isApprovedModel)
                    with { UncheckedStocks = uncheckedStocks };
            }
            var action = await ExecuteOrPlanSellAsync(
                cfg, sleeveState, allState, heldDefLot, "macro_stress_cleared_exit_defensive", sessionDate, nowUtc, openOrders, executeWrites, ct);
            actions.Add(action);
            if (HoldsUpBuying(action, executeWrites))
                unverifiedProtection.Add(MustSellFirst(heldDefLot));
            return BuildStatus(cfg, sleeveState, posBySymbol, "rotating_from_defensive", false, actions,
                $"Macro stress cleared; exiting defensive {cfg.DefensiveAsset} before re-entering stocks.", isApprovedModel)
                with { UncheckedStocks = uncheckedStocks };
        }

        if (WhyNothingIsBought(cfg, shortlist, uncheckedStocks, unverifiedProtection, executeWrites) is { } refusal)
        {
            return BuildStatus(cfg, sleeveState, posBySymbol, refusal.State, macroStress, actions, refusal.Detail, isApprovedModel)
                with { UncheckedStocks = uncheckedStocks };
        }

        // 3) MACRO STRESS PARK: If stress active and no stock lots remain, park sleeve budget in SPY
        if (macroStress)
        {
            if (heldStockLots.Count == 0 && heldDefLot is null)
            {
                var parkAction = await ExecuteOrPlanDefensiveParkAsync(
                    cfg, sleeveState, allState, posBySymbol, openOrders, sessionDate, nowUtc, availableBuyingPower, executeWrites, ct);
                if (parkAction is not null) actions.Add(parkAction);
            }
            return BuildStatus(cfg, sleeveState, posBySymbol, "macro_stress_defensive", true, actions,
                $"Macro shield active on {cfg.Cohort}; holding/parking in {cfg.DefensiveAsset}.", isApprovedModel);
        }

        // 4) ENTRIES: Fill open stock slots up to cfg.MaxPositions from verified BUY shortlist
        var openSlots = Math.Max(0, cfg.MaxPositions - sleeveState.Lots.Count(l => !l.IsDefensiveAsset));
        if (openSlots > 0)
        {
            var deployedUsd = ComputeSleeveDeployedUsd(sleeveState, posBySymbol);
            var remainingBudget = Math.Min(Math.Max(0m, cfg.BudgetUsd - deployedUsd), availableBuyingPower);
            var perNameCap = Math.Min(cfg.BudgetUsd * cfg.MaxSinglePositionWeight, cfg.BudgetUsd / cfg.MaxPositions);

            foreach (var cand in shortlist.Candidates ?? [])
            {
                if (openSlots <= 0 || remainingBudget < 500m) break;
                var skipReason = EvaluateCandidateEligibility(cfg, cand, sleeveState, allState, posBySymbol, openOrders, sessionDate);
                if (skipReason is not null)
                {
                    actions.Add(new CohortPlannedAction("skip", cand.Ticker, 0, null, null, skipReason, "skipped"));
                    continue;
                }

                var targetUsd = Math.Min(perNameCap, remainingBudget);
                var buyAction = await ExecuteOrPlanStockBuyAsync(
                    cfg, sleeveState, allState, cand, targetUsd, sessionDate, nowUtc, executeWrites, ct);
                actions.Add(buyAction);
                // A site block concerns every candidate; going on could give this stock's slot to a lower-ranked one.
                if (buyAction.Status == "blocked") break;
                if (buyAction.Status is "submitted" or "planned" && buyAction.LimitPrice.HasValue)
                {
                    remainingBudget = Math.Max(0m, remainingBudget - buyAction.WholeQuantity * buyAction.LimitPrice.Value);
                    openSlots--;
                }
            }
        }

        return BuildStatus(cfg, sleeveState, posBySymbol, "active", false, actions,
            $"Snapshot {shortlist.DecisionDate} (entry {shortlist.IntendedEntryDate}), {sleeveState.Lots.Count}/{cfg.MaxPositions} slots.",
            isApprovedModel);
    }

    // Sell every held stock that has a reason to go. Stocks without a usable answer are only reported; their prepared sale and stop stay.
    private async Task<(List<CohortPlannedAction> Actions, List<string> UncheckedStocks)> SellHeldStocksAsync(CohortSleeveConfig cfg,
        CohortSleeveState sleeveState, CohortPaperStateDocument allState, IReadOnlyList<CohortHeldLot> heldStockLots, HeldStocksAnswer held, bool macroStress,
        IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol, IReadOnlyList<CohortOrderSnapshot> openOrders, DateOnly sessionDate,
        DateTimeOffset nowUtc, bool executeWrites, List<string> unverifiedProtection, IReadOnlySet<string> uncertainSymbols, CancellationToken ct)
    {
        var actions = new List<CohortPlannedAction>();
        var uncheckedStocks = new List<string>();
        var monitorBySym = (held.Monitor?.Items ?? [])
            .ToDictionary(i => i.Ticker, StringComparer.OrdinalIgnoreCase);

        foreach (var lot in heldStockLots)
        {
            var answer = monitorBySym.GetValueOrDefault(lot.Symbol);
            var reasons = ListExitReasons(cfg, macroStress, answer);
            saleReasons[(cfg.Cohort, lot.Symbol.ToUpperInvariant())] = [.. reasons.Select(reason => reason.Recorded)];
            if (held.Problem is null && answer?.CatalystNewsSignal is { NegativeShockTrigger: null }) saleGaps[(cfg.Cohort, lot.Symbol.ToUpperInvariant())] = "the check for a price shock is missing";
            var exitReason = reasons.FirstOrDefault().Order;
            if (exitReason is null)
            {
                // Without a usable answer nobody knows whether this stock must go, so a prepared sale stays prepared.
                if ((held.Problem ?? UnknownReason(answer)) is { } unknown)
                    uncheckedStocks.Add($"{lot.Symbol}: {unknown}");
                else if (!uncertainSymbols.Contains(lot.Symbol))
                    AbandonPendingExitHandoffs(allState, sleeveState, lot, sessionDate);
                continue;
            }
            if (uncertainSymbols.Contains(lot.Symbol) ||
                !posBySymbol.TryGetValue(lot.Symbol, out var heldPosition) || heldPosition.Quantity != lot.Quantity)
            {
                actions.Add(new CohortPlannedAction("sell", lot.Symbol, lot.Quantity, null, null,
                    $"{exitReason} (its shares or orders at Alpaca are not confirmed yet)", "skipped"));
                if (executeWrites) unverifiedProtection.Add(MustSellFirst(lot));
                continue;
            }

            var action = await ExecuteOrPlanSellAsync(
                cfg, sleeveState, allState, lot, exitReason, sessionDate, nowUtc, openOrders, executeWrites, ct);
            actions.Add(action);
            if (HoldsUpBuying(action, executeWrites))
                unverifiedProtection.Add(MustSellFirst(lot));
        }
        return (actions, uncheckedStocks);
    }

    // A due sale that is not finished holds up buying. Outside the trading window nothing can be sold yet, so a missing price there is no problem.
    private static bool HoldsUpBuying(CohortPlannedAction sale, bool executeWrites) =>
        sale.Status != "planned" && (executeWrites || sale.Status != "skipped");

    // Why buying waits while a sale has a reason but is not finished, whatever holds it up.
    private static string MustSellFirst(CohortHeldLot lot) =>
        $"{lot.Symbol}: its sale is not finished; verify the broker exit before buying again.";

    // The first condition that forbids new stocks and a new defensive fund for this part, or null when buying may go on.
    private (string State, string Detail)? WhyNothingIsBought(CohortSleeveConfig cfg, CohortShadowShortlist shortlist,
        IReadOnlyList<string> uncheckedStocks, IReadOnlyList<string> unverifiedProtection, bool executeWrites)
    {
        if (uncheckedStocks.Count > 0)
            return ("sell_check_unknown", $"Nothing is bought until every held stock has a usable sell check or is sold, also by your own sale. {String.Join("; ", uncheckedStocks)}.");
        if (!cfg.AllowNewEntries)
            return ("entries_off", "Buying is off for this part (AllowNewEntries). Sales and stops go on.");
        if (options.IsApprovedModel(shortlist) != true)
            return ("other_model", $"The list of {shortlist.DecisionDate} comes from another model than the approved one (checksum {shortlist.BundleManifestSha256 ?? "missing"}, approved {options.ApprovedModelSha256}). Nothing is bought; sales and stops go on.");
        if (unverifiedProtection.Count > 0)
            return ("protection_blocked", $"New buys blocked until the open stock lots have verified broker stop coverage. {String.Join(" ", unverifiedProtection)}");
        if (executeWrites && admission.GetSnapshot() is { EntriesAllowed: false } entries)
            return ("entries_blocked", $"New buys wait for the site's account checks: {String.Join("; ", entries.Blocks.Select(block => $"{block.Code} ({block.Detail})"))}");
        return null;
    }

    /// <summary>
    /// Evaluates whether the cohort's macro stress shield is active on the given snapshot or monitor response
    /// (Macro 2-of-3 stress for <c>midcap_liquid</c>, VIX term-structure backwardation for <c>sp500</c>, or explicit stress actions).
    /// </summary>
    internal static bool IsMacroStressActive(string cohort, CohortShadowShortlist shortlist, CohortMonitorResult? monitor)
    {
        var candidates = shortlist.Candidates ?? [];
        if (cohort.Equals("midcap_liquid", StringComparison.OrdinalIgnoreCase))
        {
            if (shortlist.MacroRegime?.Macro2Of3Stress == true || monitor?.MacroRegime?.Macro2Of3Stress == true)
                return true;
            if (candidates.Any(c => c.Macro2Of3Stress == true || StressActions.Contains(c.CombinedSignalAction ?? String.Empty)))
                return true;
            if (monitor?.Items.Any(i => i.Macro2Of3Stress == true || StressActions.Contains(i.CombinedSignalAction ?? String.Empty)) == true)
                return true;
            return false;
        }

        // sp500 uses VIX backwardation panic shield
        if (shortlist.MacroRegime?.VixBackwardation == true || monitor?.MacroRegime?.VixBackwardation == true)
            return true;
        if (candidates.Any(c => c.VixBackwardation == true || StressActions.Contains(c.CombinedSignalAction ?? String.Empty)))
            return true;
        if (monitor?.Items.Any(i => i.VixBackwardation == true || StressActions.Contains(i.CombinedSignalAction ?? String.Empty)) == true)
            return true;
        return false;
    }

    // Every reason to sell a held stock; the first one goes on the order. The record keeps news and a price shock apart, which an order names together.
    private static IReadOnlyList<(string Order, string Recorded)> ListExitReasons(CohortSleeveConfig cfg, bool macroStress, CohortMonitorItem? monitored)
    {
        var reasons = new List<(string, string)>();
        if (macroStress) reasons.Add(("macro_stress_shield", "macro_stress_shield"));
        if (monitored is null) return reasons;
        if (!String.IsNullOrWhiteSpace(monitored.CombinedSignalAction) && HardExitActions.Contains(monitored.CombinedSignalAction))
            reasons.Add((monitored.CombinedSignalAction, monitored.CombinedSignalAction));
        if (monitored.FinraDtcVeto == true || (monitored.FinraDaysToCover is { } dtc && dtc > cfg.MaxFinraDaysToCover))
            reasons.Add(("finra_dtc_veto", "finra_dtc_veto"));
        if (monitored.CatalystNewsSignal?.NegativeNewsOrFilingTrigger == true) reasons.Add(("negative_news_or_shock", "negative_news_or_filing"));
        if (monitored.CatalystNewsSignal?.NegativeShockTrigger == true) reasons.Add(("negative_news_or_shock", "negative_price_shock"));
        return reasons;
    }

    /// <summary>
    /// Checks pure signal and guardrail eligibility on a ranked shadow candidate before sleeve/broker conflict checks.
    /// Returns null when eligible for a BUY, or the exact skip/veto code when disqualified.
    /// </summary>
    internal static string? EvaluateSignalEligibility(CohortSleeveConfig cfg, CohortShadowCandidate cand)
    {
        if (!String.Equals(cand.CombinedSignalAction, "BUY", StringComparison.OrdinalIgnoreCase))
            return $"action={cand.CombinedSignalAction ?? "none"}";
        if (cand.BinaryBiotech == true) return "binary_biotech";
        if (cand.OvernightEarningsBinary == true) return "overnight_earnings_binary";
        if (cand.FinraDtcVeto == true || (cand.FinraDaysToCover is { } dtc && dtc > cfg.MaxFinraDaysToCover))
            return cand.FinraDaysToCover is { } dtcVal
                ? String.Create(CultureInfo.InvariantCulture, $"finra_dtc_veto ({dtcVal:0.0}d)")
                : "finra_dtc_veto";
        if (cand.CatalystNewsSignal?.NegativeNewsOrFilingTrigger == true || cand.CatalystNewsSignal?.NegativeShockTrigger == true)
            return "negative_catalyst";
        return null;
    }

    /// <summary>
    /// Computes the clamped catastrophic OTO stop distance fraction (6%..22%) from 14-day ATR fraction (clamped 1.5%..6.0%).
    /// </summary>
    internal static decimal ComputeStopDistancePct(CohortSleeveConfig cfg, decimal? atr14Pct)
    {
        var atrPct = Math.Clamp(atr14Pct ?? 0.025m, 0.015m, 0.06m);
        return Math.Clamp(cfg.CatastrophicStopAtrMultiple * atrPct, 0.06m, 0.22m);
    }

    /// <summary>
    /// Evaluates full candidate eligibility against signal guardrails, sleeve lot/order history,
    /// cross-sleeve symbol reservations, and foreign broker positions or open orders.
    /// </summary>
    private static string? EvaluateCandidateEligibility(
        CohortSleeveConfig cfg,
        CohortShadowCandidate cand,
        CohortSleeveState currentSleeve,
        CohortPaperStateDocument allState,
        IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        DateOnly sessionDate)
    {
        if (EvaluateSignalEligibility(cfg, cand) is { } signalRejection)
            return signalRejection;
        if (currentSleeve.Lots.Any(l => l.Symbol.Equals(cand.Ticker, StringComparison.OrdinalIgnoreCase)))
            return "already_held_in_sleeve";
        if (currentSleeve.Orders.Any(o => o.SessionDate == sessionDate && o.Symbol.Equals(cand.Ticker, StringComparison.OrdinalIgnoreCase)))
            return "already_traded_today_in_sleeve";
        // Strict cross-sleeve & foreign-position isolation
        if (allState.Sleeves.Values.Any(s => s.Lots.Any(l => l.Symbol.Equals(cand.Ticker, StringComparison.OrdinalIgnoreCase))))
            return "owned_by_other_sleeve";
        if (posBySymbol.TryGetValue(cand.Ticker, out var existingPos) && existingPos.Quantity != 0m)
            return "foreign_open_position_conflict";
        if (openOrders.Any(o => o.Symbol.Equals(cand.Ticker, StringComparison.OrdinalIgnoreCase)))
            return "open_order_conflict";
        return null;
    }

    /// <summary>
    /// Validates live NBBO quote freshness, spread and gap-collar limits, sizes whole-share collared Day Limit quantity,
    /// attaches the clamped OTO catastrophic stop, and plans or submits the entry order idempotently.
    /// </summary>
    private async Task<CohortPlannedAction> ExecuteOrPlanStockBuyAsync(
        CohortSleeveConfig cfg,
        CohortSleeveState sleeveState,
        CohortPaperStateDocument allState,
        CohortShadowCandidate cand,
        decimal targetUsd,
        DateOnly sessionDate,
        DateTimeOffset nowUtc,
        bool executeWrites,
        CancellationToken ct)
    {
        var quote = await broker.GetLatestQuoteAsync(cand.Ticker, ct);
        var quoteError = ValidateQuote(quote, nowUtc, options);
        if (quoteError is not null)
            return new CohortPlannedAction("buy", cand.Ticker, 0, null, null, quoteError, "skipped");

        var ask = quote.AskPrice!.Value;
        var mid = quote.MidPrice!.Value;
        decimal maxChaseCap = Decimal.MaxValue;
        if (cand.RefCloseUsd is > 0m)
        {
            var refClose = cand.RefCloseUsd.Value;
            var gapPct = (mid - refClose) / refClose;
            var maxChase = cand.MaxChaseGapPct ?? options.MaxChaseGapPct;
            var maxAdverse = cand.MaxUnfavorableGapPct ?? options.MaxAdverseGapPct;
            if (gapPct > maxChase)
                return new CohortPlannedAction("buy", cand.Ticker, 0, null, null, $"chase_gap_guard ({gapPct:+0.0%})", "skipped");
            if (gapPct < maxAdverse)
                return new CohortPlannedAction("buy", cand.Ticker, 0, null, null, $"adverse_gap_guard ({gapPct:+0.0%})", "skipped");
            maxChaseCap = refClose * (1m + maxChase);
        }

        var rawLimit = Math.Min(ask * (1m + options.BuyLimitCollarPct), maxChaseCap);
        var limitPrice = RoundUpCent(rawLimit);
        var qty = (int)Math.Floor(targetUsd / limitPrice);
        if (qty <= 0)
            return new CohortPlannedAction("buy", cand.Ticker, 0, limitPrice, null, "insufficient_budget_for_whole_share", "skipped");

        var atrPct = Math.Clamp(cand.Atr14Pct ?? 0.025m, 0.015m, 0.06m);
        var stopDistPct = ComputeStopDistancePct(cfg, cand.Atr14Pct);
        var stopPrice = RoundDownCent(limitPrice * (1m - stopDistPct));

        var clientOrderId = CohortPaperStateStore.BuildClientOrderId(cfg.Cohort, sessionDate, cand.Ticker, "buy");
        if (!executeWrites)
            return new CohortPlannedAction("buy", cand.Ticker, qty, limitPrice, stopPrice, $"ready_for_0945_limit (atr={atrPct:P1})", "planned");

        var existing = await broker.FindOrderByClientIdAsync(clientOrderId, ct);
        if (existing is not null)
            return new CohortPlannedAction("buy", cand.Ticker, qty, limitPrice, stopPrice, $"idempotent_exists ({existing.Status})", "existing");

        var (entryPermit, blocked) = await TryBeginEntryAsync(sessionDate, ct);
        using var entryDispatch = entryPermit;
        if (entryDispatch is null)
            return new CohortPlannedAction("buy", cand.Ticker, qty, limitPrice, stopPrice, blocked, "blocked");
        var submitted = await SubmitTrackedEntryAsync(allState, sleeveState,
            new CohortHeldLot(cand.Ticker, qty, sessionDate, limitPrice, stopPrice, clientOrderId, IsDefensiveAsset: false),
            "cohort_entry_0945_limit", nowUtc, ct);
        if (submitted is null)
            return new CohortPlannedAction("buy", cand.Ticker, qty, limitPrice, stopPrice, "broker_rejected_entry", "rejected");
        logger.LogInformation("CohortPaper {Cohort} BUY {Qty} {Symbol} @ limit {Limit} (OTO stop {Stop}, id={OrderId})",
            cfg.Cohort, qty, cand.Ticker, limitPrice, stopPrice, submitted.OrderId);
        return new CohortPlannedAction("buy", cand.Ticker, qty, limitPrice, stopPrice, "submitted_oto_limit", "submitted");
    }

    // Park only the reconciled sleeve allocation in its defensive ETF.
    private async Task<CohortPlannedAction?> ExecuteOrPlanDefensiveParkAsync(
        CohortSleeveConfig cfg,
        CohortSleeveState sleeveState,
        CohortPaperStateDocument allState,
        IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        DateOnly sessionDate,
        DateTimeOffset nowUtc,
        decimal availableBuyingPower,
        bool executeWrites,
        CancellationToken ct)
    {
        var sym = cfg.DefensiveAsset;
        if (posBySymbol.TryGetValue(sym, out var existingPosition) &&
            existingPosition.Quantity != allState.Sleeves.Values.SelectMany(s => s.Lots)
                .Where(l => l.IsDefensiveAsset && SameSymbol(l.Symbol, sym)).Sum(l => l.Quantity))
            return new CohortPlannedAction("buy", sym, 0, null, null, "defensive_position_ownership_unresolved", "skipped");
        var sleevePrefix = CohortPaperStateStore.BuildSleeveOrderPrefix(cfg.Cohort);
        // Allow co-owned defensive ETF across sleeves, but block if THIS sleeve or a non-cohort order is in flight.
        if (openOrders.Any(o => o.Symbol.Equals(sym, StringComparison.OrdinalIgnoreCase) &&
            (!CohortPaperStateStore.IsCohortOrderId(o.ClientOrderId) ||
             (o.ClientOrderId ?? String.Empty).StartsWith(sleevePrefix, StringComparison.OrdinalIgnoreCase))))
            return new CohortPlannedAction("buy", sym, 0, null, null, "defensive_symbol_order_in_flight", "skipped");

        var quote = await broker.GetLatestQuoteAsync(sym, ct);
        var quoteError = ValidateQuote(quote, nowUtc, options);
        if (quoteError is not null)
            return new CohortPlannedAction("buy", sym, 0, null, null, quoteError, "skipped");

        var limitPrice = RoundUpCent(quote.AskPrice!.Value * (1m + options.SpyLimitCollarPct));
        var targetUsd = Math.Min(cfg.BudgetUsd * 0.95m, availableBuyingPower);
        var qty = (int)Math.Floor(targetUsd / limitPrice);
        if (qty <= 0) return null;

        var clientOrderId = CohortPaperStateStore.BuildClientOrderId(cfg.Cohort, sessionDate, sym, "buy");
        if (!executeWrites)
            return new CohortPlannedAction("buy", sym, qty, limitPrice, null, "macro_stress_defensive_park", "planned");

        var existing = await broker.FindOrderByClientIdAsync(clientOrderId, ct);
        if (existing is not null)
            return new CohortPlannedAction("buy", sym, qty, limitPrice, null, $"idempotent_exists ({existing.Status})", "existing");

        var (entryPermit, blocked) = await TryBeginEntryAsync(sessionDate, ct);
        using var entryDispatch = entryPermit;
        if (entryDispatch is null)
            return new CohortPlannedAction("buy", sym, qty, limitPrice, null, blocked, "blocked");
        var submitted = await SubmitTrackedEntryAsync(allState, sleeveState,
            new CohortHeldLot(sym, qty, sessionDate, limitPrice, null, clientOrderId, IsDefensiveAsset: true),
            "macro_stress_defensive_park", nowUtc, ct);
        if (submitted is null)
            return new CohortPlannedAction("buy", sym, qty, limitPrice, null, "broker_rejected_entry", "rejected");
        return new CohortPlannedAction("buy", sym, qty, limitPrice, null, "submitted_defensive_park", "submitted");
    }

    // Check the account's loss limits and take the shared entry permit right before a buy is recorded and sent. No permit
    // means a limit or a site block refused it; nothing was recorded, so the next cycle can try again. Sales never ask here.
    private async Task<(IDisposable? Permit, string Blocked)> TryBeginEntryAsync(DateOnly sessionDate, CancellationToken ct)
    {
        if (await lossCheck.GetRefusalAsync(sessionDate, ct) is { } refusal)
            return (null, $"account_loss_limit ({refusal})");
        try
        {
            return (admission.BeginEntryDispatch(), String.Empty);
        }
        catch (InvalidOperationException ex)
        {
            return (null, ex.Message);
        }
    }

    private static string? ValidateQuote(CohortQuoteSnapshot quote, DateTimeOffset nowUtc, CohortPaperOptions opts)
    {
        if (quote.BidPrice is not > 0m || quote.AskPrice is not > 0m || quote.AskPrice < quote.BidPrice)
            return "invalid_quote_bid_ask";
        if (quote.TimestampUtc is { } ts && (nowUtc - ts).TotalSeconds > opts.QuoteMaxAgeSeconds)
            return $"stale_quote ({(nowUtc - ts).TotalSeconds:0}s)";
        if (quote.SpreadPct is { } spr && spr > opts.MaxBidAskSpreadPct)
            return $"wide_spread ({spr:P2})";
        return null;
    }

    private static CohortSleeveState GetOrCreateSleeveState(CohortPaperStateDocument doc, string cohort)
    {
        if (!doc.Sleeves.TryGetValue(cohort, out var existing))
        {
            existing = new CohortSleeveState { Cohort = cohort };
            doc.Sleeves[cohort] = existing;
        }
        return existing;
    }

    private static decimal ComputeSleeveDeployedUsd(CohortSleeveState sleeve, IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol) =>
        sleeve.Lots.Sum(l => posBySymbol.TryGetValue(l.Symbol, out var pos) && pos.Quantity > 0m
            ? (pos.MarketValue / pos.Quantity) * l.Quantity
            : l.Quantity * l.EntryPrice);

    private static CohortSleeveStatus BuildStatus(
        CohortSleeveConfig cfg,
        CohortSleeveState sleeveState,
        IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol,
        string stateLabel,
        bool macroStress,
        IReadOnlyList<CohortPlannedAction> actions,
        string detail,
        bool? isApprovedModel = null) => new(
            Cohort: cfg.Cohort,
            DisplayName: cfg.DisplayName,
            BudgetUsd: cfg.BudgetUsd,
            DeployedMarketValueUsd: Math.Round(ComputeSleeveDeployedUsd(sleeveState, posBySymbol), 2),
            State: stateLabel,
            DecisionDate: sleeveState.LastDecisionDate,
            IntendedEntryDate: sleeveState.LastIntendedEntryDate,
            SnapshotManifestSha256: sleeveState.LastSnapshotManifestSha256,
            MacroStressActive: macroStress,
            HeldLots: sleeveState.Lots.ToArray(),
            Actions: actions,
            Detail: detail,
            IsApprovedModel: isApprovedModel)
        {
            LastListReadAtUtc = sleeveState.LastListReadAtUtc,
            AllowNewEntries = cfg.AllowNewEntries
        };

    // Add how many shares need a stop and how many have one, as Alpaca reported the orders at the start of this check.
    private static CohortSleeveStatus AddStopShares(CohortSleeveStatus status, CohortPaperStateDocument state,
        IReadOnlyDictionary<string, CohortPositionSnapshot> positions, IReadOnlyList<CohortOrderSnapshot> openOrders)
    {
        var (needed, verified) = CountStopShares(state.Sleeves[status.Cohort], positions, openOrders);
        return status with { SharesNeedingStop = needed, SharesWithStop = verified };
    }

    private static decimal RoundUpCent(decimal value) => Math.Ceiling(value * 100m) / 100m;
    private static decimal RoundDownCent(decimal value) => Math.Floor(value * 100m) / 100m;
}
