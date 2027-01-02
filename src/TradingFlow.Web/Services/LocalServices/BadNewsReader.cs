using System.Collections.Concurrent;
using System.Text.Json;
using TradingFlow.Domain.News;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>
/// Asks the news service for the bad news of the stocks on the desk and the candle service for the prices since. It is used by the page's
/// request only; no order code knows it. Without the news service switched on it answers with nothing.
/// </summary>
public sealed class BadNewsReader(string newsPipe, string candlePipe, bool isOn, TimeProvider clock, ILogger<BadNewsReader> logger) : IDisposable
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeSpan Open = new(9, 30, 0);
    private static readonly TimeSpan Close = new(16, 0, 0);
    private readonly HttpClient news = LocalServicePipe.Connect(newsPipe);
    private readonly HttpClient candles = LocalServicePipe.Connect(candlePipe);
    // The first price after a piece of news is asked for once an hour, because a split or dividend changes it.
    private readonly ConcurrentDictionary<(string Symbol, DateTimeOffset KnownAt, long Hour), decimal> firstPrices = new();
    private string? lastProblem;

    /// <summary>The bad news that still counts for some stocks; a service that does not answer is a problem in the answer, never an empty list.</summary>
    public Task<BadNewsAnswer> ReadStoriesAsync(IReadOnlyCollection<string> tickers, CancellationToken cancellationToken) => AskAsync(tickers, cancellationToken);

    /// <summary>Every story published since a moment, for measuring prices. A service that does not answer is an error here, because the measurement is tried again.</summary>
    public async Task<BadNewsHistory> ReadHistoryAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        using var response = await news.AskAsync(new(HttpMethod.Get, $"/v1/bad-news/history?since={Uri.EscapeDataString(since.UtcDateTime.ToString("O"))}"), HttpCompletionOption.ResponseContentRead, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<BadNewsHistory>(JsonSerializerOptions.Web, cancellationToken))!;
    }

    /// <summary>The good news that still counts, of the kinds whose rules were checked; a service that does not answer is a problem in the answer.</summary>
    public async Task<GoodNewsAnswer> ReadGoodNewsAsync(IReadOnlyCollection<string> tickers, CancellationToken cancellationToken) =>
        await TryAskAsync<GoodNewsAnswer>("/v1/good-news?symbols=", tickers, cancellationToken) ?? new([], [], "The news service does not answer, so good news about stocks you are short is not checked at the moment.");

    /// <summary>The good news of every kind of the last three months about one stock, also of kinds that were not checked by hand; NotShown names those. A service that is off or does not answer is a problem in the answer.</summary>
    public async Task<GoodNewsAnswer> ReadEveryGoodNewsAsync(string ticker, CancellationToken cancellationToken) => !isOn ? new([], [], "The news service is switched off, so no good news is shown.")
        : await TryAskAsync<GoodNewsAnswer>("/v1/good-news?everyKind=true&symbols=", [ticker], cancellationToken) ?? new([], [], "The news service does not answer, so no good news is shown at the moment.");

    /// <summary>The sentence of an article that speaks most clearly against its stock, or null when none does. An error means that it is not known yet.</summary>
    public async Task<string?> ReadWorstSentenceAsync(long article, CancellationToken cancellationToken)
    {
        using var response = await news.AskAsync(new(HttpMethod.Get, $"/v1/articles/{article}/worst-sentence"), HttpCompletionOption.ResponseContentRead, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<ArticleSentence>(JsonSerializerOptions.Web, cancellationToken))?.Sentence;
    }

    /// <summary>The newest clearly good or bad headline about each stock; a service that does not answer is a problem in the answer.</summary>
    public async Task<StockHeadlineAnswer> ReadHeadlinesAsync(IReadOnlyCollection<string> tickers, CancellationToken cancellationToken) =>
        await TryAskAsync<StockHeadlineAnswer>("/v1/headlines?stocks=", tickers, cancellationToken) ?? new([], "The news service does not answer, so good news about stocks you are short is not checked at the moment.");

    /// <summary>What to show for each asked stock; a stock without anything to say is left out.</summary>
    public async Task<IReadOnlyList<StockBadNewsView>> ReadAsync(IReadOnlyCollection<string> tickers, IReadOnlySet<string> held, CancellationToken cancellationToken)
    {
        if (!isOn) return [];
        var answer = await AskAsync(tickers, cancellationToken);
        // All at once, so a candle service that hangs delays the page by one time limit only.
        var priced = answer.Stories.Where(story => story is { IsSerious: true, IsLive: true } && held.Contains(story.Symbol)).ToArray();
        var prices = priced.Zip(await Task.WhenAll(priced.Select(story => ReadPricesAsync(story, cancellationToken)))).ToDictionary();
        return tickers.Select(ticker => BadNewsPresenter.Present(ticker, held.Contains(ticker), answer, prices, clock.GetUtcNow()))
            .Where(view => view.Lines.Count > 0).ToArray();
    }

    /// <summary>Closes both connections.</summary>
    public void Dispose()
    {
        news.Dispose();
        candles.Dispose();
    }

    // A service that does not answer becomes a problem the page shows, never an empty list that looks like good news.
    private async Task<BadNewsAnswer> AskAsync(IReadOnlyCollection<string> tickers, CancellationToken cancellationToken) =>
        await TryAskAsync<BadNewsAnswer>("/v1/bad-news?symbols=", tickers, cancellationToken) ?? new([], [], "The news service does not answer, so bad news is not checked at the moment.");

    // Asks the news service about some stocks; null when it does not answer.
    private async Task<T?> TryAskAsync<T>(string address, IReadOnlyCollection<string> tickers, CancellationToken cancellationToken) where T : class
    {
        try
        {
            using var response = await news.AskAsync(new(HttpMethod.Get, address + Uri.EscapeDataString(String.Join(',', tickers))),
                HttpCompletionOption.ResponseContentRead, cancellationToken);
            lastProblem = null;
            return await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            if (lastProblem != error.Message) logger.LogWarning(error, "The news service could not be asked about the stocks on the desk.");
            lastProblem = error.Message;
            return null;
        }
    }

    // The price at the first regular trading after the news was known, and the latest one. Unknown prices stay null.
    private async Task<PriceSinceNews> ReadPricesAsync(BadNewsStory story, CancellationToken cancellationToken)
    {
        try
        {
            var latest = (await ReadCandlesAsync(story.Symbol, "1m", 1, cancellationToken)).LastOrDefault();
            if (latest is null) return new(null, null);
            var key = (story.Symbol, story.FlaggedAtUtc, clock.GetUtcNow().ToUnixTimeSeconds() / 3600);
            if (!firstPrices.TryGetValue(key, out var first))
            {
                var minutes = (clock.GetUtcNow() - story.FlaggedAtUtc).TotalMinutes;
                var since = await ReadCandlesAsync(story.Symbol, "5m", (int)(minutes / 5) + 2, cancellationToken);
                // Without a candle from before the news the first one after it may be missing too.
                if (since.Count == 0 || since[0].Start >= story.FlaggedAtUtc) return new(null, null);
                if (since.FirstOrDefault(candle => candle.Start >= story.FlaggedAtUtc && IsRegular(candle.Start)) is not { } found) return new(null, latest.Close);
                firstPrices[key] = first = found.Open;
            }

            return new(first, latest.Close);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(error, "The price of {Symbol} since its bad news could not be read.", story.Symbol);
            return new(null, null);
        }
    }

    /// <summary>The candle service's newest candles of one stock, adjusted for splits and dividends, oldest first; none while it is behind, because an old price must not look current.</summary>
    internal async Task<IReadOnlyList<PriceCandle>> ReadCandlesAsync(string symbol, string timeframe, int count, CancellationToken cancellationToken)
    {
        using var response = await candles.AskAsync(new(HttpMethod.Get, $"/v1/bars/latest?symbols={Uri.EscapeDataString(symbol)}&timeframe={timeframe}&count={count}&adjustment=all"),
            HttpCompletionOption.ResponseContentRead, cancellationToken);
        using var content = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var stock = content.RootElement.GetProperty("stocks").EnumerateObject().Single().Value;
        return stock.GetProperty("late").GetBoolean() ? [] : stock.GetProperty("bars").Deserialize<PriceCandle[]>(JsonSerializerOptions.Web)!;
    }

    // Whether a sale would have been possible in the regular session; on a half day the last three hours count too.
    private static bool IsRegular(DateTimeOffset start) => TimeZoneInfo.ConvertTime(start, NewYork) is { TimeOfDay: var time } && time >= Open && time < Close;
}
