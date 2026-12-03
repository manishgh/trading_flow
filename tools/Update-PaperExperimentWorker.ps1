#requires -Version 5.1
<#
.SYNOPSIS
Hands one manually running paper worker to reviewed binaries without changing its boot task.
.DESCRIPTION
All hashes are operator review inputs, never inferred approvals. The caller supplies a fresh
closed-market broker observation. WhatIf performs only local checks. The task must be Ready;
this helper never registers, disables, starts or replaces a scheduled task. Prior binaries,
stdout/stderr and the handover report remain in the experiment's deployment-backups directory.
This is a one-time promotion before 00:00 UTC on the initial entry's New York date.
Later rolling cohorts require a separate recovery procedure; they may never revert to one-shot.
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)][string] $ExecutablePath,
    [Parameter(Mandatory = $true)][string] $SourcePublishDirectory,
    [Parameter(Mandatory = $true)][string] $RunFile,
    [Parameter(Mandatory = $true)][string] $MandateFile,
    [Parameter(Mandatory = $true)][string] $ExpectedTaskXmlFile,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $ExpectedTaskXmlSha256,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $ExpectedRunSha256,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $ExpectedMandateSha256,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $ExpectedOldDllSha256,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $ExpectedNewDllSha256,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $ExpectedNewExeSha256,
    [Parameter(Mandatory = $true)][ValidateRange(1, 2147483647)][int] $ExpectedOldProcessId,
    [Parameter(Mandatory = $true)][DateTimeOffset] $ConfirmedClosedMarketUtc,
    [ValidatePattern('^TradingFlow\.PaperExperiment(?:\.[A-Za-z0-9_-]+)?$')]
    [string] $TaskName = 'TradingFlow.PaperExperiment',
    [ValidateRange(2, 180)][int] $StartupTimeoutSeconds = 60
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$dataRoot = 'C:\project\trading_flow\data\paper-experiment'
$packageNames = @('TradingFlow.PaperExperiment.exe', 'TradingFlow.PaperExperiment.dll',
    'TradingFlow.PaperExperiment.deps.json', 'TradingFlow.PaperExperiment.runtimeconfig.json', 'TradingFlow.PaperExperiment.pdb')

# Resolve existing local paths without accepting symlinks, junctions, or another experiment.
function Resolve-OwnedPath([string] $Path) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path.IndexOfAny([char[]]"`r`n`"") -ge 0) { throw 'Expected an absolute local path without quotes or line breaks.' }
    $full = [IO.Path]::GetFullPath($Path)
    if (-not $full.StartsWith($dataRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Path must be inside $dataRoot." }
    $cursor = $full
    while ($cursor) {
        $entry = Get-Item -LiteralPath $cursor -Force
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Reparse point rejected: $cursor" }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
    return $full
}

# Hash bytes directly so WhatIf does not suppress Get-FileHash's internal pipeline.
function Get-Digest([string] $Path) {
    $stream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
}

# Fail before a process or file change if a reviewed artifact no longer matches.
function Assert-Digest([string] $Path, [string] $Expected) {
    if ((Get-Digest $Path) -ine $Expected) { throw "Reviewed hash differs: $Path" }
}

# Ignore serialization whitespace, while retaining every task element, attribute and value.
function Normalize-TaskXml([string] $Text) {
    $document = New-Object Xml.XmlDocument
    $document.PreserveWhitespace = $false
    $document.LoadXml($Text)
    return $document.OuterXml
}

# The existing limited boot definition is a fixed boundary, including its owner and arguments.
function Assert-BootTask {
    $task = @(Get-ScheduledTask -TaskName $TaskName -TaskPath '\' -ErrorAction Stop)
    if ($task.Count -ne 1 -or $task[0].State -ne 'Ready') { throw 'Boot task must exist exactly once and be Ready; a task-owned process cannot be handed over here.' }
    $actual = Export-ScheduledTask -TaskName $TaskName -TaskPath '\' -ErrorAction Stop
    if ((Normalize-TaskXml $actual) -cne $script:expectedTaskXml) { throw 'Boot task differs from the pinned prior registration.' }
    $result = & (Join-Path $PSScriptRoot 'Install-PaperExperimentTask.ps1') -ExecutablePath $script:exe -RunFile $script:run -TaskName $TaskName -WhatIf
    if ($result.Status -ne 'VerifiedExisting' -or $result.RunFileSha256 -ine $ExpectedRunSha256) { throw 'Existing boot task did not pass its original installer checks.' }
}

# Find all workers referring to this anchor, including a conflicting executable or dotnet host.
function Get-AnchorProcesses {
    return @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
        ($_.Name -ieq 'TradingFlow.PaperExperiment.exe' -or
            ($_.Name -ieq 'dotnet.exe' -and $_.CommandLine -match 'TradingFlow\.PaperExperiment\.dll')) -and
        $_.CommandLine -and $_.CommandLine.IndexOf($script:run, [StringComparison]::OrdinalIgnoreCase) -ge 0
    })
}

# Only the exact approved apphost and original pinned arguments may be stopped or accepted.
function Assert-Worker($Process, [int] $ExpectedId) {
    if ($Process.ProcessId -ne $ExpectedId -or $Process.ExecutablePath -ine $script:exe) { throw 'Unexpected worker identity; no unrelated process may be stopped.' }
    $exePattern = '(?i:' + [regex]::Escape($script:exe) + ')'
    $runPattern = '(?i:' + [regex]::Escape($script:run) + ')'
    $hashPattern = '(?i:' + [regex]::Escape($ExpectedRunSha256) + ')'
    $pattern = '^(?:"' + $exePattern + '"|' + $exePattern + ') --watch --run-file "' + $runPattern + '" --run-sha256 ' + $hashPattern + '$'
    if ($Process.CommandLine.TrimEnd([char[]]" `t") -cnotmatch $pattern) { throw 'Worker command line differs from the pinned original launch.' }
}

# Closed-market approval expires quickly and is checked again immediately before stopping.
function Assert-ClosedMarketObservation {
    $age = ([DateTimeOffset]::UtcNow - $ConfirmedClosedMarketUtc.ToUniversalTime()).TotalSeconds
    if ($age -lt -5 -or $age -gt 60) { throw 'A closed-market broker clock observation from the last 60 seconds is required.' }
}

# Refuse a changed or advanced manifest even when an older snapshot still shows the anchor.
function Assert-AnchorManifest([string] $Path) {
    $history = Get-Content -LiteralPath (Resolve-OwnedPath $Path) -Raw | ConvertFrom-Json
    $cycles = @($history.Cycles)
    if ($history.MandateSha256 -ine $ExpectedMandateSha256 -or $cycles.Count -ne 1 -or
        $history.InitialSleeveUsd -ne 10000 -or $history.CashUsd -ne 10000) {
        throw 'Rolling history has advanced or differs from the initial mandate; one-shot rollback is forbidden.'
    }
    $cycle = $cycles[0]
    if ($cycle.Status -cne 'active' -or $cycle.Spec.DecisionHash -cne $script:initialReview.DecisionHash -or
        ([DateTimeOffset]$cycle.Entry) -ne $script:initialEntry -or
        ([DateTimeOffset]$cycle.Exit) -ne $script:initialExit -or
        ([DateTimeOffset]$cycle.Spec.Entry) -ne $script:initialEntry -or
        ([DateTimeOffset]$cycle.Spec.Exit) -ne $script:initialExit -or
        [IO.Path]::GetFullPath($cycle.Spec.StateDirectory) -ine $script:stateDirectory) {
        throw 'Rolling manifest contains a non-anchor cycle; one-shot rollback is forbidden.'
    }
}

# Bound both promotion and rollback to the empty initial cohort, far before its first open.
function Assert-InitialPromotionWindow {
    if ([DateTimeOffset]::UtcNow -ge $script:promotionCutoff) {
        throw 'One-time handover expired at 00:00 UTC on the initial entry New York date; one-shot rollback is forbidden.'
    }
    Assert-Digest $script:initialReview.DecisionPath $script:initialReview.DecisionFileSha256
    Assert-Digest $script:run $ExpectedRunSha256
    Assert-Digest $script:mandate $ExpectedMandateSha256
    if (Test-Path -LiteralPath $script:rollingStateDirectory) {
        $null = Resolve-OwnedPath $script:rollingStateDirectory
        foreach ($name in @('cycles', 'adopted-receipts')) {
            if (Test-Path -LiteralPath (Join-Path $script:rollingStateDirectory $name)) {
                throw 'Non-anchor rolling evidence exists; one-shot rollback is forbidden.'
            }
        }
        $manifest = Join-Path $script:rollingStateDirectory 'rolling-manifest.json'
        $evidence = @(Get-ChildItem -LiteralPath $script:rollingStateDirectory -Force | Where-Object { $_.Name -like 'rolling-manifest.json*' -and $_.Name -ne 'rolling-manifest.json.lock' })
        if ($evidence.Count -gt 0 -and -not (Test-Path -LiteralPath $manifest)) {
            throw 'Rolling manifest is missing while durable evidence exists; one-shot rollback is forbidden.'
        }
        foreach ($file in $evidence) { Assert-AnchorManifest $file.FullName }
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $anchorDigest = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($script:initialReview.DecisionHash))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
    foreach ($file in @(Get-ChildItem -LiteralPath $script:stateDirectory -Force | Where-Object { $_.Name -like 'state-*' -or $_.Name -like 'completed-*' })) {
        if (-not $file.Name.StartsWith('state-' + $anchorDigest + '.json', [StringComparison]::Ordinal)) {
            throw 'Non-anchor or completed paper state exists; one-shot rollback is forbidden.'
        }
        $paper = Get-Content -LiteralPath (Resolve-OwnedPath $file.FullName) -Raw | ConvertFrom-Json
        if ($paper.Completed -or $paper.EntryClosed -or @($paper.Orders).Count -ne 0) {
            throw 'Initial paper cohort already has order or completion evidence; one-shot rollback is forbidden.'
        }
    }
}

# Launch hidden as the current limited user, retaining diagnostics for this exact attempt.
function Start-OwnedWorker([string] $Label) {
    return Start-Process -FilePath $script:exe -ArgumentList $script:arguments -WorkingDirectory $script:publish -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $script:backup ($Label + '-stdout.log')) -RedirectStandardError (Join-Path $script:backup ($Label + '-stderr.log'))
}

# A new PID, assembly digest and mandate digest must report a successful watch cycle.
function Wait-NewStatus([int] $NewProcessId) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($StartupTimeoutSeconds)
    do {
        $workers = @(Get-AnchorProcesses)
        if ($workers.Count -ne 1) { throw 'New worker exited or more than one worker refers to the anchor.' }
        Assert-Worker $workers[0] $NewProcessId
        if (Test-Path -LiteralPath $script:statusPath) {
            try { $status = Get-Content -LiteralPath $script:statusPath -Raw | ConvertFrom-Json } catch { $status = $null }
            if ($status -and $status.PSObject.Properties.Name -contains 'ProcessId' -and $status.ProcessId -eq $NewProcessId) {
                if ($status.Mode -ne 'watch' -or $status.WorkerAssemblySha256 -ine $ExpectedNewDllSha256 -or $status.MandateSha256 -ine $ExpectedMandateSha256) { throw 'New worker reported an unexpected execution identity.' }
                if ($status.PSObject.Properties.Name -contains 'Status' -and $status.Status -eq 'error') { throw 'New worker reported an error; inspect retained stderr.' }
                if ($status.PSObject.Properties.Name -contains 'Cycle' -and $status.Cycle.Status -and $status.Cycle.Status -ne 'error') { return $status }
            }
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw 'New worker did not publish an authenticated successful watch cycle before timeout.'
}

$exe = Resolve-OwnedPath $ExecutablePath
$run = Resolve-OwnedPath $RunFile
$mandate = Resolve-OwnedPath $MandateFile
$source = Resolve-OwnedPath $SourcePublishDirectory
$taskXml = Resolve-OwnedPath $ExpectedTaskXmlFile
if ([IO.Path]::GetFileName($exe) -cne $packageNames[0] -or [IO.Path]::GetFileName($run) -cne 'run.json') { throw 'Expected the stable paper apphost and original run.json.' }
$experiment = Join-Path $dataRoot ($run.Substring($dataRoot.Length + 1).Split('\')[0])
foreach ($path in @($exe, $mandate, $source, $taskXml)) {
    if (-not $path.StartsWith($experiment + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'All handover files must belong to the same experiment.' }
}
$publish = Split-Path -Parent $exe
if ($source -ieq $publish) { throw 'Use a separately reviewed versioned publish directory.' }
Assert-Digest $run $ExpectedRunSha256
Assert-Digest $mandate $ExpectedMandateSha256
Assert-Digest $taskXml $ExpectedTaskXmlSha256
$expectedTaskXml = Normalize-TaskXml (Get-Content -LiteralPath $taskXml -Raw)
$initialReview = Get-Content -LiteralPath $run -Raw | ConvertFrom-Json
Assert-Digest $initialReview.DecisionPath $initialReview.DecisionFileSha256
$initialEnvelope = Get-Content -LiteralPath $initialReview.DecisionPath -Raw | ConvertFrom-Json
if ($initialEnvelope.sha256 -cne $initialReview.DecisionHash) { throw 'Initial decision differs from the pinned original run.' }
$initialEntry = ([DateTimeOffset]$initialEnvelope.decision.entry)
$initialExit = ([DateTimeOffset]$initialEnvelope.decision.exit)
$entryNewYork = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId($initialEntry, 'Eastern Standard Time')
$promotionCutoff = [DateTimeOffset]::new($entryNewYork.Year, $entryNewYork.Month, $entryNewYork.Day, 0, 0, 0, [TimeSpan]::Zero)
$rollingMandate = Get-Content -LiteralPath $mandate -Raw | ConvertFrom-Json
$rollingStateDirectory = [IO.Path]::GetFullPath($rollingMandate.StateDirectory)
if (-not $rollingStateDirectory.StartsWith($experiment + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Rolling coordination directory must belong to this experiment.' }
$stateDirectory = Resolve-OwnedPath (Join-Path (Split-Path -Parent $run) 'state')
if (-not $stateDirectory.StartsWith($experiment + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Worker status directory must belong to this experiment.' }
$statusPath = Join-Path $stateDirectory 'worker-status.json'
if ($rollingStateDirectory -ieq $stateDirectory) { throw 'Rolling coordination must preserve the separate initial state directory.' }
Assert-InitialPromotionWindow
$arguments = '--watch --run-file "' + $run + '" --run-sha256 ' + $ExpectedRunSha256.ToLowerInvariant()
$packageHashes = @{}
foreach ($name in $packageNames) {
    $sourceFile = Resolve-OwnedPath (Join-Path $source $name)
    $null = Resolve-OwnedPath (Join-Path $publish $name)
    $packageHashes[$name] = Get-Digest $sourceFile
}
Assert-Digest (Join-Path $publish $packageNames[1]) $ExpectedOldDllSha256
Assert-Digest (Join-Path $source $packageNames[1]) $ExpectedNewDllSha256
Assert-Digest (Join-Path $source $packageNames[0]) $ExpectedNewExeSha256
Assert-BootTask
$workers = @(Get-AnchorProcesses)
if ($workers.Count -ne 1) { throw 'Exactly one existing worker must refer to the original anchor.' }
Assert-Worker $workers[0] $ExpectedOldProcessId
Assert-ClosedMarketObservation
if (-not $PSCmdlet.ShouldProcess($exe, 'Preserve prior binaries and hand over the closed-market worker without changing its boot task')) {
    [pscustomobject]@{ Status = 'VerifiedOnly'; TaskName = $TaskName; OldProcessId = $ExpectedOldProcessId }
    return
}
$backupRoot = Join-Path $experiment 'deployment-backups'
if (-not (Test-Path -LiteralPath $backupRoot)) { $null = New-Item -ItemType Directory -Path $backupRoot }
$null = Resolve-OwnedPath $backupRoot
$backup = Join-Path $backupRoot ([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $backup
$oldHashes = @{}
foreach ($name in $packageNames) {
    $oldHashes[$name] = Get-Digest (Join-Path $publish $name)
    Copy-Item -LiteralPath (Join-Path $publish $name) -Destination (Join-Path $backup $name)
    Assert-Digest (Join-Path $backup $name) $oldHashes[$name]
}
$newProcess = $null
$stoppedOld = $false
try {
    Assert-InitialPromotionWindow
    Assert-ClosedMarketObservation
    Assert-BootTask
    Assert-Digest $run $ExpectedRunSha256
    Assert-Digest $mandate $ExpectedMandateSha256
    foreach ($name in $packageNames) {
        Assert-Digest (Join-Path $source $name) $packageHashes[$name]
        Assert-Digest (Join-Path $publish $name) $oldHashes[$name]
    }
    $workers = @(Get-AnchorProcesses)
    if ($workers.Count -ne 1) { throw 'Worker count changed before handover.' }
    Assert-Worker $workers[0] $ExpectedOldProcessId
    Assert-InitialPromotionWindow
    Stop-Process -Id $ExpectedOldProcessId -ErrorAction Stop
    $stoppedOld = $true
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
    while (@(Get-AnchorProcesses).Count -gt 0 -and [DateTimeOffset]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
    if (@(Get-AnchorProcesses).Count -ne 0) { throw 'Old worker did not stop or another worker appeared; binaries were not replaced.' }
    foreach ($name in $packageNames) {
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $publish $name) -Force
        Assert-Digest (Join-Path $publish $name) $packageHashes[$name]
    }
    Assert-BootTask
    Assert-InitialPromotionWindow
    $newProcess = Start-OwnedWorker 'new'
    $status = Wait-NewStatus $newProcess.Id
    Assert-BootTask
    Assert-InitialPromotionWindow
    Assert-Digest $mandate $ExpectedMandateSha256
    foreach ($name in $packageNames) { Assert-Digest (Join-Path $publish $name) $packageHashes[$name] }
    $result = [pscustomobject]@{ Status = 'UpdatedAndVerified'; TaskName = $TaskName; OldProcessId = $ExpectedOldProcessId; NewProcessId = $newProcess.Id; WorkerAssemblySha256 = $ExpectedNewDllSha256; MandateSha256 = $ExpectedMandateSha256; CycleStatus = $status.Cycle.Status; BackupDirectory = $backup }
    $result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $backup 'handover-result.json') -Encoding UTF8
    $result
} catch {
    $failure = $_.Exception.Message
    try {
        # Keep the rolling worker/binaries available if durable history advanced during startup.
        Assert-InitialPromotionWindow
        if ($newProcess) {
            $owned = @(Get-AnchorProcesses | Where-Object { $_.ProcessId -eq $newProcess.Id })
            if ($owned.Count -eq 1) { Assert-Worker $owned[0] $newProcess.Id; Stop-Process -Id $newProcess.Id -ErrorAction Stop }
        }
        if ($stoppedOld) {
            $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
            while (@(Get-AnchorProcesses).Count -gt 0 -and [DateTimeOffset]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
            if (@(Get-AnchorProcesses).Count -ne 0) { throw 'Another worker appeared; automatic restore cannot safely replace its binaries.' }
            Assert-InitialPromotionWindow
            foreach ($name in $packageNames) {
                Assert-Digest (Join-Path $backup $name) $oldHashes[$name]
                Copy-Item -LiteralPath (Join-Path $backup $name) -Destination (Join-Path $publish $name) -Force
                Assert-Digest (Join-Path $publish $name) $oldHashes[$name]
            }
            Assert-BootTask
            Assert-InitialPromotionWindow
            $restored = Start-OwnedWorker 'restored'
            Start-Sleep -Milliseconds 500
            $workers = @(Get-AnchorProcesses)
            if ($workers.Count -ne 1) { throw 'Restored worker did not remain the only process for this anchor.' }
            Assert-Worker $workers[0] $restored.Id
        }
        [pscustomobject]@{ Status = 'RolledBack'; Error = $failure; BackupDirectory = $backup } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $backup 'handover-result.json') -Encoding UTF8
    } catch {
        $rollbackFailure = $_.Exception.Message
        [pscustomobject]@{ Status = 'RecoveryRequired'; Error = $failure; RecoveryError = $rollbackFailure; BackupDirectory = $backup } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $backup 'handover-result.json') -Encoding UTF8
        throw "Handover failed: $failure Recovery requires inspection: $rollbackFailure Evidence: $backup"
    }
    throw "Handover failed and prior binaries/process were restored: $failure Evidence: $backup"
}
