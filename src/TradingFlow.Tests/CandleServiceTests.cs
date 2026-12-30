using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Parquet.Serialization;
using Parquet.Serialization.Attributes;
using TradingFlow.CandleService;

namespace TradingFlow.Tests;

/// <summary>The candle service: which files it lists for whom, what it reports as missing, and how datasets stay fixed.</summary>
public sealed class CandleServiceTests : IDisposable
{
    private const string Trades = "No trades";
    private readonly string root = Directory.CreateTempSubdirectory("candle-service-tests-").FullName;
    private readonly CandleServiceSettings settings;
    private readonly CandleCatalogue catalogue;
    private readonly FileInventory inventory;
    private readonly CandleFiles files;

    public CandleServiceTests()
    {
        settings = new()
        {
            DataRoot = root,
            MarketPredictorRoot = root,
            CalendarDataset = "unused",
            HistoryCut = new() { Dataset = "unused", Periods = [] },
            Series =
            [
                new() { Timeframe = "1d", Adjustment = "raw", MissingReason = Trades, Sources = [new() { Name = "daily", Kind = "market-predictor", Location = "daily" }] },
                new() { Timeframe = "1m", Adjustment = "mixed", MissingReason = "Not checked", Sources = [new() { Name = "live", Kind = "live-cache", Location = "live" }] }
            ]
        };
        Directory.CreateDirectory(Path.Combine(root, "daily"));
        Directory.CreateDirectory(Path.Combine(root, "live"));
        catalogue = new(Path.Combine(settings.ServiceRoot, "catalogue.db"));
        var datasets = new EvidenceDatasets(settings);
        inventory = new(settings, catalogue, datasets, new(settings, datasets, NullLogger<HistoryCutWriter>.Instance), TimeProvider.System, NullLogger<FileInventory>.Instance)
        {
            Days = Weekdays(new(2023, 1, 1), new(2026, 10, 30))
        };
        files = new(settings, catalogue, new(settings), inventory);
    }

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task Files_CountTheStocksCandles_AndExplainEachMissingDay()
    {
        var path = await DailyFileAsync("a", ("AAPL", new(2023, 1, 2), new(2023, 12, 29)), ("MSFT", new(2023, 3, 1), new(2023, 12, 29)));
        await RoundAsync();

        var apple = files.Find("aapl", "1d", 2023, "raw");
        Assert.True(apple.Complete);
        var file = Assert.Single(apple.Files);
        Assert.Equal((path, 260L, 478L, "market-predictor"), (file.Path, file.SymbolRows!.Value, file.Rows, file.Layout));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), file.Sha256);

        var microsoft = files.Find("MSFT", "1d", 2023, "raw");
        Assert.False(microsoft.Complete);
        Assert.Equal([new Gap(new(2023, 1, 2), new(2023, 2, 28), Trades)], microsoft.Gaps);
    }

    [Fact]
    public async Task EveryYear_IsGivenOut_AndOnlyDaysWithoutCandlesAreGaps()
    {
        await DailyFileAsync("all-years", ("AAPL", new(2023, 1, 2), new(2026, 10, 30)));
        await RoundAsync();

        foreach (var year in new[] { 2023, 2024, 2025, 2026 }) Assert.Single(files.Find("AAPL", "1d", year, "raw").Files);
        Assert.Empty(files.Find("AAPL", "1d", 2024, "raw").Gaps);
        Assert.Empty(files.Find("AAPL", "1d", 2025, "raw").Gaps);
    }

    [Fact]
    public async Task AFileKeptBackByAnEarlierVersion_IsInspectedAgainAndGivenOut()
    {
        var path = await DailyFileAsync("mixed", ("AAPL", new(2023, 1, 2), new(2026, 10, 30)));
        await RoundAsync();

        var known = catalogue.ListFiles("daily")[path];
        Assert.Null(known.Problem);
        Assert.NotNull(known.Sha256);
        catalogue.Save(known with { Problem = "The file also holds sealed days.", Sha256 = null, Rows = 0 }, []);
        await RoundAsync();
        var restored = Assert.Single(files.Find("AAPL", "1d", 2025, "raw").Files);
        Assert.Equal(known.Sha256, restored.Sha256);
        Assert.Equal(0, inventory.States["daily"].NotGivenOut);
    }

    [Fact]
    public async Task DaysAfterTheStoredCalendar_AreReportedAsNotChecked()
    {
        await DailyFileAsync("open", ("AAPL", new(2026, 1, 1), new(2026, 10, 30)));
        await RoundAsync();
        var gap = Assert.Single(files.Find("AAPL", "1d", 2026, "raw").Gaps);
        Assert.Equal((new DateOnly(2026, 10, 31), new DateOnly(2026, 12, 31)), (gap.From, gap.Until));
        Assert.StartsWith("Not checked", gap.Reason);
    }

    [Fact]
    public async Task ADamagedFile_IsReportedAndDoesNotStopTheOthers()
    {
        File.WriteAllText(Path.Combine(root, "daily", "0-broken.parquet"), "not a candle file");
        await DailyFileAsync("good", ("AAPL", new(2023, 1, 2), new(2023, 12, 29)));
        await RoundAsync();

        Assert.Equal(("ready", 2, 1), (inventory.States["daily"].State, inventory.States["daily"].Files, inventory.States["daily"].NotGivenOut));
        Assert.Single(files.Find("AAPL", "1d", 2023, "raw").Files);
    }

    [Fact]
    public async Task TheLiveCache_IsReadByItsLines_AndReadAgainWhenItGrows()
    {
        var path = Path.Combine(root, "live", "2026-10-28.jsonl");
        string Line(string time) => $$"""{"ticker":"AAPL","timestamp":"2026-10-28T{{time}}:00+00:00","close":1}""" + "\n";
        File.WriteAllText(path, Line("14:30") + Line("14:31") + "{\"ticker\":\"AAPL\",\"timest");
        await RoundAsync();
        Assert.Equal(2, files.Find("AAPL", "1m", 2026, "mixed").Files.Single().SymbolRows);

        File.WriteAllText(path, Line("14:30") + Line("14:31") + Line("14:32"));
        await RoundAsync();
        Assert.Equal(3, files.Find("AAPL", "1m", 2026, "mixed").Files.Single().SymbolRows);
    }

    [Fact]
    public async Task ADataset_KeepsItsIdAndContent_AndRefusesAChangedFile()
    {
        var path = await DailyFileAsync("a", ("AAPL", new(2023, 1, 2), new(2023, 12, 29)));
        await RoundAsync();
        var request = Request("""["msft","aapl"]""", new(2023, 1, 1), new(2023, 6, 30));
        var fixedText = files.CreateDataset(CandleService.Reader.TradingFlow, request);
        var dataset = JsonSerializer.Deserialize<DatasetAnswer>(fixedText, CandleFiles.Json)!;

        Assert.Equal(fixedText, files.CreateDataset(CandleService.Reader.TradingFlow, request));
        Assert.Equal(fixedText, files.ReadDataset(dataset.Id!));
        Assert.Equal([("MSFT", new DateOnly(2023, 1, 2), new DateOnly(2023, 6, 30))], dataset.Gaps.Select(gap => (gap.Symbol!, gap.From, gap.Until)));
        Assert.Equal(("tradingflow.v1", 1800), (dataset.Clock, dataset.KnownAfterSeconds));
        Assert.Contains("\"received_until_utc\":null", fixedText);
        Assert.Equal(404, Refused(() => files.ReadDataset("..\\catalogue")));

        File.AppendAllText(path, "x");
        Assert.Equal(409, Refused(() => files.ReadDataset(dataset.Id!)));
    }

    [Fact]
    public async Task Datasets_OfAnyPeriod_AreMadeForBothReaders()
    {
        await DailyFileAsync("all-years", ("AAPL", new(2023, 1, 2), new(2026, 10, 30)));
        await RoundAsync();
        foreach (var reader in CandleService.Reader.All)
        {
            var text = files.CreateDataset(reader, Request("\"all\"", new(2024, 1, 1), new(2025, 12, 31)));
            var dataset = JsonSerializer.Deserialize<DatasetAnswer>(text, CandleFiles.Json)!;
            Assert.Equal((1, 0, 0), (dataset.Files.Count, dataset.Gaps.Count, dataset.NotGivenOut.Count));
            Assert.Equal(text, files.ReadDataset(dataset.Id!));
        }
    }

    [Fact]
    public async Task AFileThatIsNotGivenOut_IsNamedAsAReason_NeverAsNoTrades()
    {
        await DailyFileAsync("a", ("AAPL", new(2023, 1, 2), new(2023, 6, 30)));
        var broken = Path.Combine(root, "daily", "0-broken.parquet");
        File.WriteAllText(broken, "not a candle file");
        await RoundAsync();
        var problem = catalogue.ListFiles("daily")[broken].Problem!;

        var gap = Assert.Single(files.Find("AAPL", "1d", 2023, "raw").Gaps);
        Assert.Contains(problem, gap.Reason);
        var dataset = JsonSerializer.Deserialize<DatasetAnswer>(files.CreateDataset(CandleService.Reader.TradingFlow, Request("\"all\"", new(2023, 1, 1), new(2023, 6, 30))), CandleFiles.Json)!;
        Assert.Empty(dataset.Gaps);
        Assert.Equal([new Withheld(null, null, 1, problem)], dataset.NotGivenOut);
    }

    [Fact]
    public async Task ADamagedResearchFile_IsNeverTakenForGoodInALaterRound()
    {
        var path = await DailyFileAsync("research", ("AAPL", new(2023, 1, 2), new(2023, 12, 29)));
        var source = new SourceSettings { Name = "research", Kind = "evidence", Location = "dataset" };
        var own = settings with { Series = [new() { Timeframe = "1d", Adjustment = "raw", MissingReason = Trades, Sources = [source] }] };
        var research = new OneFileDataset(own, new(path, "0123", Midnight(new(2023, 1, 2)), Midnight(new(2023, 12, 29)), DateTimeOffset.UnixEpoch));
        var rounds = new FileInventory(own, catalogue, research, new(own, research, NullLogger<HistoryCutWriter>.Instance), TimeProvider.System, NullLogger<FileInventory>.Instance) { Days = inventory.Days };
        for (var round = 0; round < 2; round++)
        {
            await rounds.TryRoundAsync(default);
            Assert.NotNull(catalogue.ListFiles("research")[path].Problem);
        }
    }

    [Fact]
    public async Task WhenTheDriveIsLost_HealthSaysSoAndRequestsWait()
    {
        await RoundAsync();
        Assert.Equal("ok", ServiceHealth.Read(inventory).Status);
        Directory.Move(root, root + "-away");
        try
        {
            Assert.Equal("attention", ServiceHealth.Read(inventory).Status);
            Assert.False(await inventory.TryRoundAsync(default));
            Assert.Equal(503, Refused(() => files.Find("AAPL", "1d", 2023, "raw")));
        }
        finally
        {
            Directory.Move(root + "-away", root);
        }
    }

    [Fact]
    public async Task AnAbsurdPeriod_IsRefused()
    {
        await RoundAsync();
        Assert.Equal(400, Refused(() => files.CreateDataset(CandleService.Reader.TradingFlow, Request("[\"AAPL\"]", new(2, 1, 1), new(2023, 12, 31)))));
    }

    [Fact]
    public void BeforeAllFilesWereGoneThrough_NothingIsAnswered() =>
        Assert.Equal(503, Refused(() => files.Find("AAPL", "1d", 2023, "raw")));

    [Fact]
    public async Task WithoutTheDrive_NothingIsCreated()
    {
        var away = settings with { DataRoot = Path.Combine(root, "unplugged") };
        var datasets = new EvidenceDatasets(away);
        var waiting = new FileInventory(away, new(Path.Combine(away.ServiceRoot, "catalogue.db")), datasets,
            new(away, datasets, NullLogger<HistoryCutWriter>.Instance), TimeProvider.System, NullLogger<FileInventory>.Instance);
        Assert.False(await waiting.TryRoundAsync(default));
        Assert.False(Directory.Exists(away.DataRoot));
        Assert.Equal("attention", ServiceHealth.Read(waiting).Status);
    }

    [Fact]
    public async Task HistoryCut_KeepsOnlyOpenDays_WithTheRealCloseAndDownloadTime()
    {
        var source = Path.Combine(root, "research.parquet");
        var received = new DateTimeOffset(2026, 11, 11, 17, 0, 0, TimeSpan.Zero);
        EvidenceRow Row(string symbol, DateOnly day, long close) => new()
        {
            Symbol = symbol, SecurityId = "id-" + symbol, Start = Microseconds(Midnight(day)), Scale = 6, Open = 1_500_000, High = 2_000_000, Low = 1_000_000,
            Close = close, Volume = 100, TradeCount = null, AveragePrice = 1_234_567, Received = Microseconds(received)
        };
        await ParquetSerializer.SerializeAsync(new[] { Row("B", new(2025, 11, 3), 1_100_000), Row("A", new(2025, 10, 31), 9), Row("A", new(2025, 11, 3), 201_140_000) }, source);
        var file = new EvidenceDatasets.DatasetFile(source, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))), default, default, received);
        var target = Path.Combine(root, "cut.parquet");
        var writer = new HistoryCutWriter(settings, new(settings), NullLogger<HistoryCutWriter>.Instance);
        await writer.WriteAsync([file], new(new(2025, 11, 1), new(2026, 7, 8)), target, inventory.Days!, default);

        var rows = await ParquetSerializer.DeserializeAsync<CutRow>(target);
        Assert.Equal([("A", 201.14, 1.234567), ("B", 1.1, 1.234567)], rows.Data.Select(row => (row.Symbol!, row.Close, row.AveragePrice!.Value)));
        Assert.All(rows.Data, row => Assert.Equal((Microseconds(new(2025, 11, 3, 21, 0, 0, TimeSpan.Zero)), Microseconds(received)), (row.End, row.Received)));
        Assert.Equal(received, await CandleFileReader.ReadReceivedUntilAsync(target, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.WriteAsync([file with { Sha256 = "other" }], new(new(2025, 11, 1), new(2026, 7, 8)), target + "2", inventory.Days!, default));
        Assert.False(File.Exists(target + "2"));
    }

    [Fact]
    public async Task Programs_AreAnsweredOnThePipe_AndTheBrowserPortShowsOnlyHealth()
    {
        await DailyFileAsync("a", ("AAPL", new(2023, 1, 2), new(2023, 12, 29)));
        await RoundAsync();
        var pipeName = $"candle-service-tests-{Guid.NewGuid():N}";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0);
            kestrel.ListenNamedPipe(pipeName);
        });
        builder.Services.AddSingleton(files).AddSingleton(inventory);
        await using var app = builder.Build();
        app.MapCandleRequests();
        await app.StartAsync();

        using var program = new HttpClient(new SocketsHttpHandler { ConnectCallback = async (_, stop) =>
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(stop);
            return pipe;
        } }) { BaseAddress = new("http://localhost") };
        const string request = "/v1/files?symbol=AAPL&timeframe=1d&year=2023";
        // Files are given to everybody; only a dataset needs the name, because it says when that program treats a candle as known.
        Assert.Equal(HttpStatusCode.OK, (await program.GetAsync(request)).StatusCode);
        var unnamed = await program.PostAsync("/v1/datasets", new StringContent("""{"timeframe":"1d","symbols":"all","from":"2023-01-01","to":"2023-12-31"}"""));
        Assert.True(unnamed.StatusCode == HttpStatusCode.Unauthorized, await unnamed.Content.ReadAsStringAsync());
        program.DefaultRequestHeaders.Add(CandleService.Reader.Header, "tradingflow");
        var answer = await program.GetFromJsonAsync<JsonElement>(request);
        Assert.Equal(260, answer.GetProperty("files")[0].GetProperty("symbol_rows").GetInt32());
        var created = await program.PostAsync("/v1/datasets", new StringContent("""{"timeframe":"1d","symbols":"all","from":"2023-01-01","to":"2023-12-31"}""", null, "application/json"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await program.PostAsync("/v1/datasets", new StringContent("""{"timeframe":"1d","symbols":["AAPL"],"from":"2023-01-01","to":"2023-12-31"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await program.PostAsync("/v1/datasets", new StringContent("{}", null, "application/json"))).StatusCode);

        using var browser = new HttpClient { BaseAddress = new(app.Urls.First(url => url.StartsWith("http://127"))) };
        browser.DefaultRequestHeaders.Add(CandleService.Reader.Header, "tradingflow");
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/v1/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(request)).StatusCode);
    }

    private async Task RoundAsync() => Assert.True(await inventory.TryRoundAsync(default));

    private static int Refused(Func<object> request) => Assert.Throws<RequestRefused>(request).Status;

    private static DatasetRequest Request(string symbols, DateOnly from, DateOnly to) => new("1d", JsonDocument.Parse(symbols).RootElement, from, to);

    // Writes a daily file in Market Predictor's layout with a candle on every weekday of each period.
    private async Task<string> DailyFileAsync(string name, params (string Symbol, DateOnly From, DateOnly Until)[] stocks)
    {
        var path = Path.Combine(root, "daily", name + ".parquet");
        await ParquetSerializer.SerializeAsync(stocks.SelectMany(stock => WeekdaysBetween(stock.From, stock.Until)
            .Select(day => new DailyRow { Ticker = stock.Symbol, Start = Midnight(day).UtcDateTime })).ToArray(), path);
        return path;
    }

    private static ExchangeDays Weekdays(DateOnly from, DateOnly until) => new(WeekdaysBetween(from, until).ToDictionary(day => day, day => Midnight(day).AddHours(16)));

    private static IEnumerable<DateOnly> WeekdaysBetween(DateOnly from, DateOnly until) =>
        Enumerable.Range(0, until.DayNumber - from.DayNumber + 1).Select(from.AddDays).Where(day => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));

    // The start of a New York day.
    private static DateTimeOffset Midnight(DateOnly day)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone));
    }

    private static long Microseconds(DateTimeOffset time) => (time - DateTimeOffset.UnixEpoch).Ticks / 10;

    /// <summary>A research dataset with one file, as its list describes it.</summary>
    private sealed class OneFileDataset(CandleServiceSettings settings, EvidenceDatasets.DatasetFile file) : EvidenceDatasets(settings)
    {
        public override Task<IReadOnlyList<DatasetFile>> ListFilesAsync(string datasetId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DatasetFile>>([file]);
    }

    private sealed class DailyRow
    {
        [JsonPropertyName("ticker")] public string? Ticker { get; set; }

        [JsonPropertyName("bar_start_utc")] public DateTime Start { get; set; }
    }

    private sealed class CutRow
    {
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }

        [JsonPropertyName("end_utc_us")] public long End { get; set; }

        [JsonPropertyName("received_utc_us")] public long Received { get; set; }

        [JsonPropertyName("close")] public double Close { get; set; }

        [JsonPropertyName("average_price")] public double? AveragePrice { get; set; }
    }

    private sealed class EvidenceRow
    {
        [JsonPropertyName("symbol"), ParquetRequired] public string Symbol { get; set; } = "";

        [JsonPropertyName("security_id"), ParquetRequired] public string SecurityId { get; set; } = "";

        [JsonPropertyName("bar_start_utc_us")] public long Start { get; set; }

        [JsonPropertyName("price_scale")] public int Scale { get; set; }

        [JsonPropertyName("open_price_units")] public long Open { get; set; }

        [JsonPropertyName("high_price_units")] public long High { get; set; }

        [JsonPropertyName("low_price_units")] public long Low { get; set; }

        [JsonPropertyName("close_price_units")] public long Close { get; set; }

        [JsonPropertyName("vwap_price_units")] public long? AveragePrice { get; set; }

        [JsonPropertyName("volume")] public long Volume { get; set; }

        [JsonPropertyName("trade_count")] public long? TradeCount { get; set; }

        [JsonPropertyName("received_at_utc_us")] public long Received { get; set; }
    }
}
