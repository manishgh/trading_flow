using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TradingFlow.Web.Services;

/// <summary>
/// Read-only access to Market Predictor's research cohort routes
/// (<c>/v1/research/cohorts/latest-shadow</c> and <c>/v1/research/cohorts/monitor</c>).
/// Every answer must declare <c>research_only: true</c> and <c>actionable: false</c>;
/// anything else, an HTTP error, a timeout or malformed JSON is reported as unavailable
/// with its exact reason, never as an empty or passing result.
/// </summary>
public sealed partial class MarketPredictorHttpClient
{
    /// <summary>Largest top_k the latest-shadow route accepts.</summary>
    internal const int MaximumShadowTopK = 100;

    /// <summary>A failed research call: status code word plus the operator-facing reason.</summary>
    internal readonly record struct ResearchFailure(string Status, string Reason);

    /// <summary>
    /// Reads the latest SHA-256 verified pre-entry shadow shortlist for one cohort.
    /// </summary>
    /// <param name="cohort">sp500, midcap_liquid or catalyst_earnings.</param>
    /// <param name="topK">1..100 ranked candidates.</param>
    /// <returns>The validated shortlist, or an unavailable shortlist naming the failure.</returns>
    public async Task<CohortShadowShortlist> GetLatestShadowAsync(string cohort, int topK, CancellationToken cancellationToken)
    {
        if (!MarketPredictorCohorts.IsKnown(cohort))
            return CohortShadowShortlist.Unavailable(cohort ?? String.Empty, "invalid_request",
                $"'{cohort}' is not a Market Predictor cohort; use sp500, midcap_liquid or catalyst_earnings.");
        if (topK is < 1 or > MaximumShadowTopK)
            return CohortShadowShortlist.Unavailable(cohort, "invalid_request", "top_k must be between 1 and 100.");
        if (!options.IsConfigured)
            return CohortShadowShortlist.Unavailable(cohort, "not_configured", NotConfiguredReason);

        var path = $"v1/research/cohorts/latest-shadow?cohort={Uri.EscapeDataString(cohort)}&top_k={topK}";
        var (payload, failure) = await SendResearchAsync(
            () => new HttpRequestMessage(HttpMethod.Get, path),
            PredictorJsonContext.Default.CohortShadowShortlist,
            $"latest-shadow {cohort}",
            cancellationToken);
        if (failure is { } failed)
            return CohortShadowShortlist.Unavailable(cohort, failed.Status, failed.Reason);
        return ValidateShortlist(payload!, cohort, topK);
    }

    /// <summary>
    /// Monitors held positions and watchlist symbols against one cohort's latest snapshot.
    /// Symbols are deduplicated (a held symbol is not also sent as a watchlist symbol) and sent
    /// in batches of at most 100 unique tickers. All batches must succeed and come from the same
    /// snapshot; otherwise the whole result is unavailable, so a partial answer can never pass.
    /// </summary>
    /// <returns>Every requested valid ticker appears in the items; one the service omitted is marked not_returned.</returns>
    public async Task<CohortMonitorResult> MonitorAsync(
        string cohort,
        IReadOnlyList<CohortMonitorPosition> positions,
        IReadOnlyList<string> watchlist,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(watchlist);
        if (!MarketPredictorCohorts.IsKnown(cohort))
            return CohortMonitorResult.Unavailable(cohort ?? String.Empty, "invalid_request",
                $"'{cohort}' is not a Market Predictor cohort; use sp500, midcap_liquid or catalyst_earnings.");
        if (!options.IsConfigured)
            return CohortMonitorResult.Unavailable(cohort, "not_configured", NotConfiguredReason);

        var (requested, invalid) = PlanMonitorTickers(positions, watchlist);
        if (requested.Count == 0)
            return invalid.Count > 0
                ? new CohortMonitorResult(cohort, "invalid_request", "No canonical US tickers were supplied.", null, null, null, null, null, null, invalid)
                : new CohortMonitorResult(cohort, "available", null, null, null, null, null, null, null, invalid);

        var batches = new List<CohortMonitorResponseWire>();
        foreach (var batch in requested.Chunk(MaximumTickersPerRequest))
        {
            var (payload, failure) = await PostMonitorBatchAsync(cohort, batch, cancellationToken);
            if (failure is { } failed)
                return CohortMonitorResult.Unavailable(cohort, failed.Status, failed.Reason);
            var contractProblem = MonitorContractProblem(payload!, cohort, batches.FirstOrDefault()) ?? MonitorTickerProblem(payload!, batch);
            if (contractProblem is not null)
            {
                logger.LogWarning("Market Predictor monitor for {Cohort} was incompatible: {Problem}", cohort, contractProblem);
                return CohortMonitorResult.Unavailable(cohort, "incompatible", contractProblem);
            }
            batches.Add(payload!);
        }
        return MergeMonitorBatches(cohort, requested, invalid, batches);
    }

    private const string NotConfiguredReason =
        "Market Predictor endpoint is not configured. Set MarketPredictor:BaseUrl (and MarketPredictor:BearerToken) in appsettings.local.json.";

    /// <summary>One requested monitor ticker: held positions keep their entry date; watchlist symbols have none.</summary>
    private sealed record MonitorTicker(string Ticker, bool Held, DateOnly? EntryDate);

    /// <summary>
    /// Normalises and deduplicates the request. A symbol that is both held and watched is sent once as held.
    /// Invalid symbols never reach the service and come back as invalid_ticker items.
    /// </summary>
    private static (IReadOnlyList<MonitorTicker> Requested, IReadOnlyList<CohortMonitorItem> Invalid) PlanMonitorTickers(
        IReadOnlyList<CohortMonitorPosition> positions, IReadOnlyList<string> watchlist)
    {
        var requested = new List<MonitorTicker>();
        var invalid = new List<CohortMonitorItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Normalises one raw symbol and records it once (held entries win over watchlist duplicates; invalid symbols stay local).
        void Add(string? raw, bool held, DateOnly? entryDate)
        {
            var symbol = (raw ?? String.Empty).Trim().ToUpperInvariant();
            if (!IsCohortTicker(symbol))
            {
                if (seen.Add(symbol))
                    invalid.Add(CohortMonitorItem.Missing(symbol, held, "invalid_ticker", "Ticker is not a canonical US symbol; it was not sent."));
                return;
            }
            if (seen.Add(symbol)) requested.Add(new MonitorTicker(symbol, held, entryDate));
        }
        foreach (var position in positions) Add(position.Ticker, true, position.EntryDate);
        foreach (var symbol in watchlist) Add(symbol, false, null);
        return (requested, invalid);
    }

    /// <summary>Sends one monitor batch of at most 100 unique tickers.</summary>
    private Task<(CohortMonitorResponseWire? Payload, ResearchFailure? Failure)> PostMonitorBatchAsync(
        string cohort, IReadOnlyList<MonitorTicker> batch, CancellationToken cancellationToken)
    {
        var body = new CohortMonitorRequestWire(
            cohort,
            batch.Where(item => item.Held).Select(item => new CohortMonitorPositionWire(item.Ticker, item.EntryDate?.ToString("yyyy-MM-dd"))).ToArray(),
            batch.Where(item => !item.Held).Select(item => item.Ticker).ToArray(),
            ExcludeBinaryBiotech: true);
        return SendResearchAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "v1/research/cohorts/monitor")
            {
                Content = JsonContent.Create(body, PredictorJsonContext.Default.CohortMonitorRequestWire)
            },
            PredictorJsonContext.Default.CohortMonitorResponseWire,
            $"monitor {cohort} ({batch.Count} symbols)",
            cancellationToken);
    }

    /// <summary>
    /// Sends one research request with the configured timeout and classifies every failure:
    /// HTTP status (401/403/409/503 …), timeout, transport error and JSON mismatch.
    /// </summary>
    private async Task<(T? Payload, ResearchFailure? Failure)> SendResearchAsync<T>(
        Func<HttpRequestMessage> createRequest,
        JsonTypeInfo<T> typeInfo,
        string operation,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.RequestTimeout);
            using var lease = RentClient();
            using var request = createRequest();
            using var response = await lease.Client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Market Predictor {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
                return (null, DescribeHttpFailure((int)response.StatusCode));
            }
            var payload = await response.Content.ReadFromJsonAsync(typeInfo, timeout.Token);
            return payload is null
                ? (null, new ResearchFailure("incompatible", "Market Predictor returned an empty response body."))
                : (payload, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Market Predictor {Operation} timed out after {Timeout}.", operation, options.RequestTimeout);
            return (null, new ResearchFailure("unavailable",
                $"Market Predictor did not answer within {options.RequestTimeout.TotalSeconds:0} seconds."));
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Market Predictor {Operation} failed.", operation);
            return (null, new ResearchFailure("unavailable", "Market Predictor could not be reached (connection failed)."));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            logger.LogWarning(exception, "Market Predictor {Operation} response was incompatible.", operation);
            return (null, new ResearchFailure("incompatible", "Market Predictor response did not match the research cohort contract."));
        }
    }

    /// <summary>Explains an HTTP failure in operator terms; no failure is ever treated as an empty success.</summary>
    internal static ResearchFailure DescribeHttpFailure(int statusCode) => statusCode switch
    {
        401 => new("unauthorized", "Market Predictor refused the request (HTTP 401): the bearer token is missing or not accepted. Check MarketPredictor:BearerToken in appsettings.local.json."),
        403 => new("unauthorized", "Market Predictor refused the request (HTTP 403): the bearer token does not carry the predictions.read scope."),
        404 => new("unavailable", "Market Predictor does not serve this research route or cohort (HTTP 404)."),
        409 => new("unavailable", "Market Predictor's latest snapshot failed its SHA-256, pre-entry clock or schema verification (HTTP 409), so it was not used."),
        422 => new("invalid_request", "Market Predictor rejected the request parameters (HTTP 422)."),
        429 => new("unavailable", "Market Predictor is rate limiting requests (HTTP 429). Retry later."),
        503 => new("unavailable", "Market Predictor has no verified snapshot or required input available yet (HTTP 503)."),
        _ => new("unavailable", $"Market Predictor returned HTTP {statusCode}.")
    };

    /// <summary>
    /// Accepts a shortlist only when it is research-only, not actionable, for the requested cohort,
    /// recorded before its intended entry open, bound to a SHA-256 snapshot manifest, and every
    /// candidate is a canonical non-actionable ticker. Tickers are upper-cased.
    /// </summary>
    private CohortShadowShortlist ValidateShortlist(CohortShadowShortlist payload, string cohort, int topK)
    {
        IReadOnlyList<CohortShadowCandidate> candidates = payload.Candidates ?? [];
        string? problem = payload switch
        {
            { ResearchOnly: not true } or { Actionable: not false } =>
                "The shortlist did not declare research_only=true and actionable=false.",
            _ when !String.Equals(payload.Cohort, cohort, StringComparison.Ordinal) =>
                $"The shortlist is for cohort '{payload.Cohort}', not the requested '{cohort}'.",
            { RecordedAtUtc: null } or { IntendedEntryOpenUtc: null } =>
                "The shortlist has no recorded_at_utc or intended_entry_open_utc clock.",
            _ when payload.RecordedAtUtc >= payload.IntendedEntryOpenUtc =>
                "The shortlist was recorded at or after its intended entry open, so it is not a pre-entry snapshot.",
            _ when payload.RecordedAtUtc > timeProvider.GetUtcNow().AddMinutes(1) =>
                "The shortlist's recorded_at_utc is in the future.",
            _ when !IsSha256(payload.SnapshotManifestSha256) =>
                "The shortlist has no SHA-256 snapshot manifest identity.",
            { Candidates: null } => "The shortlist has no ranked_candidates list.",
            _ when candidates.Count > topK => $"The shortlist returned more than the requested {topK} candidates.",
            _ when candidates.Any(candidate => candidate is null || candidate.Actionable is not false) =>
                "A shortlist candidate was missing or did not declare actionable=false, which the research contract requires.",
            _ when candidates.Any(candidate => !IsCohortTicker(candidate.Ticker?.Trim().ToUpperInvariant())) =>
                "A shortlist candidate has a missing or non-canonical ticker.",
            _ => null
        };
        if (problem is not null)
        {
            logger.LogWarning("Market Predictor latest-shadow for {Cohort} was incompatible: {Problem}", cohort, problem);
            return CohortShadowShortlist.Unavailable(cohort, "incompatible", problem);
        }
        return payload with
        {
            Candidates = candidates.Select(candidate => candidate with { Ticker = candidate.Ticker.Trim().ToUpperInvariant() }).ToArray()
        };
    }

    /// <summary>
    /// Returns why a monitor batch breaks the contract, or null. Later batches must come from the
    /// same session and snapshot as the first so a mid-request republication cannot mix answers.
    /// </summary>
    private static string? MonitorContractProblem(CohortMonitorResponseWire payload, string cohort, CohortMonitorResponseWire? first)
    {
        if (payload.ResearchOnly is not true || payload.Actionable is not false)
            return "The monitor answer did not declare research_only=true and actionable=false.";
        if (!String.Equals(payload.Cohort, cohort, StringComparison.Ordinal))
            return $"The monitor answer is for cohort '{payload.Cohort}', not the requested '{cohort}'.";
        if (String.Equals(payload.SourceMode, CohortMonitorResult.LiveSourceMode, StringComparison.Ordinal) &&
            (!IsSha256(payload.SnapshotManifestSha256) || (payload.LiveScoresSha256 is not null && !IsSha256(payload.LiveScoresSha256))))
            return "The live monitor answer has no verified SHA-256 snapshot manifest identity.";
        if (payload.MonitoredPositions is null || payload.MonitoredWatchlist is null)
            return "The monitor answer is missing monitored_positions or monitored_watchlist.";
        if (payload.MonitoredPositions.Concat(payload.MonitoredWatchlist).Any(item => item is null || item.Actionable is not false || String.IsNullOrWhiteSpace(item.Ticker)))
            return "A monitored item was missing its ticker or did not declare actionable=false.";
        if (first is not null && (!String.Equals(first.SessionDate, payload.SessionDate, StringComparison.Ordinal) ||
                                  !String.Equals(first.IntendedEntryDate, payload.IntendedEntryDate, StringComparison.Ordinal) ||
                                  !String.Equals(first.LiveScoresSha256, payload.LiveScoresSha256, StringComparison.OrdinalIgnoreCase) ||
                                  !String.Equals(first.SourceMode, payload.SourceMode, StringComparison.Ordinal) ||
                                  !String.Equals(first.SnapshotManifestSha256, payload.SnapshotManifestSha256, StringComparison.Ordinal)))
            return "Monitor batches came from different sessions or snapshots; the snapshot changed during the request.";
        return null;
    }

    /// <summary>
    /// Returns why the answered tickers do not fit the request, or null. Two answers for one stock could disagree, and an
    /// answer for a stock nobody asked about shows that the answer belongs to another request.
    /// </summary>
    private static string? MonitorTickerProblem(CohortMonitorResponseWire payload, IReadOnlyList<MonitorTicker> batch)
    {
        var held = payload.MonitoredPositions!.Select(item => item.Ticker.Trim().ToUpperInvariant()).ToArray();
        var watched = payload.MonitoredWatchlist!.Select(item => item.Ticker.Trim().ToUpperInvariant()).ToArray();
        if (held.Concat(watched).GroupBy(ticker => ticker).FirstOrDefault(group => group.Count() > 1) is { } twice)
            return $"The monitor answer contains {twice.Key} more than once.";
        var unexpected = held.Except(batch.Where(item => item.Held).Select(item => item.Ticker))
            .Concat(watched.Except(batch.Where(item => !item.Held).Select(item => item.Ticker))).FirstOrDefault();
        return unexpected is null ? null : $"The monitor answer contains {unexpected}, which was not requested in that part.";
    }

    /// <summary>
    /// Joins validated batches in request order. A requested ticker the service did not answer for is
    /// kept as a not_returned item with null guardrails, so a missing answer cannot read as a pass.
    /// </summary>
    private static CohortMonitorResult MergeMonitorBatches(
        string cohort, IReadOnlyList<MonitorTicker> requested, IReadOnlyList<CohortMonitorItem> invalid,
        IReadOnlyList<CohortMonitorResponseWire> batches)
    {
        var answered = new Dictionary<string, CohortMonitorItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in batches.SelectMany(batch => batch.MonitoredPositions!.Concat(batch.MonitoredWatchlist!)))
            answered.Add(item.Ticker.Trim().ToUpperInvariant(), item with { Ticker = item.Ticker.Trim().ToUpperInvariant() });
        var items = requested
            .Select(ticker => answered.GetValueOrDefault(ticker.Ticker) ?? CohortMonitorItem.Missing(
                ticker.Ticker, ticker.Held, "not_returned", "Market Predictor did not return this ticker."))
            .Concat(invalid)
            .ToArray();
        var first = batches[0];
        return new CohortMonitorResult(cohort, "available", null, first.SessionDate, first.IntendedEntryDate, first.SourceMode,
            first.SnapshotManifestSha256, first.LiveScoresSha256, first.MacroRegime, items);
    }

    /// <summary>
    /// Verifies the active 3-cohort research API (<c>GET /v1/research/cohorts</c> and the latest
    /// SHA-256 shadow snapshot) when the retired legacy single-model <c>/v1/health/ready</c> route returns 503.
    /// Fails closed to "attention" if any cohort bundle fails integrity or no verified shadow snapshot exists.
    /// </summary>
    internal async Task<MarketPredictorHealth> GetResearchCohortsHealthAsync(
        int legacyStatusCode,
        string? legacyReason,
        CancellationToken cancellationToken)
    {
        var (catalog, failure) = await SendResearchAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "v1/research/cohorts"),
            PredictorJsonContext.Default.CohortCatalogResponse,
            "cohort-catalog",
            cancellationToken);
        if (failure is { } failed)
        {
            var fallback = legacyReason ?? $"Prediction readiness returned HTTP {legacyStatusCode}.";
            var detail = failed.Reason.Contains("HTTP 404", StringComparison.Ordinal)
                ? fallback
                : $"{fallback} Research cohort check: {failed.Reason}";
            return new MarketPredictorHealth("attention", detail);
        }

        if (!String.Equals(catalog!.Boundary, "research_only", StringComparison.Ordinal) ||
            catalog.Actionable is not false ||
            catalog.Cohorts is null)
        {
            return new MarketPredictorHealth("attention",
                "Market Predictor /v1/research/cohorts did not declare boundary=research_only and actionable=false.");
        }

        foreach (var cohortName in MarketPredictorCohorts.All)
        {
            var state = catalog.Cohorts.FirstOrDefault(c => String.Equals(c.Cohort, cohortName, StringComparison.Ordinal));
            if (state is null || state.ResearchOnly is not true || state.Actionable is not false ||
                state.IntegrityVerified is not true || state.Available is not true ||
                !IsSha256(state.BundleManifestSha256))
            {
                return new MarketPredictorHealth("attention",
                    $"Market Predictor cohort '{cohortName}' is not verified/available: {state?.Reason ?? "missing or unverified bundle manifest"}.");
            }
        }

        var shadowTasks = MarketPredictorCohorts.All
            .ToDictionary(cohort => cohort, cohort => GetLatestShadowAsync(cohort, 1, cancellationToken), StringComparer.Ordinal);
        await Task.WhenAll(shadowTasks.Values);

        foreach (var cohortName in MarketPredictorCohorts.All)
        {
            var cohortShadow = await shadowTasks[cohortName];
            if (!cohortShadow.IsAvailable)
            {
                return new MarketPredictorHealth("attention",
                    $"Three-cohort bundle is verified, but latest shadow snapshot for '{cohortName}' is unavailable: {cohortShadow.AvailabilityReason}");
            }
        }

        var shadow = await shadowTasks[MarketPredictorCohorts.MidcapLiquid];
        var shortSha = shadow.SnapshotManifestSha256 is { Length: >= 12 } sha ? sha[..12] : "n/a";
        return new MarketPredictorHealth("ready",
            $"Verified 3-cohort research service ready (decision {shadow.DecisionDate ?? "n/a"} -> entry {shadow.IntendedEntryDate ?? "n/a"}, snapshot {shortSha}).");
    }

    /// <summary>Canonical US symbol syntax accepted by the research routes: a letter, then up to 14 letters, digits, '.' or '-'.</summary>
    private static bool IsCohortTicker(string? symbol) =>
        symbol is { Length: >= 1 and <= 15 } && Char.IsAsciiLetterUpper(symbol[0]) &&
        symbol.All(character => Char.IsAsciiLetterUpper(character) || Char.IsAsciiDigit(character) || character is '.' or '-');

    /// <summary>True for a 64-character hexadecimal SHA-256 digest.</summary>
    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
