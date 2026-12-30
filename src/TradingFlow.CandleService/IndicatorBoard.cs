using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using TradingFlow.Domain.Market;

namespace TradingFlow.CandleService;

/// <summary>TradingFlow's indicators for the newest finished candle of one length, from prices adjusted for splits and dividends.</summary>
public sealed record StockIndicators(string Symbol, string Timeframe, DateTimeOffset CandleStart, DateTimeOffset CandleEnd, DateTimeOffset CalculatedAtUtc, IndicatorSnapshot Values);

/// <summary>
/// Keeps the indicators of every registered stock calculated after each finished candle, with the same calculation TradingFlow uses.
/// It works through the stocks that have something new, so when it is slow it skips to the newest candle and never falls further behind.
/// </summary>
public sealed class IndicatorBoard(
    MinuteCollector collector, MinuteStore store, TradingDays days, DailyPrices prices, RecentCandles candles, TimeProvider clock, ILogger<IndicatorBoard> logger) : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(string Symbol, string Timeframe), StockIndicators> board = new();
    private readonly ConcurrentDictionary<string, Calculated> done = new(StringComparer.Ordinal);

    /// <summary>What a stock's last calculation was made from.</summary>
    private sealed record Calculated(long Sequence, DateTimeOffset? DaysReadUtc, DateTimeOffset Until);

    /// <summary>How long the last round took, in seconds.</summary>
    public double LastRoundSeconds { get; private set; }

    /// <summary>Why indicators are missing or older than their candles, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>A stock's newest indicators, or null while they are not calculated yet.</summary>
    public StockIndicators? Find(string symbol, string timeframe) => board.GetValueOrDefault((symbol, timeframe));

    /// <summary>Repeats the round until the service stops; a failure waits a minute.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = CheckInterval;
            try
            {
                if (store.IsOpen && days.IsLoaded) await CalculateAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                Problem = StockRequests.Describe(error);
                logger.LogWarning(error, "The indicators could not be calculated: {Problem}", Problem);
                wait = RetryInterval;
            }

            await Task.Delay(wait, clock, stoppingToken);
        }
    }

    /// <summary>
    /// Calculates every stock whose candles changed since its last calculation. When the daily candles cannot be read the ones from before
    /// are used, and the failure is thrown at the end.
    /// </summary>
    internal async Task CalculateAsync(CancellationToken cancellationToken)
    {
        // Read before the periods: a minute stored in between is then seen as new in the next round and never skipped.
        var sequences = store.Symbols.ToDictionary(symbol => symbol, store.LastSequenceOf, StringComparer.Ordinal);
        var stocks = collector.Stocks().Where(stock => collector.IsCurrent(stock.Value)).ToDictionary(stock => stock.Key, stock => stock.Value!);
        foreach (var gone in done.Keys.Except(stocks.Keys, StringComparer.Ordinal)) Forget(gone);
        ExceptionDispatchInfo? failure = null;
        try
        {
            await prices.RefreshAsync(stocks.Keys, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            failure = ExceptionDispatchInfo.Capture(error);
        }

        CalculateAll(stocks.Where(stock => IsDue(stock.Key, stock.Value)).ToArray(), sequences, cancellationToken);
        failure?.Throw();
    }

    // Calculates two stocks at a time. One that fails is logged and tried again with its next candle; the others go on.
    private void CalculateAll(KeyValuePair<string, Coverage>[] due, Dictionary<string, long> sequences, CancellationToken cancellationToken)
    {
        if (due.Length == 0) return;
        var started = Stopwatch.GetTimestamp();
        var failed = 0;
        Parallel.ForEach(due, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken }, stock =>
        {
            var state = new Calculated(sequences.GetValueOrDefault(stock.Key), prices.ReadUtc(stock.Key), stock.Value.Until);
            try
            {
                Calculate(stock.Key, stock.Value, state);
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref failed);
                logger.LogWarning(error, "The indicators of {Symbol} could not be calculated.", stock.Key);
            }

            done[stock.Key] = state;
        });
        Problem = failed == 0 ? null : $"The indicators of {failed} stocks could not be calculated.";
        LastRoundSeconds = Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds, 1);
    }

    // A longer candle can also finish without a new minute, when its last minutes had no trades; that is checked every five minutes.
    private bool IsDue(string symbol, Coverage read) => !done.TryGetValue(symbol, out var last) || last.Sequence != store.LastSequenceOf(symbol)
        || last.DaysReadUtc != prices.ReadUtc(symbol) || HasNewPeriod(last, read);

    // Whether a five-minute period, and with it perhaps a longer one, ended since the last calculation. It is looked at again a minute later,
    // when Alpaca was asked a second time for the period's last minute.
    private static bool HasNewPeriod(Calculated last, Coverage read) => PeriodOf(last.Until) != PeriodOf(read.Until) || PeriodOf(last.Until.AddMinutes(-1)) != PeriodOf(read.Until.AddMinutes(-1));

    private static long PeriodOf(DateTimeOffset time) => time.UtcTicks / FiveMinutes.Ticks;

    // Calculates one stock. Lengths over a minute are built again only when a period ended or the daily candles were read again, so a correction
    // of an earlier minute reaches them within five minutes.
    private void Calculate(string symbol, Coverage read, Calculated state)
    {
        var onlyMinutes = done.TryGetValue(symbol, out var last) && last.DaysReadUtc == state.DaysReadUtc && !HasNewPeriod(last, read);
        var minutes = candles.ReadMinutes(symbol, read, read.Until.AddDays(-RecentDays), adjusted: true) ?? [];
        foreach (var timeframe in onlyMinutes ? ["1m"] : RecentCandles.Timeframes)
        {
            var series = timeframe == "1d" ? candles.ReadDays(symbol, adjusted: true) ?? [] : candles.Build(minutes, timeframe, read);
            if (series.Count == 0 || timeframe != "1m" && IsSame(Find(symbol, timeframe), series[^1], state.DaysReadUtc)) continue;
            var values = days.Indicators.Compute(RecentCandles.ToBars(series, read, "all"))[^1];
            board[(symbol, timeframe)] = new(symbol, timeframe, series[^1].Start, series[^1].End, clock.GetUtcNow(), values);
        }
    }

    /// <summary>How many calendar days of minutes go into the calculation; the same as TradingFlow's live state.</summary>
    public const int RecentDays = 45;

    // Whether the newest longer candle was already calculated from these values and this adjustment.
    private static bool IsSame(StockIndicators? calculated, Candle newest, DateTimeOffset? daysReadUtc) => calculated is not null && calculated.CandleStart == newest.Start
        && calculated.Values.CurrentPrice == (decimal)newest.Close && calculated.Values.CurrentVolume == newest.Volume && calculated.CalculatedAtUtc >= daysReadUtc;

    // Drops a stock that is no longer registered.
    private void Forget(string symbol)
    {
        done.TryRemove(symbol, out _);
        foreach (var timeframe in RecentCandles.Timeframes) board.TryRemove((symbol, timeframe), out _);
    }
}
