using System.Security.Cryptography;
using System.Text.Json;

namespace TradingFlow.ResearchWorkerGuard;

internal sealed record GuardPolicy(ulong CommitBytes, ulong ResidentBytes, uint PollMilliseconds, int? SyntheticDeadlineMilliseconds = null)
{
    internal static GuardPolicy Production { get; } = new(WindowsResearchJobLimits.LimitBytes, WindowsResearchJobLimits.LimitBytes, 100);
    internal ulong CommitNotificationBytes => checked(CommitBytes - (ulong)Environment.SystemPageSize);

    // Compare exact total/available physical bytes rather than the rounded Windows memory-load percentage.
    internal static bool PhysicalLimitReached(ulong total, ulong available) =>
        total == 0 || available > total || (decimal)(total - available) * 100 >= (decimal)total * 90;

    // Decide only from the sampled process and host counters; the kernel independently enforces committed bytes.
    internal string? StopReason(MemorySample sample) => PhysicalLimitReached(sample.TotalPhysicalBytes, sample.AvailablePhysicalBytes)
        ? "system_physical_ram_at_or_above_90_percent"
        : sample.PrivateBytes >= CommitBytes ? "process_commit_limit"
        : sample.WorkingSetBytes >= ResidentBytes ? "resident_working_set_limit" : null;
}

internal sealed record MemorySample(ulong TotalPhysicalBytes, ulong AvailablePhysicalBytes, ulong PrivateBytes, ulong WorkingSetBytes);
internal sealed record GuardCommand(string Executable, string[] Arguments, string WorkingDirectory, string OutputDirectory, string StopLatch)
{
    // Production accepts no threshold switches; everything after -- is passed unchanged as worker argv, never through a shell.
    internal static GuardCommand Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "run") throw new ArgumentException("Use run --output-directory <absolute-new-folder> --stop-latch <absolute-durable-file> [--working-directory <absolute-folder>] -- <absolute-executable> [worker arguments].");
        var separator = Array.IndexOf(args, "--");
        if (separator < 1 || separator == args.Length - 1) throw new ArgumentException("An exact executable after -- is required.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < separator; index += 2)
        {
            if (index + 1 >= separator || args[index] is not ("--output-directory" or "--stop-latch" or "--working-directory") ||
                !values.TryAdd(args[index], args[index + 1])) throw new ArgumentException("Unknown, repeated or incomplete supervisor option. Production memory thresholds cannot be overridden.");
        }
        var output = Absolute(values.GetValueOrDefault("--output-directory") ?? throw new ArgumentException("--output-directory is required."));
        var latch = Absolute(values.GetValueOrDefault("--stop-latch") ?? throw new ArgumentException("--stop-latch is required."));
        var executable = Absolute(args[separator + 1]);
        var cwd = Absolute(values.GetValueOrDefault("--working-directory") ?? Directory.GetCurrentDirectory());
        if (!File.Exists(executable) || !Directory.Exists(cwd)) throw new ArgumentException("The executable and working directory must already exist.");
        if (IsWithin(latch, output) || latch.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.StartsWith(".run-inputs-", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The durable stop latch must be outside the new output directory and every disposable .run-inputs workspace.");
        return new(executable, args[(separator + 2)..], cwd, output, latch);
    }

    // Refuse relative destinations so source identity and durable stop state cannot change with a later working directory.
    private static string Absolute(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
        : throw new ArgumentException("Supervisor paths must be absolute.");

    // Compare complete path components rather than accepting a neighboring folder with the same text prefix.
    private static bool IsWithin(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // Record a digest of the exact executable/argv without logging arguments that may contain authentication material.
    internal string ArgumentsSha256() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Executable, Arguments })));
}

internal sealed record GuardOutcome(string Reason, int SupervisorExitCode, uint? WorkerExitCode, uint? WorkerProcessId,
    ulong PeakPrivateBytes, ulong PeakWorkingSetBytes);
