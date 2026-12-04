using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Domain.Jobs;

namespace TradingFlow.SavedPlanChain;

public static partial class GuardedChainWorker
{
    private sealed record BatchAttemptIntent(GuardedBacktestBatchManifest Batch, ChainWorker Worker, string OutputDirectory,
        DateTimeOffset IntendedAtUtc, IReadOnlyDictionary<Guid, int> Attempts);
    private sealed record BatchAttemptExit(IReadOnlyList<Guid> Jobs, int GuardExitCode, DateTimeOffset FinishedAtUtc, string OutputDirectory);

    /// <summary>Pins the exact batch manifest in argv while keeping the same native containment and stop latch.</summary>
    public static ProcessStartInfo BatchStartInfo(ChainWorker worker, ChainRoots roots, string outputDirectory,
        string manifestPath, string manifestSha256)
    {
        var start = GuardStartInfo(worker, roots, outputDirectory);
        foreach (var argument in new[] { "--run-backtest-batch", manifestPath, "--manifest-sha256", manifestSha256 })
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>Retains the intent before launch, individually journals retries, then waits for the native batch worker.</summary>
    public static async Task<int> RunBatchAsync(ChainWorker worker, ChainRoots roots, GuardedBacktestBatchManifest manifest,
        IReadOnlyDictionary<Guid, int> attempts, Func<GuardedBacktestBatchLaunch, CancellationToken, Task> approveLaunch,
        Func<GuardedBacktestBatchRetryLaunch, CancellationToken, Task> approveRetry, CancellationToken token)
    {
        using var guardLease = File.OpenRead(worker.GuardPath);
        using var guardAssemblyLease = File.OpenRead(Path.Combine(Path.GetDirectoryName(worker.GuardPath)!, "TradingFlow.ResearchWorkerGuard.dll"));
        Validate(worker, roots);
        token.ThrowIfCancellationRequested();
        if (File.Exists(Path.Combine(roots.DataRoot, "research", "worker-memory.stop.json")))
            throw new InvalidDataException("The research memory stop latch exists; an operator must review it before any new execution.");

        var output = Path.Combine(worker.AttemptsRoot, BatchAttemptIdentity(manifest, attempts));
        var manifestPath = output + ".intent.json";
        if (File.Exists(manifestPath) || Directory.Exists(output))
            throw new InvalidDataException("This guarded batch already has an attempt or intent; automatic retry is prohibited.");
        WriteBatchReceipt(manifestPath, new BatchAttemptIntent(manifest, worker, output, DateTimeOffset.UtcNow, attempts));
        using var manifestFile = File.OpenRead(manifestPath);
        var digest = Convert.ToHexStringLower(SHA256.HashData(manifestFile));
        var status = Path.Combine(output, "status.jsonl");
        await approveLaunch(new(manifestPath, digest, worker.WorkerPath, status), token);
        foreach (var book in manifest.Books.Where(book => book.Retry is not null))
            await approveRetry(new(book.Retry!.Authorization.AuthorizationId, book.JobId, manifestPath,
                digest, worker.WorkerPath, status), token);

        using var guard = Process.Start(BatchStartInfo(worker, roots, output, manifestPath, digest))
            ?? throw new InvalidDataException("The native research guard did not start; the batch intent remains for operator review.");
        await WaitForGuardAsync(guard, token);
        WriteBatchReceipt(output + ".exit.json", new BatchAttemptExit(manifest.Books.Select(book => book.JobId).ToArray(),
            guard.ExitCode, DateTimeOffset.UtcNow, output));
        return guard.ExitCode;
    }

    /// <summary>Allows a new reviewed authorization to reference an expired book from a previous native batch.</summary>
    private static void RequirePriorBatchEvidence(ChainWorker worker, ChainRoots roots, ChainPlan plan,
        GuardedBacktestRetryAuthorization authorization, int priorPid, string priorOutput, string priorIntentPath,
        string priorIntentSha256, JsonElement document)
    {
        var previous = document.Deserialize<BatchAttemptIntent>(ChainJson.Options)
            ?? throw new InvalidDataException("The previous batch intent is empty.");
        previous.Batch.RequireIdentity(authorization.CodeSha256);
        var book = previous.Batch.Books.SingleOrDefault(value => value.JobId == authorization.JobId);
        if (book is null || book.StartId != plan.StartId || book.FrozenRequestSha256 != plan.FrozenRequestSha256 ||
            previous.Batch.SnapshotSha256 != authorization.CandleSnapshotSha256 ||
            previous.Attempts.GetValueOrDefault(authorization.JobId) != authorization.PriorLease.AttemptCount ||
            previous.Worker != worker || previous.IntendedAtUtc == default ||
            BatchAttemptIdentity(previous.Batch, previous.Attempts) != authorization.PriorAttemptId ||
            !String.Equals(previous.OutputDirectory, priorOutput, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The previous batch intent does not belong to this exact execution attempt.");
        var exit = ChainStateStore.Read<BatchAttemptExit>(priorOutput + ".exit.json");
        if (!exit.Jobs.SequenceEqual(previous.Batch.Books.Select(value => value.JobId)))
            throw new InvalidDataException("The previous supervisor exit does not belong to this batch.");
        var arguments = GuardedBacktestBatchManifest.WorkerArgumentsSha256(worker.WorkerPath, priorIntentPath, priorIntentSha256);
        RequirePriorSupervisorStop(roots, authorization, priorPid, priorOutput, previous.IntendedAtUtc, arguments,
            exit.GuardExitCode, exit.FinishedAtUtc, exit.OutputDirectory);
    }

    /// <summary>The saved inputs and reviewed attempts identify one launch and cannot overwrite earlier receipts.</summary>
    internal static string BatchAttemptIdentity(GuardedBacktestBatchManifest manifest, IReadOnlyDictionary<Guid, int> attempts) =>
        ChainJson.Hash(new
        {
            manifest.CodeSha256, manifest.SnapshotSha256,
            Books = manifest.Books.Select(book => new { book.JobId, book.StartId, book.FrozenRequestSha256, book.ReconcileCompleted,
                Authorization = book.Retry?.Authorization.AuthorizationId, Attempt = attempts[book.JobId] }).ToArray()
        });

    /// <summary>Flushes a newly created receipt so it survives a coordinator or worker crash.</summary>
    private static void WriteBatchReceipt<T>(string path, T receipt)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        file.Write(JsonSerializer.SerializeToUtf8Bytes(receipt, ChainJson.Options));
        file.Flush(true);
    }
}
