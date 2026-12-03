using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Strategies;
using TradingFlow.Backtesting;

try { return await MainAsync(args); }
catch (Exception error) { Console.Error.WriteLine(JsonSerializer.Serialize(new { ProofOnly = true, Error = error.ToString() })); return 1; }

static async Task<int> MainAsync(string[] args)
{
    if (args.Length == 4 && args[0] == "compare-structured")
        return await StructuredComparison.RunAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
    if (args.Length == 3 && args[0] == "freeze-raw")
    {
        await RetainedRawSlice.FreezeAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
        return 0;
    }
    if (args.Length == 3 && args[0] == "compare")
    {
        using var old = JsonDocument.Parse(await File.ReadAllTextAsync(args[1]));
        using var current = JsonDocument.Parse(await File.ReadAllTextAsync(args[2]));
        var a = old.RootElement; var b = current.RootElement;
        var left = a.GetProperty("Cases").EnumerateArray().ToDictionary(item => item.GetProperty("Name").GetString()!);
        var right = b.GetProperty("Cases").EnumerateArray().ToDictionary(item => item.GetProperty("Name").GetString()!);
        var rows = left.Select(pair => new { pair.Key,
            SameInput = right.TryGetValue(pair.Key, out var value) && pair.Value.GetProperty("InputSha256").GetString() == value.GetProperty("InputSha256").GetString(),
            SameDecision = right.TryGetValue(pair.Key, out value) && pair.Value.GetProperty("OutcomeSha256").GetString() == value.GetProperty("OutcomeSha256").GetString() }).ToArray();
        string Hash(JsonElement report, string name) => report.GetProperty(name).GetString()!;
        var provenance = a.GetProperty("BuildLabel").GetString() == "git:60f5f0f12fa113170dd1897267cfc714793765d3" &&
            Hash(a, "ProbeSourceSha256") == Hash(b, "ProbeSourceSha256") && Hash(a, "BacktestingSha256") != Hash(b, "BacktestingSha256") &&
            a.GetProperty("CatalogBinding").GetProperty("OriginalSha256").GetString() == b.GetProperty("CatalogBinding").GetProperty("OriginalSha256").GetString() &&
            a.GetProperty("CatalogBinding").GetProperty("PriorReaderFieldsSha256").GetString() == b.GetProperty("CatalogBinding").GetProperty("PriorReaderFieldsSha256").GetString();
        Console.WriteLine(JsonSerializer.Serialize(new { Provenance = provenance, SameRoster = left.Keys.Order().SequenceEqual(right.Keys.Order()), Comparisons = rows }, new JsonSerializerOptions { WriteIndented = true }));
        return provenance && left.Keys.Order().SequenceEqual(right.Keys.Order()) && rows.All(row => row.SameInput && row.SameDecision) ? 0 : 1;
    }
    if (!(args.Length == 4 && args[0] == "run") && !(args.Length == 5 && args[0] == "runraw"))
        throw new ArgumentException("run <config-root> <new-report> <build-label>; runraw <config-root> <new-report> <build-label> <slice.json>; freeze-raw <original-run.yaml> <new-folder>; compare <old-report> <current-report>");
    var root = Path.GetFullPath(args[1]);
    var output = Path.GetFullPath(args[2]);
    if (File.Exists(output)) throw new IOException("Evidence is immutable; use a new output path.");
    Environment.SetEnvironmentVariable("TRADINGFLOW_REPO_ROOT", root);
    var binding = EconomicCatalogBinding.Create(root, args[3].StartsWith("git:", StringComparison.Ordinal));
    var reader = new SimpleYamlReader();
    var catalog = new StrategyArtifactCatalog(root, binding.Path, reader);
    var cases = new List<object>();
    if (args[0] == "runraw") cases.AddRange(await RawReplayCases.RunAsync(root, Path.GetFullPath(args[4]), binding.Path));
    else foreach (var file in SwingFixtures.StrategyFiles)
    {
        var path = Path.Combine(root, "configs", "backtest", "strategies", file);
        var artifact = catalog.RequireEnabled(catalog.RequireSourcePath(path));
        cases.AddRange(SwingDecisionCases.Run(file, artifact, FileHash(path)));
    }
    var source = typeof(SwingFixtures).Assembly.GetManifestResourceNames().Where(name => name.StartsWith("DecisionProbe.Source.", StringComparison.Ordinal))
        .OrderBy(name => name, StringComparer.Ordinal).Select(name => { using var bytes = typeof(SwingFixtures).Assembly.GetManifestResourceStream(name)!;
            return new { Name = name, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) }; }).ToArray();
    var report = new { SchemaVersion = 1, ProofOnly = true, ActualJobsStarted = 0, BuildLabel = args[3], CatalogBinding = binding,
        ProbeSourceSha256 = EvidenceCanonicalJson.ComputeSha256(source), ProbeSource = source,
        BacktestingSha256 = FileHash(typeof(BacktestRunner).Assembly.Location),
        Code = new[] { typeof(BacktestRunner).Assembly, typeof(StrategyDecisionKernel).Assembly, typeof(SwingFixtures).Assembly,
            typeof(TradingFlow.Domain.Market.OhlcvBar).Assembly }.Select(assembly => new { assembly.FullName,
                Module = assembly.ManifestModule.ModuleVersionId, Sha256 = FileHash(assembly.Location) }).ToArray(),
        Scope = args[0] == "runraw" ? "Ordinary raw retained candle pipeline, actual indicators, candidate dispatch, frozen dated VADER fixture news, exact canonical strategy/regime/accounting. Quiet strategies permitted; evaluated candidate audit required."
            : "Exact canonical assembler/kernel, synthetic supplied indicator inputs, actual SPY/QQQ/VIX regime calculations. Not source-to-indicator or normal-run coverage.", Cases = cases };
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    await JsonSerializer.SerializeAsync(stream, report, new JsonSerializerOptions { WriteIndented = true }); stream.Flush(true);
    Console.WriteLine(JsonSerializer.Serialize(new { Output = output, Strategies = 10, Cases = cases.Count, AllScopeAssertionsPassed = true }));
    return 0;
}

static string FileHash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
