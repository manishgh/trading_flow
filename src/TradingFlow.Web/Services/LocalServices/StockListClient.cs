using System.Text.Json;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>Tells one local service which stocks this site needs.</summary>
public interface IStockListClient
{
    /// <summary>The lists this site has given, with their stocks.</summary>
    Task<IReadOnlyDictionary<string, string[]>> ReadListsAsync(CancellationToken cancellationToken);

    /// <summary>Replaces the stocks of one list.</summary>
    Task SaveListAsync(string name, IReadOnlyCollection<string> symbols, CancellationToken cancellationToken);

    /// <summary>Removes one list; the service keeps what it already stored.</summary>
    Task RemoveListAsync(string name, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class StockListClient(string pipe) : IStockListClient, IDisposable
{
    private readonly HttpClient http = LocalServicePipe.Connect(pipe);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string[]>> ReadListsAsync(CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(new(HttpMethod.Get, "/v1/registrations"), cancellationToken);
        using var content = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancellationToken));
        return content.RootElement.GetProperty("lists").Deserialize<Dictionary<string, string[]>>()!;
    }

    /// <inheritdoc />
    public async Task SaveListAsync(string name, IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(new(HttpMethod.Put, PathOf(name)) { Content = JsonContent.Create(new { symbols }) }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task RemoveListAsync(string name, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(new(HttpMethod.Delete, PathOf(name)), cancellationToken);
    }

    /// <summary>Closes the connection.</summary>
    public void Dispose() => http.Dispose();

    // Sends one request and waits for the whole answer.
    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        http.AskAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);

    // The address of one list.
    private static string PathOf(string name) => "/v1/registrations/" + Uri.EscapeDataString(name);
}
