using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Alpaca;
using TradingFlow.Application.Preparation;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.Signals;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The nightly check of the evening lists: when it runs, what it saves, and which candles it asks for.</summary>
public sealed partial class DeskGroupListTests
{
    // Monday 28 December: its candle is final five minutes after midnight in New York, and Tuesday opens at 14:30 UTC.
    private static readonly DateTimeOffset Final = DateTimeOffset.Parse("2026-12-29T05:05:00Z");
    private static readonly DateTimeOffset EveningList = DateTimeOffset.Parse("2026-12-28T21:30:00Z");
    private const string Long = "technical.bollinger-squeeze-breakout@1.2.0";

    /// <summary>The evening list follows the new calm breakout, and only the funds follow the old one, which has no market rule.</summary>
    [Fact]
    public async Task TheFundsOfAList_CanFollowTheirOwnStrategy()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Screens["Calm breakout - quiet near the high (long)"] = ["AAA"];
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        Assert.Equal([Long + " AAA,BBB", "technical.calm-breakout@1.1.0 AAA"], night.Asked.Order());
        Assert.Equal(["technical.calm-breakout@1.0.0 GLD,SLV,USO", "technical.parabolic-short@1.1.0 GLD,SLV,USO"], night.AskedFunds.Order());
    }

    [Fact]
    public async Task Signals_AreSavedOnce_BeforeTheOpen_AlsoAfterARestart()
    {
        await using var night = await Night.CreateAsync();
        // Before the day's candle is final nothing is asked: the evening list belongs to a day that is not finished.
        night.Desk.Clock.Now = Final.AddMinutes(-1);
        await night.Book.RunOnceAsync(default);
        Assert.Empty(night.Asked);

        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        await night.Book.RunOnceAsync(default);
        Assert.Equal([Long + " AAA,BBB"], night.Asked);
        Assert.Equal(["technical.calm-breakout@1.0.0 GLD,SLV,USO", "technical.parabolic-short@1.1.0 GLD,SLV,USO"], night.AskedFunds.Order());
        var saved = Assert.Single(await night.SignalsAsync()).Signal;
        Assert.Equal(("AAA", new DateOnly(2026, 12, 28), "long", "technical.bollinger-squeeze-breakout", "1.2.0"), (saved.Symbol, saved.Day, saved.Direction, saved.StrategyId, saved.StrategyVersion));
        Assert.Equal(StrategySignalTests.Runtime(Long).Identity.ContentSha256, saved.StrategySha256);
        Assert.Equal("signal", Assert.Single(night.Book.Find("AAA")).Check.State);
        Assert.Equal("missing", Assert.Single(night.Book.Find("BBB")).Check.State);
        Assert.Empty(night.Book.Find("CCC"));

        // BBB had no data: it alone is asked again, half an hour later.
        night.Desk.Clock.Now = Final.AddMinutes(29);
        await night.Book.RunOnceAsync(default);
        Assert.Single(night.Asked);
        night.Desk.Clock.Now = Final.AddMinutes(30);
        await night.Book.RunOnceAsync(default);
        Assert.Equal(Long + " BBB", night.Asked[^1]);

        await night.NewBook().RunOnceAsync(default);
        Assert.Single(await night.SignalsAsync());
        Assert.Equal(["technical.bollinger-squeeze-breakdown@1.1.0  checked", Long + "  checked", "technical.calm-breakout@1.1.0  checked", "technical.ema21-trend-pullback@3.1.0  checked",
            "technical.minervini-vcp@1.0.0  checked", "technical.oneil-canslim@1.0.0  checked", "technical.rubber-band-reclaim@2.0.0  checked"], await night.NotesAsync());
    }

    [Fact]
    public async Task AfterTheOpen_NothingCounts_AndTheReasonIsSaved()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Clock.Now = DateTimeOffset.Parse("2026-12-29T14:31:00Z");
        await night.Book.RunOnceAsync(default);
        await night.Book.RunOnceAsync(default);
        Assert.Empty(await night.SignalsAsync());
        Assert.Single(night.Asked);
        // BBB may still answer until two hours after the open, so the lists with open stocks are not finished yet.
        Assert.DoesNotContain(await night.NotesAsync(), note => note.StartsWith(Long));
        night.Desk.Clock.Now = DateTimeOffset.Parse("2026-12-29T16:30:00Z");
        await night.Book.RunOnceAsync(default);
        await night.Book.RunOnceAsync(default);
        Assert.Equal(["technical.bollinger-squeeze-breakdown@1.1.0  not_checked", Long + "  not_checked", Long + " AAA too_late", Long + " BBB no_data", "technical.minervini-vcp@1.0.0  not_checked"],
            (await night.NotesAsync()).Where(note => note.Contains("bollinger") || note.Contains("minervini")));
        Assert.Equal([Long + " AAA,BBB", Long + " BBB"], night.Asked);
    }

    /// <summary>The usual morning: FRED publishes the VIX close eight minutes after the open.</summary>
    [Fact]
    public async Task ALateVixClose_IsAskedForAgain_AndTheSignalIsShownButNotCounted()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Screens[SwingScreens[0]] = ["AAA"];
        night.IsVixKnown = false;
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        var check = Assert.Single(night.Book.Find("AAA")).Check;
        Assert.Equal("missing", check.State);
        Assert.Contains("VIX", check.Missing);

        night.IsVixKnown = true;
        night.Desk.Clock.Now = DateTimeOffset.Parse("2026-12-29T14:39:00Z");
        await night.Book.RunOnceAsync(default);
        Assert.Equal("signal", Assert.Single(night.Book.Find("AAA")).Check.State);
        Assert.Empty(await night.SignalsAsync());
        Assert.Equal([Long + "  checked", Long + " AAA too_late"], (await night.NotesAsync()).Where(note => note.StartsWith(Long)));
        await night.Book.RunOnceAsync(default);
        Assert.Equal(2, night.Asked.Count);
    }

    [Fact]
    public async Task AFailedRound_KeepsTheOtherStocks_AndClassSharesFindTheirCandles()
    {
        await using var night = await Night.CreateAsync();
        // Three rounds of at most 25 stocks; the second one contains the stock that cannot be loaded.
        night.Desk.Screens[SwingScreens[0]] = [.. Enumerable.Range(0, 24).Select(index => $"B{index:00}"), "AAA", "FAIL", "ZZZ.B"];
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        Assert.Single(await night.SignalsAsync());
        Assert.Contains("could not be loaded", Assert.Single(night.Book.Find("FAIL")).Check.Missing);
        night.Desk.Screens[SwingScreens[0]] = ["AAA.B"];
        night.Desk.ForgetLists();
        night.Desk.SavedAt = EveningList.AddMinutes(1);
        night.Desk.Clock.Now = Final.AddMinutes(5);
        await night.NewBook().RunOnceAsync(default);
        Assert.Equal(Long + " AAA-B", night.Asked[^1]);
        Assert.Equal(["AAA", "AAA.B"], (await night.SignalsAsync()).Select(item => item.Signal.Symbol).Order());
    }

    [Fact]
    public async Task ARenamedScreen_AndDaysWithoutTheSite_AreNoted()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        var screen = (await night.Desk.Presets.ListAsync(TradingFlow.Web.Services.Wishlists.ScreenerScope.Swing, default)).Single(item => item.Name == SwingScreens[0]);
        await night.Desk.Presets.DeleteAsync(screen.Id, default);
        // The site was off on Tuesday and Wednesday; the next check is after Thursday, 31 December.
        night.Desk.Clock.Now = Final.AddDays(3);
        night.Desk.SavedAt = EveningList.AddDays(3);
        night.Desk.ForgetLists();
        await night.NewBook().RunOnceAsync(default);
        var notes = await night.DatedNotesAsync();
        Assert.Contains("2026-12-31 " + Long + "  lost_screen", notes);
        Assert.Equal(["2026-12-29 " + Long + "  not_checked", "2026-12-30 " + Long + "  not_checked"], notes.Where(note => note.Contains(Long) && note.EndsWith("not_checked")));
    }

    [Fact]
    public async Task ChartMarks_AreTheDaysTheCheckCallsSignals_AndAnIncompleteAnswerIsNotKept()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Clock.Now = Final;
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions { Clock = night.Desk });
        using var reader = new SignalMarkReader(night.Book, night.Loader, night.Profiles, cache, night.Desk.Clock);
        Assert.Null(await reader.ReadAsync("AAA", "technical.other@1.0.0", default));
        night.IsVixKnown = false;
        Assert.Empty((await reader.ReadAsync("AAA", Long, default))!.Marks);
        Assert.Contains("could not be checked", (await reader.ReadAsync("AAA", Long, default))!.Note);
        Assert.Single(night.Asked);
        night.IsVixKnown = true;
        night.Desk.Clock.Now = Final.AddMinutes(6);
        var marks = await reader.ReadAsync("AAA", Long, default);
        Assert.Equal(new DateOnly(2026, 12, 28), Assert.Single(marks!.Marks).Day);
        Assert.Equal("long", marks.Direction);
        // No fixed first day: the marks go back two years from today.
        Assert.StartsWith("Days since 29 Dec 2024 ", marks.Note);
        Assert.True(night.LastLookbackDays > SignalMarkReader.DaysBack);
        // Old days that can never be checked do not make the page load everything again after five minutes.
        Assert.Contains("could not be checked", marks.Note);
        var asked = night.Asked.Count;
        night.Desk.Clock.Now = Final.AddHours(1);
        await reader.ReadAsync("AAA", Long, default);
        Assert.Equal(asked, night.Asked.Count);
    }

    [Fact]
    public async Task AMissingEveningList_IsNoted_AndAnOldOneIsNotUsed()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Screens[SwingScreens[0]] = null;
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        Assert.Empty(night.Asked);
        Assert.DoesNotContain(await night.NotesAsync(), note => note.StartsWith(Long));

        // The list of the evening before says nothing about this day.
        night.Desk.Screens[SwingScreens[0]] = ["AAA"];
        night.Desk.SavedAt = EveningList.AddDays(-4);
        night.Desk.ForgetLists();
        await night.Book.RunOnceAsync(default);
        // The list may still be saved until two hours after the open.
        night.Desk.Clock.Now = DateTimeOffset.Parse("2026-12-29T16:29:00Z");
        await night.Book.RunOnceAsync(default);
        Assert.DoesNotContain(Long + "  no_list", await night.NotesAsync());
        night.Desk.Clock.Now = DateTimeOffset.Parse("2026-12-29T16:30:00Z");
        await night.Book.RunOnceAsync(default);
        Assert.Empty(night.Asked);
        Assert.Contains(Long + "  no_list", await night.NotesAsync());
    }

    [Fact]
    public async Task AFailedSave_IsRepeatedAlone_AndTheDeskShowsTheResultsMeanwhile()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Screens[SwingScreens[0]] = ["AAA"];
        night.Desk.Clock.Now = Final;
        night.IsStoreLocked = true;
        await night.Book.RunOnceAsync(default);
        await night.Book.RunOnceAsync(default);
        Assert.Equal("signal", Assert.Single(night.Book.Find("AAA")).Check.State);
        Assert.Empty(await night.SignalsAsync());
        night.IsStoreLocked = false;
        await night.Book.RunOnceAsync(default);
        await night.Book.RunOnceAsync(default);
        Assert.Single(await night.SignalsAsync());
        Assert.Contains(Long + "  checked", await night.NotesAsync());
        Assert.Equal([Long + " AAA"], night.Asked);
    }

    [Fact]
    public async Task ANightWithoutAnyAnswer_IsNotCalledChecked()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Screens[SwingScreens[0]] = ["FAIL"];
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        Assert.DoesNotContain(await night.NotesAsync(), note => note.StartsWith(Long));
        night.Desk.Clock.Now = DateTimeOffset.Parse("2026-12-29T16:30:00Z");
        await night.Book.RunOnceAsync(default);
        Assert.Equal([Long + "  not_checked", Long + " FAIL no_data"], (await night.NotesAsync()).Where(note => note.StartsWith(Long)));
    }

    /// <summary>Alpaca lists class shares with a dot; under the hyphen of the candles it does not know them, and their exchange would stay unknown.</summary>
    [Fact]
    public async Task ClassShares_AreLookedUpUnderAlpacasName()
    {
        var broker = new Mock<Engine.Execution.IAssetTradingEligibilityProvider>();
        await StockStrategyEvidenceLoader.ReadListingAsync(broker.Object, "BRK-B", default);
        broker.Verify(item => item.GetEligibilityAsync("BRK.B", default), Times.Once);
    }

    /// <summary>The later prices come once a day, for a class share too, and only from finished days.</summary>
    [Fact]
    public async Task TheOutcomeWriter_AddsFinishedDays_OnceADay()
    {
        await using var night = await Night.CreateAsync();
        night.Desk.Screens[SwingScreens[0]] = ["AAA.B"];
        night.Desk.Clock.Now = Final;
        await night.Book.RunOnceAsync(default);
        var signal = Assert.Single(await night.SignalsAsync()).Signal;
        var folder = Directory.CreateTempSubdirectory("tf-signal-outcomes-").FullName;
        try
        {
            var requests = new List<string>();
            var bars = StrategySignalTests.Squeeze(false);
            var next = Enumerable.Range(1, 2).Select(count => bars[^1] with { Timestamp = bars[^1].Timestamp.AddDays(count), Open = signal.Entry, High = signal.Entry + 0.5m, Low = signal.Entry - 0.5m, Close = signal.Entry * 1.001m });
            using var handler = new Candles(requests, (_, _) => [.. bars, .. next]);
            using var writer = new SignalOutcomeWriter(night.Store, Factory(handler, folder), night.Profiles, StrategySignalTests.Catalog, night.Desk.Clock, NullLogger<SignalOutcomeWriter>.Instance);
            // On Tuesday nothing after the signal is finished yet.
            await writer.RunOnceAsync(default);
            Assert.Empty(Assert.Single(await night.SignalsAsync()).Outcomes);
            // Wednesday shortly after midnight: Tuesday is finished, Wednesday's own candle must not count.
            night.Desk.Clock.Now = Final.AddDays(1);
            await writer.RunOnceAsync(default);
            await writer.RunOnceAsync(default);
            Assert.Equal(["AAA.B 1Day all", "AAA.B 1Day all"], requests);
            var outcomes = Assert.Single(await night.SignalsAsync()).Outcomes;
            Assert.Equal([("day1", (decimal?)0.1m), ("open", null)], outcomes.Select(outcome => (outcome.Kind, outcome.ReturnPercent)).Order());
            Assert.All(outcomes, outcome => Assert.Equal(new DateOnly(2026, 12, 29), outcome.Day));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A stop order's later prices start from its fill; a day that did not reach it ends the record, and a strategy that was removed keeps its values.</summary>
    [Fact]
    public async Task TheOutcomeWriter_FollowsAStopOrder_AndLeavesRemovedStrategiesAlone()
    {
        await using var night = await Night.CreateAsync();
        var folder = Directory.CreateTempSubdirectory("tf-stop-outcomes-").FullName;
        try
        {
            StrategySignal Order(string symbol, string strategy) => StrategySignalTests.Signal() with { Id = Guid.NewGuid(), Symbol = symbol, StrategyId = strategy, Entry = 101m, Stop = 96m, Target = 111m };
            await night.Store.SaveAsync([Order("AAA", "technical.calm-breakout"), Order("BBB", "technical.calm-breakout"), Order("AAA", "technical.removed")], [], default);
            var requests = new List<string>();
            using var handler = new Candles(requests, (symbol, _) => StrategySignalTests.Bars(symbol, [(99m, 100.99m, 98m, 100m, 1m)])
                .SelectMany(bar => new[] { bar, bar with { Timestamp = bar.Timestamp.AddDays(1), Open = 100m, High = symbol == "AAA" ? 103m : 100.9m, Low = 99m, Close = 100.5m } }).ToArray());
            using var writer = new SignalOutcomeWriter(night.Store, Factory(handler, folder), night.Profiles, StrategySignalTests.Catalog, night.Desk.Clock, NullLogger<SignalOutcomeWriter>.Instance);
            night.Desk.Clock.Now = Final.AddDays(1);
            await writer.RunOnceAsync(default);
            var saved = (await night.SignalsAsync()).ToDictionary(item => (item.Signal.Symbol, item.Signal.StrategyId), item => item.Outcomes);
            Assert.Equal(101m, saved[("AAA", "technical.calm-breakout")].Single(outcome => outcome.Kind == "open").Price);
            Assert.True(SignalOutcomes.IsWithoutEntry(Assert.Single(saved[("BBB", "technical.calm-breakout")])));
            Assert.Empty(saved[("AAA", "technical.removed")]);

            // The stock whose order was not reached is not asked for again.
            requests.Clear();
            night.Desk.Clock.Now = Final.AddDays(2);
            await writer.RunOnceAsync(default);
            Assert.All(requests, request => Assert.DoesNotContain("BBB", request));
            Assert.NotEmpty(requests);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The site's own provider with made-up answers instead of Alpaca.
    private static PaperRuntimeFactory Factory(Candles handler, string folder) => new(new AlpacaCredentialProvider(new ConfigurationBuilder().Build()), new ProjectPaths(TestRepository.FindRoot()),
        rawArchiveWriter: new FileSystemRawArchiveWriter(new RawArchiveOptions(folder)), dataProviders: new ConfiguredDataProviders(
            () => AlpacaOptions.Create(ProductionProfile.Paper) with { KeyId = "test-key", SecretKey = "test-secret" }, () => null, createHttpClient: () => new HttpClient(handler, disposeHandler: false)));

    /// <summary>
    /// The candles must have the prices the strategy was tested with. With other prices the shared decision code refuses every stock, and nobody would see a signal.
    /// </summary>
    [Fact]
    public async Task TheLoader_AsksForTradedDailyPrices_AndTheDecisionAcceptsThem()
    {
        var folder = Directory.CreateTempSubdirectory("tf-signal-loader-").FullName;
        try
        {
            var requests = new List<string>();
            var bars = StrategySignalTests.Squeeze(false);
            var splitDay = bars[^30].Timestamp;
            using var handler = new Candles(requests, (symbol, adjustment) => symbol switch
            {
                "AAA" => bars,
                // Two old shares became one new share 30 days ago; prices adjusted for splits show no jump.
                "BBB" => bars.Select(bar => adjustment == "raw" && bar.Timestamp < splitDay ? bar with { Open = bar.Open / 2, High = bar.High / 2, Low = bar.Low / 2, Close = bar.Close / 2 } : bar).ToArray(),
                _ => StrategySignalTests.Bars(symbol, Enumerable.Range(0, 280).Select(index => 400m + index).Select(price => (price, price + 1m, price - 1m, price, 1_000_000m)).ToArray())
            });
            var vix = Mock.Of<IVixCloseSource>(source => source.LoadSinceAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()) == Task.FromResult(VixCloseSeries.From(bars.ToDictionary(bar => DateOnly.FromDateTime(bar.Timestamp.UtcDateTime), _ => 15m))));
            var candles = new Mock<ICandleStore>(MockBehavior.Strict);
            var loader = new StockStrategyEvidenceLoader(Factory(handler, folder), candles.Object, new CandidateWorkflowTestClock(Final), vix);
            var strategy = StrategySignalTests.Runtime(Long);
            var profile = StrategySignalTests.Profile();
            // Without a broker no request leaves this test; the exchange stays unknown, which only the rule for Nasdaq stocks needs.
            var batch = await loader.LoadAsync(profile with { Execution = profile.Execution with { Broker = "none" } }, strategy, ["AAA", "BBB"], default);

            Assert.All(requests.Where(request => request.Contains("AAA") || request.Contains("SPY")), request => Assert.Contains("1Day", request));
            Assert.Equal(["all", "raw"], requests.Where(request => request.Contains("AAA")).Select(request => request.Split(' ')[^1]).Distinct().Order());
            Assert.All(requests.Where(request => request.Contains("SPY")), request => Assert.EndsWith(" raw", request));
            Assert.Empty(batch.Stocks["AAA"].SplitDays);
            Assert.Equal(DateOnly.FromDateTime(splitDay.UtcDateTime), Assert.Single(batch.Stocks["BBB"].SplitDays));

            // No earnings dates are stored here; without them the stock would only wait.
            batch = batch with { Earnings = TradingFlow.Data.Earnings.InMemoryEarningsScheduleLookup.Create([]) };
            var check = StrategyDayChecker.Check(strategy, profile, "AAA", batch, Final, isLive: true);
            Assert.True(check.State != "missing", check.Missing);
            Assert.All(check.Rules.Where(rule => !rule.Rule.StartsWith("Market:") && !rule.Rule.StartsWith("No earnings")), rule => Assert.True(rule.Passed, $"{rule.Rule}: {rule.Measured}"));
            Assert.Contains("shares were split", StrategyDayChecker.Check(strategy, profile, "BBB", batch, Final, isLive: true).Missing);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // The real store, except that nothing can be saved while it is locked.
    private static IStrategySignalStore Lockable(IStrategySignalStore store, Func<bool> isLocked)
    {
        var guarded = new Mock<IStrategySignalStore>();
        guarded.Setup(item => item.SaveAsync(It.IsAny<IReadOnlyCollection<StrategySignal>>(), It.IsAny<IReadOnlyCollection<StrategyDayNote>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<StrategySignal> signals, IReadOnlyCollection<StrategyDayNote> notes, CancellationToken token) =>
                isLocked() && signals.Count + notes.Count > 0 ? throw new InvalidOperationException("The database is locked.") : store.SaveAsync(signals, notes, token));
        guarded.Setup(item => item.SaveOutcomesAsync(It.IsAny<IReadOnlyCollection<StrategySignalOutcome>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<StrategySignalOutcome> outcomes, CancellationToken token) => store.SaveOutcomesAsync(outcomes, token));
        guarded.Setup(item => item.ReadAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>())).Returns((DateOnly since, CancellationToken token) => store.ReadAsync(since, token));
        guarded.Setup(item => item.ReadNotesAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>())).Returns((DateOnly since, CancellationToken token) => store.ReadNotesAsync(since, token));
        return guarded.Object;
    }

    /// <summary>The evening of 28 December with one squeeze breakout, AAA, and one stock without candles, BBB.</summary>
    private sealed class Night : IAsyncDisposable
    {
        private readonly string folder = Directory.CreateTempSubdirectory("tf-signal-book-").FullName;
        private readonly Mock<IStockStrategyEvidenceLoader> loader = new();
        private readonly Mock<IPreparationCalendar> calendar = new();
        private readonly SqliteStrategySignalStore store;
        private readonly ConfigCatalogService profiles;

        private Night(Desk desk)
        {
            Desk = desk;
            desk.SavedAt = EveningList;
            desk.Screens[SwingScreens[0]] = ["AAA", "BBB"];
            store = new(Path.Combine(folder, "signals.db"));
            var root = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            profiles = new(new ProjectPaths(root), reader, StrategySignalTests.Catalog, new StrategyExperimentArtifactStore(Path.Combine(folder, "experiments"), StrategySignalTests.Catalog, reader, AtomicFileArtifactWriter.Instance),
                Mock.Of<IStrategyAuthorizationPolicy>());
            calendar.Setup(item => item.LoadAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>())).ReturnsAsync((DateOnly start, DateOnly end, CancellationToken _) =>
                new PreparationCalendar(Now, "test", Enumerable.Range(0, end.DayNumber - start.DayNumber + 1).Select(start.AddDays).Select(day =>
                    new PreparationSession(day, StrategySignalTests.IsTrading(day), PreparationCalendarAdapter.Utc(day, new(9, 30)), PreparationCalendarAdapter.Utc(day, new(16, 0)))).ToArray()));
            loader.Setup(item => item.LoadAsync(It.IsAny<BacktestRunConfig>(), It.IsAny<AuthorizedRuntimeStrategy>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<DateTimeOffset?>()))
                .ReturnsAsync((BacktestRunConfig profile, AuthorizedRuntimeStrategy strategy, IReadOnlyList<string> symbols, CancellationToken _, DateTimeOffset? _) =>
                {
                    LastLookbackDays = profile.TimeWindow.WarmupLookbackDays;
                    (symbols.Contains("GLD") ? AskedFunds : Asked).Add($"{strategy.Identity.StrategyId}@{strategy.Identity.SemanticVersion} {String.Join(',', symbols)}");
                    // Every candle carries the name of its stock, as Alpaca returns it.
                    StockStrategyEvidenceBatch BatchOf(string symbol) => StrategySignalTests.Batch(strategy, StrategySignalTests.Squeeze(false).Select(bar => bar with { Ticker = symbol }).ToArray(), false);
                    var batch = BatchOf("AAA");
                    if (symbols.Contains("FAIL")) throw new HttpRequestException("Alpaca did not answer.");
                    if (!IsVixKnown) batch = batch with { Vix = VixCloseSeries.From(new Dictionary<DateOnly, decimal> { [new(2026, 1, 2)] = 15m }) };
                    return batch with { Stocks = symbols.Where(symbol => symbol.StartsWith("AAA", StringComparison.Ordinal)).ToDictionary(symbol => symbol, symbol => BatchOf(symbol).Stocks[symbol]) };
                });
            Book = NewBook();
        }

        public Desk Desk { get; }

        /// <summary>Strategy and stocks of each request for candles.</summary>
        public List<string> Asked { get; } = [];

        /// <summary>The same for the fixed funds of the third swing entry, which are checked besides its lists.</summary>
        public List<string> AskedFunds { get; } = [];

        /// <summary>How many days back the newest request for candles went.</summary>
        public int LastLookbackDays { get; private set; }

        public StrategySignalBook Book { get; }

        public IStockStrategyEvidenceLoader Loader => loader.Object;

        public ConfigCatalogService Profiles => profiles;

        public IStrategySignalStore Store => store;

        /// <summary>True while another program keeps the database locked.</summary>
        public bool IsStoreLocked { get; set; }

        /// <summary>False while FRED has not published the VIX close.</summary>
        public bool IsVixKnown { get; set; } = true;

        public static async Task<Night> CreateAsync() => new(await Desk.CreateAsync());

        // A new book knows nothing of the last one, like after a restart.
        public StrategySignalBook NewBook() => new(Desk.Sources, StrategySignalTests.Catalog, profiles, loader.Object, calendar.Object, Lockable(store, () => IsStoreLocked), Desk.Facts, Desk.Clock, NullLogger<StrategySignalBook>.Instance);

        public Task<IReadOnlyList<(Domain.Signals.StrategySignal Signal, IReadOnlyList<Domain.Signals.StrategySignalOutcome> Outcomes)>> SignalsAsync() => store.ReadAsync(DateOnly.MinValue, default);

        public async Task<string[]> NotesAsync() => (await store.ReadNotesAsync(DateOnly.MinValue, default)).Select(note => $"{note.Strategy} {note.Symbol} {note.Reason}").Order(StringComparer.Ordinal).ToArray();

        public async Task<string[]> DatedNotesAsync() => (await store.ReadNotesAsync(DateOnly.MinValue, default)).Select(note => $"{note.Day:yyyy-MM-dd} {note.Strategy} {note.Symbol} {note.Reason}").Order(StringComparer.Ordinal).ToArray();

        public async ValueTask DisposeAsync()
        {
            store.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            await Desk.DisposeAsync();
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Answers Alpaca's calendar and candles, and notes stocks, candle size and price basis of each request.</summary>
    private sealed class Candles(List<string> requests, Func<string, string, IReadOnlyList<OhlcvBar>> read) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            object body;
            if (request.RequestUri.AbsolutePath.EndsWith("/v2/calendar"))
            {
                var (start, end) = (DateOnly.Parse(query["start"]!, CultureInfo.InvariantCulture), DateOnly.Parse(query["end"]!, CultureInfo.InvariantCulture));
                body = Enumerable.Range(0, end.DayNumber - start.DayNumber + 1).Select(start.AddDays).Where(StrategySignalTests.IsTrading).Select(day => new { date = day.ToString("yyyy-MM-dd"), open = "09:30", close = "16:00" });
            }
            else
            {
                lock (requests) requests.Add($"{query["symbols"]} {query["timeframe"]} {query["adjustment"]}");
                var start = DateTimeOffset.Parse(query["start"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                body = new
                {
                    bars = query["symbols"]!.Split(',').ToDictionary(symbol => symbol, symbol => read(symbol, query["adjustment"]!).Where(bar => bar.Timestamp >= start)
                        .Select(bar => new { t = bar.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), o = bar.Open, h = bar.High, l = bar.Low, c = bar.Close, v = bar.Volume })),
                    next_page_token = (string?)null
                };
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
        }
    }
}
