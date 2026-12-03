using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

// Run an already-built sealed test fixture inside this process so the real guard's one-worker job never spawns a testhost.
if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || args.Length is < 5 or > 8)
    throw new ArgumentException("Usage: <fixture-tests-assembly> <symbols1-80> <reference|rolling> <logical-root> <new-proof-file> [sessions300-3000] [swing|news|intraday|capacity] [books1-4].");
var fixtureAssembly = Path.GetFullPath(args[0]);
var directory = Path.GetDirectoryName(fixtureAssembly)!;
AssemblyLoadContext.Default.Resolving += (_, name) => File.Exists(Path.Combine(directory, name.Name + ".dll"))
    ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll")) : null;
AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
{
    foreach (var candidate in new[] { Path.Combine(directory, name + ".dll"), Path.Combine(directory, "runtimes", "win-x64", "native", name + ".dll") })
        if (File.Exists(candidate)) return NativeLibrary.Load(candidate);
    return 0;
};
var symbols = Int32.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
var sessions = args.Length >= 6 ? Int32.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture) : 300;
var scenario = args.Length >= 7 ? args[6] : "swing";
if (scenario is not ("swing" or "news" or "intraday" or "capacity")) throw new ArgumentException("Unknown sealed synthetic scenario.");
var books = args.Length >= 8 ? Int32.Parse(args[7], System.Globalization.CultureInfo.InvariantCulture) : 1;
if (books is < 1 or > 4) throw new ArgumentException("Independent synthetic books must be1-4.");
if (scenario == "capacity" && (symbols != 618 || sessions != 300 || args[2] != "rolling" || books != 1))
    throw new ArgumentException("Capacity stage is fixed to618symbols,300daily sessions,rolling storage and one book.");
if (args[2] is not ("reference" or "rolling")) throw new ArgumentException("Storage must be reference or rolling.");
var proofPath = Path.GetFullPath(args[4]);
using var output = new FileStream(proofPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
using var ownProcess = Process.GetCurrentProcess();
using var stopSampling = new CancellationTokenSource();
long sampledPrivate = 0, sampledWorkingSet = 0;
var sampling = Task.Run(async () =>
{
    try
    {
        while (!stopSampling.IsCancellationRequested)
        {
            ownProcess.Refresh();
            sampledPrivate = Math.Max(sampledPrivate, ownProcess.PrivateMemorySize64);
            sampledWorkingSet = Math.Max(sampledWorkingSet, ownProcess.WorkingSet64);
            await Task.Delay(10, stopSampling.Token);
        }
    }
    catch (OperationCanceledException) when (stopSampling.IsCancellationRequested) { }
});
var elapsed = Stopwatch.StartNew();
try
{
    var loaded = AssemblyLoadContext.Default.LoadFromAssemblyPath(fixtureAssembly);
    var fixtureType = loaded.GetType(scenario == "intraday" ? "TradingFlow.Tests.IntradayBacktestIntegrationTests" : "TradingFlow.Tests.RollingSwingMemoryProbe", throwOnError: true)!;
    var method = fixtureType.GetMethod(scenario == "intraday" ? "RunMemoryProofAsync" : "RunAsync", BindingFlags.Public | BindingFlags.Static)!;
    var bookProofs = new List<object?>();
    for (var book = 0; book < books; book++)
    {
        // Separate ordinary runner/portfolio instances own their starting capital; no book shares positions or cash.
        object?[] parameters = [symbols, args[2] == "reference", Path.Combine(Path.GetFullPath(args[3]), "book-" + book), sessions, scenario != "swing"];
        if (scenario != "intraday") parameters = [.. parameters, scenario == "capacity"];
        var task = (Task)method.Invoke(null, parameters)!;
        await task;
        bookProofs.Add(task.GetType().GetProperty("Result")!.GetValue(task));
    }
    stopSampling.Cancel();
    await sampling;
    ownProcess.Refresh();
    var report = new { syntheticFixtureOnly = true, actualOperatorJobsStarted = 0, symbols, sessions, scenario, independentBooks = books,
        bookScheduling = "sequential_separate_portfolios", strategiesPerBook = 1, dependencySymbols = scenario == "swing" ? 0 : 1, storage = args[2],
        elapsedMilliseconds = elapsed.ElapsedMilliseconds, sampledPrivatePeakBytes = sampledPrivate,
        sampledWorkingSetPeakBytes = sampledWorkingSet, windowsPeakWorkingSetBytes = ownProcess.PeakWorkingSet64,
        windowsPeakPageFileUsageBytes = ownProcess.PeakPagedMemorySize64, sampleMilliseconds = 10, fixture = bookProofs[0], bookProofs };
    JsonSerializer.Serialize(output, report, new JsonSerializerOptions { WriteIndented = true });
    output.Flush(true);
    Console.WriteLine(JsonSerializer.Serialize(report));
}
catch (Exception failure)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { syntheticFixtureOnly = true, type = failure.GetType().Name, detail = failure.ToString() }));
    Environment.ExitCode = 1;
}
finally
{
    stopSampling.Cancel();
    await sampling;
}
