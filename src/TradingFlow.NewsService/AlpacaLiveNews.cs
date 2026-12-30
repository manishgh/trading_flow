using TradingFlow.Alpaca;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.NewsService;

/// <summary>
/// Stores articles the moment Alpaca publishes them. Alpaca allows one live news connection, so this runs only when the site has given it up.
/// The reading once a minute goes on beside it and finds whatever a broken connection missed.
/// </summary>
public sealed class AlpacaLiveNews(
    AlpacaCredentialProvider credentials, NewsServiceSettings settings, ArticleStore store, NewsCollector collector, TimeProvider clock, ILogger<AlpacaLiveNews> logger) : BackgroundService
{
    private static readonly TimeSpan ReconnectPause = TimeSpan.FromSeconds(10);

    /// <summary>Whether articles arrive live at the moment.</summary>
    public bool IsConnected { get; private set; }

    /// <summary>Keeps the connection open until the service stops.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.ReplacesSite || !credentials.IsConfigured) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (collector.StoreReady) await ListenAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The live Alpaca news connection broke; the reading once a minute goes on. Error={ErrorType}", error.GetType().Name);
            }

            IsConnected = false;
            await Task.Delay(ReconnectPause, clock, stoppingToken);
        }
    }

    // Connects, asks for the news of every stock and stores each article as it comes.
    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        using var client = new AlpacaNewsStreamClient(AlpacaOptions.Create(ProductionProfile.Paper) with { KeyId = credentials.KeyId, SecretKey = credentials.SecretKey });
        await client.ConnectAsync(cancellationToken);
        await client.SubscribeAllNewsAsync(cancellationToken);
        IsConnected = true;
        logger.LogInformation("Listening for live Alpaca news.");
        await foreach (var message in client.ReadMessagesAsync(cancellationToken))
            if (message.TryGetProperty("T", out var kind) && kind.ValueEquals("error")) throw new InvalidOperationException("Alpaca ended the live news.");
            else if (AlpacaMarketNewsReader.ReadLiveArticle(message) is { } article)
                store.Save("alpaca", new([new(article, clock.GetUtcNow())], null, null), isRefill: false, "");
    }
}
