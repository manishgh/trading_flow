using TradingFlow.Alpaca;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Web.Services.Signals;

/// <summary>
/// Measures once a night what prices did after each bad-news story whose fifth trading day is over. It works day by day and saves after each, so an
/// interruption loses nothing. It sends no order, and no order code reads its results.
/// </summary>
public sealed class NewsPriceMoveWriter(
    INewsPriceMoveStore store, BadNewsReader news, IPreparationCalendar calendar, PaperRuntimeFactory providers, ConfigCatalogService profiles, IStockFunds funds,
    TimeProvider clock, ILogger<NewsPriceMoveWriter> logger) : BackgroundService
{
    // The longest time a flag counts, so older ones were measured long ago.
    private const int DaysBack = 95;
    private DateOnly doneFor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Prices after bad news could not be measured; the next attempt follows in ten minutes.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Measures every story that is due and not saved yet.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
        if (doneFor == today || now < StrategySignalBook.FinalAt(today.AddDays(-1)) || StrategySignalBook.Settings(profiles) is not { } profile) return;
        var since = today.AddDays(-DaysBack);
        var history = await news.ReadHistoryAsync(PreparationCalendarAdapter.Utc(since, TimeOnly.MinValue), cancellationToken);
        var saved = (await store.ReadNewsMovesAsync(since, cancellationToken)).Select(move => (move.Symbol, move.Kind, move.PublishedAtUtc)).ToHashSet();
        var sessions = (await calendar.LoadAsync(since, today, cancellationToken)).Sessions.Where(session => session.TradingDay).OrderBy(session => session.Date).ToArray();
        var due = history.Stories.Where(story => !saved.Contains((story.Symbol, story.Kind, story.PublishedAtUtc)))
            .Select(story => (Story: story, Days: NewsPriceMoves.FindDays(story, sessions, now))).Where(item => item.Days is not null).ToLookup(item => item.Days![0].Date);
        var fundOf = due.Count > 0 ? await funds.ReadAsync(cancellationToken) : _ => StockFunds.Market;
        var added = 0;
        foreach (var day in due.OrderBy(day => day.Key))
        {
            var days = day.First().Days!;
            var stories = day.Select(item => item.Story).ToArray();
            var candles = await LoadAsync(profile, stories.SelectMany(story => new[] { story.Symbol, fundOf(story.Symbol) }).ToHashSet(StringComparer.Ordinal), days, cancellationToken);
            // A day without any candle of the market fund is an incomplete answer and not a day without prices.
            if (!candles.Contains((StockFunds.Market, "5m")))
            {
                // The other days go on; this one is tried again the next night.
                logger.LogWarning("Alpaca returned no candles of {Fund} for {Day}, so {Count} bad-news stories of that day were not measured.", StockFunds.Market, days[0].Date, stories.Length);
                continue;
            }

            added += await store.SaveNewsMovesAsync(stories.Select(story => NewsPriceMoves.Measure(story, history.Rules, days, fundOf(story.Symbol), candles, now)).ToArray(), cancellationToken);
        }

        if (added > 0) logger.LogInformation("Prices after {Count} bad-news stories were saved.", added);
        doneFor = today;
    }

    // The 5-minute candles of the first day and the daily ones of all days, both adjusted for splits and dividends.
    private async Task<ILookup<(string Symbol, string Timeframe), OhlcvBar>> LoadAsync(BacktestRunConfig profile, HashSet<string> symbols, IReadOnlyList<PreparationSession> days, CancellationToken cancellationToken)
    {
        var provider = providers.CreateProvider(profile, "all");
        try
        {
            string[] asked = [.. symbols.Append(StockFunds.Market).Distinct(StringComparer.Ordinal).Select(AlpacaSymbolMapper.ToCanonicalSymbol)];
            var bars = new List<OhlcvBar>();
            await foreach (var bar in provider.GetBarsAsync(asked, ["5m"], days[0].OpenUtc, days[0].CloseUtc, cancellationToken)) bars.Add(bar);
            await foreach (var bar in provider.GetBarsAsync(asked, ["1d"], PreparationCalendarAdapter.Utc(days[0].Date, TimeOnly.MinValue), days[^1].CloseUtc, cancellationToken)) bars.Add(bar);
            // Candles name class shares with a hyphen, the news with a dot.
            return bars.ToLookup(bar => (DeskSources.SameStock(bar.Ticker), bar.Timeframe));
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }
}
