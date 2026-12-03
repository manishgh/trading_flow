using System.Text.Json;
using System.Text.Json.Nodes;
using TradingFlow.Alpaca;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;
using TradingFlow.Finviz;

internal static class RawReplayCases
{
    internal static async Task<object[]> RunAsync(string configurationRoot, string slicePath, string catalogPath)
    {
        var bytes = await File.ReadAllBytesAsync(slicePath);
        var slice = JsonSerializer.Deserialize<RawSlice>(bytes) ?? throw new InvalidDataException("Raw fixture is empty.");
        if (RetainedRawSlice.HashFile(slice.OriginalRunPath) != slice.OriginalRunSha256) throw new InvalidDataException("Original saved profile changed.");
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(configurationRoot, catalogPath, reader);
        var original = reader.ReadBacktestRun(slice.OriginalRunPath);
        var results = new List<object>();
        var providers = new ConfiguredDataProviders(() => AlpacaOptions.Create(ProductionProfile.Paper) with { KeyId = "offline-fixture", SecretKey = "offline-fixture" },
            () => FinvizOptions.CreateDefault(), () => null, () => new HttpClient(new RejectNetwork()));
        foreach (var file in SwingFixtures.StrategyFiles)
        {
            var path = Path.Combine(configurationRoot, "configs", "backtest", "strategies", file);
            var artifact = catalog.RequireEnabled(catalog.RequireSourcePath(path));
            var root = Path.Combine(Path.GetTempPath(), "tf-raw-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var name = "raw-" + Array.IndexOf(SwingFixtures.StrategyFiles, file);
            var run = original with
            {
                RunName = name, Tickers = slice.Symbols, Strategies = [path], CachePolicy = "cache_only",
                TimeWindow = original.TimeWindow with { Start = slice.EvaluationStart, End = slice.EvaluationEnd },
                RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
                Engine = original.Engine with { WorkerCount = 1, BoundedCapacity = 64, MaxRetainedReplayBars = 150_000,
                    MaxRetainedCandidates = 5000, MaxStrategyWorkItems = 20, TickerTimeoutSeconds = 120 },
                Validation = original.Validation with { Benchmark = new(false, "SPY"), OutOfSample = original.Validation.OutOfSample with { Enabled = false },
                    WalkForward = original.Validation.WalkForward with { Enabled = false } },
                Artifacts = new("full")
            };
            var reads = new System.Collections.Concurrent.ConcurrentDictionary<string, object>(StringComparer.Ordinal);
            var logicalRoot = Path.Combine(configurationRoot, ".tmp", "canonical-raw-logical", name);
            var logical = run with { RawRoot = Path.Combine(logicalRoot, "raw"), NormalizedRoot = Path.Combine(logicalRoot, "normalized"),
                ResultsRoot = Path.Combine(logicalRoot, "results") };
            var runner = new BacktestRunner(reader, catalog, marketDataProviderFactory: effective =>
            {
                SeedFrozenNews(effective, slice);
                return new FrozenRawProvider(slice, (key, value) => reads.TryAdd(key, value));
            }, dataProviders: providers, logicalReplayConfiguration: logical);
            var result = await runner.RunAsync(run, [artifact.ResolvedStrategy], slice.EvaluationStart,
                Path.Combine(run.ResultsRoot, "result.json"), default);
            if (!result.EconomicResultsComplete || result.PortfolioState is null)
                throw new InvalidDataException(file + " raw replay failed to publish complete independent accounting.");
            var manifest = await BacktestArtifactIntegrity.VerifyManifestAsync(result.ArtifactManifestPath!);
            var artifactRoot = Path.GetDirectoryName(result.ArtifactManifestPath!)!;
            var observations = new List<CandidateAuditReader.Observation>();
            await foreach (var item in CandidateAuditReader.ReadAsync(artifactRoot, manifest)) observations.Add(item);
            if (observations.Count == 0 || !observations.Any(item => item.Transition?.Source == "strategy_decision_kernel"))
                throw new InvalidDataException(file + " raw replay did not exercise evaluated candidate decisions.");
            var candidates = observations.GroupBy(item => item.Candidate.CandidateId).OrderBy(group => group.First().Candidate.Symbol)
                .ThenBy(group => group.First().Candidate.DiscoveredAtUtc).ToArray();
            var ids = candidates.Select((group, index) => (Id: group.Key.ToString("D"), Stable: "raw-candidate-" + index))
                .ToDictionary(item => item.Id, item => item.Stable, StringComparer.OrdinalIgnoreCase);
            foreach (var item in ids.ToArray()) ids[item.Key.Replace("-", "", StringComparison.Ordinal)] = item.Value;
            var outcomes = candidates.Select(group =>
            {
                var candidate = group.First().Candidate;
                return new { Candidate = new { candidate.CandidateId, candidate.Symbol, candidate.DiscoveredAtUtc, candidate.RevalidatedAtUtc,
                    candidate.State, candidate.Version, candidate.SelectedStrategy, candidate.StrategySemanticVersion, candidate.StrategyContentSha256,
                    candidate.SetupKey, candidate.DiscoveryWindowStartUtc, candidate.DiscoveryWindowEndUtc, candidate.ExpiresAtUtc,
                    candidate.SemanticDecisionSha256, candidate.RejectReasonsJson },
                    Transitions = group.Where(item => item.Transition is not null).Select(item => item.Transition!).OrderBy(item => item.Sequence)
                        .Select(item => new { item.Sequence, item.PreviousState, item.NewState, item.OccurredAtUtc, item.ReasonCode,
                            item.Source, item.SemanticDecisionSha256, Evidence = String.IsNullOrWhiteSpace(item.EvidenceJson)
                                ? null : JsonNode.Parse(item.EvidenceJson) }).ToArray() };
            }).ToArray();
            // Run ownership labels differ by retained fixture directory; all semantic decisions/clocks/money remain exact.
            var outcome = JsonSerializer.SerializeToNode(new { Decisions = outcomes, result.StartingCapital, result.EndingCapital,
                result.NetProfit, result.CandidateTradeCount, result.AcceptedTradeCount, result.RejectedTradeCount,
                result.CompletedTrades, result.PortfolioState, result.Diagnostics, result.HistoryEligibility })!;
            NormalizeOwnership(outcome, ids);
            var input = new { artifact.Identity, artifact.AdmissionProfile, StrategyYamlSha256 = RetainedRawSlice.HashFile(path),
                SliceSha256 = RetainedRawSlice.HashFile(slicePath), slice.EvaluationStart, slice.EvaluationEnd, slice.DataStart,
                slice.Symbols, run.Intervals, run.Portfolio, run.Engine.IndicatorWarmupBars, run.Engine.ExecutionReplayPolicyId,
                OriginalRunSha256 = slice.OriginalRunSha256, RankedScreen = run.Universe!.RankedMembership,
                WarmupPolicy = "Original400day reference; current normal resolver retained. Actual candle request ranges and consumed row hashes are compared explicitly.",
                ActualCandleReads = reads.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
                Scope = "Raw retained candles through ordinary pipeline/indicators/candidates/regime/accounting; frozen VADER fixture article assessments." };
            results.Add(new { Name = file + "/raw-normal-run", Strategy = artifact.Identity, Scope = "retained-raw-normal-run",
                InputSha256 = EvidenceCanonicalJson.ComputeSha256(input), OutcomeSha256 = EvidenceCanonicalJson.ComputeSha256(outcome),
                InputEvidence = input, OutcomeEvidence = outcome, EvaluatedCandidates = candidates.Length, Trades = result.CompletedTrades.Count,
                Fills = result.PortfolioState.Fills.Count, ResultPath = result.ResultPath, RetainedWorkspace = root });
            Console.WriteLine(JsonSerializer.Serialize(new { Strategy = file, Scope = "raw", EvaluatedCandidates = candidates.Length,
                Trades = result.CompletedTrades.Count, RetainedWorkspace = root }));
        }
        return results.ToArray();
    }

    private static void SeedFrozenNews(BacktestRunConfig run, RawSlice slice)
    {
        var segment = $"{run.TimeWindow.Start:yyyyMMdd}-{run.TimeWindow.End:yyyyMMdd}";
        foreach (var ticker in slice.Symbols)
        {
            var directory = Path.Combine(run.NormalizedRoot, segment, ticker); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"catalysts_alpaca_{slice.DataStart.AddDays(-30):yyyyMMddHHmm}_{slice.EvaluationEnd.AddDays(2):yyyyMMddHHmm}.json");
            if (File.Exists(path)) continue;
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(output, slice.News.Where(story => story.Ticker == ticker), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
    }

    private static void NormalizeOwnership(JsonNode node, IReadOnlyDictionary<string, string> ids)
    {
        if (node is JsonObject value) foreach (var pair in value.ToArray())
        {
            if (pair.Key == "RunId") { value[pair.Key] = "fixture-run"; continue; }
            if (pair.Value is JsonValue text && text.TryGetValue<string>(out var original))
            { foreach (var id in ids) original = original.Replace(id.Key, id.Value, StringComparison.OrdinalIgnoreCase); value[pair.Key] = original; }
            else if (pair.Value is not null) NormalizeOwnership(pair.Value, ids);
        }
        else if (node is JsonArray array) foreach (var item in array) if (item is not null) NormalizeOwnership(item, ids);
    }
    private sealed class RejectNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException("Retained raw proof cannot call a provider or sentiment endpoint: " + request.RequestUri);
    }
}
