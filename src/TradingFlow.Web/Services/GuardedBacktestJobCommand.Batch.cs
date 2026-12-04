using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Web.Services;

internal static partial class GuardedBacktestJobCommand
{
    /// <summary>Validates an exact saved-queue batch and its retained prepared selection before making any claim.</summary>
    internal static async Task<int> RunBatchAsync(IServiceProvider services, Selection selection, CancellationToken token)
    {
        var path = selection.BatchPath ?? throw new ArgumentException("The batch needs a manifest path.", nameof(selection));
        var digest = selection.BatchSha256 ?? throw new ArgumentException("The batch needs a manifest digest.", nameof(selection));
        var paths = services.GetRequiredService<ProjectPaths>();
        RequireNoBatchStop(paths);
        using var manifestFile = File.OpenRead(path);
        var manifest = ReadBatchManifest(manifestFile, digest);
        var launchJournal = new GuardedBacktestRetryLaunchJournal(services.GetRequiredService<IApplicationEventRepository>());
        await launchJournal.RequireAuthorizedBatchLaunchAsync(path, digest, Environment.ProcessId, token);
        var research = services.GetRequiredService<ResearchQueue>();
        manifest.RequireIdentity(research.CodeSha256);
        var repository = services.GetRequiredService<IDurableJobRepository>();
        var registry = services.GetRequiredService<IResearchStartRegistry>();
        var handler = services.GetRequiredService<BacktestJobService>();
        var options = services.GetRequiredService<IReadOnlyDictionary<string, DurableJobWorkerOptions>>()[handler.JobType];
        if (manifest.Books.Count > options.MaximumPendingJobs)
            throw new InvalidDataException("The manifest names more books than the guarded backtest queue allows.");
        var bindings = services.GetRequiredService<IPreparedMarketDataBindingStore>();
        var executor = manifest.Books.Any(book => !book.ReconcileCompleted)
            ? services.GetService<IMultiBookBacktestExecutor>() ??
                throw new InvalidOperationException("The shared replay executor is not installed. No backtest jobs were claimed.")
            : null;

        var starts = (await registry.ReadLedgerAsync(token)).Starts.ToDictionary(item => item.Start.Binding.Request.StartId, StringComparer.Ordinal);
        var books = new Dictionary<Guid, BacktestJobService.BatchBook>();
        var claims = new List<GuardedBacktestClaim>();
        var inputLeases = new List<DurableFileReadLease>();
        PreparedMarketDataRequestReference? preparedReference = null;
        PreparedMarketDataBinding? commonBinding = null;
        PreparedMarketDataRequest? prepared = null;
        try
        {
            foreach (var book in manifest.Books)
            {
                RequireBatchStart(book, starts, research.CodeSha256);
                var job = await repository.GetJobAsync(book.JobId, token);
                if (job?.JobType != handler.JobType)
                    throw new InvalidDataException($"Book {book.JobId:N} does not identify a durable backtest.");
                var admission = await research.VerifyWorkerAdmissionAsync(job, token);
                var files = DurableFileJobRequest.Deserialize(job.RequestJson);
                if (!files.GuardedWorkerRequired || files.PreparedMarketData is not { } reference)
                    throw new InvalidDataException($"Book {book.JobId:N} is missing guarded admission or prepared candle inputs.");
                inputLeases.Add(files.AcquireVerifiedReadLease());
                if (preparedReference is null)
                {
                    preparedReference = reference;
                    files.EnsureContains([reference.Path]);
                    prepared = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, token);
                    commonBinding = await bindings.GetAsync(prepared.ComparisonId, token);
                    if (commonBinding is null || commonBinding.SnapshotSha256 != manifest.SnapshotSha256 ||
                        !commonBinding.RequestSha256.Equals(reference.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The authoritative candle journal lacks the reviewed prepared snapshot for this batch.");
                }
                else if (reference != preparedReference)
                {
                    throw new InvalidDataException("All books in a guarded replay batch must use the same reviewed prepared request.");
                }

                books.Add(book.JobId, await handler.VerifyBatchBookAsync(job, files, admission, prepared!, commonBinding!, token));
                if (book.ReconcileCompleted)
                {
                    if (book.Retry is not null || job.Status != "completed" ||
                        !await handler.ConfirmBatchPublicationAsync(job, registry, book.StartId, manifest.SnapshotSha256, token))
                        throw new InvalidDataException($"Book {book.JobId:N} has no matching fenced result to reconcile.");
                    continue;
                }
                if (job.Status == "completed")
                    throw new InvalidDataException($"Book {book.JobId:N} completed after this launch was prepared. Review the existing publication before signing a new batch.");
                if (book.Retry is not null)
                    await RequireBatchRetryAsync(services, manifest, book, job, files, admission, prepared!, commonBinding!, path, digest, token);
                else if (job.Status != "queued" || job.AttemptCount != 0)
                    throw new InvalidDataException($"Backtest {book.JobId:N} needs explicit authorization for its expired lease.");
                claims.Add(new(job.Id, job.RequestJson, book.Retry?.Authorization.PriorLease));
            }
            RequireCompatibleBatch(books.Values, commonBinding!);
            RequireNoBatchStop(paths);
            if (claims.Count > 0)
            {
                var processor = new DurableJobProcessor(repository, services.GetRequiredService<TimeProvider>());
                var activeExecutor = executor ??
                    throw new InvalidOperationException("The shared replay executor is not installed. No backtest jobs were claimed.");
                using var observationBoundary = ResearchObservationBoundary.Enter(books.Values.First().Admission.ObservationCutoffUtc);
                var preparation = services.GetService<PreparedMarketDataService>() ??
                    new PreparedMarketDataService(services.GetRequiredService<ConfiguredDataProviders>());
                using var market = await preparation.OpenCommittedAsync(preparedReference!, commonBinding!, token);
                RequireNoBatchStop(paths);
                var owner = $"{Environment.MachineName}:{Environment.ProcessId}:guarded-backtest";
                var claimed = await processor.ProcessSelectedBacktestBatchAsync(claims, owner, handler, options,
                    (attempts, stop) => handler.ExecuteBatchAsync(attempts, books, market, activeExecutor, stop), token);
                if (!claimed)
                    throw new InvalidOperationException("The guarded batch was not claimed because a selected lease changed or another backtest has ownership.");
            }

            return await ConfirmBatchPublicationsAsync(manifest, repository, registry, handler, token);
        }
        finally
        {
            foreach (var lease in inputLeases) lease.Dispose();
        }
    }

    /// <summary>Repairs every terminal projection independently and reports success only after all durable outcomes exist.</summary>
    private static async Task<int> ConfirmBatchPublicationsAsync(GuardedBacktestBatchManifest manifest, IDurableJobRepository repository,
        IResearchStartRegistry registry, BacktestJobService handler, CancellationToken token)
    {
        var allPublished = true;
        var errors = new List<Exception>();
        foreach (var book in manifest.Books.Where(book => !book.ReconcileCompleted))
        {
            try
            {
                var terminal = await repository.GetJobAsync(book.JobId, token)
                    ?? throw new InvalidDataException($"The guarded backtest {book.JobId:N} disappeared.");
                allPublished &= await handler.ConfirmBatchPublicationAsync(terminal, registry, book.StartId, manifest.SnapshotSha256, token);
            }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                errors.Add(failure);
            }
        }
        if (errors.Count > 0) throw new AggregateException("The guarded batch has unresolved terminal publications.", errors);
        return allPublished ? 0 : 1;
    }

    /// <summary>Verifies exact native manifest bytes before trusting the saved starts and operator decisions.</summary>
    private static GuardedBacktestBatchManifest ReadBatchManifest(FileStream file, string sha256)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(file)) != sha256)
            throw new InvalidDataException("The guarded batch manifest differs from the native launch arguments.");
        file.Position = 0;
        using var document = JsonDocument.Parse(file);
        var root = document.RootElement;
        var manifest = root.TryGetProperty("batch", out var batch) ? batch : root;
        return manifest.Deserialize<GuardedBacktestBatchManifest>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The guarded batch manifest is empty.");
    }

    /// <summary>Refuses an unacknowledged supervisor memory stop before reading or claiming a batch.</summary>
    private static void RequireNoBatchStop(ProjectPaths paths)
    {
        var latch = Path.Combine(paths.DataRoot, "research", "worker-memory.stop.json");
        try
        {
            using var retainedStop = File.Open(latch, FileMode.Open, FileAccess.Read, FileShare.None);
            throw new InvalidDataException($"The research memory stop latch exists at '{latch}'. Review and retain it before another guarded run.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException failure) when ((failure.HResult & 0xffff) is 32 or 33)
        {
            // The native guard holds its live sentinel open until the supervised child exits.
        }
    }

    /// <summary>Binds each book to its own frozen start membership and the saved-queue code identity.</summary>
    private static void RequireBatchStart(GuardedBacktestBatchBook book, IReadOnlyDictionary<string, ResearchLedgerStart> starts, string codeSha256)
    {
        if (!starts.TryGetValue(book.StartId, out var entry) ||
            entry.Start.Binding.Request is not { } request || request.CodeSha256 != codeSha256 ||
            EvidenceCanonicalJson.ComputeSha256(request) != book.FrozenRequestSha256 ||
            !request.Executions.ContainsKey(book.JobId.ToString("N")))
            throw new InvalidDataException($"Book {book.JobId:N} does not belong to the exact saved research start in the batch manifest.");
    }

    /// <summary>Uses the unchanged single-job retry input policy plus authorization for this batch's exact native invocation.</summary>
    private static async Task RequireBatchRetryAsync(IServiceProvider services, GuardedBacktestBatchManifest manifest,
        GuardedBacktestBatchBook book, PersistedJob job, DurableFileJobRequest files, ResearchWorkerAdmission admission,
        PreparedMarketDataRequest prepared, PreparedMarketDataBinding binding, string path, string digest, CancellationToken token)
    {
        var retry = book.Retry!;
        retry.Authorization.RequireIdentity(job.Id, manifest.CodeSha256);
        if (retry.Authorization.CandleSnapshotSha256 != manifest.SnapshotSha256)
            throw new InvalidDataException("The batch does not use this retry authorization's reviewed candle snapshot.");
        var journal = new GuardedBacktestRetryLaunchJournal(services.GetRequiredService<IApplicationEventRepository>());
        await journal.RequireAuthorizedBatchWorkerAsync(retry.Authorization, path, digest, Environment.ProcessId, token);
        GuardedBacktestRetryChecks.RequireExpiredJob(retry.Authorization, job, DateTimeOffset.UtcNow);
        if (EvidenceCanonicalJson.ComputeSha256(retry.PreviousJob) != EvidenceCanonicalJson.ComputeSha256(job))
            throw new InvalidDataException("The durable job changed after the guarded batch retry intent was recorded.");
        GuardedBacktestRetryChecks.RequirePreparedBook(job, files, admission, prepared, binding,
            services.GetRequiredService<SimpleYamlReader>(), services.GetRequiredService<StrategyArtifactCatalog>());
    }

    /// <summary>Allows different admitted starts only if their reviewed books share the exchange clock, cutoff, feed and adjustment basis.</summary>
    private static void RequireCompatibleBatch(IReadOnlyCollection<BacktestJobService.BatchBook> books, PreparedMarketDataBinding binding)
    {
        var common = books.First();
        var provider = common.Run.Provider;
        var feed = common.Run.Providers.Alpaca.DataFeed;
        var zone = common.Strategies[0].Definition.Session.ExchangeTimezone;
        if (binding.Summary.DataFeeds.Count != 1 || binding.Summary.PriceAdjustments.Count != 1 ||
            books.Any(book => book.Admission.ObservationCutoffUtc != common.Admission.ObservationCutoffUtc ||
                !book.Run.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase) ||
                !book.Run.Providers.Alpaca.DataFeed.Equals(feed, StringComparison.OrdinalIgnoreCase) ||
                book.Strategies.Any(strategy => strategy.Definition.Session.ExchangeTimezone != zone)))
            throw new InvalidDataException("A guarded batch requires one exchange timezone, reviewed cutoff, feed and price adjustment basis.");
    }
}
