using System.Security.Cryptography;

namespace TradingFlow.ResearchWorkerGuard;

internal sealed record GuardedReplayLaunch(GuardCommand Command, string DataRoot, string WorkerSha256)
{
    internal static readonly Guid RetiredBroadJob = Guid.Parse("617d4487-09ea-cf5a-a210-d4943a66d6eb");
    internal const string RetiredBroadRequest = "48d164dd51505391eea10d4c373de1152ae7dafab68b77ebed174550c2362ee3";

    // Build only the dedicated local replay entry; never revive the reviewed-but-unbounded historical 874-stock attempt.
    internal static GuardedReplayLaunch Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "replay") throw new ArgumentException("Expected the dedicated replay launcher.");
        string[] allowed = ["--worker-executable", "--worker-sha256", "--data-root", "--output-directory", "--operator-db", "--original-job", "--request-sha256"];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index += 2)
            if (index + 1 >= args.Length || !allowed.Contains(args[index], StringComparer.Ordinal) || !values.TryAdd(args[index], args[index + 1]))
                throw new ArgumentException("Unknown, repeated or incomplete dedicated replay option.");
        if (values.Count != allowed.Length) throw new ArgumentException("Dedicated replay requires all seven explicit worker identity, input and output options.");
        var job = Guid.Parse(values["--original-job"]);
        var request = Sha256(values["--request-sha256"]);
        if (job == RetiredBroadJob || request == RetiredBroadRequest)
            throw new ArgumentException("The frozen old 874-stock replay is retired; this launcher will not start or admit it.");
        var worker = values["--worker-executable"];
        if (!Path.GetFileName(worker).Equals("TradingFlow.Cli.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Dedicated replay requires the explicit local TradingFlow.Cli.exe worker.");
        var root = values["--data-root"];
        var database = values["--operator-db"];
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) || !Path.IsPathFullyQualified(database) ||
            !File.Exists(database) || !Path.GetFullPath(database).Equals(Path.Combine(Path.GetFullPath(root), "tradingflow.db"), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Dedicated replay requires its existing data root and that root's exact tradingflow.db.");
        var command = GuardCommand.Parse(["run", "--output-directory", values["--output-directory"],
            "--stop-latch", Path.Combine(Path.GetFullPath(root), "research", "worker-memory.stop.json"),
            "--working-directory", Path.GetDirectoryName(Path.GetFullPath(worker))!, "--", worker,
            "backtest-prepared-replay", "--original-job", job.ToString("D"), "--operator-db", Path.GetFullPath(database), "--request-sha256", request]);
        return new(command, Path.GetFullPath(root), Sha256(values["--worker-sha256"]));
    }

    // Pin the approved apphost bytes while Windows launches it; the ordinary CLI still requires the exact deployed research/code review.
    internal FileStream AcquireVerifiedWorker()
    {
        var lease = new FileStream(Command.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(lease)) != WorkerSha256)
                throw new InvalidDataException("Dedicated replay worker differs from its supplied approved SHA-256.");
            lease.Position = 0;
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    // Require a complete digest, normalizing case without accepting a prefix or non-hex token.
    private static string Sha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit)
        ? value.ToLowerInvariant() : throw new ArgumentException("A complete SHA-256 is required.");
}
