using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class GuardedBacktestBatchTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Recognizes the pinned batch command and keeps the existing single-job argument contract separate.</summary>
    [Fact]
    public void GuardedBatchCommand_RequiresExactSyntax()
    {
        var path = Path.GetFullPath("fixture-batch.json");
        var hash = new string('a', 64);
        var job = Guid.NewGuid();
        var parsed = GuardedBacktestJobCommand.SelectJob(["--run-backtest-batch", path, "--manifest-sha256", hash]);
        Assert.Equal(path, parsed!.BatchPath);
        Assert.Equal(hash, parsed.BatchSha256);
        Assert.Equal(job, GuardedBacktestJobCommand.SelectJob(["--run-backtest-job", job.ToString("D")])!.JobId);
        Assert.Throws<ArgumentException>(() => GuardedBacktestJobCommand.SelectJob(["--run-backtest-batch", "relative.json", "--manifest-sha256", hash]));
        Assert.Throws<ArgumentException>(() => GuardedBacktestJobCommand.SelectJob(
            ["--run-backtest-job", job.ToString("D"), "--run-backtest-batch", path, "--manifest-sha256", hash]));
    }

    /// <summary>Exercises saved jobs, exact snapshot, independent attempts, real artifacts and the SQLite research outcome.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    [InlineData("different-result")]
    public async Task GuardedBatch_PublishesEachBookOnceAndIsolatesFailure(string? failure)
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(2, 1);
        var request = fixture.Request with { Eligibility = new(0m, "prior_close", 1, 1) };
        var saved = await fixture.Plans.SaveAsync(new(request, 1));
        var accepted = await fixture.Plans.StartAsync(saved.PlanId, new("1.0", "batch-fixture", GuardedWorkerRequired: true));
        Assert.Equal(2, accepted.Jobs.Count);
        var originals = await fixture.Jobs.GetJobsAsync("backtest", default);
        var reference = DurableFileJobRequest.Deserialize(originals[0].RequestJson).PreparedMarketData!;
        var preparation = fixture.CreateReplayPreparationService();
        PreparedMarketDataSummary summary;
        string snapshotPath;
        using (var handle = await preparation.PrepareAsync(reference, null, default))
        {
            summary = handle.Summary;
            snapshotPath = Assert.Single(handle.VerifiedFiles, path => Path.GetFileName(path) == "snapshot.json");
        }
        var captures = fixture.HistoricalBarsCaptureCount;
        var prepared = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, default);
        var reader = new SimpleYamlReader();
        var run = reader.ReadBacktestRun(originals[0].ConfigPath);
        var validator = new StrategyRunArtifactValidator(reader, fixture.Artifacts);
        var strategies = run.Strategies.Select(path => validator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest)).ToArray();
        var code = ResearchStartIdentity.HashText("fixture saved-queue code");
        var start = ResearchFileStart.Portfolio("fixture-guarded-batch", "saved-start", originals[0].Id.ToString("N"),
            ResearchStartIdentity.HashText("fixture plan"), code, run, strategies);
        start = start with { Executions = originals.ToDictionary(job => job.Id.ToString("N"), _ => start.Executions.Values.Single()) };
        var review = new ReviewedResearchReplay(start.RequestSha256, summary.SnapshotSha256, "reviewed synthetic fixture",
            snapshotPath, prepared.EvaluationCutoffUtc > summary.EndUtc ? prepared.EvaluationCutoffUtc : summary.EndUtc);
        var registryPath = Path.Combine(fixture.Root, "batch-registry.db");
        var registry = new SqliteResearchTrialRegistry(new(registryPath, ResearchTrialRegistryOpenMode.OpenOrCreate), new([], [review]));
        Assert.NotEqual(ResearchStartState.Refused, (await registry.ReserveStartAsync(start, default)).State);
        await registry.FreezeQueueJobsAsync(start.StartId, originals, default);
        await registry.SetStartStateAsync(start.StartId, ResearchStartState.Admitted, null, default);
        var research = new ResearchQueue(registry, fixture.Jobs, code);
        var paths = new ProjectPaths(fixture.Root);
        var services = new ServiceCollection()
            .AddSingleton(paths)
            .AddSingleton<IDurableJobRepository>(fixture.Jobs)
            .AddSingleton<IResearchStartRegistry>(registry)
            .AddSingleton<IApplicationEventRepository>(fixture.Database.Workflows)
            .AddSingleton<IPreparedMarketDataBindingStore>(new PreparedMarketDataEventBindingStore(fixture.Database.Workflows))
            .AddSingleton(research)
            .AddSingleton(preparation)
            .AddSingleton(fixture.CreateHandler(research: research))
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .AddSingleton<IReadOnlyDictionary<string, DurableJobWorkerOptions>>(
                new Dictionary<string, DurableJobWorkerOptions> { ["backtest"] = DurableJobWorkerOptions.Default });
        var failedBook = originals[1].Id;
        await using var withoutExecutor = services.BuildServiceProvider();
        services.AddSingleton<IMultiBookBacktestExecutor>(new SequentialFixtureExecutor(fixture, failedBook, reader, failure));
        await using var provider = services.BuildServiceProvider();
        var frozenHash = EvidenceCanonicalJson.ComputeSha256(start);
        var manifest = new GuardedBacktestBatchManifest(1, code, summary.SnapshotSha256,
            originals.Select(job => new GuardedBacktestBatchBook(job.Id, start.StartId, frozenHash)).ToArray());
        var manifestPath = Path.Combine(fixture.Root, "batch.json");
        await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        var arguments = GuardedBacktestJobCommand.SelectJob(["--run-backtest-batch", manifestPath,
            "--manifest-sha256", ResearchStartIdentity.HashFile(manifestPath)])!;

        var latch = Path.Combine(paths.DataRoot, "research", "worker-memory.stop.json");
        Directory.CreateDirectory(Path.GetDirectoryName(latch)!);
        await File.WriteAllTextAsync(latch, """{"reason":"synthetic memory stop"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => GuardedBacktestJobCommand.RunBatchAsync(provider, arguments, default));
        Assert.Contains("synthetic memory stop", await File.ReadAllTextAsync(latch));
        Assert.All(await fixture.Jobs.GetJobsAsync("backtest", default), job => Assert.Equal(0, job.AttemptCount));
        // Simulate the operator retaining and acknowledging this synthetic stop before an explicit launch.
        File.Move(latch, latch + ".reviewed");
        await Assert.ThrowsAsync<InvalidDataException>(() => GuardedBacktestJobCommand.RunBatchAsync(provider,
            arguments with { BatchSha256 = new string('0', 64) }, default));

        await Assert.ThrowsAsync<InvalidDataException>(() => GuardedBacktestJobCommand.RunBatchAsync(provider, arguments, default));
        var journal = new GuardedBacktestRetryLaunchJournal(fixture.Database.Workflows);
        await ApproveSyntheticLaunchAsync(journal, arguments, fixture.Root);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GuardedBacktestJobCommand.RunBatchAsync(withoutExecutor, arguments, default));
        Assert.Contains("No backtest jobs were claimed", refused.Message);
        Assert.All(await fixture.Jobs.GetJobsAsync("backtest", default), job => Assert.Equal(0, job.AttemptCount));

        Assert.Equal(failure is null ? 0 : 1, await GuardedBacktestJobCommand.RunBatchAsync(provider, arguments, default));
        var published = new Dictionary<Guid, string>();
        foreach (var original in originals)
        {
            var terminal = (await fixture.Jobs.GetJobAsync(original.Id, default))!;
            Assert.Null(terminal.LeaseToken);
            Assert.Equal(1, terminal.AttemptCount);
            var outcome = await registry.FindExecutionResultAsync(start.StartId, terminal.Id.ToString("N"), default);
            if (failure is not null && terminal.Id == failedBook)
            {
                Assert.Equal("failed", terminal.Status);
                Assert.Contains(failure == "missing" ? "Synthetic missing five-minute input." : "does not match its saved artifact",
                    terminal.ErrorMessage);
                Assert.Null(terminal.ResultReference);
                Assert.Equal("failed", outcome!.State);
                continue;
            }

            Assert.Equal("completed", terminal.Status);
            var result = Assert.IsType<string>(terminal.ResultReference);
            Assert.True(DurableJobResultPublication.IsPublished(result));
            Assert.True(File.Exists(Path.ChangeExtension(result, ".monthly.json")));
            var publication = await BacktestResearchPublication.VerifyAsync(result, default);
            Assert.Equal("completed", outcome!.State);
            Assert.Equal(publication.ManifestSha256, outcome.Publication!.ManifestSha256);
            published.Add(terminal.Id, result);
        }
        Assert.Equal(captures, fixture.HistoricalBarsCaptureCount);
        await Assert.ThrowsAsync<InvalidDataException>(() => GuardedBacktestJobCommand.RunBatchAsync(provider, arguments, default));

        if (failure is null)
        {
            // Model a crash after the winning Jobs row committed and before its cross-store projections.
            var completed = published.First();
            File.Delete(Path.Combine(Path.GetDirectoryName(completed.Value)!, DurableJobResultPublication.MarkerFileName));
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = registryPath }.ToString());
            await db.OpenAsync();
            await using var remove = db.CreateCommand();
            remove.CommandText = "DELETE FROM research_execution_results WHERE start_id=$start AND execution_id=$id";
            remove.Parameters.AddWithValue("$start", start.StartId);
            remove.Parameters.AddWithValue("$id", completed.Key.ToString("N"));
            Assert.Equal(1, await remove.ExecuteNonQueryAsync());
        }

        var reconcile = manifest with { Books = manifest.Books.Where(book => published.ContainsKey(book.JobId))
            .Select(book => book with { ReconcileCompleted = true }).ToArray() };
        await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(reconcile, Json));
        var reconcileArguments = arguments with { BatchSha256 = ResearchStartIdentity.HashFile(manifestPath) };
        await ApproveSyntheticLaunchAsync(journal, reconcileArguments, fixture.Root);
        Assert.Equal(0, await GuardedBacktestJobCommand.RunBatchAsync(withoutExecutor, reconcileArguments, default));
        foreach (var (id, result) in published)
        {
            var terminal = (await fixture.Jobs.GetJobAsync(id, default))!;
            Assert.Equal(1, terminal.AttemptCount);
            Assert.Equal(result, terminal.ResultReference);
            Assert.Equal("completed", (await registry.FindExecutionResultAsync(start.StartId, id.ToString("N"), default))!.State);
        }
        Assert.Equal(published.Count, Directory.GetFiles(fixture.Root, DurableJobResultPublication.MarkerFileName, SearchOption.AllDirectories).Length);
        Assert.Equal(captures, fixture.HistoricalBarsCaptureCount);
    }

    /// <summary>Supplies a fixture-owned coordinator approval and supervisor startup receipt without launching an economic worker.</summary>
    private static async Task ApproveSyntheticLaunchAsync(GuardedBacktestRetryLaunchJournal journal,
        GuardedBacktestJobCommand.Selection arguments, string root)
    {
        var launch = new GuardedBacktestBatchLaunch(arguments.BatchPath!, arguments.BatchSha256!,
            Path.Combine(root, "TradingFlow.Web.exe"), Path.Combine(root, arguments.BatchSha256 + ".status.jsonl"));
        await journal.ApproveBatchLaunchAsync(launch, default);
        var hash = GuardedBacktestBatchManifest.WorkerArgumentsSha256(launch.WorkerPath, launch.ManifestPath, launch.ManifestSha256);
        await File.WriteAllLinesAsync(launch.StatusPath,
        [
            JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, argumentsSha256 = hash, state = "preflight",
                sample = new { TotalPhysicalBytes = 100UL, AvailablePhysicalBytes = 80UL } }),
            JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, argumentsSha256 = hash, state = "assigned_suspended",
                workerProcessId = Environment.ProcessId })
        ]);
    }

    private sealed class SequentialFixtureExecutor(BacktestMatrixFixture fixture, Guid failed,
        SimpleYamlReader reader, string? failure) : IMultiBookBacktestExecutor
    {
        /// <summary>Runs each admitted book with the real prepared candle handle and injects one optional fixture failure.</summary>
        public async Task<IReadOnlyDictionary<Guid, ReplayBookOutcome>> ExecuteAsync(IReadOnlyList<ReplayBookExecution> books,
            PreparedMarketDataHandle prepared, CancellationToken token)
        {
            Assert.Equal(2, books.Count);
            var results = new Dictionary<Guid, ReplayBookOutcome>();
            foreach (var book in books)
            {
                var spec = book.Book;
                if (spec.BookId == failed && failure == "missing")
                {
                    results.Add(failed, new(null, "Synthetic missing five-minute input."));
                    continue;
                }

                var runner = new BacktestRunner(reader, fixture.Artifacts, dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders(),
                    verifiedPreparedData: prepared);
                var result = await runner.RunVerifiedPreparedReplayAsync(spec.Run, spec.Strategies.ToArray(), DateTimeOffset.UtcNow,
                    spec.ResultPath, spec.PreparedReference!, book.CancellationToken);
                if (spec.BookId == failed && failure == "different-result")
                    result = result with { NetProfit = result.NetProfit + 1m };
                results.Add(spec.BookId, new(result));
            }
            return results;
        }
    }
}
