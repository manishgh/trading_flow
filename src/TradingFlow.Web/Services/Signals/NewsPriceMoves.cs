using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.Web.Services.Signals;

/// <summary>Calculates what the price of a stock did after bad news became known, from the first moment it could have been sold in regular trading.</summary>
public static class NewsPriceMoves
{
    /// <summary>Trading days after the first one until the story is measured.</summary>
    public const int LastDay = 5;
    private static readonly TimeSpan Candle = TimeSpan.FromMinutes(5);
    // A rarely traded stock may have no candle exactly an hour later; one much later would not be the price after an hour.
    private static readonly TimeSpan LatestHour = TimeSpan.FromMinutes(75);

    /// <summary>The moment from which a sale because of the news was possible.</summary>
    public static DateTimeOffset KnownAt(BadNewsStory story) => story.IsLive ? story.FlaggedAtUtc : story.PublishedAtUtc;

    /// <summary>The trading days of a story, the first one with a whole candle after the news, or null while the last one is not over.</summary>
    /// <param name="sessions">Trading days only, oldest first.</param>
    public static IReadOnlyList<PreparationSession>? FindDays(BadNewsStory story, IReadOnlyList<PreparationSession> sessions, DateTimeOffset now)
    {
        var days = sessions.SkipWhile(session => session.CloseUtc - Candle < KnownAt(story)).Take(LastDay + 1).ToArray();
        return days.Length > LastDay && StrategySignalBook.FinalAt(days[LastDay].Date) <= now ? days : null;
    }

    /// <summary>Measures one story. A price that is not known stays null, also for the fund.</summary>
    /// <param name="candles">Candles by stock or fund: 5-minute ones of the first day and daily ones of all days, adjusted alike.</param>
    public static NewsPriceMove Measure(BadNewsStory story, string rules, IReadOnlyList<PreparationSession> days, string fund, ILookup<(string Symbol, string Timeframe), OhlcvBar> candles, DateTimeOffset now)
    {
        var known = KnownAt(story);
        var stock = Regular(story.Symbol);
        var start = stock.FirstOrDefault(bar => bar.Timestamp >= known);
        var move = new NewsPriceMove(story.Symbol, story.Kind, story.IsLive, story.Headline, story.PublishedAtUtc, known, rules, start?.Timestamp, start?.Open, null, null, null, fund, null, null, null, now);
        if (start is not { Open: > 0m }) return move;
        var hour = AfterAnHour(stock, start.Timestamp);
        // The fund is measured between the same candles as the stock, or not at all.
        var fundCandles = Regular(fund).ToDictionary(bar => bar.Timestamp);
        var fundStart = fundCandles.GetValueOrDefault(start.Timestamp)?.Open;
        return move with
        {
            Hour = Change(start.Open, hour?.Open), Day = Change(start.Open, Close(story.Symbol, 1)), FiveDays = Change(start.Open, Close(story.Symbol, LastDay)),
            FundHour = Change(fundStart, hour is null ? null : fundCandles.GetValueOrDefault(hour.Timestamp)?.Open), FundDay = Change(fundStart, Close(fund, 1)), FundFiveDays = Change(fundStart, Close(fund, LastDay))
        };

        OhlcvBar[] Regular(string symbol) => candles[(symbol, "5m")].Where(bar => bar.Timestamp >= days[0].OpenUtc && bar.Timestamp < days[0].CloseUtc).OrderBy(bar => bar.Timestamp).ToArray();

        decimal? Close(string symbol, int day) => candles[(symbol, "1d")].FirstOrDefault(bar => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, PreparationCalendarAdapter.Exchange).DateTime) == days[day].Date)?.Close;
    }

    // The first candle an hour later on the same day.
    private static OhlcvBar? AfterAnHour(IEnumerable<OhlcvBar> bars, DateTimeOffset start) =>
        bars.FirstOrDefault(bar => bar.Timestamp >= start.AddHours(1)) is { } found && found.Timestamp <= start + LatestHour ? found : null;

    private static decimal? Change(decimal? from, decimal? to) => from is > 0m && to is not null ? Decimal.Round((to.Value / from.Value - 1m) * 100m, 4) : null;
}
