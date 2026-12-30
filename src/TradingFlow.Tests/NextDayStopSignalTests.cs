using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The calm breakout and the parabolic short: rules about one day's shape, an entry by stop order on the next day, and the lock against real trading.</summary>
public sealed class NextDayStopSignalTests
{
    private const string CalmKey = "technical.calm-breakout@1.0.0";
    private const string SteepKey = "technical.parabolic-short@1.0.0";
    private const string NewCalmKey = "technical.calm-breakout@1.1.0";
    private const string NewSteepKey = "technical.parabolic-short@1.1.0";
    private static readonly SimpleYamlReader Reader = new();

    [Fact]
    public void ACalmDay_GivesABuyOrderAboveItsHigh_WithTheTargetFarAboveTheAverage()
    {
        var bars = Calm();
        var check = Check(CalmKey, bars);
        Assert.True(check.State == "signal", $"{check.Missing} {String.Join("; ", check.Rules.Where(rule => !rule.Passed))}");
        Assert.Equal((bars[^1].High + 0.01m, "long"), (check.Entry!.Value, check.Direction));
        Assert.Equal(1.5m * check.DayRange!.Value, check.Entry.Value - check.Stop!.Value, 3);
        var average = bars[^10..].Average(bar => bar.Close);
        Assert.Equal(average + 3.5m * check.DayRange.Value, check.Target!.Value, 3);
        Assert.Contains("For the next trading day only: buy with a stop order", check.Plan);
        Assert.Contains("From a gain of 2 times the risk the stop follows the 10-day exponential average; today's target comes before that", check.Plan);
        Assert.EndsWith(check.Plan, SignalPresenter.Present(new(new(StrategySignalTests.Runtime(CalmKey), "Swing 3", []), "list", check), null).Detail);
        Assert.Contains(check.Rules, rule => rule.Rule == "20-day average above the 50-day average (simple averages)");
    }

    [Fact]
    public void ASteepRise_GivesAShortSaleBelowItsLow_WithHalfAtEachAverage()
    {
        var bars = Steep();
        var check = Check(SteepKey, bars);
        Assert.True(check.State == "signal", $"{check.Missing} {String.Join("; ", check.Rules.Where(rule => !rule.Passed))}");
        Assert.Equal((bars[^1].Low - 0.01m, "short"), (check.Entry!.Value, check.Direction));
        Assert.Equal(1.5m * check.DayRange!.Value, check.Stop!.Value - check.Entry.Value, 3);
        // The faster average is nearer, so the first half is bought back there.
        var slow = bars[^10..].Average(bar => bar.Close);
        Assert.InRange(check.Target!.Value, slow, check.Entry.Value);
        Assert.Contains(FormattableString.Invariant($"Buy back half at {check.Target:0.00} (10-day exponential average) and the rest at {slow:0.00} (10-day average)."), check.Plan);

        // Shares that nobody lends easily are no signal.
        var runtime = StrategySignalTests.Runtime(SteepKey);
        var batch = StrategySignalTests.Batch(runtime, bars, false);
        batch = batch with { Stocks = batch.Stocks.ToDictionary(pair => pair.Key, pair => pair.Value with { Eligibility = pair.Value.Eligibility! with { EasyToBorrow = false } }) };
        var refused = StrategyDayChecker.Check(runtime, StrategySignalTests.Profile(), "ABC", batch, StrategySignalBook.FinalAt(StrategySignalTests.LastDay), isLive: true);
        Assert.Equal("open", refused.State);
        Assert.StartsWith("Shares can easily be borrowed", Assert.Single(refused.Rules, rule => !rule.Passed).Rule);
    }

    /// <summary>A day so wide that its low lies under the averages leaves nothing to gain, so there is no signal and the reason is said.</summary>
    [Fact]
    public void ATargetOnTheWrongSideOfTheEntry_IsNoSignal()
    {
        var bars = Steep();
        bars[^1] = bars[^1] with { Low = 50m };
        var check = Check(SteepKey, bars);
        Assert.Equal("open", check.State);
        Assert.Null(check.Entry);
        Assert.Contains("a target lies before the entry", Assert.Single(check.Rules, rule => !rule.Passed).Measured);
    }

    /// <summary>Version 1.1.0 asks for a first target at least 1.5 times the risk away; the same day is a signal under 1.0.0. The refusal names the measured distance.</summary>
    [Fact]
    public void AFirstTargetThatIsTooNear_IsNoSignal_InTheNewVersion()
    {
        var bars = Steep();
        var far = Check(NewSteepKey, bars);
        Assert.True(far.State == "signal", $"{far.Missing} {String.Join("; ", far.Rules.Where(rule => !rule.Passed))}");
        Assert.DoesNotContain("Earnings dates are not checked", far.Plan);
        Assert.Contains("The first target is", far.Plan);

        // A wider day puts the order closer to the averages.
        bars[^1] = bars[^1] with { Low = bars[^1].Low - 3m };
        var old = Check(SteepKey, bars);
        Assert.Equal("signal", old.State);
        var gain = NextDayStopOrderRules.NearestTargetR(old.Entry!.Value, old.Stop!.Value, (old.Target!.Value, 0m));
        Assert.InRange(gain, 0.01m, 1.49m);
        var near = Check(NewSteepKey, bars);
        Assert.Equal(("open", null), (near.State, near.Entry));
        Assert.Equal(FormattableString.Invariant($"first target too near ({gain:0.00} times the risk, needed 1.5)"), Assert.Single(near.Rules, rule => !rule.Passed).Measured);
        // The rest can be nearer than the first half, and an order without a risk has no such number.
        Assert.Equal((2m, 0m), (NextDayStopOrderRules.NearestTargetR(100m, 105m, (80m, 90m)), NextDayStopOrderRules.NearestTargetR(100m, 100m, (90m, 80m))));
    }

    /// <summary>A short order 10% below the close lies where the SEC limits short sales: 1.0.0 only warns, 1.1.0 gives no signal, like its backtest.</summary>
    [Fact]
    public void AnOrderBelowTheShortSaleLimit_IsNoSignal_InTheNewVersion()
    {
        var bars = Steep();
        bars[^1] = bars[^1] with { Close = bars[^1].Low / 0.9m + 0.1m, High = bars[^1].Low / 0.9m + 0.5m };
        var warned = Check(SteepKey, bars);
        Assert.Equal("signal", warned.State);
        Assert.Contains("where short sales are limited", warned.Plan);
        var refused = Check(NewSteepKey, bars);
        Assert.Equal("open", refused.State);
        Assert.Contains("next day order below short sale limit", refused.Rules.Where(rule => !rule.Passed).Select(rule => rule.Measured));
    }

    /// <summary>The new calm breakout needs a rising market and no near report, and its full sale lies further away; the old one, which the funds keep, asks for neither.</summary>
    [Fact]
    public void TheNewCalmBreakout_NeedsARisingMarket_AndNoReportSoon()
    {
        var bars = Calm();
        var signal = Check(NewCalmKey, bars);
        Assert.True(signal.State == "signal", $"{signal.Missing} {String.Join("; ", signal.Rules.Where(rule => !rule.Passed))}");
        Assert.Equal(bars[^10..].Average(bar => bar.Close) + 5m * signal.DayRange!.Value, signal.Target!.Value, 3);
        Assert.DoesNotContain("today's target comes before that", signal.Plan);
        Assert.Contains(signal.Rules, rule => rule.Rule == "Market: SPY above its rising 50-day average, QQQ too for Nasdaq stocks");

        var falling = Check(NewCalmKey, bars, isFalling: true);
        Assert.Equal("open", falling.State);
        Assert.StartsWith("Market:", Assert.Single(falling.Rules, rule => !rule.Passed).Rule);
        Assert.Equal("signal", Check(CalmKey, bars, isFalling: true).State);

        foreach (var (key, example) in new[] { (NewCalmKey, bars), (NewSteepKey, Steep()) })
        {
            var soon = Check(key, example, earningsAhead: true);
            Assert.Equal("open", soon.State);
            Assert.StartsWith("No earnings within 5 trading days", Assert.Single(soon.Rules, rule => !rule.Passed).Rule);
        }
    }

    /// <summary>Every limit belongs to the allowed side; one step beyond it the rule is not met. A value that cannot be measured is not met either.</summary>
    [Fact]
    public void EachRule_AcceptsItsLimit_AndRefusesTheNextValue()
    {
        var calm = StrategySignalTests.Runtime(CalmKey).Definition.EntryRules.DailyShape!;
        var steep = StrategySignalTests.Runtime(SteepKey).Definition.EntryRules.DailyShape!;
        var edge = new DailyShape(1_000_000m, 2m, 3m, 3, null, null);
        Assert.Null(Refusal(steep, edge));
        Assert.Contains("average_volume", Refusal(steep, edge with { AverageVolume = 999_999m }));
        Assert.Contains("volume_vs_average", Refusal(steep, edge with { VolumeVsAverage = 1.99m }));
        Assert.Contains("extension", Refusal(steep, edge with { ExtensionAtr = 2.99m }));
        Assert.Contains("rising_closes", Refusal(steep, edge with { RisingCloses = 2 }));
        Assert.Contains("n/a", Refusal(steep, edge with { ExtensionAtr = null }));
        Assert.NotNull(Refusal(steep, null));

        var quiet = new DailyShape(1_000_000m, null, 0.5m, 0, 0.75m, 97m);
        Assert.Null(Refusal(calm, quiet));
        Assert.Null(Refusal(calm, quiet with { ExtensionAtr = 2m }));
        Assert.Contains("extension", Refusal(calm, quiet with { ExtensionAtr = 2.01m }));
        Assert.Contains("extension", Refusal(calm, quiet with { ExtensionAtr = 0.49m }));
        Assert.Contains("day_range", Refusal(calm, quiet with { RangeAtr = 0.76m }));
        Assert.Contains("close_too_far", Refusal(calm, quiet with { CloseVsHighPct = 96.9m }));
    }

    /// <summary>The day itself is part of the 20 days, and older days are not.</summary>
    [Fact]
    public void TheMeasuredValues_UseTheDayAndItsNineteenPredecessors()
    {
        var strategy = StrategySignalTests.Runtime(SteepKey).Definition;
        var bars = Steep();
        bars[^21] = bars[^21] with { Volume = 900_000_000m, High = 900m };
        var snapshots = new IndicatorEngine().Compute(bars);
        var shape = new SignalGenerator().CreateTradeSignal(strategy, bars, snapshots, bars.Length - 1)!.DailyShape!;
        Assert.Equal(bars[^20..].Average(bar => bar.Volume), shape.AverageVolume!.Value, 4);
        Assert.Equal(bars[^1].Volume / shape.AverageVolume.Value, shape.VolumeVsAverage);
        Assert.Equal(bars[^1].Close / bars[^20..].Max(bar => bar.High) * 100m, shape.CloseVsHighPct);
        Assert.Equal((bars[^1].High - snapshots[^1].Sma10) / snapshots[^1].Atr, shape.ExtensionAtr);
        Assert.Equal(5, shape.RisingCloses);
        var early = new SignalGenerator().CreateTradeSignal(strategy, bars, snapshots, 18)?.DailyShape;
        Assert.True(early is null or { AverageVolume: null, CloseVsHighPct: null });
    }

    /// <summary>Paper, live and position protection refuse the strategy whatever the catalogue says. A backtest refuses it only with settings under which nobody fills the order.</summary>
    [Theory]
    [InlineData(CalmKey)]
    [InlineData(SteepKey)]
    public async Task RealTrading_RefusesIt_AndSoDoesABacktestThatCannotFillTheOrder(string key)
    {
        var strategy = StrategySignalTests.Runtime(key).Definition with { StrategyId = "fixture.next-day-stop", Research = null, CatalogResearch = null };
        Assert.Contains("cannot run in paper or live trading", Assert.Throws<NotSupportedException>(() => TechnicalExecutionEngine.RequireNoBacktestOnlyRules(strategy)).Message);

        var folder = Directory.CreateTempSubdirectory("tf-next-day-stop-").FullName;
        try
        {
            var run = Reader.ReadBacktestRun(Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml"));
            run = run with
            {
                Tickers = ["ABC"], RawRoot = Path.Combine(folder, "raw"), NormalizedRoot = Path.Combine(folder, "normalized"), ResultsRoot = Path.Combine(folder, "results"),
                TimeWindow = new("fixed", 1, new(2026, 10, 1, 4, 0, 0, TimeSpan.Zero), new(2026, 10, 2, 4, 0, 0, TimeSpan.Zero), 1),
                Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode, SelectedSourceTickers = ["ABC"] }
            };
            var runner = new BacktestRunner(Reader, RetiredStrategyFixtures.Catalog(Reader), marketDataProviderFactory: _ => throw new InvalidDataException("Market data was requested."));
            foreach (var engine in new[] { run.Engine with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthFiveMinuteV1 }, run.Engine with { PrecommittedLiquidationSourceUtc = run.TimeWindow.End } })
            {
                var error = await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunAsync(run with { Engine = engine }, [strategy], DateTimeOffset.UtcNow, Path.Combine(folder, "result.json"), default));
                Assert.Contains("Only the plain daily replay fills it", error.Message);
            }

            var overlapping = run with { Portfolio = run.Portfolio with { PreventOverlappingTickerPositions = false } };
            var refusal = await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunAsync(overlapping, [strategy], DateTimeOffset.UtcNow, Path.Combine(folder, "result.json"), default));
            Assert.Contains("prevent_overlapping_ticker_positions", refusal.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Written settings read back as the same strategy, and strategies without the new blocks keep the text their identity is calculated from.</summary>
    [Fact]
    public void Settings_SurviveWritingAndReading_AndLeaveOtherStrategiesUnchanged()
    {
        foreach (var key in new[] { CalmKey, SteepKey, NewCalmKey, NewSteepKey })
        {
            var strategy = StrategySignalTests.Runtime(key).Definition;
            var read = ReadText(RunConfigWriter.SerializeStrategyYaml(strategy));
            Assert.Equal((strategy.EntryRules.DailyShape, strategy.Execution.NextDayStopOrder), (read.EntryRules.DailyShape, read.Execution.NextDayStopOrder));
        }

        var older = JsonSerializer.Serialize(StrategySignalTests.Runtime("technical.minervini-vcp@1.0.0").Definition);
        Assert.DoesNotContain("DailyShape", older);
        Assert.DoesNotContain("NextDayStopOrder", older);
    }

    [Theory]
    [InlineData("    max_extension_atr: 2.0", "    max_extension_atr: 0.4", "outside its possible range")]
    [InlineData("    extension_from: close", "    extension_from: open", "extension_from")]
    [InlineData("    max_range_atr: 0.75", "    max_rnage_atr: 0.75", "max_rnage_atr")]
    [InlineData("    ticks_beyond_range: 1", "    ticks_beyond_range: 0", "ticks_beyond_range")]
    [InlineData("    ticks_beyond_range: 1", "    ticks_beyond_range: 1\n    min_first_target_r: 0", "above zero")]
    [InlineData("    sell_all_atr_above_sma10: 3.5", "    half_at: ema10", "half_at and rest_at")]
    [InlineData("  profit_target_mode: none", "  profit_target_mode: r_multiple", "its own targets")]
    [InlineData("  next_day_stop_order:\n    ticks_beyond_range: 1\n    sell_all_atr_above_sma10: 3.5\n    trail_ema10_after_r: 2.0\n", "", "next-day stop order")]
    public void ASettingThatCannotBeMeant_IsRefused(string text, string changed, string reason)
    {
        var yaml = File.ReadAllText(Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "strategies", "calm-breakout.bt-v1.yaml")).Replace("\r\n", "\n");
        Assert.Contains(text, yaml);
        Assert.Contains(reason, Assert.ThrowsAny<Exception>(() => ReadText(yaml.Replace(text, changed))).Message);
    }

    /// <summary>A stop order fills at its price during the day, at the open beyond it, or not at all; nothing is counted from a day that did not reach it.</summary>
    [Fact]
    public void LaterPrices_StartFromTheFillOfTheOrder()
    {
        // The signal day's high is 100.99, so the order is at 101.
        var signal = StrategySignalTests.Signal() with { Entry = 101m, Stop = 96m, Target = 111m };
        (decimal, decimal, decimal, decimal) own = (99m, 100.99m, 98m, 100m);

        var none = Assert.Single(Values(signal, own, (100m, 100.99m, 99m, 100m)));
        Assert.True(SignalOutcomes.IsWithoutEntry(none));
        Assert.Contains("no trade", none.Note);

        var filled = Values(signal, own, (100m, 103m, 99m, 102m)).ToDictionary(value => value.Kind);
        Assert.Equal((101m, 0.99m), (filled["open"].Price, filled["day1"].ReturnPercent));
        Assert.False(SignalOutcomes.IsWithoutEntry(filled["open"]));
        Assert.Contains("during the day", filled["open"].Note);
        Assert.Equal(102.5m, Values(signal, own, (102.5m, 104m, 102m, 103m))[0].Price);

        Assert.Equal(("stop on the day of the entry, order unknown; counted as the stop", 96m), First(signal, own, (100m, 112m, 95m, 100m)));
        Assert.Equal(("target of the signal's evening", 111m), First(signal, own, (100m, 112m, 99m, 110m)));
        // An open beyond the target fills there, so the target is no gain.
        Assert.Equal(("opened beyond the target, nothing left to gain", 112m), First(signal, own, (112m, 113m, 110m, 111m)));
        // An open below the stop comes before the entry, so it is not the end of a trade that had not begun.
        Assert.Equal(("stop on the day of the entry, order unknown; counted as the stop", 96m), First(signal, own, (95m, 102m, 94m, 101m)));
        // Halved candles after a split are recognised from the day's high.
        var split = Values(signal, (49.5m, 50.495m, 49m, 50m), (50m, 51m, 49.5m, 51m));
        Assert.Equal(50.5m, split[0].Price);
        Assert.Contains("split", split[0].Note);

        var shorted = signal with { Direction = "short", Entry = 97.99m, Stop = 103m, Target = 90m };
        Assert.True(SignalOutcomes.IsWithoutEntry(Assert.Single(Values(shorted, own, (100m, 101m, 98m, 100m), SteepKey))));
        Assert.Equal(97.99m, Values(shorted, own, (100m, 101m, 97m, 98m), SteepKey)[0].Price);
        Assert.Equal("first target of the signal's evening, for one half only", Values(shorted, own, (100m, 101m, 89m, 98m), SteepKey).Single(value => value.Kind == "first").Note);
        // After a dividend of one percent the candles are lower than the order that was really placed.
        Assert.Contains("dividend", Values(signal, (98m, 99.98m, 97m, 99m), (100m, 102m, 99m, 101m))[0].Note);
        var dividend = Assert.Single(Values(shorted, (98m, 100m, 97m, 99m), (99m, 100m, 97.5m, 98m), SteepKey));
        Assert.True(SignalOutcomes.IsWithoutEntry(dividend) && dividend.Note!.Contains("dividend"));
        // 54.00 is 10% below a close of 60: from there short sales are limited.
        var steep = signal with { Direction = "short", Entry = 52.99m, Stop = 60m, Target = 45m };
        Assert.Contains("short sales are limited", Values(steep, (62m, 63m, 53m, 60m), (56m, 57m, 50m, 51m), SteepKey)[0].Note);
        Assert.False(NextDayStopOrderRules.IsShortSaleLimited(54.01m, 60m));
    }

    /// <summary>Prices between two cents are moved away from the day's range, because orders are placed in whole cents.</summary>
    [Fact]
    public void AnOrderPrice_IsAlwaysAWholeCent()
    {
        var order = StrategySignalTests.Runtime(CalmKey).Definition.Execution.NextDayStopOrder!;
        var day = Calm()[^1] with { High = 100.995m, Low = 98.005m };
        Assert.Equal((101.01m, 97.99m), (order.EntryPrice(false, day), order.EntryPrice(true, day)));
        Assert.Equal((1m, 1m), (order.PriceFactor(false, day, 101.01m), order.PriceFactor(true, day, 97.99m)));
    }

    // A slow rise with ordinary days, and on the last day a quiet one just below the highest price.
    internal static OhlcvBar[] Calm()
    {
        var prices = Enumerable.Range(0, 299).Select(index => 50m + index * 0.3m).Select(price => (price - 0.2m, price + 1m, price - 1m, price, 2_000_000m)).ToList();
        var last = prices[^1].Item4 + 0.3m;
        prices.Add((last - 0.1m, last + 0.4m, last - 0.4m, last, 1_500_000m));
        return StrategySignalTests.Bars("ABC", prices);
    }

    // A flat year, then four steep days, the last with much volume.
    internal static OhlcvBar[] Steep()
    {
        var prices = Enumerable.Range(0, 296).Select(index => 50m + index % 2 * 0.2m).Select(price => (price, price + 0.6m, price - 0.6m, price, 2_000_000m)).ToList();
        for (var close = 53m; close <= 62m; close += 3m) prices.Add((close - 2.5m, close + 0.5m, close - 2.8m, close, close == 62m ? 8_000_000m : 3_000_000m));
        return StrategySignalTests.Bars("ABC", prices);
    }

    private static StockDayCheck Check(string key, OhlcvBar[] bars, bool isFalling = false, bool earningsAhead = false)
    {
        var runtime = StrategySignalTests.Runtime(key);
        var batch = StrategySignalTests.Batch(runtime, bars, isFalling);
        if (earningsAhead) batch = batch with { Earnings = TradingFlow.Data.Earnings.InMemoryEarningsScheduleLookup.Create([new("ABC", new(2026, 12, 31), TradingFlow.Domain.Earnings.EarningsReleaseWindow.Unknown, DateTimeOffset.UnixEpoch)]) };
        return StrategyDayChecker.Check(runtime, StrategySignalTests.Profile(), "ABC", batch, StrategySignalBook.FinalAt(StrategySignalTests.LastDay), isLive: true);
    }

    // The reason with which the shared rule code refuses a day of this shape, or null.
    private static string? Refusal(DailyShapeRules rules, DailyShape? shape)
    {
        var strategy = StrategySignalTests.Runtime(CalmKey).Definition;
        strategy = strategy with { EntryRules = strategy.EntryRules with { DailyShape = rules } };
        var bars = Calm();
        var snapshots = new IndicatorEngine().Compute(bars);
        var signal = new SignalGenerator().CreateTradeSignal(strategy, bars, snapshots, bars.Length - 1)! with { DailyShape = shape };
        return new StrategyDecisionBrain().GetLongEntryRejection(strategy, signal, snapshots[^1], null);
    }

    private static StrategyDefinition ReadText(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"next-day-stop-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(path, yaml);
            return Reader.ReadStrategy(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IReadOnlyList<StrategySignalOutcome> Values(StrategySignal signal, (decimal, decimal, decimal, decimal) own, (decimal, decimal, decimal, decimal) next, string key = CalmKey) =>
        SignalOutcomes.Calculate(signal, StrategySignalTests.Later(signal.Day, own, next), StrategySignalTests.Now, StrategySignalTests.Runtime(key).Definition.Execution);

    private static (string?, decimal) First(StrategySignal signal, (decimal, decimal, decimal, decimal) own, (decimal, decimal, decimal, decimal) next)
    {
        var first = Values(signal, own, next).Single(value => value.Kind == "first");
        return (first.Note, first.Price);
    }
}
