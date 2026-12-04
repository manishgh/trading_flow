using System.Reflection;
using System.Text.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using TradingFlow.Alpaca;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.V1;
using TradingFlow.Data.Application;
using TradingFlow.Data.Context;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Data.Jobs;
using TradingFlow.Data.Orders;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Jobs;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Finviz;
using TradingFlow.Web.Services;

namespace TradingFlow.SavedPlanChain;

/// <summary>Composes existing installed services without running Web startup, migrations, hosted workers or broker clients.</summary>
public sealed partial class InstalledChainWorkflow : IChainWorkflow
{
    private readonly ChainRoots roots;
    private readonly string codeSha256;
    private readonly IDbContextFactory<TradingFlowDbContext> contexts;
    private readonly SqliteResearchTrialRegistry registry;
    private readonly SqliteApplicationWorkflowRepository events;
    private readonly BacktestPlanService plans;
    private readonly WorkflowRunConfiguration configuration;
    private readonly StrategyIdentityResolver identities;
    private readonly int maximumPendingJobs;
    private ResearchLedger? ledger;
    private ChainWorker? worker;

    /// <summary>Requires existing operator stores and uses only exact installed service implementations.</summary>
    public InstalledChainWorkflow(ChainRoots roots, string codeSha256, bool readOnly = false, string? stagedBin = null)
    {
        this.roots = roots;
        this.codeSha256 = codeSha256;
        ValidateRoots(roots);
        if (stagedBin is not null && !readOnly) throw new InvalidOperationException("Staged release validation is read-only.");
        VerifyAssemblies(stagedBin ?? roots.InstalledBin, codeSha256);
        var paths = new ProjectPaths(roots.RepositoryRoot, roots.DataRoot, roots.CacheRoot);
        foreach (var path in new[] { Path.Combine(roots.DataRoot, "tradingflow.db"), roots.RegistryPath, roots.ReviewsPath,
            paths.EvidenceCatalogPath, Path.Combine(paths.EvidenceRoot, "strategy-authorizations.db") })
            if (!File.Exists(path)) throw new InvalidDataException("Required existing store or review file is missing: " + path);
        if (!Directory.Exists(paths.EvidenceObjectRoot)) throw new InvalidDataException("The existing evidence object root is missing.");
        var options = new DbContextOptionsBuilder<TradingFlowDbContext>().UseSqlite(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(roots.DataRoot, "tradingflow.db"),
                Mode = readOnly ? Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly : Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite }.ToString())
            .AddInterceptors(new SqliteConnectionDurabilityInterceptor()).Options;
        contexts = new PooledDbContextFactory<TradingFlowDbContext>(options);
        events = new SqliteApplicationWorkflowRepository(contexts);
        var jobs = new SqliteJobRepository(contexts);
        var reader = new SimpleYamlReader();
        var artifacts = new StrategyArtifactCatalog(roots.RepositoryRoot, Path.Combine(paths.ConfigsRoot, "strategy-catalog.json"), reader);
        var experiments = new StrategyExperimentArtifactStore(Path.Combine(roots.DataRoot, "strategy-artifacts", "paper-experiments"),
            artifacts, reader, AtomicFileArtifactWriter.Instance);
        var objects = new FileSystemImmutableArtifactStore(new(paths.EvidenceObjectRoot));
        var evidence = new SqliteEvidenceCatalog(new(paths.EvidenceCatalogPath, EvidenceCatalogOpenMode.ReadOnly), objects);
        var promotions = new SqliteStrategyPromotionRegistry(new(Path.Combine(paths.EvidenceRoot, "strategy-authorizations.db"),
            StrategyPromotionRegistryOpenMode.OpenExisting), evidence, evidence, objects, new DenyAllPromotionPrincipalAuthorizer(), experiments);
        var catalog = new ConfigCatalogService(paths, reader, artifacts, experiments, promotions);
        var writer = new RunConfigWriter(paths, reader, AtomicFileArtifactWriter.Instance, artifacts, experiments, promotions);
        var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(roots.RepositoryRoot, "src", "TradingFlow.Web", "appsettings.json"), true)
            .AddJsonFile(Path.Combine(roots.RepositoryRoot, "src", "TradingFlow.Web", "appsettings.Development.json"), true)
            .AddJsonFile(Path.Combine(roots.RepositoryRoot, "src", "TradingFlow.Web", "appsettings.local.json"), true).AddEnvironmentVariables().Build();
        var configuredMaximum = settings["Backtests:MaximumPendingJobs"] ?? Environment.GetEnvironmentVariable("TRADINGFLOW_MAX_PENDING_BACKTESTS");
        maximumPendingJobs = Math.Min(16, Int32.TryParse(configuredMaximum, out var parsedMaximum) && parsedMaximum > 0
            ? parsedMaximum : BacktestJobServiceOptions.Default.MaximumPendingJobs);
        var credentials = new AlpacaCredentialProvider(settings);
        var providers = new ConfiguredDataProviders(() => AlpacaOptions.Create(ProductionProfile.Paper) with {
            KeyId = credentials.KeyId, SecretKey = credentials.SecretKey },
            () => FinvizOptions.CreateDefault() with { AuthToken = Environment.GetEnvironmentVariable("FINVIZ_API_KEY") ?? "" },
            () => Environment.GetEnvironmentVariable("FINBERT_SENTIMENT_URL"));
        configuration = new(catalog, writer, reader, new SqliteOperationalTradingLimitStore(contexts), providers, new(paths, evidence));
        identities = new(catalog);
        registry = new(new(roots.RegistryPath, ResearchTrialRegistryOpenMode.OpenExisting), ReadReviews());
        var limits = new RunQueueLimits(maximumPendingJobs, PaperJobServiceOptions.Default.MaximumPendingJobs);
        var workflow = new RunWorkflowService(jobs, events, identities, configuration, TimeProvider.System, limits, new(registry, jobs, codeSha256));
        plans = new(events, events, workflow, configuration, limits, TimeProvider.System);
    }

    /// <summary>Saves a diagnostic subset through the ordinary plan service. Retries recover its immutable event even after a lost response.</summary>
    public async Task<BacktestPlanResponse> SaveSubsetAsync(long sourceId, SaveRetrospectiveSubsetPlanRequest request, CancellationToken token)
    {
        if (String.IsNullOrWhiteSpace(request.RunName) || request.Subset is null)
            throw new InvalidDataException("A subset save requires its run name and retained roster evidence.");
        _ = await RequirePlanAsync(sourceId, request.SourcePlanSha256, token);
        var name = request.RunName.Trim();
        var subset = request.Subset with { OriginalPlanSha256 = request.SourcePlanSha256 };
        var key = EvidenceCanonicalJson.ComputeSha256(new { sourceId, Name = name, subset });
        using var owner = ChainStateStore.Lock(Path.Combine(roots.DataRoot, "research", "saved-subset-" + key));
        var after = sourceId;
        while (true)
        {
            var records = await events.ListAsync("backtest-plans", after, 4, token);
            if (records.Count == 0) break;
            foreach (var record in records)
            {
                var saved = JsonSerializer.Deserialize<BacktestPlanResponse>(record.PayloadJson, ChainJson.Options)
                    ?? throw new InvalidDataException("A stored plan payload is empty.");
                if (saved.Run.RetrospectiveSubset == subset && saved.Run.RunName == name)
                    return saved with { PlanId = record.EventSequence };
                after = record.EventSequence;
            }
        }
        return await plans.SaveRetrospectiveSubsetAsync(sourceId, request, token);
    }

    /// <summary>Builds a manifest from an existing baseline and eligible saved successors, preserving each plan's cutoff and cohorts without reserving work.</summary>
    public async Task<ChainManifest> DescribeAsync(ChainSeed seed, CancellationToken token)
    {
        if (seed.CodeSha256 != codeSha256 || seed.Roots != roots || seed.Successors.Count == 0)
            throw new InvalidDataException("The seed must identify the loaded deployment, a registered baseline and at least one successor.");
        var selected = new List<ChainPlan>();
        IEnumerable<ChainSeedPlan> pending = seed.Successors;
        if (seed.After is null && seed.Baseline.StartKey is null)
            selected.Add(await RegisteredBaselineAsync(seed, token));
        else
        {
            if (seed.After is not null) _ = seed.After.ReadStatus();
            if (seed.Baseline.BindingSha256 is not null || seed.Baseline.StartId is not null)
                throw new InvalidDataException("An unregistered baseline starts with an ordinary saved plan and retry key.");
            pending = pending.Prepend(seed.Baseline);
        }
        foreach (var successor in pending)
        {
            if (String.IsNullOrWhiteSpace(successor.StartKey) || successor.StartKey.Length > 100 || successor.StartKey != successor.StartKey.Trim())
                throw new InvalidDataException("Every successor needs its predeclared stable retry key of at most 100 characters.");
            var plan = await RequirePlanAsync(successor.PlanId, successor.PlanSha256, token);
            var frozen = ExpectedStart(plan, successor.StartKey);
            RequireDiagnosticReview(plan.PlanId, frozen, successor.ResolveObservationCutoff(seed.ObservationCutoffUtc));
            selected.Add(new(plan.PlanId, successor.PlanSha256, frozen.StartId, EvidenceCanonicalJson.ComputeSha256(frozen),
                successor.ResolveObservationCutoff(seed.ObservationCutoffUtc), Executions(frozen), successor.StartKey));
        }
        var manifest = new ChainManifest(codeSha256, roots, selected, seed.After, seed.Worker);
        ChainTickRunner.ValidateManifest(manifest, new(ChainJson.Hash(manifest)));
        foreach (var plan in selected) _ = await InspectAsync(plan, token);
        return manifest;
    }

    private async Task<ChainPlan> RegisteredBaselineAsync(ChainSeed seed, CancellationToken token)
    {
        var cutoff = seed.Baseline.ResolveObservationCutoff(seed.ObservationCutoffUtc);
        ledger = await registry.ReadLedgerAsync(token);
        var baseline = ledger.Starts.SingleOrDefault(entry => entry.Start.Binding.Request.StartId == seed.Baseline.StartId)
            ?? throw new InvalidDataException("The baseline research start is not registered.");
        var binding = baseline.Start.Binding;
        var hash = EvidenceCanonicalJson.ComputeSha256(binding);
        if (!binding.SavedPlanDiagnostic || binding.DiagnosticReplay || binding.ProtectedObservationStartUtc != cutoff ||
            (seed.Baseline.BindingSha256 is { } expected && expected != hash))
            throw new InvalidDataException("The baseline is not the exact approved research-only diagnostic and cutoff.");
        return new(seed.Baseline.PlanId, seed.Baseline.PlanSha256, binding.Request.StartId,
            EvidenceCanonicalJson.ComputeSha256(binding.Request), cutoff, Executions(binding.Request), BindingSha256: hash);
    }

    /// <summary>Detects a changed live deployment before a tick or a new admission.</summary>
    public Task ValidateEnvironmentAsync(ChainManifest manifest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (manifest.Roots != roots || manifest.CodeSha256 != codeSha256) throw new InvalidDataException("The deployment roots or code hash changed.");
        ValidateRoots(roots);
        VerifyAssemblies(roots.InstalledBin, codeSha256);
        worker = manifest.Worker;
        if (worker is not null)
        {
            GuardedChainWorker.Validate(worker, roots);
            GuardedChainWorker.RequireNoAbandonedStop(roots);
        }
        return Task.CompletedTask;
    }

    /// <summary>Inspects immutable screen or wishlist choices with their saved cohorts; unfreezable wishlist diagnostics fail before admission.</summary>
    public async Task<ChainPlanInspection> InspectAsync(ChainPlan specification, CancellationToken token)
    {
        var plan = await RequirePlanAsync(specification.PlanId, specification.PlanSha256, token);
        ledger ??= await registry.ReadLedgerAsync(token);
        var entry = ledger.Starts.SingleOrDefault(item => item.Start.Binding.Request.StartId == specification.StartId);
        if (specification.StartKey is null && entry is null)
            throw new InvalidDataException("The exact registered baseline is missing.");
        var expected = specification.StartKey is { } key ? ExpectedStart(plan, key) : new FrozenResearchStart(specification.StartId,
            ResearchStartKind.Portfolio, specification.PlanSha256, codeSha256,
            plan.Run.Strategies.Select(strategy => ResearchQueue.WorkflowVariant(strategy, plan.Run, plan.ResearchScreen, plan.ResolvedSettings)).ToArray(),
            // Canonical hashes preserve insertion order. Keep the original registered dictionary, then compare semantic
            // execution membership separately; a Guid sort must never rewrite an existing immutable identity.
            entry!.Start.Binding.Request.Executions);
        if (expected.StartId != specification.StartId || EvidenceCanonicalJson.ComputeSha256(expected) != specification.FrozenRequestSha256)
            throw new InvalidDataException("The full saved-plan execution identity differs from its manifest.");
        if (expected.Variants.Any(variant => variant.Partitions.Any(partition => partition.EndUtc > specification.ObservationCutoffUtc)))
            throw new InvalidDataException($"Saved plan {plan.PlanId} extends beyond its approved exclusive observation cutoff.");
        var review = ReadReviews().SavedPlanDiagnostics?.SingleOrDefault(item => item.PlanSha256 == specification.PlanSha256);
        if (entry is null) RequireDiagnosticReview(plan.PlanId, expected, specification.ObservationCutoffUtc);
        var binding = entry?.Start.Binding;
        if (binding is not null && (!binding.SavedPlanDiagnostic || binding.DiagnosticReplay ||
            EvidenceCanonicalJson.ComputeSha256(binding.Request) != specification.FrozenRequestSha256))
            throw new InvalidDataException("The registered start is not this exact research-only diagnostic request.");
        if (binding is { RetrospectiveWishlist: false })
            ChainAdmissionPreflight.RequireFrozenInputs(plan.PlanId, expected.Variants.Select(variant => variant.DatasetEvidenceFrozen).ToArray());
        var ids = specification.Executions.Select(item => item.JobId).ToArray();
        await using var context = await contexts.CreateDbContextAsync(token);
        var jobs = await context.Jobs.AsNoTracking().Where(job => ids.Contains(job.Id)).Select(job => new {
            job.Id, job.Status, job.JobType, job.RunName, job.ConfigPath, job.RequestJson, job.CreatedAt, job.LeaseExpiresAtUtc }).ToArrayAsync(token);
        var frozenJobs = await ReadFrozenJobsAsync(specification.StartId, token);
        if (worker is not null && frozenJobs.Any(job => !DurableFileJobRequest.Deserialize(job.RequestJson).GuardedWorkerRequired))
            throw new InvalidDataException("An existing frozen job is not restricted to the guarded explicit-ID worker.");
        foreach (var job in jobs)
        {
            var frozen = frozenJobs.SingleOrDefault(item => item.Id == job.Id);
            if (frozen is null || frozen.JobType != "backtest" || job.JobType != frozen.JobType || job.RunName != frozen.RunName ||
                job.ConfigPath != frozen.ConfigPath || job.RequestJson != frozen.RequestJson || job.CreatedAt != frozen.CreatedAt)
                throw new InvalidDataException("An operational job differs from its exact registered enqueue payload.");
        }
        var outcomes = entry?.Executions.GroupBy(item => item.ExecutionId).Select(group => group.Last())
            .Select(item => new ChainJobStatus(Guid.ParseExact(item.ExecutionId, "N"), item.State)).ToArray() ?? [];
        return new(EvidenceCanonicalJson.ComputeSha256(plan), specification.StartId, EvidenceCanonicalJson.ComputeSha256(expected), codeSha256,
            binding?.ProtectedObservationStartUtc ?? review?.ObservationCutoffUtc
                ?? throw new InvalidDataException("The diagnostic observation cutoff is missing."), Executions(expected),
            jobs.Select(job => new ChainJobStatus(job.Id, job.Status, job.LeaseExpiresAtUtc)).ToArray(), entry?.Start.State.ToString(),
            binding is null ? null : EvidenceCanonicalJson.ComputeSha256(binding), outcomes);
    }

    /// <summary>Uses the registry's exact shared policy, including explicit retrospective opt-in; inspection never creates review authority.</summary>
    private void RequireDiagnosticReview(long planId, FrozenResearchStart request, DateTimeOffset cutoff)
    {
        var review = ReadReviews().SavedPlanDiagnostics?.SingleOrDefault(item => item.PlanSha256 == request.RequestSha256);
        if (review is null || review.ObservationCutoffUtc != cutoff)
            throw new InvalidDataException($"Saved plan {planId} lacks its exact deployment-owned diagnostic review and cutoff.");
        if (SavedPlanDiagnosticPolicy.Refusal(request, review, DateTimeOffset.UtcNow) is { } refusal)
            throw new InvalidDataException($"Saved plan {planId}: {refusal}");
    }

    /// <summary>Checks capacity with a count projection only; normal admission still performs the authoritative atomic check.</summary>
    public async Task<bool> HasCapacityAsync(int requiredJobs, CancellationToken token)
    {
        await using var context = await contexts.CreateDbContextAsync(token);
        var active = await context.Jobs.AsNoTracking().CountAsync(job => job.JobType == "backtest" &&
            job.Status != "completed" && job.Status != "failed" && job.Status != "cancelled" && job.Status != "interrupted", token);
        return active + requiredJobs <= maximumPendingJobs;
    }

    /// <summary>Invokes only ordinary saved-plan admission with the manifest's existing retry key and installed build hash.</summary>
    public async Task StartAsync(ChainPlan plan, CancellationToken token)
    {
        await ValidateEnvironmentAsync(new(codeSha256, roots, [], Worker: worker), token);
        if (plan.StartKey is null) throw new InvalidDataException("A baseline cannot be submitted by the chain.");
        try { _ = await plans.StartAsync(plan.PlanId, new("1.0", plan.StartKey, GuardedWorkerRequired: worker is not null), token); }
        finally { ledger = null; }
    }

    /// <summary>Launches only an exact freshly queued registry-owned job under the fixed native memory supervisor.</summary>
    public async Task<int> ExecuteAsync(ChainPlan plan, Guid jobId, CancellationToken token)
    {
        var selectedWorker = worker ?? throw new InvalidDataException("No guarded worker is configured for this manifest.");
        VerifyAssemblies(roots.InstalledBin, codeSha256);
        GuardedChainWorker.Validate(selectedWorker, roots);
        if (!plan.Executions.Any(execution => execution.JobId == jobId))
            throw new InvalidDataException("The worker job is outside this frozen plan.");
        // This stable lock covers every chain sharing an operator data root, including the child lifetime.
        using var exclusive = ChainStateStore.Lock(Path.Combine(roots.DataRoot, "research", "saved-plan-worker"));
        await using var context = await contexts.CreateDbContextAsync(token);
        if (await context.Jobs.AsNoTracking().AnyAsync(job => job.JobType == "backtest" && job.Status == "running", token))
            throw new InvalidDataException("Another backtest is running; the guarded chain will not launch a second worker.");
        var selected = await context.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.Id == jobId, token);
        if (selected is null || selected.JobType != "backtest" || selected.Status != "queued" || selected.StartedAt is not null || selected.AttemptCount != 0 ||
            !DurableFileJobRequest.Deserialize(selected.RequestJson).GuardedWorkerRequired)
            throw new InvalidDataException("The exact worker job is not freshly queued.");
        _ = await InspectAsync(plan, token);
        try { return await GuardedChainWorker.RunAsync(selectedWorker, roots, codeSha256, plan, jobId, token); }
        finally { ledger = null; }
    }

    /// <summary>Uses the shared worker lock and starts a distinct guarded attempt only for the exact lost queue ownership.</summary>
    public async Task<int> ExecuteRetryAsync(ChainPlan plan, GuardedBacktestRetryAuthorization authorization, CancellationToken token)
    {
        var selectedWorker = worker ?? throw new InvalidDataException("This manifest does not authorize guarded workers.");
        VerifyAssemblies(roots.InstalledBin, codeSha256);
        authorization.RequireIdentity(authorization.JobId, codeSha256);
        if (plan.Executions.All(execution => execution.JobId != authorization.JobId))
            throw new InvalidDataException("The selected retry job is outside this frozen plan.");
        using var exclusive = ChainStateStore.Lock(Path.Combine(roots.DataRoot, "research", "saved-plan-worker"));
        await using var context = await contexts.CreateDbContextAsync(token);
        var selected = await context.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.Id == authorization.JobId, token);
        var priorPid = GuardedBacktestRetryChecks.RequireExpiredJob(authorization, selected, DateTimeOffset.UtcNow);
        if (await context.Jobs.AsNoTracking().AnyAsync(job => job.Id != authorization.JobId &&
            job.JobType == "backtest" && (job.Status == "running" || job.Status == "cancelling"), token))
            throw new InvalidDataException("Another backtest is running or cancelling. The guard cannot start a second worker.");
        GuardedChainWorker.RequirePriorEvidence(selectedWorker, roots, plan, authorization, priorPid);
        try
        {
            return await GuardedChainWorker.RunAsync(selectedWorker, roots, codeSha256, plan, authorization.JobId, token,
                new GuardedBacktestRetryIntent(authorization, selected!), new GuardedBacktestRetryLaunchJournal(events).ApproveAsync);
        }
        finally { ledger = null; }
    }

    /// <summary>Reconstructs the installed saved-plan service's deterministic identity solely to verify the manifest's complete matrix.</summary>
    private FrozenResearchStart ExpectedStart(BacktestPlanResponse plan, string startKey)
    {
        var variants = plan.Run.Strategies.Select(strategy => ResearchQueue.WorkflowVariant(strategy, plan.Run, plan.ResearchScreen, plan.ResolvedSettings)).ToArray();
        var executions = new Dictionary<string, string[]>();
        foreach (var cohort in plan.Cohorts)
        foreach (var (strategy, index) in plan.Run.Strategies.Select((strategy, index) => (strategy, index)))
        {
            var executionKey = ResearchStartIdentity.HashText(JsonSerializer.Serialize(new { id = plan.PlanId, start = startKey, cohort = cohort.Name, strategy },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            executions.Add(ResearchQueue.WorkflowJobId(executionKey).ToString("N"), [variants[index].VariantKey]);
        }
        return new(ResearchStartIdentity.StartId("saved-plan", $"{plan.PlanId}:{startKey}"), ResearchStartKind.Portfolio,
            EvidenceCanonicalJson.ComputeSha256(plan), codeSha256, variants, executions);
    }

    /// <summary>Reads an existing exact saved object; neither creates nor edits plans.</summary>
    private async Task<BacktestPlanResponse> RequirePlanAsync(long id, string hash, CancellationToken token)
    {
        var plan = await plans.GetAsync(id, token) ?? throw new InvalidDataException("Saved plan is missing: " + id);
        if (EvidenceCanonicalJson.ComputeSha256(plan) != hash) throw new InvalidDataException("The saved plan hash changed: " + id);
        return plan;
    }

    /// <summary>Loads only the explicit deployment review file; approval is never supplied by a plan or generated by this tool.</summary>
    private ResearchAdmissionReviews ReadReviews() => EvidenceCanonicalJson.Deserialize<ResearchAdmissionReviews>(File.ReadAllBytes(roots.ReviewsPath));

    /// <summary>Reads and verifies only this start's frozen enqueue payloads without invoking registry initialization or migrations.</summary>
    private async Task<IReadOnlyList<TradingFlow.Domain.Jobs.PersistedJob>> ReadFrozenJobsAsync(string startId, CancellationToken token)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {
            DataSource = roots.RegistryPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT canonical_json, sha256 FROM research_queue_jobs WHERE start_id=$id;";
        command.Parameters.AddWithValue("$id", startId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<TradingFlow.Domain.Jobs.PersistedJob>();
        while (await reader.ReadAsync(token))
        {
            var json = reader.GetString(0);
            var job = EvidenceCanonicalJson.Deserialize<TradingFlow.Domain.Jobs.PersistedJob>(Encoding.UTF8.GetBytes(json));
            if (EvidenceCanonicalJson.ComputeSha256(job) != reader.GetString(1) ||
                Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(job)) != json)
                throw new InvalidDataException("A frozen enqueue payload changed.");
            result.Add(job);
        }
        return result;
    }

    /// <summary>Normalizes the entire frozen execution mapping for portable chain comparison.</summary>
    private static ChainExecution[] Executions(FrozenResearchStart request) => request.Executions.OrderBy(item => item.Key, StringComparer.Ordinal)
        .Select(item => new ChainExecution(Guid.ParseExact(item.Key, "N"), item.Value)).ToArray();

    /// <summary>Rejects implicit roots and missing operator directories rather than creating a new runtime tree.</summary>
    private static void ValidateRoots(ChainRoots roots)
    {
        foreach (var path in new[] { roots.InstalledBin, roots.RepositoryRoot, roots.DataRoot, roots.CacheRoot, roots.RegistryPath, roots.ReviewsPath })
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Every deployment root must be an explicit absolute path.");
        foreach (var path in new[] { roots.InstalledBin, roots.RepositoryRoot, roots.DataRoot, roots.CacheRoot })
            if (!Directory.Exists(path)) throw new InvalidDataException("A required operator directory is missing: " + path);
    }

    /// <summary>Checks both loaded and live deployed bytes, including every deployed managed dependency, before any mutation.</summary>
    private static void VerifyAssemblies(string installedBin, string expectedCode)
    {
        var assemblies = new[] { typeof(BacktestRunner).Assembly, typeof(SimpleYamlReader).Assembly, typeof(ResearchTrialDefinition).Assembly,
            typeof(EvidenceCatalogMarketDataProvider).Assembly, typeof(AlpacaMarketDataProvider).Assembly,
            typeof(WorkflowRunConfiguration).Assembly, typeof(RunWorkflowService).Assembly };
        var loaded = ResearchFileStart.EngineCodeSha256(typeof(WorkflowRunConfiguration).Assembly, typeof(RunWorkflowService).Assembly);
        var deployed = EvidenceCanonicalJson.ComputeSha256(assemblies.Distinct().OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal)
            .Select(assembly => new { Name = assembly.GetName().Name, Sha256 = ResearchStartIdentity.HashFile(
                Path.Combine(installedBin, Path.GetFileName(assembly.Location))) }).ToArray());
        if (loaded != expectedCode || deployed != expectedCode) throw new InvalidDataException("The loaded or live deployed TradingFlow build differs from the manifest.");
        foreach (var deployedFile in Directory.EnumerateFiles(installedBin, "*.dll"))
        {
            var copy = Path.Combine(AppContext.BaseDirectory, Path.GetFileName(deployedFile));
            if (!File.Exists(copy) || ResearchStartIdentity.HashFile(copy) != ResearchStartIdentity.HashFile(deployedFile))
                throw new InvalidDataException("A loaded dependency copy differs from the installed deployment: " + Path.GetFileName(deployedFile));
        }
        var native = Path.Combine(installedBin, "runtimes", "win-x64", "native", "e_sqlite3.dll");
        var nativeCopies = new[] { "e_sqlite3.dll", Path.Combine("runtimes", "win-x64", "native", "e_sqlite3.dll") }
            .Select(relative => Path.Combine(AppContext.BaseDirectory, relative)).Where(File.Exists).ToArray();
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 ||
            !File.Exists(native) || nativeCopies.Length == 0 || nativeCopies.Any(copy => ResearchStartIdentity.HashFile(native) != ResearchStartIdentity.HashFile(copy)))
            throw new InvalidDataException("The native SQLite dependency differs from the installed Windows x64 deployment.");
    }
}
