using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.Signals;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.Web.Pages;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>What prices did after bad news: from which candle it is measured, when it is due, and how it is saved and grouped.</summary>
public sealed class NewsPriceMoveTests : IDisposable
{
    private const string Fund = "XLK";
    // Monday 7 December 2026, 09:30 in New York.
    private static readonly DateTimeOffset Open = new(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Open.AddDays(20);
    private static readonly IReadOnlyList<PreparationSession> Sessions = [.. new[] { 0, 1, 2, 3, 4, 7, 8, 9 }.Select(day =>
        new PreparationSession(new DateOnly(2026, 12, 7).AddDays(day), true, Open.AddDays(day), Open.AddDays(day).AddHours(6.5)))];
    private readonly string folder = Directory.CreateTempSubdirectory("news-moves-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(folder, true);
    }

    [Theory]
    [InlineData(-600, 0)]
    [InlineData(100, 0)]
    [InlineData(385, 0)]
    [InlineData(386, 1)]
    public void TheFirstDay_IsTheOneWithAWholeCandleAfterTheNews(int minutesAfterOpen, int firstDay) =>
        Assert.Equal(Sessions[firstDay].Date, NewsPriceMoves.FindDays(Story(minutesAfterOpen), Sessions, Later)![0].Date);

    [Fact]
    public void AStoryIsDue_OnlyAfterItsFifthTradingDayIsFinal()
    {
        var final = StrategySignalBook.FinalAt(Sessions[5].Date);
        Assert.Null(NewsPriceMoves.FindDays(Story(10), Sessions, final.AddMinutes(-1)));
        Assert.Equal(6, NewsPriceMoves.FindDays(Story(10), Sessions, final)!.Count);
    }

    [Fact]
    public void TheMove_StartsAtTheFirstCandleAfterTheNews_BesideTheFundOfTheSameCandles()
    {
        // The candle that was already running when the news came is not used.
        var move = Measure(Story(12), Minute("AAA", 10, 100m), Minute("AAA", 15, 90m), Minute("AAA", 75, 81m), Minute(Fund, 15, 200m), Minute(Fund, 75, 202m),
            Daily("AAA", 1, 99m), Daily("AAA", 7, 45m), Daily(Fund, 1, 198m), Daily(Fund, 7, 220m));
        Assert.Equal((Open.AddMinutes(15), 90m), (move.StartAtUtc!.Value, move.StartPrice!.Value));
        Assert.Equal((-10m, 10m, -50m), (move.Hour, move.Day, move.FiveDays));
        Assert.Equal((1m, -1m, 10m), (move.FundHour, move.FundDay, move.FundFiveDays));
    }

    [Fact]
    public void APriceThatIsNotKnown_StaysEmpty()
    {
        // The market closes 30 minutes after the news, and the fund has no candle at that time.
        var late = Measure(Story(360), Minute("AAA", 360, 100m), Minute("AAA", 385, 90m), Daily("AAA", 1, 80m));
        Assert.Equal((null, -20m, null), (late.Hour, late.Day, late.FiveDays));
        Assert.Null(late.FundDay);
        // A stock that did not trade that day.
        var silent = Measure(Story(10), Daily("AAA", 1, 80m));
        Assert.Null(silent.StartPrice);
        Assert.Null(silent.Day);
    }

    [Fact]
    public void OlderNews_CountsFromItsPublication_AndLiveNewsFromItsFlag()
    {
        var story = Story(10);
        Assert.Equal(story.FlaggedAtUtc, NewsPriceMoves.KnownAt(story));
        Assert.Equal(story.PublishedAtUtc, NewsPriceMoves.KnownAt(story with { IsLive = false }));
    }

    [Fact]
    public async Task AStoryIsSavedOnce_AndReadBackUnchanged()
    {
        using var store = new SqliteStrategySignalStore(Path.Combine(folder, "record.db"));
        var move = Measure(Story(12), Minute("AAA", 15, 90m), Minute("AAA", 75, 81m), Daily("AAA", 1, 99m));
        Assert.Equal(1, await store.SaveNewsMovesAsync([move], default));
        Assert.Equal(0, await store.SaveNewsMovesAsync([move with { Hour = 5m }], default));
        Assert.Equal(move, Assert.Single(await store.ReadNewsMovesAsync(new(2026, 12, 7), default)));
        Assert.Empty(await store.ReadNewsMovesAsync(new(2026, 12, 8), default));
    }

    [Fact]
    public void ThePage_KeepsMonthsKindsAndLiveNewsApart_AndShowsTheMiddleValue()
    {
        var move = Measure(Story(12), Minute("AAA", 15, 100m)) with { FundDay = 1m };
        var months = NewsRecordModel.Group([move with { Day = -1m }, move with { Day = -3m }, move with { Day = 50m }, move, move with { Day = 9m, IsLive = false },
            move with { Day = 9m, Kind = BadNewsKind.ShareSale }, move with { Day = 9m, KnownAtUtc = Open.AddDays(-30) }]);
        Assert.Equal(4, months.Count);
        Assert.Equal((4, new MiddleMove(3, -1m, -2m, 2)), (months[0].Moves.Count, months[0].Day));
        Assert.Equal(new DateOnly(2026, 11, 1), months[^1].Month);
    }

    // A story published two minutes before it was flagged, so many minutes after the open of the first day.
    private static BadNewsStory Story(int minutes) => new("AAA", BadNewsKind.GuidanceCut, true, "AAA cuts its outlook", "Benzinga", Open.AddMinutes(minutes - 2), Open.AddMinutes(minutes - 1),
        Open.AddMinutes(minutes), true, 1, new DateOnly(2026, 12, 31));

    private static NewsPriceMove Measure(BadNewsStory story, params OhlcvBar[] bars) =>
        NewsPriceMoves.Measure(story, "rules", NewsPriceMoves.FindDays(story, Sessions, Later)!, Fund, bars.ToLookup(bar => (bar.Ticker, bar.Timeframe)), Later);

    private static OhlcvBar Minute(string symbol, int minutes, decimal open) => new(symbol, Open.AddMinutes(minutes), "5m", open, open, open, open, 1m);

    // Daily candles start at midnight in New York.
    private static OhlcvBar Daily(string symbol, int day, decimal close) => new(symbol, Open.AddHours(-9.5).AddDays(day), "1d", close, close, close, close, 1m);
}
