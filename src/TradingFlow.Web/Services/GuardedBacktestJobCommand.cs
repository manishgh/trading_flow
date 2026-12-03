using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;
using TradingFlow.ResearchWorkerGuard;

namespace TradingFlow.Web.Services;

internal static partial class GuardedBacktestJobCommand
{
    internal sealed record Selection(Guid JobId, string? RetryIntentPath = null, string? RetryIntentSha256 = null,
        string? BatchPath = null, string? BatchSha256 = null);

    // Reject malformed one-shot invocations instead of accidentally starting the full Web host.
    internal static Selection? SelectJob(string[] args)
    {
        if (args.Contains("--run-backtest-batch", StringComparer.Ordinal))
        {
            if (args.Length != 4 || args[0] != "--run-backtest-batch" || !Path.IsPathFullyQualified(args[1]) ||
                args[2] != "--manifest-sha256" || !GuardedBacktestBatchManifest.IsSha256(args[3]))
                throw new ArgumentException("Usage: --run-backtest-batch <absolute manifest path> --manifest-sha256 <SHA-256>.");
            return new(Guid.Empty, BatchPath: args[1], BatchSha256: args[3]);
        }
        if (!args.Contains("--run-backtest-job", StringComparer.Ordinal)) return null;
        if (args.Length is not (2 or 6) || args[0] != "--run-backtest-job" || !Guid.TryParseExact(args[1], "D", out var id) || id == Guid.Empty)
            throw new ArgumentException("Usage: --run-backtest-job <job GUID> [--retry-intent <absolute path> --retry-intent-sha256 <SHA-256>].");
        if (args.Length == 2) return new(id);
        if (args[2] != "--retry-intent" || !Path.IsPathFullyQualified(args[3]) ||
            args[4] != "--retry-intent-sha256" || args[5].Length != 64 || !args[5].All(Char.IsAsciiHexDigitLower))
            throw new ArgumentException("A guarded retry requires a pinned durable intent and its SHA-256.");
        return new(id, args[3], args[5]);
    }

    // Verify containment and admission, then claim exactly one fresh or explicitly authorized attempt.
    internal static async Task<int> RunAsync(IServiceProvider services, Selection selection)
    {
        WindowsResearchJobLimits.RequireCurrentProcess();
        if (selection.BatchPath is not null)
            return await RunBatchAsync(services, selection, CancellationToken.None);
        var id = selection.JobId;
        var repository = services.GetRequiredService<IDurableJobRepository>();
        var job = await repository.GetJobAsync(id, CancellationToken.None);
        if (job?.JobType != "backtest")
            throw new InvalidOperationException("The selected ID does not identify a durable backtest.");
        using var intentLease = selection.RetryIntentPath is { } path ? File.OpenRead(path) : null;
        var retry = intentLease is null ? null : ReadRetryIntent(intentLease, selection.RetryIntentSha256!);
        if (retry is null && (job.Status != "queued" || job.AttemptCount != 0))
            throw new InvalidOperationException("The selected backtest is no longer waiting for its first attempt.");
        var research = services.GetRequiredService<ResearchQueue>();
        if (retry is not null)
        {
            retry.Authorization.RequireIdentity(id, research.CodeSha256);
            var authorizationJournal = new GuardedBacktestRetryLaunchJournal(services.GetRequiredService<IApplicationEventRepository>());
            await authorizationJournal.RequireAuthorizedWorkerAsync(retry.Authorization, selection.RetryIntentPath!,
                selection.RetryIntentSha256!, Environment.ProcessId, CancellationToken.None);
            GuardedBacktestRetryChecks.RequireExpiredJob(retry.Authorization, job, DateTimeOffset.UtcNow);
            if (EvidenceCanonicalJson.ComputeSha256(retry.PreviousJob) != EvidenceCanonicalJson.ComputeSha256(job))
                throw new InvalidDataException("The durable job changed after the guarded retry intent was recorded.");
        }
        var admission = await research.VerifyWorkerAdmissionAsync(job, CancellationToken.None);
        var files = retry is null ? null : DurableFileJobRequest.Deserialize(job.RequestJson);
        using var capturedInputs = files?.AcquireVerifiedReadLease();
        if (retry is not null)
        {
            var bindings = services.GetRequiredService<IPreparedMarketDataBindingStore>() as PreparedMarketDataEventBindingStore
                ?? throw new InvalidOperationException("The authoritative candle journal is unavailable to the guarded worker.");
            var prepared = await bindings.PinSelectionForRetryAsync(files!, retry.Authorization.CandleSnapshotSha256, CancellationToken.None);
            GuardedBacktestRetryChecks.RequirePreparedBook(job, files!, admission, prepared.Request, prepared.Binding,
                services.GetRequiredService<SimpleYamlReader>(), services.GetRequiredService<StrategyArtifactCatalog>());
        }
        var handler = services.GetRequiredService<BacktestJobService>();
        var options = services.GetRequiredService<IReadOnlyDictionary<string, DurableJobWorkerOptions>>()[handler.JobType];
        var processor = new DurableJobProcessor(repository, services.GetRequiredService<TimeProvider>());
        var owner = $"{Environment.MachineName}:{Environment.ProcessId}:guarded-backtest";
        var claimed = retry is null
            ? await processor.ProcessSelectedAsync(id, owner, handler, options, CancellationToken.None)
            : await processor.ProcessSelectedBacktestRetryAsync(id, retry.Authorization.PriorLease, owner, handler, options, CancellationToken.None);
        if (!claimed)
            throw new InvalidOperationException("The selected backtest could not be claimed with the reviewed lease evidence.");
        var terminal = await repository.GetJobAsync(id, CancellationToken.None);
        return terminal?.Status == "completed" && !String.IsNullOrWhiteSpace(terminal.ResultReference) ? 0 : 1;
    }

    // Verify exact bytes held read-only for the complete retry before trusting operator metadata.
    private static GuardedBacktestRetryIntent ReadRetryIntent(FileStream file, string sha256)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(file)) != sha256)
            throw new InvalidDataException("The durable retry intent differs from the native launch arguments.");
        file.Position = 0;
        using var intent = JsonDocument.Parse(file);
        return intent.RootElement.GetProperty("retry").Deserialize<GuardedBacktestRetryIntent>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The durable retry intent is empty.");
    }
}
