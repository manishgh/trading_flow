using TradingFlow.Engine.Indicators;

namespace TradingFlow.Tests;

/// <summary>When the price of a held stock counts as turned against the position, for bought stocks and, mirrored, for stocks sold short.</summary>
public sealed class PriceTurnTests
{
    // A Wednesday; its regular trading starts at 14:30 UTC.
    private static readonly DateTimeOffset Today = new(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
    private static readonly PriceHistory QuietFund = new(Quiet(40), Day(10, 0, 100m, 100m, 100m, 100m));

    // Every quiet day moves between 98 and 102, so a normal daily move is 4: clearly beyond is 1 more, clearly weaker is 2.
    [Theory]
    [InlineData(true, 97, 97, true)]
    [InlineData(true, 97.1, 97, false)]
    [InlineData(true, 97, 97.1, false)]
    [InlineData(false, 103, 103, true)]
    [InlineData(false, 102.9, 103, false)]
    [InlineData(false, 97, 97, false)]
    public void ABreakOfYesterdaysRange_HasToHoldForTwoCloses(bool isLong, double first, double second, bool isTurn)
    {
        var turn = Find(isLong, Day(10, 0, (decimal)first, (decimal)second), QuietFund).SingleOrDefault();
        Assert.Equal(isTurn, turn is not null);
        if (turn is not null) Assert.Equal((PriceTurns.Break, isLong ? 98m : 102m, "20261223", Today.AddHours(10.5)), (turn.Rule, turn.Level, turn.Anchor, turn.SeenAtUtc));
    }

    [Fact]
    public void ABreak_NeedsTheTimeAfterTen_AndAStockWeakerThanItsSector()
    {
        // The closes of 9:45 and 10:00 do not count, so only one of these three does.
        Assert.Empty(Find(true, Day(9, 30, 96m, 96m, 96m), QuietFund));
        Assert.Single(Find(true, Day(9, 30, 96m, 96m, 96m, 96m), QuietFund));
        // The whole sector fell almost as much: the stock lost 4 %, the fund 3 %.
        Assert.Empty(Find(true, Day(10, 0, 96m, 96m), new(Quiet(40), Day(10, 0, 97m, 97m))));
        Assert.Single(Find(true, Day(10, 0, 96m, 96m), new(Quiet(40), Day(10, 0, 98m, 98m))));
        // Without the fund, or with one that is behind, nothing is claimed.
        Assert.Empty(Find(true, Day(10, 0, 96m, 96m), null));
        Assert.Empty(Find(true, Day(10, 0, 96m, 96m), new(Quiet(40), Day(10, 0, 98m))));
    }

    [Theory]
    [InlineData(true, 95, true)]
    [InlineData(true, 99.5, false)]
    [InlineData(true, 105, false)]
    [InlineData(false, 105, true)]
    [InlineData(false, 100.5, false)]
    public void TheFirstClearCloseBeyondTheAverage_IsATurn_AndKeepsItsDay(bool isLong, double close, bool isTurn)
    {
        PriceTurn[] Trend(params PriceCandle[] later) => PriceTurns.Find(isLong, null, new([.. Quiet(40, last: (decimal)close), .. later], []), null).ToArray();
        Assert.Equal(isTurn ? ["20261222"] : [], Trend().Select(turn => turn.Anchor));
        // A day later it is still about the first day.
        Assert.Equal(isTurn ? ["20261222"] : [], Trend(DayCandle(0, (decimal)close)).Select(turn => turn.Anchor));
    }

    [Fact]
    public void ACloseBeforeThePurchase_IsNoTurn()
    {
        PriceHistory stock = new(Quiet(40, last: 95m), []);
        Assert.Empty(PriceTurns.Find(true, new(Today.AddHours(15), 95m), stock, null));
        Assert.Single(PriceTurns.Find(true, new(Today.AddDays(-5), 100m), stock, null));
        // Bought after the price had fallen below the average; that it is still there a day later is not news.
        Assert.Empty(PriceTurns.Find(true, new(Today.AddHours(9.5), 95m), new([.. Quiet(40, last: 95m), DayCandle(0, 95m)], []), null));
    }

    [Theory]
    [InlineData(true, 89.9, 89.9, true)]
    [InlineData(true, 89.9, 90.1, false)]
    [InlineData(false, 110.1, 110.1, true)]
    [InlineData(false, 110.1, 109.9, false)]
    public void GainsAreGivenBack_AfterThreeNormalMovesFromTheBestPriceSinceThePurchase(bool isLong, double first, double second, bool isTurn)
    {
        var turn = PriceTurns.Find(isLong, new(Today.AddDays(-10), 100m), new(Quiet(40), Day(10, 0, (decimal)first, (decimal)second)), null).SingleOrDefault(found => found.Rule == PriceTurns.GiveBack);
        Assert.Equal(isTurn, turn is not null);
        if (turn is not null) Assert.Equal(isLong ? 102m : 98m, turn.Level);
    }

    [Fact]
    public void AStockBoughtAfterAFall_IsMeasuredFromItsPurchase()
    {
        // The stock stood at 100 for weeks, and was bought today at 80.
        PriceHistory stock = new(Quiet(40), Day(10, 0, 80m, 80m, 79m, 79m));
        Assert.DoesNotContain(PriceTurns.Find(true, new(Today.AddHours(10.25), 80m), stock, null), turn => turn.Rule == PriceTurns.GiveBack);
        Assert.Contains(PriceTurns.Find(true, new(Today.AddDays(-10), 100m), stock, null), turn => turn.Rule == PriceTurns.GiveBack);
        // Without a known purchase the rule says nothing.
        Assert.DoesNotContain(PriceTurns.Find(true, null, stock, null), turn => turn.Rule == PriceTurns.GiveBack);
    }

    [Fact]
    public void TheBestPriceOfThePurchaseDay_IsRememberedTheNextDay()
    {
        // Bought yesterday at 10:00. Then the stock reached 112 and closed at 100; three normal days of 4 below 112 is 100.
        PriceCandle Quarter(double hour, decimal high) => new(Today.AddDays(-1).AddHours(hour), Today.AddDays(-1).AddHours(hour + 0.25), 100m, high, 100m, 100m);
        PositionStart start = new(Today.AddDays(-1).AddHours(10), 100m);
        PriceHistory Stock(params PriceCandle[] firstDay) => new(Quiet(40), [.. firstDay, .. Day(10, 0, 99m, 99m)]);
        Assert.Equal(112m, Assert.Single(PriceTurns.Find(true, start, Stock(Quarter(9.5, 130m), Quarter(11, 112m)), null)).Level);
        // Without the candles of that day only its close is known.
        Assert.Empty(PriceTurns.Find(true, start, Stock(), null));
    }

    [Theory]
    [InlineData("2026-11-27T13:00", false)]
    [InlineData("2026-11-27T12:45", true)]
    [InlineData("2026-11-20T15:45", true)]
    [InlineData("2026-12-24T14:00", false)]
    [InlineData("2023-07-03T14:00", false)]
    [InlineData("2026-12-23T16:00", false)]
    public void HalfDaysEndEarly(string local, bool isRegular)
    {
        var time = DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(isRegular, PriceTurns.IsRegular(new(time, PriceTurns.NewYork.GetUtcOffset(time))));
    }

    [Fact]
    public void ARule_MaySpeakAgain_OnlyAfterThePriceRecovered()
    {
        var seen = Today.AddHours(10.5);
        PriceTurn Turn(string rule, decimal level) => new(rule, "", level, seen, "");
        bool IsOver(PriceTurn turn, decimal close) => PriceTurns.IsOver(turn, true, new([.. Quiet(40), DayCandle(0, close)], []));
        Assert.False(IsOver(Turn(PriceTurns.Break, 98m), 97.9m));
        Assert.True(IsOver(Turn(PriceTurns.Break, 98m), 98.1m));
        Assert.False(IsOver(Turn(PriceTurns.Trend, 100m), 95m));
        Assert.True(IsOver(Turn(PriceTurns.Trend, 100m), 101m));
        // The next day reaches 102 at most, which was the best price already, or 103.
        Assert.False(PriceTurns.IsOver(Turn(PriceTurns.GiveBack, 102m), true, new([.. Quiet(40), DayCandle(1, 101m)], [])));
        Assert.True(PriceTurns.IsOver(Turn(PriceTurns.GiveBack, 102m), true, new([.. Quiet(40), DayCandle(1, 103m)], [])));
        // This day's best price may have come before the sign; a later candle beyond it counts.
        PriceHistory SameDay(decimal later) => new([.. Quiet(40), DayCandle(0, 103m)], Day(11, 0, later));
        Assert.False(PriceTurns.IsOver(Turn(PriceTurns.GiveBack, 102m), true, SameDay(101m)));
        Assert.True(PriceTurns.IsOver(Turn(PriceTurns.GiveBack, 102m), true, SameDay(103m)));
        // Closes before the sign say nothing.
        Assert.False(PriceTurns.IsOver(Turn(PriceTurns.Break, 98m), true, new(Quiet(40), [])));
    }

    [Fact]
    public void TradingOutsideRegularHoursAndYoungStocks_GiveNoTurn()
    {
        PositionStart start = new(Today.AddDays(-10), 100m);
        Assert.Empty(PriceTurns.Find(true, start, new(Quiet(40), Day(8, 0, 80m, 80m)), QuietFund));
        Assert.Empty(PriceTurns.Find(true, start, new(Quiet(40), Day(16, 0, 80m, 80m)), QuietFund));
        Assert.Empty(PriceTurns.Find(true, start, new(Quiet(10, last: 80m), Day(10, 0, 70m, 70m)), QuietFund));
        Assert.Empty(PriceTurns.Find(true, start, new([], []), null));
    }

    // The signs without the purchase date, so that only the break rule can speak about today.
    private static IReadOnlyList<PriceTurn> Find(bool isLong, PriceCandle[] quarters, PriceHistory? fund) => PriceTurns.Find(isLong, null, new(Quiet(40), quarters), fund);

    // So many weekless days until the day before today, each closing at 100 between 98 and 102; the last one can close elsewhere.
    internal static PriceCandle[] Quiet(int count, decimal last = 100m) => [.. Enumerable.Range(1, count - 1).Select(back => DayCandle(-1 - back, 100m)).Reverse(), DayCandle(-1, last)];

    // Finished 15-minute candles of today, one after the other, from a New York time on.
    internal static PriceCandle[] Day(int hour, int minute, params decimal[] closes) => closes.Select((close, index) =>
        new PriceCandle(Today.AddHours(hour).AddMinutes(minute + 15 * index), Today.AddHours(hour).AddMinutes(minute + 15 * (index + 1)), close, close, close, close)).ToArray();

    private static PriceCandle DayCandle(int offset, decimal close) =>
        new(Today.AddDays(offset), Today.AddDays(offset).AddHours(16), 100m, Math.Max(102m, close), Math.Min(98m, close), close);
}
