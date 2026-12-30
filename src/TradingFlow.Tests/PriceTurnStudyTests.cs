using TradingFlow.Cli;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Research.Signals;

namespace TradingFlow.Tests;

/// <summary>The measurement of the alerts on invented candles.</summary>
public sealed class PriceTurnStudyTests
{
    private static readonly DateOnly First = new(2023, 1, 2);

    [Theory]
    [InlineData(80, true)]
    [InlineData(110, false)]
    public void AnAlertIsRight_WhenThePriceMovesFurtherAgainstThePosition(int later, bool isRight)
    {
        // Quiet at 100 for 160 days, one day at 96, then much lower or back up.
        var stock = Days(180, day => day < 160 ? 100m : day == 160 ? 96m : later);
        var (alerts, random) = PriceTurnStudy.Measure(new("AAA", stock, Days(180, _ => 100m)), First.AddDays(160), First.AddDays(160), 21, default);
        var broken = Assert.Single(alerts, alert => alert.Rule == PriceTurns.Break);
        Assert.Equal((true, isRight), (broken.IsLong, broken.IsRight));
        // The comparison comes from other days of the month, all of which can be judged except the last ones.
        Assert.NotEmpty(random);
        Assert.DoesNotContain(random, outcome => outcome.At.Date == broken.At.Date);
    }

    [Fact]
    public void AStockThatStaysWhereItIs_GivesNoAlert_AndAnUnjudgeableOneIsLeftOut()
    {
        Assert.Empty(PriceTurnStudy.Measure(new("AAA", Days(180, _ => 100m), Days(180, _ => 100m)), First, First.AddDays(169), 21, default).Alerts);
        // Fewer than ten days follow.
        Assert.Empty(PriceTurnStudy.Measure(new("AAA", Days(165, day => day < 160 ? 100m : 96m), Days(165, _ => 100m)), First, First.AddDays(164), 21, default).Alerts);
    }

    [Theory]
    [InlineData(99, 60, "not proven: fewer than 100 alerts")]
    [InlineData(400, 60, "keep")]
    [InlineData(400, 33, "drop: not 5 points better than random days")]
    [InlineData(110, 45, "not proven: the difference can be chance")]
    [InlineData(5000, 60, "drop: too many alerts")]
    public void TheVerdict_FollowsTheApprovedLimits(int count, int percentRight, string expected)
    {
        TurnOutcome Outcome(int index, int percent) => new("AAA", true, PriceTurns.Break, new DateTimeOffset(2023, 1, 2, 15, 0, 0, TimeSpan.Zero).AddDays(index), index % 100 < percent);
        var alerts = Enumerable.Range(0, count).Select(index => Outcome(index, percentRight)).ToArray();
        var verdict = Assert.Single(PriceTurnStudy.Judge(alerts, Enumerable.Range(0, 1000).Select(index => Outcome(index, 30)).ToArray(), 100, 12));
        Assert.Equal(expected, verdict.Verdict);
    }

    [Theory]
    [InlineData("2023-12-01", "2023-12-29")]
    [InlineData("2025-11-10", "2026-02-01")]
    public async Task NoMonthIsRefused_TheUserChoosesThePeriod(string from, string to)
    {
        using var folder = new TemporaryFolder();
        var request = PriceTurnStudyCommand.Parse(["--config", "run.yaml", "--stocks", "aapl=xlk", "--from", from, "--to", to, "--hold-days", "21", "--out", Path.Combine(folder.Path, "study")]);
        Assert.Equal("XLK", request.Funds["AAPL"]);
        // The study asks for candles at once, also for January 2024 to October 2025, which it used to refuse.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PriceTurnStudyCommand.RunAsync(request, new NoProvider(), TextWriter.Null, default));
        Assert.Equal(NoProvider.Asked, error.Message);
    }

    [Fact]
    public void AMissingPeriod_IsNotGuessed() => Assert.Throws<ArgumentException>(() => PriceTurnStudyCommand.Parse(["--config", "run.yaml", "--stocks", "AAPL=XLK", "--hold-days", "21", "--out", "x"]));

    // Days one after the other. Each has four 15-minute candles from 10:00 on at its price and a range of 4.
    private static StudyDay[] Days(int count, Func<int, decimal> priceOf) => Enumerable.Range(0, count).Select(index =>
    {
        var price = priceOf(index);
        var midnight = new DateTimeOffset(First.AddDays(index).ToDateTime(TimeOnly.MinValue), PriceTurns.NewYork.GetUtcOffset(First.AddDays(index).ToDateTime(TimeOnly.MinValue)));
        var quarters = Enumerable.Range(0, 4).Select(quarter => midnight.AddHours(10).AddMinutes(15 * quarter)).Select(start => new PriceCandle(start, start.AddMinutes(15), price, price, price, price)).ToArray();
        return new StudyDay(new(midnight, quarters[^1].End, price, price + 2m, price - 2m, price), quarters);
    }).ToArray();

    // Fails the test when candles are asked for.
    private sealed class NoProvider : IMarketDataProvider
    {
        public const string Asked = "Candles were asked for.";

        public IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> timeframes, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(Asked);
    }
}
