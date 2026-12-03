using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TradingFlow.ResearchWorkerGuard;

internal static class WorkerSupervisor
{
    // Quote Windows argv without a shell, including empty arguments, embedded quotes and trailing backslashes.
    internal static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            result.Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    // Apply kernel limits before the child can execute and fail closed on monitor, launch or ownership errors.
    internal static GuardOutcome Run(GuardCommand command, GuardPolicy policy, CancellationToken cancellation,
        Func<MemorySample, MemorySample>? syntheticHostSample = null)
    {
        Directory.CreateDirectory(command.OutputDirectory);
        using var statusStream = new FileStream(Path.Combine(command.OutputDirectory, "status.jsonl"), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        using var status = new StreamWriter(statusStream, new UTF8Encoding(false));
        using var latch = new StopLatchOwner(command.StopLatch);
        KernelHandle? process = null;
        KernelHandle? thread = null;
        KernelHandle? job = null;
        uint? pid = null;
        ulong peakPrivate = 0, peakWorkingSet = 0;
        var resumed = false;
        var assigned = false;
        string reason;
        uint? workerExit = null;
        var exit = 125;
        try
        {
            if (File.Exists(command.StopLatch)) throw new InvalidOperationException("durable_stop_latch_exists");
            var preflight = NativeWindows.Sample();
            if (syntheticHostSample is not null) preflight = syntheticHostSample(preflight);
            WriteStatus("preflight", null, preflight);
            if (GuardPolicy.PhysicalLimitReached(preflight.TotalPhysicalBytes, preflight.AvailablePhysicalBytes))
                throw new InvalidOperationException("system_physical_ram_at_or_above_90_percent");
            cancellation.ThrowIfCancellationRequested();
            latch.Activate();
            using var executableLease = new FileStream(command.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var stdout = File.OpenHandle(Path.Combine(command.OutputDirectory, "stdout.log"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            using var stderr = File.OpenHandle(Path.Combine(command.OutputDirectory, "stderr.log"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            using var stdin = File.OpenHandle("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var attributes = new StartupHandles(stdin, stdout, stderr);
            job = new(NativeWindows.CreateJobObjectW(0, null));
            if (job.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Create owned Job Object");
            // ACTIVE_PROCESS=1 forbids a second worker or an unmonitored descendant; breakaway is never enabled.
            var limits = new WindowsResearchJobLimits.ExtendedLimits { Basic = new() { Flags = WindowsResearchJobLimits.RequiredFlags, ActiveProcesses = 1 },
                ProcessMemory = (nuint)policy.CommitBytes };
            NativeWindows.Require(NativeWindows.SetInformationJobObject(job, 9, ref limits,
                (uint)Marshal.SizeOf<WindowsResearchJobLimits.ExtendedLimits>()), "Set kernel process memory and lifetime limits");
            using var port = new KernelHandle(NativeWindows.CreateIoCompletionPort(-1, 0, 0, 1));
            if (port.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Create Job Object completion port");
            var association = new NativeWindows.CompletionAssociation { Key = 1, Port = port.DangerousGetHandle() };
            NativeWindows.Require(NativeWindows.SetCompletionPort(job, 7, ref association,
                (uint)Marshal.SizeOf<NativeWindows.CompletionAssociation>()), "Associate memory-limit notification port");
            // Ordinary PROCESS_MEMORY_LIMIT messages are advisory. This class guarantees notification on crossing the
            // one-page safety margin; the exact process hard cap still rejects every allocation beyond the approved maximum.
            var notificationLimits = new NativeWindows.NotificationLimits { Flags = 0x200, JobMemoryLimit = policy.CommitNotificationBytes };
            NativeWindows.Require(NativeWindows.SetNotificationLimits(job, 12, ref notificationLimits,
                (uint)Marshal.SizeOf<NativeWindows.NotificationLimits>()), "Set guaranteed committed-memory notification");
            var startup = attributes.Info;
            var line = new StringBuilder(String.Join(" ", new[] { command.Executable }.Concat(command.Arguments).Select(Quote)));
            if (line.Length >= 32767) throw new ArgumentException("Windows worker command line exceeds its supported length.");
            NativeWindows.Require(NativeWindows.CreateProcessW(command.Executable, line, 0, 0, true,
                NativeWindows.Suspended | NativeWindows.UnicodeEnvironment | NativeWindows.ExtendedStartup | NativeWindows.NoWindow,
                0, command.WorkingDirectory, ref startup, out var child), "Create exact worker suspended");
            process = new(child.Process);
            thread = new(child.Thread);
            pid = child.ProcessId;
            NativeWindows.Require(NativeWindows.AssignProcessToJobObject(job, process), "Assign suspended worker to its memory-limited job");
            assigned = true;
            NativeWindows.Require(NativeWindows.IsProcessInJob(process, job, out var owned) && owned, "Verify worker Job Object membership");
            WriteStatus("assigned_suspended", null, NativeWindows.Sample(process));
            cancellation.ThrowIfCancellationRequested();
            if (NativeWindows.ResumeThread(thread) == uint.MaxValue)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Resume memory-limited worker");
            resumed = true;
            WriteStatus("running", null, NativeWindows.Sample(process));
            var elapsed = Stopwatch.StartNew();
            long lastReport = 0;
            while (true)
            {
                if (cancellation.IsCancellationRequested) { reason = "operator_cancelled"; exit = 130; break; }
                var memoryLimitNotification = false;
                var waitMilliseconds = policy.PollMilliseconds;
                while (true)
                {
                    var notification = NativeWindows.GetQueuedCompletionStatus(port, out var message, out var key, out var messagePid, waitMilliseconds);
                    if (!notification)
                    {
                        if (Marshal.GetLastWin32Error() != NativeWindows.WaitTimeout)
                            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Receive Job Object memory notifications");
                        break;
                    }
                    memoryLimitNotification |= key == 1 && message == NativeWindows.CommitLimitMessage && (uint)messagePid == pid;
                    if (key == 1 && message == 11)
                    {
                        NativeWindows.Require(NativeWindows.QueryInformationJobObject(job, 13, out var violation,
                            (uint)Marshal.SizeOf<NativeWindows.LimitViolation>(), 0), "Verify guaranteed committed-memory violation");
                        if ((violation.ViolatedFlags & 0x200) == 0)
                            throw new IOException("Unexpected Job Object notification did not prove a committed-memory violation.");
                        WriteStatus("guaranteed_commit_notification", "process_commit_limit", null,
                            new { committedBytes = violation.JobMemory, notificationLimitBytes = violation.JobMemoryLimit });
                        memoryLimitNotification = true;
                    }
                    waitMilliseconds = 0;
                }
                if (memoryLimitNotification)
                {
                    WriteStatus("kernel_limit_notification", "process_commit_limit", null, new { message = NativeWindows.CommitLimitMessage });
                    reason = "process_commit_limit"; exit = 137; break;
                }
                var wait = NativeWindows.WaitForSingleObject(process, 0);
                if (wait == 0)
                {
                    NativeWindows.Require(NativeWindows.GetExitCodeProcess(process, out var code), "Read owned worker exit status");
                    workerExit = code;
                    reason = code == 0 ? "completed" : "worker_failed";
                    exit = code == 0 ? 0 : 1;
                    break;
                }
                if (wait != NativeWindows.WaitTimeout) throw new IOException("Owned worker exit wait failed.");
                var sample = NativeWindows.Sample(process);
                if (syntheticHostSample is not null) sample = syntheticHostSample(sample);
                peakPrivate = Math.Max(peakPrivate, sample.PrivateBytes);
                peakWorkingSet = Math.Max(peakWorkingSet, sample.WorkingSetBytes);
                var stop = policy.StopReason(sample);
                if (stop is not null) { reason = stop; exit = 137; WriteStatus("limit_reached", reason, sample); break; }
                if (policy.SyntheticDeadlineMilliseconds is { } deadline && elapsed.ElapsedMilliseconds >= deadline)
                    throw new TimeoutException("Synthetic test worker did not reach its expected limit.");
                if (elapsed.ElapsedMilliseconds - lastReport >= 1000)
                {
                    WriteStatus("running", null, sample);
                    lastReport = elapsed.ElapsedMilliseconds;
                }
            }
        }
        catch (Exception exception)
        {
            reason = exception is OperationCanceledException ? "operator_cancelled" :
                exception.Message == "durable_stop_latch_exists" ? "durable_stop_latch_exists" :
                exception.Message == "system_physical_ram_at_or_above_90_percent" ? exception.Message : "supervisor_failed_closed";
            exit = reason == "operator_cancelled" ? 130 : reason == "system_physical_ram_at_or_above_90_percent" ? 137 : 125;
            // Preserve the operation and exception type without printing potentially authenticated worker arguments.
            WriteStatus("failure", reason, null, new { type = exception.GetType().Name, operation = exception is System.ComponentModel.Win32Exception native ? native.Message : null });
        }
        finally
        {
            try
            {
                if (process is not null && !process.IsInvalid)
                {
                    // Even assignment failure leaves only our suspended process; never enumerate or kill unrelated processes.
                    if (assigned && job is not null) NativeWindows.Require(NativeWindows.TerminateJobObject(job, 137), "Terminate owned worker job");
                    else NativeWindows.Require(NativeWindows.TerminateProcess(process, 137), "Terminate unassigned suspended worker");
                    if (NativeWindows.WaitForSingleObject(process, 10_000) != 0)
                        throw new IOException("Owned worker did not terminate; Job Object handle is being closed fail-closed.");
                    if (workerExit is null && NativeWindows.GetExitCodeProcess(process, out var terminatedCode)) workerExit = terminatedCode;
                }
            }
            finally
            {
                thread?.Dispose();
                process?.Dispose();
                job?.Dispose();
            }
        }
        var outcome = new GuardOutcome(reason, exit, workerExit, pid, peakPrivate, peakWorkingSet);
        latch.Finish(outcome);
        WriteStatus("terminal", reason, null, new { outcome, assignedBeforeResume = assigned && resumed });
        return outcome;

        // Flush independent supervisor evidence after each lifecycle transition and once per second while running.
        void WriteStatus(string state, string? stopReason, MemorySample? sample, object? detail = null)
        {
            var value = JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, state, reason = stopReason, workerProcessId = pid,
                committedMemoryLimitBytes = policy.CommitBytes, residentLimitBytes = policy.ResidentBytes,
                guaranteedCommitNotificationBytes = policy.CommitNotificationBytes,
                systemPhysicalLimitPercent = 90, argumentsSha256 = command.ArgumentsSha256(), sample, detail });
            status.WriteLine(value);
            status.Flush();
            statusStream.Flush(true);
            Console.WriteLine(value);
        }
    }

    private sealed class StopLatchOwner(string path) : IDisposable
    {
        private FileStream? stream;
        private bool completed;

        // Install durable stop state before creating a worker; supervisor death leaves it latched instead of permitting restart.
        internal void Activate()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            stream = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
            JsonSerializer.Serialize(stream, new { schemaVersion = 1, atUtc = DateTimeOffset.UtcNow, reason = "supervisor_active_or_interrupted" });
            stream.Flush(true);
        }

        // Retain explicit terminal stop reasons; only a normally completed worker authorizes releasing this invocation's pending latch.
        internal void Finish(GuardOutcome outcome)
        {
            if (stream is null)
            {
                if (File.Exists(path)) return;
                Activate();
            }
            stream!.Position = 0;
            stream.SetLength(0);
            JsonSerializer.Serialize(stream, new { schemaVersion = 1, stoppedAtUtc = DateTimeOffset.UtcNow, outcome });
            stream.Flush(true);
            completed = outcome.Reason == "completed";
        }

        // Failed, cancelled or interrupted starts keep their durable latch; release only the successful invocation's own transient sentinel.
        public void Dispose()
        {
            stream?.Dispose();
            if (completed) File.Delete(path);
        }
    }

    private sealed class StartupHandles : IDisposable
    {
        private nint list, handles;
        private bool initialized;
        internal NativeWindows.StartupInfoEx Info { get; }

        // Inherit only these three handles; Job Object ownership, secrets and other supervisor handles cannot escape into the child.
        internal StartupHandles(SafeFileHandle stdin, SafeFileHandle stdout, SafeFileHandle stderr)
        {
            try
            {
                foreach (var handle in new[] { stdin, stdout, stderr }) NativeWindows.Require(NativeWindows.SetHandleInformation(handle, 1, 1), "Mark explicit child standard handle inheritable");
                nuint size = 0;
                _ = NativeWindows.InitializeProcThreadAttributeList(0, 1, 0, ref size);
                if (size == 0) throw new IOException("Windows did not supply a startup attribute-list size.");
                list = Marshal.AllocHGlobal(checked((int)size));
                NativeWindows.Require(NativeWindows.InitializeProcThreadAttributeList(list, 1, 0, ref size), "Initialize explicit handle inheritance");
                initialized = true;
                handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
                Marshal.Copy(new[] { stdin.DangerousGetHandle(), stdout.DangerousGetHandle(), stderr.DangerousGetHandle() }, 0, handles, 3);
                NativeWindows.Require(NativeWindows.UpdateProcThreadAttribute(list, 0, 0x20002, handles, (nuint)(IntPtr.Size * 3), 0, 0), "Restrict inherited handles");
                Info = new() { Startup = new() { Size = (uint)Marshal.SizeOf<NativeWindows.StartupInfoEx>(), Flags = 0x100,
                    Input = stdin.DangerousGetHandle(), Output = stdout.DangerousGetHandle(), Error = stderr.DangerousGetHandle() }, Attributes = list };
            }
            catch { Dispose(); throw; }
        }

        // Release only the supervisor's temporary startup metadata, never the worker's inherited standard streams.
        public void Dispose()
        {
            if (list != 0) { if (initialized) NativeWindows.DeleteProcThreadAttributeList(list); Marshal.FreeHGlobal(list); list = 0; initialized = false; }
            if (handles != 0) { Marshal.FreeHGlobal(handles); handles = 0; }
        }
    }
}
