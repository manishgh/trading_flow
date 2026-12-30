using System.Text.Json.Serialization;

namespace TradingFlow.Web.Services;

public sealed record MarketPredictorHealth(string Status, string Detail);

public sealed record MarketPredictorResult(
    string Contract,
    string Ticker,
    string Mode,
    string RequestedHorizon,
    string ResolvedHorizon,
    string? RequestId,
    string? SnapshotId,
    DateTimeOffset? GeneratedAtUtc,
    string FinalSignal,
    string ReadinessStatus,
    IReadOnlyList<string> Errors,
    PredictorModelInfo? Model,
    PredictorSwingPrediction? Swing,
    string AvailabilityStatus,
    string? AvailabilityReason)
{
    public string ErrorSummary => String.Join("; ", Errors.Select(
        TradingFlow.Contracts.Evidence.PredictorEvidenceDisplay.FormatReason));

    public bool IsValidPromotedEvidence =>
        AvailabilityStatus == "available" &&
        ReadinessStatus.Equals("valid", StringComparison.OrdinalIgnoreCase) &&
        String.Equals(Model?.Status, "promoted", StringComparison.OrdinalIgnoreCase);

    public bool IsValidPaperEvidence =>
        AvailabilityStatus == "available" &&
        ReadinessStatus.Equals("valid", StringComparison.OrdinalIgnoreCase) &&
        (String.Equals(Model?.Status, "promoted", StringComparison.OrdinalIgnoreCase) ||
         String.Equals(Model?.Status, "candidate", StringComparison.OrdinalIgnoreCase));

    public static MarketPredictorResult Unavailable(
        string ticker,
        string mode,
        string horizon,
        string status,
        string reason) => new(
            String.Empty, // No accepted response contract is available.
            ticker,
            mode,
            horizon,
            horizon,
            null,
            null,
            null,
            "not_ready",
            "invalid",
            [reason],
            null,
            null,
            status,
            reason);
}

internal sealed record PredictorRequest(
    [property: JsonPropertyName("tickers")] IReadOnlyList<string> Tickers,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("horizon")] string Horizon,
    [property: JsonPropertyName("as_of")] DateTimeOffset AsOf);

internal sealed record PredictorResponse(
    [property: JsonPropertyName("contract_version")] string? Contract,
    [property: JsonPropertyName("request_id")] string RequestId,
    [property: JsonPropertyName("generated_at_utc")] DateTimeOffset GeneratedAtUtc,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("horizon")] string? Horizon,
    [property: JsonPropertyName("resolved_horizons")] IReadOnlyDictionary<string, string> ResolvedHorizons,
    [property: JsonPropertyName("models")] IReadOnlyDictionary<string, PredictorModelInfo> Models,
    [property: JsonPropertyName("predictions")] IReadOnlyList<PredictorTickerPrediction> Predictions,
    [property: JsonPropertyName("errors")] IReadOnlyList<string> Errors,
    [property: JsonPropertyName("snapshot_id")] string? SnapshotId);

internal sealed record PredictorHealthResponse(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason")] string? Reason);

public sealed record PredictorModelInfo(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("model_type")] string? ModelType,
    [property: JsonPropertyName("schema_version")] string? SchemaVersion,
    [property: JsonPropertyName("target")] string? Target,
    [property: JsonPropertyName("artifact_sha256")] string? ArtifactSha256,
    [property: JsonPropertyName("training_data_end")] string? TrainingDataEnd);

internal sealed record PredictorTickerPrediction(
    [property: JsonPropertyName("ticker")] string Ticker,
    [property: JsonPropertyName("final_signal")] string FinalSignal,
    [property: JsonPropertyName("readiness_status")] string ReadinessStatus,
    [property: JsonPropertyName("swing")] PredictorSwingPrediction? Swing,
    [property: JsonPropertyName("errors")] IReadOnlyList<string> Errors);

public sealed record PredictorSwingPrediction(
    [property: JsonPropertyName("probability")] decimal? Probability,
    [property: JsonPropertyName("decision_score")] decimal? DecisionScore,
    [property: JsonPropertyName("signal")] string Signal,
    [property: JsonPropertyName("rank")] int? Rank,
    [property: JsonPropertyName("return_1d")] decimal? Return1D,
    [property: JsonPropertyName("volume_z20")] decimal? VolumeZ20,
    [property: JsonPropertyName("global_context")] PredictorGlobalContext GlobalContext,
    [property: JsonPropertyName("catalyst")] PredictorCatalyst Catalyst,
    [property: JsonPropertyName("readiness")] PredictorReadiness Readiness);

public sealed record PredictorReadiness(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reasons")] IReadOnlyList<string> Reasons,
    [property: JsonPropertyName("latest_price_date")] string? LatestPriceDate,
    [property: JsonPropertyName("price_feed")] string PriceFeed,
    [property: JsonPropertyName("benchmark_status")] string BenchmarkStatus,
    [property: JsonPropertyName("market_context_status")] string MarketContextStatus,
    [property: JsonPropertyName("model_status")] string ModelStatus,
    [property: JsonPropertyName("source_status")] string SourceStatus);

public sealed record PredictorCatalyst(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("score")] decimal Score,
    [property: JsonPropertyName("event_count")] int EventCount,
    [property: JsonPropertyName("relevance")] decimal Relevance,
    [property: JsonPropertyName("minutes_since_latest")] decimal? MinutesSinceLatest,
    [property: JsonPropertyName("reasons")] IReadOnlyList<string> Reasons);

public sealed record PredictorGlobalContext(
    [property: JsonPropertyName("net_impact")] decimal NetImpact,
    [property: JsonPropertyName("active_flashpoints")] IReadOnlyList<string> ActiveFlashpoints);

/// <summary>
/// The three server-owned research cohorts served by Market Predictor's
/// <c>/v1/research/cohorts/*</c> routes. Membership is research evidence only.
/// </summary>
public static class MarketPredictorCohorts
{
    public const string Sp500 = "sp500";
    public const string MidcapLiquid = "midcap_liquid";
    public const string CatalystEarnings = "catalyst_earnings";

    /// <summary>Cohorts in the default lookup order used when a ticker's cohort is not known.</summary>
    public static readonly IReadOnlyList<string> All = [Sp500, MidcapLiquid, CatalystEarnings];

    /// <summary>True for a list Market Predictor still makes every night; it retired the other two on 22 December 2026.</summary>
    public static bool IsStillMade(string cohort) => cohort.Equals(MidcapLiquid, StringComparison.OrdinalIgnoreCase);

    /// <summary>True only for one of the three exact cohort names the service accepts.</summary>
    public static bool IsKnown(string? cohort) => cohort is not null && All.Contains(cohort, StringComparer.Ordinal);
}

/// <summary>
/// The per-ticker execution guardrail fields that both <c>latest-shadow</c>
/// candidates and <c>monitor</c> items carry. Every field stays null when the
/// service did not provide it; null is never coerced to zero or false.
/// </summary>
public interface ICohortGuardrailFields
{
    string Ticker { get; }
    decimal? RefCloseUsd { get; }
    decimal? Atr14Pct { get; }
    decimal? MedianDollarVolume20d { get; }
    decimal? MaxUnfavorableGapPct { get; }
    decimal? MaxChaseGapPct { get; }
    bool? Macro2Of3Stress { get; }
    bool? VixBackwardation { get; }
    decimal? FinraDaysToCover { get; }
    bool? FinraDtcVeto { get; }
    bool? OvernightEarningsBinary { get; }
    string? UpcomingEarningsDate { get; }
    CohortTechnicalSignal? TechnicalSignal { get; }
    CohortCatalystSignal? CatalystNewsSignal { get; }
    string? CombinedSignalAction { get; }
}

/// <summary>Technical momentum/trend signal as published; fractions, explicit missingness.</summary>
public sealed record CohortTechnicalSignal(
    [property: JsonPropertyName("score")] decimal? Score,
    [property: JsonPropertyName("momentum_rank_pct")] decimal? MomentumRankPct,
    [property: JsonPropertyName("above_sma50")] bool? AboveSma50,
    [property: JsonPropertyName("above_sma200")] bool? AboveSma200,
    [property: JsonPropertyName("action")] string? Action,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>Catalyst/news signal as published. <c>NEGATIVE_VETO</c> is the negative-catalyst state.</summary>
public sealed record CohortCatalystSignal(
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("positive_catalyst_score")] decimal? PositiveCatalystScore,
    [property: JsonPropertyName("negative_news_or_filing_trigger")] bool? NegativeNewsOrFilingTrigger,
    [property: JsonPropertyName("negative_shock_trigger")] bool? NegativeShockTrigger,
    [property: JsonPropertyName("macro_vix_panic_trigger")] bool? MacroVixPanicTrigger,
    [property: JsonPropertyName("binary_biotech")] bool? BinaryBiotech,
    [property: JsonPropertyName("reasons")] IReadOnlyList<string>? Reasons);

/// <summary>Alpaca SIP bar-collection audit recorded inside a nightly shadow snapshot's macro summary.</summary>
public sealed record CohortBarsAudit(
    [property: JsonPropertyName("bars_source")] string? BarsSource,
    [property: JsonPropertyName("batches_attempted")] int? BatchesAttempted,
    [property: JsonPropertyName("batches_failed")] int? BatchesFailed,
    [property: JsonPropertyName("symbols_requested")] int? SymbolsRequested,
    [property: JsonPropertyName("symbols_returned")] int? SymbolsReturned);

/// <summary>Alpaca news-collection audit recorded inside a nightly shadow snapshot's macro summary.</summary>
public sealed record CohortNewsAudit(
    [property: JsonPropertyName("news_source")] string? NewsSource,
    [property: JsonPropertyName("batches_attempted")] int? BatchesAttempted,
    [property: JsonPropertyName("batches_failed")] int? BatchesFailed,
    [property: JsonPropertyName("symbols_requested")] int? SymbolsRequested,
    [property: JsonPropertyName("articles_returned")] int? ArticlesReturned);

/// <summary>The snapshot-level macro regime and feed audit the nightly scorer recorded for its decision date.</summary>
public sealed record CohortMacroRegime(
    [property: JsonPropertyName("decision_date")] string? DecisionDate,
    [property: JsonPropertyName("macro_2of3_stress")] bool? Macro2Of3Stress,
    [property: JsonPropertyName("vix_backwardation")] bool? VixBackwardation,
    [property: JsonPropertyName("available")] bool? Available,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("finra_dtc_covered_symbols")] int? FinraDtcCoveredSymbols = null,
    [property: JsonPropertyName("finra_dtc_veto_count")] int? FinraDtcVetoCount = null,
    [property: JsonPropertyName("active_exclusions_count")] int? ActiveExclusionsCount = null,
    [property: JsonPropertyName("bars_audit")] CohortBarsAudit? BarsAudit = null,
    [property: JsonPropertyName("news_audit")] CohortNewsAudit? NewsAudit = null,
    [property: JsonPropertyName("retrospective_replay")] bool? RetrospectiveReplay = null);

/// <summary>One ranked candidate from a verified pre-entry shadow snapshot (research only, never an order).</summary>
public sealed record CohortShadowCandidate(
    [property: JsonPropertyName("rank")] int? Rank,
    [property: JsonPropertyName("security_id")] string? SecurityId,
    [property: JsonPropertyName("ticker")] string Ticker,
    [property: JsonPropertyName("sector")] string? Sector,
    [property: JsonPropertyName("score")] decimal? Score,
    [property: JsonPropertyName("target_weight")] decimal? TargetWeight,
    [property: JsonPropertyName("binary_biotech")] bool? BinaryBiotech,
    [property: JsonPropertyName("ref_close_usd")] decimal? RefCloseUsd,
    [property: JsonPropertyName("atr_14_pct")] decimal? Atr14Pct,
    [property: JsonPropertyName("median_dollar_volume_20d")] decimal? MedianDollarVolume20d,
    [property: JsonPropertyName("max_unfavorable_gap_pct")] decimal? MaxUnfavorableGapPct,
    [property: JsonPropertyName("max_chase_gap_pct")] decimal? MaxChaseGapPct,
    [property: JsonPropertyName("macro_2of3_stress")] bool? Macro2Of3Stress,
    [property: JsonPropertyName("vix_backwardation")] bool? VixBackwardation,
    [property: JsonPropertyName("finra_days_to_cover")] decimal? FinraDaysToCover,
    [property: JsonPropertyName("finra_dtc_veto")] bool? FinraDtcVeto,
    [property: JsonPropertyName("overnight_earnings_binary")] bool? OvernightEarningsBinary,
    [property: JsonPropertyName("upcoming_earnings_date")] string? UpcomingEarningsDate,
    [property: JsonPropertyName("technical_signal")] CohortTechnicalSignal? TechnicalSignal,
    [property: JsonPropertyName("catalyst_news_signal")] CohortCatalystSignal? CatalystNewsSignal,
    [property: JsonPropertyName("combined_signal_action")] string? CombinedSignalAction,
    [property: JsonPropertyName("actionable")] bool? Actionable) : ICohortGuardrailFields;

/// <summary>
/// The latest SHA-256 verified pre-entry shadow shortlist for one cohort. When
/// <see cref="IsAvailable"/> is false the candidates are empty and
/// <see cref="AvailabilityReason"/> says what failed; a failure is never an empty success.
/// </summary>
public sealed record CohortShadowShortlist(
    [property: JsonPropertyName("cohort")] string? Cohort,
    [property: JsonPropertyName("decision_date")] string? DecisionDate,
    [property: JsonPropertyName("intended_entry_date")] string? IntendedEntryDate,
    [property: JsonPropertyName("recorded_at_utc")] DateTimeOffset? RecordedAtUtc,
    [property: JsonPropertyName("intended_entry_open_utc")] DateTimeOffset? IntendedEntryOpenUtc,
    [property: JsonPropertyName("observation_mode")] string? ObservationMode,
    [property: JsonPropertyName("research_only")] bool? ResearchOnly,
    [property: JsonPropertyName("actionable")] bool? Actionable,
    [property: JsonPropertyName("bundle_manifest_sha256")] string? BundleManifestSha256,
    [property: JsonPropertyName("snapshot_manifest_sha256")] string? SnapshotManifestSha256,
    [property: JsonPropertyName("macro_regime_summary")] CohortMacroRegime? MacroRegime,
    [property: JsonPropertyName("ranked_candidates")] IReadOnlyList<CohortShadowCandidate>? Candidates)
{
    /// <summary>"available", or why not: not_configured, unauthorized, unavailable, invalid_request, incompatible.</summary>
    [JsonIgnore] public string AvailabilityStatus { get; init; } = "available";
    [JsonIgnore] public string? AvailabilityReason { get; init; }
    [JsonIgnore] public bool IsAvailable => AvailabilityStatus == "available";

    /// <summary>A failed read for <paramref name="cohort"/> carrying the exact reason and no candidates.</summary>
    public static CohortShadowShortlist Unavailable(string cohort, string status, string reason) =>
        new(cohort, null, null, null, null, null, true, false, null, null, null, [])
        { AvailabilityStatus = status, AvailabilityReason = reason };
}

/// <summary>One held position sent to <c>/monitor</c>; the entry date is optional on the service.</summary>
public sealed record CohortMonitorPosition(string Ticker, DateOnly? EntryDate = null);

/// <summary>One monitored ticker: a held position or a watchlist symbol, with guardrails and the combined action.</summary>
public sealed record CohortMonitorItem(
    [property: JsonPropertyName("ticker")] string Ticker,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("currently_held")] bool? CurrentlyHeld,
    [property: JsonPropertyName("entry_date")] string? EntryDate,
    [property: JsonPropertyName("security_id")] string? SecurityId,
    [property: JsonPropertyName("sector")] string? Sector,
    [property: JsonPropertyName("ref_close_usd")] decimal? RefCloseUsd,
    [property: JsonPropertyName("atr_14_pct")] decimal? Atr14Pct,
    [property: JsonPropertyName("median_dollar_volume_20d")] decimal? MedianDollarVolume20d,
    [property: JsonPropertyName("max_unfavorable_gap_pct")] decimal? MaxUnfavorableGapPct,
    [property: JsonPropertyName("max_chase_gap_pct")] decimal? MaxChaseGapPct,
    [property: JsonPropertyName("macro_2of3_stress")] bool? Macro2Of3Stress,
    [property: JsonPropertyName("vix_backwardation")] bool? VixBackwardation,
    [property: JsonPropertyName("finra_days_to_cover")] decimal? FinraDaysToCover,
    [property: JsonPropertyName("finra_dtc_veto")] bool? FinraDtcVeto,
    [property: JsonPropertyName("overnight_earnings_binary")] bool? OvernightEarningsBinary,
    [property: JsonPropertyName("upcoming_earnings_date")] string? UpcomingEarningsDate,
    [property: JsonPropertyName("technical_signal")] CohortTechnicalSignal? TechnicalSignal,
    [property: JsonPropertyName("catalyst_news_signal")] CohortCatalystSignal? CatalystNewsSignal,
    [property: JsonPropertyName("combined_signal_action")] string? CombinedSignalAction,
    [property: JsonPropertyName("explanation")] string? Explanation,
    [property: JsonPropertyName("unavailable_features")] IReadOnlyList<string>? UnavailableFeatures,
    [property: JsonPropertyName("actionable")] bool? Actionable) : ICohortGuardrailFields
{
    /// <summary>True when the service found this ticker in the cohort's snapshot (status "monitored").</summary>
    [JsonIgnore] public bool IsMonitored => String.Equals(Status, "monitored", StringComparison.Ordinal);

    /// <summary>
    /// A ticker the adapter could not obtain an answer for (for example an invalid symbol or one the
    /// service left out of its response). Every guardrail field is null, so nothing can read as a pass.
    /// </summary>
    public static CohortMonitorItem Missing(string ticker, bool currentlyHeld, string status, string explanation) =>
        new(Ticker: ticker, Status: status, CurrentlyHeld: currentlyHeld, EntryDate: null, SecurityId: null, Sector: null,
            RefCloseUsd: null, Atr14Pct: null, MedianDollarVolume20d: null, MaxUnfavorableGapPct: null, MaxChaseGapPct: null,
            Macro2Of3Stress: null, VixBackwardation: null, FinraDaysToCover: null, FinraDtcVeto: null,
            OvernightEarningsBinary: null, UpcomingEarningsDate: null, TechnicalSignal: null, CatalystNewsSignal: null,
            CombinedSignalAction: null, Explanation: explanation, UnavailableFeatures: null, Actionable: false);
}

/// <summary>
/// The merged answer of one or more <c>/monitor</c> batches for one cohort. Items
/// keep the service's order. When unavailable, <see cref="Items"/> is empty.
/// </summary>
/// <param name="SourceMode">"live_shadow_snapshot" for the nightly live snapshot; null when the service fell back to its historical bundle.</param>
public sealed record CohortMonitorResult(
    string Cohort,
    string AvailabilityStatus,
    string? AvailabilityReason,
    string? SessionDate,
    string? IntendedEntryDate,
    string? SourceMode,
    string? SnapshotManifestSha256,
    string? LiveScoresSha256,
    CohortMacroRegime? MacroRegime,
    IReadOnlyList<CohortMonitorItem> Items)
{
    public const string LiveSourceMode = "live_shadow_snapshot";
    public bool IsAvailable => AvailabilityStatus == "available";

    /// <summary>True only for answers read from the verified nightly live snapshot, not the historical fallback bundle.</summary>
    public bool IsLive => IsAvailable && String.Equals(SourceMode, LiveSourceMode, StringComparison.Ordinal);

    /// <summary>A failed monitor read carrying the exact reason and no items.</summary>
    public static CohortMonitorResult Unavailable(string cohort, string status, string reason) =>
        new(cohort, status, reason, null, null, null, null, null, null, []);
}

internal sealed record CohortMonitorPositionWire(
    [property: JsonPropertyName("ticker")] string Ticker,
    [property: JsonPropertyName("entry_date")] string? EntryDate);

internal sealed record CohortMonitorRequestWire(
    [property: JsonPropertyName("cohort")] string Cohort,
    [property: JsonPropertyName("positions")] IReadOnlyList<CohortMonitorPositionWire> Positions,
    [property: JsonPropertyName("watchlist")] IReadOnlyList<string> Watchlist,
    [property: JsonPropertyName("exclude_binary_biotech")] bool ExcludeBinaryBiotech);

internal sealed record CohortMonitorResponseWire(
    [property: JsonPropertyName("cohort")] string? Cohort,
    [property: JsonPropertyName("session_date")] string? SessionDate,
    [property: JsonPropertyName("intended_entry_date")] string? IntendedEntryDate,
    [property: JsonPropertyName("source_mode")] string? SourceMode,
    [property: JsonPropertyName("research_only")] bool? ResearchOnly,
    [property: JsonPropertyName("actionable")] bool? Actionable,
    [property: JsonPropertyName("snapshot_manifest_sha256")] string? SnapshotManifestSha256,
    [property: JsonPropertyName("live_scores_sha256")] string? LiveScoresSha256,
    [property: JsonPropertyName("macro_regime_summary")] CohortMacroRegime? MacroRegime,
    [property: JsonPropertyName("monitored_positions")] IReadOnlyList<CohortMonitorItem>? MonitoredPositions,
    [property: JsonPropertyName("monitored_watchlist")] IReadOnlyList<CohortMonitorItem>? MonitoredWatchlist);

/// <summary>One research cohort's bundle integrity and OOS coverage reported by <c>GET /v1/research/cohorts</c>.</summary>
public sealed record CohortCatalogItem(
    [property: JsonPropertyName("cohort")] string? Cohort,
    [property: JsonPropertyName("horizon_sessions")] int? HorizonSessions,
    [property: JsonPropertyName("model_name")] string? ModelName,
    [property: JsonPropertyName("research_only")] bool? ResearchOnly,
    [property: JsonPropertyName("actionable")] bool? Actionable,
    [property: JsonPropertyName("acceptance_passed")] bool? AcceptancePassed,
    [property: JsonPropertyName("integrity_verified")] bool? IntegrityVerified,
    [property: JsonPropertyName("available")] bool? Available,
    [property: JsonPropertyName("bundle_manifest_sha256")] string? BundleManifestSha256,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>Catalog response from <c>GET /v1/research/cohorts</c> (always research_only, actionable=false).</summary>
public sealed record CohortCatalogResponse(
    [property: JsonPropertyName("boundary")] string? Boundary,
    [property: JsonPropertyName("actionable")] bool? Actionable,
    [property: JsonPropertyName("cohorts")] IReadOnlyList<CohortCatalogItem>? Cohorts);

[JsonSerializable(typeof(PredictorRequest))]
[JsonSerializable(typeof(PredictorResponse))]
[JsonSerializable(typeof(PredictorHealthResponse))]
[JsonSerializable(typeof(CohortShadowShortlist))]
[JsonSerializable(typeof(CohortMonitorRequestWire))]
[JsonSerializable(typeof(CohortMonitorResponseWire))]
[JsonSerializable(typeof(CohortCatalogResponse))]
internal sealed partial class PredictorJsonContext : JsonSerializerContext;
