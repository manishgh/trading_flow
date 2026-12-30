using System.Net;
using TradingFlow.Alpaca;

namespace TradingFlow.NewsService;

/// <summary>What the extra care for listed stocks achieved.</summary>
public sealed record ListedStockState(int Stocks, int WaitingForHistory, int Refused, DateTimeOffset? LastCheckUtc, int MissedArticles);

/// <summary>
/// Extra care for the stocks that programs named: a new one gets its Alpaca news of the last 60 trading days, and once an hour all of them are
/// asked for again by name, to find articles the general reading missed. The general reading already covers every stock, so a stock that
/// leaves a list and comes back needs no second history.
/// </summary>
public sealed class ListedStockNews(
    AlpacaMarketNewsReader reader, ArticleStore store, NewsCollector collector, TimeProvider clock, ILogger<ListedStockNews> logger) : BackgroundService
{
    // 60 trading days and the holidays between them.
    private static readonly TimeSpan History = TimeSpan.FromDays(90);
    private static readonly TimeSpan CheckedPeriod = TimeSpan.FromDays(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RefusalLasts = TimeSpan.FromDays(1);
    // The general reading gets this long before an article counts as missed.
    private static readonly TimeSpan GeneralReadingTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(1);
    private const int StocksPerRequest = 50;
    private const string Source = "alpaca";
    private DateTimeOffset? lastCheck;
    private int missed;

    /// <summary>The present state for the health page.</summary>
    public ListedStockState Read()
    {
        var stocks = store.ListedStocks();
        return new(stocks.Count, stocks.Count(stock => !stock.HasHistory), stocks.Count(stock => stock.Problem is not null), lastCheck, missed);
    }

    /// <summary>Looks for new listed stocks every few seconds until the service stops.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pause = Pause;
            try
            {
                if (collector.StoreReady && reader.IsConfigured) await UpdateAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                pause = PauseAfterFailure;
                logger.LogWarning("News of the listed stocks could not be read: {Problem} Error={ErrorType}", NewsSourceRules.DescribeFailure(error), error.GetType().Name);
            }

            await Task.Delay(pause, clock, stoppingToken);
        }
    }

    /// <summary>Reads the history of new stocks and, when an hour has passed, checks all of them.</summary>
    internal async Task UpdateAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        foreach (var stock in store.ListedStocks().Where(stock => !stock.HasHistory || (stock.Problem is not null && now - stock.ReadAtUtc > RefusalLasts)))
            await ReadHistoryAsync(stock.Symbol, now, cancellationToken);
        if (now - lastCheck < CheckInterval) return;
        await CheckAsync(now, cancellationToken);
    }

    // Asks for the last day of every listed stock by name and counts what was not stored yet. A group Alpaca refuses, for example for a
    // renamed stock, does not stop the others; the next hour asks for the same day again.
    private async Task CheckAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var added = 0;
        foreach (var stocks in store.ListedStocks().Where(stock => stock is { HasHistory: true, Problem: null }).Select(stock => stock.Symbol).Chunk(StocksPerRequest))
            try
            {
                added += await ReadAsync(stocks, now - CheckedPeriod, now - GeneralReadingTime, cancellationToken);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                logger.LogWarning("Alpaca refused the hourly check of {Symbols}.", String.Join(",", stocks));
            }
        lastCheck = now;
        missed += added;
        if (added > 0) logger.LogWarning("The hourly check found {Added} article version(s) that the general reading had missed.", added);
    }

    // Reads one stock's older news. A name Alpaca does not know is noted and tried again a day later, so it cannot hold up the others.
    private async Task ReadHistoryAsync(string symbol, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var added = await ReadAsync([symbol], now - History, now - GeneralReadingTime, cancellationToken);
            store.SaveHistoryRead(symbol, now, null);
            logger.LogInformation("Stored {Added} older article version(s) for {Symbol}.", added, symbol);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            store.SaveHistoryRead(symbol, now, NewsSourceRules.DescribeFailure(error));
            logger.LogWarning("Alpaca does not accept the stock {Symbol} for news.", symbol);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
        {
            logger.LogWarning("The older news of {Symbol} could not be read; it is tried again. {Problem}", symbol, NewsSourceRules.DescribeFailure(error));
        }
    }

    // Stores every page as refilled news. It proves nothing about other stocks, so no covered period is recorded.
    private async Task<int> ReadAsync(string[] symbols, DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var added = 0;
        string? pageToken = null;
        do
        {
            var page = await reader.ReadPageAsync(from, until, pageToken, cancellationToken, symbols);
            added += store.Save(Source, new(page.Articles.Select(article => new ReceivedArticle(article, page.ReceivedAtUtc)).ToArray(), null, null), isRefill: true, "");
            pageToken = page.NextPageToken;
        } while (pageToken is not null);

        return added;
    }
}
