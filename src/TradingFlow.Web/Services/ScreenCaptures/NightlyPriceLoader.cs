using TradingFlow.Application.Preparation;
using TradingFlow.Domain.ScreenCaptures;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Services.ScreenCaptures;

/// <summary>
/// Loads completed daily Alpaca prices for every stock in the saved Finviz lists, the operator's stock groups and the desk's short list.
/// It starts after the nightly lists are due and runs again after a restart, because loaded prices live in memory.
/// It creates no candidates and places no orders.
/// </summary>
public sealed class NightlyPriceLoader(DeskSources desk, IDailyObservationService daily, DailyObservationOptions options,
    IPreparationCalendar calendar, TimeProvider clock, ILogger<NightlyPriceLoader> logger) : BackgroundService
{
    private (int Ready, int Total)? lastReported;

    // Check once a minute. Stocks whose prices are already loaded cost no request.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The nightly price load could not finish this pass; it retries in a minute.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Requests prices for every listed stock and logs how many are loaded whenever that number changes.</summary>
    internal async Task RunOnceAsync(CancellationToken token)
    {
        if (await IsWaitingForTonightAsync(token))
            return;
        var saved = await desk.ReadSavedScreensAsync(token);
        var symbols = DeskSources.Merge(await desk.FollowedListsAsync(token)).Select(member => member.Symbol)
            .Union(saved.Symbols, StringComparer.Ordinal).Union(await desk.ShortListStocksAsync(token), StringComparer.Ordinal).ToArray();
        if (symbols.Length > options.CachedSymbols)
            logger.LogWarning("Prices are loaded for {Limit} of {Total} listed stocks; the rest load when they are opened on the desk.",
                options.CachedSymbols, symbols.Length);
        foreach (var symbol in symbols.Take(options.CachedSymbols))
            await daily.GetAsync(symbol, token);

        var readiness = daily.Summarize(symbols);
        if (lastReported == (readiness.Ready, readiness.Total))
            return;
        lastReported = (readiness.Ready, readiness.Total);
        logger.LogInformation("Nightly prices loaded for {Ready} of {Total} listed stocks.", readiness.Ready, readiness.Total);
    }

    // Between the close and the nightly read the list is about to change, so loading waits for the new one.
    private async Task<bool> IsWaitingForTonightAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
        var session = (await calendar.LoadAsync(today, today, token)).Sessions.Single();
        return session.TradingDay && now >= session.CloseUtc && now < session.CloseUtc + FinvizPlannedSlot.DelayAfterClose;
    }
}
