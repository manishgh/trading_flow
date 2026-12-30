using Microsoft.AspNetCore.Mvc;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Web;

/// <summary>The bad-news flags of the stocks a signed-in person looks at. Read-only: nothing here reaches an order.</summary>
public static class BadNewsEndpoints
{
    private const int MostStocks = 200;

    /// <summary>
    /// Maps <c>GET /api/bad-news?tickers=ABNB,BRK.B&amp;held=ABNB</c>. The page names which of the stocks it shows as bought, because only for
    /// those the answer says what a sale rule would do. A stopped service is a normal answer that says so.
    /// </summary>
    public static void MapBadNewsEndpoints(this IEndpointRouteBuilder app)
    {
        // News and price turns against the stocks in the account. The stocks come from the account and not from the page, so every page can ask.
        app.MapGet("/api/held-stock-alerts", async (HttpContext context, [FromServices] IHeldStockWatch watch, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await watch.ReadAsync(ct));
        }).RequireAuthorization();
        app.MapGet("/api/bad-news", async (string? tickers, string? held, HttpContext context, [FromServices] BadNewsReader reader, CancellationToken ct) =>
        {
            var asked = Names(tickers);
            if (asked.Count is 0 or > MostStocks) return Results.BadRequest(new { message = $"Give 1 to {MostStocks} tickers, separated by commas." });
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { stocks = await reader.ReadAsync(asked, Names(held), ct) });
        }).RequireAuthorization();
    }

    // The names in the spelling of the services, each once.
    private static HashSet<string> Names(string? list) => (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(name => name.ToUpperInvariant().Replace('-', '.')).ToHashSet(StringComparer.Ordinal);
}
