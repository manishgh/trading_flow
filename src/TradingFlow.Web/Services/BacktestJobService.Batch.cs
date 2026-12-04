using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Web.Services;

public sealed partial class BacktestJobService
{
    internal sealed record BatchBook(BacktestRunConfig Run, AuthorizedRuntimeStrategy[] Strategies,
        DurableFileJobRequest Files, ResearchWorkerAdmission Admission);

    /// <summary>Checks an exact prepared book against the queue's held configuration and authorized runtime strategies.</summary>
    internal async Task<BatchBook> VerifyBatchBookAsync(PersistedJob job, DurableFileJobRequest files,
        ResearchWorkerAdmission admission, PreparedMarketDataRequest prepared, PreparedMarketDataBinding binding,
        CancellationToken token)
    {
        var book = prepared.Books.SingleOrDefault(value => value.BookId == job.Id.ToString("N"))
            ?? throw new InvalidDataException($"The prepared snapshot request does not admit backtest {job.Id:N}.");
        var run = yamlReader.ReadBacktestRun(job.ConfigPath);
        using var scope = WorkflowEvidenceVerificationScope.Open(this, run.Engine);
        files.EnsureContains(ResolveInputs(job.ConfigPath, run, scope));
        var strategies = run.Strategies.Select(path =>
            strategyValidator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest)).ToArray();
        if (strategies.Length == 0 || book.Strategies is null ||
            EvidenceCanonicalJson.ComputeSha256(run with { RunName = job.RunName, Strategies = [] }) !=
                EvidenceCanonicalJson.ComputeSha256(book.Run) ||
            EvidenceCanonicalJson.ComputeSha256(strategies.Select(strategy => strategy.Definition).ToArray()) !=
                EvidenceCanonicalJson.ComputeSha256(book.Strategies))
            throw new InvalidDataException($"The prepared book differs from the admitted configuration or strategies for {job.Id:N}.");

        if (admission.ObservationCutoffUtc is not { } cutoff || prepared.EvaluationCutoffUtc > cutoff || binding.Summary.EndUtc > cutoff)
            throw new InvalidDataException($"The prepared snapshot exceeds the reviewed observation cutoff for {job.Id:N}.");
        if (admission.RetrospectiveWishlist is { } diagnostic)
        {
            if (files.Workflow?.Provenance.UniverseSnapshotId != diagnostic.UniverseSnapshotId)
                throw new InvalidDataException("The retrospective wishlist snapshot differs from the exact admitted membership.");
            await RetrospectiveWishlistPreparation.RequireRequestAsync(diagnostic, job.Id.ToString("N"), files.PreparedMarketData, token);
        }
        return new(run, strategies, files, admission);
    }

    /// <summary>Executes the selected books once, keeping a sibling's computation or artifact failure local to that book.</summary>
    internal async Task<IReadOnlyDictionary<Guid, DurableJobCompletion>> ExecuteBatchAsync(
        IReadOnlyList<DurableBacktestBatchAttempt> attempts, IReadOnlyDictionary<Guid, BatchBook> books,
        PreparedMarketDataHandle prepared, IMultiBookBacktestExecutor executor, CancellationToken token)
    {
        var active = attempts.Select(attempt => DescribeBatchExecution(attempt, books[attempt.Context.Job.Id])).ToArray();
        using var observationBoundary = ResearchObservationBoundary.Enter(active[0].ObservationCutoffUtc);
        var outputs = await executor.ExecuteAsync(active, prepared, token);
        if (outputs.Count != active.Length || active.Any(item => !outputs.ContainsKey(item.Book.BookId)))
            throw new InvalidDataException("Shared replay must return one outcome for every admitted book.");

        var completions = new Dictionary<Guid, DurableJobCompletion>();
        foreach (var attempt in attempts)
        {
            token.ThrowIfCancellationRequested();
            var id = attempt.Context.Job.Id;
            try
            {
                var outcome = outputs[id];
                var result = outcome.Result ?? throw new InvalidDataException(outcome.ErrorMessage ?? $"Replay did not produce a result for {id:N}.");
                var book = books[id];
                RequireBatchResultIdentity(id, book, result, prepared);
                await VerifyStagedBatchResultAsync(id, book.Run, result, AttemptResultPath(book.Run, attempt.Context), attempt.CancellationToken);
                var job = jobs.GetOrAdd(id, _ => MutableBacktestJob.FromPersisted(attempt.Context.Job, JsonOptions));
                job.MarkRunning(attempt.Context.Job.StartedAt ?? DateTimeOffset.UtcNow);
                job.SetPreparedMarketData(result.PreparedMarketData);
                completions.Add(id, await CompleteAttemptAsync(job, book.Run, book.Files, result, attempt.CancellationToken));
            }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                completions.Add(id, FailedBatchBook(attempt, failure));
            }
        }
        return completions;
    }

    /// <summary>Checks the market snapshot and retrospective admission before building a book's monthly publication.</summary>
    private static void RequireBatchResultIdentity(Guid id, BatchBook book, BacktestResult result, PreparedMarketDataHandle prepared)
    {
        var strategyIds = book.Strategies.Select(strategy => strategy.Definition.StrategyId);
        var cohort = book.Files.Workflow?.Cohort?.Symbols ?? book.Run.Tickers;
        if (result.PreparedMarketData is null ||
            EvidenceCanonicalJson.ComputeSha256(result.PreparedMarketData) != EvidenceCanonicalJson.ComputeSha256(prepared.Summary) ||
            result.RunName != book.Run.RunName ||
            result.StartingCapital != book.Run.Portfolio.StartingCapital || result.StrategyResults.Count != book.Strategies.Length ||
            !result.StrategyResults.Select(strategy => strategy.StrategyId).ToHashSet(StringComparer.Ordinal).SetEquals(strategyIds) ||
            result.TickerResults.Any(result => !cohort.Contains(result.Ticker, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Replay result for {id:N} does not match the reviewed run, strategies, cohort, capital or prepared snapshot.");
        using var retrospective = RetrospectiveWishlistExecution.Enter(book.Admission.RetrospectiveWishlist);
        if (retrospective is not null)
        {
            retrospective.RecordVerifiedPreparation(prepared);
            if (result.RetrospectiveWishlist != retrospective.RequireResult(result.PreparedMarketData))
                throw new InvalidDataException($"Replay result for {id:N} lost its verified retrospective wishlist provenance.");
        }
    }

    /// <summary>Confines each staged result to its own token folder and checks the exact prepared manifest before terminal publication.</summary>
    internal static async Task VerifyStagedBatchResultAsync(Guid bookId,
        BacktestRunConfig run, BacktestResult result, string expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var actual = Path.GetFullPath(result.ResultPath);
        if (!actual.Equals(Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Result for book {bookId:N} is outside its lease attempt path.");

        _ = await BacktestResearchPublication.VerifyAsync(actual, token);
        await using var savedResult = File.OpenRead(actual);
        var savedDigest = await SHA256.HashDataAsync(savedResult, token);
        using var digest = SHA256.Create();
        await using var projected = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write);
        var persistedView = BacktestArtifactProjector.Project(result, run.Artifacts) with
        {
            // The common writer stores these large event sequences in sidecar artifacts.
            CandidateDecisionAudit = [],
            ExecutionAudit = []
        };
        await JsonSerializer.SerializeAsync(projected, persistedView, cancellationToken: token);
        await projected.FlushFinalBlockAsync(token);
        if (!savedDigest.AsSpan().SequenceEqual(digest.Hash))
            throw new InvalidDataException($"The returned result for {bookId:N} does not match its saved artifact.");
    }

    /// <summary>Checks the persisted result's selected snapshot independently from its in-memory projection.</summary>
    private static async Task RequireResultSnapshotAsync(string resultPath, string snapshotSha256, CancellationToken token)
    {
        await using var stream = File.OpenRead(resultPath);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        if (!document.RootElement.TryGetProperty(nameof(BacktestResult.PreparedMarketData), out var prepared) ||
            prepared.ValueKind != JsonValueKind.Object ||
            !prepared.TryGetProperty(nameof(PreparedMarketDataSummary.SnapshotSha256), out var digest) ||
            digest.GetString() != snapshotSha256)
            throw new InvalidDataException("The persisted backtest result does not name the reviewed prepared snapshot.");
    }

    /// <summary>Repairs an interrupted cross-store projection from the winning Jobs row without rerunning a completed book.</summary>
    internal async Task<bool> ConfirmBatchPublicationAsync(PersistedJob job, IResearchStartRegistry registry,
        string startId, string snapshotSha256, CancellationToken token)
    {
        if (job.Status is "failed" or "cancelled" or "interrupted")
        {
            await research.RecordResultAsync(job, token);
            var terminalOutcome = await registry.FindExecutionResultAsync(startId, job.Id.ToString("N"), token);
            if (terminalOutcome?.State != job.Status)
                throw new InvalidDataException($"The terminal backtest {job.Id:N} is missing the matching research outcome.");
            return false;
        }
        if (job.Status != "completed") return false;
        var resultPath = markers.Locate(job.ResultReference)
            ?? throw new InvalidDataException($"The completed backtest {job.Id:N} has no result path.");
        if (job.FinishedAt is null || job.LeaseToken is not null)
            throw new InvalidDataException("The selected backtest does not have a fenced completion.");
        await RequireResultSnapshotAsync(resultPath, snapshotSha256, token);
        var publication = await BacktestResearchPublication.VerifyAsync(resultPath, token);
        await DurableJobResultPublication.PublishIfCompletedAsync(job, resultPath, token);
        var outcome = await registry.FindExecutionResultAsync(startId, job.Id.ToString("N"), token);
        if (outcome is null)
        {
            await research.RecordResultAsync(job, token, _ => Task.FromResult<ResearchPublicationEvidence?>(publication));
            outcome = await registry.FindExecutionResultAsync(startId, job.Id.ToString("N"), token);
        }
        if (outcome?.State != "completed" || outcome.ArtifactReference != job.ResultReference ||
            outcome.Publication?.ManifestSha256 != publication.ManifestSha256 || outcome.ArtifactSha256 != ResearchStartIdentity.HashFile(resultPath))
            throw new InvalidDataException($"The fenced completion for {job.Id:N} is missing the matching research outcome or publication manifest.");
        return true;
    }

    /// <summary>Builds a book only from the held captured inputs and its newly issued lease path (using D3 compact intraday audit for research batches).</summary>
    private ReplayBookExecution DescribeBatchExecution(DurableBacktestBatchAttempt attempt, BatchBook book) =>
        new(new(attempt.Context.Job.Id, book.Run, book.Strategies, book.Files.Workflow?.Cohort?.Symbols ?? book.Run.Tickers,
            book.Run.Portfolio, AttemptResultPath(book.Run, attempt.Context), book.Files.PreparedMarketData,
            CompactIntradayAudit: true),
            attempt.CancellationToken, book.Admission.ObservationCutoffUtc, book.Admission.RetrospectiveWishlist);

    /// <summary>Keeps failed execution details with the affected book. The processor separately handles cancellation and expired ownership.</summary>
    private static DurableJobCompletion FailedBatchBook(DurableBacktestBatchAttempt attempt, Exception failure) =>
        new("failed", attempt.Context.LatestSnapshotJson, ErrorMessage: failure.Message);

    /// <summary>Uses the lease token to stage all attempt artifacts before any canonical publication marker can be written.</summary>
    private string AttemptResultPath(BacktestRunConfig run, DurableJobExecutionContext context) => Path.Combine(
        run.ResultsRoot, ".durable-attempts", JobType, context.Job.Id.ToString("N"), context.LeaseToken.ToString("N"), "result.json");

    /// <summary>Builds the existing monthly artifact and durable terminal projection for both execution paths.</summary>
    private async Task<DurableJobCompletion> CompleteAttemptAsync(MutableBacktestJob job, BacktestRunConfig run,
        DurableFileJobRequest request, BacktestResult result, CancellationToken token)
    {
        var monthly = await monthlyResults.WriteAsync(run, result, request.CapturedAtUtc,
            request.Workflow?.Cohort?.CohortName ?? job.RunName, request.Workflow?.Provenance.Strategies, token, request.Workflow?.Cohort);
        var snapshot = job.ToTerminalSnapshot("completed", DateTimeOffset.UtcNow, null, ProjectResultForUi(result), monthly);
        return DurableJobCompletion.Completed(JsonSerializer.Serialize(snapshot, JsonOptions), result.ResultPath);
    }
}
