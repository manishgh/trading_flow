using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Application.Preparation;
using TradingFlow.Data.Signals;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Pages;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The nightly strategy checks: rules in words, signals and marks from the shared decision code, and the record that is never changed.</summary>
public sealed class StrategySignalTests : IDisposable
{
    private static readonly string Root = TestRepository.FindRoot();
    private static readonly SimpleYamlReader Reader = new();
    internal static readonly StrategyArtifactCatalog Catalog = new(Root, Path.Combine(Root, "configs", "strategy-catalog.json"), Reader);
    // The last finished day of the fixtures, a Monday.
    internal static readonly DateOnly LastDay = new(2026, 12, 28);
    private readonly string folder = Directory.CreateTempSubdirectory("tf-signals-").FullName;

    /// <summary>
    /// For every strategy of the catalogue and many days: all rules in words are met exactly when the shared decision code refuses nothing, and no refusal comes
    /// from a rule the list has no words for. A new rule without words fails here.
    /// </summary>
    [Fact]
    public void RulesInWords_AgreeWithTheDecision_ForEveryStrategyAndDay()
    {
        var brain = new StrategyDecisionBrain();
        var generator = new SignalGenerator();
        var agreed = new Dictionary<string, (int Met, int Missing)>(StringComparer.Ordinal);
        var series = Enumerable.Range(1, 12).Select(seed => Wander(seed)).Append(Squeeze(false)).Append(NextDayStopSignalTests.Steep()).Append(NextDayStopSignalTests.Calm()).Append(Squeeze(true)).ToArray();
        foreach (var artifact in Catalog.GetSelectable(StrategySelectionMode.DiagnosticReplay).Concat(Catalog.GetSelectable(StrategySelectionMode.SignalsOnly).Where(item => item.ResolvedStrategy.Timeframe == "1d")))
        {
            var strategy = artifact.ResolvedStrategy;
            var isShort = strategy.Direction == "short";
            foreach (var bars in series)
            {
                var snapshots = Days(bars);
                for (var index = 250; index < bars.Length; index++)
                {
                    if (generator.CreateTradeSignal(strategy, bars, snapshots, index) is not { } signal) continue;
                    var volume = StrategyDecisionBrain.ResolveEntryRelativeVolume(strategy, snapshots[index]);
                    var refusal = isShort ? brain.GetShortEntryRejection(strategy, signal, snapshots[index], volume) : brain.GetLongEntryRejection(strategy, signal, snapshots[index], volume);
                    var rules = StrategyRuleReporter.Describe(strategy, signal, snapshots[index]);
                    Assert.True(refusal is null == rules.All(rule => rule.Passed), $"{artifact.Identity.StrategyId} {bars[index].Timestamp:d}: {refusal} / {String.Join("; ", rules.Where(rule => !rule.Passed).Select(rule => rule.Rule))}");
                    Assert.True(rules.All(rule => rule.Rule != "Another rule of the strategy"), $"{artifact.Identity.StrategyId} has a rule without words: {rules[^1].Measured}");
                    var known = agreed.GetValueOrDefault(artifact.Identity.StrategyId);
                    agreed[artifact.Identity.StrategyId] = refusal is null ? (known.Met + 1, known.Missing) : (known.Met, known.Missing + 1);
                }
            }
        }

        Assert.All(agreed.Values, count => Assert.True(count.Missing > 0));
        foreach (var (key, bars) in new[] { ("technical.bollinger-squeeze-breakout@1.2.0", series[^4]), ("technical.bollinger-squeeze-breakdown@1.1.0", series[^1]) })
        {
            var strategy = Runtime(key).Definition;
            var days = Days(bars);
            var last = StrategyRuleReporter.Describe(strategy, generator.CreateTradeSignal(strategy, bars, days, bars.Length - 1)!, days[^1]);
            Assert.True(last.All(rule => rule.Passed), $"{key}: {String.Join("; ", last.Where(rule => !rule.Passed))}");
        }

        Assert.True(agreed["technical.bollinger-squeeze-breakout"].Met > 0);
        Assert.True(agreed["technical.bollinger-squeeze-breakdown"].Met > 0);
        Assert.True(agreed["technical.calm-breakout"].Met > 0);
        Assert.True(agreed["technical.parabolic-short"].Met > 0);
    }

    [Fact]
    public void EveryStrategyOfTheDeskSettings_IsInTheCatalogue_AndNeedsOnlyDailyCandles()
    {
        var names = DeskGroupList.Load(Path.Combine(Root, DeskGroupList.RelativePath)).Groups.SelectMany(group => group.Screens).SelectMany(screen => new[] { screen.Strategy, screen.SymbolsStrategy }).OfType<string>().Distinct().ToArray();
        Assert.Equal(["technical.bollinger-squeeze-breakout@1.2.0", "technical.bollinger-squeeze-breakdown@1.1.0", "technical.minervini-vcp@1.0.0", "technical.calm-breakout@1.1.0", "technical.calm-breakout@1.0.0", "technical.parabolic-short@1.1.0",
            "technical.oneil-canslim@1.0.0", "technical.rubber-band-reclaim@2.0.0", "technical.ema21-trend-pullback@3.1.0"], names);
        var profile = Profile();
        Assert.All(names, name => Assert.Equal(["1d"], RunConfigWriter.ResolveDownloadTimeframes(profile, [Runtime(name).Definition])));
    }

    [Theory]
    [InlineData("technical.bollinger-squeeze-breakout@1.2.0", false)]
    [InlineData("technical.bollinger-squeeze-breakdown@1.1.0", true)]
    public void ADay_IsASignal_OnlyWhenAllRulesAndTheMarketAgree(string strategy, bool isShort)
    {
        var (runtime, market) = (Runtime(strategy), Batch(Runtime(strategy), Squeeze(isShort), isShort));
        var signal = StrategyDayChecker.Check(runtime, Profile(), "ABC", market, StrategySignalBook.FinalAt(LastDay), isLive: true);
        Assert.True(signal.State == "signal", $"{signal.State}: {signal.Missing} {String.Join("; ", signal.Rules.Where(rule => !rule.Passed).Select(rule => $"{rule.Rule} {rule.Measured}"))}");
        Assert.Equal((LastDay, isShort ? "short" : "long"), (signal.Day, signal.Direction));
        Assert.Contains(signal.Rules, rule => rule.Rule.StartsWith("Market: SPY"));
        Assert.All(signal.Rules, rule => Assert.True(rule.Passed));
        var risk = Math.Abs(signal.Entry!.Value - signal.Stop!.Value);
        Assert.Equal(signal.Entry + (isShort ? -1 : 1) * risk * runtime.Definition.ExitRules.TargetRMultiple, signal.Target);
        Assert.Equal(isShort, signal.Stop > signal.Entry);

        // The day before has the same narrow band, but no breakout: it is near, with the price the next close must pass.
        var before = StrategyDayChecker.Check(runtime, Profile(), "ABC", market, StrategySignalBook.FinalAt(Trading(LastDay, -1)), isLive: false);
        Assert.Equal("near", before.State);
        Assert.Equal(Trading(LastDay, -1), before.Day);
        Assert.True(isShort ? before.Entry < before.Close : before.Entry > before.Close);

        // The market is off: no signal, but the stock's own rules are still read.
        var off = StrategyDayChecker.Check(runtime, Profile(), "ABC", Batch(runtime, Squeeze(isShort), !isShort), StrategySignalBook.FinalAt(LastDay), isLive: true);
        Assert.Equal("open", off.State);
        Assert.Single(off.Rules, rule => !rule.Passed);
        Assert.StartsWith("Market:", off.Rules.Single(rule => !rule.Passed).Rule);
    }

    [Theory]
    [InlineData("technical.bollinger-squeeze-breakout@1.2.0", false)]
    [InlineData("technical.bollinger-squeeze-breakdown@1.1.0", true)]
    public void AStockThatReportsSoon_OrWhoseDatesCannotBeRead_IsNoSignal(string strategy, bool isShort)
    {
        var runtime = Runtime(strategy);
        var batch = Batch(runtime, Squeeze(isShort), isShort);
        var soon = Mock.Of<IEarningsScheduleLookup>(lookup => lookup.IsCompleteThrough(It.IsAny<DateOnly>()) == true && lookup.GetKnownUpcomingEarnings("ABC", It.IsAny<DateTimeOffset>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>())
            == new[] { new EarningsScheduleEntry("ABC", Trading(LastDay, 2), EarningsReleaseWindow.Unknown, DateTimeOffset.UnixEpoch) });
        // Dates that cannot be read are asked again; a report that is near is an answer.
        foreach (var (lookup, state) in new[] { (soon, "open"), (null, "missing") })
        {
            var check = StrategyDayChecker.Check(runtime, Profile(), "ABC", batch with { Earnings = lookup }, StrategySignalBook.FinalAt(LastDay), isLive: true);
            Assert.Equal(state, check.State);
            Assert.StartsWith("No earnings within 5 trading days", Assert.Single(check.Rules, rule => !rule.Passed).Rule);
        }
    }

    /// <summary>FRED publishes the VIX close only after the next open. Until then a stock is not refused: it waits, with the prices it would have.</summary>
    [Fact]
    public void AnUnknownVixClose_MakesAStockWait_AndANearStockStaysNear()
    {
        var runtime = Runtime("technical.bollinger-squeeze-breakout@1.2.0");
        var batch = Batch(runtime, Squeeze(false), false);
        StockDayCheck Check(DateOnly lastClose, DateOnly day, bool isFalling = false) => StrategyDayChecker.Check(runtime, Profile(), "ABC", (isFalling ? Batch(runtime, Squeeze(false), true) : batch) with
            { Vix = VixCloseSeries.From(batch.Calendar.Keys.Where(date => IsTrading(date) && date <= lastClose).ToDictionary(date => date, _ => 15m)) }, StrategySignalBook.FinalAt(day), isLive: true);

        var waiting = Check(Trading(LastDay, -1), LastDay);
        var signal = Check(LastDay, LastDay);
        Assert.Equal(("missing", "signal"), (waiting.State, signal.State));
        Assert.Contains("VIX", waiting.Missing);
        Assert.Equal((signal.Entry, signal.Stop, signal.Target), (waiting.Entry, waiting.Stop, waiting.Target));
        var strategy = new StrategyOnLists(runtime, "Swing 1", []);
        var view = SignalPresenter.Present(new(strategy, "list", waiting), 100m);
        Assert.Equal(("waiting", "Maybe long", "warn"), (view.State, view.Label, view.Tone));
        Assert.Contains("FRED", view.Detail);

        var near = Check(Trading(LastDay, -2), Trading(LastDay, -1));
        Assert.Equal("near", near.State);
        Assert.Contains("VIX", near.Missing);
        // A falling market refuses the stock whatever the VIX says, so nothing is asked again.
        var refused = Check(Trading(LastDay, -1), LastDay, isFalling: true);
        Assert.Equal(("open", null), (refused.State, refused.Missing));
    }

    [Fact]
    public void ALoanOfShares_IsARuleOfItsOwn_AndIsNotAskedForPastDays()
    {
        var runtime = Runtime("technical.bollinger-squeeze-breakdown@1.1.0");
        var batch = Batch(runtime, Squeeze(true), true);
        batch = batch with { Stocks = batch.Stocks.ToDictionary(pair => pair.Key, pair => pair.Value with { Eligibility = pair.Value.Eligibility! with { EasyToBorrow = false } }) };
        var check = StrategyDayChecker.Check(runtime, Profile(), "ABC", batch, StrategySignalBook.FinalAt(LastDay), isLive: true);
        Assert.Equal("open", check.State);
        Assert.StartsWith("Shares can easily be borrowed", Assert.Single(check.Rules, rule => !rule.Passed).Rule);
        Assert.Equal("signal", StrategyDayChecker.Check(runtime, Profile(), "ABC", batch, StrategySignalBook.FinalAt(LastDay), isLive: false).State);
    }

    [Fact]
    public void AStockNeedsAsManyDaysAsInABacktest()
    {
        foreach (var key in new[] { "technical.bollinger-squeeze-breakout@1.2.0", "technical.bollinger-squeeze-breakdown@1.1.0", "technical.minervini-vcp@1.0.0", "technical.calm-breakout@1.0.0", "technical.calm-breakout@1.1.0" })
        {
            var runtime = Runtime(key);
            var days = StrategyDayChecker.WarmupDays(runtime.Definition, Profile());
            Assert.Equal(key.Contains("calm") ? 100 : 260, days);
            var isShort = runtime.Definition.Direction == "short";
            StockDayCheck Check(int count) => StrategyDayChecker.Check(runtime, Profile(), "ABC", Batch(runtime, Squeeze(isShort).TakeLast(count).ToArray(), isShort), StrategySignalBook.FinalAt(LastDay), isLive: true);
            Assert.Equal("missing", Check(days - 1).State);
            Assert.NotEqual("missing", Check(days + 1).State);
        }
    }

    [Fact]
    public void AStockWithoutEnoughDays_SaysSo_InsteadOfFailingItsRules()
    {
        var runtime = Runtime("technical.minervini-vcp@1.0.0");
        var check = StrategyDayChecker.Check(runtime, Profile(), "ABC", Batch(runtime, Squeeze(false).TakeLast(30).ToArray(), false), StrategySignalBook.FinalAt(LastDay), isLive: true);
        Assert.Equal("missing", check.State);
        Assert.NotNull(check.Missing);
        Assert.Equal("missing", StrategyDayChecker.Check(runtime, Profile(), "XYZ", Batch(runtime, Squeeze(false), false), StrategySignalBook.FinalAt(LastDay), isLive: true).State);
    }

    [Fact]
    public void ASplitInsideTheLookBack_LeavesTheDayOut_AndIsFoundFromTheTwoPriceBases()
    {
        var bars = Squeeze(false);
        var splitDay = bars[^40].Timestamp;
        var adjusted = bars.ToDictionary(bar => bar.Timestamp, bar => bar.Timestamp < splitDay ? Math.Round(bar.Close / 3m, 2) : bar.Close);
        var day = Assert.Single(StockStrategyEvidenceLoader.SplitDays(bars, adjusted));
        Assert.Empty(StockStrategyEvidenceLoader.SplitDays(bars, bars.ToDictionary(bar => bar.Timestamp, bar => bar.Close)));

        var runtime = Runtime("technical.bollinger-squeeze-breakout@1.2.0");
        StockDayCheck Check(DateOnly split)
        {
            var batch = Batch(runtime, bars, false);
            return StrategyDayChecker.Check(runtime, Profile(), "ABC", batch with { Stocks = batch.Stocks.ToDictionary(pair => pair.Key, pair => pair.Value with { SplitDays = [split] }) }, StrategySignalBook.FinalAt(LastDay), isLive: true);
        }

        Assert.Contains("shares were split", Check(day).Missing);
        Assert.Equal("signal", Check(LastDay.AddDays(-420)).State);
        Assert.Equal("signal", Check(LastDay.AddDays(1)).State);
    }

    [Fact]
    public async Task TheRecord_KeepsTheFirstEntry_AndRefusesChanges()
    {
        var database = Path.Combine(folder, "record.db");
        using var store = new SqliteStrategySignalStore(database);
        var signal = Signal();
        var note = new StrategyDayNote("signal check", "s@1", "", signal.Day, "checked", null, Now);
        Assert.Equal(1, await store.SaveAsync([signal], [note], default));
        Assert.Equal(0, await store.SaveAsync([signal with { Id = Guid.NewGuid(), Entry = 1m }], [note with { Detail = "other" }], default));
        Assert.Equal(1, await store.SaveAsync([signal with { Id = Guid.NewGuid(), StrategyVersion = "2.0.0" }], [], default));

        var value = new StrategySignalOutcome(signal.Id, "day1", 1, signal.Day.AddDays(1), 101.5m, 1.5m, null, Now);
        Assert.Equal(1, await store.SaveOutcomesAsync([value], default));
        Assert.Equal(0, await store.SaveOutcomesAsync([value with { SavedAtUtc = Now.AddDays(1) }], default));
        Assert.Equal(1, await store.SaveOutcomesAsync([value with { Price = 101.4m }], default));
        // A value that returns to the first one is a correction too.
        Assert.Equal(1, await store.SaveOutcomesAsync([value], default));

        using var reopened = new SqliteStrategySignalStore(database);
        var saved = (await reopened.ReadAsync(signal.Day, default)).Single(item => item.Signal.StrategyVersion == "1.0.0");
        Assert.Equal(signal, saved.Signal);
        Assert.Equal(value with { Revision = 3 }, Assert.Single(saved.Outcomes));
        Assert.Equal(note, Assert.Single(await reopened.ReadNotesAsync(signal.Day, default)));
        Assert.Empty(await reopened.ReadAsync(signal.Day.AddDays(1), default));

        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        foreach (var change in new[] { "UPDATE StrategySignals SET Entry = '1'", "DELETE FROM StrategySignals", "UPDATE StrategySignalOutcomes SET Price = '1'", "DELETE FROM StrategyDayNotes" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = change;
            Assert.Contains("never changed", (await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync())).Message);
        }
    }

    [Fact]
    public void LaterPrices_AreMeasuredFromTheNextOpen_AndSayWhenTheOrderIsUnknown()
    {
        var signal = Signal();
        // Signal day, then an open at 101 and days that touch nothing, then one day that touches both lines.
        var quiet = Later(signal.Day, (100, 101, 99, 100), (101, 102, 100, 102), (102, 103, 101, 103));
        var values = SignalOutcomes.Calculate(signal, quiet, Now).ToDictionary(outcome => outcome.Kind);
        Assert.Equal(["open", "day1"], values.Keys);
        Assert.Equal((101m, 0.99m), (values["open"].Price, values["day1"].ReturnPercent));

        Assert.Equal("stop and target on the same day, order unknown; counted as the stop", First(signal, (100, 101, 99, 100), (101, 111, 94, 100)).Note);
        Assert.Equal(("stop", 95m), Touch(signal, (100, 101, 99, 100), (101, 102, 94, 100)));
        Assert.Equal(("target", 110m), Touch(signal, (100, 101, 99, 100), (101, 111, 99, 100)));
        // The open is already beyond the stop: the price is the open, although the target was reached later that day.
        Assert.Equal(("stop, at the open", 93m), Touch(signal, (100, 101, 99, 100), (93, 111, 92, 100)));
        var shorted = signal with { Direction = "short", Stop = 105m, Target = 90m };
        Assert.Equal(("target", 90m), Touch(shorted, (100, 101, 99, 100), (99, 100, 89, 91)));
        Assert.Equal(8.08m, First(shorted, (100, 101, 99, 100), (99, 100, 89, 91), kind: "day1").ReturnPercent);
        // After a split 1:2 all candles are halved, and the saved lines are halved with them.
        var split = First(signal, (50, 50.5m, 49.5m, 50), (50, 51, 47, 50));
        Assert.Equal((47.5m, true), (split.Price, split.Note!.Contains("split")));
        // A dividend lowers all older candles by 1%. The saved lines go down with them, so 94.5 does not touch the stop of 95 (now 94.05).
        Assert.DoesNotContain(SignalOutcomes.Calculate(signal, Later(signal.Day, (99, 100, 98, 99), (99, 100, 94.5m, 99)), Now), outcome => outcome.Kind == "first");
        // An open 3 above the signal's price is more than half the risk of 5: a backtest would refuse to buy there.
        var execution = Runtime("technical.bollinger-squeeze-breakout@1.2.0").Definition.Execution;
        string? Gap(decimal open) => SignalOutcomes.Calculate(signal, Later(signal.Day, (100, 101, 99, 100), (open, 104, 99, 103)), Now, execution).Single(outcome => outcome.Kind == "open").Note;
        Assert.Contains("a backtest would not enter", Gap(103m));
        Assert.Null(Gap(101m));
        // Without the signal's own day nothing can be compared.
        Assert.Empty(SignalOutcomes.Calculate(signal, Later(signal.Day.AddDays(1), (100, 101, 99, 100), (100, 101, 99, 100)), Now));
    }

    [Fact]
    public void BeforeTheOpen_NewsComesFirst_ThenSignals_ThenTheNearestEntries()
    {
        var strategy = new StrategyOnLists(Runtime("technical.minervini-vcp@1.0.0"), "Swing 2", []);
        ListedStockCheck Check(string state, decimal? entry) => new(strategy, "list", new("ABC", LastDay, state, "long", [], null, 100m, entry, null, null, 2m));
        decimal?[] places =
        [
            SignalPresenter.Place(MorningPresenter.NewsPlace, [], 100m), SignalPresenter.Place(0m, [Check("signal", 100m)], 100m), SignalPresenter.Place(900m, [Check("missing", null) with { Check = Check("missing", null).Check with { Rules = [new("Market", false, null, false)], Missing = "VIX" } }], 100m), SignalPresenter.Place(null, [Check("near", 101m)], 100m),
            SignalPresenter.Place(900m, [Check("near", 104m)], 100m), SignalPresenter.Place(MorningPresenter.NewsPlace - 1m, [Check("open", 100m)], 100m), SignalPresenter.Place(3m, [], 100m)
        ];
        Assert.Equal(places.OrderDescending(), places);
        Assert.Null(SignalPresenter.Place(null, [Check("near", null)], 100m));

        var near = SignalPresenter.Present(Check("near", 104m), 100m);
        Assert.Equal(("Near long", "warn", "Swing 2 1.0.0"), (near.Label, near.Tone, near.Name));
        Assert.Contains("above 104.00, 4.0% from the price now", near.Detail);
    }

    [Fact]
    public async Task TheBuyersSkippedStocks_AreNotedOnce_AndAFailureNeverReachesTheBuyer()
    {
        using var store = new SqliteStrategySignalStore(Path.Combine(folder, "buyer.db"));
        var notes = new BuyerNotes(store, NullLogger<BuyerNotes>.Instance);
        var sleeve = new CohortSleeveStatus("midcap_liquid", "Mid-cap", 1m, 0m, "active", null, null, null, false, [],
            [new("skip", "AAA", 0, null, null, "earnings_soon", "skipped"), new("skip", "DDD", 0, null, null, "already_held_in_sleeve", "skipped"), new("buy", "EEE", 0, null, null, "chase_gap_guard (+4.1%)", "skipped"), new("buy", "BBB", 1, 10m, 9m, "ok", "submitted"), new("sell", "CCC", 1, 10m, null, "x", "rejected")], "");
        var status = new CohortPaperStatus(true, false, Now, "regular_execution_window", "", 0m, [sleeve, sleeve with { Cohort = "sp500", State = "entries_off", Actions = [], Detail = "Buying is off." }], "");
        await notes.Queue(status with { MarketWindow = "outside_session" }, default);
        await notes.Queue(status, default);
        await notes.Queue(status, default);
        Assert.Equal(["midcap_liquid AAA earnings_soon", "midcap_liquid EEE chase_gap_guard", "sp500  entries_off"], (await store.ReadNotesAsync(LastDay, default)).Select(note => $"{note.Strategy} {note.Symbol} {note.Reason}"));

        var broken = new Mock<IStrategySignalStore>();
        broken.Setup(item => item.SaveAsync(It.IsAny<IReadOnlyCollection<StrategySignal>>(), It.IsAny<IReadOnlyCollection<StrategyDayNote>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new SqliteException("locked", 5));
        await new BuyerNotes(broken.Object, NullLogger<BuyerNotes>.Instance).Queue(status, default);

        // A database that does not answer must not hold up the buyer: the call returns while the saving still waits.
        var locked = new TaskCompletionSource<int>();
        var slow = new Mock<IStrategySignalStore>();
        slow.Setup(item => item.SaveAsync(It.IsAny<IReadOnlyCollection<StrategySignal>>(), It.IsAny<IReadOnlyCollection<StrategyDayNote>>(), It.IsAny<CancellationToken>())).Returns(locked.Task);
        var saving = new BuyerNotes(slow.Object, NullLogger<BuyerNotes>.Instance).Queue(status, default);
        Assert.False(saving.IsCompleted);
        locked.SetResult(0);
        await saving;
    }

    [Fact]
    public void TheRecordPage_KeepsVersionsAndMonthsApart()
    {
        var signal = Signal();
        var months = SignalRecordModel.Group([(signal, []), (signal with { StrategyVersion = "1.1.0" }, []), (signal with { Day = signal.Day.AddMonths(-1) }, [])],
            [new("signal check", "technical.x@1.0.0", "", signal.Day, "checked", null, Now), new("paper buyer", "sp500", "AAA", signal.Day, "skipped", "x", Now)]);
        Assert.Equal(["sp500 0/1", "technical.x@1.0.0 1/0", "technical.x@1.1.0 1/0", "technical.x@1.0.0 1/0"], months.Select(month => $"{month.Strategy} {month.Signals.Count}/{month.Notes.Count}"));
        Assert.Equal([0, 1, 0, 0], months.Select(month => month.DaysChecked));
    }

    /// <summary>Removes the databases of this test.</summary>
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(folder, recursive: true);
    }

    internal static DateTimeOffset Now => StrategySignalBook.FinalAt(LastDay).AddHours(10);

    internal static BacktestRunConfig Profile() => Reader.ReadBacktestRun(Path.Combine(Root, "configs", "paper", "alpaca-paper.yaml")) with { Intervals = [] };

    internal static AuthorizedRuntimeStrategy Runtime(string key)
    {
        var artifact = Catalog.GetSelectable(StrategySelectionMode.DiagnosticReplay).SingleOrDefault(item => $"{item.Identity.StrategyId}@{item.Identity.SemanticVersion}" == key);
        var mode = artifact is null ? StrategySelectionMode.SignalsOnly : StrategySelectionMode.DiagnosticReplay;
        artifact ??= SignalsOnly(key);
        return new(artifact.Identity, mode, artifact.ResolvedStrategy, artifact.AdmissionProfile);
    }

    // The catalogue's entry of a strategy that only gives signals.
    internal static StrategyArtifact SignalsOnly(string key) =>
        Catalog.GetSelectable(StrategySelectionMode.SignalsOnly).Single(item => $"{item.Identity.StrategyId}@{item.Identity.SemanticVersion}" == key);

    internal static StrategySignal Signal() => new(Guid.NewGuid(), "technical.x", "1.0.0", new string('a', 64), "ABC", "Evening list", LastDay, Now.AddHours(-10), Now, "long", 100.2m, 100m, 95m, 110m, 600.5m, 3, "Mid-cap",
        null, "[]", new string('b', 64));

    private static StrategySignalOutcome First(StrategySignal signal, (decimal, decimal, decimal, decimal) own, (decimal, decimal, decimal, decimal) next, string kind = "first") =>
        SignalOutcomes.Calculate(signal, Later(signal.Day, own, next), Now).Single(outcome => outcome.Kind == kind);

    private static (string?, decimal) Touch(StrategySignal signal, (decimal, decimal, decimal, decimal) own, (decimal, decimal, decimal, decimal) next) => (First(signal, own, next).Note, First(signal, own, next).Price);

    internal static (DateOnly, OhlcvBar)[] Later(DateOnly day, params (decimal Open, decimal High, decimal Low, decimal Close)[] prices) =>
        prices.Select((price, index) => (day.AddDays(index), new OhlcvBar("ABC", Midnight(day.AddDays(index)), "1d", price.Open, price.High, price.Low, price.Close, 1m))).ToArray();

    private static DateTimeOffset Midnight(DateOnly day) => PreparationCalendarAdapter.Utc(day, TimeOnly.MinValue);

    internal static bool IsTrading(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    // The trading day some days before or after another.
    private static DateOnly Trading(DateOnly day, int count)
    {
        for (var step = Math.Sign(count); count != 0;)
        {
            day = day.AddDays(step);
            if (IsTrading(day)) count -= step;
        }

        return day;
    }

    private static DateOnly[] Days(int count) => Enumerable.Range(0, count).Select(index => Trading(LastDay, index - count + 1)).ToArray();

    internal static OhlcvBar[] Bars(string symbol, IReadOnlyList<(decimal Open, decimal High, decimal Low, decimal Close, decimal Volume)> prices) =>
        Days(prices.Count).Zip(prices, (day, price) => new OhlcvBar(symbol, Midnight(day), "1d", price.Open, price.High, price.Low, price.Close, price.Volume, "sip", "raw", null, StrategySignalBook.FinalAt(LastDay))).ToArray();

    // Prices that wander with a trend and change their pace, so that many different rules are met and missed.
    internal static OhlcvBar[] Wander(int seed)
    {
        var random = new Random(seed);
        var (price, prices) = (60m, new List<(decimal, decimal, decimal, decimal, decimal)>());
        for (var index = 0; index < 420; index++)
        {
            var pace = index / 30 % 3 == 0 ? 0.006 : 0.025;
            var open = price;
            price = Math.Max(5m, price * (decimal)(1 + (random.NextDouble() - 0.5 + (seed % 3 - 0.9) * 0.04) * 2 * pace));
            var edge = price * (decimal)(random.NextDouble() * pace);
            prices.Add((open, Math.Max(open, price) + edge * 0.6m, Math.Min(open, price) - edge, price, (decimal)(1 + random.NextDouble() * 3) * 1_000_000m));
        }

        return Bars("ABC", prices);
    }

    // A steady trend with wide days, then 25 quiet days, and on the last day a breakout with much volume.
    internal static OhlcvBar[] Squeeze(bool isShort)
    {
        var side = isShort ? -1m : 1m;
        var prices = new List<(decimal, decimal, decimal, decimal, decimal)>();
        for (var index = 0; index < 299; index++)
        {
            var isQuiet = index >= 274;
            var middle = isQuiet ? 150m + side * 0.02m * (index - 274) : 150m - side * (274 - index) * 0.25m + (index % 8 < 4 ? 4m : -4m);
            var (half, move) = isQuiet ? (2.4m, index % 2 == 0 ? 0.1m : -0.1m) : (4m, 1m);
            prices.Add((middle - move, middle + half, middle - half, middle + move, 2_000_000m));
        }

        var start = prices[^1].Item4;
        var end = start + side * 5m;
        prices.Add((start, Math.Max(start, end) + 0.2m, Math.Min(start, end) - 0.2m, end, 6_000_000m));
        return Bars("ABC", prices);
    }

    // A long rise, a base of 57 days, eight quiet days just below its top, and on the last day a breakout with much volume: what Minervini's rules look for.
    internal static OhlcvBar[] QuietBase()
    {
        var rise = Enumerable.Range(0, 234).Select(index => 50m + index * 50m / 234m).Select(price => (price, price + 1.2m, price - 1.2m, price, 1_000_000m));
        var outer = Enumerable.Range(0, 57).Select(index => (96m, index == 1 ? 100m : 98m, index == 16 ? 85m : 92m, 96m, 1_000_000m));
        var quiet = Enumerable.Repeat((98m, 100m, 96m, 98m, 500_000m), 8);
        return Bars("ABC", [.. rise, .. outer, .. quiet, (100m, 103m, 99.5m, 102.5m, 3_000_000m)]);
    }

    // The indicators of traded prices, which all swing strategies read.
    private static IReadOnlyList<IndicatorSnapshot> Days(OhlcvBar[] bars) => new IndicatorEngine(new MarketEvidenceProfile(MarketEvidenceProfile.ProductionVersion, MarketEvidenceProfile.DefaultLookbackSessions,
        MarketEvidenceProfile.DefaultMinimumValidSamples, "America/New_York", Calendar(), operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" })).Compute(bars);

    internal static Dictionary<DateOnly, MarketSessionSchedule> Calendar() =>
        Enumerable.Range(0, 730).Select(index => LastDay.AddDays(index - 715)).ToDictionary(day => day, day => IsTrading(day) ? MarketSessionSchedule.RegularDay(day) : MarketSessionSchedule.Closed(day));

    // Everything the loader would bring: the stock, SPY and QQQ in a rising or falling market, the VIX and a calendar.
    internal static StockStrategyEvidenceBatch Batch(AuthorizedRuntimeStrategy strategy, OhlcvBar[] bars, bool isFalling)
    {
        OhlcvBar[] Fund(string symbol) => Bars(symbol, Enumerable.Range(0, 200).Select(index => 500m + (isFalling ? -1m : 1m) * index).Select(price => (price, price + 1m, price - 1m, price, 1_000_000m)).ToArray());
        var calendar = Calendar();
        var vix = VixCloseSeries.From(calendar.Keys.Where(IsTrading).ToDictionary(day => day, _ => isFalling ? 30m : 15m));
        var market = new TradingFlow.Engine.Pipeline.TickerMarketState(bars[0].Ticker, new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = Days(bars) });
        var borrow = new TradingFlow.Engine.Execution.AssetTradingEligibility(bars[0].Ticker, true, true, true, Now, Shortable: true, Exchange: "NASDAQ", EasyToBorrow: true);
        var stock = new StockStrategyEvidence(market, [], null, null, null, null, null, RegimeBars: Fund("SPY"), HomeMarketBars: Fund("QQQ"), ListingExchange: "NASDAQ", Eligibility: borrow);
        var none = TradingFlow.Data.Earnings.InMemoryEarningsScheduleLookup.Create([]);
        return new(StrategySignalBook.FinalAt(LastDay), new Dictionary<string, StockStrategyEvidence> { [bars[0].Ticker] = stock }, calendar) { Vix = vix, Earnings = none };
    }
}
