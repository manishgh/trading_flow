using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;

namespace TradingFlow.Tests;

/// <summary>
/// A deterministic in-memory stand-in for Market Predictor's research cohort routes, shared by the client,
/// guardrail, Desk and paper-universe tests. It records every request and never opens a socket.
/// </summary>
internal sealed class FakeMarketPredictor : HttpMessageHandler
{
    public const string SnapshotSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string SessionDate = "2026-12-09";

    /// <summary>Ranked shortlist tickers per cohort served by latest-shadow.</summary>
    public Dictionary<string, string[]> Shortlists { get; } = new(StringComparer.Ordinal);

    /// <summary>Per cohort, the monitored ticker answers; any other ticker is answered out_of_universe.</summary>
    public Dictionary<string, Dictionary<string, MonitorSpec>> Cohorts { get; } = new(StringComparer.Ordinal);

    /// <summary>Forces an HTTP status for every request whose path contains the key.</summary>
    public Dictionary<string, HttpStatusCode> Failures { get; } = new(StringComparer.Ordinal);

    public bool? MacroStress { get; set; } = false;
    public bool? VixBackwardation { get; set; }
    /// <summary>The model package the lists name; the approved one unless a test says otherwise.</summary>
    public string ModelSha { get; set; } = CohortPaperOptions.ModelOf14December2026;
    public bool ServeCohortCatalog { get; set; } = true;
    public string? FailingCatalogCohort { get; set; }
    public HttpStatusCode LegacyHealthStatus { get; set; } = HttpStatusCode.ServiceUnavailable;
    public string LegacyHealthBody { get; set; } = """{"status":"not_ready","reason":"Legacy single-model serving retired; use /v1/research/cohorts."}""";
    public string LegacyHealthMediaType { get; set; } = "application/json";
    public string CatalogBoundary { get; set; } = "research_only";
    public bool NullAuditSubfields { get; set; }
    public string SourceMode { get; set; } = "live_shadow_snapshot";
    public List<(HttpMethod Method, string PathAndQuery, string? Body, string? Authorization)> Requests { get; } = [];

    /// <summary>Guardrail fields for one monitored ticker; null fields are emitted as JSON null.</summary>
    public sealed record MonitorSpec(
        string Action = "BUY",
        decimal? DaysToCover = 2.5m,
        bool? DtcVeto = false,
        bool? OvernightBinary = false,
        string? CatalystState = "NEUTRAL",
        decimal? RefClose = 100m,
        decimal? AtrPct = 0.021m,
        string? EarningsDate = null,
        bool? NegativeNewsOrFilingTrigger = null,
        bool? NegativeShockTrigger = null,
        bool? MacroVixPanicTrigger = null);

    public MarketPredictorHttpClient CreateClient(TimeSpan? timeout = null, string? token = "test-token", DateTimeOffset? now = null)
    {
        var baseUri = new Uri("http://predictor.test/");
        return new MarketPredictorHttpClient(
            new HttpClient(this) { BaseAddress = baseUri },
            new MarketPredictorOptions(baseUri, timeout ?? TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(15), token),
            new FixedClock(now ?? new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)),
            NullLogger<MarketPredictorHttpClient>.Instance);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.PathAndQuery;
        Requests.Add((request.Method, path, body, request.Headers.Authorization?.ToString()));
        foreach (var (key, status) in Failures)
            if (path.Contains(key, StringComparison.Ordinal)) return new HttpResponseMessage(status);
        if (path == "/v1/health/ready")
            return new HttpResponseMessage(LegacyHealthStatus) { Content = new StringContent(LegacyHealthBody, Encoding.UTF8, LegacyHealthMediaType) };
        if (path == "/v1/research/cohorts" && ServeCohortCatalog)
            return Json(CohortCatalogJson(FailingCatalogCohort, CatalogBoundary));
        if (path.StartsWith("/v1/research/cohorts/latest-shadow", StringComparison.Ordinal))
            return Json(Shortlist(QueryValue(path, "cohort")));
        if (path == "/v1/research/cohorts/monitor")
            return Json(Monitor(JsonNode.Parse(body!)!));
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private string Shortlist(string cohort)
    {
        var tickers = Shortlists.GetValueOrDefault(cohort) ?? [];
        var specs = Cohorts.GetValueOrDefault(cohort);
        return ShortlistJson(cohort, tickers.Select(ticker => (ticker, specs?.GetValueOrDefault(ticker) ?? new MonitorSpec())).ToArray(),
            MacroStress, VixBackwardation, NullAuditSubfields, ModelSha);
    }

    /// <summary>Builds a simulated <c>/v1/research/cohorts</c> catalog payload, optionally marking one cohort failed or altering the boundary.</summary>
    public static string CohortCatalogJson(string? failingCohort = null, string boundary = "research_only") => new JsonObject
    {
        ["boundary"] = boundary,
        ["actionable"] = false,
        ["cohorts"] = new JsonArray(MarketPredictorCohorts.All.Select(cohort => (JsonNode)new JsonObject
        {
            ["cohort"] = cohort,
            ["research_only"] = true,
            ["actionable"] = false,
            ["integrity_verified"] = !String.Equals(cohort, failingCohort, StringComparison.Ordinal),
            ["available"] = !String.Equals(cohort, failingCohort, StringComparison.Ordinal),
            ["reason"] = String.Equals(cohort, failingCohort, StringComparison.Ordinal) ? "manifest_hash_mismatch" : null,
            ["bundle_manifest_sha256"] = SnapshotSha
        }).ToArray())
    }.ToJsonString();

    private string Monitor(JsonNode request)
    {
        var cohort = request["cohort"]!.GetValue<string>();
        var specs = Cohorts.GetValueOrDefault(cohort) ?? [];
        JsonArray Items(IEnumerable<string> tickers, bool held) => new(tickers.Select(ticker =>
            (JsonNode)(specs.TryGetValue(ticker, out var spec) ? Item(ticker, held, spec) : OutOfUniverse(ticker, held))).ToArray());
        var positions = request["positions"]!.AsArray().Select(node => node!["ticker"]!.GetValue<string>());
        var watchlist = request["watchlist"]!.AsArray().Select(node => node!.GetValue<string>());
        return new JsonObject
        {
            ["boundary"] = "research_only",
            ["cohort"] = cohort,
            ["session_date"] = SessionDate,
            ["intended_entry_date"] = "2026-12-10",
            ["source_mode"] = SourceMode == "" ? null : SourceMode,
            ["research_only"] = true,
            ["actionable"] = false,
            ["snapshot_manifest_sha256"] = SnapshotSha,
            ["live_scores_sha256"] = SnapshotSha,
            ["macro_regime_summary"] = new JsonObject { ["decision_date"] = SessionDate, ["macro_2of3_stress"] = MacroStress, ["vix_backwardation"] = null, ["available"] = true, ["reason"] = null },
            ["monitored_positions"] = Items(positions, true),
            ["monitored_watchlist"] = Items(watchlist, false)
        }.ToJsonString();
    }

    /// <summary>A verified latest-shadow body for <paramref name="cohort"/>.</summary>
    public static string ShortlistJson(string cohort, params (string Ticker, MonitorSpec Spec)[] candidates) =>
        ShortlistJson(cohort, candidates, macroStress: false, vixBackwardation: null);

    /// <summary>A verified latest-shadow body for <paramref name="cohort"/> with explicit macro and feed audit fields.</summary>
    public static string ShortlistJson(
        string cohort,
        IReadOnlyList<(string Ticker, MonitorSpec Spec)> candidates,
        bool? macroStress,
        bool? vixBackwardation,
        bool nullAuditSubfields = false,
        string modelSha = CohortPaperOptions.ModelOf14December2026) => new JsonObject
    {
        ["boundary"] = "research_only",
        ["cohort"] = cohort,
        ["decision_date"] = SessionDate,
        ["intended_entry_date"] = "2026-12-10",
        ["recorded_at_utc"] = "2026-12-09T21:30:00Z",
        ["intended_entry_open_utc"] = "2026-12-10T14:30:00Z",
        ["observation_mode"] = "prospective_shadow_only",
        ["research_only"] = true,
        ["actionable"] = false,
        ["bundle_manifest_sha256"] = modelSha,
        ["snapshot_manifest_sha256"] = SnapshotSha,
        ["macro_regime_summary"] = new JsonObject
        {
            ["decision_date"] = SessionDate,
            ["macro_2of3_stress"] = macroStress,
            ["vix_backwardation"] = vixBackwardation,
            ["available"] = true,
            ["reason"] = null,
            ["finra_dtc_covered_symbols"] = nullAuditSubfields ? null : 482,
            ["finra_dtc_veto_count"] = nullAuditSubfields ? null : 9,
            ["active_exclusions_count"] = nullAuditSubfields ? null : 14,
            ["bars_audit"] = new JsonObject
            {
                ["bars_source"] = nullAuditSubfields ? null : "alpaca_sip",
                ["batches_attempted"] = nullAuditSubfields ? null : 6,
                ["batches_failed"] = nullAuditSubfields ? null : 0,
                ["symbols_requested"] = nullAuditSubfields ? null : 500,
                ["symbols_returned"] = nullAuditSubfields ? null : 499
            },
            ["news_audit"] = new JsonObject
            {
                ["news_source"] = nullAuditSubfields ? null : "alpaca_news",
                ["batches_attempted"] = nullAuditSubfields ? null : 5,
                ["batches_failed"] = nullAuditSubfields ? null : 0,
                ["symbols_requested"] = nullAuditSubfields ? null : 500,
                ["articles_returned"] = nullAuditSubfields ? null : 312
            }
        },
        ["ranked_candidates"] = new JsonArray(candidates.Select((candidate, index) =>
        {
            var node = Guardrails(candidate.Ticker, candidate.Spec);
            node["rank"] = index + 1;
            node["security_id"] = "SEC-" + candidate.Ticker;
            node["sector"] = "Technology";
            node["score"] = 0.8;
            node["target_weight"] = 0.1;
            node["binary_biotech"] = false;
            node["actionable"] = false;
            return (JsonNode)node;
        }).ToArray())
    }.ToJsonString();

    private static JsonObject Item(string ticker, bool held, MonitorSpec spec)
    {
        var node = Guardrails(ticker, spec);
        node["status"] = "monitored";
        node["currently_held"] = held;
        node["entry_date"] = null;
        node["explanation"] = "fixture";
        node["unavailable_features"] = new JsonArray();
        node["actionable"] = false;
        return node;
    }

    private static JsonObject OutOfUniverse(string ticker, bool held) => new()
    {
        ["ticker"] = ticker, ["status"] = "out_of_universe", ["currently_held"] = held,
        ["ref_close_usd"] = null, ["atr_14_pct"] = null, ["finra_days_to_cover"] = null, ["finra_dtc_veto"] = null,
        ["overnight_earnings_binary"] = null, ["technical_signal"] = null, ["catalyst_news_signal"] = null,
        ["combined_signal_action"] = "UNAVAILABLE", ["explanation"] = "not in cohort", ["actionable"] = false
    };

    private static JsonObject Guardrails(string ticker, MonitorSpec spec) => new()
    {
        ["ticker"] = ticker,
        ["ref_close_usd"] = spec.RefClose,
        ["atr_14_pct"] = spec.AtrPct,
        ["median_dollar_volume_20d"] = 250_000_000m,
        ["max_unfavorable_gap_pct"] = -0.05m,
        ["max_chase_gap_pct"] = 0.04m,
        ["macro_2of3_stress"] = false,
        ["vix_backwardation"] = null,
        ["finra_days_to_cover"] = spec.DaysToCover,
        ["finra_dtc_veto"] = spec.DtcVeto,
        ["overnight_earnings_binary"] = spec.OvernightBinary,
        ["upcoming_earnings_date"] = spec.EarningsDate,
        ["technical_signal"] = new JsonObject { ["score"] = 0.8, ["momentum_rank_pct"] = 0.9, ["above_sma50"] = true, ["above_sma200"] = true, ["action"] = "BUY", ["reason"] = "fixture" },
        ["catalyst_news_signal"] = spec.CatalystState is null ? null : new JsonObject { ["state"] = spec.CatalystState, ["positive_catalyst_score"] = null, ["negative_news_or_filing_trigger"] = spec.NegativeNewsOrFilingTrigger, ["negative_shock_trigger"] = spec.NegativeShockTrigger, ["macro_vix_panic_trigger"] = spec.MacroVixPanicTrigger, ["binary_biotech"] = false, ["reasons"] = new JsonArray() },
        ["combined_signal_action"] = spec.Action
    };

    private static string QueryValue(string pathAndQuery, string name) =>
        pathAndQuery.Split('?', 2).ElementAtOrDefault(1)?.Split('&')
            .Select(part => part.Split('=', 2)).FirstOrDefault(pair => pair[0] == name)?[1] ?? String.Empty;

    private static HttpResponseMessage Json(string payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload, Encoding.UTF8, "application/json")
    };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
