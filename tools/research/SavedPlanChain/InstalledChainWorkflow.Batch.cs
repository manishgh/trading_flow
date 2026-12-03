using Microsoft.EntityFrameworkCore;
using TradingFlow.Application.Jobs;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;
using TradingFlow.Web.Services;

namespace TradingFlow.SavedPlanChain;

public sealed partial class InstalledChainWorkflow
{
    /// <summary>Starts one explicitly selected prepared batch under the same operator lock, release identity and guard as single jobs.</summary>
    public async Task<int> ExecuteBatchAsync(ChainManifest chain, ChainBatchSelection selection, CancellationToken token)
    {
        await ValidateEnvironmentAsync(chain, token);
        var selectedWorker = worker ?? throw new InvalidDataException("This saved-plan chain has no guarded worker.");
        var chainSha256 = ChainJson.Hash(chain);
        if (selection.ManifestSha256 != chainSha256 || !GuardedBacktestBatchManifest.IsSha256(selection.SnapshotSha256) ||
            selection.Books is not { Count: > 0 } || selection.Books.Count > maximumPendingJobs ||
            selection.Books.Any(book => book is null || book.JobId == Guid.Empty) ||
            selection.Books.Select(book => book.JobId).Distinct().Count() != selection.Books.Count)
            throw new InvalidDataException("Select distinct jobs from the exact chain and pin their reviewed prepared snapshot.");

        using var exclusive = ChainStateStore.Lock(Path.Combine(roots.DataRoot, "research", "saved-plan-worker"));
        await using var context = await contexts.CreateDbContextAsync(token);
        var ids = selection.Books.Select(book => book.JobId).ToArray();
        if (await context.Jobs.AsNoTracking().AnyAsync(job => job.JobType == "backtest" &&
            (job.Status == "running" || job.Status == "cancelling") && !ids.Contains(job.Id), token))
            throw new InvalidDataException("Another backtest is running or cancelling outside the selected guarded batch.");

        var jobs = await context.Jobs.AsNoTracking().Where(job => ids.Contains(job.Id)).ToDictionaryAsync(job => job.Id, token);
        var plannedBooks = chain.Plans.SelectMany(plan => plan.Executions.Select(book => (book.JobId, Plan: plan)))
            .ToDictionary(item => item.JobId, item => item.Plan);
        var seenPlans = new HashSet<long>();
        var attempts = new Dictionary<Guid, int>();
        var books = new List<GuardedBacktestBatchBook>();
        foreach (var book in selection.Books)
        {
            if (!plannedBooks.TryGetValue(book.JobId, out var plan) || !jobs.TryGetValue(book.JobId, out var job) ||
                job.JobType != "backtest" || !DurableFileJobRequest.Deserialize(job.RequestJson).GuardedWorkerRequired)
                throw new InvalidDataException($"Book {book.JobId:N} is outside the chain or has not been admitted for guarded execution.");
            if (seenPlans.Add(plan.PlanId))
            {
                var inspection = await InspectAsync(plan, token);
                if (inspection.StartState != ResearchStartState.Admitted.ToString())
                    throw new InvalidDataException($"Saved plan {plan.PlanId} has no confirmed admission for this batch.");
            }
            var (attempt, retry) = VerifyBatchSelection(selectedWorker, selection, book, plan, job);
            attempts.Add(book.JobId, attempt);
            books.Add(new(book.JobId, plan.StartId, plan.FrozenRequestSha256, retry, job.Status == "completed"));
        }
        var manifest = new GuardedBacktestBatchManifest(1, codeSha256, selection.SnapshotSha256, books);
        var journal = new GuardedBacktestRetryLaunchJournal(events);
        try
        {
            return await GuardedChainWorker.RunBatchAsync(selectedWorker, roots, manifest, attempts,
                journal.ApproveBatchLaunchAsync, journal.ApproveBatchAsync, token);
        }
        finally { ledger = null; }
    }

    /// <summary>Checks an exact expired native attempt or permits the first claim and completed-result reconciliation.</summary>
    private (int Attempt, GuardedBacktestRetryIntent? Retry) VerifyBatchSelection(ChainWorker selectedWorker,
        ChainBatchSelection selection, ChainBatchBook book, ChainPlan plan, PersistedJob job)
    {
        if (book.Retry is not { } authorization)
        {
            if (job.Status == "completed") return (job.AttemptCount, null);
            if (job.Status != "queued" || job.StartedAt is not null || job.AttemptCount != 0)
                throw new InvalidDataException($"Book {book.JobId:N} needs separate authorization for its exact expired lease.");
            return (1, null);
        }

        authorization.RequireIdentity(book.JobId, codeSha256);
        if (authorization.ManifestSha256 != selection.ManifestSha256 || authorization.CandleSnapshotSha256 != selection.SnapshotSha256)
            throw new InvalidDataException("The batch retry review names a different chain or candle snapshot.");
        var pid = GuardedBacktestRetryChecks.RequireExpiredJob(authorization, job, DateTimeOffset.UtcNow);
        GuardedChainWorker.RequirePriorEvidence(selectedWorker, roots, plan, authorization, pid);
        return (job.AttemptCount + 1, new(authorization, job));
    }
}
