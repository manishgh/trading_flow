using System.Globalization;
using Microsoft.Extensions.Caching.Memory;

namespace TradingFlow.Web.Services;

/// <summary>One display badge; the server writes the code, label, tone and plain-language detail.</summary>
public sealed record GuardrailBadge(string Code, string Label, string Tone, string Detail);

/// <summary>
/// Market Predictor research guardrails for one ticker. <see cref="Status"/> is "monitored" only when a
/// verified live nightly snapshot contained the ticker; otherwise the fields are null and
/// <see cref="Detail"/> says why. Advisory only: it never qualifies, vetoes or authorizes an order.
/// </summary>
/// <param name="LongVetoes">Landmine flags that argue against a long entry (overnight binary, negative catalyst, DTC above 10 days).</param>
/// <param name="ShortVetoes">Landmine flags that argue against a short entry (overnight binary, DTC above 15 days).</param>
/// <param name="MissingFields">Guardrail inputs the snapshot did not provide, so the matching rule could not be checked.</param>
public sealed record TickerGuardrail(
    string Ticker,
    string Status,
    string? Cohort,
    string? SessionDate,
    string? Action,
    decimal? FinraDaysToCover,
    decimal? Atr14Pct,
    decimal? RefCloseUsd,
    decimal? MaxUnfavorableGapPct,
    decimal? MaxChaseGapPct,
    string? UpcomingEarningsDate,
    IReadOnlyList<string> LongVetoes,
    IReadOnlyList<string> ShortVetoes,
    IReadOnlyList<string> MissingFields,
    IReadOnlyList<GuardrailBadge> Badges,
    string Detail)
{
    public bool IsMonitored => Status == MarketPredictorGuardrails.MonitoredStatus;
}

/// <summary>The snapshot's Macro 2-of-3 stress posture as a banner label, tone and explanation.</summary>
public sealed record MacroPosture(string Label, string Tone, string Detail, bool? Stress, bool? VixBackwardation, string? SessionDate);

/// <summary>Guardrails for a set of tickers plus the macro posture, or the reason none could be read.</summary>
public sealed record GuardrailView(
    MacroPosture? Posture,
    IReadOnlyDictionary<string, TickerGuardrail> ByTicker,
    string? SessionDate,
    string? SnapshotManifestSha256,
    string? Error)
{
    /// <summary>No endpoint configured: nothing is shown, and nothing is implied about any ticker.</summary>
    public static GuardrailView NotConfigured { get; } =
        new(null, new Dictionary<string, TickerGuardrail>(StringComparer.OrdinalIgnoreCase), null, null, null);
}

/// <summary>Where the live midpoint sits against the snapshot's reference close and gap bounds.</summary>
/// <param name="Status">"inside", "outside" or "unavailable".</param>
public sealed record GapGuard(string Status, decimal? GapPct, string Message);

/// <summary>
/// The order ticket's advisory Market Predictor check for a long entry: the live gap against the reference close
/// and any long-side landmine. It never changes the limit, stop, target or 1R size; DeskTicketPlanService alone
/// prices the ticket and the server review still decides admission.
/// </summary>
/// <param name="Status">"not_configured", "unavailable", "clear" or "warning".</param>
public sealed record TicketGuardrailWarning(
    string Symbol,
    string Status,
    string? Cohort,
    string? SessionDate,
    decimal? LiveMid,
    DateTimeOffset? QuoteTimestampUtc,
    decimal? RefCloseUsd,
    GapGuard? Gap,
    IReadOnlyList<string> LongVetoes,
    IReadOnlyList<string> Warnings,
    string Summary)
{
    /// <summary>Reported when no Market Predictor endpoint is configured on this host.</summary>
    public static TicketGuardrailWarning NotConfigured(string symbol, decimal? liveMid = null, DateTimeOffset? quoteTimestampUtc = null) =>
        new(symbol, "not_configured", null, null, liveMid, quoteTimestampUtc, null, null, [], [],
            "Market Predictor is not configured on this site, so no gap or landmine check was made.");
}

/// <summary>
/// Pure, testable guardrail rules over published Market Predictor fields. Null inputs never
/// become a pass: a rule that cannot be checked is listed in the missing fields instead.
/// </summary>
public static class MarketPredictorGuardrails
{
    public const string MonitoredStatus = "monitored";
    public const string AvoidOvernightBinary = "AVOID_OVERNIGHT_BINARY";
    public const string VetoNegativeCatalyst = "VETO_NEGATIVE_CATALYST";
    public const string VetoHighDtc = "VETO_HIGH_DTC";
    public const string VetoShortSqueezeDtc = "VETO_SHORT_SQUEEZE_DTC";
    public const string ParkSpyStress = "PARK_SPY_STRESS";
    public const string SellNegativeNews = "SELL_NEGATIVE_NEWS";
    public const string SellMacroPanic = "SELL_MACRO_PANIC";

    /// <summary>Long entries (bollinger-squeeze-breakout) treat more than 10 days to cover as a crowded-short landmine.</summary>
    public const decimal LongDtcVetoDays = 10m;

    /// <summary>Short entries (bollinger-squeeze-breakdown) treat more than 15 days to cover as extreme squeeze risk.</summary>
    public const decimal ShortDtcVetoDays = 15m;

    private const string NegativeCatalystState = "NEGATIVE_VETO";
    private const string Advisory = "Market Predictor research flag; advisory only, not an order instruction.";

    /// <summary>
    /// Long-side landmines: overnight earnings binary, negative catalyst (dilution, distress, guidance cut,
    /// negative news, -7% volume shock, or binary biotech) and FINRA days-to-cover above 10.
    /// </summary>
    public static IReadOnlyList<string> LongVetoes(ICohortGuardrailFields item)
    {
        var vetoes = new List<string>();
        if (IsOvernightBinary(item)) vetoes.Add(AvoidOvernightBinary);
        if (item.CombinedSignalAction is VetoNegativeCatalyst or SellNegativeNews ||
            item.CatalystNewsSignal?.State == NegativeCatalystState ||
            item.CatalystNewsSignal?.NegativeNewsOrFilingTrigger == true ||
            item.CatalystNewsSignal?.NegativeShockTrigger == true)
            vetoes.Add(VetoNegativeCatalyst);
        if (item.CombinedSignalAction == VetoHighDtc || item.FinraDtcVeto == true || item.FinraDaysToCover > LongDtcVetoDays)
            vetoes.Add(VetoHighDtc);
        return vetoes;
    }

    /// <summary>
    /// Short-side landmines: overnight earnings binary and FINRA days-to-cover above 15. A negative
    /// catalyst supports a breakdown, so it is deliberately not a short-side veto.
    /// </summary>
    public static IReadOnlyList<string> ShortVetoes(ICohortGuardrailFields item)
    {
        var vetoes = new List<string>();
        if (IsOvernightBinary(item)) vetoes.Add(AvoidOvernightBinary);
        if (item.FinraDaysToCover > ShortDtcVetoDays) vetoes.Add(VetoShortSqueezeDtc);
        return vetoes;
    }

    /// <summary>Names the guardrail inputs that are null, so their rules are reported as unchecked rather than passed.</summary>
    public static IReadOnlyList<string> MissingFields(ICohortGuardrailFields item)
    {
        var missing = new List<string>();
        if (item.FinraDaysToCover is null) missing.Add("finra_days_to_cover");
        if (item.OvernightEarningsBinary is null) missing.Add("overnight_earnings_binary");
        if (item.CatalystNewsSignal is null) missing.Add("catalyst_news_signal");
        if (item.RefCloseUsd is null) missing.Add("ref_close_usd");
        if (item.Atr14Pct is null) missing.Add("atr_14_pct");
        if (item.Macro2Of3Stress is null) missing.Add("macro_2of3_stress");
        return missing;
    }

    /// <summary>Builds the guardrail record for a ticker found in a verified live snapshot.</summary>
    public static TickerGuardrail FromMonitored(ICohortGuardrailFields item, string cohort, string? sessionDate) => new(
        item.Ticker, MonitoredStatus, cohort, sessionDate, item.CombinedSignalAction, item.FinraDaysToCover, item.Atr14Pct,
        item.RefCloseUsd, item.MaxUnfavorableGapPct, item.MaxChaseGapPct, item.UpcomingEarningsDate,
        LongVetoes(item), ShortVetoes(item), MissingFields(item), Badges(item),
        $"{cohort} cohort · session {sessionDate ?? "unknown"} · {Advisory}");

    /// <summary>A ticker without a live answer: one muted badge and the reason; no rule is shown as passed.</summary>
    public static TickerGuardrail Unverified(string ticker, string status, string reason) => new(
        ticker, status, null, null, null, null, null, null, null, null, null, [], [], [],
        [new GuardrailBadge("MP_UNAVAILABLE", "MP n/a", "muted", reason)], reason);

    /// <summary>
    /// Row badges: the combined action, any landmine flag the action does not already name, then DTC and ATR%.
    /// Missing DTC or ATR% shows "n/a" with the reason instead of a zero.
    /// </summary>
    public static IReadOnlyList<GuardrailBadge> Badges(ICohortGuardrailFields item)
    {
        var badges = new List<GuardrailBadge>();
        var action = String.IsNullOrWhiteSpace(item.CombinedSignalAction) ? "UNAVAILABLE" : item.CombinedSignalAction!;
        badges.Add(new GuardrailBadge(action, action, ActionTone(action), $"Combined Market Predictor action {action}. {Advisory}"));
        foreach (var veto in LongVetoes(item).Where(veto => veto != action))
            badges.Add(new GuardrailBadge(veto, veto, "bad", VetoDetail(veto, item)));
        badges.Add(item.FinraDaysToCover is { } dtc
            ? new GuardrailBadge("DTC", $"DTC {dtc.ToString("0.#", CultureInfo.InvariantCulture)}d",
                dtc > ShortDtcVetoDays ? "bad" : dtc > LongDtcVetoDays ? "warn" : "muted",
                $"FINRA short interest days to cover: {dtc.ToString("0.##", CultureInfo.InvariantCulture)}. Above {LongDtcVetoDays:0} flags longs; above {ShortDtcVetoDays:0} flags shorts.")
            : new GuardrailBadge("DTC", "DTC n/a", "muted", "FINRA days to cover is not available for this ticker in the snapshot; the crowded-short rule was not checked."));
        badges.Add(item.Atr14Pct is { } atr
            ? new GuardrailBadge("ATR_PCT", $"ATR {(atr * 100m).ToString("0.0", CultureInfo.InvariantCulture)}%", "muted",
                "14-day average true range as a percent of the reference close.")
            : new GuardrailBadge("ATR_PCT", "ATR% n/a", "muted", "14-day ATR percent is not available for this ticker in the snapshot."));
        return badges;
    }

    /// <summary>
    /// The Macro 2-of-3 banner. Stress true is STRESS, false is RISK ON, null is unavailable with the
    /// recorded reason. A historical-bundle answer is labelled as not live.
    /// </summary>
    public static MacroPosture Posture(CohortMacroRegime? regime, bool? itemStress, string? sessionDate, bool isLive)
    {
        if (!isLive)
            return new MacroPosture("Macro 2-of-3: no live snapshot", "muted",
                "Market Predictor answered from its historical bundle, not a verified nightly live snapshot, so no current macro posture is shown.",
                null, null, sessionDate);
        var stress = regime?.Macro2Of3Stress ?? itemStress;
        var vix = regime?.VixBackwardation;
        var vixText = vix switch { true => "VIX in backwardation", false => "VIX not in backwardation", null => "VIX term structure unavailable" };
        var date = regime?.DecisionDate ?? sessionDate ?? "unknown";
        return stress switch
        {
            true => new MacroPosture("Macro 2-of-3: STRESS", "bad",
                $"At least two of three macro stress inputs were on at the {date} close · {vixText} · research posture, not an order instruction.",
                true, vix, date),
            false => new MacroPosture("Macro 2-of-3: RISK ON", "good",
                $"Fewer than two of three macro stress inputs were on at the {date} close · {vixText} · research posture, not an order instruction.",
                false, vix, date),
            null => new MacroPosture("Macro 2-of-3: unavailable", "muted",
                $"The {date} snapshot did not record a macro stress value{(regime?.Reason is { Length: > 0 } reason ? " (" + reason + ")" : "")}.",
                null, vix, date)
        };
    }

    /// <summary>
    /// Compares the live midpoint with the reference close: gap = (live mid / ref close) - 1. The ticket
    /// warns when the gap is below the unfavourable bound or above the chase bound. Missing inputs give
    /// "unavailable"; nothing is assumed.
    /// </summary>
    public static GapGuard EvaluateGap(decimal? liveMid, decimal? refCloseUsd, decimal? maxUnfavorableGapPct, decimal? maxChaseGapPct)
    {
        if (liveMid is not > 0m)
            return new GapGuard("unavailable", null, "No live midpoint, so the overnight gap could not be checked.");
        if (refCloseUsd is not > 0m)
            return new GapGuard("unavailable", null, "Market Predictor has no reference close for this ticker, so the overnight gap could not be checked.");
        var gap = Math.Round(liveMid.Value / refCloseUsd.Value - 1m, 6);
        if (maxUnfavorableGapPct is null || maxChaseGapPct is null)
            return new GapGuard("unavailable", gap, $"Gap {Percent(gap)} vs reference close {refCloseUsd:0.00}; the snapshot has no gap bounds, so it was not checked.");
        var range = $"[{Percent(maxUnfavorableGapPct.Value)}, {Percent(maxChaseGapPct.Value)}]";
        if (gap < maxUnfavorableGapPct)
            return new GapGuard("outside", gap, $"Live midpoint is {Percent(gap)} from the {refCloseUsd:0.00} reference close, below the unfavourable-gap bound of {range}.");
        if (gap > maxChaseGapPct)
            return new GapGuard("outside", gap, $"Live midpoint is {Percent(gap)} from the {refCloseUsd:0.00} reference close, above the chase bound of {range}.");
        return new GapGuard("inside", gap, $"Live midpoint is {Percent(gap)} from the {refCloseUsd:0.00} reference close, inside {range}.");
    }

    /// <summary>True when the action or the earnings flag says the report falls before the next open.</summary>
    private static bool IsOvernightBinary(ICohortGuardrailFields item) =>
        item.CombinedSignalAction == AvoidOvernightBinary || item.OvernightEarningsBinary == true;

    /// <summary>
    /// Composes the ticket warning from one ticker's guardrails and the live midpoint. A gap outside the bounds
    /// and every long-side landmine become warnings; missing quote, gap or long-landmine inputs return
    /// "unavailable" naming what could not be checked, never "clear".
    /// </summary>
    public static TicketGuardrailWarning ComposeTicketWarning(string symbol, TickerGuardrail? guardrail, decimal? liveMid, DateTimeOffset? quoteTimestampUtc)
    {
        if (guardrail is null || !guardrail.IsMonitored)
            return new TicketGuardrailWarning(symbol, "unavailable", null, null, liveMid, quoteTimestampUtc, null, null, [], [],
                (guardrail?.Detail ?? "Market Predictor returned no guardrails for this symbol.") + " No gap or landmine check was made.");
        var session = guardrail.SessionDate ?? "unknown";
        var gap = EvaluateGap(liveMid, guardrail.RefCloseUsd, guardrail.MaxUnfavorableGapPct, guardrail.MaxChaseGapPct);
        var warnings = new List<string>();
        if (gap.Status == "outside") warnings.Add("Gap guard: " + gap.Message);
        if (guardrail.Action == SellMacroPanic)
            warnings.Add($"{SellMacroPanic}: Market Predictor VIX term-structure panic shield is active.");
        else if (guardrail.Action == ParkSpyStress)
            warnings.Add($"{ParkSpyStress}: Market Predictor Macro 2-of-3 stress shield recommends parking new entries in SPY.");
        warnings.AddRange(guardrail.LongVetoes.Select(veto => $"{veto}: {VetoSentence(veto, guardrail)}"));
        if (warnings.Count > 0)
        {
            return new TicketGuardrailWarning(symbol, "warning", guardrail.Cohort, session, liveMid, quoteTimestampUtc,
                guardrail.RefCloseUsd, gap, guardrail.LongVetoes, warnings,
                $"Market Predictor advisory warning ({guardrail.Cohort}, session {session}): review before confirming. Ticket prices and the server review are unchanged.");
        }
        var uncheckedLandmines = guardrail.MissingFields.Where(IsLongLandmineField).ToArray();
        if (gap.Status != "inside" || uncheckedLandmines.Length > 0)
        {
            var reasons = new List<string>(2);
            if (gap.Status != "inside") reasons.Add(gap.Message);
            if (uncheckedLandmines.Length > 0) reasons.Add($"Unchecked landmine inputs: {String.Join(", ", uncheckedLandmines)}.");
            return new TicketGuardrailWarning(symbol, "unavailable", guardrail.Cohort, session, liveMid, quoteTimestampUtc,
                guardrail.RefCloseUsd, gap, guardrail.LongVetoes, [],
                $"Market Predictor advisory check incomplete ({guardrail.Cohort}, session {session}): {String.Join(" ", reasons)}");
        }
        return new TicketGuardrailWarning(symbol, "clear", guardrail.Cohort, session, liveMid, quoteTimestampUtc,
            guardrail.RefCloseUsd, gap, guardrail.LongVetoes, [],
            $"Market Predictor advisory check clear ({guardrail.Cohort}, session {session}). {gap.Message}");
    }

    /// <summary>True for the three snapshot fields needed to verify that no long-side landmine applies.</summary>
    private static bool IsLongLandmineField(string field) =>
        field is "finra_days_to_cover" or "overnight_earnings_binary" or "catalyst_news_signal";

    /// <summary>Ticket warning sentence for one long-side landmine, naming the date or days to cover when known.</summary>
    private static string VetoSentence(string veto, TickerGuardrail guardrail) => veto switch
    {
        AvoidOvernightBinary => $"earnings fall overnight ({guardrail.UpcomingEarningsDate ?? "date not given"}), so the next open can gap either way.",
        VetoNegativeCatalyst => "a negative catalyst is on record (for example dilution, distress or a guidance cut).",
        VetoHighDtc => $"FINRA days to cover {guardrail.FinraDaysToCover?.ToString("0.#", CultureInfo.InvariantCulture) ?? "flagged"} is above {LongDtcVetoDays:0}, a crowded short.",
        _ => "Market Predictor research flag."
    };

    /// <summary>Badge tone for a combined action: buys good, hold/unavailable muted, SPY parking warn, sells and vetoes bad.</summary>
    private static string ActionTone(string action) => action switch
    {
        "BUY" or "BUY_POST_EARNINGS_DRIFT" or "BUY_PULLBACK_EARNINGS_CONFIRMATION" => "good",
        "HOLD" or "UNAVAILABLE" => "muted",
        ParkSpyStress => "warn",
        _ => "bad"
    };

    /// <summary>Tooltip sentence explaining one long-side landmine badge.</summary>
    private static string VetoDetail(string veto, ICohortGuardrailFields item) => veto switch
    {
        AvoidOvernightBinary => $"Earnings fall overnight ({item.UpcomingEarningsDate ?? "date not given"}); the gap risk is binary. {Advisory}",
        VetoNegativeCatalyst => $"Negative catalyst on record (for example dilution, distress or guidance cut). {Advisory}",
        VetoHighDtc => $"FINRA days to cover above {LongDtcVetoDays:0} marks a crowded short. {Advisory}",
        _ => Advisory
    };

    /// <summary>Formats a fraction as a signed percent with two decimals (0.04 -> +4.00%).</summary>
    private static string Percent(decimal fraction) => (fraction * 100m).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%";
}

/// <summary>
/// Resolves Market Predictor guardrails for a list of tickers across cohorts: each ticker is answered by the
/// first cohort whose verified live snapshot contains it. Results are cached briefly because the Desk asks
/// every few seconds while the snapshot changes once a night. Never places, blocks or sizes an order.
/// </summary>
public sealed class MarketPredictorGuardrailService(
    MarketPredictorHttpClient client,
    IMemoryCache cache,
    ILogger<MarketPredictorGuardrailService> logger)
{
    private static readonly TimeSpan SuccessLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim readGate = new(1, 1);

    public bool IsConfigured => client.IsConfigured;

    /// <summary>
    /// The order ticket's advisory check for a long entry on <paramref name="symbol"/> against the live midpoint.
    /// Not configured, unavailable and missing evidence are reported as such, never as clear.
    /// </summary>
    public async Task<TicketGuardrailWarning> EvaluateTicketAsync(string symbol, decimal? liveMid, DateTimeOffset? quoteTimestampUtc, CancellationToken cancellationToken)
    {
        var normalized = (symbol ?? String.Empty).Trim().ToUpperInvariant();
        if (!client.IsConfigured)
            return TicketGuardrailWarning.NotConfigured(normalized, liveMid, quoteTimestampUtc);
        if (cache.TryGetValue<TickerGuardrail>(WatchlistTickerCacheKey(normalized), out var cachedTicker) && cachedTicker is not null)
            return MarketPredictorGuardrails.ComposeTicketWarning(normalized, cachedTicker, liveMid, quoteTimestampUtc);
        var view = await ReadAsync([normalized], [], [], cancellationToken);
        return MarketPredictorGuardrails.ComposeTicketWarning(normalized, view.ByTicker.GetValueOrDefault(normalized), liveMid, quoteTimestampUtc);
    }

    /// <summary>
    /// Cached guardrails for display. Held symbols are monitored as positions; the rest as watchlist symbols.
    /// Uses a single-flight gate so concurrent Desk streams share one upstream read on a cold cache.
    /// </summary>
    /// <param name="cohortOrder">Cohorts to try in order; for example the selected mp: cohort first.</param>
    public async Task<GuardrailView> ReadAsync(
        IReadOnlyCollection<string> symbols,
        IReadOnlyCollection<string> heldSymbols,
        IReadOnlyList<string> cohortOrder,
        CancellationToken cancellationToken)
    {
        if (!client.IsConfigured || symbols.Count == 0) return GuardrailView.NotConfigured;
        var orderedCohorts = OrderedCohorts(cohortOrder);
        var key = CacheKey(symbols, heldSymbols, orderedCohorts);
        if (cache.TryGetValue<GuardrailView>(key, out var cached) && cached is not null) return cached;
        await readGate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue<GuardrailView>(key, out cached) && cached is not null) return cached;
            var view = await ResolveAsync(symbols, heldSymbols, orderedCohorts, cancellationToken, includeFallbackCohorts: true);
            var lifetime = view.Error is null ? SuccessLifetime : FailureLifetime;
            cache.Set(key, view, lifetime);
            if (view.Error is null && view.SnapshotManifestSha256 is not null &&
                orderedCohorts.Count > 0 && orderedCohorts[0] == MarketPredictorCohorts.Sp500)
            {
                var heldSet = new HashSet<string>(Normalize(heldSymbols), StringComparer.OrdinalIgnoreCase);
                foreach (var (ticker, guardrail) in view.ByTicker)
                    if (!heldSet.Contains(ticker)) cache.Set(WatchlistTickerCacheKey(ticker), guardrail, SuccessLifetime);
            }
            return view;
        }
        finally { readGate.Release(); }
    }

    /// <summary>
    /// Uncached resolution. Tickers not found in one cohort are retried in the next. When
    /// <paramref name="includeFallbackCohorts"/> is false, only the requested cohorts are queried.
    /// </summary>
    public async Task<GuardrailView> ResolveAsync(
        IReadOnlyCollection<string> symbols,
        IReadOnlyCollection<string> heldSymbols,
        IReadOnlyList<string> cohortOrder,
        CancellationToken cancellationToken,
        bool includeFallbackCohorts = true)
    {
        var remaining = Normalize(symbols);
        var held = new HashSet<string>(Normalize(heldSymbols), StringComparer.OrdinalIgnoreCase);
        var resolved = new Dictionary<string, TickerGuardrail>(StringComparer.OrdinalIgnoreCase);
        var cohortsToQuery = includeFallbackCohorts
            ? OrderedCohorts(cohortOrder)
            : cohortOrder.Where(MarketPredictorCohorts.IsKnown).Distinct(StringComparer.Ordinal).ToArray();
        if (cohortsToQuery.Count == 0)
        {
            const string noCohortReason = "No valid Market Predictor cohort was requested.";
            foreach (var ticker in remaining)
                resolved[ticker] = MarketPredictorGuardrails.Unverified(ticker, "invalid_request", noCohortReason);
            return new GuardrailView(new MacroPosture("Macro 2-of-3: unavailable", "muted", noCohortReason, null, null, null),
                resolved, null, null, noCohortReason);
        }

        CohortMonitorResult? firstLive = null;
        string? error = null, notLiveReason = null;
        foreach (var cohort in cohortsToQuery)
        {
            if (remaining.Count == 0) break;
            var result = await client.MonitorAsync(cohort,
                remaining.Where(held.Contains).Select(ticker => new CohortMonitorPosition(ticker)).ToArray(),
                remaining.Where(ticker => !held.Contains(ticker)).ToArray(), cancellationToken);
            if (!result.IsAvailable)
            {
                error ??= result.AvailabilityReason ?? "Market Predictor is unavailable.";
                logger.LogInformation("Market Predictor guardrails unavailable for cohort {Cohort}: {Reason}", cohort, result.AvailabilityReason);
                continue;
            }
            foreach (var invalid in result.Items.Where(item => String.Equals(item.Status, "invalid_ticker", StringComparison.Ordinal)))
                resolved[invalid.Ticker] = MarketPredictorGuardrails.Unverified(invalid.Ticker, "invalid_ticker",
                    invalid.Explanation ?? "Ticker is not a canonical US symbol.");
            remaining = remaining.Where(ticker => !resolved.ContainsKey(ticker)).ToList();
            if (!result.IsLive)
            {
                if (remaining.Count > 0)
                    notLiveReason ??= $"Market Predictor has no verified live snapshot for {cohort} (it answered from its historical bundle, session {result.SessionDate ?? "unknown"}).";
                continue;
            }
            firstLive ??= result;
            foreach (var item in result.Items.Where(item => item.IsMonitored))
                resolved[item.Ticker] = MarketPredictorGuardrails.FromMonitored(item, cohort, result.SessionDate);
            remaining = remaining.Where(ticker => !resolved.ContainsKey(ticker)).ToList();
        }
        var effectiveError = error ?? notLiveReason;
        var unresolvedStatus = error is not null ? "unavailable" : notLiveReason is not null ? "no_live_snapshot" : "out_of_universe";
        var unresolvedReason = effectiveError ?? "Not in any Market Predictor cohort's latest live snapshot.";
        foreach (var ticker in remaining)
            resolved[ticker] = MarketPredictorGuardrails.Unverified(ticker, unresolvedStatus, unresolvedReason);
        var posture = firstLive is not null
            ? MarketPredictorGuardrails.Posture(firstLive.MacroRegime,
                firstLive.Items.FirstOrDefault(item => item.IsMonitored)?.Macro2Of3Stress, firstLive.SessionDate, isLive: true)
            : error is not null
                ? new MacroPosture("Macro 2-of-3: unavailable", "muted", error, null, null, null)
                : MarketPredictorGuardrails.Posture(null, null, null, isLive: false);
        return new GuardrailView(posture, resolved, firstLive?.SessionDate, firstLive?.SnapshotManifestSha256, effectiveError);
    }

    /// <summary>Requested cohorts first (known names only, no repeats), then the remaining cohorts in default order.</summary>
    public static IReadOnlyList<string> OrderedCohorts(IReadOnlyList<string> preferred) =>
        preferred.Where(MarketPredictorCohorts.IsKnown).Concat(MarketPredictorCohorts.All).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Trims, upper-cases and deduplicates symbols, dropping blanks.</summary>
    private static List<string> Normalize(IEnumerable<string> symbols) => symbols
        .Where(symbol => !String.IsNullOrWhiteSpace(symbol))
        .Select(symbol => symbol.Trim().ToUpperInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Canonical cache key over effective cohort order, requested symbols and only the held subset of those symbols.</summary>
    private static string CacheKey(IEnumerable<string> symbols, IEnumerable<string> held, IEnumerable<string> orderedCohorts)
    {
        var normalizedSymbols = Normalize(symbols);
        var symbolSet = new HashSet<string>(normalizedSymbols, StringComparer.OrdinalIgnoreCase);
        return "mp-guardrails:" + String.Join(',', orderedCohorts) + "|" +
            String.Join(',', normalizedSymbols.Order(StringComparer.Ordinal)) + "|" +
            String.Join(',', Normalize(held).Where(symbolSet.Contains).Order(StringComparer.Ordinal));
    }

    /// <summary>Per-ticker cache key for watchlist (non-held) guardrails evaluated in default cohort order.</summary>
    private static string WatchlistTickerCacheKey(string normalizedSymbol) => "mp-watchlist-ticker:" + normalizedSymbol;
}
