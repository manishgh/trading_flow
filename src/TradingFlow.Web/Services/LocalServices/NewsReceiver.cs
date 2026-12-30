using System.Net.ServerSentEvents;
using System.Text.Json;
using TradingFlow.Data.News;
using TradingFlow.Domain.News;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>
/// Writes the news service's scored articles into this site's news table, which the pages, charts and earnings already read. After a start it
/// asks for the last five days again, so nothing is lost while the site was off; unchanged articles are left alone.
/// </summary>
public sealed class NewsReceiver(string pipe, SqliteNewsFeedRepository repository, HeadlineEarnings earnings, NewsFeedService feed, ILogger<NewsReceiver> logger) : BackgroundService
{
    private static readonly TimeSpan ReconnectPause = TimeSpan.FromSeconds(5);
    // The service writes at least every 30 seconds, so a longer silence is a broken connection.
    private static readonly TimeSpan LongestSilence = TimeSpan.FromMinutes(2);
    private readonly HttpClient http = LocalServicePipe.Connect(pipe);
    private long? lastHandled;
    private bool isReported;

    /// <summary>Receives until the site stops and connects again after every break, continuing after the last handled article.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        feed.ShowServiceUnreachable();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReceiveAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                if (!isReported) logger.LogWarning(error, "The news service cannot be read; stored news stays visible and the connection is tried again.");
                isReported = true;
            }

            feed.ShowServiceUnreachable();
            await Task.Delay(ReconnectPause, stoppingToken);
        }
    }

    /// <summary>Closes the connection.</summary>
    public override void Dispose()
    {
        http.Dispose();
        base.Dispose();
    }

    // Reads one open connection to its end. A message counts as handled only after its articles are stored.
    private async Task ReceiveAsync(CancellationToken stoppingToken)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        silence.CancelAfter(LongestSilence);
        using var answer = await http.AskAsync(new(HttpMethod.Get, "/v1/tradingflow/stream" + (lastHandled is { } last ? $"?after={last}" : "")),
            HttpCompletionOption.ResponseHeadersRead, silence.Token);
        await using var content = await answer.Content.ReadAsStreamAsync(silence.Token);
        var messages = SseParser.Create(content, (_, data) => JsonSerializer.Deserialize<NewsStreamMessage>(data, JsonSerializerOptions.Web)!);
        await foreach (var message in messages.EnumerateAsync(silence.Token))
        {
            silence.CancelAfter(LongestSilence);
            await HandleAsync(message.Data, stoppingToken);
            if (Int64.TryParse(message.EventId, out var sequence)) lastHandled = sequence;
            isReported = false;
        }
    }

    // Takes earnings results out of Alpaca headlines, stores new and changed articles, and shows the service's state. Results come first and
    // for every article sent: applying one twice changes nothing, but after a failure in between an unchanged row would hide it.
    private async Task HandleAsync(NewsStreamMessage message, CancellationToken cancellationToken)
    {
        foreach (var article in message.Articles.Where(article => article.Provider == NewsStories.RealTimeProvider))
            foreach (var symbol in article.Symbols)
                await earnings.ApplyAsync(symbol, article.PublishedAtUtc, article.Headline, cancellationToken);
        var changed = await repository.SaveReceivedAsync(message.Articles, cancellationToken);
        if (changed.Count > 0) logger.LogInformation("Stored {Count} new or changed news item(s) from the news service.", changed.Count);
        if (message.Status is { } status) feed.Show(status);
    }
}
