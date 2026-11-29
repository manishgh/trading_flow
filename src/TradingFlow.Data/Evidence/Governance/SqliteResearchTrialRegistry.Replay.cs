using Microsoft.Data.Sqlite;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;

namespace TradingFlow.Data.Evidence.Governance;

public sealed partial class SqliteResearchTrialRegistry
{
    /// <summary>Reads the exact frozen queue payload and its original start without initializing, claiming or changing either database.</summary>
    public async Task<(ResearchStart Start, PersistedJob Job)> ReadQueueReplaySourceAsync(Guid jobId, CancellationToken token)
    {
        var options = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        await using var connection = new SqliteConnection(options.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var id = jobId.ToString("N");
        var startId = await ReadScalarAsync(connection, transaction,
            "SELECT start_id FROM research_queue_jobs WHERE execution_id=$id;", token, ("$id", id))
            ?? throw new InvalidDataException("The original job has no frozen source in the shared research registry.");
        var frozen = await ReadVerifiedRowAsync<PersistedJob>(connection, transaction, QueueJobById, id, token)
            ?? throw new InvalidDataException("The original frozen queue payload is unavailable.");
        var start = await ReadStartAsync(connection, transaction, startId, token)
            ?? throw new InvalidDataException("The original research start is unavailable.");
        await RequireBoundTrialsAsync(connection, transaction, start.Binding, token);
        if (frozen.Value.Id != jobId || start.State == ResearchStartState.Refused ||
            !start.Binding.Request.Executions.ContainsKey(id))
            throw new InvalidDataException("The original job does not belong to its recorded admitted execution matrix.");
        return (start, frozen.Value);
    }

    /// <summary>Requires an exact deployed replay grant before registration; a first-run diagnostic grant cannot authorize a replacement.</summary>
    public ReviewedResearchReplay RequireReviewedReplay(FrozenResearchStart request)
    {
        RequireFrozenRequest(request);
        if (reviews.SavedPlanDiagnostics?.Any(entry => entry.PlanSha256 == request.RequestSha256) == true)
            throw new InvalidDataException("A prepared replay cannot use a first-run saved-plan diagnostic grant.");
        var replay = reviews.DiagnosticReplays.SingleOrDefault(entry => entry.RequestSha256 == request.RequestSha256)
            ?? throw new InvalidDataException($"No deployed diagnostic replay review authorizes exact request {request.RequestSha256}.");
        _ = ResearchStartIdentity.RequireSha256(replay.OriginalArtifactSha256);
        if (String.IsNullOrWhiteSpace(replay.ReviewReference) || replay.ObservationCutoffUtc.Offset != TimeSpan.Zero ||
            request.Variants.Any(variant => variant.Partitions.Count == 0 || variant.Partitions.Any(partition => partition.EndUtc > replay.ObservationCutoffUtc)) ||
            !File.Exists(replay.OriginalArtifactPath) || ResearchStartIdentity.HashFile(replay.OriginalArtifactPath) != replay.OriginalArtifactSha256)
            throw new InvalidDataException("The prepared replay review lacks its exact original artifact or bounded observation window.");
        return replay;
    }

    /// <summary>Serializes replacements of one original job across code identities while retaining the ordinary registered direct execution path.</summary>
    public async Task<T> RunDirectReplacementAsync<T>(Guid originalJobId, FrozenResearchStart request, string executionId,
        Func<ResearchStart, CancellationToken, Task<DirectResearchCompletion<T>>> run,
        Func<ResearchExecutionResult, CancellationToken, Task<T>> replay, CancellationToken token)
    {
        _ = RequireReviewedReplay(request);
        var directory = databasePath + ".owners";
        Directory.CreateDirectory(directory);
        using var sourceOwner = AcquireDirectOwner(directory, "replacement-" + originalJobId.ToString("N"));
        return await RunDirectAsync(request, executionId, run, replay, token);
    }
}
