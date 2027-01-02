using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace TradingFlow.MarketData;

internal sealed class MarketDataRefused(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
}

internal sealed record MarketDataEnvelope(string Contract, string Dataset, string Key, int Status,
    ReadOnlyMemory<byte> BodyBase64, string Sha256, string RequestSha256, DateTime ReceivedUtc, string ProviderPath, IReadOnlyDictionary<string, string> Headers);

/// <summary>Registers the provider evidence endpoint on either service's Windows named pipe.</summary>
public static class MarketDataPipe
{
    private const int RequestLimit = 32 * 1024;
    private static readonly string[] Readers = ["market-predictor", "tradingflow"];
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 12
    };

    /// <summary>Creates dedicated, non-redirecting clients and installs a separate page budget from live processing.</summary>
    public static void AddMarketDataPages(this IServiceCollection services, MarketDataPipeKind pipe, Func<string, string?>? readSetting = null)
    {
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddSingleton<Alpaca.AlpacaCredentialProvider>();
        services.AddSingleton(sp => new MarketDataAuthentication(sp.GetRequiredService<Alpaca.AlpacaCredentialProvider>(),
            sp.GetRequiredService<IConfiguration>(), readSetting ?? Environment.GetEnvironmentVariable));
        services.AddSingleton<MarketDataTransport>();
        services.AddSingleton(sp => new MarketDataPages(pipe, sp.GetRequiredService<MarketDataTransport>(),
            sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));

        foreach (var provider in Enum.GetValues<MarketDataProvider>())
        {
            services.AddHttpClient(MarketDataTransport.ClientName(provider), client =>
                {
                    client.Timeout = Timeout.InfiniteTimeSpan;
                    client.DefaultRequestHeaders.Clear();
                })
                .RemoveAllLoggers()
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    // Cboe sends readers of its public VIX files on to a second host; no key goes with that request.
                    AllowAutoRedirect = provider == MarketDataProvider.Cboe,
                    AutomaticDecompression = provider == MarketDataProvider.Alpaca ? DecompressionMethods.None : DecompressionMethods.All,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                    ConnectTimeout = TimeSpan.FromSeconds(5),
                    MaxConnectionsPerServer = 3,
                    UseCookies = false,
                    ActivityHeadersPropagator = null
                });
        }
    }

    /// <summary>Maps exactly one pipe-only endpoint. Its operation does not require the service's local database.</summary>
    public static void MapMarketDataPages(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/v1/market-data", AnswerAsync);

    // Check the transport and exact reader name before admitting or reading a request.
    internal static async Task AnswerAsync(HttpContext context)
    {
        if (context.Features.Get<IConnectionNamedPipeFeature>() is null)
        {
            await RefuseAsync(context, 404, "Market data pages are available only on the service's named pipe.");
            return;
        }

        var reader = context.Request.Headers["X-Reader"];
        if (reader.Count != 1 || !Readers.Contains(reader[0]))
        {
            await RefuseAsync(context, 401, $"Name the program in the X-Reader header: {String.Join(" or ", Readers)}.");
            return;
        }

        var pages = context.RequestServices.GetRequiredService<MarketDataPages>();
        if (!pages.TryAdmit())
        {
            await RefuseAsync(context, 503, "The market data service is handling its maximum number of requests.");
            return;
        }

        try
        {
            var request = await ReadQueryAsync(context);
            var query = JsonSerializer.Deserialize<MarketDataQuery>(request.Span, Json) ?? throw MarketDataRoutes.Refused();
            var receipt = await pages.ReadAsync(query, context.RequestAborted);
            var envelope = new MarketDataEnvelope("market-data.v1", query.Dataset, query.Key, receipt.Status,
                receipt.Body, receipt.Sha256, MarketDataTransport.Hash(request.Span), receipt.ReceivedUtc, receipt.ProviderPath, receipt.Headers);
            await context.Response.WriteAsJsonAsync(envelope, Json, context.RequestAborted);
        }
        catch (JsonException)
        {
            await RefuseAsync(context, 400, "The market data request is not valid JSON for this contract.");
        }
        catch (BadHttpRequestException error) when (error.StatusCode == 413)
        {
            await RefuseAsync(context, 413, "The market data request exceeded the request size limit.");
        }
        catch (MarketDataRefused error)
        {
            await RefuseAsync(context, error.Status, error.Message);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller has disconnected. Any joined request can still receive the result.
        }
        finally
        {
            pages.Release();
        }
    }

    // Retain original request bytes to bind the returned receipt to the exact caller request, including its cursor.
    private static async Task<ReadOnlyMemory<byte>> ReadQueryAsync(HttpContext context)
    {
        if (context.Request.ContentLength > RequestLimit)
            throw new MarketDataRefused(413, "The market data request exceeded the request size limit.");
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = RequestLimit;

        using var result = new MemoryStream();
        var chunk = new byte[4096];
        int size;
        while ((size = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (result.Length + size > RequestLimit)
                throw new MarketDataRefused(413, "The market data request exceeded the request size limit.");
            result.Write(chunk, 0, size);
        }

        return result.GetBuffer().AsMemory(0, (int)result.Length);
    }

    // A protocol refusal contains a single static explanation and no provider URL or body.
    private static Task RefuseAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error }, Json, context.RequestAborted);
    }
}
