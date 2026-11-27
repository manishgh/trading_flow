# Exercises the real handoff state machine using isolated releases and simulated worker/broker/queue state.
$ErrorActionPreference='Stop'
$source=Join-Path $PSScriptRoot '..\SavedPlanChain\Invoke-PostSwingChain.ps1'
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $source),[ref]$null,[ref]$null)
foreach ($definition in $ast.FindAll({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst]},$false)) {
    . ([scriptblock]::Create($definition.Extent.Text))
}
function Assert-True($value,[string]$why) {if (!$value) {throw $why}}
function Switch-Check {return $script:guard}
function Check-FlatAccount {return $script:flat}
function Site-Worker {if($script:alive){return [pscustomobject]@{ProcessId=99999999}}}
function Invoke-FakeHost {
    if ($args -contains '-WorkerId') {$script:alive=$false;$script:stops++}
    if ($args -contains '-StartOnly') {$script:alive=$true;$script:starts++}
    $global:LASTEXITCODE=0
}
function Invoke-WebRequest {return [pscustomobject]@{Content='{"status":"ok","service":"TradingFlow.Web"}'}}
function Get-CimInstance {return @()}
$winps='Invoke-FakeHost'
$helperRoot=$PSScriptRoot
$nullString=[Management.Automation.Language.NullString]::Value
$tmp=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ("orb-handoff-test-"+[guid]::NewGuid().ToString('N')))).FullName
try {
    foreach($scenario in @('success','crash-between-moves','rollback')) {
        $root=[IO.Directory]::CreateDirectory((Join-Path $tmp $scenario)).FullName
        $Spec=Join-Path $root 'switch.json'
        $armed="$Spec.activated"; $switching="$Spec.draining"; $SpecHash=('1'*64)
        $cfg=[pscustomobject]@{liveBin="$root\bin";backupBin="$root\backup";stagedBin="$root\next";controlFiles=[pscustomobject]@{};manifest="$root\manifest";reviews="$root\reviews";startScript="$root\update-site.ps1"}
        [void][IO.Directory]::CreateDirectory($cfg.liveBin)
        [void][IO.Directory]::CreateDirectory($cfg.stagedBin)
        [IO.File]::WriteAllText("$root\bin\TradingFlow.Web.dll",'old')
        [IO.File]::WriteAllText("$root\next\TradingFlow.Web.dll",'new')
        [IO.File]::WriteAllText($cfg.manifest,'manifest')
        [IO.File]::WriteAllText($cfg.reviews,'reviews')
        $cfg | Add-Member NoteProperty oldFiles ([pscustomobject]@{'TradingFlow.Web.dll'=(Read-Hash "$root\bin\TradingFlow.Web.dll")})
        $cfg | Add-Member NoteProperty newFiles ([pscustomobject]@{'TradingFlow.Web.dll'=(Read-Hash "$root\next\TradingFlow.Web.dll")})
        $cfg | Add-Member NoteProperty manifestFileSha256 (Read-Hash $cfg.manifest)
        $cfg | Add-Member NoteProperty reviewsSha256 (Read-Hash $cfg.reviews)
        $workerDll=Join-Path $cfg.liveBin 'TradingFlow.Web.dll'
        $script:guard=11; $script:flat=$false; $script:alive=$true; $script:stops=0; $script:starts=0
        $null=Invoke-Handoff
        Assert-True ($script:stops -eq 0 -and !(Test-Path $switching)) 'Touched the site while predecessor active.'
        $script:guard=0; $null=Invoke-Handoff
        Assert-True ($script:stops -eq 0 -and !(Test-Path $switching)) 'Touched the worker with open exposure.'
        $script:flat=$true
        if ($scenario -ne 'success') {
            Save-Receipt $switching $SpecHash
            [IO.Directory]::Move($cfg.liveBin,$cfg.backupBin)
            $script:alive=$false
        }
        if ($scenario -eq 'rollback') {
            [IO.Directory]::Move($cfg.stagedBin,$cfg.liveBin)
            Restore-PreviousSite 'synthetic startup failure'
            Assert-True ((Test-Path "$Spec.rollback") -and !(Test-Path $armed) -and $script:alive -and ([IO.File]::ReadAllText($workerDll) -eq 'old')) 'Original release failed to recover.'
        } else {
            $null=Invoke-Handoff
            Assert-True ((Test-Path $armed) -and $script:starts -eq 1 -and ([IO.File]::ReadAllText($workerDll) -eq 'new')) 'New worker was not activated exactly once.'
        }
    }
    'Passed normal activation, predecessor/exposure waits, interrupted swap and rollback recovery.'
} finally {
    if ([IO.Path]::GetDirectoryName($tmp) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and [IO.Path]::GetFileName($tmp) -like 'orb-handoff-test-*') {[IO.Directory]::Delete($tmp,$true)}
}
