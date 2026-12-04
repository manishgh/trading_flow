using TradingFlow.Domain.Jobs;

namespace TradingFlow.Application.Jobs;

/// <summary>A claimed book carries its own progress fence and execution cancellation.</summary>
public sealed record DurableBacktestBatchAttempt(DurableJobExecutionContext Context, CancellationToken CancellationToken);

public sealed partial class DurableJobProcessor
{
    /// <summary>Starts every heartbeat after one atomic claim, then publishes each completed attempt through its own fence.</summary>
    public async Task<bool> ProcessSelectedBacktestBatchAsync(IReadOnlyList<GuardedBacktestClaim> claims, string ownerId,
        IDurableJobHandler handler, DurableJobWorkerOptions options,
        Func<IReadOnlyList<DurableBacktestBatchAttempt>, CancellationToken,
            Task<IReadOnlyDictionary<Guid, DurableJobCompletion>>> execute, CancellationToken stoppingToken)
    {
        if (handler.JobType != "backtest" || handler.RecoveryMode != DurableJobRecoveryMode.ReplayFromStart)
            throw new InvalidOperationException("The selected handler cannot execute a guarded backtest batch.");
        options = options.Validate();
        var leases = await repository.TryAcquireGuardedBacktestBatchAsync(claims, ownerId, options.LeaseDuration, stoppingToken);
        if (leases is null) return false;

        var attempts = leases.Select(lease => StartBatchAttempt(lease, options, stoppingToken)).ToArray();
        DurableJobLeaseLostException? leaseLost = null;
        try
        {
            var completions = await ExecuteBatchAsync(attempts, execute, stoppingToken);
            foreach (var attempt in attempts)
            {
                try
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await PublishBatchBookAsync(attempt, handler, completions[attempt.Lease.Job.Id]);
                }
                catch (DurableJobLeaseLostException failure)
                {
                    leaseLost ??= failure;
                }
            }
            if (leaseLost is not null) throw leaseLost;
            return true;
        }
        finally
        {
            foreach (var attempt in attempts)
            {
                await attempt.StopMonitorAsync();
                attempt.Dispose();
            }
        }
    }

    /// <summary>Creates the book's independent execution context and keeps its lease alive while sibling books run.</summary>
    private BatchLease StartBatchAttempt(DurableJobLease lease, DurableJobWorkerOptions options, CancellationToken stoppingToken)
    {
        var attempt = new BatchLease(lease, new(lease.Job, lease.LeaseToken, repository, timeProvider), stoppingToken);
        attempt.Monitor = MonitorLeaseAndCancellationAsync(lease, options, attempt.Execution, attempt.MonitorCancellation.Token,
            attempt.MarkLeaseLost);
        return attempt;
    }

    /// <summary>Requires an outcome for exactly the claimed books. A scheduler stop leaves the expired-owner evidence available for retry.</summary>
    private static async Task<IReadOnlyDictionary<Guid, DurableJobCompletion>> ExecuteBatchAsync(BatchLease[] attempts,
        Func<IReadOnlyList<DurableBacktestBatchAttempt>, CancellationToken, Task<IReadOnlyDictionary<Guid, DurableJobCompletion>>> execute,
        CancellationToken stoppingToken)
    {
        try
        {
            var completions = await execute(attempts.Select(attempt =>
                new DurableBacktestBatchAttempt(attempt.Context, attempt.Execution.Token)).ToArray(), stoppingToken);
            if (completions.Count != attempts.Length || attempts.Any(attempt => !completions.ContainsKey(attempt.Lease.Job.Id)))
                throw new InvalidDataException("The batch executor did not return exactly one outcome for each claimed backtest.");
            return completions;
        }
        catch (Exception failure) when (!stoppingToken.IsCancellationRequested)
        {
            return attempts.ToDictionary(attempt => attempt.Lease.Job.Id, attempt =>
                new DurableJobCompletion("failed", attempt.Context.LatestSnapshotJson, ErrorMessage: failure.Message));
        }
    }

    /// <summary>Stops renewal only for the book being committed. A lost token cannot publish, even if its computation returned.</summary>
    private async Task PublishBatchBookAsync(BatchLease attempt, IDurableJobHandler handler, DurableJobCompletion completion)
    {
        await attempt.StopMonitorAsync();
        if (attempt.LeaseLost)
            throw new DurableJobLeaseLostException(attempt.Lease.Job.Id);
        var stored = await repository.GetJobAsync(attempt.Lease.Job.Id, CancellationToken.None);
        if (stored?.CancellationRequestedAtUtc is not null)
            completion = new("cancelled", attempt.Context.LatestSnapshotJson);
        await PublishTerminalAsync(attempt.Lease, handler, completion, CancellationToken.None);
    }

    private sealed class BatchLease(DurableJobLease lease, DurableJobExecutionContext context, CancellationToken stoppingToken) : IDisposable
    {
        private int leaseLost;

        public DurableJobLease Lease { get; } = lease;
        public DurableJobExecutionContext Context { get; } = context;
        public CancellationTokenSource Execution { get; } = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        public CancellationTokenSource MonitorCancellation { get; } = new();
        public Task Monitor { get; set; } = Task.CompletedTask;
        public bool LeaseLost => Volatile.Read(ref leaseLost) != 0;

        /// <summary>Records observed loss before the shared monitor cancels processing for this book.</summary>
        public void MarkLeaseLost() => Interlocked.Exchange(ref leaseLost, 1);

        /// <summary>Waits for the monitor to stop touching SQLite before committing or disposing a claimed book.</summary>
        public async Task StopMonitorAsync()
        {
            MonitorCancellation.Cancel();
            try { await Monitor; }
            catch (OperationCanceledException) when (MonitorCancellation.IsCancellationRequested) { }
        }

        /// <summary>Releases per-book cancellation state after its monitor drains.</summary>
        public void Dispose()
        {
            MonitorCancellation.Dispose();
            Execution.Dispose();
        }
    }
}
