using System.Text.Json;
using TradingFlow.Contracts.V1;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>
/// Asks the candle service and the news service how they are doing, for the System page and the phone. It only reads. A service that does not
/// answer is shown as such and never delays the page by more than ten seconds; reading the news file for the first time can take several.
/// </summary>
public sealed class LocalServiceStatusReader(
    string newsPipe, string candlePipe, BeforeOpenSwitch isOn, TimeProvider clock, ILogger<LocalServiceStatusReader> logger) : IDisposable
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions CandleFormat = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient news = LocalServicePipe.Connect(newsPipe);
    private readonly HttpClient candles = LocalServicePipe.Connect(candlePipe);

    /// <summary>Both services, asked at the same time: candles first, then news.</summary>
    public async Task<IReadOnlyList<LocalServiceStatus>> ReadAsync(CancellationToken cancellationToken) => await Task.WhenAll(
        ReadAsync<CandleHealth>("Candle service", isOn.Candles, candles, CandleFormat, Describe, cancellationToken),
        ReadAsync<NewsHealth>("News service", isOn.News, news, JsonSerializerOptions.Web, Describe, cancellationToken));

    /// <summary>Closes both connections.</summary>
    public void Dispose()
    {
        news.Dispose();
        candles.Dispose();
    }

    // Asks one service for its health and puts the answer, or its absence, into words.
    private async Task<LocalServiceStatus> ReadAsync<T>(string name, bool isUsed, HttpClient service, JsonSerializerOptions format,
        Func<T, (string State, string Detail)> describe, CancellationToken cancellationToken)
    {
        if (!isUsed) return new(name, "Off", "This site does not use it.", clock.GetUtcNow());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(LongestWait);
        try
        {
            using var response = await service.AskAsync(new(HttpMethod.Get, "/v1/health"), HttpCompletionOption.ResponseContentRead, deadline.Token);
            var (state, detail) = describe((await response.Content.ReadFromJsonAsync<T>(format, deadline.Token))!);
            return new(name, state, detail, clock.GetUtcNow());
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "The state of the {Service} could not be read.", name);
            var isSlow = deadline.IsCancellationRequested || error is TaskCanceledException;
            return new(name, "Not answering", isSlow ? "It runs, but did not answer within ten seconds." : "It is not running or refused to answer.", clock.GetUtcNow());
        }
    }

    // The number of stocks, how far their candles reach and what is wrong.
    private static (string State, string Detail) Describe(CandleHealth health)
    {
        var collection = health.Collection;
        string?[] problems =
        [
            Count(collection?.Late, "behind"), Count(collection?.NotAccepted, "not collected"),
            collection?.Problem, collection?.DailyProblem, collection?.IndicatorProblem,
            .. health.Sources.Where(source => source.Value.State == "failed").Select(source => $"candle files {source.Key} cannot be read")
        ];
        var isUnexplained = StateOf(health.Status) == "Needs attention" && problems.All(problem => problem is null);
        string?[] parts =
        [
            collection is null ? "It collects no new candles" : $"{collection.Stocks} stocks",
            collection?.NewestCandleUtc is { } newest ? $"newest candle {Time(newest)}" : null,
            Count(collection?.Loading, "still loading"), .. problems,
            isUnexplained ? "the candle data folder or the exchange calendar is not available" : null
        ];
        return (StateOf(health.Status), Joined(parts));
    }

    // The newest article, the live connection and everything that is missing. The service's own state covers only whether its sources were read,
    // so a failed check for bad news and news that is too old count here as well.
    private static (string State, string Detail) Describe(NewsHealth health)
    {
        var unread = health.Sources.Where(source => source.State != "ok").ToArray();
        var missing = health.Gaps.Where(gap => gap.UntilUtc == health.CheckedAtUtc && unread.All(source => source.Source != gap.Source))
            .Select(gap => $"{gap.Source}: no complete news since {Time(gap.FromUtc)}").ToArray();
        string?[] problems =
        [
            .. missing, health.ScoringProblem, health.BadNewsProblem,
            .. unread.Select(source => $"{source.Source}: {source.Problem ?? (source.State == "starting" ? "not read yet" : "only partly read")}")
        ];
        string?[] parts =
        [
            health.Stored.Count > 0 ? $"Newest article {Time(health.Stored.Max(provider => provider.NewestReceivedUtc))}"
                : health.Status is "ok" or "attention" ? "No articles yet" : health.Status,
            health.IsLiveConnected ? "live news connected" : "live news not connected", .. problems
        ];
        return (problems.Any(problem => problem is not null) ? StateOf("attention") : StateOf(health.Status), Joined(parts));
    }

    // The services say ok, preparing or what is wrong.
    private static string StateOf(string status) => status switch { "ok" => "Running", "preparing" => "Preparing", _ => "Needs attention" };

    // Nothing for zero, so a healthy service stays a short line.
    private static string? Count(int? stocks, string what) => stocks > 0 ? $"{stocks} {(stocks == 1 ? "stock" : "stocks")} {what}" : null;

    private static string Time(DateTimeOffset? time) => time is null ? "unknown" : $"{time.Value.UtcDateTime:yyyy-MM-dd HH:mm} UTC";

    private static string Joined(IEnumerable<string?> parts) => String.Join(" · ", parts.Where(part => !String.IsNullOrWhiteSpace(part)));

    private sealed record CandleHealth(string Status, IReadOnlyDictionary<string, CandleSource> Sources, CandleCollection? Collection);

    private sealed record CandleSource(string State);

    private sealed record CandleCollection(
        int Stocks, int Loading, int Late, int NotAccepted, DateTimeOffset? NewestCandleUtc, string? Problem, string? DailyProblem, string? IndicatorProblem);

    private sealed record NewsHealth(
        string Status, DateTimeOffset CheckedAtUtc, IReadOnlyList<NewsSource> Sources, IReadOnlyList<NewsProvider> Stored, IReadOnlyList<MissingNews> Gaps,
        bool IsLiveConnected, string? ScoringProblem, string? BadNewsProblem);

    private sealed record MissingNews(string Source, DateTimeOffset FromUtc, DateTimeOffset UntilUtc);

    private sealed record NewsSource(string Source, string State, string? Problem);

    private sealed record NewsProvider(DateTimeOffset? NewestReceivedUtc);
}
