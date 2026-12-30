using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using TradingFlow.Alpaca;

namespace TradingFlow.CandleService;

/// <summary>
/// Collects one-minute candles for every registered stock. A new stock first gets its history, one stock at a time. After that all
/// stocks are asked together once a minute from 04:00 to 20:00 New York time. It never opens Alpaca's live connection, because
/// TradingFlow's paper trading owns the only one, and it has no way to send an order.
/// </summary>
public sealed class MinuteCollector(
    StockRequests alpaca, MinuteStore store, TradingDays days, FinishedDays finished, CandleServiceSettings settings, TimeProvider clock,
    ILogger<MinuteCollector> logger) : BackgroundService
{
    /// <summary>A stock is late when its newest finished read is older than this during trading hours; the same limit as TradingFlow's.</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(3);

    private const int StocksPerRequest = 100;
    // Alpaca can still correct the last minutes, so each round reads them again.
    private static readonly TimeSpan ReadAgain = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    // Alpaca needs a moment after the minute ends to publish it.
    private static readonly TimeSpan AfterMinute = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, DateTimeOffset> failedLoads = new(StringComparer.Ordinal);

    /// <summary>Why the last read of new minutes failed, or null after a read without trouble.</summary>
    public string? Problem { get; private set; } = "The service is starting.";

    /// <summary>Why loading history or writing a finished day failed, or null. A stock that failed to load keeps it until it is loaded.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Whether new minutes are being asked for now; larger downloads wait for it.</summary>
    public bool IsReadingMinutes { get; private set; }

    /// <summary>Whether loading history waits because the computer is short of memory.</summary>
    public bool IsWaitingForMemory { get; private set; }

    /// <summary>The registered stocks Alpaca accepts, with how far each one is read; null for a stock not read yet.</summary>
    public IReadOnlyDictionary<string, Coverage?> Stocks()
    {
        var coverage = store.Coverage;
        return store.Symbols.Where(symbol => !alpaca.IsRefused(symbol)).ToDictionary(symbol => symbol, coverage.GetValueOrDefault, StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether a stock is read far enough to be asked together with the others: at least to the end of the trading day before, and in every
    /// finished day since.
    /// </summary>
    public bool IsCurrent(Coverage? read) => clock.GetUtcNow() is var now && read is not null && read.Until >= days.Before(days.Latest(now)).End && !finished.IsLeftOut(read, now);

    /// <summary>
    /// Whether a stock that was already collected is now behind. A stock without trades is not late while its reads succeed, and one that
    /// still gets its history is not late either.
    /// </summary>
    public bool IsLate(Coverage? read) => read is not null && ExchangeDays.NewYorkDay(read.Until) >= read.AddedDay && read.Until < days.NewestEnd(clock.GetUtcNow()) - LateAfter;

    /// <summary>Waits for the drive and the exchange calendar, then reads new minutes and does the slow work side by side.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!alpaca.IsConfigured)
        {
            Problem = "The Alpaca keys are missing.";
            logger.LogWarning("No candles are collected because the Alpaca keys are missing.");
            return;
        }

        while ((Problem = (await TryAsync(OpenAsync, stoppingToken)).Problem) is not null) await Task.Delay(RetryInterval, clock, stoppingToken);
        await Task.WhenAll(RepeatEveryMinuteAsync(stoppingToken), RepeatSlowWorkAsync(stoppingToken));
    }

    // Opens the journal. The data folder must already exist: creating it could silently start a second store on the wrong drive.
    private async Task<bool> OpenAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(settings.DataRoot)) throw new DirectoryNotFoundException();
        store.Open();
        await days.RefreshAsync(cancellationToken);
        return true;
    }

    // Reads the new minutes shortly after each full minute; a failed read is repeated with the next one, so no minute is lost.
    private async Task RepeatEveryMinuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            IsReadingMinutes = true;
            Problem = (await TryAsync(ReadNewMinutesAsync, stoppingToken)).Problem;
            IsReadingMinutes = false;
            var now = clock.GetUtcNow();
            await Task.Delay(Minute - TimeSpan.FromTicks(now.UtcTicks % Minute.Ticks) + AfterMinute, clock, stoppingToken);
        }
    }

    // Loads history and writes finished days, one thing at a time.
    private async Task RepeatSlowWorkAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var step = await TryAsync(LoadNextStockAsync, stoppingToken);
            if (!step.Worked && await TryAsync(finished.WriteNextAsync, stoppingToken) is var write) step = (write.Worked, step.Problem ?? write.Problem);
            if (step.Problem is not null || failedLoads.IsEmpty) LoadProblem = step.Problem;
            if (!step.Worked) await Task.Delay(RetryInterval, clock, stoppingToken);
        }
    }

    /// <summary>
    /// Asks for the minutes since the last read, for all stocks that are read to at least the trading day before. When one group of stocks
    /// fails the others are still read; the failure is thrown at the end. Without a connection nothing more is asked.
    /// </summary>
    internal async Task<bool> ReadNewMinutesAsync(CancellationToken cancellationToken)
    {
        await days.RefreshAsync(cancellationToken);
        var until = days.NewestEnd(clock.GetUtcNow());
        var due = Stocks().Where(stock => IsCurrent(stock.Value) && stock.Value!.Until < until).OrderBy(stock => stock.Value!.Until).ToArray();
        ExceptionDispatchInfo? failure = null;
        foreach (var group in due.Chunk(StocksPerRequest))
            try
            {
                await ReadGroupAsync(group, until, cancellationToken);
            }
            catch (Exception error) when (error is not (OperationCanceledException or HttpRequestException { StatusCode: null }))
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
            }

        failure?.Throw();
        return due.Length > 0;
    }

    // Reads and stores the new minutes of up to 100 stocks.
    private async Task ReadGroupAsync(KeyValuePair<string, Coverage?>[] group, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var (bars, received) = await alpaca.ReadAsync(group.Select(stock => stock.Key), "1m", "raw", group[0].Value!.Until - ReadAgain, until - Minute, cancellationToken);
        store.Save(bars.Where(bar => bar.StartUtc + Minute <= until && days.IsCollected(bar.StartUtc))
            .Select(bar => ToCandle(bar, received, received - bar.StartUtc - Minute <= LateAfter ? Arrival.Live : Arrival.Refill)),
            group.Where(stock => !alpaca.IsRefused(stock.Key)).ToDictionary(stock => stock.Key, stock => stock.Value! with { Until = until }));
    }

    /// <summary>
    /// Loads one stock that is new or was not read since the trading day before. Every page is stored with how far it reached, so an
    /// interrupted load continues there. Returns false when there is nothing to load or memory is short.
    /// </summary>
    internal async Task<bool> LoadNextStockAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var stocks = Stocks();
        foreach (var solved in failedLoads.Keys.Where(symbol => !stocks.TryGetValue(symbol, out var read) || IsCurrent(read))) failedLoads.TryRemove(solved, out _);
        var next = stocks.FirstOrDefault(stock => !IsCurrent(stock.Value) && !(failedLoads.TryGetValue(stock.Key, out var failed) && now - failed < Minute));
        IsWaitingForMemory = next.Key is not null && ReadMemoryLoad() >= settings.PauseAtMemoryPercent;
        if (next.Key is null || IsWaitingForMemory) return false;
        failedLoads[next.Key] = now;
        await LoadAsync(next.Key, next.Value, now, cancellationToken);
        failedLoads.TryRemove(next.Key, out _);
        return true;
    }

    // Reads one stock page by page, oldest first.
    private async Task LoadAsync(string symbol, Coverage? known, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var until = days.NewestEnd(now);
        var first = FirstStart(now);
        var read = known is null ? new(first, first, ExchangeDays.NewYorkDay(first), finished.FirstUnfinishedDay(now)) : finished.Return(symbol, known, now);
        var from = known is null ? read.From : known.Until - ReadAgain;
        string? token = null;
        do
        {
            if (await alpaca.ReadPageAsync(symbol, "1m", "raw", from, until - Minute, token, cancellationToken) is not { } page) return;
            if (page.NextPageToken is not null && (page.NextPageToken == token || page.Bars.Count == 0)) throw new InvalidDataException("Alpaca's pages do not go on.");
            token = page.NextPageToken;
            var reached = token is null ? until : page.Bars[^1].StartUtc + Minute;
            store.Save(page.Bars.Where(bar => bar.StartUtc + Minute <= until && days.IsCollected(bar.StartUtc)).Select(bar => ToCandle(bar, page.ReceivedAtUtc,
                known is null || ExchangeDays.NewYorkDay(bar.StartUtc) < read.AddedDay ? Arrival.History : Arrival.Refill)), new Dictionary<string, Coverage> { [symbol] = read with { Until = reached } });
        } while (token is not null);
        logger.LogInformation("Loaded one-minute candles of {Symbol} from {From} to {Until}.", symbol, from, until);
    }

    // The start of the first trading day inside the history period.
    private DateTimeOffset FirstStart(DateTimeOffset now) => days.All.First(day => day.Start >= now.AddDays(-settings.HistoryDays)).Start;

    // Runs one step and says whether it had something to do; a failure is described and logged and never stops the service.
    private async Task<(bool Worked, string? Problem)> TryAsync(Func<CancellationToken, Task<bool>> step, CancellationToken stoppingToken)
    {
        try
        {
            return (await step(stoppingToken), null);
        }
        catch (Exception error) when (!stoppingToken.IsCancellationRequested)
        {
            var problem = StockRequests.Describe(error);
            logger.LogWarning(error, "Collecting minutes failed: {Problem}", problem);
            return (false, problem);
        }
    }

    // How much of the computer's memory is in use, in percent. A quick collection makes the runtime measure it now.
    private static long ReadMemoryLoad()
    {
        GC.Collect(0);
        var memory = GC.GetGCMemoryInfo(GCKind.Any);
        return memory.TotalAvailableMemoryBytes == 0 ? 0 : memory.MemoryLoadBytes * 100 / memory.TotalAvailableMemoryBytes;
    }

    /// <summary>Gives an Alpaca minute its end, its time of arrival and how it came.</summary>
    internal static Candle ToCandle(AlpacaBar bar, DateTimeOffset received, string arrival) => new(
        bar.Symbol, "1m", bar.StartUtc, bar.StartUtc + Minute, received, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume, bar.Vwap, bar.TradeCount, arrival);
}
