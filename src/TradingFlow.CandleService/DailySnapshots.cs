using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace TradingFlow.CandleService;

/// <summary>Which daily candles a program wants at once: the stocks, the last trading day, how many calendar days up to it, and what for.</summary>
public sealed record SnapshotRequest(string[]? Stocks, DateOnly? Until, int? CalendarDays, string? Purpose = null);

/// <summary>
/// What a snapshot has of one stock. Result is "complete", "starts later", "missing days", "no candles" or "not accepted by Alpaca". AdjustedAfterUntil says that the
/// adjusted price of the last day differs from the traded one: a split or dividend from after that day was known at the download and is in all adjusted prices.
/// </summary>
public sealed record SnapshotStock(string Symbol, string Result, DateOnly? FirstDay, DateOnly? LastDay, IReadOnlyList<DateOnly>? MissingDays, bool AdjustedAfterUntil);

/// <summary>A snapshot that is asked for: its number, who asked, and the exact question.</summary>
internal sealed record SnapshotJob(string Id, string Reader, DateOnly From, DateOnly Until, string[] Stocks, string? Purpose, bool HasSealedDays, DateTimeOffset AskedAtUtc);

/// <summary>
/// Downloads daily candles of up to 3,000 stocks at once into one file that never changes, as traded and as adjusted for splits and dividends. It does not touch the
/// collected stocks: one job at a time, a request a second at most, never while new minutes are being read and never around the trading session.
/// </summary>
public sealed class DailySnapshots(
    StockRequests alpaca, TradingDays days, MinuteCollector minutes, CandleServiceSettings settings, IConfiguration configuration, TimeProvider clock, ILogger<DailySnapshots> logger) : BackgroundService
{
    private const string Contract = "daily-snapshot.v1";
    private const string LiveScoring = "live scoring";
    private const int MostStocks = 3_000;
    // So many stocks and 410 calendar days fit into one page of Alpaca's answer.
    private const int StocksPerRequest = 30;
    private const int MostAttempts = 5;
    // Live scoring looks at the present; an older last day would open sealed days for another use.
    private const int NewestDays = 5;
    private const int MostScoringDays = 410;
    private static readonly TimeSpan BetweenRequests = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AroundSession = TimeSpan.FromMinutes(5);
    private static readonly TimeOnly Open = new(9, 30);
    private readonly Channel<SnapshotJob> jobs = Channel.CreateBounded<SnapshotJob>(1);
    private readonly Lock starting = new();
    private volatile SnapshotJob? current;
    private volatile int stocksRead;
    private volatile string? waitingFor;

    private string Folder => Path.Combine(settings.ServiceRoot, "daily-snapshots");

    /// <summary>Adds the two requests to the pipe.</summary>
    public static void Map(RouteGroupBuilder pipe)
    {
        pipe.MapPost("/daily-snapshots", async (HttpContext context, DailySnapshots snapshots) => Results.Json(snapshots.Start(CandlePipe.ReaderOf(context),
            await JsonSerializer.DeserializeAsync<SnapshotRequest>(context.Request.Body, CandleFiles.Json, context.RequestAborted)), CandleFiles.Json, statusCode: 202));
        pipe.MapGet("/daily-snapshots/{id}", (HttpContext context, DailySnapshots snapshots, string id) => Results.Text(snapshots.Read(CandlePipe.ReaderOf(context), id), "application/json"));
    }

    /// <summary>Accepts one job, or refuses it with the reason. A second request while one is being loaded has to come again later.</summary>
    internal object Start(Reader reader, SnapshotRequest? request)
    {
        if (!days.IsLoaded || !alpaca.IsConfigured) throw new RequestRefused(503, "The service is starting.");
        var now = clock.GetUtcNow();
        var finished = days.All.Where(day => day.Close + DailyCollector.AfterClose <= now).Select(day => day.Day).ToArray();
        if (request?.Stocks is not { Length: > 0 and <= MostStocks }) throw new RequestRefused(400, $"Name 1 to {MostStocks} stocks.");
        if (request.Until is not { } until || !finished.Contains(until)) throw new RequestRefused(400, $"Until must be a trading day whose daily candle is finished; the newest is {finished[^1]:yyyy-MM-dd}.");
        if (request.CalendarDays is not > 0 || request.CalendarDays > until.DayNumber - days.All[0].Day.DayNumber)
            throw new RequestRefused(400, $"Calendar_days must be at least 1 and reach back to {days.All[0].Day:yyyy-MM-dd} at most.");
        var from = until.AddDays(-request.CalendarDays.Value);
        var isSealed = !reader.MayRead(from, until);
        if (isSealed) RequireLiveScoring(reader, request, until, finished);
        var job = new SnapshotJob($"daily-{until:yyyyMMdd}-{Guid.NewGuid():N}", reader.Name, from, until,
            [.. request.Stocks.Select(StockName.Read).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], request.Purpose, isSealed, now);
        lock (starting)
        {
            if (current is { } running) throw new RequestRefused(429, $"The snapshot {running.Id} is being loaded. Ask again when it is finished.");
            FixedDatasets.SaveOnce(PathOf(job.Id, "request.json"), JsonSerializer.Serialize(job, CandleFiles.Json));
            (stocksRead, waitingFor, current) = (0, null, job);
            jobs.Writer.TryWrite(job);
        }

        logger.LogInformation("{Reader} asked for the daily snapshot {Id}: {Stocks} stocks from {From} to {Until}. Purpose={Purpose} SealedDays={SealedDays}",
            reader.Name, job.Id, job.Stocks.Length, from, until, request.Purpose, isSealed);
        return new { contract = Contract, id = job.Id, state = "loading" };
    }

    /// <summary>The state of a snapshot of this reader: loading with its progress, failed with the reason, or ready with its list of contents.</summary>
    internal string Read(Reader reader, string id)
    {
        if (!id.All(letter => Char.IsAsciiLetterOrDigit(letter) || letter == '-') || !File.Exists(PathOf(id, "request.json")) || ReadJob(id) is var job && job.Reader != reader.Name)
            throw new RequestRefused(404, "There is no snapshot with this id.");
        // Read before the files: a job that ends in between has written its list by then.
        var running = current;
        if (File.Exists(PathOf(id, "manifest.json"))) return File.ReadAllText(PathOf(id, "manifest.json"));
        if (File.Exists(PathOf(id, "failed.json"))) return File.ReadAllText(PathOf(id, "failed.json"));
        return JsonSerializer.Serialize(running?.Id == id
            ? new { contract = Contract, id, state = "loading", stocks_read = stocksRead, stocks = job.Stocks.Length, waiting_for = waitingFor, reason = (string?)null }
            : new { contract = Contract, id, state = "failed", stocks_read = 0, stocks = job.Stocks.Length, waiting_for = (string?)null, reason = (string?)"The service was restarted. Ask for a new snapshot." }, CandleFiles.Json);
    }

    /// <summary>Works through one job after the other. A failure ends the job, never the service.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in jobs.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await LoadAsync(job, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                var reason = StockRequests.Describe(error);
                logger.LogWarning(error, "The daily snapshot {Id} failed: {Problem}", job.Id, reason);
                TrySaveFailure(job, reason);
            }

            current = null;
        }
    }

    /// <summary>Downloads everything, writes the file and then the list of its contents. Nothing is given out before both are on the disk.</summary>
    internal async Task LoadAsync(SnapshotJob job, CancellationToken cancellationToken)
    {
        var trading = days.All.Where(day => day.Day >= job.From && day.Day <= job.Until).ToDictionary(day => day.Day);
        var stocks = new List<SnapshotStock>();
        var path = PathOf(job.Id, "candles.parquet");
        var rows = await CandleParquet.WriteAsync(path, ReadGroupsAsync(job, trading, stocks, cancellationToken), cancellationToken);
        var reader = Reader.Find(job.Reader)!;
        await using var file = File.OpenRead(path);
        var checksum = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
        FixedDatasets.SaveOnce(PathOf(job.Id, "manifest.json"), JsonSerializer.Serialize(new
        {
            contract = Contract, id = job.Id, state = "ready", purpose = job.Purpose, has_sealed_days = job.HasSealedDays, from = job.From, until = job.Until, trading_days = trading.Count,
            stocks_sha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(job.Stocks))), feed = "sip", asked_at_utc = job.AskedAtUtc, finished_at_utc = clock.GetUtcNow(),
            names_of = job.Until, adjustment = "Rows with adjustment \"raw\" are as traded. Rows with \"all\" contain every split and dividend Alpaca knew at their received_utc_us.",
            known = new { rule = reader.Clock, seconds_after_end = reader.KnownAfterSeconds["1d"], basis = "modelled: the candles were downloaded later, so only end_utc_us plus these seconds says when a program could have known them" },
            file = new { path, sha256 = checksum, rows, format = "parquet" }, results = stocks.CountBy(stock => stock.Result).ToDictionary(), stocks
        }, CandleFiles.Json));
        logger.LogInformation("The daily snapshot {Id} is ready with {Rows} candles.", job.Id, rows);
    }

    // Reads group after group; each gives one block as traded and one adjusted, so few candles are in memory at once.
    private async IAsyncEnumerable<IReadOnlyList<Candle>> ReadGroupsAsync(SnapshotJob job, Dictionary<DateOnly, TradingDay> trading, List<SnapshotStock> stocks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var group in job.Stocks.Chunk(StocksPerRequest))
        {
            var raw = await ReadAsync(group, "raw", trading, job.Until, cancellationToken);
            var adjusted = await ReadAsync(group, "all", trading, job.Until, cancellationToken);
            foreach (var symbol in group) stocks.Add(Describe(symbol, trading, raw[symbol].ToArray(), adjusted[symbol].ToArray()));
            yield return raw.SelectMany(stock => stock).ToArray();
            yield return adjusted.SelectMany(stock => stock).ToArray();
            stocksRead += group.Length;
        }
    }

    // Asks for one price series and tries again after a failure, a few times.
    private async Task<ILookup<string, Candle>> ReadAsync(string[] group, string adjustment, Dictionary<DateOnly, TradingDay> trading, DateOnly until, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
            try
            {
                await WaitForTurnAsync(cancellationToken);
                var (bars, received) = await alpaca.ReadAsync(group, "1d", adjustment, trading.Values.Min(day => day.Start).AddHours(-4), trading.Values.Max(day => day.Start), cancellationToken, until);
                return bars.Where(bar => trading.ContainsKey(ExchangeDays.NewYorkDay(bar.StartUtc)))
                    .Select(bar => DailyCollector.ToCandle(bar, trading[ExchangeDays.NewYorkDay(bar.StartUtc)], received) with { Adjustment = adjustment, Arrival = Arrival.History })
                    .OrderBy(candle => candle.Symbol, StringComparer.Ordinal).ThenBy(candle => candle.Start).ToLookup(candle => candle.Symbol, StringComparer.Ordinal);
            }
            catch (Exception error) when (attempt < MostAttempts && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("A request for a daily snapshot failed and is repeated: {Problem}", StockRequests.Describe(error));
                waitingFor = "a pause after a failed request";
                await Task.Delay(PauseAfterFailure, clock, cancellationToken);
            }
    }

    // Trading Flow comes first: waits a moment before each request, then for the trading session and for the reading of new minutes.
    private async Task WaitForTurnAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(BetweenRequests, clock, cancellationToken);
        while (WhyNotNow() is { } reason)
        {
            waitingFor = reason;
            await Task.Delay(BetweenRequests, clock, cancellationToken);
        }

        waitingFor = null;
    }

    /// <summary>Why nothing may be downloaded at this moment, or null.</summary>
    internal string? WhyNotNow()
    {
        var now = clock.GetUtcNow();
        if (days.All.Any(day => now >= TradingDays.At(day.Day, Open) - AroundSession && now < day.Close + AroundSession)) return "the end of the trading session";
        return minutes.IsReadingMinutes ? "the reading of new minutes" : null;
    }

    // Compares a stock's candles with the exchange's trading days.
    private SnapshotStock Describe(string symbol, Dictionary<DateOnly, TradingDay> trading, Candle[] raw, Candle[] adjusted)
    {
        if (raw.Length == 0) return new(symbol, alpaca.IsRefused(symbol) ? "not accepted by Alpaca" : "no candles", null, null, null, false);
        var present = raw.Select(candle => ExchangeDays.NewYorkDay(candle.Start)).ToHashSet();
        var both = present.Intersect(adjusted.Select(candle => ExchangeDays.NewYorkDay(candle.Start))).ToHashSet();
        var (first, last) = (present.Min(), present.Max());
        var missing = trading.Keys.Where(day => day >= first && !both.Contains(day)).Order().ToArray();
        var isAdjustedAfter = adjusted.Length > 0 && ExchangeDays.NewYorkDay(adjusted[^1].Start) == last && adjusted[^1].Close != raw[^1].Close;
        return new(symbol, missing.Length > 0 ? "missing days" : first > trading.Keys.Min() ? "starts later" : "complete", first, last, missing.Length > 0 ? missing : null, isAdjustedAfter);
    }

    // Sealed days are given out for Market Predictor's live scoring only, only when the user allowed it, only up to the present and no further back than it needs.
    private void RequireLiveScoring(Reader reader, SnapshotRequest request, DateOnly until, DateOnly[] finished)
    {
        if (request.Purpose != LiveScoring || reader != Reader.MarketPredictor) throw new RequestRefused(403, $"This period has sealed days. They are given out only to Market Predictor and with the purpose \"{LiveScoring}\".");
        if (!configuration.GetValue<bool>("CandleService:LiveScoringMayReadSealedDays")) throw new RequestRefused(403, "This period has sealed days, and the user has not allowed them for live scoring yet.");
        if (request.CalendarDays > MostScoringDays) throw new RequestRefused(403, $"Live scoring may read sealed days only for {MostScoringDays} calendar days.");
        if (!finished.TakeLast(NewestDays).Contains(until)) throw new RequestRefused(403, $"Live scoring may read sealed days only up to one of the newest {NewestDays} trading days.");
    }

    // Keeps the reason of a failure; when even that is impossible the snapshot shows as failed after a restart.
    private void TrySaveFailure(SnapshotJob job, string reason)
    {
        try
        {
            FixedDatasets.SaveOnce(PathOf(job.Id, "failed.json"), JsonSerializer.Serialize(new { contract = Contract, id = job.Id, state = "failed", reason }, CandleFiles.Json));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "The failure of the daily snapshot {Id} could not be stored.", job.Id);
        }
    }

    // Reads the stored question of a snapshot.
    private SnapshotJob ReadJob(string id) => JsonSerializer.Deserialize<SnapshotJob>(File.ReadAllText(PathOf(id, "request.json")), CandleFiles.Json)!;

    private string PathOf(string id, string file) => Path.Combine(Folder, id, file);
}
