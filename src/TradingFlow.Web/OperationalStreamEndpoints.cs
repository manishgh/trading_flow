using System.Text.Json;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Engine.Execution;
using TradingFlow.Web.Services;

namespace TradingFlow.Web;

/// <summary>
/// Maps operational health probes, reconciliation acknowledgements, and live Server-Sent Events (SSE)
/// quote/activity streams extracted from <c>Program.cs</c>.
/// </summary>
public static class OperationalStreamEndpoints
{
    /// <summary>Registers anonymous health probes, operational reconciliation ack, and authorized live SSE streams.</summary>
    public static void MapOperationalStreamEndpoints(this WebApplication app)
    {
        // Health probes stay open: a readiness check that needs a session cannot tell a
        // load balancer or a container runtime whether the process is alive. Neither
        // reveals operator data.
        app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "TradingFlow.Web" }))
            .AllowAnonymous();

        app.MapGet("/health/trading-readiness", (
            IOrderSynchronizationCoordinator synchronization,
            IAccountReconciliationService reconciliation,
            IOrderDispatchRecoveryHealth dispatchRecovery,
            IEntryAdmissionControl admission) =>
        {
            var synchronizationHealth = synchronization.GetHealth();
            var dispatchRecoveryHealth = dispatchRecovery.GetHealth();
            var admissionSnapshot = admission.GetSnapshot();
            var ready = admissionSnapshot.EntriesAllowed &&
                dispatchRecoveryHealth.InitialCycleCompleted &&
                dispatchRecoveryHealth.Healthy;
            var response = new
            {
                status = ready ? "ready" : "blocked",
                entriesAllowed = admissionSnapshot.EntriesAllowed,
                orderSynchronization = synchronizationHealth,
                orderDispatchRecovery = dispatchRecoveryHealth,
                accountReconciliation = reconciliation.GetHealth(),
                blocks = admissionSnapshot.Blocks
            };
            return ready
                ? Results.Ok(response)
                : Results.Json(response, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        app.MapPost("/api/operations/reconciliations/{reconciliationId:guid}/ack", async (
            Guid reconciliationId,
            ReconciliationAcknowledgementRequest request,
            IAccountReconciliationService reconciliation,
            CancellationToken cancellationToken) =>
        {
            await reconciliation.AcknowledgeAsync(
                reconciliationId,
                request.Actor,
                request.Reason,
                cancellationToken);
            return Results.Ok(reconciliation.GetHealth());
        }).RequireAuthorization();

        app.MapGet("/api/v1/wishlists/{wishlistId:guid}/quotes/stream", async (
            Guid wishlistId,
            IWishlistRepository wishlists,
            AlpacaQuoteService quoteService,
            ConfigCatalogService catalog,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var wishlist = await wishlists.GetByIdAsync(wishlistId, cancellationToken);
            if (wishlist is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var tickers = wishlist.Items
                .Where(item => item.Active)
                .Select(item => item.Ticker)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            await WriteQuoteStreamAsync(tickers, quoteService, catalog.DefaultQuoteFeed(), httpContext, cancellationToken);
        }).RequireAuthorization();

        app.MapGet("/api/v1/wishlists/{wishlistId:guid}/activity/stream", async (
            Guid wishlistId,
            IWishlistRepository wishlists,
            NewsFeedService newsFeed,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var wishlist = await wishlists.GetByIdAsync(wishlistId, cancellationToken);
            if (wishlist is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var tickerSet = wishlist.Items
                .Where(item => item.Active)
                .Select(item => item.Ticker.Trim().ToUpperInvariant())
                .Where(ticker => ticker.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            await WriteActivityStreamAsync(wishlistId, tickerSet, wishlists, newsFeed, httpContext, cancellationToken);
        }).RequireAuthorization();

        // The desk's universe is not always one wishlist - it can be every wishlist plus
        // held positions, or a screener result - so the desk streams by the exact symbol
        // set it rendered. Same payloads as the wishlist streams above.
        app.MapGet("/api/v1/desk/quotes/stream", async (
            string? tickers,
            AlpacaQuoteService quoteService,
            ConfigCatalogService catalog,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            var tickerSet = DeskStreamTickers.Parse(tickers);
            if (tickerSet.Count == 0)
            {
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await WriteQuoteStreamAsync(tickerSet.ToArray(), quoteService, catalog.DefaultQuoteFeed(), httpContext, cancellationToken);
        }).RequireAuthorization();
    }

    // Resolves newest streamed quotes with REST fallback when the configured feed is Alpaca SIP.
    private static async Task<IReadOnlyDictionary<string, AlpacaLatestQuote>> GetLiveQuotesWithExtendedFallbackAsync(
        AlpacaQuoteService quoteService,
        IReadOnlyCollection<string> tickers,
        string feed,
        CancellationToken cancellationToken) =>
        feed.Equals("sip", StringComparison.OrdinalIgnoreCase)
            ? await quoteService.GetNewestQuotesAsync(tickers, cancellationToken)
            : await quoteService.GetLatestQuotesAsync(tickers, feed, cancellationToken);

    // Sets standard Server-Sent Events headers disabling buffering and intermediary caching.
    private static void PrepareEventStream(HttpContext httpContext)
    {
        httpContext.Response.Headers.CacheControl = "no-cache";
        httpContext.Response.Headers.Connection = "keep-alive";
        httpContext.Response.Headers["X-Accel-Buffering"] = "no";
        httpContext.Response.ContentType = "text/event-stream";
    }

    // Subscribes display tickers to the shared SIP quote book for the lifetime of the HTTP stream and pushes 1-second updates.
    private static async Task WriteQuoteStreamAsync(
        IReadOnlyList<string> tickers,
        AlpacaQuoteService quoteService,
        string feed,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        PrepareEventStream(httpContext);
        var subscriptions = httpContext.RequestServices.GetRequiredService<IDisplayQuoteSubscriptions>();
        var streamed = httpContext.RequestServices.GetRequiredService<LiveQuoteBook>();
        var scope = Guid.NewGuid();
        await subscriptions.ReplaceDisplayQuotesAsync(scope, tickers, cancellationToken);
        try
        {
            IReadOnlyDictionary<string, AlpacaLatestQuote> quotes = new Dictionary<string, AlpacaLatestQuote>(StringComparer.OrdinalIgnoreCase);
            for (var tick = 0; !cancellationToken.IsCancellationRequested; tick++)
            {
                quotes = tick % 5 == 0
                    ? await GetLiveQuotesWithExtendedFallbackAsync(quoteService, tickers, feed, cancellationToken)
                    : quotes.Values.Select(quote => streamed.Newest(quote.Ticker, quote)!)
                        .ToDictionary(quote => quote.Ticker, StringComparer.OrdinalIgnoreCase);
                await WriteQuotesEventAsync(quotes, httpContext, cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
        finally
        {
            await subscriptions.RemoveDisplayQuotesAsync(scope, CancellationToken.None);
        }
    }

    // Serializes the sorted quote snapshot as a single SSE "quotes" event and flushes immediately.
    private static async Task WriteQuotesEventAsync(
        IReadOnlyDictionary<string, AlpacaLatestQuote> quotes,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var payload = quotes.Values
            .OrderBy(quote => quote.Ticker)
            .Select(quote => new
            {
                ticker = quote.Ticker,
                bidPrice = quote.BidPrice,
                askPrice = quote.AskPrice,
                midPrice = quote.MidPrice,
                bidText = quote.DisplayBid,
                askText = quote.DisplayAsk,
                midText = quote.DisplayPrice,
                buyCaption = quote.BuyCaption,
                sellCaption = quote.SellCaption,
                timestamp = quote.Timestamp
            });

        await httpContext.Response.WriteAsync("event: quotes\n", cancellationToken);
        await httpContext.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload)}\n\n", cancellationToken);
        await httpContext.Response.Body.FlushAsync(cancellationToken);
    }

    // Streams recent wishlist signals and matching 4-hour rolling news items every 20 seconds for the active ticker set.
    private static async Task WriteActivityStreamAsync(
        Guid? wishlistId,
        IReadOnlySet<string> tickerSet,
        IWishlistRepository wishlists,
        NewsFeedService newsFeed,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        PrepareEventStream(httpContext);
        while (!cancellationToken.IsCancellationRequested)
        {
            var signalSince = DateTimeOffset.UtcNow.AddMinutes(-20);
            var newsSince = DateTimeOffset.UtcNow.AddHours(-4);
            var signals = (await wishlists.GetSignalsAsync(wishlistId, null, signalSince, wishlistId is null ? 200 : 30, cancellationToken))
                .Where(signal => tickerSet.Contains(signal.Ticker))
                .Take(30)
                .Select(signal => new
                {
                    id = signal.Id,
                    ticker = signal.Ticker,
                    signalType = signal.SignalType,
                    reason = signal.Reason,
                    detectedAt = signal.DetectedAtUtc,
                    detectedAtText = signal.DetectedAtUtc.ToLocalTime().ToString("dd/MM HH:mm")
                });
            var rollingNews = await newsFeed.GetRollingAsync(4, null, cancellationToken);
            var news = rollingNews.Items
                .Where(item => SplitTickerDisplay(item.Ticker).Any(tickerSet.Contains))
                .Where(item => item.Timestamp >= newsSince)
                .OrderByDescending(item => item.Timestamp)
                .Take(80)
                .Select(item => new
                {
                    ticker = item.Ticker,
                    headline = item.Headline,
                    summary = item.Summary,
                    provider = item.Provider,
                    source = item.Source,
                    url = item.Url,
                    timestamp = item.Timestamp,
                    timestampText = item.Timestamp.ToLocalTime().ToString("dd/MM HH:mm")
                });

            await httpContext.Response.WriteAsync("event: activity\n", cancellationToken);
            await httpContext.Response.WriteAsync($"data: {JsonSerializer.Serialize(new { signals, news })}\n\n", cancellationToken);
            await httpContext.Response.Body.FlushAsync(cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
        }
    }

    // Normalizes comma-delimited news ticker strings into uppercase distinct symbols for set membership checks.
    private static IEnumerable<string> SplitTickerDisplay(string tickerDisplay) =>
        tickerDisplay
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ticker => ticker.Trim().ToUpperInvariant())
            .Where(ticker => ticker.Length > 0);
}
