using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TradingFlow.ResearchWorkerGuard;

internal sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    // Wrap exactly one non-inherited native owner handle; disposing the job handle kills its remaining worker.
    internal KernelHandle(nint value) : base(true) => SetHandle(value);
    // Close native handles on success, exceptions and normal cancellation.
    protected override bool ReleaseHandle() => NativeWindows.CloseHandle(handle);
}

internal static class NativeWindows
{
    internal const uint Suspended = 4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;
    internal const uint WaitTimeout = 258, Infinite = 0xffffffff, CommitLimitMessage = 9;

    [StructLayout(LayoutKind.Sequential)]
    internal struct CompletionAssociation { internal nint Key, Port; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct NotificationLimits
    {
        internal ulong IoReadLimit, IoWriteLimit;
        internal long JobTimeLimit;
        internal ulong JobMemoryLimit;
        internal uint RateTolerance, RateInterval, Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct LimitViolation
    {
        internal uint Flags, ViolatedFlags;
        internal ulong IoRead, IoReadLimit, IoWrite, IoWriteLimit;
        internal long JobTime, JobTimeLimit;
        internal ulong JobMemory, JobMemoryLimit;
        internal uint RateTolerance, RateToleranceLimit;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct StartupInfo
    {
        internal uint Size;
        internal nint Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal ushort Show, ReservedLength;
        internal nint ReservedBytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx { internal StartupInfo Startup; internal nint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInfo { internal nint Process, Thread; internal uint ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatus
    {
        internal uint Length, Load;
        internal ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessMemory
    {
        internal uint Size, PageFaults;
        internal nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool, PageFile, PeakPageFile, Private;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern nint CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(KernelHandle job, int information, ref WindowsResearchJobLimits.ExtendedLimits value, uint length);
    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)] internal static extern bool SetCompletionPort(KernelHandle job, int information, ref CompletionAssociation value, uint length);
    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)] internal static extern bool SetNotificationLimits(KernelHandle job, int information, ref NotificationLimits value, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool QueryInformationJobObject(KernelHandle job, int information, out LimitViolation value, uint length, nint returnedLength);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AssignProcessToJobObject(KernelHandle job, KernelHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool IsProcessInJob(KernelHandle process, KernelHandle job, out bool result);
    [DllImport("kernel32.dll", EntryPoint = "IsProcessInJob", SetLastError = true)] internal static extern bool IsInAnyJob(nint process, nint job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateJobObject(KernelHandle job, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(KernelHandle process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(KernelHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(KernelHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetExitCodeProcess(KernelHandle process, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint CreateIoCompletionPort(nint file, nint existing, nuint key, uint threads);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetQueuedCompletionStatus(KernelHandle port, out uint message, out nuint key, out nint processId, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint length, nint previous, nint returned);
    [DllImport("kernel32.dll")] internal static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern bool CreateProcessW(string application, StringBuilder command, nint processAttributes, nint threadAttributes, bool inheritHandles, uint flags, nint environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("psapi.dll", SetLastError = true)] internal static extern bool GetProcessMemoryInfo(KernelHandle process, ref ProcessMemory memory, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint VirtualAlloc(nint address, nuint bytes, uint type, uint protection);

    // Preserve the failed Win32 operation without exposing the worker's secret-bearing command line.
    internal static void Require(bool result, string operation)
    {
        if (!result) throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }

    // Inspect the real host before process creation and on every monitor tick.
    internal static MemorySample Sample(KernelHandle? process = null)
    {
        var host = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        Require(GlobalMemoryStatusEx(ref host), "Read physical RAM counters");
        var memory = new ProcessMemory { Size = (uint)Marshal.SizeOf<ProcessMemory>() };
        if (process is not null) Require(GetProcessMemoryInfo(process, ref memory, memory.Size), "Read owned worker memory counters");
        return new(host.TotalPhysical, host.AvailablePhysical, (ulong)memory.Private, (ulong)memory.WorkingSet);
    }
}
