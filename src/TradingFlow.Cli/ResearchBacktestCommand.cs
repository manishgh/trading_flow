using System.Text.Json;
using System.Text.Json.Serialization;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Backtesting.Optimization;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Optimization;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Cli;

/// <summary>Validated CLI arguments for direct backtest execution or read-only request preview.</summary>
internal sealed record BacktestCliArguments(string ConfigPath, string? RetryKey, bool PreviewRequest);

/// <summary>Validated CLI arguments for direct strategy optimization execution.</summary>
internal sealed record OptimizeCliArguments(string ConfigPath, string? RetryKey);

/// <summary>Read-only summary of one frozen CLI backtest start for inspection or exact-hash review approval.</summary>
internal sealed record CliBacktestRequestPreview(
    string StartId,
    string RequestSha256,
    ResearchStartKind Kind,
    string CodeSha256,
    IReadOnlyList<CliBacktestVariantPreview> Variants);

/// <summary>Read-only summary of one strategy variant inside a frozen CLI backtest start.</summary>
internal sealed record CliBacktestVariantPreview(
    string StrategyId,
    string RuleSha256,
    bool DatasetEvidenceFrozen,
    IReadOnlyList<string> DatasetIds,
    IReadOnlyList<ResearchPartitionDefinition> Partitions);

internal static partial class ResearchBacktestCommand
{
    private static readonly JsonSerializerOptions PreviewJsonOptions = CreatePreviewJsonOptions();

    /// <summary>Holds the verified input read lease and immutable start shared by CLI preview and execution.</summary>
    private sealed record PreparedCliBacktestRequest(
        string ConfigPath,
        BacktestRunConfig Config,
        AuthorizedRuntimeStrategy[] Strategies,
        FrozenResearchStart Start,
        IDisposable ReadLease) : IDisposable
    {
        public void Dispose() => ReadLease.Dispose();
    }

    /// <summary>
    /// Strictly validates CLI backtest arguments so typos, missing option values, duplicate options, or misplaced flags
    /// throw <see cref="ArgumentException"/> instead of silently running a real backtest.
    /// </summary>
    internal static BacktestCliArguments ParseBacktestArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0)
        {
            throw new ArgumentException(
                "A run config path is required. Usage: TradingFlow.Cli backtest <config-path> [--retry-key <value>] [--preview-request].");
        }

        var index = 0;
        if (args[0].Equals("backtest", StringComparison.OrdinalIgnoreCase) ||
            args[0].Equals("run", StringComparison.OrdinalIgnoreCase))
        {
            index = 1;
            if (args.Length <= 1)
            {
                throw new ArgumentException(
                    $"A run config path is required after '{args[0]}'. Usage: TradingFlow.Cli {args[0]} <config-path> [--retry-key <value>] [--preview-request].");
            }
        }

        var configPath = args[index];
        if (String.IsNullOrWhiteSpace(configPath) || configPath.StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Expected a run config path instead of '{configPath}'. Usage: TradingFlow.Cli backtest <config-path> [--retry-key <value>] [--preview-request].");
        }

        string? retryKey = null;
        var previewRequest = false;
        for (var i = index + 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--preview-request", StringComparison.OrdinalIgnoreCase))
            {
                if (previewRequest)
                    throw new ArgumentException("Option '--preview-request' may be specified at most once.");
                previewRequest = true;
            }
            else if (arg.Equals("--retry-key", StringComparison.OrdinalIgnoreCase))
            {
                if (retryKey is not null)
                    throw new ArgumentException("Option '--retry-key' may be specified at most once.");
                retryKey = ReadRequiredOptionValue(args, ref i, "--retry-key");
            }
            else
            {
                throw new ArgumentException(
                    $"Unrecognized backtest argument '{arg}'. Allowed options: --retry-key <value>, --preview-request.");
            }
        }

        return new(configPath, retryKey, previewRequest);
    }

    /// <summary>
    /// Strictly validates CLI optimize arguments, accepting only a config path and an optional single --retry-key
    /// and explicitly refusing --preview-request or unknown options.
    /// </summary>
    internal static OptimizeCliArguments ParseOptimizeArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length < 2 || !args[0].Equals("optimize", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Optimization config path required. Usage: TradingFlow.Cli optimize <config-path> [--retry-key <value>].");
        }

        var configPath = args[1];
        if (String.IsNullOrWhiteSpace(configPath) || configPath.StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Expected an optimization config path instead of '{configPath}'. Usage: TradingFlow.Cli optimize <config-path> [--retry-key <value>].");
        }

        string? retryKey = null;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--retry-key", StringComparison.OrdinalIgnoreCase))
            {
                if (retryKey is not null)
                    throw new ArgumentException("Option '--retry-key' may be specified at most once.");
                retryKey = ReadRequiredOptionValue(args, ref i, "--retry-key");
            }
            else if (arg.Equals("--preview-request", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Option '--preview-request' is supported only for 'backtest', not 'optimize'.");
            }
            else
            {
                throw new ArgumentException(
                    $"Unrecognized optimize argument '{arg}'. Allowed option: --retry-key <value>.");
            }
        }

        return new(configPath, retryKey);
    }

    /// <summary>Reads the required non-empty non-flag value immediately following a named CLI option.</summary>
    private static string ReadRequiredOptionValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Option '{optionName}' requires a non-empty value.");
        var value = args[++index];
        if (String.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"Option '{optionName}' requires a non-empty value, not '{value}'.");
        return value;
    }

    /// <summary>Builds the exact frozen CLI backtest request without opening the trial registry or reading market bars.</summary>
    internal static async Task<CliBacktestRequestPreview> PreviewRequestAsync(string configPath, string? retryKey,
        SimpleYamlReader reader, StrategyArtifactCatalog artifacts, CancellationToken token)
    {
        using var prepared = await PrepareBacktestRequestAsync(configPath, retryKey, reader, artifacts, token);
        return CreatePreview(prepared.Start);
    }

    /// <summary>Projects a frozen start into the concise operator-facing preview payload.</summary>
    internal static CliBacktestRequestPreview CreatePreview(FrozenResearchStart start) =>
        new(start.StartId, start.RequestSha256, start.Kind, start.CodeSha256,
            start.Variants.Select(variant => new CliBacktestVariantPreview(
                variant.FamilyId, variant.RuleSha256, variant.DatasetEvidenceFrozen, variant.DatasetIds, variant.Partitions)).ToArray());

    /// <summary>Serializes a CLI backtest request preview as indented camelCase JSON.</summary>
    internal static string SerializePreview(CliBacktestRequestPreview preview) =>
        JsonSerializer.Serialize(preview, PreviewJsonOptions);

    /// <summary>Uses the same immutable input graph and exact admission gate as the saved and file-based Web workflows.</summary>
    internal static async Task<BacktestResult> BacktestAsync(string configPath, string? retryKey, SimpleYamlReader reader,
        StrategyArtifactCatalog artifacts, SqliteResearchTrialRegistry registry, CancellationToken token)
    {
        using var prepared = await PrepareBacktestRequestAsync(configPath, retryKey, reader, artifacts, token);
        var config = prepared.Config;
        var strategies = prepared.Strategies;
        var start = prepared.Start;
        var runner = new BacktestRunner(reader, artifacts);
        return await registry.RunDirectAsync(start, "backtest", async (binding, ct) =>
        {
            using var protectedObservations = ResearchObservationBoundary.Enter(binding.Binding.ProtectedObservationStartUtc);
            using var observationInputs = DurableFileJobRequest.Capture(BacktestRunInputFiles.Resolve(prepared.ConfigPath, config)).AcquireVerifiedReadLease();
            var path = Path.Combine(ResultFolder(config.ResultsRoot, start.StartId), "result.json");
            var result = config.Engine.Warmup is null
                ? await runner.RunAsync(prepared.ConfigPath, path, binding.RegisteredAtUtc, ct)
                : await runner.RunResolvedAsync(config, strategies, binding.RegisteredAtUtc, path, ct);
            var publication = await BacktestResearchPublication.VerifyAsync(result.ResultPath, ct, result.ArtifactManifestPath);
            var resultSha = ResearchStartIdentity.HashFile(result.ResultPath);
            return new DirectResearchCompletion<BacktestResult>(result, result.ResultPath, resultSha,
                CanonicalResults(binding, resultSha, publication, result.FinishedAt), publication);
        }, async (prior, ct) =>
        {
            var result = await ReadResultAsync<BacktestResult>(prior, ct);
            var expected = prior.Publication ?? throw new InvalidDataException("This backtest has no recorded publication manifest identity.");
            await BacktestResearchPublication.VerifyAsync(prior.ArtifactReference!, ct, result.ArtifactManifestPath, expected);
            return result;
        }, token);
    }

    /// <summary>Captures verified config/strategy inputs and computes the exact FrozenResearchStart without touching the trial registry.</summary>
    private static async Task<PreparedCliBacktestRequest> PrepareBacktestRequestAsync(string configPath, string? retryKey,
        SimpleYamlReader reader, StrategyArtifactCatalog artifacts, CancellationToken token)
    {
        configPath = Path.GetFullPath(configPath);
        var config = reader.ReadBacktestRun(configPath);
        var files = DurableFileJobRequest.Capture(BacktestRunInputFiles.ResolveForResearchRegistration(configPath, config));
        var held = files.AcquireVerifiedReadLease();
        try
        {
            config = reader.ReadBacktestRun(configPath);
            files.EnsureContains(BacktestRunInputFiles.ResolveForResearchRegistration(configPath, config));
            var validator = new StrategyRunArtifactValidator(reader, artifacts);
            var strategies = config.Strategies.Select(path => validator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest)).ToArray();
            BacktestWarmupResolver.ValidateFrozen(config, strategies.Select(value => value.Definition).ToArray());
            if (BacktestWarmupResolver.NeedsResolution(config, strategies.Select(value => value.Definition).ToArray()))
            {
                config = PreparedMarketDataService.ResolveRun(config, config.TimeWindow.End ?? DateTimeOffset.UtcNow);
                config = await BacktestWarmupResolver.ResolveAsync(config, strategies.Select(value => value.Definition).ToArray(),
                    config.TimeWindow.Start!.Value, config.TimeWindow.End!.Value, ConfiguredDataProviders.FromEnvironment(), token);
            }
            var hash = EvidenceCanonicalJson.ComputeSha256(files.Files);
            if (config.Engine.Warmup is not null)
                hash = EvidenceCanonicalJson.ComputeSha256(new { Files = files.Files, config.TimeWindow, config.Engine.Warmup });
            var start = ResearchFileStart.Portfolio("cli-backtest", retryKey ?? hash, "backtest", hash,
                ResearchFileStart.EngineCodeSha256(typeof(ResearchBacktestCommand).Assembly), config, strategies);
            return new(configPath, config, strategies, start, held);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Configures indented camelCase JSON serialization for CLI request previews.</summary>
    private static JsonSerializerOptions CreatePreviewJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>Freezes every parameter search permutation before the optimizer reads market or simulation data.</summary>
    internal static async Task<OptimizationResult> OptimizeAsync(string configPath, string? retryKey, SimpleYamlReader reader,
        StrategyArtifactCatalog artifacts, SqliteResearchTrialRegistry registry, IProgress<BacktestProgress>? progress,
        IProgress<OptimizationProgress>? optimizationProgress, CancellationToken token)
    {
        configPath = Path.GetFullPath(configPath);
        var options = reader.ReadOptimizationConfig(configPath);
        var config = reader.ReadBacktestRun(options.BacktestConfigPath);
        var files = DurableFileJobRequest.Capture(ResearchFileStart.OptimizationInputs(configPath, config, options, includeObservations: false));
        using var held = files.AcquireVerifiedReadLease();
        options = reader.ReadOptimizationConfig(configPath);
        config = reader.ReadBacktestRun(options.BacktestConfigPath);
        files.EnsureContains(ResearchFileStart.OptimizationInputs(configPath, config, options, includeObservations: false));
        var runner = new BacktestRunner(reader, artifacts);
        var strategy = StrategyDecisionRequestAssembler.CreateBacktestRuntimeStrategy(runner.ReadResearchStrategy(options.BaseStrategyPath), artifacts);
        var hash = EvidenceCanonicalJson.ComputeSha256(files.Files);
        var start = ResearchFileStart.Optimization("cli-optimization", retryKey ?? hash, "optimization", hash,
            ResearchFileStart.EngineCodeSha256(typeof(ResearchBacktestCommand).Assembly), config, options, strategy);
        return await registry.RunDirectAsync(start, "optimization", async (binding, ct) =>
        {
            using var protectedObservations = ResearchObservationBoundary.Enter(binding.Binding.ProtectedObservationStartUtc);
            using var observationInputs = DurableFileJobRequest.Capture(ResearchFileStart.OptimizationInputs(configPath, config, options)).AcquireVerifiedReadLease();
            var folder = ResultFolder(config.ResultsRoot, start.StartId);
            var result = await new StrategyOptimizer(reader, runner).OptimizeAsync(configPath, ct, progress, optimizationProgress,
                folder, binding.RegisteredAtUtc, captureResearchEvidence: true);
            var path = Path.Combine(folder, "summary.json");
            var summary = await OptimizationPublication.ReadRecordedAsync(path, ct);
            return new DirectResearchCompletion<OptimizationResult>(result, path, summary.ManifestSha256,
                CanonicalResults(binding, summary.ManifestSha256, summary, result.FinishedAt), summary);
        }, async (prior, ct) =>
        {
            var result = await ReadResultAsync<OptimizationResult>(prior, ct);
            await OptimizationPublication.VerifyRankedAndUnrankedResultsAsync(result, ct);
            return result;
        }, token);
    }

    /// <summary>Links every frozen direct trial to its own verified publication, including unranked optimization permutations.</summary>
    private static CanonicalResearchResultManifest[] CanonicalResults(ResearchStart start, string resultSha,
        ResearchPublicationEvidence publication, DateTimeOffset finishedAt)
    {
        var outcomes = publication.VariantOutcomes?.ToDictionary(item => item.VariantKey, StringComparer.Ordinal);
        return start.Binding.Trials.Select(trial =>
        {
            var variant = start.Binding.Request.Variants.Single(item => item.VariantKey == trial.VariantKey);
            var outcome = outcomes?[trial.VariantKey];
            var metric = outcome?.Metric ?? "completed_executions";
            if (metric != variant.PrimaryMetric) throw new InvalidDataException("The result metric differs from the frozen research objective.");
            var hashes = outcome is null ? new[] { resultSha, publication.ManifestSha256 } :
                [resultSha, publication.ManifestSha256, outcome.ResultSha256, outcome.ManifestSha256];
            var metrics = new Dictionary<string, decimal> { [metric] = outcome?.Value ?? 1m };
            if (start.Binding.SavedPlanDiagnostic) metrics["research_only_diagnostic"] = 1m;
            return new CanonicalResearchResultManifest(trial.ExperimentId + "-development", trial.ExperimentId, trial.DefinitionSha256,
                start.Binding.Request.StartId, start.Binding.Request.CodeSha256, "development", metric,
                metrics, hashes, finishedAt.ToUniversalTime());
        }).ToArray();
    }

    /// <summary>Retains files from failed or interrupted economic attempts in separate owned directories.</summary>
    private static string ResultFolder(string root, string startId) =>
        Path.Combine(root, "research-starts", startId, Guid.NewGuid().ToString("N"));

    /// <summary>Returns the verified immutable result for an identical CLI retry without reevaluating it.</summary>
    private static async Task<T> ReadResultAsync<T>(ResearchExecutionResult prior, CancellationToken token)
    {
        if (prior.ArtifactReference is null)
            throw new InvalidDataException("The recorded CLI research result has no artifact reference.");
        var bytes = await File.ReadAllBytesAsync(prior.ArtifactReference, token);
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != prior.ArtifactSha256)
            throw new InvalidDataException("The recorded CLI research result failed its saved SHA-256 check.");
        return JsonSerializer.Deserialize<T>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("The recorded CLI research result is empty.");
    }
}
