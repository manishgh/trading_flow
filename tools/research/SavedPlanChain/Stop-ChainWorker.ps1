[CmdletBinding()]
param([Parameter(Mandatory)][int]$WorkerId,[Parameter(Mandatory)][string]$WorkerDll,[switch]$InspectOnly)
$ErrorActionPreference='Stop'
# Run only in a dedicated helper process. A console signal is broadcast to its group.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WorkerConsole {
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint GetConsoleProcessList([Out] uint[] ids, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
}
'@
$worker=Get-CimInstance Win32_Process -Filter "ProcessId=$WorkerId"
$pattern='(?i)\s+"?'+[regex]::Escape([IO.Path]::GetFullPath($WorkerDll))+'"?\s+--urls\s+http://127\.0\.0\.1:10088\s*$'
if (!$worker -or $worker.Name -ne 'dotnet.exe' -or $worker.CommandLine -notmatch $pattern) {throw 'Unexpected worker identity.'}
$allowed=@($PID,$WorkerId)
$parent=Get-CimInstance Win32_Process -Filter "ProcessId=$($worker.ParentProcessId)"
if ($parent.Name -eq 'cmd.exe' -and $parent.CommandLine -match '(?i)\\tradingflow-site\\run-dotnet\.cmd') {
    $allowed+=$parent.ProcessId
    $grandparent=Get-CimInstance Win32_Process -Filter "ProcessId=$($parent.ParentProcessId)"
    if ($grandparent.Name -eq 'powershell.exe' -and $grandparent.CommandLine -match '(?i)\\tradingflow-site\\start-site\.ps1') {$allowed+=$grandparent.ProcessId}
}
$null=[WorkerConsole]::FreeConsole()
if (![WorkerConsole]::AttachConsole($WorkerId)) {throw "Cannot attach to the worker console (Win32 $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."}
try {
    $ids=[uint32[]]::new(32)
    $count=[WorkerConsole]::GetConsoleProcessList($ids, $ids.Length)
    if ($count -lt 2 -or $count -gt $ids.Length) {throw 'Cannot identify all attached console processes.'}
    $members=$ids[0..($count-1)]
    if ($WorkerId -notin $members -or @($members | Where-Object {$_ -notin $allowed}).Count) {throw 'The console contains a process outside the verified site launch.'}
    if (!$InspectOnly) {
        if (![WorkerConsole]::SetConsoleCtrlHandler([IntPtr]::Zero,$true) -or ![WorkerConsole]::GenerateConsoleCtrlEvent(0,0)) {throw 'The worker did not accept a console shutdown signal.'}
        Start-Sleep -Milliseconds 500
    }
} finally { $null=[WorkerConsole]::FreeConsole() }
