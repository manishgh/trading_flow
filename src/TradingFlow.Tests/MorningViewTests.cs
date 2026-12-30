using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Tests;

/// <summary>The words and the order of the desk's view before the open.</summary>
public sealed class MorningViewTests
{
    private static readonly DateTimeOffset Open = new(2026, 12, 29, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LastClose = new(2026, 12, 28, 21, 0, 0, TimeSpan.Zero);

    [Theory]
    // News of the 24th moved the price from 100 to 110. Half of that move is 105; yesterday's volume was above or below normal.
    [InlineData(107, 2_000, "2 days old, still moving")]
    [InlineData(104, 2_000, "2 days old, no longer moving")]
    [InlineData(107, 900, "2 days old, no longer moving")]
    [InlineData(null, 2_000, "2 days old")]
    public void OlderNews_CountsAsMoving_OnlyWithHalfOfItsMoveAndMuchVolume(int? price, long lastVolume, string expected) =>
        Assert.Equal(expected, Row(Early(lastVolume), News(LastClose.AddDays(-4).AddHours(-8), 0.8m), price, 0.01m).News?.When);

    [Fact]
    public void BadNewsAfterWhichThePriceRose_IsNotCalledMoving() =>
        Assert.Equal("2 days old, price moved the other way", Row(Early(), News(LastClose.AddDays(-4).AddHours(-8), -0.8m), 107, -0.01m).News?.When);

    [Fact]
    public void AQuoteFromBeforeTheLastClose_IsNoMove()
    {
        Assert.Equal(new MorningPrice(null, null), Compare(LastClose.AddSeconds(-1)));
        Assert.Equal(new MorningPrice(110m, 0.1m), Compare(LastClose.AddHours(12)));
        Assert.Equal(new MorningPrice(null, null), MorningPresenter.Compare(default, (100m, LastClose)));

        // A last trade from before the close is known, but the stock has not moved since.
        var trade = LastClose.AddSeconds(-1);
        Assert.Equal(new MorningPrice(110m, null, trade), MorningPresenter.Compare(new(110m, trade, true), (100m, LastClose)));
        Assert.Equal(new MorningPrice(110m, 0.1m, trade.AddHours(12)), MorningPresenter.Compare(new(110m, trade.AddHours(12), true), (100m, LastClose)));

        static MorningPrice Compare(DateTimeOffset time) => MorningPresenter.Compare(new(110m, time), (100m, LastClose));
    }

    [Fact]
    public void NewsSinceTheLastClose_IsNew_AndNewsOlderThanThreeTradingDaysIsLeftOut()
    {
        Assert.Equal(("since the last close", "bad"), Row(Early(), News(LastClose, -0.8m), 107, -0.01m).News is { } news ? (news.When, news.Tone) : default);
        Assert.Equal("1 day old", Row(Early() with { NormalDayVolume = null }, News(LastClose.AddMinutes(-1), -0.8m), 107, -0.01m).News?.When);
        Assert.Null(Row(Early(), News(LastClose.AddDays(-7), 0.8m), 107, 0.01m).News);
    }

    [Fact]
    public void MissingValues_AreNamed_AndNeverShownAsZero()
    {
        var unknown = Row(null, null, null, null);
        Assert.Equal(("—", null, null), (unknown.Volume, unknown.News, unknown.Place));
        Assert.Contains("not known", unknown.VolumeDetail);
        Assert.Equal(("No clear news", "News unknown"), (unknown.NoNews, MorningPresenter.Present(null, Open, null, false, new(null, null), null).NoNews));
        var yesterday = Row(Early() with { ReadUntilUtc = LastClose.AddHours(4), Volume = 0 }, null, 107, 0.01m);
        Assert.Equal(("—", "No minutes of this day have been read yet."), (yesterday.Volume, yesterday.VolumeDetail));
        Assert.Equal("—", Row(Early() with { NormalVolume = 0 }, null, 107, 0.01m).Volume);
        Assert.Contains("no earlier day", Row(Early() with { NormalVolume = null, Sessions = 0 }, null, 107, 0.01m).VolumeDetail);
        Assert.Equal("400 shares from 04:00 until 08:30 New York. Normal by this time is 200, the average of the last 20 trading days.", Row(Early(), null, 107, 0.01m).VolumeDetail);
    }

    [Fact]
    public void StocksThatMoveWithTheirNews_ComeFirst_ThenThoseWithTheMostVolume()
    {
        var withNews = Row(Early() with { Volume = 10 }, News(LastClose, -0.8m), 107, -0.02m).Place;
        var againstNews = Row(Early() with { Volume = 600 }, News(LastClose, 0.8m), 107, -0.02m).Place;
        var busy = Row(Early() with { Volume = 900_000_000 }, null, 107, 0.05m).Place;
        Assert.True(withNews > busy && busy > againstNews && againstNews == 3m);
        // News that no longer moves the price, or has no known effect, does not lead; shares where none are usual lead the rest.
        var fadedNews = Row(Early(900) with { Volume = 10 }, News(LastClose.AddDays(-4).AddHours(-8), 0.8m), 107, 0.02m);
        Assert.Equal(("2 days old, no longer moving", 0.05m), (fadedNews.News?.When, fadedNews.Place));
        var unusual = Row(Early() with { NormalVolume = 0, Volume = 500_000 }, null, 107, 0.02m);
        Assert.True(unusual.Volume == "—" && unusual.Place >= busy && unusual.Place < withNews);
        Assert.Equal(0m, Row(Early() with { NormalVolume = 0, Volume = 9 }, null, 107, 0.02m).Place);
    }

    [Theory]
    [InlineData("2026-12-29T13:32:00Z", "2026-12-29T14:30:00Z", "New York opens at 09:30, 15:30 in Berlin, in 58 min.")]
    // New York changes its clocks two weeks before Berlin.
    [InlineData("2027-03-16T11:30:00Z", "2027-03-16T13:30:00Z", "New York opens at 09:30, 14:30 in Berlin, in 2 h 0 min.")]
    [InlineData("2026-12-29T14:30:00Z", "2026-12-29T14:30:00Z", "The market opened at 15:30 in Berlin.")]
    public void TheLineAboveTheList_NamesTheRealOpen(string now, string open, string expected)
    {
        var line = MorningPresenter.DescribeList(new(new(2026, 12, 29), DateTimeOffset.Parse(open), new Dictionary<string, StockBeforeOpen?> { ["MU"] = Early() }), [], DateTimeOffset.Parse(now));
        Assert.StartsWith(expected, line.Detail);
        Assert.Equal("muted", line.Tone);
    }

    [Fact]
    public void TheLineAboveTheList_SaysWhatIsMissing()
    {
        var line = MorningPresenter.DescribeList(new(new(2026, 12, 29), Open, new Dictionary<string, StockBeforeOpen?> { ["MU"] = null, ["TSLA"] = Early() with { IsLate = true } }), ["No news."], Open.AddHours(-1));
        Assert.Equal("warn", line.Tone);
        Assert.EndsWith("No candles yet for 1 stock: still being loaded, or on no list that is collected. The volume of 1 stock is not up to date. No news.", line.Detail);
        Assert.Equal(("warn", "The candle service is off."), MorningPresenter.DescribeList(null, ["The candle service is off."], Open) is var off ? (off.Tone, off.Detail) : default);
    }

    [Fact]
    public void AnOrder_IsKeptOnly_WhenBothServicesAndHalfOfThePricesWereRead()
    {
        var all = new BeforeOpenAnswer(new(2026, 12, 29), Open, new Dictionary<string, StockBeforeOpen?> { ["MU"] = Early(), ["TSLA"] = null });
        var headlines = new Dictionary<string, StockHeadline>();
        MorningPrice moved = new(107, 0.01m), unknown = new(null, null);
        Assert.True(MorningReader.IsEnough(new(all, headlines, []), [moved, unknown]));
        Assert.False(MorningReader.IsEnough(new(all, headlines, []), [unknown, unknown]));
        Assert.False(MorningReader.IsEnough(new(null, headlines, []), [moved, moved]));
        Assert.False(MorningReader.IsEnough(new(all, null, []), [moved, moved]));
        Assert.False(MorningReader.IsEnough(new(all with { Stocks = new Dictionary<string, StockBeforeOpen?> { ["MU"] = Early() with { ReadUntilUtc = LastClose } } }, headlines, []), [moved]));
        Assert.False(MorningReader.IsEnough(new(all with { Stocks = new Dictionary<string, StockBeforeOpen?> { ["MU"] = null } }, headlines, []), [moved]));
        Assert.Equal("This list has no stocks.", MorningPresenter.DescribeList(null, [], Open).Detail);
    }

    [Fact]
    public void AnIndustrysOwnFund_GoesBeforeItsSectors()
    {
        var funds = SectorFundList.Load(Path.Combine(TestRepository.FindRoot(), SectorFundList.RelativePath));
        Assert.Equal(("SMH", "XLK", null), (funds.Find("Technology", "Semiconductors")?.Symbol, funds.Find("Technology", "Software - Application")?.Symbol, funds.Find(null, null)));
        var shown = MorningPresenter.PresentFund(funds.Find("Technology", "Semiconductors")!, new(200, -0.012m), News(LastClose, -0.5m), true);
        Assert.Equal(("SMH −1.2%", "bad"), (shown.Label, shown.Tone));
        Assert.Contains("says nothing certain about this stock", shown.Detail);
    }

    private static MorningRow Row(StockBeforeOpen? early, StockHeadline? news, int? price, decimal? move) => MorningPresenter.Present(early, Open, news, true, new(price, move), null);

    private static StockHeadline News(DateTimeOffset published, decimal score) => new("MU", "Micron raises its outlook", "Benzinga", published, published, score);

    // The days 22, 23, 24 (half day) and 28 December; Monday the 28th is the last finished one.
    private static StockBeforeOpen Early(long lastVolume = 2_000) => new(Open.AddHours(-1), false, 400, 200, 20,
    [
        new(new(2026, 12, 21), LastClose.AddDays(-7).AddMinutes(1), 98, 1_000), new(new(2026, 12, 22), LastClose.AddDays(-6), 99, 1_000), new(new(2026, 12, 23), LastClose.AddDays(-5), 100, 1_000),
        new(new(2026, 12, 24), LastClose.AddDays(-4).AddHours(-3), 110, 1_000), new(new(2026, 12, 28), LastClose, 108, lastVolume)
    ], 1_000);
}
