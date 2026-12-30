using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Signals;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>
/// Checks the held stocks once a minute without any open page and sends serious alerts to the phone, each once. While stocks are held, a message waits with ntfy:
/// during regular trading it is moved on every five minutes, afterwards to the next opening. When nobody moves it, the phone says that the stocks are not watched. It sends no order.
/// </summary>
public sealed class HeldStockWorker(IHeldStockWatch watch, PhoneMessages phone, IHeldTurnStore store, IPreparationCalendar calendar, TimeProvider clock, ILogger<HeldStockWorker> logger) : BackgroundService
{
    // Older news is on the desk only, so that the first start does not send weeks of it. Long enough for a computer that was off over a long weekend. Price signs are always sent.
    private static readonly TimeSpan NewWithin = TimeSpan.FromDays(5);
    private static readonly TimeSpan MoveEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WarnAfter = TimeSpan.FromMinutes(15);
    // ntfy keeps a waiting message for at most three days.
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(3);
    // Enough days to reach the next opening after a long weekend.
    private const int DaysAhead = 6;
    private (DateOnly Day, PreparationSession[] Sessions)? sessions;
    // When the waiting message arrives, or null while none waits.
    private DateTimeOffset? arrivesAt;
    // After a start of the site a message of the run before may still wait.
    private bool mayWait = true;
    private string? lastProblem;

    /// <summary>Runs until the site stops; a failure is logged once and tried again a minute later.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                await CheckOnceAsync(stoppingToken);
                lastProblem = null;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                // The type and message only: an address could contain the topic.
                if (lastProblem != error.Message) logger.LogWarning("Held stocks could not be checked, or the phone could not be told: {Problem} Error={ErrorType}", error.Message, error.GetType().Name);
                lastProblem = error.Message;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One check. Only a completed one moves the waiting message on.</summary>
    internal async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        var answer = await watch.ReadAsync(cancellationToken);
        if (!phone.IsOn) return;
        await SendNewAsync(answer.Alerts, cancellationToken);
        await MoveWarningAsync(answer, cancellationToken);
    }

    // Marks the alerts only after ntfy took the message; a message twice is better than none.
    private async Task SendNewAsync(IReadOnlyList<HeldStockAlert> alerts, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var recent = alerts.Where(alert => alert.IsSerious && (alert.IsPrice || now - alert.KnownAtUtc < NewWithin)).ToArray();
        if (recent.Length == 0) return;
        var sent = await store.ReadSentAsync(DateOnly.MinValue, cancellationToken);
        var fresh = recent.Select(alert => alert.Id).Where(id => !sent.Contains(id)).ToArray();
        if (fresh.Length == 0) return;
        await phone.SendAlertsAsync(fresh.Length, cancellationToken);
        await store.SaveSentAsync(fresh, now, cancellationToken);
    }

    // Moves the waiting message on after a complete check, or takes it back when nothing is held. An incomplete check leaves it alone, so that it arrives.
    private async Task MoveWarningAsync(HeldStockAlerts answer, CancellationToken cancellationToken)
    {
        if (!answer.IsWatched) return;
        var now = clock.GetUtcNow();
        var due = answer.HasStocks ? await FindDueAsync(now, cancellationToken) : null;
        if (due is not { } next || next - now > LongestWait)
        {
            if (mayWait) await phone.CancelWarningAsync(cancellationToken);
            (arrivesAt, mayWait) = (null, false);
        }
        else if (arrivesAt is not { } waiting || next - waiting >= MoveEvery)
        {
            await phone.WarnUnlessRepeatedAsync(next - now, cancellationToken);
            (arrivesAt, mayWait) = (next, true);
        }
    }

    // A quarter of an hour from now during regular trading, otherwise a quarter of an hour after the next opening. Null when no opening is known.
    private async Task<DateTimeOffset?> FindDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
        if (sessions?.Day != day)
            sessions = (day, (await calendar.LoadAsync(day, day.AddDays(DaysAhead), cancellationToken)).Sessions.Where(session => session.TradingDay).OrderBy(session => session.OpenUtc).ToArray());
        var next = sessions.Value.Sessions.FirstOrDefault(session => session.CloseUtc > now);
        return next is null ? null : (next.OpenUtc > now ? next.OpenUtc : now) + WarnAfter;
    }
}
