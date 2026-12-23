using Microsoft.AspNetCore.Mvc;
using TradingFlow.Web.Services;

namespace TradingFlow.Web;

/// <summary>Read-only predictions for the stocks a page shows. They hold no user data.</summary>
public static class StockPredictionEndpoints
{
    public sealed record StockPredictionsAnswer(string Status, string? Reason, IReadOnlyList<StockPredictionView> Stocks);

    /// <summary>
    /// Maps <c>GET /api/stock-predictions?tickers=NVDA,BRK.B</c>. A Market Predictor failure is a normal 200 answer
    /// with its status and reason, so a page can say so and keep working. Earnings is a public page, so a caller
    /// who is not signed in gets the earnings text only, and no details of a failure.
    /// </summary>
    public static void MapStockPredictionEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/stock-predictions", async (string? tickers, HttpContext context,
            [FromServices] MarketPredictorHttpClient predictor, CancellationToken ct) =>
        {
            var asked = (tickers ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (asked.Length is 0 or > MarketPredictorHttpClient.MaximumTickersPerRequest)
                return Results.BadRequest(new { message = $"Give 1 to {MarketPredictorHttpClient.MaximumTickersPerRequest} tickers, separated by commas." });
            context.Response.Headers.CacheControl = "no-store";
            var result = await predictor.GetStockPredictionsAsync(asked, ct);
            var signedIn = context.User.Identity?.IsAuthenticated == true;
            var reason = signedIn || result.Reason is null ? result.Reason : "Market Predictor gives no predictions right now.";
            return Results.Ok(new StockPredictionsAnswer(result.Status, reason, result.Stocks.Values
                .Select(stock => StockPredictionPresenter.Present(stock, result.Trust))
                .Select(view => signedIn ? view : view with { Badges = [], Lines = [] }).ToArray()));
        }).AllowAnonymous();
}
