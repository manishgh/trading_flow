using System.IO.Pipes;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>
/// The connection to a TradingFlow service on this computer (candles or news): ordinary web requests that travel over a Windows named pipe
/// instead of the network. Only programs of the signed-in Windows user can use it.
/// </summary>
public static class LocalServicePipe
{
    /// <summary>The pipe of the candle service.</summary>
    public const string Candles = "tradingflow-candles";

    /// <summary>Prepares a client for one pipe. The time limit covers the wait for an answer, not an open stream.</summary>
    public static HttpClient Connect(string pipe)
    {
        var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = async (_, cancellationToken) =>
        {
            var connection = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await connection.ConnectAsync(TimeSpan.FromSeconds(2), cancellationToken);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        } }) { BaseAddress = new("http://localhost"), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Add("X-Reader", "tradingflow");
        return http;
    }

    /// <summary>Sends one request; a refusal becomes an error with the service's own sentence.</summary>
    public static async Task<HttpResponseMessage> AskAsync(this HttpClient http, HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        using (request)
        {
            var answer = await http.SendAsync(request, completion, cancellationToken);
            if (answer.IsSuccessStatusCode) return answer;
            using (answer) throw new HttpRequestException(await answer.Content.ReadAsStringAsync(cancellationToken), null, answer.StatusCode);
        }
    }
}
