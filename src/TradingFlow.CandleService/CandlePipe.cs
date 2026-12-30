using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Mvc;

namespace TradingFlow.CandleService;

/// <summary>
/// Connects programs on this computer to the service through a Windows named pipe, a direct connection between two
/// programs that only the signed-in Windows user can open. The browser port shows nothing but the health page.
/// </summary>
public static class CandlePipe
{
    /// <summary>Programs open \\.\pipe\ followed by this name.</summary>
    public const string Name = "tradingflow-candles";

    /// <summary>Adds the health page and the requests for files and datasets. Returns the pipe's group, so more requests can follow the same rules.</summary>
    public static RouteGroupBuilder MapCandleRequests(this WebApplication app)
    {
        app.MapGet("/v1/health", (FileInventory inventory, [FromServices] CollectionState? collection) =>
            Results.Json(ServiceHealth.Read(inventory, collection?.Read()), CandleFiles.Json));
        var pipe = app.MapGroup("/v1").AddEndpointFilter(AnswerOnPipeAsync);
        pipe.MapGet("/layouts", () => Results.File(Path.Combine(AppContext.BaseDirectory, "layouts.json"), "application/json"));
        pipe.MapGet("/files", (HttpContext context, CandleFiles files, string symbol, string timeframe, int year, string? adjustment) =>
            Results.Json(files.Find(ReaderOf(context), symbol, timeframe, year, adjustment ?? "raw"), CandleFiles.Json));
        pipe.MapPost("/datasets", async (HttpContext context, CandleFiles files) => Results.Text(files.CreateDataset(ReaderOf(context),
            await JsonSerializer.DeserializeAsync<DatasetRequest>(context.Request.Body, CandleFiles.Json, context.RequestAborted)
                ?? throw new RequestRefused(400, "The request is empty."), context.RequestAborted), "application/json"));
        pipe.MapGet("/datasets/{id}", (HttpContext context, CandleFiles files, string id) => Results.Text(files.ReadDataset(ReaderOf(context), id), "application/json"));
        return pipe;
    }

    // Refuses the browser port and turns a refusal into its status and a plain sentence.
    private static async ValueTask<object?> AnswerOnPipeAsync(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        if (call.HttpContext.Features.Get<IConnectionNamedPipeFeature>() is null)
            return Refusal(404, $"Candle requests are answered only on the pipe {Name}.");
        try
        {
            return await next(call);
        }
        catch (RequestRefused refused)
        {
            return Refusal(refused.Status, refused.Message);
        }
        catch (JsonException)
        {
            return Refusal(400, "The request is not valid.");
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return Refusal(503, "The candle data folder cannot be read at the moment.");
        }
    }

    /// <summary>The program that asks; it names itself in every request.</summary>
    public static Reader ReaderOf(HttpContext context) => Reader.Find(context.Request.Headers[Reader.Header])
        ?? throw new RequestRefused(401, $"Name the program in the {Reader.Header} header: {String.Join(" or ", Reader.All.Select(reader => reader.Name))}.");

    private static IResult Refusal(int status, string error) => Results.Json(new { error }, CandleFiles.Json, statusCode: status);
}
