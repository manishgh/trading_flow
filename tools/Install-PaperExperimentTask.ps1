#requires -Version 5.1
<#
.SYNOPSIS
Registers one immutable paper experiment to resume at Windows startup.
.DESCRIPTION
Run in elevated Windows PowerShell 5.1 as the Windows user that owns the experiment.
The task uses that same user's limited S4U token, without a password or logon trigger.
S4U cannot unlock EFS/DPAPI secrets or authenticate to network shares. The worker's
paper credentials must already be available to this user without an interactive logon.
This script changes no account, file ACL, credential, run file or broker state and
does not start the task. Changed definitions require deliberate operator removal;
an existing identical task is verified and left untouched. -WhatIf never registers.
.EXAMPLE
.\Install-PaperExperimentTask.ps1 -TaskName 'TradingFlow.PaperExperiment.Basket1' -ExecutablePath 'C:\project\trading_flow\data\paper-experiment\basket1\publish\TradingFlow.PaperExperiment.exe' -RunFile 'C:\project\trading_flow\data\paper-experiment\basket1\run.json' -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)][string] $ExecutablePath,
    [Parameter(Mandatory = $true)][string] $RunFile,
    [ValidatePattern('^TradingFlow\.PaperExperiment(?:\.[A-Za-z0-9_-]+)?$')]
    [string] $TaskName = 'TradingFlow.PaperExperiment',
    [ValidatePattern('^S-1-5-21-[0-9-]+$')][string] $OwnerSid
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$dataRoot = 'C:\project\trading_flow\data\paper-experiment'
$taskPath = '\'

# Resolve only local experiment-owned files and reject redirects outside their tree.
function Resolve-ExperimentFile([string] $Path, [string] $ExpectedName) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path.IndexOfAny([char[]]"`r`n`"") -ge 0) {
        throw 'ExecutablePath and RunFile must be absolute local Windows paths without quotes or line breaks.'
    }
    $fullPath = [IO.Path]::GetFullPath($Path)
    if (-not $fullPath.StartsWith($dataRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path must be inside $dataRoot."
    }
    if ([IO.Path]::GetFileName($fullPath) -ine $ExpectedName) {
        throw "Expected file name $ExpectedName."
    }
    $relative = $fullPath.Substring($dataRoot.Length + 1)
    if ($relative.Split('\').Count -lt 2) { throw 'Use a separate per-experiment directory.' }
    $item = Get-Item -LiteralPath $fullPath -Force
    if ($item.PSIsContainer) { throw "Expected a file: $fullPath" }
    $ancestor = $fullPath
    while ($ancestor) {
        $entry = Get-Item -LiteralPath $ancestor -Force
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Reparse points are not allowed in an installed experiment path: $ancestor"
        }
        $ancestor = [IO.Path]::GetDirectoryName($ancestor)
    }
    return $fullPath
}

# Escape paths into XML text; no shell or PowerShell evaluates the task arguments.
function ConvertTo-XmlText([string] $Value) {
    return [Security.SecurityElement]::Escape($Value)
}

# Find only the exact root-folder name; enumeration failures must prevent registration.
function Find-ExperimentTask {
    return @(Get-ScheduledTask -ErrorAction Stop | Where-Object {
        $_.TaskPath -eq $taskPath -and $_.TaskName -eq $TaskName
    })
}

# Compare every requested policy and reject extra triggers/actions/principals after readback.
function Assert-TaskDefinition([xml] $Actual, [xml] $Expected) {
    $actualNs = New-Object Xml.XmlNamespaceManager($Actual.NameTable)
    $actualNs.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    $expectedNs = New-Object Xml.XmlNamespaceManager($Expected.NameTable)
    $expectedNs.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    # Scheduler omits these schema defaults on export. An explicit conflicting value still fails.
    $exportDefaults = @{
        '/t:Task/t:Triggers/t:BootTrigger/t:Enabled' = 'true'
        '/t:Task/t:Settings/t:Enabled' = 'true'
        '/t:Task/t:Settings/t:RunOnlyIfNetworkAvailable' = 'false'
        '/t:Task/t:Principals/t:Principal/t:RunLevel' = 'LeastPrivilege'
    }
    foreach ($group in @('Triggers', 'Actions', 'Principals')) {
        $query = '/t:Task/t:' + $group + '/*'
        if ($Actual.SelectNodes($query, $actualNs).Count -ne 1) {
            throw "Task '$TaskName' has unexpected $group; this definition cannot be accepted."
        }
    }
    foreach ($node in $Expected.SelectNodes('//*[not(*)]', $expectedNs)) {
        $segments = New-Object 'System.Collections.Generic.List[string]'
        $cursor = $node
        while ($cursor -is [Xml.XmlElement]) {
            $segments.Insert(0, 't:' + $cursor.LocalName)
            $cursor = $cursor.ParentNode
        }
        $query = '/' + ($segments -join '/')
        $matches = $Actual.SelectNodes($query, $actualNs)
        if ($matches.Count -eq 0 -and $exportDefaults[$query] -ceq $node.InnerText) {
            $parentQuery = $query.Substring(0, $query.LastIndexOf('/'))
            if ($Actual.SelectNodes($parentQuery, $actualNs).Count -eq 1) { continue }
        }
        if ($matches.Count -ne 1 -or $matches[0].InnerText -cne $node.InnerText) {
            throw "Task '$TaskName' differs at $query; this definition cannot be accepted."
        }
    }
    if ($Actual.SelectSingleNode('/t:Task/t:Actions', $actualNs).GetAttribute('Context') -cne 'PaperUser') {
        throw "Task '$TaskName' has an unexpected principal context; this definition cannot be accepted."
    }
}

$exe = Resolve-ExperimentFile $ExecutablePath 'TradingFlow.PaperExperiment.exe'
$run = Resolve-ExperimentFile $RunFile 'run.json'
$exeExperiment = $exe.Substring($dataRoot.Length + 1).Split('\')[0]
$runExperiment = $run.Substring($dataRoot.Length + 1).Split('\')[0]
if ($exeExperiment -ine $runExperiment) { throw 'Executable and run file must belong to the same experiment directory.' }
$null = Get-Content -LiteralPath $run -Raw | ConvertFrom-Json
# PowerShell 5.1 propagates WhatIf into Get-FileHash's internal pipeline. Read bytes directly for both modes.
function Get-ReviewDigest([string] $File) {
    $stream = [IO.File]::OpenRead($File)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
}
$hash = Get-ReviewDigest $run
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
# With UAC, bind the limited worker to the initiating user even if a different admin consents.
if ($OwnerSid) { $sid = ([Security.Principal.SecurityIdentifier]::new($OwnerSid)).Value }
$workingDirectory = [IO.Path]::GetDirectoryName($exe)
$arguments = '--watch --run-file "' + $run + '" --run-sha256 ' + $hash
$description = 'TradingFlow.PaperExperiment.Boot/v1; run=' + $run + '; sha256=' + $hash
$xmlText = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>$(ConvertTo-XmlText $description)</Description></RegistrationInfo>
  <Triggers><BootTrigger><Enabled>true</Enabled><Delay>PT30S</Delay></BootTrigger></Triggers>
  <Principals><Principal id="PaperUser"><UserId>$sid</UserId><LogonType>S4U</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <Enabled>true</Enabled><Hidden>true</Hidden><ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>
  </Settings>
  <Actions Context="PaperUser"><Exec><Command>$(ConvertTo-XmlText $exe)</Command><Arguments>$(ConvertTo-XmlText $arguments)</Arguments><WorkingDirectory>$(ConvertTo-XmlText $workingDirectory)</WorkingDirectory></Exec></Actions>
</Task>
"@
[xml] $desired = $xmlText
$existing = @(Find-ExperimentTask)
if ($existing.Count -gt 0) {
    [xml] $installed = Export-ScheduledTask -TaskName $TaskName -TaskPath $taskPath -ErrorAction Stop
    Assert-TaskDefinition $installed $desired
    [pscustomobject]@{ TaskName = $TaskName; TaskPath = $taskPath; Status = 'VerifiedExisting'; UserSid = $sid; RunFileSha256 = $hash }
    return
}
if (-not $PSCmdlet.ShouldProcess($TaskName, 'Register same-user limited S4U Windows startup paper worker')) {
    [pscustomobject]@{ TaskName = $TaskName; TaskPath = $taskPath; Status = 'NotRegistered'; UserSid = $sid; RunFileSha256 = $hash }
    return
}
if ((Get-ReviewDigest $run) -cne $hash) {
    throw 'The run file changed during installation; no task was registered.'
}
# No -Force: an intervening name collision must fail instead of replacing any task.
try {
    $null = Register-ScheduledTask -TaskName $TaskName -TaskPath $taskPath -Xml $xmlText -ErrorAction Stop
} catch {
    throw "Task registration failed. Use elevated Windows PowerShell as the same owning user; no account or ACL changes were attempted. $($_.Exception.Message)"
}
try {
    [xml] $readback = Export-ScheduledTask -TaskName $TaskName -TaskPath $taskPath -ErrorAction Stop
    Assert-TaskDefinition $readback $desired
} catch {
    throw "Task '$TaskName' was registered, but readback verification failed. Inspect its definition before relying on startup; no task was started or automatically removed. $($_.Exception.Message)"
}
[pscustomobject]@{ TaskName = $TaskName; TaskPath = $taskPath; Status = 'RegisteredAndVerified'; UserSid = $sid; RunFileSha256 = $hash }
