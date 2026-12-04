using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Contracts.V1;
using TradingFlow.SavedPlanChain;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Jobs;

return await RunAsync(args);

/// <summary>Runs one explicit initialization or tick; complete/stopped have distinct scheduler-friendly exit codes.</summary>
static async Task<int> RunAsync(string[] arguments)
{
    var staged = arguments.Length == 4 && arguments[0] == "init-staged";
    var guard = arguments.Length == 2 && arguments[0] == "switch-check";
    var subset = arguments.Length == 2 && arguments[0] == "save-subset";
    var retry = arguments.Length == 3 && arguments[0] == "retry";
    var batch = arguments.Length == 3 && arguments[0] == "batch";
    if (!staged && !guard && !subset && !retry && !batch && (arguments.Length != 3 || arguments[0] != "init") && (arguments.Length != 2 || arguments[0] != "tick"))
    {
        Console.Error.WriteLine("Usage: TradingFlow.SavedPlanChain save-subset <request.json> | init <seed.json> <chain.json> | init-staged <seed.json> <chain.json> <release-bin> | tick <chain.json> | retry <chain.json> <authorization.json> | batch <chain.json> <selection.json>");
        return 64;
    }
    try
    {
        if (subset)
        {
            var input = ChainStateStore.Read<SubsetSaveInput>(Path.GetFullPath(arguments[1]));
            var workflow = new InstalledChainWorkflow(input.Roots, input.CodeSha256);
            var saved = await workflow.SaveSubsetAsync(input.SourcePlanId, input.Request, default);
            Console.WriteLine(JsonSerializer.Serialize(new { saved.PlanId, planSha256 = EvidenceCanonicalJson.ComputeSha256(saved),
                saved.ExecutionCount, cohortSizes = saved.Cohorts.Select(item => item.Symbols.Count) }, ChainJson.Options));
            return 0;
        }
        if (guard)
        {
            var manifest = ChainStateStore.Read<ChainManifest>(Path.GetFullPath(arguments[1]));
            if (manifest.After is null) throw new InvalidDataException("Worker switching requires a pinned predecessor.");
            if (manifest.After.ReadStatus() != "complete") { Console.WriteLine("Waiting for swing publications."); return 11; }
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = Path.Combine(manifest.Roots.DataRoot, "tradingflow.db"),
                Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await db.OpenAsync();
            var prior = ChainStateStore.Read<ChainManifest>(manifest.After.ManifestPath);
            var receipt = ChainStateStore.Read<ChainState>(manifest.After.ManifestPath + ".state.json");
            var registry = new SqliteResearchTrialRegistry(new(prior.Roots.RegistryPath, ResearchTrialRegistryOpenMode.OpenExisting), ResearchAdmissionReviews.Empty);
            var ledger = await registry.ReadLedgerAsync(default);
            foreach (var plan in prior.Plans)
            {
                var start = ledger.Starts.SingleOrDefault(entry => entry.Start.Binding.Request.StartId == plan.StartId);
                if (start?.Start.State != ResearchStartState.Admitted ||
                    EvidenceCanonicalJson.ComputeSha256(start.Start.Binding) != receipt.Bindings![plan.StartId] ||
                    EvidenceCanonicalJson.ComputeSha256(start.Start.Binding.Request) != plan.FrozenRequestSha256)
                    throw new InvalidDataException($"Predecessor {plan.PlanId} lost its exact admission binding.");
                var outcomes = start.Executions.GroupBy(item => item.ExecutionId).ToDictionary(group => group.Key, group => group.Last());
                using var jobs = db.CreateCommand();
                foreach (var execution in plan.Executions)
                {
                    if (!outcomes.TryGetValue(execution.JobId.ToString("N"), out var published) || published.State != "completed" ||
                        published.ArtifactSha256 is null || published.Publication?.ManifestSha256 is null)
                        throw new InvalidDataException($"Predecessor {plan.PlanId} lost its published execution evidence.");
                    jobs.Parameters.AddWithValue("$j" + jobs.Parameters.Count, execution.JobId);
                }
                var names = jobs.Parameters.Cast<SqliteParameter>().Select(p => p.ParameterName);
                jobs.CommandText = $"SELECT COUNT(*) FROM Jobs WHERE Id IN ({String.Join(",", names)}) AND JobType='backtest' AND Status='completed'";
                if (Convert.ToInt64(await jobs.ExecuteScalarAsync()) != plan.Executions.Count)
                    throw new InvalidDataException($"Predecessor {plan.PlanId} lost a completed durable job.");
            }
            using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Status IS NULL OR Status NOT IN ('completed','cancelled','failed','interrupted')";
            if (Convert.ToInt64(await count.ExecuteScalarAsync()) != 0) { Console.WriteLine("Waiting for the durable job queue to drain."); return 11; }
            Console.WriteLine("All predecessor results published and the durable job queue is idle.");
            return 0;
        }
        if (arguments[0] == "init" || staged)
        {
            var seed = ChainStateStore.Read<ChainSeed>(Path.GetFullPath(arguments[1]));
            var output = Path.GetFullPath(arguments[2]);
            using var exclusive = ChainStateStore.Lock(output);
            if (File.Exists(output)) throw new InvalidDataException("The immutable chain manifest already exists and will not be overwritten.");
            if (staged && seed.After is null) throw new InvalidDataException("Only a deferred chain can be initialized against a staged release.");
            var workflow = new InstalledChainWorkflow(seed.Roots, seed.CodeSha256, readOnly: true, stagedBin: staged ? Path.GetFullPath(arguments[3]) : null);
            var manifest = await workflow.DescribeAsync(seed, default);
            ChainStateStore.Create(output, manifest);
            Console.WriteLine(JsonSerializer.Serialize(new { outcome = "initialized", manifest = output, manifestSha256 = ChainJson.Hash(manifest) }, ChainJson.Options));
            return 0;
        }
        var path = Path.GetFullPath(arguments[1]);
        using var owner = ChainStateStore.Lock(path);
        var specification = ChainStateStore.Read<ChainManifest>(path);
        var statePath = path + ".state.json";
        var state = File.Exists(statePath) ? ChainStateStore.Read<ChainState>(statePath) : new(ChainJson.Hash(specification));
        if (state.ManifestSha256 != ChainJson.Hash(specification)) throw new InvalidDataException("The persisted state belongs to another manifest.");
        if (batch)
        {
            if (!File.Exists(statePath))
                throw new InvalidDataException("An exact existing chain state is required for a guarded replay batch.");
            var selection = ChainStateStore.Read<ChainBatchSelection>(Path.GetFullPath(arguments[2]));
            var workflow = new InstalledChainWorkflow(specification.Roots, specification.CodeSha256);
            var executed = await new ChainTickRunner(workflow).BatchAsync(specification, state, selection);
            ChainStateStore.Save(path, executed.State);
            Console.WriteLine(JsonSerializer.Serialize(executed, ChainJson.Options));
            return executed.Outcome == "stopped" ? 20 : 0;
        }
        if (retry)
        {
            if (!File.Exists(statePath)) throw new InvalidDataException("An exact existing chain state is required for manual retry.");
            var authorization = ChainStateStore.Read<GuardedBacktestRetryAuthorization>(Path.GetFullPath(arguments[2]));
            var workflow = new InstalledChainWorkflow(specification.Roots, specification.CodeSha256);
            var retried = await new ChainTickRunner(workflow).RetryAsync(specification, state, authorization);
            ChainStateStore.Save(path, retried.State);
            Console.WriteLine(JsonSerializer.Serialize(retried, ChainJson.Options));
            return retried.Outcome == "stopped" ? 20 : 0;
        }
        if (state.Status is "complete" or "stopped")
        {
            Console.WriteLine(JsonSerializer.Serialize(state, ChainJson.Options));
            return state.Status == "complete" ? 10 : 20;
        }
        // Persist the manifest association before the first admission; keys already live in the immutable manifest.
        ChainStateStore.Save(path, state);
        ChainTickResult result;
        try
        {
            var workflow = new InstalledChainWorkflow(specification.Roots, specification.CodeSha256);
            result = await new ChainTickRunner(workflow).TickAsync(specification, state);
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            result = new(state with { Status = "stopped", Detail = exception.Message }, Outcome: "stopped");
        }
        ChainStateStore.Save(path, result.State);
        Console.WriteLine(JsonSerializer.Serialize(result, ChainJson.Options));
        return result.Outcome == "complete" ? 10 : result.Outcome == "stopped" ? 20 : 0;
    }
    catch (Exception exception) when (exception is IOException or SqliteException or TimeoutException or OperationCanceledException)
    {
        Console.Error.WriteLine("Retryable infrastructure or lock condition: " + exception.Message);
        return 75;
    }
    catch (Exception exception) when (exception is InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
    {
        Console.Error.WriteLine(exception.Message);
        return 20;
    }
}

internal sealed record SubsetSaveInput(string CodeSha256, ChainRoots Roots, long SourcePlanId, SaveRetrospectiveSubsetPlanRequest Request);
