using Microsoft.Extensions.Logging;
using Moq;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using Xunit;

namespace TradingFlow.Tests;

// Paper rules for moving a protective stop after entry (breakeven and ATR trailing), kept in step with the
// daily backtest replay: which fills may count the fill day's range, and which strategies paper must refuse.
public sealed class PaperProgressStopTests
{
    private static readonly string Root = TestRepository.FindRoot();
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateOnly Monday = new(2026, 6, 1);
    private static readonly DateOnly Tuesday = new(2026, 6, 2);

    // Only a fill inside the opening five minutes matches replay's opening fill; anything later, or a day
    // without a known schedule, must not count the fill day's earlier prices.
    [Theory]
    [InlineData(9, 30, 0, true)]
    [InlineData(9, 34, 59, true)]
    [InlineData(9, 35, 0, false)]
    [InlineData(13, 0, 0, false)]
    [InlineData(9, 29, 59, false)]
    public void FilledAtSessionOpen_CountsOnlyTheOpeningFiveMinutes(int hour, int minute, int second, bool expected)
    {
        var strategy = BreakevenStrategy();
        var fill = NewYorkTime(Monday, hour, minute, second);

        Assert.Equal(expected, LiveRunner.FilledAtSessionOpen(strategy, fill, Schedules()));
    }

    // In January New York is on standard time (UTC-5), so the 09:30 open is 14:30 UTC, not June's 13:30 UTC.
    [Theory]
    [InlineData(14, 30, true)]
    [InlineData(14, 34, true)]
    [InlineData(14, 35, false)]
    [InlineData(13, 31, false)]
    public void FilledAtSessionOpen_UsesStandardTimeInWinter(int utcHour, int utcMinute, bool expected)
    {
        var winterDay = new DateOnly(2026, 1, 13);
        var fill = new DateTimeOffset(2026, 1, 13, utcHour, utcMinute, 0, TimeSpan.Zero);
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>
        {
            [winterDay] = MarketSessionSchedule.RegularDay(winterDay)
        };

        Assert.Equal(expected, LiveRunner.FilledAtSessionOpen(BreakevenStrategy(), fill, schedules));
    }

    [Fact]
    public void FilledAtSessionOpen_TreatsAMissingScheduleAsALateFill()
    {
        var fill = NewYorkTime(Monday, 9, 31, 0);

        Assert.False(LiveRunner.FilledAtSessionOpen(BreakevenStrategy(), fill, schedules: null));
        Assert.False(LiveRunner.FilledAtSessionOpen(BreakevenStrategy(), fill,
            new Dictionary<DateOnly, MarketSessionSchedule> { [Tuesday] = MarketSessionSchedule.RegularDay(Tuesday) }));
    }

    // Entry 100, stop 95 (1R = 5). Monday's high of 106 reaches breakeven activation (1R). An opening fill held that
    // high, so the stop moves to 100.25 as replay does. An afternoon fill may not have, so the stop stays at 95 while
    // Tuesday (high 102) never reaches 1R on its own.
    [Theory]
    [InlineData(9, 31, 100.25)]
    [InlineData(13, 0, 95)]
    public void EvaluateOpenPositionExits_SeedsBreakevenFromFillDayOnlyForAnOpeningFill(int fillHour, int fillMinute, double expectedStop)
    {
        var strategy = BreakevenStrategy();
        var bars = new[]
        {
            DailyBar(Monday, open: 100m, high: 106m, low: 99m, close: 105m),
            DailyBar(Tuesday, open: 101.8m, high: 102m, low: 101m, close: 101.5m)
        };
        var snapshots = bars.Select(bar => Snap(bar)).ToArray();
        var fill = NewYorkTime(Monday, fillHour, fillMinute, 0);
        var runner = CreateRunner();
        var currentStop = 95m;

        var (reason, _, _) = runner.EvaluateOpenPositionExits(
            strategy, isShort: false, bars, snapshots, entryIndex: 0, fill, entryPrice: 100m,
            initialStopLossPrice: 95m, takeProfitPrice: 200m, stopDistance: 5m,
            LiveRunner.FilledAtSessionOpen(strategy, fill, Schedules()), ref currentStop);

        Assert.Null(reason);
        Assert.Equal((decimal)expectedStop, currentStop);
    }

    // A long strategy may now use breakeven in paper; the broker path moves the stop attached to its own entry.
    [Fact]
    public void RequireNoBacktestOnlyRules_AllowsLongBreakeven()
    {
        TechnicalExecutionEngine.RequireNoBacktestOnlyRules(BreakevenStrategy());
    }

    // Paper can only raise sell stops, so a short strategy that would move its buy stop is refused before entry.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RequireNoBacktestOnlyRules_RefusesShortStopMovement(bool breakeven, bool atrTrailing)
    {
        var source = BreakevenStrategy();
        var shortStrategy = source with
        {
            Direction = "short",
            EntryRules = source.EntryRules with { EnableShort = true },
            ExitRules = source.ExitRules with
            {
                BreakevenActivationR = breakeven ? 1m : null,
                BreakevenOffsetR = breakeven ? 0.05m : null,
                EnableAtrTrailingStop = atrTrailing
            }
        };

        var refusal = Assert.Throws<NotSupportedException>(() => TechnicalExecutionEngine.RequireNoBacktestOnlyRules(shortStrategy));
        Assert.Contains("short strategy", refusal.Message, StringComparison.Ordinal);
    }

    // A short strategy that keeps a fixed stop stays allowed.
    [Fact]
    public void RequireNoBacktestOnlyRules_AllowsShortWithFixedStop()
    {
        var source = BreakevenStrategy();
        TechnicalExecutionEngine.RequireNoBacktestOnlyRules(source with
        {
            Direction = "short",
            EntryRules = source.EntryRules with { EnableShort = true },
            ExitRules = source.ExitRules with { BreakevenActivationR = null, BreakevenOffsetR = null, EnableAtrTrailingStop = false }
        });
    }

    // A test-owned copy of Minervini v1 with breakeven at 1R (offset 0.05R), no ATR trailing, and exits checked from
    // the session after the fill.
    private static StrategyDefinition BreakevenStrategy()
    {
        var source = new SimpleYamlReader().ReadStrategy(
            Path.Combine(Root, "src", "TradingFlow.Tests", "Fixtures", "Strategies", "paper-progress-stop-long.fixture.yaml"));
        return source with
        {
            ExitRules = source.ExitRules with
            {
                EnableAtrTrailingStop = false,
                BreakevenActivationR = 1m,
                BreakevenOffsetR = 0.05m,
                CheckExitsFromFillDay = false
            }
        };
    }

    private static Dictionary<DateOnly, MarketSessionSchedule> Schedules() => new()
    {
        [Monday] = MarketSessionSchedule.RegularDay(Monday),
        [Tuesday] = MarketSessionSchedule.RegularDay(Tuesday)
    };

    // Converts a New York wall-clock time on the given session date to UTC.
    private static DateTimeOffset NewYorkTime(DateOnly day, int hour, int minute, int second)
    {
        var local = day.ToDateTime(new TimeOnly(hour, minute, second));
        return new DateTimeOffset(local, NewYork.GetUtcOffset(local)).ToUniversalTime();
    }

    // Daily bars are stamped at New York midnight of their session, as the paper runner's daily series is.
    private static OhlcvBar DailyBar(DateOnly day, decimal open, decimal high, decimal low, decimal close) =>
        new("TEST", NewYorkTime(day, 0, 0, 0), "1d", open, high, low, close, 1_000_000m);

    // A calm uptrend snapshot so no technical exit (moving-average or volume rules) fires on its own.
    private static IndicatorSnapshot Snap(OhlcvBar bar) =>
        new("TEST", bar.Timestamp, "1d", bar.Close, bar.Volume,
            Vwap: null, Rsi: 55m, Atr: 2m, Ema20: bar.Close - 1m, Ema50: 90m, Ema200: 80m,
            BollingerMiddle: null, BollingerUpper: null, BollingerLower: null, RelativeVolume: 1m,
            MacdLine: null, MacdSignal: null, MacdHistogram: null, Sma50: 90m);

    private static LiveRunner CreateRunner() =>
        new(Mock.Of<IMarketDataProvider>(), null, null, null, null, null, null, null, Mock.Of<ILogger<LiveRunner>>());
}
