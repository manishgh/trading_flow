using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.Signals;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The opening-range check during the day: when it asks for candles, what it records, and what it leaves out.</summary>
public sealed partial class DeskGroupListTests
{
    private static readonly decimal[] BreakoutDay = [100.2m, 100.4m, 100.6m, 100.5m, 101.0m, 103.0m];

    [Fact]
    public async Task ABreakout_IsRecordedOnce_InTheFiveMinutesAfterItsCandle()
    {
        await using var day = await TradingDay.CreateAsync();
        // Before the first candle of the day nothing is asked for it.
        await day.CheckAsync("09:52:05");
        await day.CheckAsync("09:52:30");
        Assert.Equal(1, day.Requests);
        Assert.Equal("near", Assert.Single(day.Book.Find("QQQ")).Check.State);
        Assert.Empty(day.Book.Find("AAPL"));

        // The candle of 09:50 ends at 09:55 and is asked for ten seconds later.
        await day.CheckAsync("09:55:09");
        Assert.Equal(1, day.Requests);
        await day.CheckAsync("09:55:10");
        await day.CheckAsync("09:55:20");
        Assert.Equal(2, day.Requests);
        var signals = await day.SignalsAsync();
        Assert.Equal(["QQQ", "TQQQ"], signals.Select(item => item.Signal.Symbol).Order());
        Assert.All(signals, item => Assert.Equal((OpeningRangeSignalTests.At("09:55"), "long", 101.0m, 100.4m), (item.Signal.DecidedAtUtc, item.Signal.Direction, item.Signal.Entry, item.Signal.Stop)));
        Assert.Equal("signal", Assert.Single(day.Book.Find("TQQQ")).Check.State);
        Assert.Empty(await day.NotesAsync());

        // The next candle shows the entry price and the target; a restart records nothing twice.
        await day.NewBook().RunOnceAsync(default);
        await day.CheckAsync("10:00:10");
        signals = await day.SignalsAsync();
        Assert.Equal(2, signals.Count);
        Assert.All(signals, item => Assert.Equal([("first", 102.8m, "target at 10:00"), ("open", 101.0m, null)], item.Outcomes.OrderBy(outcome => outcome.Kind).Select(outcome => (outcome.Kind, outcome.Price, outcome.Note))));

        // Its mark sits on the candle that broke out, and the page asks again every minute.
        var marks = day.Book.ReadMarks("QQQ", OpeningRangeSignalTests.Key)!;
        Assert.Equal((60, OpeningRangeSignalTests.At("09:50"), "long"), (marks.RefreshSeconds, Assert.Single(marks.Marks).AtUtc!.Value, marks.Marks[0].Direction));
        Assert.Null(day.Book.ReadMarks("QQQ", "technical.minervini-vcp@1.0.0"));
    }

    [Fact]
    public async Task ABreakoutSeenTooLate_IsNamed_AndNotCounted()
    {
        await using var day = await TradingDay.CreateAsync();
        await day.CheckAsync("10:00:10");
        Assert.Empty(await day.SignalsAsync());
        Assert.Equal(["QQQ too_late 09:55", "TQQQ too_late 09:55"], await day.NotesAsync());
        await day.NewBook().RunOnceAsync(default);
        Assert.Equal(2, (await day.NotesAsync()).Length);
    }

    [Fact]
    public async Task TheEndOfTheDay_SaysWhetherItWasWatched()
    {
        await using var day = await TradingDay.CreateAsync();
        // Weekend and night: the last trading day stays on the desk, but it was not watched.
        await day.CheckAsync("16:00:10");
        Assert.Contains(" not_checked", await day.NotesAsync());
        await day.CheckAsync("20:00:00");
        Assert.Equal(1, day.Requests);

        await using var watched = await TradingDay.CreateAsync();
        await watched.CheckAsync("09:52:00");
        await watched.CheckAsync("16:00:10");
        Assert.Equal([" checked"], (await watched.NotesAsync()).Where(note => note.StartsWith(' ')));
        // A restart in the evening saw nothing of the day, but it does not take the note back.
        await watched.CheckAsync("17:00:00");
        await watched.NewBook().RunOnceAsync(default);
        Assert.Equal([" checked"], (await watched.NotesAsync()).Where(note => note.StartsWith(' ')));
    }

    [Fact]
    public async Task AMissingCandle_IsAskedForOnceAMinute_AlsoAfterAFailure()
    {
        await using var day = await TradingDay.CreateAsync();
        day.IsRefused = true;
        await day.CheckAsync("09:52:00");
        await day.CheckAsync("09:52:10");
        Assert.Empty(day.Book.Find("QQQ"));
        Assert.Equal(1, day.Requests);
        day.IsRefused = false;
        await day.CheckAsync("09:53:00");
        Assert.NotEmpty(day.Book.Find("QQQ"));
        var requests = day.Requests;
        // Alpaca is late with the candle that ended at 09:55.
        day.Late = TimeSpan.FromMinutes(5);
        await day.CheckAsync("09:55:10");
        await day.CheckAsync("09:55:40");
        Assert.Equal(requests + 1, day.Requests);
        day.Late = TimeSpan.Zero;
        await day.CheckAsync("09:56:10");
        Assert.Equal(requests + 2, day.Requests);
        Assert.Equal(2, (await day.SignalsAsync()).Count);
    }

    [Fact]
    public async Task ALockedDatabase_DelaysOnlyTheSave()
    {
        await using var day = await TradingDay.CreateAsync();
        day.IsStoreLocked = true;
        await day.CheckAsync("09:55:10");
        Assert.Equal("signal", Assert.Single(day.Book.Find("QQQ")).Check.State);
        Assert.Empty(await day.SignalsAsync());
        day.IsStoreLocked = false;
        await day.CheckAsync("09:55:20");
        await day.CheckAsync("09:56:10");
        await day.CheckAsync("09:57:20");
        Assert.Equal(2, (await day.SignalsAsync()).Count);
        Assert.Equal(1, day.Requests);
    }

    [Fact]
    public async Task ACandleThatComesLate_DoesNotSaveAWrongEntryPrice()
    {
        await using var day = await TradingDay.CreateAsync();
        await day.CheckAsync("09:55:10");
        day.Gap = OpeningRangeSignalTests.At("09:55");
        await day.CheckAsync("10:05:10");
        Assert.All(await day.SignalsAsync(), item => Assert.Empty(item.Outcomes));
        day.Gap = null;
        await day.CheckAsync("10:10:10");
        Assert.All(await day.SignalsAsync(), item => Assert.Equal(101.0m, item.Outcomes.Single(outcome => outcome.Kind == "open").Price));
    }

    [Fact]
    public async Task OneFailedStock_IsAskedForAgain()
    {
        await using var day = await TradingDay.CreateAsync();
        day.Without = "TQQQ";
        await day.CheckAsync("09:55:10");
        Assert.Equal("QQQ", Assert.Single(await day.SignalsAsync()).Signal.Symbol);
        day.Without = null;
        await day.CheckAsync("09:56:10");
        Assert.Equal(2, (await day.SignalsAsync()).Count);
        Assert.Equal("signal", Assert.Single(day.Book.Find("TQQQ")).Check.State);
        Assert.Empty(await day.NotesAsync());
    }

    [Fact]
    public async Task ADayWithoutAnyCandles_IsNotCalledChecked()
    {
        await using var day = await TradingDay.CreateAsync();
        day.Late = TimeSpan.FromDays(200);
        await day.CheckAsync("09:52:00");
        await day.CheckAsync("16:29:30");
        Assert.Empty(await day.NotesAsync());
        // Nothing is asked any longer, but the day is ended.
        var requests = day.Requests;
        await day.CheckAsync("16:30:10");
        Assert.Equal(requests, day.Requests);
        Assert.Equal([" not_checked", "QQQ no_data", "TQQQ no_data"], await day.NotesAsync());
    }

    /// <summary>A strategy for fixed stocks needs such stocks, and it cannot also be the one for a list.</summary>
    [Theory]
    [InlineData("bollinger-squeeze", "technical.calm-breakout@1.0.0", "has no such stocks")]
    [InlineData("calm-and-parabolic", "technical.minervini-vcp@1.0.0", "for lists and for fixed stocks only")]
    public void AStrategyForFixedStocks_IsRefusedWhereItCannotBeMeant(string key, string strategy, string reason)
    {
        var path = Path.GetTempFileName();
        try
        {
            var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepository.FindRoot(), DeskGroupList.RelativePath)))!;
            settings["groups"]!.AsArray().Single(group => (string?)group!["key"] == key)!["screens"]![0]!["symbolsStrategy"] = strategy;
            File.WriteAllText(path, settings.ToJsonString());
            Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => DeskGroupList.Load(path)).Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>One strategy in two groups would leave the second group's stocks unchecked, so the settings are refused.</summary>
    [Fact]
    public void ASameDayStrategy_BelongsToOneGroup()
    {
        var path = Path.GetTempFileName();
        try
        {
            var settings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(TestRepository.FindRoot(), DeskGroupList.RelativePath)))!;
            var copy = settings["groups"]!.AsArray().Single(group => group!["strategy"] is not null)!.DeepClone();
            copy["key"] = "second";
            settings["groups"]!.AsArray().Add(copy);
            File.WriteAllText(path, settings.ToJsonString());
            Assert.Contains("more than one group", Assert.Throws<InvalidDataException>(() => DeskGroupList.Load(path)).Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>One trading day whose candles appear as the clock moves on.</summary>
    private sealed class TradingDay : IAsyncDisposable
    {
        private readonly string folder = Directory.CreateTempSubdirectory("tf-intraday-").FullName;
        private readonly Mock<IStockStrategyEvidenceLoader> loader = new();
        private readonly Mock<IPreparationCalendar> calendar = new();
        private readonly SqliteStrategySignalStore store;
        private readonly ConfigCatalogService profiles;
        private readonly Desk desk;

        private TradingDay(Desk desk)
        {
            this.desk = desk;
            store = new(Path.Combine(folder, "signals.db"));
            var reader = new SimpleYamlReader();
            profiles = new(new ProjectPaths(TestRepository.FindRoot()), reader, StrategySignalTests.Catalog,
                new StrategyExperimentArtifactStore(Path.Combine(folder, "experiments"), StrategySignalTests.Catalog, reader, AtomicFileArtifactWriter.Instance), Mock.Of<IStrategyAuthorizationPolicy>());
            calendar.Setup(item => item.LoadAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>())).ReturnsAsync((DateOnly start, DateOnly end, CancellationToken _) =>
                new PreparationCalendar(Now, "test", Enumerable.Range(0, end.DayNumber - start.DayNumber + 1).Select(start.AddDays).Select(date =>
                    new PreparationSession(date, StrategySignalTests.IsTrading(date), OpeningRangeSignalTests.At("09:30", date), OpeningRangeSignalTests.At("16:00", date))).ToArray()));
            loader.Setup(item => item.LoadAsync(It.IsAny<BacktestRunConfig>(), It.IsAny<AuthorizedRuntimeStrategy>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<DateTimeOffset?>()))
                .ReturnsAsync((BacktestRunConfig _, AuthorizedRuntimeStrategy strategy, IReadOnlyList<string> symbols, CancellationToken _, DateTimeOffset? _) =>
                {
                    Requests++;
                    Assert.Equal(StrategySelectionMode.SignalsOnly, strategy.SelectionMode);
                    if (IsRefused) throw new HttpRequestException("Alpaca did not answer.");
                    return OpeningRangeSignalTests.Batch(symbols.Where(symbol => symbol != Without).SelectMany(symbol => OpeningRangeSignalTests.Bars(symbol, false, BreakoutDay, isDayFilled: true))
                        .Where(bar => bar.Timestamp.AddMinutes(5) <= desk.Clock.Now - Late && bar.Timestamp != Gap).ToArray());
                });
            Book = NewBook();
        }

        /// <summary>How often candles were asked for.</summary>
        public int Requests { get; private set; }

        public bool IsRefused { get; set; }

        /// <summary>The start of a candle that Alpaca leaves out.</summary>
        public DateTimeOffset? Gap { get; set; }

        /// <summary>A stock that Alpaca does not answer for.</summary>
        public string? Without { get; set; }

        /// <summary>True while another program keeps the database locked.</summary>
        public bool IsStoreLocked { get; set; }

        /// <summary>How long Alpaca holds candles back.</summary>
        public TimeSpan Late { get; set; }

        public IntradaySignalBook Book { get; }

        public static async Task<TradingDay> CreateAsync() => new(await Desk.CreateAsync());

        // A new book knows nothing of the last one, like after a restart.
        public IntradaySignalBook NewBook() => new(desk.Sources, StrategySignalTests.Catalog, profiles, loader.Object, calendar.Object, Lockable(store, () => IsStoreLocked), desk.Facts, desk.Clock, NullLogger<IntradaySignalBook>.Instance);

        /// <summary>Runs the check at a New York time of the day.</summary>
        public Task CheckAsync(string time)
        {
            desk.Clock.Now = OpeningRangeSignalTests.At(time);
            return Book.RunOnceAsync(default);
        }

        public Task<IReadOnlyList<(StrategySignal Signal, IReadOnlyList<StrategySignalOutcome> Outcomes)>> SignalsAsync() => store.ReadAsync(DateOnly.MinValue, default);

        public async Task<string[]> NotesAsync() => (await store.ReadNotesAsync(DateOnly.MinValue, default)).Select(note => $"{note.Symbol} {note.Reason}").Order(StringComparer.Ordinal).ToArray();

        public async ValueTask DisposeAsync()
        {
            store.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            await desk.DisposeAsync();
            Directory.Delete(folder, recursive: true);
        }
    }
}
