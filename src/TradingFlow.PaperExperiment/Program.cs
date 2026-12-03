using System.Text.Json;
using System.Reflection;
using System.Security.Cryptography;

namespace TradingFlow.PaperExperiment;

internal static class Program
{
    // A one-shot preview can only read the broker. The installed watch mode requires the same pinned review.
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 5 || args[0] is not ("--preview" or "--watch")
            || args[1] != "--run-file" || args[3] != "--run-sha256")
        {
            Console.Error.WriteLine("Usage: TradingFlow.PaperExperiment (--preview|--watch) --run-file ABSOLUTE_PATH --run-sha256 SHA256");
            return 2;
        }
        try
        {
            var metadata = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
            metadata.TryGetValue("PaperMandateSha256", out var mandateHash);
            PreparedRollingRun? rolling = null;
            if (mandateHash is not null)
            {
                if (!string.Equals(metadata["PaperAnchorSha256"], args[4], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("This rolling release requires its approved initial paper run.");
                var mandatePath = Path.Combine(Path.GetDirectoryName(args[2])!, "rolling-mandate.json");
                rolling = RollingReview.Load(mandatePath, mandateHash);
                if (!string.Equals(Path.GetFullPath(rolling.Mandate.InitialReviewPath), Path.GetFullPath(args[2]), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The command path must select the original approved paper run.");
            }
            var run = rolling?.InitialRun ?? RunReview.Load(args[2], args[4]);
            return await RunAsync(run, args[0] == "--watch", rolling, mandateHash);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Paper experiment failed its startup checks ({ex.GetType().Name}).");
            return 1;
        }
    }

    // One process owns the experiment, including the first cycle after Windows restarts.
    private static async Task<int> RunAsync(PreparedRun run, bool execute, PreparedRollingRun? rolling, string? mandateHash)
    {
        Directory.CreateDirectory(run.Spec.StateDirectory);
        using var lease = execute ? new FileStream(Path.Combine(run.Spec.StateDirectory, "worker.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
        using var runner = new PaperExperimentRunner(run.KeyId, run.SecretKey);
        var coordinator = rolling is null ? null : new RollingExperimentRunner(runner);
        var assemblyHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Program).Assembly.Location)));
        do
        {
            string? status = null;
            try
            {
                var cycle = rolling is null ? await runner.RunOnceAsync(run.Spec, execute, shutdown.Token)
                    : await coordinator!.RunOnceAsync(rolling, execute, shutdown.Token);
                var record = JsonSerializer.Serialize(new { Mode = execute ? "watch" : "preview",
                    ProcessId = Environment.ProcessId, WorkerAssemblySha256 = assemblyHash, MandateSha256 = mandateHash, Cycle = cycle });
                WriteStatus(run.Spec.StateDirectory, execute, record);
                if (!execute) Console.WriteLine(record);
                status = cycle.Status;
                if (rolling is null && status == "completed") return 0;
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // A failure never releases a new order on its own. The next cycle reconciles persisted intents.
                var record = JsonSerializer.Serialize(new { Mode = execute ? "watch" : "preview", Status = "error",
                    At = DateTimeOffset.UtcNow, Error = ex.GetType().Name,
                    BrokerHttpStatus = (ex as HttpRequestException)?.StatusCode,
                    Detail = ex is InvalidOperationException or InvalidDataException ? ex.Message : null });
                WriteStatus(run.Spec.StateDirectory, execute, record);
                Console.Error.WriteLine(record);
                if (!execute) return 1;
            }
            if (!execute) break;
            await Task.Delay(PollDelay(coordinator?.ActiveSpec ?? run.Spec, DateTimeOffset.UtcNow, status), shutdown.Token);
        } while (!shutdown.IsCancellationRequested);
        return 0;
    }

    // Refresh near the frozen opens and promptly reconcile partial fills during the regular session.
    private static TimeSpan PollDelay(RunSpec spec, DateTimeOffset now, string? status)
    {
        if (now < spec.Entry)
            return TimeSpan.FromSeconds(Math.Clamp((spec.Entry - now).TotalSeconds, 1, 900));
        if (status == "holding" && now < spec.Exit)
            return TimeSpan.FromSeconds(Math.Clamp((spec.Exit - now).TotalSeconds, 1, 900));
        var eastern = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now, "America/New_York");
        if (eastern.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            eastern.TimeOfDay >= TimeSpan.FromHours(9.25) && eastern.TimeOfDay <= TimeSpan.FromHours(16.1))
            return TimeSpan.FromSeconds(15);
        return TimeSpan.FromMinutes(10);
    }

    // Publish a complete status file even if the host stops between cycles.
    private static void WriteStatus(string directory, bool execute, string value)
    {
        var path = Path.Combine(directory, execute ? "worker-status.json" : "preview.json");
        File.WriteAllText(path + ".tmp", value);
        File.Move(path + ".tmp", path, true);
    }
}
