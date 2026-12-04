using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Jobs;

namespace TradingFlow.SavedPlanChain;

/// <summary>Owns one child attempt; a durable intent prevents any crash or stop from silently retrying economic work.</summary>
public static partial class GuardedChainWorker
{
    private sealed record AttemptIntent(Guid JobId, string StartId, string FrozenRequestSha256, string CodeSha256,
        string OutputDirectory, DateTimeOffset IntendedAtUtc, ChainWorker Worker, int? AttemptNumber, GuardedBacktestRetryIntent? Retry);
    private sealed record AttemptExit(Guid JobId, int GuardExitCode, DateTimeOffset FinishedAtUtc, string OutputDirectory);
    private sealed record SupervisorStatus(DateTimeOffset AtUtc, string State, string? Reason, int? WorkerProcessId,
        string ArgumentsSha256, JsonElement Detail);
    private sealed record StopRecord(int SchemaVersion, DateTimeOffset StoppedAtUtc, JsonElement Outcome);
    private sealed record StopOutcome(string Reason, int SupervisorExitCode, int WorkerProcessId);

    /// <summary>Checks exact supervisor bytes and explicit existing deployment paths before preparing any attempt.</summary>
    public static void Validate(ChainWorker worker, ChainRoots roots)
    {
        ChainJson.RequireHash(worker.GuardSha256);
        if (worker.GuardAssemblySha256 is null)
            throw new InvalidDataException("The guarded worker requires the hash of the installed supervisor assembly.");
        ChainJson.RequireHash(worker.GuardAssemblySha256);
        foreach (var path in new[] { worker.GuardPath, worker.WorkerPath, worker.WorkingDirectory, worker.AttemptsRoot })
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Every guarded-worker path must be explicit and absolute.");
        foreach (var path in new[] { roots.RepositoryRoot, roots.DataRoot, roots.CacheRoot, roots.RegistryPath, roots.ReviewsPath })
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Each guarded-worker input root must be absolute.");
        if (!String.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(worker.WorkingDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(roots.RepositoryRoot)), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(roots.RepositoryRoot, "TradingFlow.slnx")))
            throw new InvalidDataException("The worker must start from the reviewed TradingFlow repository root.");
        var guardAssembly = Path.Combine(Path.GetDirectoryName(worker.GuardPath)!, "TradingFlow.ResearchWorkerGuard.dll");
        if (!File.Exists(guardAssembly) || ResearchStartIdentity.HashFile(guardAssembly) != worker.GuardAssemblySha256 ||
            !File.Exists(worker.GuardPath) || ResearchStartIdentity.HashFile(worker.GuardPath) != worker.GuardSha256 ||
            !File.Exists(worker.WorkerPath) || !String.Equals(Path.GetFullPath(worker.WorkerPath),
                Path.GetFullPath(Path.Combine(roots.InstalledBin, "TradingFlow.Web.exe")), StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(worker.WorkingDirectory) || !Directory.Exists(worker.AttemptsRoot))
            throw new InvalidDataException("The guarded worker differs from its exact existing supervisor or installed deployment.");
    }

    /// <summary>An interrupted supervisor leaves a closed stop file. Its live sentinel stays held by the running guard.</summary>
    public static void RequireNoAbandonedStop(ChainRoots roots)
    {
        var latch = Path.Combine(roots.DataRoot, "research", "worker-memory.stop.json");
        if (!File.Exists(latch)) return;
        try
        {
            using var abandoned = File.Open(latch, FileMode.Open, FileAccess.Read, FileShare.None);
            throw new InvalidDataException("The research supervisor left a stop record. Inspect the attempt before admitting another plan.");
        }
        catch (FileNotFoundException) { }
        catch (IOException failure) when ((failure.HResult & 0xffff) is 32 or 33) { }
    }

    /// <summary>Builds argv without a shell and fixes the shared sticky latch to the operator research data root.</summary>
    public static ProcessStartInfo StartInfo(ChainWorker worker, ChainRoots roots, Guid jobId, string outputDirectory,
        string? retryIntentPath = null, string? retryIntentSha256 = null)
    {
        var start = GuardStartInfo(worker, roots, outputDirectory);
        start.ArgumentList.Add("--run-backtest-job");
        start.ArgumentList.Add(jobId.ToString("D"));
        if (retryIntentPath is not null)
        {
            foreach (var argument in new[] { "--retry-intent", retryIntentPath, "--retry-intent-sha256",
                retryIntentSha256 ?? throw new ArgumentNullException(nameof(retryIntentSha256)) })
                start.ArgumentList.Add(argument);
        }
        return start;
    }

    /// <summary>Keeps roots, working directory and containment flags identical across single and batch launches.</summary>
    private static ProcessStartInfo GuardStartInfo(ChainWorker worker, ChainRoots roots, string outputDirectory)
    {
        var start = new ProcessStartInfo(worker.GuardPath) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = worker.WorkingDirectory };
        start.Environment["TRADINGFLOW_DATA_ROOT"] = roots.DataRoot;
        start.Environment["TRADINGFLOW_CACHE_ROOT"] = roots.CacheRoot;
        start.Environment["Research__RegistryPath"] = roots.RegistryPath;
        start.Environment["Research__ReviewsPath"] = roots.ReviewsPath;
        start.Environment["TRADINGFLOW_UI_TEST_MODE"] = "false";
        foreach (var argument in new[] { "run", "--output-directory", outputDirectory, "--stop-latch",
            Path.Combine(roots.DataRoot, "research", "worker-memory.stop.json"), "--working-directory", worker.WorkingDirectory,
            "--", worker.WorkerPath })
            start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>Matches the reviewed stop to the exact prior launch, PID, native terminal outcome and coordinator exit receipt.</summary>
    internal static void RequirePriorEvidence(ChainWorker worker, ChainRoots roots, ChainPlan plan,
        GuardedBacktestRetryAuthorization authorization, int priorPid)
    {
        var priorOutput = Path.Combine(worker.AttemptsRoot, authorization.PriorAttemptId);
        var priorIntentPath = priorOutput + ".intent.json";
        using var priorIntent = File.OpenRead(priorIntentPath);
        var priorIntentSha256 = Convert.ToHexStringLower(SHA256.HashData(priorIntent));
        priorIntent.Position = 0;
        using var priorDocument = JsonDocument.Parse(priorIntent);
        if (priorDocument.RootElement.TryGetProperty("batch", out _))
        {
            RequirePriorBatchEvidence(worker, roots, plan, authorization, priorPid, priorOutput, priorIntentPath, priorIntentSha256,
                priorDocument.RootElement);
            return;
        }
        var previous = priorDocument.RootElement.Deserialize<AttemptIntent>(ChainJson.Options)
            ?? throw new InvalidDataException("The previous launch intent is empty.");
        var priorId = AttemptIdentity(previous.CodeSha256, plan, authorization.JobId, previous.Retry?.Authorization.AuthorizationId);
        if (previous.JobId != authorization.JobId || previous.StartId != plan.StartId ||
            previous.FrozenRequestSha256 != plan.FrozenRequestSha256 || previous.CodeSha256 != authorization.CodeSha256 ||
            (previous.AttemptNumber ?? 1) != authorization.PriorLease.AttemptCount || previous.Worker != worker ||
            priorId != authorization.PriorAttemptId || previous.IntendedAtUtc == default ||
            !String.Equals(previous.OutputDirectory, priorOutput, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The previous launch intent does not belong to this exact execution attempt.");

        var exit = ChainStateStore.Read<AttemptExit>(priorOutput + ".exit.json");
        if (exit.JobId != authorization.JobId)
            throw new InvalidDataException("The previous supervisor exit does not belong to this execution.");
        var priorArguments = GuardedBacktestRetryLaunch.WorkerArgumentsSha256(worker.WorkerPath, authorization.JobId,
            previous.Retry is null ? null : priorIntentPath, previous.Retry is null ? null : priorIntentSha256);
        RequirePriorSupervisorStop(roots, authorization, priorPid, priorOutput, previous.IntendedAtUtc, priorArguments,
            exit.GuardExitCode, exit.FinishedAtUtc, exit.OutputDirectory);
    }

    /// <summary>Verifies the retained stop, exact prior command, terminal supervisor receipt and caller-owned exit receipt.</summary>
    private static void RequirePriorSupervisorStop(ChainRoots roots, GuardedBacktestRetryAuthorization authorization,
        int priorPid, string priorOutput, DateTimeOffset intendedAt, string priorArguments, int exitCode, DateTimeOffset finishedAt,
        string exitOutputDirectory)
    {
        var latch = Path.Combine(roots.DataRoot, "research", "worker-memory.stop.json");
        var archive = Path.GetFullPath(authorization.ArchivedStopRecordPath);
        if (archive.Equals(Path.GetFullPath(latch), StringComparison.OrdinalIgnoreCase) || File.Exists(latch))
            throw new InvalidDataException("The operator must retain the reviewed stop record separately and acknowledge the active latch before retry.");
        using var retainedStop = OpenVerified(archive, authorization.ArchivedStopRecordSha256);
        var stop = JsonSerializer.Deserialize<StopRecord>(retainedStop, ChainJson.Options);
        if (stop?.SchemaVersion != 1 || stop.Outcome.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The archived stop has no verified terminal supervisor outcome.");
        var outcome = stop.Outcome.Deserialize<StopOutcome>(ChainJson.Options);
        var (running, terminal) = ReadPriorStatus(Path.Combine(priorOutput, "status.jsonl"), authorization.PriorStatusSha256, priorArguments, priorPid);
        if (outcome is null || outcome.WorkerProcessId != priorPid || outcome.SupervisorExitCode == 0 ||
            String.IsNullOrWhiteSpace(outcome.Reason) || outcome.Reason == "completed" ||
            exitCode != outcome.SupervisorExitCode || !String.Equals(exitOutputDirectory, priorOutput, StringComparison.OrdinalIgnoreCase) ||
            running.AtUtc < intendedAt || stop.StoppedAtUtc < running.AtUtc || terminal.AtUtc < stop.StoppedAtUtc ||
            finishedAt < terminal.AtUtc || terminal.Reason != outcome.Reason ||
            !terminal.Detail.TryGetProperty("outcome", out var terminalOutcome) || !JsonElement.DeepEquals(terminalOutcome, stop.Outcome))
            throw new InvalidDataException("The archived stop and terminal supervisor receipts do not match the exact previous worker attempt.");
    }

    /// <summary>Reads the matching running and terminal records from the same reviewed supervisor log.</summary>
    private static (SupervisorStatus Running, SupervisorStatus Terminal) ReadPriorStatus(string path, string sha256, string argumentsSha256, int pid)
    {
        using var file = OpenVerified(path, sha256);
        using var reader = new StreamReader(file);
        SupervisorStatus? running = null;
        SupervisorStatus? terminal = null;
        while (reader.ReadLine() is { } line)
        {
            if (JsonSerializer.Deserialize<SupervisorStatus>(line, ChainJson.Options) is not { } entry) continue;
            if (entry.ArgumentsSha256 != argumentsSha256)
                throw new InvalidDataException("The previous supervisor log recorded a different native command.");
            if (entry.State == "running" && entry.WorkerProcessId == pid) running ??= entry;
            terminal = entry;
        }
        if (running is null || terminal?.State != "terminal" || terminal.WorkerProcessId != pid ||
            terminal.ArgumentsSha256 != running.ArgumentsSha256 || terminal.Detail.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The previous supervisor log does not show exact running and terminal records for the expired worker.");
        return (running, terminal);
    }

    /// <summary>Retains the original fresh-attempt identity and gives every operator authorization a separate attempt.</summary>
    private static string AttemptIdentity(string codeSha256, ChainPlan plan, Guid jobId, Guid? authorizationId) =>
        authorizationId is { } id
            ? ChainJson.Hash(new { codeSha256, plan.StartId, plan.FrozenRequestSha256, jobId, AuthorizationId = id })
            : ChainJson.Hash(new { codeSha256, plan.StartId, plan.FrozenRequestSha256, jobId });

    /// <summary>Checks a retained receipt's digest and holds the exact bytes open while parsing its evidence.</summary>
    private static FileStream OpenVerified(string path, string expectedSha256)
    {
        var file = File.OpenRead(path);
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != expectedSha256)
                throw new InvalidDataException("A previous supervisor receipt differs from the reviewed bytes.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    /// <summary>Flushes intent before launch, awaits the guard, and never clears a latch or replaces an earlier attempt.</summary>
    public static async Task<int> RunAsync(ChainWorker worker, ChainRoots roots, string codeSha256,
        ChainPlan plan, Guid jobId, CancellationToken token, GuardedBacktestRetryIntent? retry = null,
        Func<GuardedBacktestRetryLaunch, CancellationToken, Task>? approveRetry = null)
    {
        // Keep both verified deployment files unchanged from the identity check through child termination.
        using var guardLease = File.OpenRead(worker.GuardPath);
        using var guardAssemblyLease = File.OpenRead(Path.Combine(Path.GetDirectoryName(worker.GuardPath)!,
            "TradingFlow.ResearchWorkerGuard.dll"));
        Validate(worker, roots);
        token.ThrowIfCancellationRequested();
        if (File.Exists(Path.Combine(roots.DataRoot, "research", "worker-memory.stop.json")))
            throw new InvalidDataException("The research memory stop latch exists; an operator must review it before any new execution.");
        var identity = AttemptIdentity(codeSha256, plan, jobId, retry?.Authorization.AuthorizationId);
        var intentPath = Path.Combine(worker.AttemptsRoot, identity + ".intent.json");
        var output = Path.Combine(worker.AttemptsRoot, identity);
        if (File.Exists(intentPath) || Directory.Exists(output))
            throw new InvalidDataException("This guarded execution already has an attempt or intent; automatic retry is prohibited.");
        // CreateNew plus flush precedes Process.Start; even a crash before launch requires an explicit operator review.
        using (var file = new FileStream(intentPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, codeSha256, plan.StartId,
                plan.FrozenRequestSha256, jobId, worker, outputDirectory = output, intendedAtUtc = DateTimeOffset.UtcNow,
                attemptNumber = (retry?.Authorization.PriorLease.AttemptCount ?? 0) + 1, retry }, ChainJson.Options));
            file.Flush(true);
        }
        using var intentLease = File.OpenRead(intentPath);
        var retryIntentHash = retry is null ? null : Convert.ToHexStringLower(SHA256.HashData(intentLease));
        if (retry is not null)
        {
            var approve = approveRetry ?? throw new InvalidOperationException("The coordinator must journal the reviewed retry before native launch.");
            await approve(new(retry.Authorization.AuthorizationId, jobId, intentPath, retryIntentHash!, worker.WorkerPath,
                Path.Combine(output, "status.jsonl")), token);
        }
        using var guard = Process.Start(StartInfo(worker, roots, jobId, output, retry is null ? null : intentPath, retryIntentHash))
            ?? throw new InvalidDataException("The native research guard did not start; the intent remains for operator review.");
        await WaitForGuardAsync(guard, token);
        var receipt = Path.Combine(worker.AttemptsRoot, identity + ".exit.json");
        using (var file = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(new { jobId, guardExitCode = guard.ExitCode,
                finishedAtUtc = DateTimeOffset.UtcNow, outputDirectory = output }, ChainJson.Options));
            file.Flush(true);
        }
        return guard.ExitCode;
    }

    /// <summary>On coordinator cancellation stops only its child supervisor, leaving the guard's sticky stop for review.</summary>
    private static async Task WaitForGuardAsync(Process guard, CancellationToken token)
    {
        try { await guard.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!guard.HasExited) guard.Kill(entireProcessTree: true);
            throw;
        }
    }
}
