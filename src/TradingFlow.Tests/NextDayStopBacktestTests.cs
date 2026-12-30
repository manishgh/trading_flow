using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Tests;

/// <summary>How a backtest fills a stop order that is valid for one day, and how it closes the position: by halves or at once, with a stop that follows the average.</summary>
public sealed class NextDayStopBacktestTests
{
    private const string CalmKey = "technical.calm-breakout@1.0.0";
    private const string SteepKey = "technical.parabolic-short@1.0.0";
    private static readonly DateTimeOffset First = new(2026, 9, 1, 4, 0, 0, TimeSpan.Zero);

    /// <summary>The order lives one day: a price that reaches it on the day after buys nothing, and nothing stays open or failed.</summary>
    [Fact]
    public void AnOrderThatIsNotReached_EndsWithItsDay()
    {
        var book = Run(CalmKey, [(100m, 100.99m, 99m, 100m), (100m, 110m, 99m, 109m)]);
        Assert.Empty(book.Fills);
        Assert.Empty(book.Trades);
        Assert.Empty(book.Failures);
        Assert.Equal((1, 0), (book.State.AdmittedOrders.Count, book.State.PendingOrders.Count));
    }

    [Theory]
    [InlineData(100, 103, 101)] // reached during the day: the order's price
    [InlineData(102, 103, 102)] // opened beyond it: the opening price
    public void AnOrderThatIsReached_FillsAtItsPriceOrTheOpenBeyondIt(int open, int high, int price)
    {
        var book = Run(CalmKey, [(open, high, 99m, 102m)]);
        Assert.Equal((true, 100, (decimal)price), Only(book));
        Assert.Equal(100, Assert.Single(book.State.OpenPositions).SignedQuantity);
    }

    /// <summary>On the day of the entry a low below the stop may lie before or after the entry. With the setting it counts as sold at the stop, never at a price from before the entry.</summary>
    [Fact]
    public void TheDayOfTheEntry_CountsAsStopped_OnlyWithTheSetting()
    {
        (decimal, decimal, decimal, decimal)[] days = [(94m, 102m, 93m, 100m), (100m, 101m, 99m, 100m)];
        Assert.Single(Run(CalmKey, days, stopOnFillDay: false).Fills);
        // Surely after the entry: the day closed below the stop, or it opened beyond the order. Then it counts without the setting too.
        Assert.Equal([101m, 96m], Run(CalmKey, [(100m, 102m, 93m, 95m)]).Fills.Select(fill => fill.Price));
        Assert.Equal([102m, 96m], Run(CalmKey, [(102m, 103m, 93m, 100m)]).Fills.Select(fill => fill.Price));
        var stopped = Run(CalmKey, days, stopOnFillDay: true);
        Assert.Equal([(true, 101m), (false, 96m)], stopped.Fills.Select(fill => (fill.IsEntry, fill.Price)));
        Assert.Equal("stop_loss", Assert.Single(stopped.Trades).ExitReason);
    }

    /// <summary>A target lies beyond the entry, so its price on the day of the entry comes after the entry and counts. A stop touched on the same day counts first.</summary>
    [Fact]
    public void ATargetOnTheDayOfTheEntry_Counts_ButTheStopComesFirst()
    {
        (decimal, decimal)[] averages = [(95m, 92m)];
        var sold = Run(SteepKey, [(102m, 103m, 94m, 98m)], averages: averages);
        Assert.Equal([(100, 99m), (50, 95m)], sold.Fills.Select(fill => (fill.Quantity, fill.Price)));
        Assert.Equal(-50, Assert.Single(sold.State.OpenPositions).SignedQuantity);
        var both = Run(SteepKey, [(102m, 103m, 91m, 98m)], averages: averages, stopOnFillDay: true);
        Assert.Equal([99m, 95m, 92m], both.Fills.Select(fill => fill.Price));
        Assert.Empty(both.State.PendingOrders);
        var stopped = Run(SteepKey, [(102m, 104m, 91m, 98m)], averages: averages, stopOnFillDay: true);
        Assert.Equal([99m, 104m], stopped.Fills.Select(fill => fill.Price));
        Assert.Empty(stopped.State.PendingOrders);
    }

    /// <summary>A stop that the day's volume fills only partly goes on with the rest on the next day, and so does a half whose price has moved meanwhile.</summary>
    [Fact]
    public void APartlyFilledExit_GoesOnTheNextDay()
    {
        (decimal, decimal)[] averages = [(95m, 92m), (95m, 92m), (94m, 92m)];
        decimal[] volumes = [10_000m, 400m, 10_000m]; // the second day allows 20 shares
        var stop = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 105m, 97m, 104.5m), (104.5m, 105m, 104.2m, 105m)], averages: averages, participation: 5m, volumes: volumes);
        Assert.Equal([(100, 99m), (20, 104m), (80, 104.5m)], stop.Fills.Select(fill => (fill.Quantity, fill.Price)));
        var half = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 98m, 94.5m, 95m), (95m, 95m, 93.5m, 94m)], averages: averages, participation: 5m, volumes: volumes);
        Assert.Equal([(100, 99m), (20, 95m), (30, 94m)], half.Fills.Select(fill => (fill.Quantity, fill.Price)));
        Assert.All([stop, half], book => Assert.Empty(book.Failures));
    }

    /// <summary>Any other rule for selling would be left out without a word, so it is refused.</summary>
    [Fact]
    public void AnotherRuleForSelling_IsRefused()
    {
        var strategy = StrategySignalTests.Runtime(CalmKey).Definition;
        var rules = strategy.Execution.NextDayStopOrder!;
        rules.Validate(strategy);
        foreach (var exit in new[] { strategy.ExitRules with { MaxHoldBars = 10 }, strategy.ExitRules with { MaxHoldHours = 120m }, strategy.ExitRules with { ExitBeforeEarningsClose = true }, strategy.ExitRules with { BreakevenActivationR = 1m } })
            Assert.Contains("every other rule for selling", Assert.Throws<InvalidOperationException>(() => rules.Validate(strategy with { ExitRules = exit })).Message);
    }

    /// <summary>Half of the short sale (the larger half) is bought back at the faster average, the rest later at the slower one. Each order costs its own fee.</summary>
    [Fact]
    public void AShortSale_IsBoughtBackInTwoParts()
    {
        var book = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 98m, 94m, 95m), (95m, 95m, 90m, 91m)], quantity: 101, averages: [(95m, 92m), (95m, 92m), (94m, 91m)]);
        Assert.Equal([(true, 101, 99m), (false, 51, 95m), (false, 50, 91m)], book.Fills.Select(fill => (fill.IsEntry, fill.Quantity, fill.Price)));
        Assert.Equal([1m, 1m, 1m], book.Fills.Select(fill => fill.Fees));
        var trade = Assert.Single(book.Trades);
        Assert.Equal((101, "take_profit", 3m), (trade.ShareQuantity, trade.ExitReason, trade.Fees));
        Assert.Equal(51 * 4m + 50 * 8m - 3m, trade.NetProfit);
        Assert.Empty(book.State.PendingOrders);
    }

    /// <summary>Both averages can be reached on one day. If the stop is touched on the same day, the whole rest counts as stopped.</summary>
    [Fact]
    public void BothParts_CanCloseOnOneDay_ButAStopOnThatDayCountsFirst()
    {
        (decimal, decimal)[] averages = [(95m, 92m), (95m, 92m), (95m, 92m)];
        var both = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 98m, 91m, 95m)], averages: averages);
        Assert.Equal([99m, 95m, 92m], both.Fills.Select(fill => fill.Price));
        Assert.Single(both.Trades);

        var stopped = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 105m, 91m, 95m)], averages: averages);
        Assert.Equal([(100, 99m), (100, 104m)], stopped.Fills.Select(fill => (fill.Quantity, fill.Price)));

        // After the first part the stop covers only what is still open.
        var rest = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 98m, 94m, 95m), (95m, 106m, 95m, 105m)], averages: averages);
        Assert.Equal([(100, 99m), (50, 95m), (50, 104m)], rest.Fills.Select(fill => (fill.Quantity, fill.Price)));
        Assert.Equal("stop_loss", Assert.Single(rest.Trades).ExitReason);
    }

    /// <summary>The calm breakout sells everything at the distance above the average that the evening before gave, not at a later or earlier one.</summary>
    [Fact]
    public void ALongPosition_IsSoldAtOnce_AtTheEveningsDistanceAboveTheAverage()
    {
        // Average range 2: the target is the average plus 7. On the third day it is 109, on the second it was 107 and not reached.
        var book = Run(CalmKey, [(100m, 102m, 99m, 101m), (101m, 106.9m, 100m, 106m), (106m, 109.5m, 105m, 109m)], averages: [(99m, 99m), (99m, 100m), (99m, 102m)]);
        Assert.Equal([(true, 100, 101m), (false, 100, 109m)], book.Fills.Select(fill => (fill.IsEntry, fill.Quantity, fill.Price)));
        Assert.Equal("take_profit", Assert.Single(book.Trades).ExitReason);
    }

    /// <summary>The risk is 5 per share, so from a day's high of 111 on the stop follows the average of the evening before; until then it stays, and it never falls back.</summary>
    [Fact]
    public void TheStop_FollowsTheAverage_OnlyAfterTwiceTheRisk_AndNeverFallsBack()
    {
        (decimal, decimal, decimal, decimal)[] days = [(100m, 102m, 100m, 101m), (101m, 110.99m, 101m, 110m), (110m, 111m, 104m, 110m), (110m, 110.5m, 107m, 108m), (108m, 109m, 105.5m, 106m)];
        // The averages are the ones before each day. 105 before the third day must not count yet; 106 before the fourth does; 104 before the fifth is lower.
        (decimal, decimal)[] averages = [(99m, 200m), (99m, 200m), (105m, 200m), (106m, 200m), (104m, 200m)];
        var book = Run(CalmKey, days, averages: averages);
        Assert.Equal([(true, 101m), (false, 106m)], book.Fills.Select(fill => (fill.IsEntry, fill.Price)));
        var trade = Assert.Single(book.Trades);
        Assert.Equal(("trailing_stop", First.AddDays(5)), (trade.ExitReason, trade.ExitTimestamp));
    }

    /// <summary>At most a share of the day's volume is bought. The rest of the order ends with the day, and the exits cover only what was bought.</summary>
    [Fact]
    public void WhatTheDaysVolumeDoesNotAllow_IsNotBoughtLater()
    {
        var book = Run(SteepKey, [(100m, 100m, 98m, 98.5m), (98m, 98m, 97m, 98m), (98m, 98m, 91m, 92m)], quantity: 80, averages: [(95m, 92m), (95m, 92m), (95m, 92m)], volume: 1_000m, participation: 5m);
        Assert.Equal([(true, 50, 99m), (false, 25, 95m), (false, 25, 92m)], book.Fills.Select(fill => (fill.IsEntry, fill.Quantity, fill.Price)));
        Assert.Equal((50, 80), (Assert.Single(book.Trades).ShareQuantity, book.Trades[0].RequestedShareQuantity));
    }

    /// <summary>The table gives each session the averages of the day before, so no session can use its own.</summary>
    [Fact]
    public void EachSession_GetsTheAveragesOfTheEveningBefore()
    {
        var bars = NextDayStopSignalTests.Calm();
        var snapshots = new IndicatorEngine().Compute(bars);
        var averages = BacktestRunner.EveningAveragesBySession(StrategySignalTests.Runtime(CalmKey).Definition, bars, snapshots);
        Assert.Equal(bars.Length - 1, averages.Count);
        Assert.Equal(new EveningAverages(snapshots[^2].Ema10, snapshots[^2].Sma10, snapshots[^2].Atr), averages[bars[^1].Timestamp.ToUniversalTime()]);
        Assert.False(averages.ContainsKey(bars[0].Timestamp.ToUniversalTime()));
    }

    /// <summary>A whole backtest of a made-up stock: the order from the signal's evening, the fill of the next day and a position that is still open at the end.</summary>
    [Theory]
    [InlineData(CalmKey, false)]
    [InlineData(SteepKey, true)]
    public async Task AWholeBacktest_BuysOnTheNextDay_AtTheOrdersPrice(string key, bool isShort)
    {
        var bars = isShort ? NextDayStopSignalTests.Steep() : NextDayStopSignalTests.Calm();
        var strategy = StrategySignalTests.Runtime(key).Definition with { StrategyId = "fixture.next-day-stop" };
        strategy = strategy with { Execution = strategy.Execution with { SlippageBps = 0m } };
        var order = strategy.Execution.NextDayStopOrder!.EntryPrice(isShort, bars[^1]);
        var edge = bars[^1].Close;
        bars = StrategySignalTests.Bars("ABC", bars.Select(bar => (bar.Open, bar.High, bar.Low, bar.Close, bar.Volume))
            .Append((edge, isShort ? edge : order + 0.5m, isShort ? order - 0.5m : edge, isShort ? order - 0.2m : order + 0.2m, 3_000_000m)).ToArray());
        var (result, _) = await SwingShortArchetypesTests.RunSyntheticBacktestWithConfigAsync(strategy, bars, [], StrategySignalTests.Calendar(), bars[265].Timestamp, bars[^1].Timestamp.AddDays(1), null, warmupLookbackDays: 400);
        var state = result.StrategyResults.Single().PortfolioState!;
        var position = Assert.Single(state.OpenPositions);
        Assert.Equal((order, isShort), (position.EntryBasis, position.SignedQuantity < 0));
    }

    // The averages that hold before each day are given; the range (ATR) is always 2.
    private static Book Run(string key, (decimal Open, decimal High, decimal Low, decimal Close)[] days, int quantity = 100, (decimal Ema, decimal Sma)[]? averages = null, bool stopOnFillDay = false,
        decimal volume = 10_000_000m, decimal participation = 0m, decimal[]? volumes = null)
    {
        var strategy = StrategySignalTests.Runtime(key).Definition;
        strategy = strategy with { Execution = strategy.Execution with { SlippageBps = 0m }, ExitRules = strategy.ExitRules with { CheckProtectiveStopsOnFillDay = stopOnFillDay } };
        var isShort = strategy.Direction == "short";
        var bars = days.Select((day, index) => new OhlcvBar("TEST", First.AddDays(index), "1d", day.Open, day.High, day.Low, day.Close, volumes?[index] ?? volume)).ToArray();
        var evenings = bars.Select((bar, index) => (bar.Timestamp, Value: averages is null ? (Ema: 50m, Sma: isShort ? 50m : 200m) : averages[index]))
            .ToDictionary(item => item.Timestamp, item => new EveningAverages(item.Value.Ema, item.Value.Sma, 2m));
        var candidate = new BacktestCandidateTrade("TEST", strategy.StrategyName, strategy.Direction, First, isShort ? 99m : 101m, isShort ? 104m : 96m, 0m, null, null, "open_at_study_end", 5m,
            StrategyId: strategy.StrategyId, CandidateId: "one") { NextDayStop = new NextDayStopPlan(strategy.Execution.NextDayStopOrder!, evenings) };
        var portfolio = new PortfolioConfig(100_000m, 1m, 100m, 10, 1m, 1m, 10, false, MaxBarParticipationPct: participation);
        var book = new ChronologicalBacktestExecutionCoordinator(portfolio, bars);
        Assert.True(book.TrySchedule(new ChronologicalExecutionPlan(candidate, strategy, quantity), out var refusal), refusal);
        var end = bars[^1].Timestamp.AddDays(1);
        book.Complete(end);
        return new(book.PortfolioFills, book.CompletedTrades, book.Failures, book.Snapshot(end));
    }

    private static (bool, int, decimal) Only(Book book)
    {
        var fill = Assert.Single(book.Fills);
        return (fill.IsEntry, fill.Quantity, fill.Price);
    }

    private sealed record Book(IReadOnlyList<BacktestPortfolioFill> Fills, IReadOnlyList<BacktestTrade> Trades, IReadOnlyList<BacktestExecutionFailure> Failures, BacktestPortfolioState State);
}
