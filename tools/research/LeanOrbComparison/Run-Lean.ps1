#Requires -Version 7.5
[CmdletBinding()]
param([Parameter(Mandatory)][string]$EngineDir,[Parameter(Mandatory)][string]$ReferenceRoot,
      [Parameter(Mandatory)][string]$AlgorithmDll,[Parameter(Mandatory)][string]$InputDir,
      [Parameter(Mandatory)][string]$ResultDir,[string]$Python='python')
$ErrorActionPreference='Stop'
$engine=(Resolve-Path -LiteralPath $EngineDir).Path
$ref=(Resolve-Path -LiteralPath $ReferenceRoot).Path
$algo=(Resolve-Path -LiteralPath $AlgorithmDll).Path
$inputs=(Resolve-Path -LiteralPath $InputDir).Path
$out=[IO.Path]::GetFullPath($ResultDir)
if(Test-Path -LiteralPath $out){throw 'Choose a new result directory; earlier attempts are retained.'}
$manifestPath=Join-Path $inputs 'input.json'
$inputHash=(Get-FileHash -LiteralPath $manifestPath).Hash
$m=Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json -AsHashtable -DateKind String
# Reject missing, additional, or changed files that the algorithm might consume.
function Confirm-Inputs {
    if((Get-FileHash -LiteralPath $manifestPath).Hash -ne $inputHash){throw 'Input manifest changed.'}
    $actual=@(Get-ChildItem -LiteralPath $inputs -File | Where-Object Name -ne 'input.json')
    if($actual.Count -ne $m.files.Count){throw 'Input file set differs.'}
    foreach($f in $actual){if((Get-FileHash -LiteralPath $f.FullName).Hash -ne $m.files[$f.Name]){throw "Input checksum differs: $($f.Name)"}}
}
Confirm-Inputs
$assets=Import-PowerShellDataFile (Join-Path $PSScriptRoot 'ReferenceAssets.psd1')
function Get-RuntimeHashes {
    $hashes=[ordered]@{}
    foreach($name in ($assets.Keys | Sort-Object)){
        $hashes[$name]=(Get-FileHash -LiteralPath (Join-Path $ref $name)).Hash
        if($hashes[$name] -ne $assets[$name]){throw "Unexpected LEAN reference file: $name"}
    }
    $deps=Get-Content -Raw -LiteralPath (Join-Path $engine 'LeanHost.deps.json') | ConvertFrom-Json -AsHashtable
    if(!$deps.libraries.Contains('QuantConnect.Lean/2.5.18257')){throw 'Unexpected LEAN host package.'}
    $names=@('LeanHost.deps.json','LeanHost.runtimeconfig.json') + @(Get-ChildItem -LiteralPath $engine -Filter 'QuantConnect*.dll' -File | Sort-Object Name | ForEach-Object Name)
    foreach($name in $names){$hashes[$name]=(Get-FileHash -LiteralPath (Join-Path $engine $name)).Hash}
    $hashes['algorithm']=(Get-FileHash -LiteralPath $algo).Hash
    return $hashes
}
$runtimeHashes=Get-RuntimeHashes
[void][IO.Directory]::CreateDirectory($out)
$template=Join-Path $ref 'Launcher/config.json'
$cfg=Get-Content -Raw -LiteralPath $template | ConvertFrom-Json -AsHashtable -DateKind String
$cfg['environments']=@{backtesting=$cfg.environments.backtesting}
$cfg['environment']='backtesting'
$cfg['algorithm-type-name']='OrbComparisonAlgorithm'
$cfg['algorithm-language']='CSharp'
$cfg['algorithm-location']=$algo
$cfg['data-folder']=Join-Path $ref 'Data'
$cfg['composer-dll-directory']=$engine
$cfg['results-destination-folder']=$out
$cfg['object-store-root']=Join-Path $out 'storage'
$cfg['close-automatically']=$true
$configPath=Join-Path $out 'config.json'
[IO.File]::WriteAllText($configPath,($cfg|ConvertTo-Json -Depth 12))
$env:ORB_INPUT=$inputs
$env:ORB_OUTPUT=$out
$env:ORB_START=[string]$m.start
$env:ORB_END=[string]$m.end
$env:ORB_SYMBOLS=$m.symbols -join ','
$env:DOTNET_gcServer='0'
$env:DOTNET_GCConserveMemory='5'
$receipts=[ordered]@{engineVersion='2.5.18257';sourceCommit='530072ee159c591b31b14e45843bb59226f7ce60';inputManifestSha256=$inputHash;inputKind=$m.kind;preparedSnapshotSha256=$m.snapshotSha256;algorithmSha256=(Get-FileHash -LiteralPath $algo).Hash;status='started'}
$receiptPath=Join-Path $out 'comparison-run.json'
$receipts.runtimeHashes=$runtimeHashes
[IO.File]::WriteAllText($receiptPath,($receipts|ConvertTo-Json))
Push-Location -LiteralPath $out
try {
    & dotnet exec --depsfile (Join-Path $engine 'LeanHost.deps.json') --runtimeconfig (Join-Path $engine 'LeanHost.runtimeconfig.json') (Join-Path $engine 'QuantConnect.Lean.Launcher.dll') --config $configPath *> (Join-Path $out 'engine.log')
    if($LASTEXITCODE){throw "LEAN returned $LASTEXITCODE; see engine.log."}
    Confirm-Inputs
    if ((ConvertTo-Json (Get-RuntimeHashes) -Compress) -cne (ConvertTo-Json $runtimeHashes -Compress)){throw 'LEAN engine or algorithm changed during execution.'}
    foreach($name in @('fills.jsonl','sessions.jsonl','events.jsonl','limitations.json')){
        if(!(Test-Path -LiteralPath (Join-Path $out $name) -PathType Leaf)){throw "LEAN output is incomplete: $name"}
    }
    $runtimeResult=Get-ChildItem -LiteralPath $out -Filter '*.json' -File | Where-Object Name -eq 'OrbComparisonAlgorithm.json'
    if(!$runtimeResult){throw 'Native LEAN result was not published.'}
    $native=Get-Content -Raw -LiteralPath $runtimeResult.FullName | ConvertFrom-Json -AsHashtable -DateKind String
    if ($native.state.Status -ne 'Completed' -or $native.state.RuntimeError){throw 'Native LEAN result did not finish cleanly.'}
    $proof= & $Python (Join-Path $PSScriptRoot 'verify_bars.py') $inputs $out
    if ($LASTEXITCODE){throw 'Native ingestion differs from the comparison input. See ingestion.json and engine.log.'}
    [IO.File]::WriteAllText((Join-Path $out 'input-parity.json'),($proof -join [Environment]::NewLine))
    $limits=Get-Content -Raw -LiteralPath (Join-Path $out 'limitations.json') | ConvertFrom-Json
    if (@($limits.engineFailures).Count -gt 0){throw 'Native order processing failed to reconcile with the execution policy.'}
    if ($m.kind -eq 'synthetic fixture' -and $limits.realLeanFillCount -eq 0){throw 'Synthetic fixture did not generate a real LEAN fill.'}
    $artifacts=[ordered]@{}
    foreach($name in @('fills.jsonl','sessions.jsonl','events.jsonl','limitations.json','ingestion.json','input-parity.json','OrbComparisonAlgorithm-order-events.json')){
        $artifacts[$name]=(Get-FileHash -LiteralPath (Join-Path $out $name)).Hash
    }
    $receipts.artifacts=$artifacts
    $receipts.status='completed'
    $receipts.nativeResultSha256=(Get-FileHash -LiteralPath $runtimeResult.FullName).Hash
} catch {
    $receipts.status='failed'
    $receipts.error=$_.Exception.Message
    throw
} finally {
    [IO.File]::WriteAllText($receiptPath,($receipts|ConvertTo-Json))
    Pop-Location
}
Write-Output "Local LEAN backtest completed in $out"
