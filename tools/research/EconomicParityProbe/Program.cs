using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;

try { return await RunAsync(args); }
catch (Exception failure)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { SyntheticOnly = true, Type = failure.GetType().Name, Detail = failure.ToString() }));
    return 1;
}

static async Task<int> RunAsync(string[] args)
{
// This executable must be compiled twice: once against the pinned old source tree and once against the proposed tree.
// The configuration root is identical for both processes; never load two versions of the engine in one process.
if (args.Length == 3 && args[0] == "compare")
{
    using var oldReport = JsonDocument.Parse(await File.ReadAllTextAsync(args[1]));
    using var newReport = JsonDocument.Parse(await File.ReadAllTextAsync(args[2]));
    var oldCases = oldReport.RootElement.GetProperty("Cases").EnumerateArray().ToDictionary(item => item.GetProperty("Name").GetString()!);
    var newCases = newReport.RootElement.GetProperty("Cases").EnumerateArray().ToDictionary(item => item.GetProperty("Name").GetString()!);
    var pinnedLabel = oldReport.RootElement.GetProperty("BuildLabel").GetString() == "git:60f5f0f12fa113170dd1897267cfc714793765d3";
    var sameSavedRun = oldReport.RootElement.GetProperty("SavedCostSourcesSha256").GetString() == newReport.RootElement.GetProperty("SavedCostSourcesSha256").GetString();
    var sameProbeSource = oldReport.RootElement.GetProperty("ProbeSourceSha256").GetString() == newReport.RootElement.GetProperty("ProbeSourceSha256").GetString();
    var sameCatalogFields = oldReport.RootElement.GetProperty("CatalogBinding").GetProperty("PriorReaderFieldsSha256").GetString() ==
        newReport.RootElement.GetProperty("CatalogBinding").GetProperty("PriorReaderFieldsSha256").GetString() &&
        oldReport.RootElement.GetProperty("CatalogBinding").GetProperty("OriginalSha256").GetString() ==
        newReport.RootElement.GetProperty("CatalogBinding").GetProperty("OriginalSha256").GetString();
    string BacktestingHash(JsonElement report) => report.GetProperty("Code").EnumerateArray()
        .Single(item => item.GetProperty("FullName").GetString()!.StartsWith("TradingFlow.Backtesting,", StringComparison.Ordinal)).GetProperty("Sha256").GetString()!;
    var distinctBinaries = BacktestingHash(oldReport.RootElement) != BacktestingHash(newReport.RootElement);
    var comparisons = oldCases.Select(pair => new
    {
        Name = pair.Key, MatchingInputBytesAndSettings = newCases.TryGetValue(pair.Key, out var current) &&
            pair.Value.GetProperty("InputSha256").GetString() == current.GetProperty("InputSha256").GetString(),
        MatchingEconomicSignature = newCases.TryGetValue(pair.Key, out current) &&
            pair.Value.GetProperty("EconomicSha256").GetString() == current.GetProperty("EconomicSha256").GetString(),
        NonzeroBoth = newCases.TryGetValue(pair.Key, out current) && pair.Value.GetProperty("Trades").GetInt32() > 0 && current.GetProperty("Trades").GetInt32() > 0
            && pair.Value.GetProperty("Fills").GetInt32() > 0 && current.GetProperty("Fills").GetInt32() > 0
    }).ToArray();
    Console.WriteLine(JsonSerializer.Serialize(new { PinnedBaselineLabel = pinnedLabel, SameSavedCostSources = sameSavedRun,
        SameProbeSource = sameProbeSource, SamePriorCatalogFields = sameCatalogFields, DistinctBacktestingBinaries = distinctBinaries,
        SameCaseRoster = oldCases.Keys.Order().SequenceEqual(newCases.Keys.Order()), Comparisons = comparisons }, new JsonSerializerOptions { WriteIndented = true }));
    return pinnedLabel && sameSavedRun && sameProbeSource && sameCatalogFields && distinctBinaries && oldCases.Count == newCases.Count && comparisons.All(item => item.MatchingInputBytesAndSettings && item.MatchingEconomicSignature && item.NonzeroBoth) ? 0 : 1;
}
if (args.Length is < 5 or > 6 || args[0] != "run")
    throw new ArgumentException("Usage: run <configuration-root> <archived-saved-plan-directory> <new-output-json> <build-label> [matching-tests-assembly]; or compare <old-report> <new-report>.");
var root = Path.GetFullPath(args[1]);
Environment.SetEnvironmentVariable("TRADINGFLOW_REPO_ROOT", root);
var archivedPlanDirectory = Path.GetFullPath(args[2]);
var outputPath = Path.GetFullPath(args[3]);
if (File.Exists(outputPath)) throw new IOException("Economic parity evidence is immutable; choose a new report path.");
var reader = new SimpleYamlReader();
var catalogBinding = EconomicCatalogBinding.Create(root, args[4] == "git:60f5f0f12fa113170dd1897267cfc714793765d3");
var catalog = new StrategyArtifactCatalog(root, catalogBinding.Path, reader);
var saved = SavedEconomicProfiles.Load(root, archivedPlanDirectory);
var codeAssemblies = new[] { typeof(BacktestRunner).Assembly, typeof(SimpleYamlReader).Assembly, typeof(BacktestTrade).Assembly,
    typeof(TradingFlow.Data.Csv.CachedMarketDataProvider).Assembly, typeof(TradingFlow.Web.Services.BacktestExecutionProfileResolver).Assembly,
    typeof(TradingFlow.Application.Jobs.BacktestPlanService).Assembly, typeof(TradingFlow.Contracts.V1.StartBacktestRequest).Assembly,
    typeof(Skender.Stock.Indicators.Quote).Assembly }.Distinct().ToArray();
object? matchingTestCode = null;
var reports = new List<EconomicCaseProof>();
var names = new[] { "bollinger-squeeze-breakout.bt-v1.yaml", "ema21-trend-pullback.bt-v1.yaml", "ema21-trend-pullback-mtr14.bt-v1.yaml",
    "rubber-band-reclaim.bt-v1.yaml", "news-orb-swing.bt-v1.yaml", "bollinger-squeeze-breakdown.bt-v1.yaml", "news-orb-breakdown.bt-v1.yaml",
    "ema21-rejection-short.bt-v1.yaml", "ema21-rejection-short-mtr14.bt-v1.yaml", "parabolic-exhaustion-short.bt-v1.yaml",
    "opening-range-breakout.bt-v3.yaml", "opening-range-breakout.bt-v4.yaml", "opening-range-breakout.bt-v5.yaml" };
foreach (var name in names)
{
    var path = Path.Combine(root, "configs", "backtest", "strategies", name);
    var artifact = catalog.RequireEnabled(catalog.RequireSourcePath(path));
    reports.Add(EconomicExecutionCases.Run(name, artifact, FileHash(path), saved.For(artifact), catalogBinding.IntendedWarmupSessions[name]));
}
// Preserve complete execution-stage evidence even when a later end-to-end fixture fails; it can never be mistaken for the full case roster.
await WriteReportAsync(outputPath + ".execution.json", BuildReport(reports.ToArray(), "13_execution_cases_complete_end_to_end_not_included"));
if (args.Length == 6)
{
    var testsPath = Path.GetFullPath(args[5]);
    var directory = Path.GetDirectoryName(testsPath)!;
    var dependencyHashes = codeAssemblies.Select(assembly => new
    {
        Name = assembly.GetName().Name!, LoadedSha256 = FileHash(assembly.Location),
        TestDirectorySha256 = FileHash(Path.Combine(directory, assembly.GetName().Name + ".dll"))
    }).ToArray();
    if (dependencyHashes.Any(item => item.LoadedSha256 != item.TestDirectorySha256))
        throw new InvalidDataException("The fixture Tests DLL is paired with different engine/dependency binaries; compile the probe and tests into one artifact tree.");
    matchingTestCode = new { TestsSha256 = FileHash(testsPath), Dependencies = dependencyHashes };
    AssemblyLoadContext.Default.Resolving += (_, name) => File.Exists(Path.Combine(directory, name.Name + ".dll"))
        ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll")) : null;
    var tests = AssemblyLoadContext.Default.LoadFromAssemblyPath(testsPath);
    string? auditFailure = null;
    EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> auditObserver = (_, observed) =>
    { if (observed.Exception.GetType().Name == "AuditPersistenceException") auditFailure = observed.Exception.ToString(); };
    AppDomain.CurrentDomain.FirstChanceException += auditObserver;
    try { reports.AddRange(await EconomicEndToEndCases.RunAsync(tests, saved, root, catalogBinding.Path)); }
    catch { if (auditFailure is not null) Console.Error.WriteLine(JsonSerializer.Serialize(new { WrappedAuditFailure = auditFailure })); throw; }
    finally { AppDomain.CurrentDomain.FirstChanceException -= auditObserver; }
}
var report = BuildReport(reports, args.Length == 6 ? "13_execution_plus_4_end_to_end_cases_complete" : "13_execution_cases_only");
await WriteReportAsync(outputPath, report);
Console.WriteLine(JsonSerializer.Serialize(new { Output = outputPath, Cases = reports.Count, AllNonzero = reports.All(item => item.Trades > 0) }));
return 0;

object BuildReport(IReadOnlyList<EconomicCaseProof> included, string completionScope) => new
{
    SchemaVersion = 2, SyntheticOnly = true, OperatorJobsStarted = 0, BuildLabel = args[4],
    CompletionScope = completionScope, SyntheticTempRoot = Path.GetTempPath(),
    SavedCostSourcesSha256 = EvidenceCanonicalJson.ComputeSha256(saved.Evidence), SavedCostSources = saved.Evidence,
    CatalogBinding = catalogBinding,
    ProbeSourceSha256 = EvidenceCanonicalJson.ComputeSha256(ProbeSources()), ProbeSourceFiles = ProbeSources(),
    Code = codeAssemblies.Append(typeof(EconomicCaseProof).Assembly)
        .Select(assembly => new { assembly.FullName, Module = assembly.ManifestModule.ModuleVersionId, Sha256 = FileHash(assembly.Location) }).ToArray(),
    MatchingTestCode = matchingTestCode,
    Coverage = "13 exact catalog identities: execution-stage candidate replay only. Optional end-to-end cases are separately identified. Canonical swing signal/news/regime gating is not covered by the 13 execution cases.",
    LeanArchiveCoverage = "No LEAN archive is substituted for the pinned TradingFlow baseline; that archive uses a different source commit and requires its own exact input/result binding.",
    Cases = included
};
}

static async Task WriteReportAsync(string outputPath, object report)
{
Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
{ await JsonSerializer.SerializeAsync(output, report, new JsonSerializerOptions { WriteIndented = true }); output.Flush(true); }
}

static string FileHash(string path) { using var input = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(input)); }

static object[] ProbeSources() => typeof(EconomicCaseProof).Assembly.GetManifestResourceNames()
    .Where(name => name.StartsWith("ParityProbe.Source.", StringComparison.Ordinal)).OrderBy(name => name, StringComparer.Ordinal)
    .Select(name => { using var content = typeof(EconomicCaseProof).Assembly.GetManifestResourceStream(name)!;
        return (object)new { Name = name, Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)) }; }).ToArray();

internal sealed record EconomicCaseProof(string Name, string Scope, string InputSha256, string EconomicSha256, int Trades, int Fills,
    JsonElement InputEvidence, JsonElement EconomicEvidence)
{
    public JsonElement? AdmissionEvidence { get; init; }
}

internal static class EconomicProof
{
    internal static EconomicCaseProof Create(string name, string scope, object inputs, object economics,
        IReadOnlyList<BacktestTrade> trades, BacktestPortfolioState state)
    {
        if (trades.Count == 0 || state.Fills.Count == 0 || trades.Any(trade => trade.Fees <= 0))
            throw new InvalidDataException(name + " needs nonzero trades, fills and actual nonzero costs.");
        if (state.UnavailableReason is not null || state.Sessions.Count == 0 || state.Sessions.Any(session => session.Equity is null))
            throw new InvalidDataException(name + " lacks a fully valued source-session economic ledger.");
        if (state.OpenPositions.Count == 0 && state.PendingOrders.Count == 0 && state.PendingExits.Count == 0)
        {
            // Published trades round fees to4decimals; cash ledgers retain actual charged precision. Old/current signatures retain both exactly.
            var charged = state.Fills.GroupBy(fill => fill.CandidateId).ToDictionary(group => group.Key, group => group.Sum(fill => fill.Fees));
            var rawCashProfit = state.Fills.Sum(fill => (fill.IsBuy ? -1m : 1m) * fill.Quantity * fill.Price - fill.Fees);
            if (trades.Any(trade => trade.Fees != decimal.Round(charged.GetValueOrDefault(trade.CandidateId), 4)) ||
                Math.Abs(state.Sessions[^1].RealizedNetProfit - rawCashProfit) > .000001m)
                throw new InvalidDataException(name + " published fee precision or raw fill cashflows do not reconcile: " +
                    JsonSerializer.Serialize(new { TradeFees = trades.Sum(trade => trade.Fees), FillFees = state.Fills.Sum(fill => fill.Fees),
                        RawCashProfit = rawCashProfit, SessionRealized = state.Sessions[^1].RealizedNetProfit, Trades = trades, Fills = state.Fills }));
        }
        return new(name, scope, EvidenceCanonicalJson.ComputeSha256(inputs), EvidenceCanonicalJson.ComputeSha256(economics), trades.Count,
            state.Fills.Count, JsonSerializer.SerializeToElement(inputs), JsonSerializer.SerializeToElement(economics));
    }
}
