using System.Text;
using Microsoft.Extensions.Logging;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Regime;

namespace TradingFlow.Data.Reference;

/// <summary>
/// FRED's VIX closes, completed by Cboe's own public file. FRED sometimes publishes a close only after the market has opened (on 29 Dec 2026 eight
/// minutes after), and every strategy that sizes by VIX then has to wait. FRED's values always count where it has them. Cboe is asked only when FRED
/// cannot be read or does not have the last finished weekday, and it only adds days after FRED's last one.
/// </summary>
public sealed class VixCloseSourceWithCboe(IVixCloseSource fred, Func<HttpClient> createClient, TimeProvider clock, ILogger<VixCloseSourceWithCboe>? logger = null, TimeSpan? fredLimit = null)
    : IVixCloseSource, IDisposable
{
    /// <summary>Cboe's file with the daily VIX values since 1990. No key is needed.</summary>
    public static readonly Uri CboeUrl = new("https://cdn.cboe.com/api/global/us_indices/daily_prices/VIX_History.csv");

    /// <summary>How long an answer of Cboe and a failure of either source is remembered, so that a list of stocks does not wait for the same thing again and again.</summary>
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(5);

    // FRED normally answers within three seconds, but can hang. The Desk waits 35 seconds in all, so Cboe must get its turn before that.
    private readonly TimeSpan fredLimit = fredLimit ?? TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile FredFailure? fredFailure;
    private (VixCloseSeries? Closes, DateTimeOffset AskedAtUtc)? cboe;

    /// <summary>Returns the closes of the last 40 calendar days.</summary>
    public Task<VixCloseSeries> LoadLatestAsync(CancellationToken cancellationToken) => LoadSinceAsync(NewYorkToday().AddDays(-40), cancellationToken);

    /// <summary>Returns the closes since a day. Throws FRED's error when neither source could be read, so the caller refuses the entry as before.</summary>
    public async Task<VixCloseSeries> LoadSinceAsync(DateOnly from, CancellationToken cancellationToken)
    {
        var (closes, error) = await ReadFredAsync(from, cancellationToken);
        if (closes is null)
        {
            if (await ReadCboeAsync(cancellationToken) is not { } instead)
            {
                logger?.LogWarning("Neither FRED nor Cboe gave the VIX closes, so strategies that size by VIX buy nothing for now.");
                throw new InvalidOperationException("The VIX closes could not be read from FRED or Cboe. " + error!.Message, error);
            }

            logger?.LogWarning("FRED could not be read; the VIX closes up to {LastDay} come from Cboe.", instead.LastDate);
            return instead.Since(from);
        }

        if (closes.LastDate >= LastFinishedWeekday(NewYorkToday()) || await ReadCboeAsync(cancellationToken) is not { } newer) return closes;
        if (!closes.HasSameLatestSharedCloseAs(newer))
        {
            logger?.LogWarning("Cboe's VIX closes differ from FRED's up to {Day}, so Cboe's newer closes are not used.", closes.LastDate);
            return closes;
        }

        return closes.WithLaterDaysOf(newer.Since(from));
    }

    /// <summary>Releases the lock and FRED's reader.</summary>
    public void Dispose()
    {
        gate.Dispose();
        (fred as IDisposable)?.Dispose();
    }

    // Reads FRED within its time limit. A failure is returned, not thrown, and remembered for a few minutes; the caller's own cancellation goes through.
    private async Task<(VixCloseSeries? Closes, Exception? Error)> ReadFredAsync(DateOnly from, CancellationToken cancellationToken)
    {
        if (fredFailure is { } known && clock.GetUtcNow() - known.AtUtc < AskAgainAfter) return (null, known.Error);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(fredLimit);
        try
        {
            return (await fred.LoadSinceAsync(from, limit.Token), null);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var error = exception is OperationCanceledException ? new TimeoutException($"FRED did not answer within {fredLimit.TotalSeconds:0} seconds.", exception) : exception;
            logger?.LogWarning("FRED's VIX closes could not be read: {Problem}", error.Message);
            fredFailure = new(error, clock.GetUtcNow());
            return (null, error);
        }
    }

    // The weekday before today. After an exchange holiday Cboe is asked although nothing is missing, which costs one request and changes no value.
    private static DateOnly LastFinishedWeekday(DateOnly today)
    {
        var day = today.AddDays(-1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(-1);
        return day;
    }

    private DateOnly NewYorkToday() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), VixRegime.NewYorkTimeZone).DateTime);

    // Reads Cboe's file, or returns null with a warning in the log when that fails. The row of a day that is not over yet is left out, because its value can still change.
    private async Task<VixCloseSeries?> ReadCboeAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            if (cboe is { } kept && now - kept.AskedAtUtc < AskAgainAfter) return kept.Closes?.Before(NewYorkToday());
            VixCloseSeries? closes = null;
            try
            {
                using var http = createClient();
                closes = VixCloseSeries.ParseCboeCsv(Encoding.UTF8.GetString(await http.GetByteArrayAsync(CboeUrl, cancellationToken)));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(exception, "The VIX closes could not be read from Cboe at {Url}.", CboeUrl);
            }

            cboe = (closes, now);
            return closes?.Before(NewYorkToday());
        }
        finally
        {
            gate.Release();
        }
    }

    // A failed read of FRED and when it happened.
    private sealed record FredFailure(Exception Error, DateTimeOffset AtUtc);
}
