# A second local task waits on the original launcher's published completion receipt.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Spec,[Parameter(Mandatory)][string]$SpecHash,
      [Parameter(Mandatory)][string]$TaskName)
$ErrorActionPreference='Stop'
$nullString=[Management.Automation.Language.NullString]::Value
function Read-Hash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Require-Hash([string]$path,[string]$hash) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Read-Hash $path) -ne $hash) {throw "Deployment file differs from its pinned hash: $path"}
}
function Require-Tree([string]$path,$files) {
    if (!(Test-Path -LiteralPath $path -PathType Container)) {throw "Missing release directory: $path"}
    $actual=@(Get-ChildItem -LiteralPath $path -Recurse -File -Force)
    if ($actual.Count -ne @($files.psobject.Properties).Count) {throw "Release file count changed: $path"}
    foreach ($file in $actual) {
        $key=$file.FullName.Substring($path.Length+1)
        $expected=$files.psobject.Properties[$key]
        if (!$expected) {throw "Unreviewed file in release: $key"}
        Require-Hash $file.FullName $expected.Value
    }
}
function Save-Receipt([string]$path,[string]$message) {
    $tmp="$path.$PID.tmp"
    $bytes=[Text.Encoding]::UTF8.GetBytes($message)
    $stream=[IO.FileStream]::new($tmp,[IO.FileMode]::Create,[IO.FileAccess]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
    try {$stream.Write($bytes,0,$bytes.Length); $stream.Flush($true)} finally {$stream.Dispose()}
    if ([IO.File]::Exists($path)) {[IO.File]::Replace($tmp,$path,$nullString)} else {[IO.File]::Move($tmp,$path)}
}
function Check-FlatAccount {
    $settings=(Get-Content -LiteralPath $cfg.localSettings -Raw | ConvertFrom-Json).Alpaca
    if (!$settings.ExpectedAccountId -or !$settings.KeyId -or !$settings.SecretKey) {throw 'Cannot verify the expected paper account.'}
    $headers=@{'APCA-API-KEY-ID'=$settings.KeyId;'APCA-API-SECRET-KEY'=$settings.SecretKey}
    $request=@{Method='Get';Headers=$headers;TimeoutSec=12;MaximumRedirection=0;UseBasicParsing=$true;ErrorAction='Stop'}
    $acct=(Invoke-WebRequest @request -Uri 'https://paper-api.alpaca.markets/v2/account').Content | ConvertFrom-Json
    if ($acct.id -ne $settings.ExpectedAccountId) {throw 'The paper account identity differs from the operator configuration.'}
    foreach ($url in @('https://paper-api.alpaca.markets/v2/positions','https://paper-api.alpaca.markets/v2/orders?status=open&nested=true&limit=500')) {
        $raw=(Invoke-WebRequest @request -Uri $url).Content
        if ($raw -notmatch '^\s*\[') {throw 'Paper broker did not return an exposure list.'}
        if ($raw -notmatch '^\s*\[\s*\]\s*$') {return $false}
    }
    return $true
}
function Site-Worker {
    # Distinguish an absent listener from a socket-query failure.
    $listeners=@(Get-NetTCPConnection -State Listen | Where-Object LocalPort -eq 10088)
    if ($listeners.Count -eq 0) {return $null}
    if ($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1') {throw 'Unexpected listener on the operator site port.'}
    $proc=Get-CimInstance Win32_Process -Filter "ProcessId=$($listeners[0].OwningProcess)"
    if (!$proc -or $proc.Name -ne 'dotnet.exe' -or $proc.CommandLine -notmatch $workerPattern) {throw 'The listener is not the expected site worker.'}
    return $proc
}
function Switch-Check {
    $reply=& $dotnet exec --depsfile $deps --runtimeconfig $runtime $launcher switch-check $cfg.manifest
    $rc=$LASTEXITCODE
    if ($rc -eq 20) {
        Disable-ScheduledTask -TaskName $TaskName -TaskPath '\' | Out-Null
        throw ('Predecessor check stopped: '+($reply -join ' '))
    }
    if ($rc -notin 0,11) {throw "Unable to verify predecessor and queue (exit $rc)."}
    return $rc
}
function Confirm-SiteHealth {
    $health=(Invoke-WebRequest -UseBasicParsing -Uri 'http://127.0.0.1:10088/health' -TimeoutSec 10).Content | ConvertFrom-Json
    if ($health.status -ne 'ok' -or $health.service -ne 'TradingFlow.Web') {throw 'Waiting for site health.'}
}
function Invoke-Handoff {
    Require-Hash $cfg.manifest $cfg.manifestFileSha256
    Require-Hash $cfg.reviews $cfg.reviewsSha256
    foreach ($file in $cfg.controlFiles.psobject.Properties) {Require-Hash $file.Name $file.Value}
    if (Test-Path -LiteralPath "$Spec.rollback") {
        Disable-ScheduledTask -TaskName $TaskName -TaskPath '\' | Out-Null
        return 'Handoff stopped after rollback; see the rollback receipt.'
    }
    if (Test-Path -LiteralPath "$Spec.rollback-pending") {
        Restore-PreviousSite ([IO.File]::ReadAllText("$Spec.rollback-pending"))
        return 'Reconciling the original worker after an unsuccessful rollout.'
    }
    if ([IO.File]::Exists($armed)) {
        if ([IO.File]::ReadAllText($armed) -ne $SpecHash) {throw 'Unexpected activation receipt.'}
        $worker=Site-Worker
        if (!$worker) {return 'Waiting for the activated site.'}
        Require-Hash (Join-Path $cfg.liveBin 'TradingFlow.Web.dll') $cfg.newFiles.'TradingFlow.Web.dll'
        & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $helperRoot 'Invoke-ScheduledChain.ps1') -Manifest $cfg.manifest -TaskName $TaskName
        if ($LASTEXITCODE -notin 0,10,20,75) {throw "Unexpected launcher exit $LASTEXITCODE"}
        return "Intraday launcher exit $LASTEXITCODE"
    }
    if ((Switch-Check) -eq 11) {return 'Waiting for published swing results or idle queues.'}
    $live=Test-Path -LiteralPath $cfg.liveBin
    $backed=Test-Path -LiteralPath $cfg.backupBin
    $staged=Test-Path -LiteralPath $cfg.stagedBin
    if (!$backed) {
        if (!$live -or !$staged) {throw 'Original and staged releases are both required before the switch.'}
        Require-Tree $cfg.liveBin $cfg.oldFiles
        Require-Tree $cfg.stagedBin $cfg.newFiles
        $worker=Site-Worker
        if (!$worker -and !(Test-Path -LiteralPath $switching)) {throw 'Original worker unavailable before handoff.'}
        if (!(Check-FlatAccount)) {return 'Waiting for zero positions and zero open paper orders.'}
        if ((Switch-Check) -ne 0) {return 'Waiting for the durable queue to drain.'}
        if ($worker) {
            Save-Receipt $switching $SpecHash
            & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $helperRoot 'Stop-ChainWorker.ps1') -WorkerId $worker.ProcessId -WorkerDll $workerDll
            if ($LASTEXITCODE -ne 0) {throw 'Graceful worker shutdown was not signalled.'}
            $process=Get-Process -Id $worker.ProcessId -ErrorAction SilentlyContinue
            if ($process -and !$process.WaitForExit(55000)) {throw 'Worker shutdown still in progress.'}
        }
        if ((Site-Worker)) {throw 'Another listener appeared during handoff.'}
        if (!(Check-FlatAccount) -or (Switch-Check) -ne 0) {
            & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $cfg.startScript -StartOnly | Out-Null
            return 'Activity appeared during drain; restarting the original worker and deferring.'
        }
        [IO.Directory]::Move($cfg.liveBin,$cfg.backupBin)
        $backed=$true; $live=$false
    }
    if (!(Test-Path -LiteralPath $switching) -or [IO.File]::ReadAllText($switching) -ne $SpecHash) {throw 'The staged swap has no matching drain receipt.'}
    if (!$live) {
        Require-Tree $cfg.backupBin $cfg.oldFiles
        Require-Tree $cfg.stagedBin $cfg.newFiles
        [IO.Directory]::Move($cfg.stagedBin,$cfg.liveBin)
    }
    Require-Tree $cfg.liveBin $cfg.newFiles
    $worker=Site-Worker
    if (!$worker) {
        & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $cfg.startScript -StartOnly | Out-Null
        if ($LASTEXITCODE -ne 0) {throw 'Existing site start script failed.'}
        for ($i=0;$i -lt 20 -and !$worker;$i++) {Start-Sleep -Seconds 2; $worker=Site-Worker}
    }
    if (!$worker) {throw 'Waiting for the new worker to listen.'}
    Confirm-SiteHealth
    Save-Receipt $armed $SpecHash
    return 'Verified new worker; first ORB plan may start on the next tick.'
}
function Restore-PreviousSite([string]$reason) {
    # A crash during shutdown or a rejected new release must not leave an idle workstation without its site.
    if (!(Test-Path -LiteralPath $switching) -or [IO.File]::Exists($armed) -or [IO.File]::ReadAllText($switching) -ne $SpecHash) {return}
    foreach ($file in $cfg.controlFiles.psobject.Properties) {Require-Hash $file.Name $file.Value}
    $worker=Site-Worker
    if (!(Test-Path -LiteralPath $cfg.backupBin)) {
        Require-Tree $cfg.liveBin $cfg.oldFiles
        if (!$worker) {
            & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $cfg.startScript -StartOnly | Out-Null
        }
        if ((Test-Path -LiteralPath "$Spec.rollback-pending") -and (Site-Worker)) {
            Confirm-SiteHealth
            Save-Receipt "$Spec.rollback" ("$(Get-Date -Format o) Restored previous worker. " + $reason)
        }
        return
    }
    if (!(Test-Path -LiteralPath "$Spec.rollback-pending")) {Save-Receipt "$Spec.rollback-pending" $reason}
    if ($worker) {
        if ((Switch-Check) -ne 0 -or !(Check-FlatAccount)) {return}
        & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $helperRoot 'Stop-ChainWorker.ps1') -WorkerId $worker.ProcessId -WorkerDll $workerDll
        if ($LASTEXITCODE -ne 0) {return}
        $process=Get-Process -Id $worker.ProcessId -ErrorAction SilentlyContinue
        if ($process -and !$process.WaitForExit(55000)) {return}
    }
    $starting=@(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object {$_.CommandLine -match $workerPattern})
    if ($starting.Count -or (Site-Worker)) {return}
    Require-Tree $cfg.backupBin $cfg.oldFiles
    if (Test-Path -LiteralPath $cfg.liveBin) {
        if (Test-Path -LiteralPath $cfg.stagedBin) {throw 'Ambiguous deployment directories during rollback.'}
        [IO.Directory]::Move($cfg.liveBin,$cfg.stagedBin)
    }
    [IO.Directory]::Move($cfg.backupBin,$cfg.liveBin)
    & $winps -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $cfg.startScript -StartOnly | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Original site restart needs another attempt.'}
    if ((Site-Worker)) {
        Confirm-SiteHealth
        Save-Receipt "$Spec.rollback" ("$(Get-Date -Format o) Restored previous worker. " + $reason)
    }
}
if ((Read-Hash $Spec) -ne $SpecHash) {throw 'The handoff specification changed.'}
$cfg=Get-Content -LiteralPath $Spec -Raw | ConvertFrom-Json
$siteRoot=[IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($cfg.startScript))
$dirs=@($cfg.liveBin,$cfg.stagedBin,$cfg.backupBin)
if ((Split-Path -Leaf $cfg.startScript) -ne 'update-site.ps1' -or $cfg.liveBin -ne (Join-Path $siteRoot 'bin') -or
    @($dirs | Sort-Object -Unique).Count -ne 3) {throw 'Invalid release switch paths.'}
foreach ($dir in $dirs) {
    if ([IO.Path]::GetFullPath($dir) -ne $dir -or [IO.Path]::GetDirectoryName($dir) -ne $siteRoot -or
        ((Test-Path -LiteralPath $dir) -and ((Get-Item -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint))) {throw 'Release directory is outside the pinned site root or is a link.'}
}
$workerDll=Join-Path $cfg.liveBin 'TradingFlow.Web.dll'
$workerPattern='(?i)\s+"?'+[regex]::Escape($workerDll)+'"?\s+--urls\s+http://127\.0\.0\.1:10088\s*$'
$armed="$Spec.activated"
$helperRoot=$PSScriptRoot
$switching="$Spec.draining"
$dotnet=Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
$winps=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$deps=Join-Path $PSScriptRoot 'TradingFlow.Web.deps.json'
$runtime=Join-Path $PSScriptRoot 'TradingFlow.Web.runtimeconfig.json'
$launcher=Join-Path $PSScriptRoot 'TradingFlow.SavedPlanChain.dll'
$env:DOTNET_gcServer='0'
$env:DOTNET_GCConserveMemory='5'
$owner=[IO.File]::Open("$Spec.lock",'OpenOrCreate','ReadWrite','None')
try {
    $message=Invoke-Handoff
    Save-Receipt "$Spec.status.txt" ("$(Get-Date -Format o) "+($message -join ' '))
} catch {
    $reason=$_.Exception.Message
    try {Restore-PreviousSite $reason} catch {$reason+="; recovery: "+$_.Exception.Message}
    Save-Receipt "$Spec.status.txt" ("$(Get-Date -Format o) Handoff deferred: "+$reason)
    exit 75
} finally { $owner.Dispose() }
