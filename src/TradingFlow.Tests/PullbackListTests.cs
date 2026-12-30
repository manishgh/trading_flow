using Moq;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The desk's list "Swing 5 · Rubber band and 21-EMA": both strategies give signals, and only the rubber band asks for news.</summary>
public sealed class PullbackListTests
{
    private const string RubberBand = "technical.rubber-band-reclaim@2.0.0";
    private const string Ema21 = "technical.ema21-trend-pullback@3.1.0";
    private static readonly DateTimeOffset Final = StrategySignalBook.FinalAt(StrategySignalTests.LastDay);

    [Theory]
    [InlineData(RubberBand)]
    [InlineData(Ema21)]
    public void ARiseAfterASmallFall_IsASignal_AndTheDayBeforeIsNone(string key)
    {
        var strategy = StrategySignalTests.Runtime(key);
        var bars = key == RubberBand ? Oversold() : Pullback();
        var check = Check(strategy, WithNews(StrategySignalTests.Batch(strategy, bars, isFalling: false), Final));
        Assert.True(check.State == "signal", $"{check.State}: {check.Missing} {String.Join("; ", check.Rules.Where(rule => !rule.Passed).Select(rule => $"{rule.Rule} ({rule.Measured})"))}");
        Assert.True(check.Stop < check.Entry && check.Entry < check.Target);
        Assert.NotEqual("signal", Check(strategy, WithNews(StrategySignalTests.Batch(strategy, [.. bars[..^1], bars[^1] with { Close = bars[^2].Close }], isFalling: false), Final)).State);
        Assert.NotEqual("signal", Check(strategy, WithNews(StrategySignalTests.Batch(strategy, bars, isFalling: true), Final)).State);
    }

    /// <summary>The news arrives here after the day's end. It still counts from its publication on; news of the next day does not.
    /// As in a backtest the 48 hours are counted back from the start of the signal's day, so with that day they are three days.</summary>
    [Theory]
    [InlineData(-30, false)]
    [InlineData(-70, false)]
    [InlineData(-74, true)]
    [InlineData(1, true)]
    public void NewsOfTheLastTwoDays_RefusesTheRubberBand(int hoursFromTheDaysEnd, bool isSignal)
    {
        var strategy = StrategySignalTests.Runtime(RubberBand);
        var published = Final.AddHours(hoursFromTheDaysEnd);
        var news = new CatalystEvent("ABC", published, CatalystType.NewsReport, "ABC names a new director", 0m, "alpaca", "1", ReceivedAt: Final.AddMinutes(2), UpdatedAt: published,
            AvailabilityEvidence: CatalystAvailabilityEvidence.ObservedReceiptTime, DecisionAvailableAt: Final.AddMinutes(3), ClassificationVersion: "test");
        var check = Check(strategy, WithNews(StrategySignalTests.Batch(strategy, Oversold(), isFalling: false), Final, news));
        Assert.True(isSignal == (check.State == "signal"), $"{check.State}: {check.Missing} {String.Join("; ", check.Rules)}");
        Assert.Equal(isSignal, check.Rules.Single(rule => rule.Rule == "No news in the last 48 hours").Passed);
    }

    /// <summary>Without an answer about news the stock waits instead of passing as one without news.</summary>
    [Fact]
    public async Task UnknownNews_MakesTheRubberBandWait_AndTheNewsIsAskedForTheCheckedDay()
    {
        var strategy = StrategySignalTests.Runtime(RubberBand);
        var batch = StrategySignalTests.Batch(strategy, Oversold(), isFalling: false);
        Assert.Equal("missing", Check(strategy, batch).State);

        var provider = new Mock<ICatalystEvidenceProvider>();
        provider.Setup(item => item.GetCatalystEvidenceAsync("ABC", Final.AddHours(-Hours), Final, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, DateTimeOffset start, DateTimeOffset end, CancellationToken _) => new CatalystQueryResult([], true, "complete", 1, start, end));
        var asked = (await StockStrategyEvidenceLoader.LoadNewsAsync(strategy.Definition, ["ABC"], provider.Object, Final, default))["ABC"];
        Assert.Null(StockStrategyEvidenceLoader.MissingNewsCoverage(strategy.Definition, asked, [], Final));

        // The 21-EMA strategy uses news only for its way out, so its entry asks for none.
        var ema = StrategySignalTests.Runtime(Ema21).Definition;
        Assert.True(StrategyCapabilityInspector.UsesNews(ema));
        Assert.Empty(await StockStrategyEvidenceLoader.LoadNewsAsync(ema, ["ABC"], provider.Object, Final, default));
    }

    private static StockDayCheck Check(AuthorizedRuntimeStrategy strategy, StockStrategyEvidenceBatch batch) =>
        StrategyDayChecker.Check(strategy, StrategySignalTests.Profile(), "ABC", batch, Final, isLive: true);

    // How far back the site asks for the rubber band's news.
    private static readonly double Hours = (double)StrategyCapabilityInspector.RequiredNewsLookbackHours(StrategySignalTests.Runtime(RubberBand).Definition);

    // Adds a complete news answer for the asked time before a moment.
    private static StockStrategyEvidenceBatch WithNews(StockStrategyEvidenceBatch batch, DateTimeOffset until, params CatalystEvent[] news) => batch with
    {
        Stocks = batch.Stocks.ToDictionary(stock => stock.Key, stock => stock.Value with { News = news, NewsCoverage = new(news, true, "complete", 1, until.AddHours(-Hours), until) })
    };

    // A long rise, 25 quiet days, one sharp fall, and a close above the high of that day.
    private static OhlcvBar[] Oversold() => StrategySignalTests.Bars("ABC", [.. Rise(0.4m), .. Enumerable.Repeat((200m, 203m, 197m, 200m, 1_000_000m), 25),
        (199m, 200m, 193m, 194m, 1_000_000m), (195m, 202m, 194.5m, 201m, 1_000_000m)]);

    // A steady rise, three days with little volume near the 21-day average, and a strong day with more volume.
    private static OhlcvBar[] Pullback() => StrategySignalTests.Bars("ABC", [.. Rise(0.4m), (200m, 201m, 195m, 198m, 500_000m), (198m, 199m, 194m, 196m, 500_000m), (196m, 197m, 193m, 196m, 500_000m),
        (196m, 200m, 195m, 199.5m, 1_600_000m)]);

    // 300 days up to 200 dollars with a normal range of 3%.
    private static IEnumerable<(decimal, decimal, decimal, decimal, decimal)> Rise(decimal step) =>
        Enumerable.Range(0, 300).Select(index => 200m - (299 - index) * step).Select(price => (price, price + 3m, price - 3m, price, 1_000_000m));
}
