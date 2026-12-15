using System.Globalization;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>
/// Pure, deterministic, fail-closed cohort paper execution engine.
/// Monitors Market Predictor 24/7, executes ONLY during US regular market hours starting
/// OpeningBufferMinutes (15m -> 09:45 NY) after the bell, uses whole-share collared Day Limit
/// orders with attached OTO protective stops, and isolates each sleeve's capital &amp; symbols.
/// </summary>
public sealed class CohortPaperExecutionEngine(
    CohortPaperOptions options,
    ICohortPaperBroker broker,
    ICohortSignalSource signals,
    CohortPaperStateStore stateStore,
    TimeProvider timeProvider,
    ILogger<CohortPaperExecutionEngine> logger)
{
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

    public async Task<CohortPaperStatus> RunCycleAsync(CancellationToken ct)
    {
        var nowUtc = timeProvider.GetUtcNow();
        if (!options.Enabled)
        {
            return new CohortPaperStatus(false, options.DryRun, nowUtc, "disabled", String.Empty, 0m, [],
                "CohortPaper automation is disabled.");
        }

        if (String.IsNullOrWhiteSpace(options.ExpectedAccountId))
            throw new InvalidOperationException("CohortPaper requires an explicit ExpectedAccountId.");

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

        // Reconcile sleeve lot ledger against live broker positions and pending sleeve orders first.
        ReconcileAllSleeves(state, posBySymbol, openOrders, nyToday);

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
                ct);
            sleeveStatuses.Add(status);
            var newlyPlannedUsd = status.Actions
                .Where(a => a.Side == "buy" && a.Status == "submitted" && a.LimitPrice.HasValue)
                .Sum(a => a.WholeQuantity * a.LimitPrice!.Value);
            availableBuyingPower = Math.Max(0m, availableBuyingPower - newlyPlannedUsd);
        }

        stateStore.Save(state);

        var totalDeployed = sleeveStatuses.Sum(s => s.DeployedMarketValueUsd);
        var summary = options.DryRun
            ? $"Dry-run ({windowName}): {sleeveStatuses.Count} sleeves evaluated, ${totalDeployed:N0} deployed."
            : $"Live Paper ({windowName}): {sleeveStatuses.Count} sleeves evaluated, ${totalDeployed:N0} deployed.";
        return new CohortPaperStatus(
            Enabled: options.Enabled,
            DryRun: options.DryRun,
            ObservedAtUtc: nowUtc,
            MarketWindow: windowName,
            AccountId: account.AccountId,
            BuyingPowerUsd: account.BuyingPower,
            Sleeves: sleeveStatuses,
            Summary: summary);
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
        CancellationToken ct)
    {
        var shortlist = await signals.GetLatestShadowAsync(cfg.Cohort, Math.Max(cfg.MaxPositions + 10, 25), ct);
        if (!shortlist.IsAvailable)
        {
            return BuildStatus(cfg, sleeveState, posBySymbol, "signal_unavailable", false, [],
                $"Market Predictor {cfg.Cohort} unavailable ({shortlist.AvailabilityStatus}): {shortlist.AvailabilityReason}", null);
        }

        var bundleParity = shortlist.MacroRegime?.BundleScorerParity;
        sleeveState.LastSnapshotManifestSha256 = shortlist.SnapshotManifestSha256;
        sleeveState.LastDecisionDate = shortlist.DecisionDate;
        sleeveState.LastIntendedEntryDate = shortlist.IntendedEntryDate;

        var heldStockLots = sleeveState.Lots.Where(l => !l.IsDefensiveAsset).ToList();
        var heldDefLot = sleeveState.Lots.FirstOrDefault(l => l.IsDefensiveAsset);

        // Monitor currently held stock lots against Market Predictor (macro panic, negative news, rank drop, DTC veto)
        var monitorPositions = heldStockLots
            .Select(l => new CohortMonitorPosition(l.Symbol, l.EntryDate))
            .ToArray();
        var monitor = monitorPositions.Length > 0
            ? await signals.MonitorAsync(cfg.Cohort, monitorPositions, [], ct)
            : null;

        var macroStress = IsMacroStressActive(cfg.Cohort, shortlist, monitor);
        var actions = new List<CohortPlannedAction>();

        // 1) EXITS FIRST: Evaluate held stock lots
        var monitorBySym = (monitor?.Items ?? [])
            .ToDictionary(i => i.Ticker, StringComparer.OrdinalIgnoreCase);

        foreach (var lot in heldStockLots)
        {
            var exitReason = DetermineExitReason(cfg, lot, macroStress, monitorBySym.GetValueOrDefault(lot.Symbol));
            if (exitReason is null) continue;

            var action = await ExecuteOrPlanSellAsync(
                cfg, sleeveState, lot, exitReason, sessionDate, nowUtc, openOrders, executeWrites, ct);
            actions.Add(action);
        }

        // 2) DEFENSIVE ASSET ROTATION: If stress cleared, exit defensive SPY before buying stocks
        if (!macroStress && heldDefLot is not null)
        {
            var action = await ExecuteOrPlanSellAsync(
                cfg, sleeveState, heldDefLot, "macro_stress_cleared_exit_defensive", sessionDate, nowUtc, openOrders, executeWrites, ct);
            actions.Add(action);
            return BuildStatus(cfg, sleeveState, posBySymbol, "rotating_from_defensive", false, actions,
                $"Macro stress cleared; exiting defensive {cfg.DefensiveAsset} before re-entering stocks.", bundleParity);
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
                $"Macro shield active on {cfg.Cohort}; holding/parking in {cfg.DefensiveAsset}.", bundleParity);
        }

        // 3b) FAIL-CLOSED BUNDLE PARITY GATE: Never open new ML positions unless Market Predictor confirms real estimator parity.
        if (options.RequireBundleScorerParity && bundleParity != true)
        {
            return BuildStatus(cfg, sleeveState, posBySymbol, "parity_blocked", false, actions,
                $"Blocked new entries for {cfg.Cohort}: snapshot {shortlist.DecisionDate} did not confirm bundle_scorer_parity=true (observed={bundleParity?.ToString() ?? "null"}).",
                bundleParity);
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
                    cfg, sleeveState, cand, targetUsd, sessionDate, nowUtc, executeWrites, ct);
                actions.Add(buyAction);
                if (buyAction.Status is "submitted" or "planned" && buyAction.LimitPrice.HasValue)
                {
                    remainingBudget = Math.Max(0m, remainingBudget - buyAction.WholeQuantity * buyAction.LimitPrice.Value);
                    openSlots--;
                }
            }
        }

        return BuildStatus(cfg, sleeveState, posBySymbol, "active", false, actions,
            $"Snapshot {shortlist.DecisionDate} (entry {shortlist.IntendedEntryDate}), {sleeveState.Lots.Count}/{cfg.MaxPositions} slots.",
            bundleParity);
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

    private static string? DetermineExitReason(
        CohortSleeveConfig cfg,
        CohortHeldLot lot,
        bool macroStress,
        CohortMonitorItem? monitored)
    {
        if (macroStress) return "macro_stress_shield";
        if (monitored is null) return null;
        if (!String.IsNullOrWhiteSpace(monitored.CombinedSignalAction) && HardExitActions.Contains(monitored.CombinedSignalAction))
            return monitored.CombinedSignalAction;
        if (monitored.FinraDtcVeto == true || (monitored.FinraDaysToCover is { } dtc && dtc > cfg.MaxFinraDaysToCover))
            return "finra_dtc_veto";
        if (monitored.CatalystNewsSignal?.NegativeNewsOrFilingTrigger == true || monitored.CatalystNewsSignal?.NegativeShockTrigger == true)
            return "negative_news_or_shock";
        return null;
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

        var submitted = await broker.SubmitLimitOrderAsync(
            new CohortOrderRequest(clientOrderId, cand.Ticker, "buy", qty, limitPrice, stopPrice), ct);
        sleeveState.Orders.Add(new CohortSubmittedOrderRecord(
            clientOrderId, submitted.OrderId, cand.Ticker, "buy", qty, limitPrice, stopPrice, "cohort_entry_0945_limit", sessionDate, nowUtc));
        sleeveState.Lots.Add(new CohortHeldLot(cand.Ticker, qty, sessionDate, limitPrice, stopPrice, clientOrderId, IsDefensiveAsset: false));
        logger.LogInformation("CohortPaper {Cohort} BUY {Qty} {Symbol} @ limit {Limit} (OTO stop {Stop}, id={OrderId})",
            cfg.Cohort, qty, cand.Ticker, limitPrice, stopPrice, submitted.OrderId);
        return new CohortPlannedAction("buy", cand.Ticker, qty, limitPrice, stopPrice, "submitted_oto_limit", "submitted");
    }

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

        var submitted = await broker.SubmitLimitOrderAsync(
            new CohortOrderRequest(clientOrderId, sym, "buy", qty, limitPrice, AttachedStopLossPrice: null), ct);
        sleeveState.Orders.Add(new CohortSubmittedOrderRecord(
            clientOrderId, submitted.OrderId, sym, "buy", qty, limitPrice, null, "macro_stress_defensive_park", sessionDate, nowUtc));
        sleeveState.Lots.Add(new CohortHeldLot(sym, qty, sessionDate, limitPrice, null, clientOrderId, IsDefensiveAsset: true));
        return new CohortPlannedAction("buy", sym, qty, limitPrice, null, "submitted_defensive_park", "submitted");
    }

    private async Task<CohortPlannedAction> ExecuteOrPlanSellAsync(
        CohortSleeveConfig cfg,
        CohortSleeveState sleeveState,
        CohortHeldLot lot,
        string reason,
        DateOnly sessionDate,
        DateTimeOffset nowUtc,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        bool executeWrites,
        CancellationToken ct)
    {
        var quote = await broker.GetLatestQuoteAsync(lot.Symbol, ct);
        var quoteError = ValidateQuote(quote, nowUtc, options);
        if (quoteError is not null)
            return new CohortPlannedAction("sell", lot.Symbol, lot.Quantity, null, null, $"{reason} ({quoteError})", "skipped");

        var limitPrice = RoundDownCent(quote.BidPrice!.Value * (1m - options.SellLimitCollarPct));
        var clientOrderId = CohortPaperStateStore.BuildClientOrderId(cfg.Cohort, sessionDate, lot.Symbol, "sell");
        if (!executeWrites)
            return new CohortPlannedAction("sell", lot.Symbol, lot.Quantity, limitPrice, null, reason, "planned");

        var existing = await broker.FindOrderByClientIdAsync(clientOrderId, ct);
        if (existing is not null)
            return new CohortPlannedAction("sell", lot.Symbol, lot.Quantity, limitPrice, null, $"{reason} (idempotent:{existing.Status})", "existing");

        // Cancel open protective stop orders on this symbol first so shares are freed for the limit sell.
        // For co-owned defensive ETFs (SPY/SGOV), cancel ONLY this sleeve's own open sell orders.
        var sleevePrefix = CohortPaperStateStore.BuildSleeveOrderPrefix(cfg.Cohort);
        foreach (var open in openOrders.Where(o =>
            o.Symbol.Equals(lot.Symbol, StringComparison.OrdinalIgnoreCase) &&
            o.Side.Equals("sell", StringComparison.OrdinalIgnoreCase) &&
            (!lot.IsDefensiveAsset || (o.ClientOrderId ?? String.Empty).StartsWith(sleevePrefix, StringComparison.OrdinalIgnoreCase))))
        {
            await broker.CancelOrderAsync(open.OrderId, ct);
        }

        var submitted = await broker.SubmitLimitOrderAsync(
            new CohortOrderRequest(clientOrderId, lot.Symbol, "sell", lot.Quantity, limitPrice, AttachedStopLossPrice: null), ct);
        sleeveState.Orders.Add(new CohortSubmittedOrderRecord(
            clientOrderId, submitted.OrderId, lot.Symbol, "sell", lot.Quantity, limitPrice, null, reason, sessionDate, nowUtc));
        sleeveState.Lots.RemoveAll(l =>
            l.Symbol.Equals(lot.Symbol, StringComparison.OrdinalIgnoreCase) &&
            l.IsDefensiveAsset == lot.IsDefensiveAsset);
        logger.LogInformation("CohortPaper {Cohort} SELL {Qty} {Symbol} @ limit {Limit} (reason={Reason}, id={OrderId})",
            cfg.Cohort, lot.Quantity, lot.Symbol, limitPrice, reason, submitted.OrderId);
        return new CohortPlannedAction("sell", lot.Symbol, lot.Quantity, limitPrice, null, reason, "submitted");
    }

    private static void ReconcileAllSleeves(
        CohortPaperStateDocument state,
        IReadOnlyDictionary<string, CohortPositionSnapshot> posBySymbol,
        IReadOnlyList<CohortOrderSnapshot> openOrders,
        DateOnly sessionDate)
    {
        var openBuyClientIds = new HashSet<string>(
            openOrders.Where(o => o.Side.Equals("buy", StringComparison.OrdinalIgnoreCase) && !String.IsNullOrWhiteSpace(o.ClientOrderId))
                .Select(o => o.ClientOrderId),
            StringComparer.OrdinalIgnoreCase);

        // Track remaining broker shares per symbol so multi-sleeve defensive ETFs (SPY/SGOV) never over-allocate.
        var remainingBrokerQty = posBySymbol.ToDictionary(
            kv => kv.Key,
            kv => Math.Max(0, (int)Math.Floor(kv.Value.Quantity)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var sleeve in state.Sleeves.Values.OrderBy(s => s.Cohort, StringComparer.OrdinalIgnoreCase))
        {
            var reconciled = new List<CohortHeldLot>();
            foreach (var lot in sleeve.Lots)
            {
                var hasPendingBuy = !String.IsNullOrWhiteSpace(lot.EntryClientOrderId) && openBuyClientIds.Contains(lot.EntryClientOrderId);
                var availQty = remainingBrokerQty.GetValueOrDefault(lot.Symbol, 0);
                if (availQty <= 0)
                {
                    // Preserve lot while today's entry limit buy is still working on Alpaca; otherwise it was stopped out or expired.
                    if (hasPendingBuy && lot.EntryDate == sessionDate)
                    {
                        reconciled.Add(lot);
                    }
                    continue;
                }
                var actualQty = Math.Min(lot.Quantity, availQty);
                if (actualQty > 0)
                {
                    remainingBrokerQty[lot.Symbol] = availQty - actualQty;
                    var avgEntry = posBySymbol.TryGetValue(lot.Symbol, out var bp) && bp.AverageEntryPrice > 0m
                        ? bp.AverageEntryPrice
                        : lot.EntryPrice;
                    reconciled.Add(lot with { Quantity = actualQty, EntryPrice = avgEntry });
                }
            }
            sleeve.Lots = reconciled;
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
        bool? bundleScorerParity = null) => new(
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
            BundleScorerParity: bundleScorerParity);

    private static decimal RoundUpCent(decimal value) => Math.Ceiling(value * 100m) / 100m;
    private static decimal RoundDownCent(decimal value) => Math.Floor(value * 100m) / 100m;
}
