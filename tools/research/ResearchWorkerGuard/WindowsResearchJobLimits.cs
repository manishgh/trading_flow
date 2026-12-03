using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TradingFlow.ResearchWorkerGuard;

/// <summary>Verifies the kernel containment of a dedicated research worker before it can claim an operator job.</summary>
internal static class WindowsResearchJobLimits
{
    internal const ulong LimitBytes = 3_000_000_000;
    internal const uint RequiredFlags = 0x100 | 0x2000 | 0x8; // process memory, kill-on-close, one active process

    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal nuint MinimumWorkingSet, MaximumWorkingSet;
        internal uint ActiveProcesses;
        internal nuint Affinity;
        internal uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters { internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal IoCounters Io;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(nint job, int information, out ExtendedLimits limits, uint size, nint returned);

    // A null handle queries this process's enclosing job. Environment settings alone cannot enable a queue claim.
    internal static void RequireCurrentProcess()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("A dedicated backtest requires the 64-bit Windows research supervisor.");
        if (!QueryInformationJobObject(0, 9, out var limits, (uint)Marshal.SizeOf<ExtendedLimits>(), 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not verify the research worker's Job Object.");
        // Windows reports the process commit cap in whole pages, rounded down.
        var kernelLimitBytes = LimitBytes - LimitBytes % (ulong)Environment.SystemPageSize;
        if ((limits.Basic.Flags & RequiredFlags) != RequiredFlags || limits.Basic.ActiveProcesses != 1 ||
            limits.ProcessMemory != kernelLimitBytes || (limits.Basic.Flags & (0x800 | 0x1000)) != 0)
            throw new InvalidOperationException($"Research supervisor limits differ from policy. Flags 0x{limits.Basic.Flags:x}, " +
                $"active process limit {limits.Basic.ActiveProcesses}, process cap {limits.ProcessMemory} bytes, expected {kernelLimitBytes} bytes.");
    }
}
