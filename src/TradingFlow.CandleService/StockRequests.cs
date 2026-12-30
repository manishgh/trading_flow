using System.Collections.Concurrent;
using System.Net;
using TradingFlow.Alpaca;

namespace TradingFlow.CandleService;

/// <summary>
/// Asks Alpaca for candles of many stocks. One stock with an impossible name makes Alpaca refuse the whole request, so such a
/// stock is noted, left out for a day and the rest is asked again.
/// </summary>
public sealed class StockRequests(AlpacaBarReader alpaca, TimeProvider clock, ILogger<StockRequests> logger)
{
    private static readonly TimeSpan RefusalLasts = TimeSpan.FromDays(1);
    // Paper trading uses the same keys, so after "too many requests" this service is the one that waits. Less than a
    // minute, so that the next read of new minutes comes first and not another load of history.
    private static readonly TimeSpan PauseAfterTooMany = TimeSpan.FromSeconds(55);
    private DateTimeOffset pausedUntil;
    private readonly ConcurrentDictionary<string, DateTimeOffset> refused = new(StringComparer.Ordinal);

    /// <summary>Whether the Alpaca keys are set.</summary>
    public bool IsConfigured => alpaca.IsConfigured;

    /// <summary>Whether Alpaca refused this stock in the last day.</summary>
    public bool IsRefused(string symbol) => refused.TryGetValue(symbol, out var since) && clock.GetUtcNow() - since < RefusalLasts;

    /// <summary>Reads all pages for these stocks. Any other failure is thrown, so an incomplete answer is never used.</summary>
    public async Task<(IReadOnlyList<AlpacaBar> Bars, DateTimeOffset ReceivedAtUtc)> ReadAsync(
        IEnumerable<string> symbols, string timeframe, string adjustment, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken,
        DateOnly? namesOf = null)
    {
        var asked = symbols.Where(symbol => !IsRefused(symbol)).ToList();
        while (asked.Count > 0)
            try
            {
                return await AskAsync(() => alpaca.ReadAllAsync(asked, timeframe, adjustment, startUtc, endUtc, cancellationToken, namesOf));
            }
            catch (InvalidStockException invalid) when (asked.Remove(invalid.Symbol))
            {
                Refuse(invalid.Symbol);
            }

        return ([], clock.GetUtcNow());
    }

    /// <summary>Reads one page for one stock, or null when Alpaca refuses the stock.</summary>
    public async Task<AlpacaBarPage?> ReadPageAsync(
        string symbol, string timeframe, string adjustment, DateTimeOffset startUtc, DateTimeOffset endUtc, string? pageToken, CancellationToken cancellationToken)
    {
        try
        {
            return await AskAsync(() => alpaca.ReadPageAsync([symbol], timeframe, adjustment, startUtc, endUtc, pageToken, cancellationToken));
        }
        catch (InvalidStockException)
        {
            Refuse(symbol);
            return null;
        }
    }

    /// <summary>Says in plain words why a request failed, without its address.</summary>
    public static string Describe(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"Alpaca answered with HTTP {(int)status}.",
        HttpRequestException => "Alpaca could not be reached.",
        OperationCanceledException => "Alpaca did not answer in time.",
        _ => $"The candles could not be read or stored ({error.GetType().Name})."
    };

    // Sends one request unless Alpaca said a moment ago that there were too many.
    private async Task<T> AskAsync<T>(Func<Task<T>> request)
    {
        if (clock.GetUtcNow() < pausedUntil) throw TooMany();
        try
        {
            return await request();
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            pausedUntil = clock.GetUtcNow() + PauseAfterTooMany;
            throw;
        }
    }

    private static HttpRequestException TooMany() => new("Waiting after too many requests.", null, HttpStatusCode.TooManyRequests);

    // Remembers a refused stock and names it in the log.
    private void Refuse(string symbol)
    {
        refused[symbol] = clock.GetUtcNow();
        logger.LogWarning("Alpaca does not accept the stock {Symbol}; it is left out until tomorrow.", symbol);
    }
}
