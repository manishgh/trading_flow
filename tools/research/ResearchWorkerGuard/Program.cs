using System.Runtime.InteropServices;
using System.Text.Json;
using System.Diagnostics;

namespace TradingFlow.ResearchWorkerGuard;

internal static class Program
{
    // Expose fixed-policy production starts and sealed synthetic tests; neither accepts a production threshold override.
    internal static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("The worker memory supervisor requires 64-bit Windows.");
            if (args.Length >= 2 && args[0] == "--synthetic-child") return SyntheticChild(args[1..]);
            if (args.Length == 2 && args[0] == "--self-test") return SyntheticTests.Run(Path.GetFullPath(args[1]));
            if (args.Length == 3 && args[0] == "--synthetic-supervisor")
                return WorkerSupervisor.Run(SyntheticTests.Command(args[1], args[2], "wait"),
                    new(256_000_000, 256_000_000, 25, 30_000), CancellationToken.None).SupervisorExitCode;
            var replay = args.Length > 0 && args[0] == "replay" ? GuardedReplayLaunch.Parse(args) : null;
            using var approvedWorker = replay?.AcquireVerifiedWorker();
            if (replay is not null)
            {
                // Pin only this child's shared registry location, retaining the inherited deployment review path and authentication environment.
                Environment.SetEnvironmentVariable("TRADINGFLOW_DATA_ROOT", replay.DataRoot);
                Environment.SetEnvironmentVariable("TRADINGFLOW_RESEARCH_REGISTRY_PATH", Path.Combine(replay.DataRoot, "research", "research-trials.db"));
            }
            var command = replay?.Command ?? GuardCommand.Parse(args);
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, value) => { value.Cancel = true; cancellation.Cancel(); };
            return WorkerSupervisor.Run(command, GuardPolicy.Production, cancellation.Token).SupervisorExitCode;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "supervisor_bootstrap_failed", type = exception.GetType().Name,
                reason = exception is ArgumentException or PlatformNotSupportedException ? exception.Message : "Supervisor could not establish or preserve worker containment; no restart was attempted." }));
            return 125;
        }
    }

    // Allocate at most 256 MiB of synthetic native memory or echo argv; no real research executable can enter the low-limit test path.
    private static int SyntheticChild(string[] args)
    {
        NativeWindows.Require(NativeWindows.IsInAnyJob(-1, 0, out var inJob), "Inspect synthetic worker containment");
        Console.WriteLine(JsonSerializer.Serialize(new { syntheticChildStarted = true, inJob, argv = args[1..],
            inheritedTestToken = Environment.GetEnvironmentVariable("RESEARCH_GUARD_TEST_TOKEN") }));
        Console.Error.WriteLine("synthetic stderr retained");
        if (args[0] == "echo") return inJob ? 0 : 2;
        if (args[0] == "verify-limits")
        {
            try { WindowsResearchJobLimits.RequireCurrentProcess(); return 0; }
            catch (InvalidOperationException error) { Console.Error.WriteLine(error.Message); return 7; }
        }
        if (args[0] == "spawn")
        {
            var command = SyntheticTests.Command(AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "unused-latch.json"), "echo");
            var start = new ProcessStartInfo(command.Executable) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
            try { using var unexpected = Process.Start(start); return 3; }
            catch (System.ComponentModel.Win32Exception) { Console.WriteLine("second_worker_denied_by_kernel_job"); return 0; }
        }
        if (args[0] == "notify")
        {
            for (var allocation = 0; allocation < 65_536; allocation++)
            {
                if (NativeWindows.VirtualAlloc(0, 4096, 0x3000, 4) == 0) break;
                if (allocation % 64 == 0) Thread.Sleep(1);
            }
            Thread.Sleep(Timeout.Infinite);
        }
        if (args[0] is not ("commit" or "resident" or "wait")) return 2;
        if (args[0] != "wait")
            for (var allocation = 0; allocation < 32; allocation++)
            {
                const int bytes = 8 * 1024 * 1024;
                var memory = NativeWindows.VirtualAlloc(0, bytes, 0x3000, 4);
                if (memory == 0)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { allocationFailed = true, error = Marshal.GetLastWin32Error() }));
                    break;
                }
                if (args[0] == "resident")
                    for (var offset = 0; offset < bytes; offset += 4096) Marshal.WriteByte(memory, offset, 1);
                Thread.Sleep(25);
            }
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
}
