#requires -Version 5.1
<# Offline tests: scheduler commands and every process operation are mocked. #>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$updater = Join-Path $PSScriptRoot 'Update-PaperExperimentWorker.ps1'
$installer = Join-Path $PSScriptRoot 'Install-PaperExperimentTask.ps1'
$fixtureRoot = Join-Path 'C:\project\trading_flow\data\paper-experiment' ('handover-test-' + [guid]::NewGuid().ToString('N') + ' & space')
$global:PaperHandoverTest = @{ Xml = ''; Existing = $false; Workers = @(); Stops = @(); Starts = 0; Failure = $false; State = 'Ready'; NoStatus = $false; WrongDigest = $false; AdvanceHistory = $false }
$passed = 0

# Reject mismatches in the fixture contract immediately.
function Assert-Test([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

# Ensure rejection happens without mutating either worker or published bytes.
function Assert-PreflightRejected([hashtable] $Parameters, [string] $Message, [string] $ErrorPattern = '*') {
    $beforeStops = $global:PaperHandoverTest.Stops.Count
    $beforeStarts = $global:PaperHandoverTest.Starts
    $rejected = $false
    try { & $updater @Parameters -Confirm:$false | Out-Null } catch { $rejected = $_.Exception.Message -like $ErrorPattern }
    Assert-Test $rejected $Message
    Assert-Test ($beforeStops -eq $global:PaperHandoverTest.Stops.Count -and $beforeStarts -eq $global:PaperHandoverTest.Starts) 'Preflight rejection changed process state.'
}

# Expose only the fixture boot task and its simulated service state.
function Get-ScheduledTask {
    [CmdletBinding()] param([string] $TaskName, [string] $TaskPath)
    if ($global:PaperHandoverTest.Existing) { [pscustomobject]@{ TaskName = 'TradingFlow.PaperExperiment.Test'; TaskPath = '\'; State = $global:PaperHandoverTest.State } }
}

# Initial fixture registration stores XML; the updater may never call this command.
function Register-ScheduledTask {
    [CmdletBinding()] param([string] $TaskName, [string] $TaskPath, [string] $Xml)
    Assert-Test (-not $global:PaperHandoverTest.Existing) 'Updater attempted task registration.'
    $global:PaperHandoverTest.Xml = $Xml
    $global:PaperHandoverTest.Existing = $true
}

# Return the exact in-memory boot definition without contacting Windows Scheduler.
function Export-ScheduledTask {
    [CmdletBinding()] param([string] $TaskName, [string] $TaskPath)
    return $global:PaperHandoverTest.Xml
}

# Enumerate only simulated processes, never native machine processes.
function Get-CimInstance {
    [CmdletBinding()] param([string] $ClassName)
    return $global:PaperHandoverTest.Workers
}

# Stop only a fixture PID and retain the list for the singleton assertions.
function Stop-Process {
    [CmdletBinding()] param([int] $Id)
    $global:PaperHandoverTest.Stops += $Id
    $global:PaperHandoverTest.Workers = @($global:PaperHandoverTest.Workers | Where-Object { $_.ProcessId -ne $Id })
}

# Simulate hidden start and publish the same identity contract as the new runtime.
function Start-Process {
    [CmdletBinding()] param([string] $FilePath, [string] $ArgumentList, [string] $WorkingDirectory,
        [string] $WindowStyle, [switch] $PassThru, [string] $RedirectStandardOutput, [string] $RedirectStandardError)
    Assert-Test ($WindowStyle -eq 'Hidden' -and $PassThru) 'Worker was not launched hidden with an owned PID.'
    Assert-Test ($global:PaperHandoverTest.Workers.Count -eq 0) 'Two workers would overlap.'
    $global:PaperHandoverTest.Starts++
    $newId = 200 + $global:PaperHandoverTest.Starts
    $global:PaperHandoverTest.Workers = @([pscustomobject]@{ Name = 'TradingFlow.PaperExperiment.exe'; ProcessId = $newId; ExecutablePath = $FilePath; CommandLine = '"' + $FilePath + '" ' + $ArgumentList + ' ' })
    $status = @{ ProcessId = $newId; Mode = 'watch'; WorkerAssemblySha256 = $global:PaperHandoverTest.NewDllHash; MandateSha256 = $global:PaperHandoverTest.MandateHash }
    if ($global:PaperHandoverTest.Failure) { $status.Status = 'error' } else { $status.Cycle = @{ Status = 'waiting_entry' } }
    if ($global:PaperHandoverTest.WrongDigest) { $status.WorkerAssemblySha256 = ('0' * 64) }
    if ($global:PaperHandoverTest.AdvanceHistory) {
        $advanced = $global:PaperHandoverTest.AnchorManifest.Clone()
        $advanced.Cycles = @($advanced.Cycles[0], $advanced.Cycles[0])
        $advanced | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $global:PaperHandoverTest.ManifestPath -Encoding UTF8
    }
    if (-not $global:PaperHandoverTest.NoStatus) { $status | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $global:PaperHandoverTest.StatusPath -Encoding UTF8 }
    return [pscustomobject]@{ Id = $newId }
}

# Refresh original process identity after each independent scenario.
function Reset-OldWorker {
    $global:PaperHandoverTest.Workers = @([pscustomobject]@{ Name = 'TradingFlow.PaperExperiment.exe'; ProcessId = 100; ExecutablePath = $script:exe; CommandLine = '"' + $script:exe + '" --watch --run-file "' + $script:run + '" --run-sha256 ' + $script:runHash })
}

try {
    foreach ($child in @('publish', 'versioned', 'state')) { $null = New-Item -ItemType Directory -Path (Join-Path $fixtureRoot $child) -Force }
    $exe = Join-Path $fixtureRoot 'publish\TradingFlow.PaperExperiment.exe'
    $run = Join-Path $fixtureRoot 'run.json'
    $mandate = Join-Path $fixtureRoot 'mandate.json'
    $source = Join-Path $fixtureRoot 'versioned'
    $taskXml = Join-Path $fixtureRoot 'prior-task.xml'
    $names = @('TradingFlow.PaperExperiment.exe', 'TradingFlow.PaperExperiment.dll', 'TradingFlow.PaperExperiment.deps.json', 'TradingFlow.PaperExperiment.runtimeconfig.json', 'TradingFlow.PaperExperiment.pdb')
    foreach ($name in $names) {
        [IO.File]::WriteAllText((Join-Path $fixtureRoot ('publish\' + $name)), 'old-' + $name)
        [IO.File]::WriteAllText((Join-Path $source $name), 'new-' + $name)
    }
    $decisionFile = Join-Path $fixtureRoot 'initial-decision.json'
    $initialEntry = [DateTimeOffset]::UtcNow.AddDays(3)
    $initialExit = $initialEntry.AddDays(14)
    $decisionHash = ('a' * 64)
    $decisionEnvelope = @{ sha256 = $decisionHash; decision = @{ entry = $initialEntry.ToString('O'); exit = $initialExit.ToString('O') } }
    [IO.File]::WriteAllText($decisionFile, ($decisionEnvelope | ConvertTo-Json -Depth 4))
    $review = @{ DecisionPath = $decisionFile; DecisionFileSha256 = (Get-FileHash -LiteralPath $decisionFile).Hash; DecisionHash = $decisionHash }
    [IO.File]::WriteAllText($run, ($review | ConvertTo-Json))
    $rollingDirectory = Join-Path $fixtureRoot 'rolling-state'
    $null = New-Item -ItemType Directory -Path $rollingDirectory
    [IO.File]::WriteAllText($mandate, (@{ StateDirectory = $rollingDirectory } | ConvertTo-Json))
    $runHash = (Get-FileHash -LiteralPath $run).Hash.ToLowerInvariant()
    $global:PaperHandoverTest.StatusPath = Join-Path $fixtureRoot 'state\worker-status.json'
    $global:PaperHandoverTest.NewDllHash = (Get-FileHash -LiteralPath (Join-Path $source $names[1])).Hash.ToLowerInvariant()
    $global:PaperHandoverTest.MandateHash = (Get-FileHash -LiteralPath $mandate).Hash.ToLowerInvariant()
    $global:PaperHandoverTest.ManifestPath = Join-Path $rollingDirectory 'rolling-manifest.json'
    $global:PaperHandoverTest.AnchorManifest = @{ MandateSha256 = $global:PaperHandoverTest.MandateHash; InitialSleeveUsd = 10000; CashUsd = 10000;
        Cycles = @(@{ Entry = $initialEntry.ToString('O'); Exit = $initialExit.ToString('O'); Status = 'active'; Spec = @{ Entry = $initialEntry.ToString('O'); Exit = $initialExit.ToString('O'); DecisionHash = $decisionHash; StateDirectory = (Join-Path $fixtureRoot 'state') } }) }
    $null = & $installer -ExecutablePath $exe -RunFile $run -TaskName 'TradingFlow.PaperExperiment.Test' -Confirm:$false
    [IO.File]::WriteAllText($taskXml, $global:PaperHandoverTest.Xml)
    $parameters = @{ ExecutablePath = $exe; SourcePublishDirectory = $source; RunFile = $run; MandateFile = $mandate;
        ExpectedTaskXmlFile = $taskXml; ExpectedTaskXmlSha256 = (Get-FileHash -LiteralPath $taskXml).Hash;
        ExpectedRunSha256 = $runHash; ExpectedMandateSha256 = $global:PaperHandoverTest.MandateHash;
        ExpectedOldDllSha256 = (Get-FileHash -LiteralPath (Join-Path $fixtureRoot ('publish\' + $names[1]))).Hash;
        ExpectedNewDllSha256 = $global:PaperHandoverTest.NewDllHash;
        ExpectedNewExeSha256 = (Get-FileHash -LiteralPath (Join-Path $source $names[0])).Hash;
        ExpectedOldProcessId = 100; ConfirmedClosedMarketUtc = [DateTimeOffset]::UtcNow;
        TaskName = 'TradingFlow.PaperExperiment.Test'; StartupTimeoutSeconds = 2 }
    Reset-OldWorker
    $tokens = $null; $parseErrors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($updater, [ref] $tokens, [ref] $parseErrors)
    Assert-Test ($parseErrors.Count -eq 0) 'Updater failed the Windows PowerShell parser.'
    $passed++
    $result = & $updater @parameters -WhatIf
    Assert-Test ($result.Status -eq 'VerifiedOnly' -and $global:PaperHandoverTest.Stops.Count -eq 0 -and $global:PaperHandoverTest.Starts -eq 0) 'WhatIf changed worker state.'
    $passed++
    $bad = $parameters.Clone(); $bad.ExpectedOldDllSha256 = ('0' * 64)
    Assert-PreflightRejected $bad 'Changed old assembly was accepted.'
    $bad = $parameters.Clone(); $bad.ExpectedNewDllSha256 = ('0' * 64)
    Assert-PreflightRejected $bad 'Unreviewed new assembly was accepted.'
    $bad = $parameters.Clone(); $bad.ExpectedRunSha256 = ('0' * 64)
    Assert-PreflightRejected $bad 'Changed anchor was accepted.'
    $bad = $parameters.Clone(); $bad.ExpectedMandateSha256 = ('0' * 64)
    Assert-PreflightRejected $bad 'Changed mandate was accepted.'
    $passed++
    $bad = $parameters.Clone(); $bad.ConfirmedClosedMarketUtc = [DateTimeOffset]::UtcNow.AddMinutes(-2)
    Assert-PreflightRejected $bad 'Stale market observation was accepted.'
    $passed++
    $global:PaperHandoverTest.State = 'Running'
    Assert-PreflightRejected $parameters 'Task-owned worker was accepted.'
    $global:PaperHandoverTest.State = 'Ready'
    $originalXml = $global:PaperHandoverTest.Xml
    $global:PaperHandoverTest.Xml = $originalXml.Replace('<Hidden>true</Hidden>', '<Hidden>false</Hidden>')
    Assert-PreflightRejected $parameters 'Changed boot definition was accepted.'
    $global:PaperHandoverTest.Xml = $originalXml
    $passed++
    $bad = $parameters.Clone(); $bad.ExpectedOldProcessId = 101
    Assert-PreflightRejected $bad 'Different old PID was accepted.'
    $global:PaperHandoverTest.Workers += $global:PaperHandoverTest.Workers[0]
    Assert-PreflightRejected $parameters 'Duplicate worker was accepted.'
    Reset-OldWorker
    $passed++
    $result = & $updater @parameters -Confirm:$false
    Assert-Test ($result.Status -eq 'UpdatedAndVerified' -and $global:PaperHandoverTest.Workers.Count -eq 1 -and $global:PaperHandoverTest.Stops[0] -eq 100) 'Successful handover failed.'
    Assert-Test ($global:PaperHandoverTest.Xml -ceq $originalXml) 'Successful handover changed the boot task.'
    Assert-Test ((Get-FileHash -LiteralPath (Join-Path $result.BackupDirectory $names[1])).Hash -eq $parameters.ExpectedOldDllSha256) 'Prior binaries were not preserved.'
    $passed++
    foreach ($name in $names) { Copy-Item -LiteralPath (Join-Path $result.BackupDirectory $name) -Destination (Join-Path $fixtureRoot ('publish\' + $name)) -Force }
    Reset-OldWorker
    $global:PaperHandoverTest.Failure = $true
    $rejected = $false
    try { & $updater @parameters -Confirm:$false | Out-Null } catch { $rejected = $_.Exception.Message -like '*prior binaries/process were restored*' }
    Assert-Test $rejected 'An explicit startup error did not restore prior binaries/process.'
    Assert-Test ((Get-FileHash -LiteralPath (Join-Path $fixtureRoot ('publish\' + $names[1]))).Hash -eq $parameters.ExpectedOldDllSha256) 'Rollback assembly differs from original.'
    Assert-Test ($global:PaperHandoverTest.Workers.Count -eq 1 -and $global:PaperHandoverTest.Xml -ceq $originalXml) 'Rollback lost singleton or changed task.'
    $passed++
    $global:PaperHandoverTest.Failure = $false
    foreach ($scenario in @('WrongDigest', 'NoStatus')) {
        Reset-OldWorker
        $global:PaperHandoverTest[$scenario] = $true
        $rejected = $false
        try { & $updater @parameters -Confirm:$false | Out-Null } catch { $rejected = $_.Exception.Message -like '*prior binaries/process were restored*' }
        Assert-Test $rejected "Startup $scenario did not restore the original worker."
        Assert-Test ((Get-FileHash -LiteralPath (Join-Path $fixtureRoot ('publish\' + $names[1]))).Hash -eq $parameters.ExpectedOldDllSha256) 'Startup rejection failed to restore prior DLL.'
        $global:PaperHandoverTest[$scenario] = $false
        $passed++
    }
    Reset-OldWorker
    $global:PaperHandoverTest.Workers[0].CommandLine = $global:PaperHandoverTest.Workers[0].CommandLine.Replace($runHash, $runHash.ToUpperInvariant())
    $result = & $updater @parameters -WhatIf
    Assert-Test ($result.Status -eq 'VerifiedOnly') 'Live uppercase command-line SHA was rejected.'
    $global:PaperHandoverTest.Workers[0].CommandLine = $global:PaperHandoverTest.Workers[0].CommandLine.Replace('--watch', '--WATCH')
    Assert-PreflightRejected $parameters 'Unexpected command-line switch spelling was accepted.'
    $passed++
    Reset-OldWorker
    $decisionBytes = [IO.File]::ReadAllBytes($decisionFile)
    $runBytes = [IO.File]::ReadAllBytes($run)
    $decisionEnvelope.decision.entry = [DateTimeOffset]::UtcNow.AddDays(-1).ToString('O')
    [IO.File]::WriteAllText($decisionFile, ($decisionEnvelope | ConvertTo-Json -Depth 4))
    $review.DecisionFileSha256 = (Get-FileHash -LiteralPath $decisionFile).Hash
    [IO.File]::WriteAllText($run, ($review | ConvertTo-Json))
    $bad = $parameters.Clone(); $bad.ExpectedRunSha256 = (Get-FileHash -LiteralPath $run).Hash
    Assert-PreflightRejected $bad 'Handover after the initial date was accepted.' '*handover expired at 00:00 UTC*'
    [IO.File]::WriteAllBytes($decisionFile, $decisionBytes)
    [IO.File]::WriteAllBytes($run, $runBytes)
    $passed++
    $advanced = $global:PaperHandoverTest.AnchorManifest.Clone()
    $advanced.Cycles = @($advanced.Cycles[0], $advanced.Cycles[0])
    $advanced | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $global:PaperHandoverTest.ManifestPath -Encoding UTF8
    Assert-PreflightRejected $parameters 'Existing later rolling cohort was accepted.' '*history has advanced*'
    $global:PaperHandoverTest.AnchorManifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $global:PaperHandoverTest.ManifestPath -Encoding UTF8
    $result = & $updater @parameters -WhatIf
    Assert-Test ($result.Status -eq 'VerifiedOnly') 'Unadvanced initial rolling manifest was rejected.'
    $advancedCheckpoint = $global:PaperHandoverTest.ManifestPath + '.advanced.checkpoint'
    $advanced | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $advancedCheckpoint -Encoding UTF8
    Assert-PreflightRejected $parameters 'Advanced checkpoint hidden by current anchor manifest was accepted.' '*history has advanced*'
    Remove-Item -LiteralPath $advancedCheckpoint -Force
    $passed++
    $anchorSha = [Security.Cryptography.SHA256]::Create()
    try { $stateDigest = [BitConverter]::ToString($anchorSha.ComputeHash([Text.Encoding]::UTF8.GetBytes($decisionHash))).Replace('-', '').ToLowerInvariant() }
    finally { $anchorSha.Dispose() }
    $paperStateFile = Join-Path $fixtureRoot ('state\state-' + $stateDigest + '.json')
    $paperState = @{ Completed = $false; EntryClosed = $false; Orders = @() }
    $paperState | ConvertTo-Json | Set-Content -LiteralPath $paperStateFile -Encoding UTF8
    $result = & $updater @parameters -WhatIf
    Assert-Test ($result.Status -eq 'VerifiedOnly') 'Empty initial paper state was rejected.'
    $paperState.Orders = @(@{ SubmissionAttempted = $true })
    $paperState | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $paperStateFile -Encoding UTF8
    Assert-PreflightRejected $parameters 'Initial order evidence was ignored.' '*already has order or completion evidence*'
    Remove-Item -LiteralPath $paperStateFile -Force
    $passed++
    $global:PaperHandoverTest.AdvanceHistory = $true
    $global:PaperHandoverTest.Failure = $true
    $beforeStarts = $global:PaperHandoverTest.Starts
    $beforeStops = $global:PaperHandoverTest.Stops.Count
    $rejected = $false
    try { & $updater @parameters -Confirm:$false | Out-Null } catch { $rejected = $_.Exception.Message -like '*Recovery requires inspection:*history has advanced*' }
    Assert-Test $rejected 'Advanced rolling history was blindly rolled back to one-shot.'
    Assert-Test ($global:PaperHandoverTest.Starts -eq $beforeStarts + 1 -and $global:PaperHandoverTest.Stops.Count -eq $beforeStops + 1) 'Recovery stopped rolling worker or launched one-shot after later cohort evidence.'
    Assert-Test ((Get-FileHash -LiteralPath (Join-Path $fixtureRoot ('publish\' + $names[1]))).Hash -eq $parameters.ExpectedNewDllSha256) 'Recovery overwrote rolling binaries after history advanced.'
    Assert-Test ($global:PaperHandoverTest.Workers.Count -eq 1) 'Recovery did not retain exactly the new rolling worker.'
    $passed++
    Write-Output "PASS: $passed offline handover scenarios; no real scheduler or process was changed."
} finally {
    # Remove only the GUID-named synthetic fixture and its own backup evidence.
    $fullFixture = [IO.Path]::GetFullPath($fixtureRoot)
    if ($fullFixture.StartsWith('C:\project\trading_flow\data\paper-experiment\handover-test-', [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $fullFixture)) {
        Remove-Item -LiteralPath $fullFixture -Recurse -Force
    }
    Remove-Variable PaperHandoverTest -Scope Global
}
