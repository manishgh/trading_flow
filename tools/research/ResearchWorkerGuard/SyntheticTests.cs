using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace TradingFlow.ResearchWorkerGuard;

internal static class SyntheticTests
{
    // Run bounded native probes and retain their logs plus one summary; never start a research or broker worker.
    internal static int Run(string root)
    {
        if (Directory.Exists(root)) throw new ArgumentException("Synthetic tests require a new owned output directory.");
        Directory.CreateDirectory(root);
        var passed = new List<string>();
        Check(GuardPolicy.Production.CommitBytes == 3_000_000_000 && GuardPolicy.Production.ResidentBytes == 3_000_000_000, "fixed_decimal_3GB_limits");
        Check(!GuardPolicy.PhysicalLimitReached(1001, 101) && GuardPolicy.PhysicalLimitReached(1000, 100), "exact_physical_90_percent_boundary");
        Check(GuardPolicy.Production.StopReason(new(1000, 101, 3_000_000_000, 1)) == "process_commit_limit", "exact_private_boundary");
        Check(GuardPolicy.Production.StopReason(new(1000, 101, 1, 3_000_000_000)) == "resident_working_set_limit", "exact_working_set_boundary");
        try { _ = GuardCommand.Parse(["run", "--commit-bytes", "1", "--", Environment.ProcessPath!]); throw new InvalidOperationException("Production accepted a threshold override."); }
        catch (ArgumentException) { passed.Add("production_threshold_override_rejected"); }
        ProbeDedicatedReplayContract(root, Check);
        var verify = Command(Path.Combine(root, "production-limits"), Path.Combine(root, "production-limits.latch.json"), "verify-limits");
        Check(WorkerSupervisor.Run(verify, GuardPolicy.Production, CancellationToken.None).Reason == "completed",
            "worker_accepts_actual_kernel_production_limits");
        var different = Command(Path.Combine(root, "other-limits"), Path.Combine(root, "other-limits.latch.json"), "verify-limits");
        var rejected = WorkerSupervisor.Run(different, new(256_000_000, 256_000_000, 25, 10_000), CancellationToken.None);
        Check(rejected is { Reason: "worker_failed", WorkerExitCode: 7 } &&
            File.ReadAllText(Path.Combine(different.OutputDirectory, "stderr.log")).Contains("Research supervisor limits differ from policy.", StringComparison.Ordinal),
            "worker_rejects_different_kernel_commit_limit");

        Environment.SetEnvironmentVariable("RESEARCH_GUARD_TEST_TOKEN", "synthetic-authenticated-environment");
        string[] argv = ["", "with spaces", "quote\"inside", "trailing\\", "two\\\\\"quoted", "Unicode-\u00e9", "$(must-remain-literal)"];
        var echoCommand = Command(Path.Combine(root, "argv"), Path.Combine(root, "argv.latch.json"), "echo", argv);
        var echo = WorkerSupervisor.Run(echoCommand, new(256_000_000, 256_000_000, 25, 10_000), CancellationToken.None);
        Check(echo.Reason == "completed" && echo.WorkerExitCode == 0, "native_normal_completion");
        using (var child = JsonDocument.Parse(File.ReadLines(Path.Combine(echoCommand.OutputDirectory, "stdout.log")).First()))
        {
            Check(child.RootElement.GetProperty("inJob").GetBoolean(), "worker_enters_job_before_user_code");
            Check(child.RootElement.GetProperty("argv").EnumerateArray().Select(item => item.GetString()).SequenceEqual(argv), "exact_windows_argv_roundtrip");
            Check(child.RootElement.GetProperty("inheritedTestToken").GetString() == "synthetic-authenticated-environment", "authenticated_environment_preserved");
        }
        Check(File.ReadAllText(Path.Combine(echoCommand.OutputDirectory, "stderr.log")).Contains("synthetic stderr retained", StringComparison.Ordinal), "stderr_preserved");
        Check(!File.Exists(echoCommand.StopLatch), "normal_completion_releases_owned_pending_latch");

        var commitCommand = Command(Path.Combine(root, "commit"), Path.Combine(root, "commit.latch.json"), "commit");
        var commit = WorkerSupervisor.Run(commitCommand, new(128_000_000, 3_000_000_000, 25, 10_000), CancellationToken.None);
        Check(commit.Reason == "process_commit_limit", "native_kernel_commit_limit_notification");
        Check(File.ReadAllText(Path.Combine(commitCommand.OutputDirectory, "status.jsonl")).Contains("kernel_limit_notification", StringComparison.Ordinal), "kernel_notification_receipt_recorded");
        CheckDead(commit.WorkerProcessId, "commit_worker_terminated");
        var guaranteedCommand = Command(Path.Combine(root, "guaranteed-notification"), Path.Combine(root, "guaranteed-notification.latch.json"), "notify");
        var guaranteed = WorkerSupervisor.Run(guaranteedCommand, new(64_000_000, 3_000_000_000, 25, 10_000), CancellationToken.None);
        Check(guaranteed.Reason == "process_commit_limit" && File.ReadAllText(Path.Combine(guaranteedCommand.OutputDirectory, "status.jsonl"))
            .Contains("guaranteed_commit_notification", StringComparison.Ordinal), "guaranteed_committed_memory_notification_verified");
        CheckDead(guaranteed.WorkerProcessId, "guaranteed_notification_worker_terminated");
        Check(File.Exists(commitCommand.StopLatch), "memory_stop_latch_persisted");
        var denied = WorkerSupervisor.Run(commitCommand with { OutputDirectory = Path.Combine(root, "restart-refused") }, GuardPolicy.Production, CancellationToken.None);
        Check(denied.Reason == "durable_stop_latch_exists" && denied.WorkerProcessId is null, "memory_stop_refuses_restart_before_creation");

        var residentCommand = Command(Path.Combine(root, "resident"), Path.Combine(root, "resident.latch.json"), "resident");
        var resident = WorkerSupervisor.Run(residentCommand, new(512_000_000, 96_000_000, 25, 10_000), CancellationToken.None);
        Check(resident.Reason == "resident_working_set_limit", "native_working_set_watchdog");
        CheckDead(resident.WorkerProcessId, "resident_worker_terminated");

        var preflightCommand = Command(Path.Combine(root, "host-preflight"), Path.Combine(root, "host-preflight.latch.json"), "wait");
        var preflight = WorkerSupervisor.Run(preflightCommand, GuardPolicy.Production, CancellationToken.None,
            sample => sample with { TotalPhysicalBytes = 1000, AvailablePhysicalBytes = 100 });
        Check(preflight.Reason == "system_physical_ram_at_or_above_90_percent" && preflight.WorkerProcessId is null, "physical_ram_preflight_refuses_creation");
        var samples = 0;
        var pressureCommand = Command(Path.Combine(root, "host-pressure"), Path.Combine(root, "host-pressure.latch.json"), "wait");
        var pressure = WorkerSupervisor.Run(pressureCommand, new(256_000_000, 256_000_000, 25, 10_000), CancellationToken.None,
            sample => ++samples > 1 ? sample with { TotalPhysicalBytes = 1000, AvailablePhysicalBytes = 100 } : sample);
        Check(pressure.Reason == "system_physical_ram_at_or_above_90_percent", "physical_ram_runtime_watchdog");
        CheckDead(pressure.WorkerProcessId, "host_pressure_worker_terminated");

        var errors = 0;
        var failureCommand = Command(Path.Combine(root, "monitor-failure"), Path.Combine(root, "monitor-failure.latch.json"), "wait");
        var failure = WorkerSupervisor.Run(failureCommand, new(256_000_000, 256_000_000, 25, 10_000), CancellationToken.None,
            sample => ++errors > 1 ? throw new IOException("Synthetic counter read failure") : sample);
        Check(failure.Reason == "supervisor_failed_closed" && File.Exists(failureCommand.StopLatch), "monitor_error_fails_closed_and_latches");
        CheckDead(failure.WorkerProcessId, "monitor_failure_worker_terminated");
        var spawnCommand = Command(Path.Combine(root, "no-descendants"), Path.Combine(root, "no-descendants.latch.json"), "spawn");
        var spawn = WorkerSupervisor.Run(spawnCommand, new(256_000_000, 256_000_000, 25, 10_000), CancellationToken.None);
        Check(spawn.Reason == "completed" && File.ReadAllText(Path.Combine(spawnCommand.OutputDirectory, "stdout.log"))
            .Contains("second_worker_denied_by_kernel_job", StringComparison.Ordinal), "kernel_refuses_second_worker_or_descendant");
        var invalidExecutable = Path.Combine(root, "invalid-worker.exe");
        File.WriteAllText(invalidExecutable, "synthetic invalid executable");
        var invalid = WorkerSupervisor.Run(Command(Path.Combine(root, "invalid-launch"), Path.Combine(root, "invalid-launch.latch.json"), "echo")
            with { Executable = invalidExecutable }, GuardPolicy.Production, CancellationToken.None);
        Check(invalid.Reason == "supervisor_failed_closed" && invalid.WorkerProcessId is null, "native_launch_failure_has_no_running_child");

        ProbeSupervisorDeath(root, Check, CheckDead);
        var summary = new { passed = passed.Count, failed = 0, checks = passed,
            productionCommitBytes = GuardPolicy.Production.CommitBytes, productionResidentBytes = GuardPolicy.Production.ResidentBytes,
            guaranteedCommitNotificationBytes = GuardPolicy.Production.CommitNotificationBytes,
            productionPhysicalPercent = 90, actualResearchWorkersStarted = 0, completedAtUtc = DateTimeOffset.UtcNow };
        File.WriteAllText(Path.Combine(root, "summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return 0;

        // Stop at the first failed proof while preserving all owned probe logs for diagnosis.
        void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException("Synthetic guard check failed: " + name); passed.Add(name); }
        // Confirm only the PID returned from this synthetic launch is gone; never terminate processes by name or PID inventory.
        void CheckDead(uint? pid, string name)
        {
            if (pid is null) throw new InvalidOperationException("No owned child PID for " + name);
            try { using var process = Process.GetProcessById(checked((int)pid)); Check(process.WaitForExit(5000), name); }
            catch (ArgumentException) { passed.Add(name); }
        }
    }

    // Exercise the installable replay entry without executing its dummy worker or admitting a new cohort.
    private static void ProbeDedicatedReplayContract(string root, Action<bool, string> check)
    {
        var worker = Path.Combine(root, "TradingFlow.Cli.exe");
        File.WriteAllText(worker, "synthetic parser fixture, never executable");
        var data = Path.Combine(root, "dedicated-data");
        Directory.CreateDirectory(data);
        var database = Path.Combine(data, "tradingflow.db");
        File.WriteAllText(database, "synthetic operator path, never opened by a worker");
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(worker)));
        string[] values = ["replay", "--worker-executable", worker, "--worker-sha256", digest, "--data-root", data,
            "--output-directory", Path.Combine(root, "dedicated-never-started"), "--operator-db", database,
            "--original-job", "11111111-1111-1111-1111-111111111111", "--request-sha256", new string('a', 64)];
        var launch = GuardedReplayLaunch.Parse(values);
        check(launch.Command.StopLatch == Path.Combine(data, "research", "worker-memory.stop.json"), "dedicated_replay_uses_stable_shared_latch");
        check(launch.Command.Arguments[0] == "backtest-prepared-replay" && launch.Command.Arguments.Length == 7,
            "dedicated_replay_pins_only_local_backtest_entry");
        using (launch.AcquireVerifiedWorker()) check(true, "dedicated_replay_worker_digest_verified");
        var oldJob = (string[])values.Clone();
        oldJob[12] = GuardedReplayLaunch.RetiredBroadJob.ToString("D").ToUpperInvariant();
        try { _ = GuardedReplayLaunch.Parse(oldJob); throw new InvalidOperationException("Retired broad source was accepted."); }
        catch (ArgumentException) { check(true, "retired_874_stock_original_job_refused"); }
        var oldRequest = (string[])values.Clone();
        oldRequest[14] = GuardedReplayLaunch.RetiredBroadRequest.ToUpperInvariant();
        try { _ = GuardedReplayLaunch.Parse(oldRequest); throw new InvalidOperationException("Retired broad replacement hash was accepted."); }
        catch (ArgumentException) { check(true, "retired_874_stock_request_hash_refused"); }
        File.AppendAllText(worker, "changed after approval");
        try { using var lease = launch.AcquireVerifiedWorker(); throw new InvalidOperationException("Changed worker was accepted."); }
        catch (InvalidDataException) { check(true, "dedicated_replay_changed_worker_refused"); }
        check(!Directory.Exists(launch.Command.OutputDirectory) && !File.Exists(launch.Command.StopLatch), "replay_preflight_tests_make_no_admission_or_worker_output");
    }

    // Lower limits are reachable only with this executable's fixed synthetic child, never a caller-supplied production command.
    internal static GuardCommand Command(string output, string latch, string mode, params string[] arguments)
    {
        var (executable, prefix) = SelfCommand();
        return new(executable, prefix.Concat(new[] { "--synthetic-child", mode }).Concat(arguments).ToArray(),
            AppContext.BaseDirectory, Path.GetFullPath(output), Path.GetFullPath(latch));
    }

    // Prefer the generated apphost, preserving the framework-dependent dotnet invocation when an apphost is unavailable.
    private static (string Executable, string[] Prefix) SelfCommand()
    {
        var apphost = Path.Combine(AppContext.BaseDirectory, "TradingFlow.ResearchWorkerGuard.exe");
        return File.Exists(apphost) ? (apphost, []) : (Environment.ProcessPath!, [Assembly.GetExecutingAssembly().Location]);
    }

    // Kill only an owned synthetic supervisor and verify Windows closes its job, kills its worker and leaves the restart latch.
    private static void ProbeSupervisorDeath(string root, Action<bool, string> check, Action<uint?, string> checkDead)
    {
        var output = Path.Combine(root, "supervisor-death");
        var latch = Path.Combine(root, "supervisor-death.latch.json");
        var (executable, prefix) = SelfCommand();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in prefix.Concat(new[] { "--synthetic-supervisor", output, latch })) start.ArgumentList.Add(argument);
        using var supervisor = Process.Start(start) ?? throw new IOException("Synthetic supervisor could not start.");
        var stdout = supervisor.StandardOutput.ReadToEndAsync();
        var stderr = supervisor.StandardError.ReadToEndAsync();
        uint? worker = null;
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 10_000 && !supervisor.HasExited)
            {
                var status = Path.Combine(output, "status.jsonl");
                if (File.Exists(status))
                {
                    using var input = new FileStream(status, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(input);
                    var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        JsonDocument record;
                        try { record = JsonDocument.Parse(line); } catch (JsonException) { continue; }
                        using (record)
                            if (record.RootElement.GetProperty("state").GetString() == "running")
                                worker = record.RootElement.GetProperty("workerProcessId").GetUInt32();
                    }
                    if (worker is not null) break;
                }
                Thread.Sleep(25);
            }
            check(worker is not null, "supervisor_death_probe_started_owned_worker");
            supervisor.Kill();
            check(supervisor.WaitForExit(5000), "owned_synthetic_supervisor_terminated");
            checkDead(worker, "kernel_kill_on_supervisor_death");
            check(File.Exists(latch), "supervisor_death_leaves_durable_stop_latch");
        }
        finally
        {
            if (!supervisor.HasExited) { supervisor.Kill(); supervisor.WaitForExit(5000); }
            File.WriteAllText(Path.Combine(root, "synthetic-supervisor.stdout.log"), stdout.GetAwaiter().GetResult());
            File.WriteAllText(Path.Combine(root, "synthetic-supervisor.stderr.log"), stderr.GetAwaiter().GetResult());
        }
    }
}
