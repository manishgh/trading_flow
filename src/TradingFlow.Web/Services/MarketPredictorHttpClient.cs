using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace TradingFlow.Web.Services;

/// <param name="BearerToken">
/// Optional token for the service's Bearer authentication (scope predictions.read), bound from
/// MarketPredictor:BearerToken in local configuration. It is never logged or printed.
/// </param>
public sealed record MarketPredictorOptions(
    Uri? BaseUri,
    TimeSpan RequestTimeout,
    TimeSpan MaximumEvidenceAge,
    string? BearerToken = null)
{
    public bool IsConfigured => BaseUri is not null;

    /// <summary>True when a non-blank bearer token is configured.</summary>
    public bool HasBearerToken => !String.IsNullOrWhiteSpace(BearerToken);

    /// <summary>
    /// Replaces the record's generated member printing so ToString (and any log that formats the
    /// options) shows whether a token is set but never its value.
    /// </summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("BaseUri = ").Append(BaseUri)
            .Append(", RequestTimeout = ").Append(RequestTimeout)
            .Append(", MaximumEvidenceAge = ").Append(MaximumEvidenceAge)
            .Append(", BearerToken = ").Append(HasBearerToken ? "(set)" : "(not set)");
        return true;
    }
}

/// <summary>
/// Reads prediction evidence from Market Predictor. The adapter never converts
/// model output into a trade signal and never participates in order submission.
/// The research-cohort reads live in MarketPredictorHttpClient.Cohorts.cs.
/// </summary>
public sealed partial class MarketPredictorHttpClient
{
    /// <summary>
    /// The service caps a request at 100 symbols (PredictionRequest.tickers).
    /// Batching to that cap keeps a full universe to as few round trips as the
    /// contract allows; exceeding it is a 422, not a truncation.
    /// </summary>
    public const string HttpClientName = "MarketPredictor";
    internal const int MaximumTickersPerRequest = 100;
    internal const string SupportedContract = "market_predictor.prediction.v1";

    private readonly HttpClient? pinnedClient;
    private readonly Func<HttpClient>? clientFactory;
    private readonly MarketPredictorOptions options;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<MarketPredictorHttpClient> logger;

    /// <summary>
    /// Creates an adapter bound to a caller-supplied <see cref="HttpClient"/> (used by unit tests),
    /// attaching the configured Bearer authorization header once when absent.
    /// </summary>
    public MarketPredictorHttpClient(
        HttpClient httpClient,
        MarketPredictorOptions options,
        TimeProvider timeProvider,
        ILogger<MarketPredictorHttpClient> logger)
    {
        this.pinnedClient = ConfigureClient(httpClient, options);
        this.options = options;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    /// <summary>
    /// Creates a singleton-safe adapter that obtains short-lived <see cref="HttpClient"/> wrappers from
    /// <see cref="IHttpClientFactory"/> per request so pooled handlers rotate cleanly without socket exhaustion.
    /// </summary>
    public MarketPredictorHttpClient(
        Func<HttpClient> createHttpClient,
        MarketPredictorOptions options,
        TimeProvider timeProvider,
        ILogger<MarketPredictorHttpClient> logger)
    {
        this.clientFactory = createHttpClient ?? throw new ArgumentNullException(nameof(createHttpClient));
        this.options = options;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    /// <summary>Whether a Market Predictor endpoint is configured; callers use it to skip optional evidence.</summary>
    public bool IsConfigured => options.IsConfigured;

    /// <summary>Rents an <see cref="HttpClient"/> for one request, disposing only factory-created wrappers.</summary>
    internal ClientLease RentClient() => clientFactory is not null
        ? new ClientLease(ConfigureClient(clientFactory(), options), ShouldDispose: true)
        : new ClientLease(pinnedClient!, ShouldDispose: false);

    /// <summary>Applies base address, infinite client timeout (per-call CTS enforces timeout) and Bearer header.</summary>
    private static HttpClient ConfigureClient(HttpClient client, MarketPredictorOptions options)
    {
        if (options.BaseUri is not null && client.BaseAddress is null)
        {
            client.BaseAddress = options.BaseUri;
        }
        if (options.HasBearerToken && client.DefaultRequestHeaders.Authorization is null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.BearerToken!.Trim());
        }
        return client;
    }

    /// <summary>Holds a rented <see cref="HttpClient"/> and disposes it only when created per request by the factory.</summary>
    internal readonly record struct ClientLease(HttpClient Client, bool ShouldDispose) : IDisposable
    {
        public void Dispose()
        {
            if (ShouldDispose) Client.Dispose();
        }
    }

    public async Task<MarketPredictorResult> GetAsync(
        string ticker,
        string horizon,
        CancellationToken cancellationToken)
    {
        var normalizedTicker = NormalizeTicker(ticker);
        const string normalizedMode = "swing";
        var normalizedHorizon = String.IsNullOrWhiteSpace(horizon) ? "auto" : horizon.Trim().ToLowerInvariant();
        if (!options.IsConfigured)
        {
            return MarketPredictorResult.Unavailable(
                normalizedTicker,
                normalizedMode,
                normalizedHorizon,
                "not_configured",
                "Market Predictor endpoint is not configured.");
        }

        var requestTime = timeProvider.GetUtcNow();
        var request = new PredictorRequest([normalizedTicker], normalizedMode, normalizedHorizon, requestTime);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.RequestTimeout);
            using var lease = RentClient();
            using var response = await lease.Client.PostAsJsonAsync(
                $"v1/predictions/{normalizedMode}",
                request,
                PredictorJsonContext.Default.PredictorRequest,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Market Predictor request for {Ticker} returned HTTP {StatusCode}.",
                    normalizedTicker,
                    (int)response.StatusCode);
                return MarketPredictorResult.Unavailable(
                    normalizedTicker,
                    normalizedMode,
                    normalizedHorizon,
                    "unavailable",
                    $"Market Predictor returned HTTP {(int)response.StatusCode}.");
            }

            var payload = await response.Content.ReadFromJsonAsync(
                PredictorJsonContext.Default.PredictorResponse,
                timeout.Token);
            return Validate(payload, normalizedTicker, normalizedMode, normalizedHorizon, requestTime);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Market Predictor request for {Ticker} timed out.", normalizedTicker);
            return MarketPredictorResult.Unavailable(
                normalizedTicker,
                normalizedMode,
                normalizedHorizon,
                "unavailable",
                "Market Predictor request timed out.");
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Market Predictor request for {Ticker} failed.", normalizedTicker);
            return MarketPredictorResult.Unavailable(
                normalizedTicker,
                normalizedMode,
                normalizedHorizon,
                "unavailable",
                "Market Predictor is unavailable.");
        }
        catch (System.Text.Json.JsonException exception)
        {
            logger.LogWarning(exception, "Market Predictor response for {Ticker} was incompatible.", normalizedTicker);
            return MarketPredictorResult.Unavailable(
                normalizedTicker,
                normalizedMode,
                normalizedHorizon,
                "incompatible",
                "Market Predictor response did not match the supported contract.");
        }
    }

    /// <summary>
    /// Scores a whole candidate universe in as few calls as the service allows.
    ///
    /// The desk ranks a universe, not a symbol, so asking per ticker would turn
    /// one screen load into N round trips against a service that already accepts
    /// a batch. Every ticker in <paramref name="tickers"/> comes back in the
    /// result: one that the service did not answer for is present as an
    /// unavailable result rather than absent, so a caller cannot mistake a
    /// missing answer for a negative one.
    /// </summary>
    /// <param name="tickers">Candidate symbols. Order is not significant.</param>
    /// <param name="horizon">Requested horizon, or auto.</param>
    public async Task<IReadOnlyDictionary<string, MarketPredictorResult>> GetBatchAsync(
        IReadOnlyCollection<string> tickers,
        string horizon,
        CancellationToken cancellationToken)
    {
        const string normalizedMode = "swing";
        var normalizedHorizon = String.IsNullOrWhiteSpace(horizon) ? "auto" : horizon.Trim().ToLowerInvariant();
        var results = new Dictionary<string, MarketPredictorResult>(StringComparer.OrdinalIgnoreCase);

        // A symbol the adapter cannot even normalise never reaches the service.
        // It is recorded as invalid here so the caller still sees a row for it.
        var normalized = new List<string>(tickers.Count);
        foreach (var ticker in tickers)
        {
            string candidate;
            try
            {
                candidate = NormalizeTicker(ticker);
            }
            catch (ArgumentException)
            {
                var raw = (ticker ?? String.Empty).Trim().ToUpperInvariant();
                results[raw] = MarketPredictorResult.Unavailable(
                    raw, normalizedMode, normalizedHorizon, "invalid", "Ticker is not a canonical US symbol.");
                continue;
            }

            if (!results.ContainsKey(candidate) && !normalized.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                normalized.Add(candidate);
            }
        }

        if (normalized.Count == 0)
        {
            return results;
        }

        if (!options.IsConfigured)
        {
            foreach (var ticker in normalized)
            {
                results[ticker] = MarketPredictorResult.Unavailable(
                    ticker, normalizedMode, normalizedHorizon, "not_configured",
                    "Market Predictor endpoint is not configured.");
            }
            return results;
        }

        foreach (var batch in normalized.Chunk(MaximumTickersPerRequest))
        {
            var requestTime = timeProvider.GetUtcNow();
            PredictorResponse? response;
            try
            {
                response = await PostBatchAsync(batch, normalizedMode, normalizedHorizon, requestTime, cancellationToken);
            }
            catch (JsonException exception)
            {
                logger.LogWarning(exception, "Market Predictor batch of {Count} symbols was incompatible.", batch.Length);
                foreach (var ticker in batch)
                {
                    results[ticker] = MarketPredictorResult.Unavailable(
                        ticker, normalizedMode, normalizedHorizon, "incompatible",
                        "Market Predictor response did not match the supported contract.");
                }
                continue;
            }
            foreach (var ticker in batch)
            {
                results[ticker] = response is null
                    ? MarketPredictorResult.Unavailable(
                        ticker, normalizedMode, normalizedHorizon, "unavailable", "Market Predictor is unavailable.")
                    : Validate(response, ticker, normalizedMode, normalizedHorizon, requestTime);
            }
        }

        return results;
    }

    /// <summary>
    /// Sends one batch and returns the payload, or null when the call could not
    /// be completed. Malformed JSON is classified by the caller; transport failures degrade
    /// that batch to unavailable evidence, not fail the whole screen.
    /// </summary>
    private async Task<PredictorResponse?> PostBatchAsync(
        IReadOnlyList<string> tickers,
        string mode,
        string horizon,
        DateTimeOffset requestTime,
        CancellationToken cancellationToken)
    {
        var request = new PredictorRequest(tickers, mode, horizon, requestTime);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.RequestTimeout);
            using var lease = RentClient();
            using var response = await lease.Client.PostAsJsonAsync(
                $"v1/predictions/{mode}",
                request,
                PredictorJsonContext.Default.PredictorRequest,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Market Predictor batch of {Count} symbols returned HTTP {StatusCode}.",
                    tickers.Count,
                    (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync(
                PredictorJsonContext.Default.PredictorResponse,
                timeout.Token) ?? throw new JsonException("Prediction response is null.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Market Predictor batch of {Count} symbols timed out.", tickers.Count);
            return null;
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Market Predictor batch of {Count} symbols failed.", tickers.Count);
            return null;
        }
    }

    /// <summary>
    /// Checks Market Predictor service readiness. Probes <c>/v1/health/ready</c> first; when the legacy
    /// single-model route reports not ready (HTTP 503 after Wave 4B retirement), verifies the active
    /// 3-cohort research catalog (<c>/v1/research/cohorts</c>) and latest SHA-256 shadow snapshot fail-closed.
    /// </summary>
    public async Task<MarketPredictorHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        if (!options.IsConfigured)
        {
            return new MarketPredictorHealth("not configured", "Market Predictor endpoint is not configured.");
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.RequestTimeout);
            int legacyStatusCode;
            string? legacyReason;
            using (var lease = RentClient())
            using (var response = await lease.Client.GetAsync("v1/health/ready", timeout.Token))
            {
                PredictorHealthResponse? payload = null;
                try
                {
                    payload = await response.Content.ReadFromJsonAsync(
                        PredictorJsonContext.Default.PredictorHealthResponse,
                        timeout.Token);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    // Plain-text or HTML 502/503 responses must still fall through to the 3-cohort research check.
                }
                var status = payload?.Status?.Trim().ToLowerInvariant();
                if (response.IsSuccessStatusCode && status == "ready")
                {
                    return new MarketPredictorHealth("ready", payload?.Reason ?? "Prediction service reports ready.");
                }
                legacyStatusCode = (int)response.StatusCode;
                legacyReason = payload?.Reason;
            }

            return await GetResearchCohortsHealthAsync(legacyStatusCode, legacyReason, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new MarketPredictorHealth("attention", "Prediction readiness check timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            logger.LogWarning(exception, "Market Predictor readiness check failed.");
            return new MarketPredictorHealth("attention", "Prediction readiness is unavailable.");
        }
    }

    private MarketPredictorResult Validate(
        PredictorResponse? response,
        string ticker,
        string mode,
        string horizon,
        DateTimeOffset requestTime)
    {
        if (response is null || response.GeneratedAtUtc == default || String.IsNullOrWhiteSpace(response.RequestId) ||
            String.IsNullOrWhiteSpace(response.Mode) ||
            response.Predictions is null || response.Errors is null || response.Models is null || response.ResolvedHorizons is null)
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "incompatible", "Prediction evidence is incomplete.");
        }
        if (!String.Equals(response.Contract, SupportedContract, StringComparison.Ordinal))
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "incompatible", "Unsupported prediction contract.");
        }
        if (!response.Mode.Equals(mode, StringComparison.OrdinalIgnoreCase))
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "incompatible", "Prediction mode does not match the request.");
        }
        if (response.GeneratedAtUtc > requestTime.AddMinutes(1))
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "invalid", "Prediction timestamp is in the future.");
        }
        if (requestTime - response.GeneratedAtUtc > options.MaximumEvidenceAge)
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "stale", "Prediction evidence is stale.");
        }

        var prediction = response.Predictions.SingleOrDefault(item =>
            String.Equals(item.Ticker, ticker, StringComparison.OrdinalIgnoreCase));
        if (prediction is null)
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "invalid", "No prediction was returned for the selected symbol.");
        }
        if (prediction.Swing is null)
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "invalid", "Swing prediction evidence is missing.");
        }
        if (prediction.Errors is null ||
            prediction.Swing.Readiness is null ||
            prediction.Swing.Catalyst is null ||
            prediction.Swing.GlobalContext is null)
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "incompatible", "Prediction evidence is incomplete.");
        }

        if (!response.ResolvedHorizons.TryGetValue("swing", out var resolvedHorizon) ||
            !String.Equals(resolvedHorizon, "10b", StringComparison.Ordinal) ||
            !response.Models.TryGetValue("swing", out var model) || model is null)
        {
            return MarketPredictorResult.Unavailable(ticker, mode, horizon, "incompatible", "Ten-session swing model evidence is required.");
        }
        return new MarketPredictorResult(
            response.Contract!,
            ticker,
            mode,
            horizon,
            resolvedHorizon,
            response.RequestId,
            response.SnapshotId,
            response.GeneratedAtUtc,
            prediction.FinalSignal,
            prediction.ReadinessStatus,
            prediction.Errors.Concat(response.Errors).ToArray(),
            model,
            prediction.Swing,
            "available",
            null);
    }

    private static string NormalizeTicker(string ticker)
    {
        var normalized = (ticker ?? String.Empty).Trim().ToUpperInvariant();
        if (normalized.Length is < 1 or > 16 || normalized.Any(character => !Char.IsLetterOrDigit(character) && character is not '.' and not '-'))
        {
            throw new ArgumentException("Ticker is invalid.", nameof(ticker));
        }
        return normalized;
    }
}
