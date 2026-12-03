using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Cli;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Configuration;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace TradingFlow.Tests;

public sealed class PreparedReplaySubmissionTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 10, 31, 4, 0, 0, TimeSpan.Zero);

    // Exercise the actual preview, exact replay gate, validated runner, publication and completed retry on one small archived synthetic book.
    [Fact]
    public async Task PreparedReplay_FullSubmissionPublishesOnceAndReusesIdenticalRetry()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 1);
        var requested = fixture.Request with { Eligibility = new(0m, "prior_close", 1, 1) };
        var saved = await fixture.Plans.SaveAsync(new(requested, 1));
        var accepted = Assert.Single((await fixture.Plans.StartAsync(saved.PlanId, new("1.0", "prepared-cli-replay"))).Jobs);
        var original = (await fixture.Jobs.GetJobAsync(accepted.JobId, default))!;
        var captured = DurableFileJobRequest.Deserialize(original.RequestJson);
        var reference = Assert.IsType<PreparedMarketDataRequestReference>(captured.PreparedMarketData);
        var preparation = fixture.CreateReplayPreparationService();
        PreparedMarketDataBinding binding;
        using (var prepared = await preparation.PrepareAsync(reference, null, default))
        {
            var snapshot = Assert.Single(prepared.VerifiedFiles, path => Path.GetFileName(path) == "snapshot.json");
            binding = await PreparedMarketDataService.ReadCommittedBindingAsync(reference, snapshot, prepared.Summary.SnapshotSha256, default);
        }
        var captures = fixture.HistoricalBarsCaptureCount;
        var reader = new SimpleYamlReader();
        var run = reader.ReadBacktestRun(original.ConfigPath);
        var validator = new StrategyRunArtifactValidator(reader, fixture.Artifacts);
        var strategies = run.Strategies.Select(path => validator.ReadAndAuthorizeRuntimeArtifact(path,
            TradingFlow.Domain.Strategies.StrategySelectionMode.Backtest)).ToArray();
        var cutoff = run.TimeWindow.End!.Value.ToUniversalTime();
        var source = ResearchFileStart.Portfolio("synthetic-source", original.Id.ToString("N"), original.Id.ToString("N"),
            ResearchStartIdentity.HashText(original.RequestJson), ResearchStartIdentity.HashText("original-code"), run, strategies);
        var originalReview = new ReviewedResearchReplay(source.RequestSha256, binding.SnapshotSha256, "reviewed synthetic source", binding.SnapshotPath, cutoff);
        var registryPath = Path.Combine(fixture.Root, "replay-registry.db");
        // Share one fixture-owned ledger while changing only its deployment review records.
        SqliteResearchTrialRegistry Registry(params ReviewedResearchReplay[] reviews) =>
            new(new(registryPath, ResearchTrialRegistryOpenMode.OpenOrCreate), new([], reviews));
        var registry = Registry(originalReview);
        await registry.ReserveStartAsync(source, default);
        await registry.FreezeQueueJobsAsync(source.StartId, [original], default);
        string operatorDatabase;
        await using (var context = fixture.Database.CreateDbContext())
            operatorDatabase = context.Database.GetDbConnection().DataSource;
        var sourceBefore = EvidenceCanonicalJson.ComputeSha256(original);
        var snapshotBefore = ResearchStartIdentity.HashFile(binding.SnapshotPath);
        var originalConfigBytes = await File.ReadAllBytesAsync(original.ConfigPath);
        await File.AppendAllTextAsync(original.ConfigPath, "\n# changed after original admission\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => ResearchBacktestCommand.PreviewPreparedReplayAsync(original.Id,
            operatorDatabase, reader, fixture.Artifacts, registry, default));
        await File.WriteAllBytesAsync(original.ConfigPath, originalConfigBytes);
        var originalSnapshotBytes = await File.ReadAllBytesAsync(binding.SnapshotPath);
        await File.AppendAllTextAsync(binding.SnapshotPath, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => ResearchBacktestCommand.PreviewPreparedReplayAsync(original.Id,
            operatorDatabase, reader, fixture.Artifacts, registry, default));
        await File.WriteAllBytesAsync(binding.SnapshotPath, originalSnapshotBytes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResearchBacktestCommand.RequireRetiredReplayWorkerAsync(
            operatorDatabase, original.Id, default, () => true));
        using var plan = await ResearchBacktestCommand.PreviewPreparedReplayAsync(original.Id, operatorDatabase,
            reader, fixture.Artifacts, registry, default);
        Assert.NotEqual(reference.Sha256, plan.Start.RequestSha256);
        Assert.NotEqual(original.Id.ToString("N"), Assert.Single(plan.Start.Executions).Key);
        await Assert.ThrowsAsync<InvalidDataException>(() => ResearchBacktestCommand.RunPreparedReplayAsync(plan,
            ResearchStartIdentity.HashText("another request"), operatorDatabase, reader, fixture.Artifacts, registry, null, default,
            preparation, () => false));
        await Assert.ThrowsAsync<InvalidDataException>(() => ResearchBacktestCommand.RunPreparedReplayAsync(plan,
            plan.Start.RequestSha256, operatorDatabase, reader, fixture.Artifacts, registry, null, default,
            preparation, () => false));
        Assert.Single((await registry.ReadLedgerAsync(default)).Starts);
        var replayReview = new ReviewedResearchReplay(plan.Start.RequestSha256, binding.SnapshotSha256,
            "independently reviewed exact replacement", binding.SnapshotPath, cutoff);
        registry = Registry(originalReview, replayReview);
        using var progressOutput = new StringWriter();
        var progress = new ReplayConsoleProgress(progressOutput);
        BacktestResult originalLogicalResult;
        using (var pinnedOriginal = await preparation.OpenCommittedAsync(reference, binding, default))
        {
            var selection = JsonSerializer.Deserialize<PreparedMarketDataSelection>(
                await File.ReadAllTextAsync(binding.SnapshotPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var ticker = Assert.Single(run.Tickers);
            var dailySources = selection.Parts.Where(part => !part.Version.IsCalendar &&
                part.Version.Ticker == ticker && part.Version.Timeframe == "1d").ToArray();
            Assert.True(dailySources.Length > 1); // Native preparation and daily screening have distinct admitted prefixes.
            Assert.True(dailySources.Select(part => part.Version.StartUtc).Distinct().Count() > 1);
            var resolved = PreparedMarketDataService.ResolveRun(run, cutoff);
            var nativeStart = resolved.TimeWindow.Start!.Value.AddDays(-Math.Max(0, resolved.TimeWindow.WarmupLookbackDays));
            var nativeEnd = resolved.TimeWindow.End!.Value;
            var findProjectionSource = pinnedOriginal.CreateProjectionSourceLookup(run);
            var sourceEvidence = findProjectionSource(ticker, "1d", nativeStart, nativeEnd);
            Assert.NotNull(sourceEvidence);
            using var sourceDocument = JsonDocument.Parse(JsonSerializer.Serialize(sourceEvidence));
            var nativeEvidence = Assert.Single(sourceDocument.RootElement.EnumerateArray(),
                part => !part.GetProperty("IsCalendar").GetBoolean());
            Assert.Equal(nativeStart, nativeEvidence.GetProperty("StartUtc").GetDateTimeOffset());
            Assert.Equal(nativeEnd, nativeEvidence.GetProperty("EndUtc").GetDateTimeOffset());
            Assert.Null(findProjectionSource(ticker, "1d", nativeStart.AddTicks(1), nativeEnd));
            using var boundary = ResearchObservationBoundary.Enter(cutoff);
            var ordinaryRunner = new BacktestRunner(reader, fixture.Artifacts, verifiedPreparedData: pinnedOriginal);
            originalLogicalResult = await ordinaryRunner.RunVerifiedPreparedReplayAsync(run, strategies, DateTimeOffset.UtcNow,
                Path.Combine(fixture.Root, "original-logical-run", "result.json"), reference, default);
        }
        Assert.True(File.Exists(Path.Combine(run.ResultsRoot, "universe", $"{run.RunName}-daily-eligibility.json")));
        foreach (var sourceRoot in new[] { run.RawRoot, run.NormalizedRoot, run.ResultsRoot })
        {
            var evidence = Path.Combine(sourceRoot, "evidence");
            Directory.CreateDirectory(evidence);
            await File.WriteAllTextAsync(Path.Combine(evidence, "original-attempt.txt"), "retained original attempt evidence");
        }
        var sourceTrees = new[] { run.RawRoot, run.NormalizedRoot, run.ResultsRoot }
            .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(root => root, SnapshotTree, StringComparer.OrdinalIgnoreCase);
        var replacementRoot = Path.Combine(run.ResultsRoot, "research-starts", plan.Start.StartId);

        var result = await ResearchBacktestCommand.RunPreparedReplayAsync(plan, plan.Start.RequestSha256,
            operatorDatabase, reader, fixture.Artifacts, registry, progress, default, preparation, () => false);
        var repeated = await ResearchBacktestCommand.RunPreparedReplayAsync(plan, plan.Start.RequestSha256,
            operatorDatabase, reader, fixture.Artifacts, registry, progress, default, preparation, () => false);

        Assert.Equal(result.ResultPath, repeated.ResultPath);
        Assert.True(File.Exists(result.ArtifactManifestPath));
        Assert.True(result.ProcessedBarCount > 0);
        Assert.Equal(binding.SnapshotSha256, result.PreparedMarketData!.SnapshotSha256);
        Assert.Equal(run.RunName, result.RunName);
        Assert.Contains(Assert.Single(plan.Start.Executions).Key, result.ResultPath, StringComparison.Ordinal);
        Assert.Equal(originalLogicalResult.CompletedTrades.Select(trade => trade.CandidateId), result.CompletedTrades.Select(trade => trade.CandidateId));
        Assert.Equal(JsonSerializer.Serialize(originalLogicalResult.PortfolioState?.Fills), JsonSerializer.Serialize(result.PortfolioState?.Fills));
        Assert.NotEmpty(Directory.GetFiles(replacementRoot, "*-daily-eligibility.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(replacementRoot, "_archive-*", SearchOption.AllDirectories));
        foreach (var originalTree in sourceTrees)
        {
            var retained = SnapshotTree(originalTree.Key).Where(pair => !IsWithin(pair.Key, replacementRoot))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(originalTree.Value.Keys.Order(StringComparer.OrdinalIgnoreCase), retained.Keys.Order(StringComparer.OrdinalIgnoreCase));
            Assert.All(originalTree.Value, pair => Assert.Equal(pair.Value, retained[pair.Key]));
        }
        Assert.Equal(1, progressOutput.ToString().Split("first_fill", StringSplitOptions.None).Length - 1);
        Assert.Equal(captures, fixture.HistoricalBarsCaptureCount);
        Assert.Equal(snapshotBefore, ResearchStartIdentity.HashFile(binding.SnapshotPath));
        Assert.Equal(sourceBefore, EvidenceCanonicalJson.ComputeSha256((await fixture.Jobs.GetJobAsync(original.Id, default))!));
        var replacement = (await registry.ReadLedgerAsync(default)).Starts.Single(value => value.Start.Binding.Request.StartId == plan.Start.StartId);
        Assert.Equal("completed", Assert.Single(replacement.Executions).State);
        Assert.True(replacement.Start.Binding.DiagnosticReplay);
        Assert.Empty(replacement.Start.Binding.Trials);
        await BacktestResearchPublication.VerifyAsync(result.ResultPath, default, result.ArtifactManifestPath);
    }

    // Intraday policies cannot silently obtain fresh SIP quiet-interval evidence outside the approved snapshot.
    [Theory]
    [InlineData(ExecutionReplayPolicy.IntradayRthFiveMinuteV1)]
    [InlineData(ExecutionReplayPolicy.IntradayRthFiveMinuteStopMarketV1)]
    [InlineData(ExecutionReplayPolicy.IntradayRthFiveMinuteNextBarMarketV1)]
    public void ReplayExecutionPolicy_RejectsUnselectedTradePrintInputs(string policy)
    {
        Assert.Throws<InvalidDataException>(() => ResearchBacktestCommand.RequireFrozenReplayExecutionPolicy(policy));
        ResearchBacktestCommand.RequireFrozenReplayExecutionPolicy(ExecutionReplayPolicy.DailyRthFiveMinuteV1);
    }

    // A stale running row stays untouched, while an expired local lease and absent original PID permit replacement.
    [Fact]
    public void StaleRunningSource_IsCheckedWithoutChangingOriginalJob()
    {
        var source = StaleJob();
        var before = EvidenceCanonicalJson.ComputeSha256(source);
        var checkedPid = 0;

        ResearchBacktestCommand.RequireExpiredReplayWorker(source, Cutoff, pid => { checkedPid = pid; return false; });

        Assert.Equal(12345, checkedPid);
        Assert.Equal(before, EvidenceCanonicalJson.ComputeSha256(source));
        Assert.Equal("running", source.Status);
    }

    // Both lease clocks and the original machine/PID must prove stale ownership; unknown or still-live ownership fails closed.
    [Theory]
    [InlineData("live-offset-clock")]
    [InlineData("live-tick-clock")]
    [InlineData("live-process")]
    [InlineData("unknown-owner")]
    [InlineData("other-machine")]
    [InlineData("unknown-clock")]
    public void RunningSource_WithUnprovedRetirement_IsRejected(string fault)
    {
        var source = StaleJob();
        switch (fault)
        {
            case "live-offset-clock": source.LeaseExpiresAtUtc = Cutoff.AddSeconds(1); break;
            case "live-tick-clock": source.LeaseExpiresAtUtcTicks = Cutoff.AddSeconds(1).UtcTicks; break;
            case "unknown-owner": source.LeaseOwner = "unknown"; break;
            case "other-machine": source.LeaseOwner = "other-machine:12345:backtest:1"; break;
            case "unknown-clock": source.LeaseExpiresAtUtc = null; source.LeaseExpiresAtUtcTicks = null; break;
        }

        Assert.Throws<InvalidOperationException>(() => ResearchBacktestCommand.RequireExpiredReplayWorker(source,
            Cutoff, _ => fault == "live-process"));
    }

    // An absent review or first diagnostic grant must fail before even creating the registry database.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacementGrant_RejectsUnreviewedAndFirstRunWithoutRegistration(bool firstDiagnostic)
    {
        using var fixture = new ReplayFixture();
        var start = fixture.Start("unreviewed");
        var reviews = firstDiagnostic
            ? new ResearchAdmissionReviews([], [], [new(start.RequestSha256, "first diagnostic only", Cutoff)])
            : ResearchAdmissionReviews.Empty;

        Assert.Throws<InvalidDataException>(() => fixture.Registry(reviews).RequireReviewedReplay(start));

        Assert.False(File.Exists(fixture.Database));
    }

    // Preview source reads return only the registry's canonical original payload and cannot create a new research start.
    [Fact]
    public async Task FrozenQueueSource_ReadsExactOriginalWithoutNewRegistration()
    {
        using var fixture = new ReplayFixture();
        var id = Guid.NewGuid();
        var start = fixture.Start("original", id.ToString("N"));
        var registry = fixture.Registry(fixture.Reviews(start));
        await registry.ReserveStartAsync(start, default);
        var original = new PersistedJob { Id = id, JobType = "backtest", RunName = "original",
            ConfigPath = fixture.Artifact, RequestJson = DurableFileJobRequest.Capture([fixture.Artifact]).Serialize(), CreatedAt = Cutoff };
        await registry.FreezeQueueJobsAsync(start.StartId, [original], default);
        var databaseHash = ResearchStartIdentity.HashFile(fixture.Database);

        var source = await registry.ReadQueueReplaySourceAsync(id, default);

        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(original), EvidenceCanonicalJson.ComputeSha256(source.Job));
        Assert.Equal(start.StartId, source.Start.Binding.Request.StartId);
        Assert.Equal(databaseHash, ResearchStartIdentity.HashFile(fixture.Database));
        Assert.Single((await registry.ReadLedgerAsync(default)).Starts);
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.ReadQueueReplaySourceAsync(Guid.NewGuid(), default));
    }

    // Artifact changes and widened observation windows cannot inherit an earlier exact deployment replay review.
    [Fact]
    public void ReplacementGrant_VerifiesOriginalArtifactAndBoundedPartitions()
    {
        using var fixture = new ReplayFixture();
        var start = fixture.Start("reviewed");
        var registry = fixture.Registry(fixture.Reviews(start));
        Assert.Equal(start.RequestSha256, registry.RequireReviewedReplay(start).RequestSha256);
        var widened = start with { Variants = [start.Variants.Single() with
        {
            Partitions = [new("development", Cutoff.AddMonths(-1), Cutoff.AddTicks(1), TimeSpan.Zero)]
        }] };
        Assert.Throws<InvalidDataException>(() => registry.RequireReviewedReplay(widened));
        File.AppendAllText(fixture.Artifact, "changed");
        Assert.Throws<InvalidDataException>(() => registry.RequireReviewedReplay(start));
        Assert.False(File.Exists(fixture.Database));
    }

    // Even a differently identified request cannot run beside another replacement of the same source job.
    [Fact]
    public async Task ReplacementSourceLock_SerializesAcrossStartIdentitiesAndReusesCompletedRetry()
    {
        using var fixture = new ReplayFixture();
        var originalId = Guid.NewGuid();
        var first = fixture.Start("first");
        var second = fixture.Start("second");
        var grants = fixture.Reviews(first, second);
        var registry = fixture.Registry(grants);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = registry.RunDirectReplacementAsync(originalId, first, first.Executions.Keys.Single(), async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
            return new DirectResearchCompletion<string>("complete", fixture.Artifact, ResearchStartIdentity.HashFile(fixture.Artifact));
        }, (_, _) => throw new InvalidOperationException("First execution cannot reuse a prior result."), default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Registry(grants).RunDirectReplacementAsync(originalId,
                second, second.Executions.Keys.Single(), (_, _) => throw new InvalidOperationException("Contender must not execute."),
                (_, _) => Task.FromResult("unexpected"), default));
            Assert.Single((await registry.ReadLedgerAsync(default)).Starts);
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal("complete", await owner);
        }

        var repeated = await registry.RunDirectReplacementAsync(originalId, first, first.Executions.Keys.Single(),
            (_, _) => throw new InvalidOperationException("Completed replacement must not execute again."),
            (_, _) => Task.FromResult("reused"), default);
        Assert.Equal("reused", repeated);
        Assert.Single(Assert.Single((await registry.ReadLedgerAsync(default)).Starts).Executions);
    }

    // First-fill progress is produced only after the portfolio event is durably readable, with ordered synchronous output.
    [Fact]
    public void PersistedFillObservation_UsesExistingProgressChannelAfterJournalWrite()
    {
        using var fixture = new ReplayFixture();
        using var output = new StringWriter();
        var progress = new ReplayConsoleProgress(output);
        var journalPath = Path.Combine(fixture.Root, "portfolio.jsonl");
        using var journal = new ExecutionEventJournal(journalPath, item =>
        {
            using var input = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var persisted = new StreamReader(input);
            Assert.Contains("OrderFilled", persisted.ReadToEnd(), StringComparison.Ordinal);
            progress.Report(new BacktestProgress("first_fill", item.Message, item.Ticker, 0, 0, item.StrategyName));
        });

        journal.Append(new("AMD", "fixture", Cutoff.AddDays(-1), ExecutionState.OrderFilled,
            "actual simulated entry", "portfolio_execution", "candidate"));

        Assert.Equal(1, journal.Count);
        Assert.Contains("first_fill", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("actual simulated entry", output.ToString(), StringComparison.Ordinal);
    }

    // Build only a synthetic stale local lease; no real process is inspected or changed by these tests.
    private static PersistedJob StaleJob() => new() { Id = Guid.NewGuid(), Status = "running",
        LeaseOwner = $"{Environment.MachineName}:12345:backtest:1", LeaseExpiresAtUtc = Cutoff.AddSeconds(-1),
        LeaseExpiresAtUtcTicks = Cutoff.AddSeconds(-1).UtcTicks };

    // Capture the identities and bytes of synthetic original outputs so replacement writes cannot silently modify or extend them.
    private static Dictionary<string, string> SnapshotTree(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetFullPath(path), ResearchStartIdentity.HashFile, StringComparer.OrdinalIgnoreCase);

    // Exclude only the exact new replacement-owned subtree while continuing to guard all original result artifacts.
    private static bool IsWithin(string path, string root) => Path.GetFullPath(path).StartsWith(
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private sealed class ReplayFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "tradingflow-prepared-replay-tests", Guid.NewGuid().ToString("N"));
        public string Database => Path.Combine(Root, "registry.db");
        public string Artifact => Path.Combine(Root, "original-snapshot.json");

        // Isolate synthetic reviewed bytes from all operator data and source catalogs.
        public ReplayFixture() { Directory.CreateDirectory(Root); File.WriteAllText(Artifact, "synthetic original snapshot evidence"); }

        // Create callers against one fixture-owned shared registry and explicit test-only review records.
        public SqliteResearchTrialRegistry Registry(ResearchAdmissionReviews reviews) =>
            new(new(Database, ResearchTrialRegistryOpenMode.OpenOrCreate), reviews);

        // Keep each exact grant tied to the original fixture artifact and exclusive cutoff.
        public ResearchAdmissionReviews Reviews(params FrozenResearchStart[] starts) => new([], starts.Select(start =>
            new ReviewedResearchReplay(start.RequestSha256, ResearchStartIdentity.HashFile(Artifact), "independent synthetic review", Artifact, Cutoff)).ToArray());

        // Give every replacement a distinct execution GUID while retaining one frozen variant and bounded window.
        public FrozenResearchStart Start(string name, string? executionId = null) => new(name, ResearchStartKind.Portfolio,
            ResearchStartIdentity.HashText(name), ResearchStartIdentity.HashText("code"),
            [new("variant", "fixture-family", "synthetic hypothesis", ResearchStartIdentity.HashText("rule"), ["dataset"],
                new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, decimal>(), new Dictionary<string, string>(),
                [new("development", Cutoff.AddMonths(-1), Cutoff, TimeSpan.Zero)], "completed_executions", ["missing evidence"])],
            new Dictionary<string, string[]> { [executionId ?? ResearchStartIdentity.HashText(name)[..32]] = ["variant"] });

        // Delete only this test's owned synthetic artifacts after awaited executions and leases finish.
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
