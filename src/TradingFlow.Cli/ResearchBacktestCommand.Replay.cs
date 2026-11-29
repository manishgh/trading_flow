using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Data.Context;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Cli;

internal static partial class ResearchBacktestCommand
{
    internal const string PreparedReplayName = "backtest-prepared-replay";
    private static readonly JsonSerializerOptions ReplayJson = new(JsonSerializerDefaults.Web);

    /// <summary>Inspects the original frozen submission and authoritative selected snapshot without changing queue or registry state.</summary>
    internal static async Task<PreparedReplayPlan> PreviewPreparedReplayAsync(Guid jobId, string operatorDatabase,
        SimpleYamlReader reader, StrategyArtifactCatalog artifacts, SqliteResearchTrialRegistry registry, CancellationToken token)
    {
        var (originalStart, originalJob) = await registry.ReadQueueReplaySourceAsync(jobId, token);
        if (originalJob.JobType != "backtest" || originalStart.Binding.Request.Kind != ResearchStartKind.Portfolio ||
            originalStart.Binding.RetrospectiveWishlist)
            throw new InvalidDataException("Prepared replacement requires an existing non-retrospective portfolio backtest.");
        var files = DurableFileJobRequest.Deserialize(originalJob.RequestJson);
        var reference = files.PreparedMarketData
            ?? throw new InvalidDataException("The original job has no captured prepared comparison request.");
        var request = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, token);
        var book = request.Books.SingleOrDefault(value => value.BookId == jobId.ToString("N"))
            ?? throw new InvalidDataException("The original prepared request has no book for this exact job.");
        var binding = await ReadOriginalReplayBindingAsync(operatorDatabase, originalJob, request.ComparisonId, token);
        var actualBinding = await PreparedMarketDataService.ReadCommittedBindingAsync(reference,
            binding.SnapshotPath, binding.SnapshotSha256, token);
        if (JsonSerializer.Serialize(binding, ReplayJson) != JsonSerializer.Serialize(actualBinding, ReplayJson))
            throw new InvalidDataException("The original selected binding differs from its existing snapshot.");
        var held = files.AcquireVerifiedReadLease();
        try
        {
            var run = reader.ReadBacktestRun(originalJob.ConfigPath);
            files.EnsureContains(BacktestRunInputFiles.Resolve(originalJob.ConfigPath, run));
            var comparable = run with { RunName = originalJob.RunName, Strategies = [] };
            if (EvidenceCanonicalJson.ComputeSha256(comparable) != EvidenceCanonicalJson.ComputeSha256(book.Run))
                throw new InvalidDataException("The captured configuration differs from the original prepared book.");
            var validator = new StrategyRunArtifactValidator(reader, artifacts);
            var strategies = run.Strategies.Select(path => validator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest)).ToArray();
            if (book.Strategies is null || EvidenceCanonicalJson.ComputeSha256(strategies.Select(value => value.Definition).ToArray()) !=
                EvidenceCanonicalJson.ComputeSha256(book.Strategies))
                throw new InvalidDataException("The original prepared strategy definitions differ from the captured authorized strategies.");
            if (!run.Mode.Equals("backtest", StringComparison.OrdinalIgnoreCase) ||
                strategies.Any(value => HistoricalNewsPresenceEvaluation.StrategyUsesNews(value.Definition)))
                throw new InvalidDataException("This prepared replay requires a backtest whose strategy inputs are wholly covered by its frozen market selection.");
            RequireFrozenReplayExecutionPolicy(run.Engine.ExecutionReplayPolicyId);
            var cutoff = originalStart.Binding.ProtectedObservationStartUtc
                ?? throw new InvalidDataException("The original research start has no reviewed observation cutoff.");
            if (cutoff.Offset != TimeSpan.Zero || run.TimeWindow.End != cutoff || binding.Summary.EndUtc > cutoff)
                throw new InvalidDataException("The replay must retain the original exclusive reviewed observation cutoff.");
            var keys = originalStart.Binding.Request.Executions[jobId.ToString("N")];
            var variants = originalStart.Binding.Request.Variants.Where(value => keys.Contains(value.VariantKey, StringComparer.Ordinal)).ToArray();
            if (variants.Length != keys.Length || variants.Any(value => !strategies.Any(strategy =>
                    strategy.Identity.StrategyId == value.FamilyId && strategy.Identity.ContentSha256 == value.RuleSha256)))
                throw new InvalidDataException("The original registered execution differs from its captured strategy identity.");
            var code = ResearchFileStart.EngineCodeSha256(typeof(ResearchBacktestCommand).Assembly);
            var source = new PreparedReplaySource(1, jobId, originalStart.Binding.Request.StartId,
                EvidenceCanonicalJson.ComputeSha256(originalJob), ResearchStartIdentity.HashText(originalJob.RequestJson),
                originalStart.Binding.Request.RequestSha256, reference, binding, cutoff, code);
            var hash = EvidenceCanonicalJson.ComputeSha256(source);
            var start = new FrozenResearchStart(ResearchStartIdentity.StartId("cli-prepared-replay", hash),
                ResearchStartKind.Portfolio, hash, code, variants,
                new Dictionary<string, string[]> { [hash[..32]] = keys });
            return new(start, source, run, strategies, files, held);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Executes only an exact independently reviewed preview through the ordinary registry and runner, borrowing one verified snapshot.</summary>
    internal static async Task<BacktestResult> RunPreparedReplayAsync(PreparedReplayPlan plan, string expectedRequestSha256,
        string operatorDatabase, SimpleYamlReader reader, StrategyArtifactCatalog artifacts, SqliteResearchTrialRegistry registry,
        IProgress<BacktestProgress>? progress, CancellationToken token,
        PreparedMarketDataService? preparedMarketData = null, Func<bool>? hasWebWorker = null)
    {
        if (ResearchStartIdentity.RequireSha256(expectedRequestSha256) != plan.Start.RequestSha256)
            throw new InvalidDataException("Prepared replay submission differs from the reviewed preview hash.");
        var review = registry.RequireReviewedReplay(plan.Start);
        if (review.ObservationCutoffUtc != plan.Source.ObservationCutoffUtc)
            throw new InvalidDataException("The deployed replay review has a different observation cutoff.");
        if (review.OriginalArtifactSha256 != plan.Source.PreparedBinding.SnapshotSha256 ||
            !Path.GetFullPath(review.OriginalArtifactPath).Equals(Path.GetFullPath(plan.Source.PreparedBinding.SnapshotPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The deployed replay review does not bind the original selected snapshot artifact.");
        using var reviewedArtifact = DurableFileJobRequest.Capture([review.OriginalArtifactPath]).AcquireVerifiedReadLease();
        if (reviewedArtifact.Evidence.Single().Sha256 != review.OriginalArtifactSha256)
            throw new InvalidDataException("The reviewed original replay artifact changed before submission.");
        var executionId = plan.Start.Executions.Keys.Single();
        return await registry.RunDirectReplacementAsync(plan.Source.OriginalJobId, plan.Start, executionId, async (binding, ct) =>
        {
            await RequireRetiredReplayWorkerAsync(operatorDatabase, plan.Source.OriginalJobId, ct, hasWebWorker);
            if (!binding.Binding.DiagnosticReplay || binding.Binding.SavedPlanDiagnostic || binding.Binding.RetrospectiveWishlist)
                throw new InvalidDataException("Prepared replacement was not admitted as an exact reviewed replay.");
            using var protectedObservations = ResearchObservationBoundary.Enter(binding.Binding.ProtectedObservationStartUtc);
            progress?.Report(BacktestProgress.StageOnly("verifying_replay", "Verifying the original selected candles and calendars; no provider replacement is permitted."));
            using var prepared = await (preparedMarketData ?? new PreparedMarketDataService(ConfiguredDataProviders.FromEnvironment()))
                .OpenCommittedAsync(plan.Source.PreparedRequest, plan.Source.PreparedBinding, ct);
            await RequireRetiredReplayWorkerAsync(operatorDatabase, plan.Source.OriginalJobId, ct, hasWebWorker);
            var folder = Path.Combine(ResultFolder(plan.Run.ResultsRoot, plan.Start.StartId), executionId);
            // Direct universe/evidence writers use these fresh roots; candidate hashes separately retain every original logical path.
            var run = plan.Run with { ResultsRoot = folder, RawRoot = Path.Combine(folder, "raw"),
                NormalizedRoot = Path.Combine(folder, "normalized") };
            var runner = new BacktestRunner(reader, artifacts,
                intervalTradePrintSourceFactory: _ => throw new InvalidDataException("Prepared replay cannot collect unselected interval trade prints."),
                verifiedPreparedData: prepared, logicalReplayConfiguration: plan.Run);
            var result = await runner.RunVerifiedPreparedReplayAsync(run, plan.Strategies.ToArray(),
                binding.RegisteredAtUtc, Path.Combine(folder, "result.json"), plan.Source.PreparedRequest, ct, progress);
            if (result.PreparedMarketData?.SnapshotSha256 != plan.Source.PreparedBinding.SnapshotSha256)
                throw new InvalidDataException("The replacement result lost its original selected snapshot identity.");
            var publication = await BacktestResearchPublication.VerifyAsync(result.ResultPath, ct, result.ArtifactManifestPath);
            var resultSha = ResearchStartIdentity.HashFile(result.ResultPath);
            return new DirectResearchCompletion<BacktestResult>(result, result.ResultPath, resultSha,
                CanonicalResults(binding, resultSha, publication, result.FinishedAt), publication);
        }, async (prior, ct) =>
        {
            var result = await ReadResultAsync<BacktestResult>(prior, ct);
            await BacktestResearchPublication.VerifyAsync(prior.ArtifactReference!, ct, result.ArtifactManifestPath,
                prior.Publication ?? throw new InvalidDataException("The recorded replay lacks publication evidence."));
            return result;
        }, token);
    }

    /// <summary>Refuses policies whose quiet-interval evidence would require trade prints outside the selected candle snapshot.</summary>
    internal static void RequireFrozenReplayExecutionPolicy(string? policy)
    {
        if (ExecutionReplayPolicy.IsIntradayCandle(policy))
            throw new InvalidDataException("Prepared intraday replay requires separately frozen interval trade prints, which this submission does not contain.");
    }

    /// <summary>Reads the existing queue and journal with SQLite read-only access; caller-supplied alternative selections cannot replace the original binding.</summary>
    private static async Task<PreparedMarketDataBinding> ReadOriginalReplayBindingAsync(string database, PersistedJob original,
        string comparisonId, CancellationToken token)
    {
        await using var context = OpenReplayOperatorContext(database);
        var job = await context.Jobs.AsNoTracking().SingleOrDefaultAsync(value => value.Id == original.Id, token)
            ?? throw new InvalidDataException("The original operator job is unavailable.");
        if (job.ConfigPath != original.ConfigPath || job.RequestJson != original.RequestJson)
            throw new InvalidDataException("The operator job differs from its original frozen queue inputs.");
        var events = await context.ApplicationEvents.AsNoTracking()
            .Where(value => value.StreamName == "backtest-candles:" + comparisonId)
            .OrderBy(value => value.EventSequence).ToArrayAsync(token);
        if (events.Length == 0 || events.Any(value => value.EventType != "backtest.candles.selected" || value.PayloadJson != events[0].PayloadJson))
            throw new InvalidDataException("The original comparison has no single authoritative prepared selection.");
        return JsonSerializer.Deserialize<PreparedMarketDataBinding>(events[0].PayloadJson, ReplayJson)
            ?? throw new InvalidDataException("The original prepared selection is empty.");
    }

    /// <summary>Rejects a live queue lease or worker; process and automatic-launch parking remain the operator's separate preflight.</summary>
    internal static async Task RequireRetiredReplayWorkerAsync(string database, Guid jobId, CancellationToken token,
        Func<bool>? hasWebWorker = null)
    {
        await using var context = OpenReplayOperatorContext(database);
        var job = await context.Jobs.AsNoTracking().SingleAsync(value => value.Id == jobId, token);
        RequireExpiredReplayWorker(job, DateTimeOffset.UtcNow, IsLocalProcessAlive);
        if ((hasWebWorker ?? HasWebWorker)())
            throw new InvalidOperationException("A TradingFlow Web worker is still running; park the host before replacement execution.");
    }

    // Inspect apphost workers; the original dotnet-hosted worker is checked by its lease PID and launch parking remains mandatory operator preflight.
    private static bool HasWebWorker()
    {
        var alive = false;
        foreach (var process in Process.GetProcessesByName("TradingFlow.Web"))
            using (process) alive |= !process.HasExited;
        return alive;
    }

    /// <summary>Checks stale running ownership without modifying or cancelling the original queued attempt.</summary>
    internal static void RequireExpiredReplayWorker(PersistedJob job, DateTimeOffset now, Func<int, bool> processAlive)
    {
        if (job.LeaseExpiresAtUtc > now || job.LeaseExpiresAtUtcTicks > now.UtcTicks)
            throw new InvalidOperationException("The original job still has a live worker lease.");
        if (job.Status.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            var parts = job.LeaseOwner?.Split(':');
            if (parts is not { Length: >= 2 } || !parts[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
                !Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
                job.LeaseExpiresAtUtc is null && job.LeaseExpiresAtUtcTicks is null)
                throw new InvalidOperationException("The original running worker's local identity or expired lease cannot be verified.");
            if (processAlive(pid)) throw new InvalidOperationException("The original worker process is still alive.");
        }
    }

    /// <summary>Fail closed if the original PID exists; operating-system access failures propagate rather than claiming it is gone.</summary>
    private static bool IsLocalProcessAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Uses an existing operator database without migrations, queue claims or any writable connection.</summary>
    private static TradingFlowDbContext OpenReplayOperatorContext(string database)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(database), Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        return new(new DbContextOptionsBuilder<TradingFlowDbContext>().UseSqlite(connection.ConnectionString).Options);
    }
}

internal sealed record PreparedReplaySource(int SchemaVersion, Guid OriginalJobId, string OriginalStartId,
    string OriginalJobSha256, string OriginalCapturedRequestSha256, string OriginalResearchRequestSha256,
    PreparedMarketDataRequestReference PreparedRequest, PreparedMarketDataBinding PreparedBinding,
    DateTimeOffset ObservationCutoffUtc, string CodeSha256);

internal sealed record PreparedReplayPlan(FrozenResearchStart Start, PreparedReplaySource Source, BacktestRunConfig Run,
    IReadOnlyList<AuthorizedRuntimeStrategy> Strategies, DurableFileJobRequest Files, DurableFileReadLease InputLease) : IDisposable
{
    // Keep original captured inputs leased throughout preview or the complete replacement attempt.
    public void Dispose() => InputLease.Dispose();
}
