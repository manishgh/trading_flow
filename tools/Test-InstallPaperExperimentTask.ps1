#requires -Version 5.1
<# Offline tests: all Task Scheduler commands are mocked; no task or broker is touched. #>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot 'Install-PaperExperimentTask.ps1'
$fixtureRoot = Join-Path 'C:\project\trading_flow\data\paper-experiment' ('installer-test-' + [guid]::NewGuid().ToString('N') + ' & space')
$global:PaperTaskInstallerTestState = @{ Existing = $false; Xml = ''; Registrations = 0; TamperReadback = $false }
$passed = 0

# Fail the test immediately when the observed installer result differs from its contract.
function Assert-Test([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

# Count an expected rejection without swallowing failures in the assertion itself.
function Assert-Rejected([scriptblock] $Action, [string] $Message) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    Assert-Test $rejected $Message
}

# Mock enumeration in memory; the Windows scheduler service is never contacted.
function Get-ScheduledTask {
    [CmdletBinding()] param()
    if ($global:PaperTaskInstallerTestState.Existing) {
        [pscustomobject]@{ TaskName = 'TradingFlow.PaperExperiment.Test'; TaskPath = '\' }
    }
}

# Store the submitted XML without registering or starting any real Windows task.
function Register-ScheduledTask {
    [CmdletBinding()] param([string] $TaskName, [string] $TaskPath, [string] $Xml)
    Assert-Test (-not $global:PaperTaskInstallerTestState.Existing) 'Registration overwrote an existing task.'
    $global:PaperTaskInstallerTestState.Registrations++
    $global:PaperTaskInstallerTestState.Existing = $true
    $global:PaperTaskInstallerTestState.Xml = $Xml
}

# Simulate exported task XML, including a readback mismatch when explicitly requested.
function Export-ScheduledTask {
    [CmdletBinding()] param([string] $TaskName, [string] $TaskPath)
    $xml = $global:PaperTaskInstallerTestState.Xml
    if ($global:PaperTaskInstallerTestState.TamperReadback) {
        return $xml.Replace('<Hidden>true</Hidden>', '<Hidden>false</Hidden>')
    }
    return $xml
}

try {
    $null = New-Item -ItemType Directory -Path (Join-Path $fixtureRoot 'publish')
    $exe = Join-Path $fixtureRoot 'publish\TradingFlow.PaperExperiment.exe'
    $run = Join-Path $fixtureRoot 'run.json'
    [IO.File]::WriteAllBytes($exe, [byte[]]@())
    [IO.File]::WriteAllText($run, '{"testFixture":true}')
    $parameters = @{ ExecutablePath = $exe; RunFile = $run; TaskName = 'TradingFlow.PaperExperiment.Test' }

    $tokens = $null
    $parseErrors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($installer, [ref] $tokens, [ref] $parseErrors)
    Assert-Test ($parseErrors.Count -eq 0) 'Installer failed the Windows PowerShell parser.'
    $passed++

    $result = & $installer @parameters -WhatIf
    Assert-Test ($result.Status -eq 'NotRegistered' -and $global:PaperTaskInstallerTestState.Registrations -eq 0) 'WhatIf mutated scheduler state.'
    $passed++

    $result = & $installer @parameters -Confirm:$false
    Assert-Test ($result.Status -eq 'RegisteredAndVerified' -and $global:PaperTaskInstallerTestState.Registrations -eq 1) 'Creation/readback failed.'
    [xml] $definition = $global:PaperTaskInstallerTestState.Xml
    $task = $definition.Task
    Assert-Test ($task.Principals.Principal.LogonType -eq 'S4U' -and $task.Principals.Principal.RunLevel -eq 'LeastPrivilege') 'Principal was not limited S4U.'
    Assert-Test ($task.Principals.Principal.UserId -eq [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) 'Principal switched account.'
    Assert-Test ($task.Triggers.ChildNodes.Count -eq 1 -and $task.Triggers.FirstChild.LocalName -eq 'BootTrigger') 'Task did not use exactly one ONSTART trigger.'
    Assert-Test ($task.Settings.MultipleInstancesPolicy -eq 'IgnoreNew' -and $task.Settings.StartWhenAvailable -eq 'true' -and $task.Settings.Hidden -eq 'true') 'Required task settings were absent.'
    Assert-Test ($task.Settings.ExecutionTimeLimit -eq 'PT0S' -and $task.Settings.RestartOnFailure.Count -eq '999' -and $task.Settings.RestartOnFailure.Interval -eq 'PT1M') 'Worker lifetime/recovery settings were absent.'
    $expectedHash = (Get-FileHash -LiteralPath $run -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert-Test ($task.Actions.Exec.Command -eq $exe -and $task.Actions.Exec.Arguments -ceq ('--watch --run-file "' + $run + '" --run-sha256 ' + $expectedHash)) 'Worker path, quoting or immutable hash was wrong.'
    Assert-Test ($task.Actions.Exec.WorkingDirectory -eq (Split-Path -Parent $exe)) 'Working directory was wrong.'
    $passed++

    $result = & $installer @parameters -Confirm:$false
    Assert-Test ($result.Status -eq 'VerifiedExisting' -and $global:PaperTaskInstallerTestState.Registrations -eq 1) 'Repeat installation was not idempotent.'
    $passed++

    $savedXml = $global:PaperTaskInstallerTestState.Xml
    $global:PaperTaskInstallerTestState.Xml = $savedXml.Replace('<Enabled>true</Enabled>', '').Replace('<RunLevel>LeastPrivilege</RunLevel>', '').Replace('<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>', '')
    $result = & $installer @parameters -Confirm:$false
    Assert-Test ($result.Status -eq 'VerifiedExisting' -and $global:PaperTaskInstallerTestState.Registrations -eq 1) 'Windows export with implicit defaults was rejected.'
    $passed++
    $global:PaperTaskInstallerTestState.Xml = $savedXml.Replace('<Enabled>true</Enabled>', '<Enabled>false</Enabled>')
    Assert-Rejected { & $installer @parameters } 'Explicitly disabled task or trigger was accepted.'
    $passed++
    $global:PaperTaskInstallerTestState.Xml = $savedXml.Replace('TradingFlow.PaperExperiment.Boot/v1', 'Unrelated application')
    Assert-Rejected { & $installer @parameters -Confirm:$false } 'Unrelated task was accepted.'
    Assert-Test ($global:PaperTaskInstallerTestState.Registrations -eq 1) 'Collision caused registration.'
    $passed++

    $global:PaperTaskInstallerTestState.Xml = $savedXml.Replace('</Triggers>', '<LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>')
    Assert-Rejected { & $installer @parameters } 'Extra logon trigger was accepted.'
    $passed++

    $global:PaperTaskInstallerTestState.Xml = $savedXml.Replace('<LogonType>S4U</LogonType>', '<LogonType>Password</LogonType>')
    Assert-Rejected { & $installer @parameters } 'Different logon policy was accepted.'
    $passed++

    $global:PaperTaskInstallerTestState.Xml = $savedXml
    [IO.File]::WriteAllText($run, '{"testFixture":false}')
    Assert-Rejected { & $installer @parameters } 'Changed immutable run file was accepted.'
    [IO.File]::WriteAllText($run, '{"testFixture":true}')
    $passed++

    $global:PaperTaskInstallerTestState.TamperReadback = $true
    $global:PaperTaskInstallerTestState.Existing = $false
    Assert-Rejected { & $installer @parameters -Confirm:$false } 'Post-registration readback mismatch was accepted.'
    $passed++

    Assert-Rejected { & $installer -ExecutablePath 'C:\outside\TradingFlow.PaperExperiment.exe' -RunFile $run -WhatIf } 'Outside data path was accepted.'
    Assert-Rejected { & $installer -ExecutablePath 'relative\TradingFlow.PaperExperiment.exe' -RunFile $run -WhatIf } 'Relative path was accepted.'
    Assert-Rejected { & $installer -ExecutablePath $exe -RunFile $run -TaskName 'Unrelated' -WhatIf } 'Unscoped task name was accepted.'
    $passed++

    Write-Output "PASS: $passed offline installer scenarios; no real task was registered or started."
} finally {
    # Delete only this test's GUID-named, synthetic fixture tree after verifying containment.
    $fullFixture = [IO.Path]::GetFullPath($fixtureRoot)
    $allowedRoot = 'C:\project\trading_flow\data\paper-experiment\installer-test-'
    if ($fullFixture.StartsWith($allowedRoot, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $fullFixture)) {
        Remove-Item -LiteralPath $fullFixture -Recurse -Force
    }
    Remove-Variable PaperTaskInstallerTestState -Scope Global
}
