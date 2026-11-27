using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.SavedPlanChain;

return await RunAsync(args);

/// <summary>Runs one explicit initialization or tick; complete/stopped have distinct scheduler-friendly exit codes.</summary>
static async Task<int> RunAsync(string[] arguments)
{
    if ((arguments.Length != 3 || arguments[0] != "init") && (arguments.Length != 2 || arguments[0] != "tick"))
    {
        Console.Error.WriteLine("Usage: TradingFlow.SavedPlanChain init <seed.json> <chain.json> | tick <chain.json>");
        return 64;
    }
    try
    {
        if (arguments[0] == "init")
        {
            var seed = ChainStateStore.Read<ChainSeed>(Path.GetFullPath(arguments[1]));
            var output = Path.GetFullPath(arguments[2]);
            using var exclusive = ChainStateStore.Lock(output);
            if (File.Exists(output)) throw new InvalidDataException("The immutable chain manifest already exists and will not be overwritten.");
            var workflow = new InstalledChainWorkflow(seed.Roots, seed.CodeSha256, readOnly: true);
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
