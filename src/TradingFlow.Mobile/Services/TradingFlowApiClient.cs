using TradingFlow.Contracts.V1;
using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;

namespace TradingFlow.Mobile.Services;

public sealed class TradingFlowApiClient
{
#if DEBUG
    private const bool AllowDevelopmentLoopback = true;
#else
    private const bool AllowDevelopmentLoopback = false;
#endif

    private static readonly JsonSerializerOptions StreamJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly CookieContainer cookies = new();
    private long sessionVersion;
    private PaperUniverseReceipt? approvedPaperUniverse;
    private readonly SemaphoreSlim authenticationGate = new(1, 1);
    private bool changingAuthentication;
    public long SessionVersion => Interlocked.Read(ref sessionVersion);
    public string? CurrentUserName { get; private set; }
    // Clears paper review ownership when changing accounts or backends.
    private void AdvanceSession(string? userName = null) {
        Interlocked.Increment(ref sessionVersion);CurrentUserName=userName;
        Volatile.Write(ref approvedPaperUniverse, null);
        httpClient.CancelPendingRequests();streamClient.CancelPendingRequests();SessionChanged?.Invoke(this,EventArgs.Empty);
    }
    private readonly HttpClient httpClient;
    // Server-sent-event streams are long-lived, so they need an unbounded timeout and
    // rely on the caller's CancellationToken to stop instead of the request timeout.
    private readonly HttpClient streamClient;

    public TradingFlow.Contracts.Transport.TradingWorkflowClient Workflow => new(httpClient, () => BaseUrl);

    public TradingFlowApiClient()
    {
        httpClient = CreateHttpClient(TimeSpan.FromSeconds(45), cookies);
        streamClient = CreateHttpClient(Timeout.InfiniteTimeSpan, cookies);
    }

    /// <summary>Checks every request origin and disables redirects before transport can send cookies or credentials.</summary>
    private static HttpClient CreateHttpClient(TimeSpan timeout, CookieContainer cookies)
    {
        var transport = new TradingFlow.Contracts.Transport.BackendOriginHandler(new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false
        }, AllowDevelopmentLoopback);
        var client = new HttpClient(new TradingFlow.Contracts.Transport.ApiAntiforgeryHandler(transport))
        {
            Timeout = timeout
        };

        // Free ngrok tunnels may return a browser warning page unless API clients send this header.
        client.DefaultRequestHeaders.TryAddWithoutValidation("ngrok-skip-browser-warning", "true");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TradingFlow.Mobile/1.0");
        return client;
    }

    /// <summary>Requires an approved origin before changing the session or posting the operator's credentials.</summary>
    public async Task<MobileAuthenticationState?> LoginAsync(
        string userName,
        string password,
        bool rememberMe,
        CancellationToken cancellationToken = default)
    {
        TradingFlow.Contracts.Transport.BackendOrigin.Normalize(BaseUrl, AllowDevelopmentLoopback);
        await authenticationGate.WaitAsync(cancellationToken);
        changingAuthentication = true;
        AdvanceSession();
        var generation = SessionVersion;
        MobileAuthenticationState? state = null;
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                $"{BaseUrl}/api/auth/login", new { userName, password, rememberMe }, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            state = await httpClient.GetFromJsonAsync<MobileAuthenticationState>($"{BaseUrl}/api/auth/me", cancellationToken);
            if (generation != SessionVersion) throw new OperationCanceledException("Session changed during sign-in.");
            return state;
        }
        finally
        {
            changingAuthentication = false;
            if (generation == SessionVersion) AdvanceSession(state?.UserName);
            authenticationGate.Release();
        }
    }

    public async Task<MobileAuthenticationState?> GetAuthenticationStateAsync(CancellationToken cancellationToken = default)
    {
        if (changingAuthentication) return null;
        var generation = SessionVersion;
        using var response = await httpClient.GetAsync($"{BaseUrl}/api/auth/me", cancellationToken);
        if (generation != SessionVersion) throw new OperationCanceledException("Session changed during authentication read.");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (CurrentUserName is not null) AdvanceSession();
            return null;
        }
        await EnsureSuccessAsync(response, cancellationToken);
        var state = await response.Content.ReadFromJsonAsync<MobileAuthenticationState>(cancellationToken);
        if (generation != SessionVersion) throw new OperationCanceledException("Session changed during authentication read.");
        CurrentUserName = state?.UserName;
        return state;
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        await authenticationGate.WaitAsync(cancellationToken);
        changingAuthentication = true;
        AdvanceSession();
        var generation = SessionVersion;
        try
        {
            using var response = await httpClient.PostAsync($"{BaseUrl}/api/auth/logout", null, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
        }
        finally
        {
            changingAuthentication = false;
            if (generation == SessionVersion) AdvanceSession();
            authenticationGate.Release();
        }
    }

    public event EventHandler? SessionChanged;

    /// <summary>Retains the saved origin across upgrades; new values must pass the shared transport policy.</summary>
    public string BaseUrl
    {
        get => Preferences.Get("TradingFlowBackendUrl", String.Empty).TrimEnd('/');
        set
        {
            var origin = TradingFlow.Contracts.Transport.BackendOrigin.Normalize(value, AllowDevelopmentLoopback);
            httpClient.CancelPendingRequests(); streamClient.CancelPendingRequests();
            Preferences.Set("TradingFlowBackendUrl", origin);
            AdvanceSession();
        }
    }

    public Task<MobileCatalogResponse?> GetCatalogAsync(CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<MobileCatalogResponse>($"{BaseUrl}/api/v1/catalog", cancellationToken);
    }

    public async Task<IReadOnlyList<BacktestJobSnapshot>?> GetPaperJobsAsync(CancellationToken cancellationToken = default) =>
        (await Workflow.JobsAsync("paper", cancellationToken)).Select(ToJobCard).ToArray();

    /// <summary>Keeps each job associated with its cohort, exact strategy, candles and frozen decision-context evidence.</summary>
    private static BacktestJobSnapshot ToJobCard(RunJobResponse job) => new(
        job.JobId, job.RunName, String.Empty, job.Status, job.CreatedAtUtc, job.StartedAtUtc, job.FinishedAtUtc,
        job.Failure?.Message, job.CurrentStage, job.CompletedWorkItemCount, job.TotalWorkItemCount,
        [job.Provenance is null ? "Historical job: universe provenance unavailable." : "Universe " + job.Provenance.UniverseSnapshotId], null)
        { Cohort = job.Cohort, PreparedMarketData = job.PreparedMarketData, EvidenceSummary = job.EvidenceSummary };
    public Task<IReadOnlyList<MobileAutomationSessionSnapshot>?> GetAutomationSessionsAsync(CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<MobileAutomationSessionSnapshot>>($"{BaseUrl}/api/v1/automation/sessions", cancellationToken);
    }

    public Task<MobileAutomationSessionSnapshot?> GetAutomationSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<MobileAutomationSessionSnapshot>($"{BaseUrl}/api/v1/automation/sessions/{sessionId}", cancellationToken);
    }

    public Task<BacktestJobSnapshot?> GetPaperJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        GetJobDetailAsync(jobId, cancellationToken);

    /// <summary>Consumes shared monthly records, and committed candles without reconstructing strategy rules.</summary>
    private async Task<BacktestJobSnapshot?> GetJobDetailAsync(Guid id, CancellationToken token)
    {
        var detail = await Workflow.DetailsAsync(id, token);
        var card = ToJobCard(detail.Job);
        return card with {
            Events = detail.Events,
            Summary = detail.Result is { } result
                ? $"Accepted candidates {result.AcceptedTradeCount?.ToString() ?? "unknown"}/{result.CandidateTradeCount?.ToString() ?? "unknown"}. Results are shown by strategy, group and month."
                : null,
            MonthlyResults = detail.MonthlyResults ?? [],
            MonthlyUnavailableReason = detail.MonthlyUnavailableReason,
            PortfolioState = detail.PortfolioState,
            HistoryEligibility = detail.HistoryEligibility ?? [],
            PreparedMarketData = detail.PreparedMarketData ?? detail.Job.PreparedMarketData,
            EvidenceSummary = detail.EvidenceSummary ?? detail.Job.EvidenceSummary,
            StrategyGroups = detail.Strategies.Select(item => new BacktestStrategyRunGroup(item.StrategyName, item.Status,
                item.CompletedTickerCount, item.TotalTickerCount, item.CurrentTicker, item.RecentEvents)).ToArray()
        };
    }
    private sealed record PaperUniverseReceipt(long SessionVersion, Guid SnapshotId);

    /// <summary>Keeps the accepted review available to strategy notifications on the same connection.</summary>
    public async Task<BacktestJobSnapshot?> StartPaperRunAsync(StartPaperRunRequest request, CancellationToken cancellationToken = default)
    {
        var owner = SessionVersion;
        var job = await Workflow.StartAsync(request, cancellationToken);
        if (job.Provenance?.PaperMembership?.StrategyScreen is not null && owner == SessionVersion)
            Volatile.Write(ref approvedPaperUniverse, new(owner, request.UniverseSnapshotId));
        return ToJobCard(job);
    }

    public async Task CancelPaperJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        await Workflow.CancelAsync(jobId, cancellationToken);
    public async Task CancelBrokerOrdersAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync($"{BaseUrl}/api/v1/paper/jobs/{jobId}/cancel-broker-orders", null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Forwards the accepted review ID. The server independently checks its strategy, membership and session.</summary>
    public async Task<MobileAutomationSessionSnapshot?> StartAutomationEntryAsync(MobileAutomationStartRequest request, CancellationToken cancellationToken = default)
    {
        var review = Volatile.Read(ref approvedPaperUniverse);
        if (request.EntryMode != "operator_direct" && request.ReviewedUniverseSnapshotId is null && review?.SessionVersion == SessionVersion)
            request = request with { ReviewedUniverseSnapshotId = review.SnapshotId };
        using var response = await httpClient.PostAsJsonAsync($"{BaseUrl}/api/v1/automation/entry", request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<MobileAutomationSessionSnapshot>(cancellationToken);
    }

    public async Task CancelAutomationSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync($"{BaseUrl}/api/v1/automation/sessions/{sessionId}/cancel", null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<IReadOnlyList<BacktestJobSnapshot>?> GetBacktestJobsAsync(CancellationToken cancellationToken = default) =>
        (await Workflow.JobsAsync("backtest", cancellationToken)).Select(ToJobCard).ToArray();

    public async Task<BacktestJobSnapshot?> StartBacktestRunAsync(StartBacktestRequest request, CancellationToken cancellationToken = default) =>
        ToJobCard(await Workflow.StartAsync(request, cancellationToken));

    public Task<BacktestJobSnapshot?> GetBacktestJobAsync(Guid id, CancellationToken token = default) => GetJobDetailAsync(id, token);

    public async Task CancelBacktestJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        await Workflow.CancelAsync(jobId, cancellationToken);
    public Task<IReadOnlyList<MobileNotificationItem>?> GetNotificationsAsync(CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<MobileNotificationItem>>($"{BaseUrl}/api/v1/notifications", cancellationToken);
    }

    public Task<MobileNewsFeedResponse?> GetNewsFeedAsync(
        string configPath,
        IReadOnlyList<string> tickers,
        int hours = 24,
        CancellationToken cancellationToken = default)
    {
        var tickerCsv = Uri.EscapeDataString(String.Join(",", tickers));
        var path = Uri.EscapeDataString(configPath);
        return httpClient.GetFromJsonAsync<MobileNewsFeedResponse>(
            $"{BaseUrl}/api/v1/news/latest?configPath={path}&tickers={tickerCsv}&hours={hours}",
            cancellationToken);
    }

    public Task<MobileNewsFeedResponse?> GetRollingNewsFeedAsync(
        string? ticker = null,
        int hours = 4,
        CancellationToken cancellationToken = default)
    {
        var query = $"hours={hours}";
        if (!String.IsNullOrWhiteSpace(ticker))
        {
            query += $"&ticker={Uri.EscapeDataString(ticker.Trim().ToUpperInvariant())}";
        }

        return httpClient.GetFromJsonAsync<MobileNewsFeedResponse>(
            $"{BaseUrl}/api/v1/news/feed?{query}",
            cancellationToken);
    }

    public async Task RefreshRollingNewsFeedAsync(CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync($"{BaseUrl}/api/v1/news/refresh", null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Reads verified archived assessments without starting provider collection, inference or a portfolio.</summary>
    public Task<CompanyNewsAssessmentPreview?> GetCompanyNewsAssessmentSamplesAsync(CancellationToken token = default) =>
        httpClient.GetFromJsonAsync<CompanyNewsAssessmentPreview>($"{BaseUrl}/api/v1/news/company-assessments", token);

    public Task<MobileNewsFeedResponse?> GetFilteredNewsAsync(IReadOnlyDictionary<string, string> filters, CancellationToken token = default) =>
        httpClient.GetFromJsonAsync<MobileNewsFeedResponse>($"{BaseUrl}/api/v1/news/feed?{MarketQuery(filters)}", token);

    public Task<MobileEarningsCalendarResponse?> GetFilteredEarningsAsync(IReadOnlyDictionary<string, string> filters,
        DateOnly? from = null, DateOnly? to = null, CancellationToken token = default)
    {
        var query = filters.ToDictionary(x => x.Key, x => x.Value);
        var route = "today-next-business-day";
        if (from.HasValue || to.HasValue) {
            if (!from.HasValue || !to.HasValue || to < from || to.Value.DayNumber - from.Value.DayNumber > 34)
                throw new InvalidOperationException("Choose ordered calendar dates covering at most 35 days.");
            route = "calendar";
            query["from"] = from.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            query["to"] = to.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }
        return httpClient.GetFromJsonAsync<MobileEarningsCalendarResponse>($"{BaseUrl}/api/v1/earnings/{route}?{MarketQuery(query)}", token);
    }

    private static string MarketQuery(IReadOnlyDictionary<string, string> filters) => String.Join("&",
        filters.Where(x => !String.IsNullOrWhiteSpace(x.Value)).Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));

    public Task<MobileEarningsCalendarResponse?> GetTodayAndNextBusinessDayEarningsAsync(
        string session = "all",
        string marketCap = "all",
        CancellationToken cancellationToken = default) =>
        httpClient.GetFromJsonAsync<MobileEarningsCalendarResponse>(
            $"{BaseUrl}/api/v1/earnings/today-next-business-day?session={Uri.EscapeDataString(session)}&marketCap={Uri.EscapeDataString(marketCap)}",
            cancellationToken);

    public async Task RefreshEarningsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync(
            $"{BaseUrl}/api/v1/earnings/refresh",
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<IReadOnlyList<MobileWishlistResponse>?> GetWishlistsAsync(CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<MobileWishlistResponse>>($"{BaseUrl}/api/v1/wishlists", cancellationToken);
    }

    public async Task<MobileWishlistResponse?> SaveWishlistAsync(MobileWishlistSaveRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync($"{BaseUrl}/api/v1/wishlists", request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<MobileWishlistResponse>(cancellationToken);
    }

    public async Task<MobileWishlistItemResponse?> AddWishlistTickerAsync(Guid wishlistId, MobileWishlistItemRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync($"{BaseUrl}/api/v1/wishlists/{wishlistId}/items", request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<MobileWishlistItemResponse>(cancellationToken);
    }

    public async Task DeleteWishlistTickerAsync(Guid wishlistId, string ticker, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.DeleteAsync($"{BaseUrl}/api/v1/wishlists/{wishlistId}/items/{Uri.EscapeDataString(ticker)}", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<IReadOnlyList<MobileWishlistSignalResponse>?> GetWishlistSignalsAsync(Guid? wishlistId = null, int hours = 48, CancellationToken cancellationToken = default)
    {
        var query = $"hours={hours}";
        if (wishlistId is not null)
        {
            query += $"&wishlistId={wishlistId.Value}";
        }

        return httpClient.GetFromJsonAsync<IReadOnlyList<MobileWishlistSignalResponse>>(
            $"{BaseUrl}/api/v1/wishlists/signals?{query}",
            cancellationToken);
    }

    public Task<MobileWishlistDeskResponse?> GetWishlistDeskAsync(
        Guid wishlistId,
        int signalMinutes = 20,
        int newsHours = 4,
        CancellationToken cancellationToken = default)
    {
        var query = $"signalMinutes={signalMinutes}&newsHours={newsHours}";
        return httpClient.GetFromJsonAsync<MobileWishlistDeskResponse>(
            $"{BaseUrl}/api/v1/wishlists/{wishlistId}/desk?{query}",
            cancellationToken);
    }

    public Task<MobileSymbolIntelligenceResponse?> GetSymbolIntelligenceAsync(
        Guid wishlistId,
        string ticker,
        CancellationToken cancellationToken = default)
    {
        var symbol = Uri.EscapeDataString(ticker.Trim().ToUpperInvariant());
        return httpClient.GetFromJsonAsync<MobileSymbolIntelligenceResponse>(
            wishlistId == Guid.Empty ? $"{BaseUrl}/api/v1/symbols/{symbol}/intelligence" : $"{BaseUrl}/api/v1/wishlists/{wishlistId}/symbols/{symbol}/intelligence",
            cancellationToken);
    }

    public Task<TradingFlow.Contracts.V1.OrderEntryContextResponse?> GetOrderContextAsync(CancellationToken token = default) =>
        httpClient.GetFromJsonAsync<TradingFlow.Contracts.V1.OrderEntryContextResponse>($"{BaseUrl}/api/v1/orders/context", token);

    public async Task AcknowledgeWishlistSignalAsync(Guid signalId, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync($"{BaseUrl}/api/v1/wishlists/signals/{signalId}/ack", null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<IReadOnlyList<MobilePaperPositionResponse>?> GetPaperPositionsAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<MobilePaperPositionResponse>>(
            $"{BaseUrl}/api/v1/paper/jobs/{jobId}/positions",
            cancellationToken);
    }

    /// <summary>Reads actual account holdings and full-account totals, including holdings without active local jobs.</summary>
    public Task<AccountPositionsResponse?> GetRunningTradesAsync(string source = "all", CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<AccountPositionsResponse>(
            $"{BaseUrl}/api/v1/running-trades?source={Uri.EscapeDataString(source)}",
            cancellationToken);
    }

    public Task<IReadOnlyList<MobileOrderActivityResponse>?> GetOrderActivityAsync(
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<MobileOrderActivityResponse>>(
            $"{BaseUrl}/api/v1/orders?limit={Math.Clamp(limit, 1, 500)}",
            cancellationToken);
    }

    public async Task ClosePaperPositionAsync(Guid jobId, string ticker, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync(
            $"{BaseUrl}/api/v1/paper/jobs/{jobId}/positions/{Uri.EscapeDataString(ticker)}/close",
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task CloseAutomationPositionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync(
            $"{BaseUrl}/api/v1/automation/sessions/{sessionId}/close",
            null,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    // Subscribes to the wishlist live-quote SSE stream. onQuotes is invoked once per stream
    // tick with the latest bid/ask/mid for every active ticker in the wishlist. The task runs
    // until cancellationToken is cancelled or the stream faults (the caller handles reconnect).
    public Task StreamWishlistQuotesAsync(
        Guid wishlistId,
        Func<IReadOnlyList<WishlistQuoteUpdate>, Task> onQuotes,
        CancellationToken cancellationToken)
    {
        return StreamServerSentEventsAsync(
            $"{BaseUrl}/api/v1/wishlists/{wishlistId}/quotes/stream",
            async (eventName, data) =>
            {
                if (!eventName.Equals("quotes", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var updates = JsonSerializer.Deserialize<IReadOnlyList<WishlistQuoteUpdate>>(data, StreamJsonOptions);
                if (updates is { Count: > 0 })
                {
                    await onQuotes(updates);
                }
            },
            cancellationToken);
    }

    // Subscribes to the wishlist activity SSE stream (last-20-minute signals + rolling-4h news
    // already scoped to the wishlist's tickers).
    public Task StreamWishlistActivityAsync(
        Guid wishlistId,
        Func<WishlistActivityUpdate, Task> onActivity,
        CancellationToken cancellationToken)
    {
        return StreamServerSentEventsAsync(
            $"{BaseUrl}/api/v1/wishlists/{wishlistId}/activity/stream",
            async (eventName, data) =>
            {
                if (!eventName.Equals("activity", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var update = JsonSerializer.Deserialize<WishlistActivityUpdate>(data, StreamJsonOptions);
                if (update is not null)
                {
                    await onActivity(update);
                }
            },
            cancellationToken);
    }

    private async Task StreamServerSentEventsAsync(
        string url,
        Func<string, string, Task> onEvent,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

        using var response = await streamClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        var eventName = "message";
        var dataBuilder = new StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break; // Stream closed by the server.
            }

            if (line.Length == 0)
            {
                // Blank line terminates an event: dispatch what we have buffered.
                if (dataBuilder.Length > 0)
                {
                    await onEvent(eventName, dataBuilder.ToString());
                }

                eventName = "message";
                dataBuilder.Clear();
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataBuilder.Length > 0)
                {
                    dataBuilder.Append('\n');
                }

                dataBuilder.Append(line["data:".Length..].TrimStart());
            }
            // Other SSE fields (id:, retry:) and comment lines (starting with ':') are ignored.
        }
    }

    public Task<IReadOnlyList<WarmupTickerIntent>?> GetWarmupWatchlistAsync(CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<WarmupTickerIntent>>($"{BaseUrl}/api/v1/warmup/watchlist", cancellationToken);
    }

    public Task<IReadOnlyList<WarmupRunRecord>?> GetWarmupRunsAsync(CancellationToken cancellationToken = default)
    {
        return httpClient.GetFromJsonAsync<IReadOnlyList<WarmupRunRecord>>($"{BaseUrl}/api/v1/warmup/runs", cancellationToken);
    }

    public async Task<WarmupAccepted?> AddWarmupWatchlistAsync(WarmupWatchRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync($"{BaseUrl}/api/v1/warmup/watchlist", request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<WarmupAccepted>(cancellationToken);
    }

    public async Task<WarmupRunQueued?> RunWarmupNowAsync(WarmupRunNowRequest request, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsJsonAsync($"{BaseUrl}/api/v1/warmup/run-now", request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<WarmupRunQueued>(cancellationToken);
    }

    public async Task RemoveWarmupTickerAsync(string ticker, CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.DeleteAsync($"{BaseUrl}/api/v1/warmup/watchlist/{Uri.EscapeDataString(ticker)}", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync($"{BaseUrl}/health", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > 700)
        {
            body = body[..700] + "...";
        }

        if (body.Contains("ngrok", StringComparison.OrdinalIgnoreCase) &&
            body.Contains("browser", StringComparison.OrdinalIgnoreCase))
        {
            body = "Ngrok returned its browser warning page instead of the TradingFlow API. Re-test Settings -> Backend URL or restart the ngrok tunnel.";
        }

        throw new InvalidOperationException(String.IsNullOrWhiteSpace(body)
            ? $"TradingFlow API returned {(int)response.StatusCode}."
            : body);
    }
}

public sealed record MobileAuthenticationState(string UserName, bool IsAdministrator);

public sealed record MobilePaperRunRequest(
    string BaseConfigPath,
    string StrategyPath,
    string RunName,
    IReadOnlyList<string> Tickers,
    string? ScreenerFilter,
    bool AllowExtendedHoursTrading,
    bool NewsEnabled,
    string OrderExpiration,
    string EntryOrderType,
    Guid? WishlistId,
    string PaperExecutionMode);

public sealed record MobileBacktestRunRequest(
    string BaseConfigPath,
    string RunName,
    int LookbackDays,
    Guid? WishlistId,
    IReadOnlyList<string> StrategyPaths,
    decimal StartingCapital,
    decimal AccountRiskBudgetPct,
    decimal MaxPositionNotionalPct,
    int MaxConcurrentPositions,
    string CachePolicy);

public sealed record BacktestJobSnapshot(
    Guid JobId,
    string RunName,
    string ConfigPath,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? ErrorMessage,
    string CurrentStage,
    int CompletedTickerCount,
    int TotalTickerCount,
    IReadOnlyList<string> Events,
    BacktestResultSnapshot? Result,
    IReadOnlyList<BacktestStrategyRunGroup>? StrategyGroups = null)
{
    /// <summary>Names the worker's preparation phase and retains its reported work counts.</summary>
    public string ProgressText => TotalTickerCount <= 0
        ? StageLabel
        : $"{StageLabel} - {CompletedTickerCount}/{TotalTickerCount}";

    /// <summary>Names candle preparation without changing the server's job state.</summary>
    private string StageLabel => CurrentStage == "preparing_candles" ? "Preparing candles" : CurrentStage.Replace('_', ' ');

    public string LatestEvent => Events.LastOrDefault() ?? "No events yet.";
    public string? Summary { get; init; }
    public BacktestCohortExecution? Cohort { get; init; }
    public PreparedMarketDataSummaryResponse? PreparedMarketData { get; init; }
    public DecisionContextEvidenceSummary? EvidenceSummary { get; init; }
    public IReadOnlyList<MonthlyRunResult> MonthlyResults { get; init; } = [];
    public string? MonthlyUnavailableReason { get; init; }
    public RunPortfolioStateResponse? PortfolioState { get; init; }
    public IReadOnlyList<RunHistoryEligibility> HistoryEligibility { get; init; } = [];
    public string ResultSummary => Summary ?? (Result is null
        ? ErrorMessage ?? LatestEvent
        : $"Trades {Result.AcceptedTradeCount}/{Result.CandidateTradeCount}. See monthly results for each strategy and group.");
}

public sealed record BacktestResultSnapshot(
    string? RunName,
    string? ResultPath,
    decimal StartingCapital,
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal AverageDailyReturnPct,
    int TradingDayCount,
    decimal MaxDrawdownPct,
    WinnerStrategySummary? Winner,
    int ProcessedBarCount,
    int CandidateTradeCount,
    int AcceptedTradeCount,
    int RejectedTradeCount,
    int WinningTradeCount,
    int LosingTradeCount);

public sealed record WinnerStrategySummary(
    string StrategyId,
    string StrategyName,
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal AverageDailyReturnPct,
    decimal MaxDrawdownPct,
    int AcceptedTradeCount,
    int RejectedTradeCount);

public sealed record BacktestStrategyRunGroup(
    string StrategyName,
    string Status,
    int CompletedTickerCount,
    int TotalTickerCount,
    string? CurrentTicker,
    IReadOnlyList<string> RecentEvents);

public sealed record MobileNotificationItem(
    DateTimeOffset Timestamp,
    string Severity,
    string Title,
    string Message,
    string? RunName,
    Guid? JobId);

public sealed record MobileNewsFeedResponse(
    bool Enabled,
    string Provider,
    string? Message,
    IReadOnlyList<MobileNewsItem> Items,
    long? TotalMatching = null,
    int Page = 1,
    int PageSize = 50);

public sealed record MobileNewsItem(
    string Ticker,
    DateTimeOffset Timestamp,
    string Headline,
    decimal SentimentScore,
    string? Provider,
    string? Source,
    string? Url,
    string? Summary,
    string? Classification = null)
{
    public string SentimentText => SentimentScore >= 0.15m
        ? $"Bullish {SentimentScore:F2}"
        : SentimentScore <= -0.15m
            ? $"Bearish {SentimentScore:F2}"
            : $"Neutral {SentimentScore:F2}";

    public string DisplayHeadline => FirstUsefulText(Headline, Summary, Source, Provider) ?? "News update";

    public string DisplaySummary => String.Equals(Summary?.Trim(), DisplayHeadline, StringComparison.OrdinalIgnoreCase)
        ? String.Empty
        : Summary?.Trim() ?? String.Empty;

    public bool HasSummary => !String.IsNullOrWhiteSpace(DisplaySummary);

    public string DisplayTimestamp => Timestamp.LocalDateTime.ToString("dd/MM HH:mm");

    public string DisplayProvider => String.IsNullOrWhiteSpace(Provider) ? "news" : Provider.Trim();

    public string DisplaySource => String.IsNullOrWhiteSpace(Source) ? DisplayProvider : Source.Trim();

    private static string? FirstUsefulText(params string?[] values)
    {
        foreach (var value in values)
        {
            var text = value?.Trim();
            if (String.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (text.Equals("Market", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("Stock", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("News", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return text;
        }

        return null;
    }
}

public sealed record MobileEarningsCalendarResponse(
    DateTimeOffset GeneratedAtUtc,
    string OperatorTimeZone,
    string ExchangeTimeZone,
    DateOnly NextBusinessDate,
    string NextBusinessDateLabel,
    bool MonitoringActive,
    int MonitoringIntervalSeconds,
    DateTimeOffset? LastAnalysisUtc,
    MobileEarningsFilterStateResponse Filters,
    IReadOnlyList<MobileEarningsCalendarItem> Items,
    int? TotalMatching = null,
    bool Truncated = false);

public sealed record MobileEarningsFilterStateResponse(
    string Session,
    string MarketCap,
    IReadOnlyList<MobileEarningsFilterOptionResponse> Sessions,
    IReadOnlyList<MobileEarningsFilterOptionResponse> MarketCaps,
    IReadOnlyList<MobileEarningsFilterOptionResponse>? Sectors = null);

public sealed record MobileEarningsFilterOptionResponse(string Value, string Label, int Count);

public sealed record MobileEarningsCalendarItem(
    string Id,
    string Ticker,
    string CompanyName,
    string DayGroup,
    DateTimeOffset ScheduledAtUtc,
    string ScheduledUtcText,
    string ScheduledNewYorkText,
    string ReleaseWindow,
    string ReleaseWindowLabel,
    bool IsScheduleEstimate,
    decimal? MarketCapMillions,
    decimal? EpsEstimate,
    decimal? EpsActual,
    decimal? EpsSurprisePercent,
    string EpsOutcome,
    string EpsOutcomeLabel,
    decimal? RevenueEstimateMillions,
    decimal? RevenueActualMillions,
    decimal? RevenueSurprisePercent,
    string Provider,
    string SourceUrl,
    DateTimeOffset ProviderReceivedAtUtc,
    DateTimeOffset? ResultFirstSeenAtUtc,
    string ResultAssessment,
    string BreakoutAssessment,
    string AssessmentLabel,
    string AnalysisReason,
    DateTimeOffset? ResultNewsPublishedAtUtc,
    string? NewsHeadline,
    string? NewsUrl,
    string? NewsProvider,
    decimal? NewsSentiment,
    DateTimeOffset? LatestCompletedBarAtUtc,
    string? LatestMarketSession,
    decimal? PreReleaseReferenceHigh,
    decimal? PreReleaseReferenceClose,
    decimal? LatestClose,
    decimal? EventReturnPercent,
    decimal? Ema10,
    decimal? Ema20,
    decimal? MacdHistogram,
    decimal? SlotRelativeVolume,
    MobilePreviousEarningsResultResponse? PreviousEarnings,
    DateTimeOffset? PreReleaseReferenceAtUtc = null,
    decimal? PostReleaseHigh = null,
    DateTimeOffset? PostReleaseHighAtUtc = null,
    decimal? LatestTradePrice = null,
    DateTimeOffset? LatestTradeAtUtc = null,
    decimal? LatestTradeMovePercent = null,
    bool ResultSeenBeforeSlot = false,
    bool IsReported = false)
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private string ProviderName => Provider.Equals("finviz", StringComparison.OrdinalIgnoreCase) ? "Finviz" : Provider;
    public string ScheduleText => $"{ProviderName} slot {NewYorkText(ScheduledAtUtc)} New York ({ScheduledAtUtc.ToLocalTime():HH:mm} your time) | {ReleaseWindowLabel}{(IsScheduleEstimate ? " | est." : String.Empty)}";
    public string ResultText => AssessmentLabel;

    // The earliest sign the result was out: Finviz first showing it, or its news headline.
    public DateTimeOffset? FirstResultSignUtc => new[]
    {
        ResultFirstSeenAtUtc,
        // A headline counts only when a result was found, as on the server: an announcement is not a result.
        ResultAssessment.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? null : ResultNewsPublishedAtUtc
    }.Min();
    public bool HasReleaseText => FirstResultSignUtc.HasValue;
    public string ReleaseText => FirstResultSignUtc is { } seen
        ? $"Results out: first seen {NewYorkText(seen)} New York ({seen.ToLocalTime():HH:mm} your time)"
        : String.Empty;
    public string SlotWarningText => ResultSeenBeforeSlot && FirstResultSignUtc is { } seen
        ? $"Results came out before the {ProviderName} slot, {EarlierText(ScheduledAtUtc - seen)} earlier."
        : String.Empty;
    public bool HasSlotWarning => SlotWarningText.Length > 0;

    // The latest trade when the monitor has one, otherwise the last completed bar's close; moves are measured
    // from the last regular-session close before the release.
    public string PriceText => LatestTradePrice is { } trade
        ? $"Now {FormatPrice(trade)} ({FormatPercent(LatestTradeMovePercent)} {MoveBasisText}) | last trade {LatestTradeAtUtc?.ToLocalTime():HH:mm} your time"
        : $"Now {FormatPrice(LatestClose)} ({FormatPercent(EventReturnPercent)} {MoveBasisText}) | last completed bar";
    private string MoveBasisText => HasReleaseText ? "since the close before release" : "since the last regular close";
    public string ReactionText =>
        $"Close before release {FormatPrice(PreReleaseReferenceClose)}" +
        (PreReleaseReferenceAtUtc is { } at ? $" ({NewYorkText(at.AddMinutes(5))} New York)" : String.Empty) +
        (PostReleaseHigh is { } high ? $" | highest since {FormatPrice(high)} ({FormatPercent(PercentFrom(PreReleaseReferenceClose, high))})" : String.Empty);
    public string SurpriseText => $"{EpsOutcomeLabel} {FormatPercent(EpsSurprisePercent)} | Revenue {FormatPercent(RevenueSurprisePercent)}";
    public string EpsValuesText =>
        $"EPS {FormatDecimal(EpsEstimate)} → {FormatDecimal(EpsActual)} | Revenue (millions) {FormatWhole(RevenueEstimateMillions)} → {FormatWhole(RevenueActualMillions)}";
    public string PreviousEpsText => PreviousEarnings is null
        ? "Previous result loading or unavailable"
        : $"Previous {PreviousEarnings.ReportDateExchange:yyyy-MM-dd} | {PreviousEarnings.EpsOutcomeLabel} {FormatPercent(PreviousEarnings.EpsSurprisePercent)} | Est {FormatDecimal(PreviousEarnings.EpsEstimate)} / Act {FormatDecimal(PreviousEarnings.EpsActual)}";
    public string MarketCapText => MarketCapMillions.HasValue
        ? MarketCapMillions.Value >= 1000m
            ? $"${MarketCapMillions.Value / 1000m:0.#}B market cap"
            : $"${MarketCapMillions.Value:0}M market cap"
        : "Market cap unavailable";
    public string MoveText => LatestMarketSession ?? "session pending";
    public bool HasNews => !String.IsNullOrWhiteSpace(NewsUrl);

    // "3 h" for an hour or more, otherwise "25 min".
    private static string EarlierText(TimeSpan gap) => gap.TotalHours >= 1 ? $"{Math.Round(gap.TotalHours):0} h" : $"{Math.Round(gap.TotalMinutes):0} min";
    // A New York wall-clock time such as "Wed 4 Nov 16:00".
    private static string NewYorkText(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, NewYork).ToString("ddd d MMM HH:mm");
    // Percent change from a reference price to a later one, or null without a usable reference.
    private static decimal? PercentFrom(decimal? reference, decimal later) =>
        reference is { } from && from != 0m ? (later - from) / from * 100m : null;
    private static string FormatPercent(decimal? value) => value.HasValue ? $"{value.Value:+0.00;-0.00;0.00}%" : "-";
    private static string FormatDecimal(decimal? value) => value.HasValue ? value.Value.ToString("0.00") : "-";
    // A whole number with thousands separators, such as "21,645".
    private static string FormatWhole(decimal? value) => value.HasValue ? value.Value.ToString("#,0") : "-";
    private static string FormatPrice(decimal? value) => value.HasValue ? $"${value.Value:0.00}" : "-";
}

public sealed record MobilePreviousEarningsResultResponse(
    DateOnly ReportDateExchange,
    DateTimeOffset ScheduledAtUtc,
    string ReleaseWindowLabel,
    decimal? EpsEstimate,
    decimal? EpsActual,
    decimal? EpsSurprisePercent,
    string EpsOutcome,
    string EpsOutcomeLabel,
    decimal? RevenueEstimateMillions,
    decimal? RevenueActualMillions,
    decimal? RevenueSurprisePercent,
    decimal? OneDayPriceReactionPercent,
    string Provider,
    string SourceUrl,
    DateTimeOffset ProviderReceivedAtUtc);

public sealed record MobileWishlistResponse(
    Guid Id,
    string Name,
    string? Description,
    bool IsDefault,
    bool IncludeExtendedHours,
    bool IsObserved,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<MobileWishlistItemResponse> Items)
{
    public override string ToString() => $"{Name} ({ActiveItemCount})";

    public int ActiveItemCount => Items.Count(item => item.Active);

    public string DetailText => $"{ActiveItemCount} active ticker(s) | {(IncludeExtendedHours ? "extended hours" : "regular hours")}";
}

public sealed record MobileWishlistItemResponse(
    Guid Id,
    Guid WishlistId,
    string Ticker,
    string? DisplayName,
    string? Notes,
    bool Active,
    DateTimeOffset AddedAtUtc)
{
    public string DisplayTitle => String.IsNullOrWhiteSpace(DisplayName) ? Ticker : $"{Ticker} - {DisplayName}";

    public string DetailText => String.IsNullOrWhiteSpace(Notes) ? "Ready for paper runs and breakout alerts." : Notes!;
}

public sealed record MobileWishlistSignalResponse(
    Guid Id,
    Guid WishlistId,
    string Ticker,
    string SignalType,
    string Severity,
    DateTimeOffset DetectedAtUtc,
    decimal Price,
    string Reason,
    string SnapshotJson,
    string? NewsHeadline,
    string? NewsUrl,
    string? NewsProvider,
    bool Acknowledged)
{
    public string DisplayTime => DetectedAtUtc.LocalDateTime.ToString("dd/MM HH:mm");

    public string PriceText => Price <= 0 ? String.Empty : Price.ToString("C2");

    public string NewsText => String.IsNullOrWhiteSpace(NewsHeadline)
        ? "No matched news"
        : NewsHeadline.Trim();

    public bool HasNewsLink => !String.IsNullOrWhiteSpace(NewsUrl);

    public string StatusText => Acknowledged ? "read" : Severity;
}

public sealed record MobileWishlistDeskResponse(
    MobileWishlistResponse Wishlist,
    IReadOnlyList<MobileWishlistDeskRowResponse> Rows,
    IReadOnlyList<MobileWishlistSignalResponse> RecentSignals,
    IReadOnlyList<MobileNewsItem> RelatedNews,
    IReadOnlyList<MobileRunningTrade> RunningTrades,
    decimal TotalUnrealizedPl)
{
    public string TotalText => $"Open P/L {(TotalUnrealizedPl >= 0 ? "+" : String.Empty)}{TotalUnrealizedPl:C2}";
}

public sealed record MobileWishlistDeskRowResponse(
    MobileWishlistItemResponse Item,
    string Ticker,
    string DisplayName,
    decimal? BidPrice,
    decimal? AskPrice,
    decimal? MidPrice,
    string DisplayBid,
    string DisplayAsk,
    string DisplayPrice,
    string BuyCaption,
    string SellCaption,
    DateTimeOffset? QuoteTimestamp,
    bool HasQuote,
    bool HasTrade,
    bool HasSignal,
    bool HasNews,
    string EligibilityLabel,
    string EligibilityReason,
    MobileWishlistSignalResponse? LatestSignal,
    MobileNewsItem? LatestNews,
    MobileRunningTrade? Trade)
{
    public string StatusText => HasTrade ? "In trade" : HasSignal ? "Historical alert" : "Select a strategy";

    public string DetailText => HasTrade && Trade is not null
        ? Trade.PlText
        : HasSignal
        ? EligibilityReason
        : HasNews && LatestNews is not null
            ? LatestNews.DisplayHeadline
            : Item.DetailText;
}

public sealed record MobileSymbolIntelligenceResponse(
    string Ticker,
    DateTimeOffset FetchedAtUtc,
    MobileTradingFlowDecisionResponse TradingFlowDecision,
    MobileModelIntelligenceResponse ModelIntelligence);

public sealed record MobileOrderPreviewRequest(
    string Ticker,
    decimal Quantity,
    decimal LimitPrice,
    decimal StopLossPrice,
    decimal TakeProfitPrice,
    string Horizon,
    bool AllowExtendedHoursTrading);

public sealed record MobileOrderConfirmRequest(string TicketToken);

public sealed record MobileOrderTicketPreview(
    bool CanSubmit,
    string? TicketToken,
    Guid TicketId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Environment,
    string Ticker,
    string Side,
    decimal Quantity,
    decimal LimitPrice,
    decimal? StopLossPrice,
    decimal? TakeProfitPrice,
    decimal Notional,
    decimal? BidPrice,
    decimal? AskPrice,
    DateTimeOffset? QuoteTimestampUtc,
    long? QuoteAgeMilliseconds,
    decimal? SpreadBps,
    string Session,
    string TimeInForce,
    bool AllowExtendedHoursTrading,
    string Policy,
    IReadOnlyList<string> Rejections);

public sealed record MobileOrderTicketConfirmation(
    string OrderId,
    Guid TicketId,
    string Ticker,
    string Side,
    decimal Quantity,
    decimal LimitPrice);

public sealed record MobileTradingFlowDecisionResponse(
    string EligibilityLabel,
    string EligibilityReason,
    bool HasOpenTrade,
    MobileRunningTrade? Trade,
    MobileWishlistSignalResponse? LatestSignal,
    decimal? BidPrice,
    decimal? AskPrice,
    decimal? MidPrice,
    DateTimeOffset? QuoteTimestamp)
{
    public string QuoteText => $"Bid {Format(BidPrice)} | Mid {Format(MidPrice)} | Ask {Format(AskPrice)}";
    public string QuoteAgeText => QuoteTimestamp is null
        ? "Quote timestamp unavailable"
        : $"Quote {QuoteTimestamp.Value.LocalDateTime:dd/MM HH:mm:ss}";

    private static string Format(decimal? value) => value.HasValue ? value.Value.ToString("C2") : "--";
}

public sealed record MobileModelIntelligenceResponse(
    string Contract,
    string AvailabilityStatus,
    string? AvailabilityReason,
    bool IsValidPromotedEvidence,
    string Mode,
    string RequestedHorizon,
    string ResolvedHorizon,
    string FinalSignal,
    string ReadinessStatus,
    IReadOnlyList<string> ReadinessReasons,
    string? RequestId,
    string? SnapshotId,
    DateTimeOffset? GeneratedAtUtc,
    string? ModelStatus,
    string? ModelType,
    string? ModelSchemaVersion,
    string? ModelTarget,
    string? ModelArtifactSha256,
    string? ModelTrainingDataEnd,
    MobileSwingIntelligenceResponse? Swing)
{
    public string StatusText => AvailabilityStatus == "available"
        ? $"{ReadinessStatus} | {FinalSignal} | {ResolvedHorizon}"
        : $"{AvailabilityStatus} | {AvailabilityReason}";
    public string GeneratedText => GeneratedAtUtc is null
        ? "No prediction timestamp"
        : $"Generated {GeneratedAtUtc.Value:dd/MM HH:mm:ss} UTC";
    public string ModelText => $"Model {ModelStatus ?? "unknown"} | {ModelType ?? "type unavailable"}";
}

public sealed record MobileSwingIntelligenceResponse(
    decimal? Probability,
    decimal? DecisionScore,
    string Signal,
    int? Rank,
    decimal? Return1D,
    decimal? VolumeZ20,
    MobileCatalystIntelligenceResponse Catalyst,
    decimal GlobalContextImpact,
    IReadOnlyList<string> ActiveFlashpoints,
    string ReadinessStatus,
    IReadOnlyList<string> ReadinessReasons,
    string? LatestPriceDate,
    string PriceFeed)
{
    public string ProbabilityText => $"Probability {FormatPercent(Probability)} | score {Format(DecisionScore)}";
    public string ContextText => $"Catalyst {Catalyst.Status}/{Catalyst.Direction} | context {GlobalContextImpact:0.00}";

    private static string FormatPercent(decimal? value) => value.HasValue ? value.Value.ToString("P1") : "--";
    private static string Format(decimal? value) => value.HasValue ? value.Value.ToString("0.00") : "--";
}

public sealed record MobileCatalystIntelligenceResponse(
    string Status,
    string Direction,
    decimal Score,
    int EventCount,
    decimal Relevance,
    decimal? MinutesSinceLatest,
    IReadOnlyList<string> Reasons);

public sealed record MobileWishlistSaveRequest(
    Guid? Id,
    string Name,
    string? Description,
    bool? IsDefault,
    bool? IncludeExtendedHours,
    bool? IsObserved);


public sealed record MobilePaperPositionResponse(
    string Ticker,
    string Side,
    decimal Qty,
    decimal EntryPrice,
    decimal CurrentPrice,
    decimal UnrealizedPl)
{
    public string HeaderText => $"{Ticker} - {Side} x{Qty:0.####}";

    public string DetailText => $"Entry {EntryPrice:C2} | Last {CurrentPrice:C2}";

    public string PnlText => $"{(UnrealizedPl >= 0 ? "+" : String.Empty)}{UnrealizedPl:C2}";

    public bool IsProfit => UnrealizedPl >= 0;
}

public sealed record MobileOrderActivityResponse(
    Guid RunId,
    string ClientOrderId,
    string? BrokerOrderId,
    string StrategyId,
    string Symbol,
    string Side,
    string OrderType,
    string TimeInForce,
    decimal RequestedQuantity,
    decimal? LimitPrice,
    decimal? StopPrice,
    string State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    decimal? FilledQuantity,
    decimal? FillPrice,
    string EventSource);

public sealed record MobileRunningTrade(
    string Source,
    string Ticker,
    decimal Quantity,
    decimal EntryPrice,
    decimal CurrentPrice,
    decimal UnrealizedPl,
    decimal UnrealizedPlPct,
    string Status,
    string Reference,
    Guid? JobId,
    Guid? SessionId,
    string CloseKind,
    string StrategyName,
    decimal? StopLossPrice,
    decimal? TakeProfitPrice,
    string? ExitReason,
    DateTimeOffset? UpdatedAtUtc,
    string ProtectionSummary)
{
    public string SourceLabel => Source switch
    {
        "wishlist" => "Wishlist",
        "stockpulse" => "Stock Pulse",
        "manual" => "Manual",
        _ => Source
    };

    public bool IsProfit => UnrealizedPl >= 0;

    public string HeaderText => $"{Ticker}  x{Quantity:0.####}";

    public string PriceText => $"Entry {EntryPrice:C2} -> {CurrentPrice:C2}";

    public string PlText => $"{(UnrealizedPl >= 0 ? "+" : String.Empty)}{UnrealizedPl:C2} ({UnrealizedPlPct:0.00}%)";

    public string DetailText => $"{SourceLabel} · {Reference}";
}

// Payload of the /api/v1/wishlists/{id}/quotes/stream SSE feed (one per active ticker).
public sealed record WishlistQuoteUpdate(
    string Ticker,
    decimal? BidPrice,
    decimal? AskPrice,
    decimal? MidPrice,
    string? BidText,
    string? AskText,
    string? MidText,
    string? BuyCaption,
    string? SellCaption,
    DateTimeOffset? Timestamp);

// Payload of the /api/v1/wishlists/{id}/activity/stream SSE feed.
public sealed record WishlistActivityUpdate(
    IReadOnlyList<WishlistActivitySignal>? Signals,
    IReadOnlyList<WishlistActivityNews>? News);

public sealed record WishlistActivitySignal(
    Guid Id,
    string Ticker,
    string SignalType,
    string Reason,
    DateTimeOffset DetectedAt,
    string DetectedAtText);

public sealed record WishlistActivityNews(
    string Ticker,
    string? Headline,
    string? Summary,
    string? Provider,
    string? Source,
    string? Url,
    DateTimeOffset Timestamp,
    string TimestampText)
{
    public string DisplayHeadline => String.IsNullOrWhiteSpace(Headline) ? "News update" : Headline!.Trim();

    public string DisplaySummary => String.IsNullOrWhiteSpace(Summary) ||
        String.Equals(Summary!.Trim(), DisplayHeadline, StringComparison.OrdinalIgnoreCase)
        ? String.Empty
        : Summary!.Trim();

    public bool HasSummary => DisplaySummary.Length > 0;

    public string SourceLine => String.IsNullOrWhiteSpace(Source)
        ? $"{Ticker} | {Provider} | {TimestampText}"
        : $"{Ticker} | {Provider} - {Source} | {TimestampText}";

    public bool HasLink => !String.IsNullOrWhiteSpace(Url);
}

public sealed record MobileWishlistItemRequest(
    string Ticker,
    string? DisplayName,
    string? Notes);

public sealed record WarmupWatchRequest(
    IReadOnlyCollection<string> Tickers,
    string? Reason,
    string? RequestedBy,
    int? WarmupDays,
    int? NewsLookbackDays,
    IReadOnlyCollection<string>? Timeframes,
    bool? IncludeNews,
    bool RunNow,
    string? IdempotencyKey = null);

public sealed record WarmupRunNowRequest(
    IReadOnlyCollection<string>? Tickers,
    string? Reason,
    string? IdempotencyKey = null);

public sealed record WarmupAccepted(
    int Accepted,
    IReadOnlyList<string> Tickers,
    bool RunQueued);

public sealed record WarmupRunQueued(
    string RunId,
    bool Queued);

public sealed record WarmupTickerIntent(
    string Ticker,
    string Reason,
    string RequestedBy,
    DateTimeOffset RequestedAtUtc,
    int WarmupDays,
    int NewsLookbackDays,
    IReadOnlyList<string> Timeframes,
    bool IncludeNews,
    bool Active,
    DateTimeOffset? LastWarmedAtUtc,
    string LastStatus,
    string? LastError)
{
    public string DetailText => $"{LastStatus} | {WarmupDays}d | {(IncludeNews ? $"news {NewsLookbackDays}d" : "news off")} | {String.Join(",", Timeframes)}";
    public string LastWarmText => LastWarmedAtUtc is null ? "Not warmed yet" : $"Last warmed {LastWarmedAtUtc.Value.LocalDateTime:MMM d HH:mm}";
}

public sealed record WarmupRunRecord(
    string RunId,
    string Reason,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    string Status,
    int RequestedTickerCount,
    int SucceededTickerCount,
    int FailedTickerCount,
    IReadOnlyList<WarmupTickerResult> Tickers)
{
    public string SummaryText => $"Cache {Status}: {SucceededTickerCount}/{RequestedTickerCount} completed, {FailedTickerCount} failed. " +
        String.Join("; ", Tickers.Select(ticker => $"{ticker.Ticker}: archive {ticker.ArchiveStatus.Replace('_', ' ')} {ticker.ArchiveError}"));
    public string StartedText => StartedAtUtc.LocalDateTime.ToString("MMM d HH:mm");
}

public sealed record WarmupTickerResult(
    string Ticker,
    bool Succeeded,
    int BarCount,
    int CatalystCount,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    IReadOnlyList<string> Timeframes,
    IReadOnlyList<string> ArtifactPaths,
    string? Error,
    bool CacheCompleted = false,
    string ArchiveStatus = "not_attempted",
    string? ArchiveManifestPath = null,
    string? ArchiveError = null);
