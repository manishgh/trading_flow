using Microsoft.EntityFrameworkCore;
using TradingFlow.Application.Jobs;
using TradingFlow.Data.Jobs;
using TradingFlow.Domain.Jobs;

namespace TradingFlow.Tests;

public sealed class DurableBacktestBatchTests
{
    /// <summary>A bad or duplicate member rolls back the full claim; only one concurrent worker can own the complete batch.</summary>
    [Fact]
    public async Task GuardedBatchClaim_IsAtomicAndExclusive()
    {
        await using var database = new CandidateWorkflowTestDatabase();
        await database.InitializeAsync();
        var repository = new SqliteJobRepository(database);
        var jobs = new[] { NewGuardedBook(), NewGuardedBook() };
        Assert.True(await repository.TryEnqueueBatchAsync(jobs, 10, default));
        var claims = jobs.Select(job => new GuardedBacktestClaim(job.Id, job.RequestJson)).ToArray();
        var duration = TimeSpan.FromSeconds(30);
        Assert.Null(await repository.TryAcquireGuardedBacktestBatchAsync(
            [claims[0], claims[1] with { RequestJson = "{}" }], "bad", duration, default));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.TryAcquireGuardedBacktestBatchAsync(
            [claims[0], claims[0]], "duplicate", duration, default));
        Assert.All(await repository.GetJobsAsync("backtest", default), job =>
        {
            Assert.Equal(0, job.AttemptCount);
            Assert.Equal("queued", job.Status);
            Assert.Null(job.LeaseToken);
        });

        var workers = await Task.WhenAll(repository.TryAcquireGuardedBacktestBatchAsync(claims, "worker-a", duration, default),
            repository.TryAcquireGuardedBacktestBatchAsync(claims, "worker-b", duration, default));
        var winner = Assert.Single(workers.OfType<IReadOnlyList<DurableJobLease>>());
        Assert.Equal(2, winner.Count);
        Assert.Single(winner.Select(lease => lease.Job.LeaseOwner).Distinct());
        Assert.Equal(2, winner.Select(lease => lease.LeaseToken).Distinct().Count());
        Assert.All(winner, lease => Assert.Equal(1, lease.Job.AttemptCount));
        Assert.Null(await repository.TryAcquireFreshAsync(jobs[0].Id, "backtest", "single-worker",
            DateTimeOffset.UtcNow, duration, default));
    }

    /// <summary>Renews idle sibling leases, accepts only the reviewed replacement epoch, and refuses stale publication even after it returns.</summary>
    [Fact]
    public async Task GuardedBatch_ExpiredOwnerCannotPublishAndRetryKeepsAttemptCount()
    {
        await using var database = new CandidateWorkflowTestDatabase();
        await database.InitializeAsync();
        var repository = new SqliteJobRepository(database);
        var jobs = new[] { NewGuardedBook(), NewGuardedBook() };
        Assert.True(await repository.TryEnqueueBatchAsync(jobs, 10, default));
        var claims = jobs.Select(job => new GuardedBacktestClaim(job.Id, job.RequestJson)).ToArray();
        var started = new TaskCompletionSource<IReadOnlyList<DurableBacktestBatchAttempt>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = DurableJobWorkerOptions.Default with
        {
            LeaseDuration = TimeSpan.FromSeconds(5),
            HeartbeatInterval = TimeSpan.FromMilliseconds(50),
            IdlePollInterval = TimeSpan.FromMilliseconds(10)
        };
        var originalHandler = new PublicationProbe();
        var processor = new DurableJobProcessor(repository);
        var stale = processor.ProcessSelectedBacktestBatchAsync(claims, "old", originalHandler, options, async (attempts, _) =>
        {
            started.SetResult(attempts);
            await finish.Task;
            return attempts.ToDictionary(book => book.Context.Job.Id, book => DurableJobCompletion.Completed(null, "old-result"));
        }, default);
        try
        {
            var active = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, active.Count);
            var expected = active.ToDictionary(book => book.Context.Job.Id, book => book.Context.Job.LeaseExpiresAtUtcTicks);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!(await repository.GetJobsAsync("backtest", timeout.Token)).All(job => job.LeaseExpiresAtUtcTicks > expected[job.Id]))
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);

            var expired = DateTimeOffset.UtcNow.AddMinutes(-1);
            await using (var context = database.CreateDbContext())
                await context.Jobs.ExecuteUpdateAsync(update => update
                    .SetProperty(job => job.LeaseExpiresAtUtc, expired)
                    .SetProperty(job => job.LeaseExpiresAtUtcTicks, expired.UtcTicks));
            var reviewed = active.Select(book => new GuardedBacktestClaim(book.Context.Job.Id, book.Context.Job.RequestJson,
                new(book.Context.LeaseToken, book.Context.Job.AttemptCount, "old", expired.UtcTicks))).ToArray();
            Assert.Null(await repository.TryAcquireGuardedBacktestBatchAsync(
                [reviewed[0], reviewed[1] with { PreviousLease = reviewed[1].PreviousLease! with { Token = Guid.NewGuid() } }],
                "review", options.LeaseDuration, default));
            Assert.All(await repository.GetJobsAsync("backtest", default), job => Assert.Equal(1, job.AttemptCount));

            var nextHandler = new PublicationProbe();
            Assert.True(await processor.ProcessSelectedBacktestBatchAsync(reviewed, "review", nextHandler, options,
                (attempts, _) => Task.FromResult<IReadOnlyDictionary<Guid, DurableJobCompletion>>(attempts.ToDictionary(
                    book => book.Context.Job.Id, book => DurableJobCompletion.Completed(null, "reviewed-result"))), default));
            Assert.Equal(2, nextHandler.Publications.Count);
            Assert.All(await repository.GetJobsAsync("backtest", default), job =>
            {
                Assert.Equal(2, job.AttemptCount);
                Assert.Equal("reviewed-result", job.ResultReference);
            });
        }
        finally { finish.TrySetResult(); }
        await Assert.ThrowsAsync<DurableJobLeaseLostException>(() => stale);
        Assert.Empty(originalHandler.Publications);
    }

    /// <summary>Creates a disposable guarded queue row with no provider data.</summary>
    private static PersistedJob NewGuardedBook() => new()
    {
        Id = Guid.NewGuid(), JobType = "backtest", RunName = "guarded-batch-fixture-" + Guid.NewGuid().ToString("N"),
        ConfigPath = "synthetic.yml", RequestJson = """{"guardedWorkerRequired":true}"""
    };

    private sealed class PublicationProbe : IDurableJobHandler
    {
        public string JobType => "backtest";
        public DurableJobRecoveryMode RecoveryMode => DurableJobRecoveryMode.ReplayFromStart;
        public List<Guid> Publications { get; } = [];

        /// <summary>The batch test supplies completion through the batch callback.</summary>
        public Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken token) =>
            throw new NotSupportedException();

        /// <summary>The fixture requires no initialization beyond creating its isolated database.</summary>
        public Task InitializeAsync(CancellationToken token) => Task.CompletedTask;

        /// <summary>Guarded backtests replay from their original inputs and do not reconcile broker state.</summary>
        public Task RecoverAsync(PersistedJob job, CancellationToken token) => Task.CompletedTask;

        /// <summary>Records only terminal publications that reached the winning durable fence.</summary>
        public Task OnTerminalPublishedAsync(PersistedJob job, CancellationToken token)
        {
            Publications.Add(job.Id);
            return Task.CompletedTask;
        }
    }
}
