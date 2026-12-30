using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TradingFlow.Domain.Jobs;

public interface IJobRepository
{
    Task<PersistedJob?> GetJobAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<PersistedJob>> GetAllJobsAsync(CancellationToken cancellationToken);
}

public sealed record DurableJobLease(
    PersistedJob Job,
    Guid LeaseToken,
    DateTimeOffset LeaseExpiresAtUtc);

/// <summary>Exact expired ownership reviewed by the operator before retrying one guarded backtest.</summary>
public sealed record ExpiredBacktestLease(Guid Token, int AttemptCount, string Owner, long ExpiresAtUtcTicks);

/// <summary>Claims an admitted book for the first time, or replaces its exact reviewed and expired lease.</summary>
public sealed record GuardedBacktestClaim(Guid JobId, string RequestJson, ExpiredBacktestLease? PreviousLease = null);

/// <summary>
/// Durable queue authority for long-running backtest and paper work. A worker may
/// mutate a claimed job only while it owns the matching lease token.
/// </summary>
public interface IDurableJobRepository : IJobRepository
{
    /// <summary>Accepts every job in one transaction, or none, after checking the queue budget.</summary>
    Task<bool> TryEnqueueBatchAsync(
        IReadOnlyList<PersistedJob> jobs,
        int maximumNonTerminalJobs,
        CancellationToken cancellationToken);

    Task<bool> TryEnqueueAsync(
        PersistedJob job,
        int maximumNonTerminalJobs,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PersistedJob>> GetJobsAsync(
        string jobType,
        CancellationToken cancellationToken);

    /// <summary>The failed jobs of one kind. Work that repeats every second asks for these alone, because a finished job can hold a result of many megabytes.</summary>
    Task<IReadOnlyList<PersistedJob>> GetFailedJobsAsync(string jobType, CancellationToken cancellationToken);

    /// <summary>
    /// Reads durable jobs of <paramref name="jobType"/> belonging to saved plan <paramref name="planId"/>, newest first,
    /// avoiding loading unrelated jobs' SnapshotJson payloads when supported by the backing store.
    /// </summary>
    Task<IReadOnlyList<PersistedJob>> GetJobsForPlanAsync(
        string jobType,
        long planId,
        CancellationToken cancellationToken);

    Task<bool> RequestCancellationAsync(
        Guid id,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken);

    Task<DurableJobLease?> TryAcquireNextAsync(
        string jobType,
        string ownerId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<DurableJobLease?> TryAcquireAsync(
        Guid id,
        string ownerId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    /// <summary>Atomically claim an exact queued job of this kind before its first attempt only.</summary>
    Task<DurableJobLease?> TryAcquireFreshAsync(Guid id, string jobType, string ownerId, DateTimeOffset nowUtc,
        TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This repository does not support a supervised fresh job claim.");

    /// <summary>Replaces only the reviewed expired guarded lease, incrementing the attempt under the same queue identity.</summary>
    Task<DurableJobLease?> TryAcquireGuardedBacktestRetryAsync(Guid id, ExpiredBacktestLease previous, string ownerId,
        TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This repository does not support a supervised backtest retry.");

    /// <summary>Atomically claims every selected book and issues separate tokens while preserving its prior attempt count.</summary>
    Task<IReadOnlyList<DurableJobLease>?> TryAcquireGuardedBacktestBatchAsync(IReadOnlyList<GuardedBacktestClaim> claims,
        string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This repository does not support a supervised backtest batch.");

    Task<bool> RenewLeaseAsync(
        Guid id,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<bool> SaveSnapshotAsync(
        Guid id,
        Guid leaseToken,
        string snapshotJson,
        DateTimeOffset heartbeatAtUtc,
        CancellationToken cancellationToken);

    Task<bool> CompleteAsync(
        Guid id,
        Guid leaseToken,
        string status,
        string? snapshotJson,
        string? resultReference,
        string? errorMessage,
        DateTimeOffset finishedAtUtc,
        CancellationToken cancellationToken);

    Task ReleaseLeaseAsync(
        Guid id,
        Guid leaseToken,
        CancellationToken cancellationToken);
}
