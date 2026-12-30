namespace TradingFlow.Web.Services.LocalServices;

/// <summary>Where phone messages go. The topic works like a password: whoever knows it can read the messages. Without one nothing is sent.</summary>
public sealed record PhoneMessageSettings(string? Topic, string Server)
{
    public bool IsOn => !String.IsNullOrWhiteSpace(Topic);
}

/// <summary>
/// Sends short messages to the user's phone through ntfy. They pass through other companies' computers, so they never name a stock, a price or an account.
/// </summary>
public sealed class PhoneMessages(IHttpClientFactory clients, PhoneMessageSettings settings)
{
    // One waiting message under this name; sending it again moves its time.
    private const string Silence = "not-watched";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public bool IsOn => settings.IsOn;

    /// <summary>Tells how many serious alerts are new.</summary>
    public Task SendAlertsAsync(int count, CancellationToken cancellationToken) =>
        PublishAsync(new() { ["title"] = "Trading desk", ["message"] = count == 1 ? "1 serious alert, open the desk." : $"{count} serious alerts, open the desk.", ["priority"] = 5 }, cancellationToken);

    /// <summary>Leaves a message with ntfy that arrives after a while unless this is called again before. So it also arrives when this computer sleeps or the site stopped.</summary>
    public Task WarnUnlessRepeatedAsync(TimeSpan after, CancellationToken cancellationToken) => PublishAsync(new()
    {
        ["title"] = "Trading desk", ["message"] = "Your stocks are not watched: the site, the computer or one of its services stopped.", ["priority"] = 4, ["sequence_id"] = Silence, ["delay"] = $"{(int)after.TotalMinutes}m"
    }, cancellationToken);

    /// <summary>Takes the waiting message back, because the watched hours are over.</summary>
    public Task CancelWarningAsync(CancellationToken cancellationToken) => SendAsync(new(HttpMethod.Delete, $"{Server}/{Uri.EscapeDataString(settings.Topic!)}/{Silence}"), cancellationToken);

    private string Server => settings.Server.TrimEnd('/');

    private Task PublishAsync(Dictionary<string, object> message, CancellationToken cancellationToken)
    {
        message["topic"] = settings.Topic!;
        return SendAsync(new(HttpMethod.Post, Server) { Content = JsonContent.Create(message) }, cancellationToken);
    }

    // The address holds the topic, so an error names only the answer.
    private async Task SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        using (var client = clients.CreateClient(nameof(PhoneMessages)))
        {
            client.Timeout = Limit;
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"The phone service answered HTTP {(int)response.StatusCode}.");
        }
    }
}
