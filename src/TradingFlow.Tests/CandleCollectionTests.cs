using System.Globalization;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Alpaca;
using TradingFlow.CandleService;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Tests;

/// <summary>
/// The collecting part of the candle service, with a stand-in for Alpaca, its own clock and its own folder. The week is that of
/// Monday 21 December 2026: 24 December is a half day and 25 December a holiday.
/// </summary>
public sealed class CandleCollectionTests : IDisposable
{
    private static readonly DateOnly Monday = new(2026, 12, 21), Tuesday = new(2026, 12, 22), Wednesday = new(2026, 12, 23), Thursday = new(2026, 12, 24), Christmas = new(2026, 12, 25);
    private readonly string root = Directory.CreateTempSubdirectory("candle-collection-tests-").FullName;
    private readonly Clock clock = new();
    private readonly FakeAlpaca alpaca;
    private Parts parts;

    public CandleCollectionTests()
    {
        alpaca = new(clock);
        clock.Now = At(Wednesday, 10, 0);
        parts = Start();
    }

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task ANewStock_GetsItsHistory_ThenOnlyNewMinutes_AndARestartRepeatsNothing()
    {
        alpaca.Minute("AAPL", At(Monday, 9, 30), 100);
        alpaca.Minute("AAPL", At(Wednesday, 9, 58), 101);
        await RegisterAsync("AAPL");
        Assert.Equal([(At(Monday, 9, 30), "history"), (At(Wednesday, 9, 58), "history")], Rows("AAPL").Select(row => (row.Start, row.Arrival)));
        Assert.Equal(clock.Now, Rows("AAPL")[0].Received);

        clock.Now = At(Wednesday, 10, 1).AddSeconds(3);
        alpaca.Minute("AAPL", At(Wednesday, 10, 0), 102);
        alpaca.Minute("AAPL", At(Wednesday, 10, 1), 999);
        Assert.True(await parts.Collector.ReadNewMinutesAsync(default));
        Assert.Equal((At(Wednesday, 10, 0), "live", clock.Now), (Rows("AAPL")[^1].Start, Rows("AAPL")[^1].Arrival, Rows("AAPL")[^1].Received));

        // The service stops for an hour. Nothing is lost, nothing is stored twice, and the late minute is not called live.
        alpaca.Minute("AAPL", At(Wednesday, 10, 1), 103);
        clock.Now = At(Wednesday, 11, 5);
        parts = Start();
        Assert.True(parts.Collector.IsLate(parts.Collector.Stocks()["AAPL"]));
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.Equal([100, 101, 102, 103], Rows("AAPL").Select(row => row.Close));
        Assert.Equal("refill", Rows("AAPL")[^1].Arrival);
        Assert.False(parts.Collector.IsLate(parts.Collector.Stocks()["AAPL"]));
    }

    [Fact]
    public async Task ACorrection_KeepsTheFirstRow_AndIsKnownOnlyWhenItArrived()
    {
        await RegisterAsync("AAPL");
        alpaca.Minute("AAPL", At(Wednesday, 10, 0), 100);
        clock.Now = At(Wednesday, 10, 1).AddSeconds(3);
        await parts.Collector.ReadNewMinutesAsync(default);
        var first = clock.Now;
        alpaca.Minute("AAPL", At(Wednesday, 10, 0), 100.5);
        clock.Now = At(Wednesday, 10, 2).AddSeconds(3);
        await parts.Collector.ReadNewMinutesAsync(default);

        var rows = parts.Store.Read("AAPL", At(Wednesday, 4, 0), At(Wednesday, 20, 0), allVersions: true);
        Assert.Equal([(100, first, "live"), (100.5, clock.Now, "correction")], rows.Select(row => (row.Close, row.Received, row.Arrival)));
        Assert.Equal(100.5, Assert.Single(Rows("AAPL")).Close);
        var answer = CandleAnswer.From(rows[1], Reader.TradingFlow, "raw");
        Assert.Equal((clock.Now, "received"), (answer.AvailableAtUtc, answer.AvailableBasis));
        Assert.Equal((rows[0].End.AddSeconds(30), "received"), (CandleAnswer.From(rows[0], Reader.MarketPredictor, "raw").AvailableAtUtc, "received"));
        Assert.Equal((rows[0].End.AddSeconds(1), "modelled"), CandleAnswer.From(rows[0] with { Arrival = "refill" }, Reader.TradingFlow, "raw") is var late ? (late.AvailableAtUtc, late.AvailableBasis) : default);
    }

    [Fact]
    public async Task AFailedRead_AddsNothing_SaysWhy_AndIsRepeated()
    {
        await RegisterAsync("AAPL");
        clock.Now = At(Wednesday, 10, 5);
        alpaca.Minute("AAPL", At(Wednesday, 10, 2), 100);
        alpaca.Fails = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => parts.Collector.ReadNewMinutesAsync(default));
        Assert.Equal(At(Wednesday, 10, 0), parts.Collector.Stocks()["AAPL"]!.Until);
        alpaca.Fails = false;
        clock.Now = At(Wednesday, 10, 6);
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.Equal(At(Wednesday, 10, 6), parts.Collector.Stocks()["AAPL"]!.Until);
        Assert.Single(Rows("AAPL"));
    }

    [Fact]
    public async Task AStockAlpacaRefuses_IsLeftOut_AndTheOthersAreRead()
    {
        await RegisterAsync("AAPL", "MSFT");
        alpaca.Refuses = "MSFT";
        alpaca.Minute("AAPL", At(Wednesday, 10, 0), 100);
        clock.Now = At(Wednesday, 10, 1).AddSeconds(3);
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.Equal(["AAPL"], parts.Collector.Stocks().Keys);
        Assert.Single(Rows("AAPL"));
        Assert.Contains("does not accept", Assert.Single(parts.Gaps.Find("MSFT", Christmas.AddDays(-2), Wednesday), gap => gap.From == At(Wednesday, 10, 0)).Reason);
    }

    [Fact]
    public async Task OddAnswers_AreStored_OrLeftOut_WithoutStoppingAnyStock()
    {
        await RegisterAsync("AAPL");
        clock.Now = At(Wednesday, 10, 5);
        alpaca.Raw("AAPL", At(Wednesday, 10, 1), "\"o\":1,\"h\":1,\"l\":1,\"c\":1,\"v\":123.6,\"vw\":null,\"n\":null");
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.Equal((124L, null, null), (Rows("AAPL")[0].Volume, Rows("AAPL")[0].AveragePrice, Rows("AAPL")[0].TradeCount));

        // Neither a minute after trading ended nor one on a closed day is a candle of the collected hours.
        Assert.False(parts.Days.IsCollected(At(Wednesday, 20, 0)));
        Assert.False(parts.Days.IsCollected(At(Thursday, 17, 0)));
        Assert.True(parts.Days.IsCollected(At(Thursday, 16, 59)));
        Assert.False(parts.Days.IsCollected(At(Christmas, 12, 0)));

        // After "too many requests" nothing is asked for a minute, because paper trading uses the same keys.
        alpaca.Fails = true;
        clock.Now = At(Wednesday, 10, 6);
        await Assert.ThrowsAsync<HttpRequestException>(() => parts.Collector.ReadNewMinutesAsync(default));
        var asked = alpaca.Requests.Count;
        await Assert.ThrowsAsync<HttpRequestException>(() => parts.Collector.ReadNewMinutesAsync(default));
        Assert.Equal(asked, alpaca.Requests.Count);
    }

    [Fact]
    public async Task TheDailyFiles_WaitUntilEveryStoredFileWasListed()
    {
        parts = Start([new() { Timeframe = "1d", Adjustment = "raw", MissingReason = "", Sources = [new() { Name = "history", Kind = "history-cut", Location = "x" }] }]);
        await RegisterAsync("AAPL");
        alpaca.Day("AAPL", Wednesday, 100);
        clock.Now = At(Wednesday, 16, 31);
        await parts.Daily.CollectAsync(default);
        Assert.Null(parts.Daily.Newest);
    }

    [Fact]
    public async Task AFinishedDay_IsReadAgain_AndKeepsEveryRow()
    {
        alpaca.Minute("AAPL", At(Tuesday, 12, 0), 90);
        await RegisterAsync("AAPL");
        clock.Now = At(Wednesday, 10, 3);
        alpaca.Minute("AAPL", At(Wednesday, 10, 1), 100);
        await parts.Collector.ReadNewMinutesAsync(default);
        clock.Now = At(Wednesday, 20, 1);
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.True(await parts.Finished.WriteNextAsync(default));
        Assert.False(await parts.Finished.WriteNextAsync(default));

        // Alpaca changed one minute and added another since they were first read.
        clock.Now = At(Wednesday, 20, 6);
        alpaca.Minute("AAPL", At(Wednesday, 10, 1), 101);
        alpaca.Minute("AAPL", At(Wednesday, 15, 0), 102);
        Assert.True(await parts.Finished.WriteNextAsync(default));
        Assert.False(await parts.Finished.WriteNextAsync(default));
        var day = await ReadFileAsync("1m", "day", "2026", "2026-12-23.parquet");
        Assert.Equal([(100, "live"), (101, "correction"), (102, "refill")], day.Select(row => (row.Close, row.Arrival)));
        Assert.True(day[0].Sequence < day[1].Sequence);
        Assert.Equal([90], (await ReadFileAsync("1m", "history", "AAPL_2026-11-09_2026-12-22.parquet")).Select(row => row.Close));
        Assert.Equal(Wednesday, parts.Finished.Newest);
    }

    [Fact]
    public async Task AStockThatWasInNoList_GetsAFileForTheDaysItMissed()
    {
        alpaca.Minute("AAPL", At(Monday, 12, 0), 90);
        alpaca.Minute("NVDA", At(Monday, 12, 0), 50);
        clock.Now = At(Monday, 10, 0);
        parts = Start();
        await RegisterAsync("AAPL", "NVDA");
        clock.Now = At(Monday, 20, 1);
        await parts.Collector.ReadNewMinutesAsync(default);
        await FinishAsync(At(Monday, 20, 10));

        // Tonight's screen has other stocks, so AAPL is collected no longer. Two nights later it is back.
        parts.Live.Register(Reader.TradingFlow, "saved:1", new(["NVDA"]));
        alpaca.Minute("AAPL", At(Tuesday, 12, 0), 91);
        alpaca.Minute("NVDA", At(Tuesday, 12, 0), 51);
        alpaca.Minute("AAPL", At(Wednesday, 12, 0), 92);
        clock.Now = At(Tuesday, 20, 10);
        while (await parts.Collector.LoadNextStockAsync(default)) { }
        await parts.Collector.ReadNewMinutesAsync(default);
        await FinishAsync(clock.Now);
        Assert.Equal(["NVDA"], parts.Collector.Stocks().Keys);
        Assert.All(await ReadFileAsync("1m", "day", "2026", "2026-12-22.parquet"), row => Assert.Equal("NVDA", row.Symbol));

        clock.Now = At(Wednesday, 9, 0);
        await RegisterAsync("AAPL", "NVDA");
        clock.Now = At(Wednesday, 20, 1);
        await parts.Collector.ReadNewMinutesAsync(default);
        await FinishAsync(At(Wednesday, 20, 10));
        Assert.Equal([91], (await ReadFileAsync("1m", "history", "AAPL_2026-12-22_2026-12-22.parquet")).Select(row => row.Close));
        Assert.Equal([92], (await ReadFileAsync("1m", "day", "2026", "2026-12-23.parquet")).Where(row => row.Symbol == "AAPL").Select(row => row.Close));
        Assert.Equal([90, 91, 92], Rows("AAPL").Select(row => row.Close));
    }

    [Fact]
    public async Task DailyCandles_EndAtTheRealClose_AndACorrectionGoesIntoTheNextFile()
    {
        await RegisterAsync("AAPL", "MSFT");
        alpaca.Day("AAPL", Wednesday, 100);
        alpaca.Day("MSFT", Wednesday, 200);
        clock.Now = At(Wednesday, 16, 29);
        await parts.Daily.CollectAsync(default);
        Assert.Null(parts.Daily.Newest);
        clock.Now = At(Wednesday, 16, 31);
        alpaca.Fails = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => parts.Daily.CollectAsync(default));
        Assert.Null(parts.Daily.Newest);
        alpaca.Fails = false;
        clock.Now = At(Wednesday, 16, 32);
        await parts.Daily.CollectAsync(default);
        Assert.Equal([("AAPL", 100, "live"), ("MSFT", 200, "live")], (await ReadFileAsync("1d", "year", "2026", "2026-12-23.parquet")).Select(row => (row.Symbol, row.Close, row.Arrival)));

        clock.Now = At(Thursday, 13, 31);
        alpaca.Day("AAPL", Wednesday, 100.25);
        alpaca.Day("AAPL", Thursday, 101);
        await parts.Daily.CollectAsync(default);
        var next = await ReadFileAsync("1d", "year", "2026", "2026-12-24.parquet");
        Assert.Equal([(100.25, "correction"), (101, "live")], next.Select(row => (row.Close, row.Arrival)));
        Assert.Equal(At(Thursday, 13, 0), next[1].End);
        Assert.Equal(100, (await ReadFileAsync("1d", "year", "2026", "2026-12-23.parquet"))[0].Close);
    }

    [Fact]
    public async Task EveryMissingMinute_HasOneTrueReason()
    {
        alpaca.Minute("AAPL", At(Tuesday, 12, 0), 90);
        alpaca.Day("AAPL", Tuesday, 90);
        alpaca.Day("AAPL", Monday, 89);
        await RegisterAsync("AAPL");
        await parts.Prices.RefreshAsync(["AAPL"], default);
        clock.Now = At(Wednesday, 10, 4);
        parts.Live.Register(Reader.TradingFlow, "list", new(["AAPL", "NVDA"]));

        Assert.Equal([
            (At(new(2026, 12, 18), 4, 0), At(new(2026, 12, 18), 20, 0), "Not listed yet, by its first daily candle"),
            (At(new(2026, 12, 19), 0, 0), At(Monday, 0, 0), "Market closed"),
            (At(Monday, 4, 0), At(Monday, 20, 0), "Missing at Alpaca: its daily candle shows trades"),
            (At(Tuesday, 4, 0), At(Tuesday, 12, 0), "No trades"),
            (At(Tuesday, 12, 1), At(Tuesday, 20, 0), "No trades"),
            (At(Wednesday, 4, 0), At(Wednesday, 9, 59), "No trades"),
            (At(Wednesday, 9, 59), At(Wednesday, 10, 0), "Not confirmed yet: the next read asks again"),
            (At(Wednesday, 10, 0), At(Wednesday, 10, 4), "Request failed: The service is starting.")
        ], parts.Gaps.Find("AAPL", new(2026, 12, 18), Wednesday).Select(gap => (gap.From, gap.Until, gap.Reason)));
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.Equal("Not read yet", Assert.Single(parts.Gaps.Find("NVDA", Wednesday, Wednesday)).Reason);
        Assert.Equal("Not requested", Assert.Single(parts.Gaps.Find("TSLA", Wednesday, Wednesday)).Reason);
        Assert.Equal("Market closed", Assert.Single(parts.Gaps.Find("AAPL", Christmas, Christmas)).Reason);
    }

    [Fact]
    public void Lists_AreReplacedAndRemoved_WithoutTouchingEachOther()
    {
        var reader = Reader.TradingFlow;
        parts.Live.Register(reader, "saved:1", new(["AAPL", "brk-b", "AAPL261218C00150000"]));
        parts.Live.Register(reader, "held", new(["AAPL"]));
        parts.Live.Register(Reader.MarketPredictor, "saved:1", new(["MSFT"]));
        Assert.Equal(["AAPL", "BRK.B", "MSFT"], parts.Store.Symbols);
        parts.Live.Register(reader, "saved:1", new(["NVDA"]));
        Assert.Equal(["AAPL", "MSFT", "NVDA"], parts.Store.Symbols);
        parts.Live.Register(reader, "saved:1", new([]));
        Assert.Equal(["held", "saved:1"], parts.Store.Lists("tradingflow/").Keys.Order());
        parts.Live.Unregister(reader, "saved:1");
        Assert.Equal(["held"], parts.Store.Lists("tradingflow/").Keys);
        Assert.Equal(409, Assert.Throws<RequestRefused>(() => parts.Live.Register(reader, "big", new([.. Enumerable.Range(0, 5).Select(number => $"A{number}")]))).Status);
        Assert.Equal(["AAPL", "MSFT"], parts.Store.Symbols);
        Assert.Equal(404, Assert.Throws<RequestRefused>(() => parts.Live.ReadLatest(reader, "TSLA", "1m", 1, "raw")).Status);
    }

    [Fact]
    public async Task Indicators_AreTradingFlowsOwn_FromPricesAdjustedForASplit()
    {
        // A two-for-one split before the opening on Wednesday: earlier prices halve and earlier volumes double.
        for (var minute = 0; minute < 60; minute++)
        {
            alpaca.Minute("AAPL", At(Tuesday, 10, minute), 200 + minute, volume: 100);
            alpaca.Minute("AAPL", At(Wednesday, 8, minute), 100 + minute, volume: 100);
        }

        alpaca.Day("AAPL", Tuesday, 200, 1_000);
        alpaca.Day("AAPL", Tuesday, 100, 2_000, "all");
        clock.Now = At(Wednesday, 9, 0);
        await RegisterAsync("AAPL");
        await parts.Board.CalculateAsync(default);

        var expected = Enumerable.Range(0, 120).Select(index => index < 60
            ? new OhlcvBar("AAPL", At(Tuesday, 10, index), "1m", 100 + index / 2m, 100 + index / 2m, 100 + index / 2m, 100 + index / 2m, 200, "sip", "all")
            : new OhlcvBar("AAPL", At(Wednesday, 8, index - 60), "1m", 40 + index, 40 + index, 40 + index, 40 + index, 100, "sip", "all")).ToArray();
        var newest = parts.Board.Find("AAPL", "1m")!;
        Assert.Equal(parts.Days.Indicators.Compute(expected)[^1], newest.Values);
        Assert.Equal((At(Wednesday, 8, 59), At(Wednesday, 9, 0)), (newest.CandleStart, newest.CandleEnd));
        Assert.Equal(At(Wednesday, 8, 55), parts.Board.Find("AAPL", "5m")!.CandleStart);
        Assert.Equal(100m, parts.Board.Find("AAPL", "1d")!.Values.CurrentPrice);
        var bars = JsonSerializer.SerializeToElement(parts.Live.ReadLatest(Reader.TradingFlow, "AAPL", "1h", 5, "raw"), CandleFiles.Json).GetProperty("stocks").GetProperty("AAPL").GetProperty("bars");
        // One-hour candles of the regular session begin at half past, as in TradingFlow.
        Assert.Equal([(200d, 229d, 3_000), (230d, 259d, 3_000), (100d, 159d, 6_000)], bars.EnumerateArray().Select(bar => (bar.GetProperty("open").GetDouble(), bar.GetProperty("close").GetDouble(), bar.GetProperty("volume").GetInt32())));
    }

    [Fact]
    public async Task VolumeBeforeTheOpen_IsComparedWithTheSameMinutesOfTheDaysAStockWasListed()
    {
        // NEW was first traded on Tuesday, so Monday must not count as a day without trades.
        foreach (var (symbol, days) in new[] { ("AAPL", new[] { Monday, Tuesday }), ("NEW", [Tuesday]) })
            foreach (var day in days)
            {
                alpaca.Day(symbol, day, 100, 5_000);
                alpaca.Minute(symbol, At(day, 8, 0), 100, day == Monday ? 100 : 300);
                alpaca.Minute(symbol, At(day, 9, 29), 100, 1_000);
                alpaca.Minute(symbol, At(day, 9, 30), 100, 9_999);
            }

        clock.Now = At(Wednesday, 8, 30);
        alpaca.Minute("AAPL", At(Wednesday, 8, 5), 101, 400);
        await RegisterAsync("AAPL", "NEW");
        Assert.Null(Early("AAPL"));
        await parts.Board.CalculateAsync(default);

        Assert.Equal((400, 200m, 2, false), Early("AAPL") is { } early ? (early.Volume, early.NormalVolume, early.Sessions, early.IsLate) : default);
        Assert.Equal((0, 300m, 1), Early("NEW") is { } young ? (young.Volume, young.NormalVolume, young.Sessions) : default);
        Assert.Equal([(Monday, At(Monday, 16, 0)), (Tuesday, At(Tuesday, 16, 0))], Early("AAPL")!.Days.Select(day => (day.Day, day.ClosedAtUtc)));
        Assert.Equal(5_000m, Early("AAPL")!.NormalDayVolume);
        // A stock that nobody collects takes nothing away from the others; an option contract is no stock.
        var answer = parts.Live.ReadBeforeOpen(Reader.TradingFlow, "AAPL,TSLA,AAPL270115C00100000");
        Assert.Equal((Wednesday, At(Wednesday, 9, 30), 2, null), (answer.Day, answer.OpensAtUtc, answer.Stocks.Count, answer.Stocks["TSLA"]));

        // After the open the volume stays what was traded before it.
        alpaca.Minute("AAPL", At(Wednesday, 9, 45), 102, 7_000);
        clock.Now = At(Wednesday, 10, 0);
        await parts.Collector.ReadNewMinutesAsync(default);
        Assert.Equal((400, 1_200m), (Early("AAPL")!.Volume, Early("AAPL")!.NormalVolume));

        StockBeforeOpen? Early(string symbol) => parts.Live.ReadBeforeOpen(Reader.TradingFlow, symbol).Stocks[symbol];
    }

    [Fact]
    public async Task TheStream_ContinuesAfterTheLastNumber_NamesLateStocks_AndSendsNoHistory()
    {
        alpaca.Minute("AAPL", At(Tuesday, 12, 0), 90);
        await RegisterAsync("AAPL");
        clock.Now = At(Wednesday, 10, 3);
        alpaca.Minute("AAPL", At(Wednesday, 10, 1), 100);
        alpaca.Minute("AAPL", At(Wednesday, 10, 2), 101);
        await parts.Collector.ReadNewMinutesAsync(default);
        // Downloaded history of another stock is passed over once, not read again at every check.
        parts.Store.Save([new("NVDA", "1m", At(Tuesday, 12, 0), At(Tuesday, 12, 1), clock.Now, 1, 1, 1, 1, 1, null, null, Arrival.History)], new Dictionary<string, Coverage>());
        clock.Now = At(Wednesday, 10, 30);
        Assert.Equal([("bar", "100"), ("bar", "101"), ("late", "AAPL")], await TakeAsync(0, 3));
        Assert.Equal([("bar", "101"), ("late", "AAPL")], await TakeAsync(2, 2));
        clock.Now = At(Christmas, 12, 0);
        Assert.Equal("behind", (await TakeAsync(2, 1))[0].Event);
    }

    [Fact]
    public async Task TheSitesClient_SetsAndRemovesLists_OverThePipe()
    {
        var pipe = $"candle-collection-tests-{Guid.NewGuid():N}";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipe));
        builder.Services.AddSingleton(parts.Live).AddSingleton(parts.Files).AddSingleton(parts.Inventory);
        await using var app = builder.Build();
        LiveRequests.Map(app.MapCandleRequests());
        await app.StartAsync();

        using var site = new StockListClient(pipe);
        await site.SaveListAsync("wishlist:1", ["AAPL", "BRK-B"], default);
        await site.SaveListAsync("held", ["NVDA"], default);
        Assert.Equal(["held", "wishlist:1"], (await site.ReadListsAsync(default)).Keys.Order());
        Assert.Equal(["AAPL", "BRK.B", "NVDA"], parts.Store.Symbols);
        Assert.Equal(["AAPL", "BRK.B"], (await site.ReadListsAsync(default))["wishlist:1"]);
        await site.RemoveListAsync("wishlist:1", default);
        Assert.Equal(["NVDA"], parts.Store.Symbols);
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => site.SaveListAsync("big", ["A", "B", "C", "D", "E"], default));
        Assert.Contains("more than 5 stocks", refused.Message);

        // Held stocks are collected even when the lists are full.
        await site.SaveListAsync("held", ["A", "B", "C", "D", "E", "F"], default);
        Assert.Equal(6, parts.Store.Symbols.Count);

        // Over the limit another list can still exchange stocks, but not grow.
        await site.SaveListAsync("held", ["A", "B", "C", "D", "E"], default);
        await Assert.ThrowsAsync<HttpRequestException>(() => site.SaveListAsync("saved:1", ["X"], default));
        await site.SaveListAsync("saved:1", ["A"], default);
        await site.SaveListAsync("held", ["B", "C", "D", "E", "F"], default);
        await site.SaveListAsync("saved:1", ["X"], default);
        Assert.Equal(6, parts.Store.Symbols.Count);
    }

    [Fact]
    public async Task ADailySnapshot_HasBothPrices_NamesWhatIsMissing_AndNeverChanges()
    {
        clock.Now = At(Wednesday, 17, 0);
        await parts.Days.RefreshAsync(default);
        foreach (var day in new[] { Monday, Tuesday, Wednesday }) alpaca.Day("AAPL", day, 100);
        alpaca.Day("GAP", Monday, 50);
        alpaca.Day("GAP", Wednesday, 50);
        alpaca.Day("NEW", Tuesday, 30, adjustment: "raw");
        alpaca.Day("NEW", Tuesday, 15, adjustment: "all");
        alpaca.Day("NEW", Wednesday, 30, adjustment: "raw");
        alpaca.Day("NEW", Wednesday, 15, adjustment: "all");
        using var snapshots = Snapshots(out _);
        await snapshots.StartAsync(default);
        var id = IdOf(snapshots.Start(Reader.MarketPredictor, new(["NEW", "AAPL", "GAP", "NONE", "aapl"], Wednesday, 2)));
        Assert.Equal(429, Assert.Throws<RequestRefused>(() => snapshots.Start(Reader.MarketPredictor, new(["AAPL"], Wednesday, 2))).Status);
        Assert.Equal(404, Assert.Throws<RequestRefused>(() => snapshots.Read(Reader.TradingFlow, id)).Status);
        JsonElement manifest;
        while ((manifest = JsonDocument.Parse(snapshots.Read(Reader.MarketPredictor, id)).RootElement).GetProperty("state").GetString() == "loading") await Task.Delay(50);

        Assert.Equal("ready", manifest.GetProperty("state").GetString());
        Assert.Equal(["AAPL complete False", "GAP missing days False", "NEW starts later True", "NONE no candles False"], manifest.GetProperty("stocks").EnumerateArray()
            .Select(stock => $"{stock.GetProperty("symbol")} {stock.GetProperty("result")} {stock.GetProperty("adjusted_after_until").GetBoolean()}"));
        var rows = await CandleParquet.ReadAsync(manifest.GetProperty("file").GetProperty("path").GetString()!, default);
        Assert.Equal(manifest.GetProperty("file").GetProperty("rows").GetInt64(), rows.Count);
        Assert.Equal([("raw", 30d), ("raw", 30d), ("all", 15d), ("all", 15d)], rows.Where(row => row.Symbol == "NEW").Select(row => (row.Adjustment, row.Close)));
        Assert.Equal(900, manifest.GetProperty("known").GetProperty("seconds_after_end").GetInt32());
        Assert.Empty(parts.Collector.Stocks());
        await snapshots.StopAsync(default);
    }

    [Fact]
    public async Task ADailySnapshot_OfSealedDays_NeedsThePurpose_TheUsersYes_AndTheNewestDays()
    {
        clock.Now = At(Wednesday, 17, 0);
        await parts.Days.RefreshAsync(default);
        using var snapshots = Snapshots(out var configuration);
        Assert.Equal(403, Refused(new(["AAPL"], Wednesday, 410)));
        Assert.Equal(403, Refused(new(["AAPL"], Wednesday, 410, "live scoring")));
        configuration["CandleService:LiveScoringMayReadSealedDays"] = "true";
        Assert.Equal(403, Refused(new(["AAPL"], Wednesday, 410, "training")));
        Assert.Equal(403, Refused(new(["AAPL"], new(2026, 11, 30), 410, "live scoring")));
        Assert.Equal(403, Refused(new(["AAPL"], Wednesday, 411, "live scoring")));
        Assert.Equal(403, Assert.Throws<RequestRefused>(() => snapshots.Start(Reader.TradingFlow, new(["AAPL"], new(2025, 10, 31), 5, "live scoring"))).Status);
        Assert.Equal(400, Refused(new(["AAPL"], Wednesday, 1_000_000)));
        Assert.Equal(400, Refused(new(["AAPL"], Thursday, 5)));
        Assert.Equal(400, Refused(new([], Wednesday, 5)));
        Assert.NotNull(snapshots.Start(Reader.MarketPredictor, new(["AAPL"], Wednesday, 410, "live scoring")));

        int Refused(SnapshotRequest request) => Assert.Throws<RequestRefused>(() => snapshots.Start(Reader.MarketPredictor, request)).Status;
    }

    [Fact]
    public async Task ADailySnapshot_WaitsForTheSession_AndIsFailedAfterARestart()
    {
        clock.Now = At(Wednesday, 9, 26);
        await parts.Days.RefreshAsync(default);
        using var snapshots = Snapshots(out _);
        Assert.Contains("session", snapshots.WhyNotNow());
        clock.Now = At(Wednesday, 9, 24);
        Assert.Null(snapshots.WhyNotNow());
        clock.Now = At(Wednesday, 16, 4);
        Assert.Contains("session", snapshots.WhyNotNow());
        clock.Now = At(Wednesday, 16, 5);
        Assert.Null(snapshots.WhyNotNow());

        var id = IdOf(snapshots.Start(Reader.MarketPredictor, new(["AAPL"], Tuesday, 1)));
        using var restarted = Snapshots(out _);
        Assert.Contains("restarted", restarted.Read(Reader.MarketPredictor, id));
        Assert.Contains("\"failed\"", restarted.Read(Reader.MarketPredictor, id));
        Assert.Contains("\"loading\"", snapshots.Read(Reader.MarketPredictor, id));
    }

    [Fact]
    public async Task ASession_SaysForEveryStockWhatArrivedWhen_AndIsMadeOnce()
    {
        parts = Start([new() { Timeframe = "1m", Adjustment = "raw", MissingReason = "", Sources = [new() { Name = "minutes", Kind = "collected", Location = Path.Combine("candle-service", "1m") }] }]);
        await RegisterAsync("AAPL", "LATE");
        for (var minute = At(Wednesday, 10, 0); minute < At(Wednesday, 10, 4); minute = minute.AddMinutes(1))
        {
            alpaca.Minute("AAPL", minute, 100);
            if (minute != At(Wednesday, 10, 2)) alpaca.Minute("LATE", minute, 50);
            clock.Now = minute.AddMinutes(1).AddSeconds(3);
            await parts.Collector.ReadNewMinutesAsync(default);
        }

        alpaca.Minute("LATE", At(Wednesday, 10, 2), 51);
        clock.Now = At(Wednesday, 20, 1);
        await parts.Collector.ReadNewMinutesAsync(default);
        await FinishAsync(At(Wednesday, 20, 10));
        parts.Inventory.Days = new(parts.Days.All.ToDictionary(day => day.Day, day => day.Close));
        Assert.True(await parts.Inventory.TryRoundAsync(default));
        var dataset = JsonSerializer.Deserialize<DatasetAnswer>(parts.Files.CreateDataset(Reader.MarketPredictor,
            new("1m", JsonSerializer.SerializeToElement(new[] { "AAPL", "LATE", "NONE" }), Wednesday, Wednesday)), CandleFiles.Json)!;
        var sessions = new SessionAnswers(parts.Files, parts.Store, parts.Gaps, parts.Days, SettingsOf(), clock);
        var text = await sessions.ReadAsync(Reader.MarketPredictor, Wednesday, dataset.Id!, default);
        var stocks = JsonDocument.Parse(text).RootElement.GetProperty("stocks").EnumerateArray().ToDictionary(stock => stock.GetProperty("symbol").GetString()!);
        Assert.Equal((4, 0), (stocks["AAPL"].GetProperty("live_minutes").GetInt32(), stocks["AAPL"].GetProperty("later_downloaded").GetInt32()));
        Assert.Equal((3, 1), (stocks["LATE"].GetProperty("live_minutes").GetInt32(), stocks["LATE"].GetProperty("later_downloaded").GetInt32()));
        Assert.False(stocks["LATE"].GetProperty("live_in_regular_hours").GetBoolean());
        Assert.False(stocks["NONE"].GetProperty("live_in_regular_hours").GetBoolean());
        Assert.Equal(At(Wednesday, 10, 0), stocks["AAPL"].GetProperty("registered")[0].GetProperty("from_utc").GetDateTimeOffset());
        Assert.Empty(stocks["NONE"].GetProperty("registered").EnumerateArray());

        clock.Now = At(Thursday, 2, 0);
        Assert.Equal(text, await sessions.ReadAsync(Reader.MarketPredictor, Wednesday, dataset.Id!, default));
        Assert.Equal(400, (await Assert.ThrowsAsync<RequestRefused>(() => sessions.ReadAsync(Reader.MarketPredictor, Tuesday, dataset.Id!, default))).Status);
    }

    [Fact]
    public async Task RegisteredTimes_AreNoted_ForEveryStock_AcrossItsLists()
    {
        await RegisterAsync("AAPL", "MSFT");
        clock.Now = At(Wednesday, 11, 0);
        parts.Live.Register(Reader.TradingFlow, "saved:2", new(["AAPL"]));
        parts.Live.Unregister(Reader.TradingFlow, "saved:1");
        clock.Now = At(Wednesday, 12, 0);
        parts.Live.Register(Reader.TradingFlow, "saved:1", new(["MSFT"]));
        var registered = parts.Store.ReadRegistered();
        Assert.Equal([(At(Wednesday, 10, 0), null)], registered["AAPL"]);
        Assert.Equal([(At(Wednesday, 10, 0), At(Wednesday, 11, 0)), (At(Wednesday, 12, 0), null)], registered["MSFT"]);
    }

    // The bulk download with its own settings, as after a start of the service.
    private DailySnapshots Snapshots(out IConfigurationRoot configuration)
    {
        configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var requests = new StockRequests(new(new(alpaca), new(new ConfigurationBuilder().Build(), _ => "test"), clock), clock, NullLogger<StockRequests>.Instance);
        return new(requests, parts.Days, parts.Collector, SettingsOf(), configuration, clock, NullLogger<DailySnapshots>.Instance);
    }

    private CandleServiceSettings SettingsOf() => new() { DataRoot = root, MarketPredictorRoot = root, CalendarDataset = "unused", Series = [], HistoryCut = new() { Dataset = "unused", Periods = [] } };

    private static string IdOf(object answer) => JsonSerializer.SerializeToElement(answer).GetProperty("id").GetString()!;

    [Fact]
    public async Task OnlyCandlesAreAskedFor_AndTheServiceCannotReachOrdersOrTheLiveConnection()
    {
        await RegisterAsync("AAPL");
        await parts.Daily.CollectAsync(default);
        await parts.Prices.RefreshAsync(["AAPL"], default);
        Assert.All(alpaca.Requests, request => Assert.Equal(("GET", "data.alpaca.markets", "/v2/stocks/bars"), (request.Method.Method, request.RequestUri!.Host, request.RequestUri.AbsolutePath)));

        using var file = new PEReader(File.OpenRead(typeof(MinuteCollector).Assembly.Location));
        var metadata = file.GetMetadataReader();
        var used = metadata.TypeReferences.Select(metadata.GetTypeReference).Where(type => metadata.GetString(type.Namespace).StartsWith("TradingFlow.Alpaca", StringComparison.Ordinal))
            .Select(type => metadata.GetString(type.Name)).Distinct().Order();
        Assert.Equal(["AlpacaBar", "AlpacaBarPage", "AlpacaBarReader", "AlpacaCredentialProvider", "AlpacaMarketDataProvider", "AlpacaOptions", "InvalidStockException"], used);
    }

    // Registers the stocks and loads their history.
    private async Task RegisterAsync(params string[] symbols)
    {
        await parts.Days.RefreshAsync(default);
        parts.Live.Register(Reader.TradingFlow, "saved:1", new(symbols));
        while (await parts.Collector.LoadNextStockAsync(default)) { }
    }

    // Writes everything that is due at a moment.
    private async Task FinishAsync(DateTimeOffset at)
    {
        clock.Now = at;
        while (await parts.Finished.WriteNextAsync(default)) { }
    }

    private IReadOnlyList<Candle> Rows(string symbol) => parts.Store.Read(symbol, DateTimeOffset.UnixEpoch, At(Christmas, 0, 0));

    // Reads a finished file by its folders and name.
    private Task<IReadOnlyList<Candle>> ReadFileAsync(params string[] path) => CandleParquet.ReadAsync(Path.Combine([root, "candle-service", .. path]), default);

    // Reads the first messages of the stream: a candle by its close, a late message by its stocks.
    private async Task<List<(string Event, string Content)>> TakeAsync(long after, int count)
    {
        var items = new List<(string, string)>();
        await foreach (var item in parts.Live.StreamAsync(Reader.TradingFlow, after, default))
        {
            var data = JsonDocument.Parse(item.Data).RootElement;
            items.Add((item.EventType, item.EventType == "bar" ? data.GetProperty("close").ToString() : item.EventType == "late" ? String.Join(',', data.GetProperty("symbols").EnumerateArray()) : ""));
            if (items.Count == count) break;
        }

        return items;
    }

    // Builds the parts as the program does; a second call is a restart on the same files.
    private Parts Start(SeriesSettings[]? series = null)
    {
        var settings = new CandleServiceSettings { DataRoot = root, MarketPredictorRoot = root, CalendarDataset = "unused", Series = series ?? [], MaximumStocks = 5, PauseAtMemoryPercent = 101,
            HistoryCut = new() { Dataset = "unused", Periods = [new(new(2026, 7, 9), Tuesday)] } };
        var keys = new AlpacaCredentialProvider(new ConfigurationBuilder().Build(), _ => "test");
        var requests = new StockRequests(new(new(alpaca), keys, clock), clock, NullLogger<StockRequests>.Instance);
        var store = new MinuteStore(settings, clock);
        store.Open();
        var catalogue = new CandleCatalogue(Path.Combine(settings.ServiceRoot, "catalogue.db"));
        catalogue.Create();
        var days = new TradingDays(new Calendar(), clock);
        days.RefreshAsync(default).GetAwaiter().GetResult();
        var finished = new FinishedDays(requests, store, days, settings, clock, NullLogger<FinishedDays>.Instance);
        var collector = new MinuteCollector(requests, store, days, finished, settings, clock, NullLogger<MinuteCollector>.Instance);
        var prices = new DailyPrices(requests, days, clock);
        var recent = new RecentCandles(store, days, prices);
        var board = new IndicatorBoard(collector, store, days, prices, recent, clock, NullLogger<IndicatorBoard>.Instance);
        var gaps = new MinuteGaps(store, collector, requests, days, prices, clock);
        var datasets = new EvidenceDatasets(settings);
        var inventory = new FileInventory(settings, catalogue, datasets, new(settings, datasets, NullLogger<HistoryCutWriter>.Instance), clock, NullLogger<FileInventory>.Instance, days);
        return new(new(settings, catalogue, new(settings), inventory), inventory, store, days, finished, collector, prices, board, gaps, new(requests, catalogue, store, days, settings, clock, NullLogger<DailyCollector>.Instance),
            new(store, collector, days, recent, board, gaps, new(store, collector, days, prices, clock), settings, clock, NullLogger<LiveRequests>.Instance));
    }

    private static DateTimeOffset At(DateOnly day, int hour, int minute) => TradingDays.At(day, new(hour, minute));

    private sealed record Parts(CandleFiles Files, FileInventory Inventory, MinuteStore Store, TradingDays Days, FinishedDays Finished, MinuteCollector Collector, DailyPrices Prices, IndicatorBoard Board, MinuteGaps Gaps,
        DailyCollector Daily, LiveRequests Live);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    /// <summary>Weekdays are open; 24 December closes at 13:00 and 25 December is closed.</summary>
    private sealed class Calendar : IMarketSessionScheduleProvider
    {
        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(DateOnly from, DateOnly until, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(Enumerable.Range(0, until.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToDictionary(day => day, day =>
                day == Christmas || day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? MarketSessionSchedule.Closed(day)
                    : day == Thursday ? new(day, true, new(9, 30), new(13, 0)) : MarketSessionSchedule.RegularDay(day)));
    }

    /// <summary>Answers like Alpaca's candle address, 25 candles a page, from candles the test gave.</summary>
    private sealed class FakeAlpaca(Clock clock) : HttpMessageHandler
    {
        private const int PageSize = 25;
        private readonly Dictionary<(string Symbol, string Timeframe, string Adjustment, DateTimeOffset Start), string> bars = [];

        public List<HttpRequestMessage> Requests { get; } = [];

        public bool Fails { get; set; }

        public string? Refuses { get; set; }

        // Sets a minute with one price; a second call for the same minute is Alpaca's correction.
        public void Minute(string symbol, DateTimeOffset start, double price, long volume = 10) => bars[(symbol, "1Min", "raw", start)] = Bar(start, price, volume);

        // Sets a minute exactly as Alpaca might send it.
        public void Raw(string symbol, DateTimeOffset start, string values) => bars[(symbol, "1Min", "raw", start)] = $"{{\"t\":\"{start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\",{values}}}";

        // Sets a daily candle, which starts at New York midnight. Without an adjusted one the adjusted price is the same.
        public void Day(string symbol, DateOnly day, double price, long volume = 10, string? adjustment = null)
        {
            foreach (var kind in adjustment is null ? ["raw", "all"] : new[] { adjustment }) bars[(symbol, "1Day", kind, At(day, 0, 0))] = Bar(At(day, 0, 0), price, volume);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var symbols = query["symbols"]!.Split(',');
            if (Fails) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            if (symbols.Contains(Refuses)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent($"{{\"message\":\"invalid symbol: {Refuses}\"}}") });
            var (from, until) = (Time(query["start"]!), Time(query["end"]!));
            Assert.True(until < clock.Now, "A candle that has not ended was asked for.");
            var found = bars.Where(bar => symbols.Contains(bar.Key.Symbol) && bar.Key.Timeframe == query["timeframe"] && bar.Key.Adjustment == query["adjustment"] && bar.Key.Start >= from && bar.Key.Start <= until)
                .OrderBy(bar => bar.Key.Symbol, StringComparer.Ordinal).ThenBy(bar => bar.Key.Start).ToArray();
            var skip = query["page_token"] is { } token ? Int32.Parse(token, CultureInfo.InvariantCulture) : 0;
            var page = found.Skip(skip).Take(PageSize).GroupBy(bar => bar.Key.Symbol).Select(stock => $"\"{stock.Key}\":[{String.Join(',', stock.Select(bar => bar.Value))}]");
            var next = found.Length > skip + PageSize ? $"\"{skip + PageSize}\"" : "null";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"bars\":{{{String.Join(',', page)}}},\"next_page_token\":{next}}}", Encoding.UTF8, "application/json") });
        }

        private static string Bar(DateTimeOffset start, double price, long volume) => String.Create(CultureInfo.InvariantCulture,
            $"{{\"t\":\"{start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\",\"o\":{price},\"h\":{price},\"l\":{price},\"c\":{price},\"v\":{volume},\"vw\":{price},\"n\":3}}");

        private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }
}
