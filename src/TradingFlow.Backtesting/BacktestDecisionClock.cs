using System.Diagnostics;

namespace TradingFlow.Backtesting;

/// <summary>Resumes shared candidate adapters in clock order after every source observable at that instant has closed.</summary>
internal sealed class BacktestDecisionClock : IDisposable
{
    private readonly object sync = new();
    private readonly PriorityQueue<Request, (long At, int Rank, long Sequence)> pending = new();
    private readonly List<Participant> participants = new();
    private readonly CancellationTokenSource stopped = new();
    private long sequence;

    // Each participant holds only its next requested decision and acknowledgement, rather than a complete history of actions.
    public Participant CreateParticipant(int rank)
    {
        var participant = new Participant(this, rank);
        lock (sync) participants.Add(participant);
        return participant;
    }

    // Async source checks can precede the first decision; require every book to register or finish before advancing sources.
    public async Task WhenReadyAsync(CancellationToken token)
    {
        Task[] ready;
        lock (sync) ready = participants.Select(participant => participant.Ready.Task).ToArray();
        await Task.WhenAll(ready).WaitAsync(token);
    }

    // Drain the due heap without scanning idle books; a resumed adapter must suspend again or finish before another can run.
    public async ValueTask DispatchThroughAsync(DateTimeOffset clock, CancellationToken token)
    {
        while (true)
        {
            Request request;
            lock (sync)
            {
                if (!pending.TryPeek(out request!, out var priority) || priority.At > clock.UtcTicks) return;
                pending.Dequeue();
            }
            token.ThrowIfCancellationRequested();
            request.Released.TrySetResult();
            await request.Settled.Task.WaitAsync(token);
        }
    }

    // Release every waiter on source, adapter or owner cancellation; the owner still joins all candidate tasks.
    public void Cancel() => stopped.Cancel();

    // The owner has joined all participants before disposing the shared cancellation source.
    public void Dispose() => stopped.Dispose();

    internal sealed class Participant(BacktestDecisionClock owner, int rank)
    {
        private Request? active;
        private CancellationTokenSource? timeout;
        private TimeSpan remaining;
        private long activeSince;
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Preserve each book's work limit while excluding time spent asleep behind other books on the shared clock.
        public void TrackActiveTimeout(CancellationTokenSource source, TimeSpan limit)
        {
            timeout = source;
            remaining = limit;
            activeSince = Stopwatch.GetTimestamp();
            source.CancelAfter(limit);
        }

        // Register before acknowledging the preceding action, so the dispatcher cannot advance past an unregistered decision.
        public async ValueTask WaitAsync(DateTimeOffset at, CancellationToken token)
        {
            if (timeout is not null)
            {
                remaining -= Stopwatch.GetElapsedTime(activeSince);
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if (remaining <= TimeSpan.Zero) timeout.Cancel();
            }
            var request = new Request();
            lock (owner.sync)
            {
                owner.pending.Enqueue(request, (at.UtcTicks, rank, owner.sequence++));
                active?.Settled.TrySetResult();
                active = request;
                Ready.TrySetResult();
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, owner.stopped.Token);
            await request.Released.Task.WaitAsync(linked.Token);
            if (timeout is not null)
            {
                activeSince = Stopwatch.GetTimestamp();
                timeout.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
        }

        // A failed, cancelled or completed adapter always acknowledges its last release in its owner's finally block.
        public void Complete()
        {
            lock (owner.sync)
            {
                active?.Settled.TrySetResult();
                active = null;
                Ready.TrySetResult();
            }
        }
    }

    private sealed class Request
    {
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
