#Requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RuntimeRoot)
$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath($RuntimeRoot)
$revision='530072ee159c591b31b14e45843bb59226f7ce60'
$assets=Import-PowerShellDataFile (Join-Path $PSScriptRoot 'ReferenceAssets.psd1')
foreach($entry in $assets.GetEnumerator()){
    $dest=Join-Path $root $entry.Key
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
    if (!(Test-Path -LiteralPath $dest)) {
        $part="$dest.$PID.pending"
        try {
            Invoke-WebRequest -Uri "https://raw.githubusercontent.com/QuantConnect/Lean/$revision/$($entry.Key)" -OutFile $part
            if ((Get-FileHash -LiteralPath $part).Hash -ne $entry.Value){throw "Reference checksum mismatch: $($entry.Key)"}
            [IO.File]::Move($part,$dest)
        } finally {if (Test-Path -LiteralPath $part){Remove-Item -LiteralPath $part}}
    }
    if ((Get-FileHash -LiteralPath $dest).Hash -ne $entry.Value){throw "Existing LEAN reference checksum mismatch: $dest"}
}
dotnet build (Join-Path $PSScriptRoot 'Host/LeanHost.csproj') -c Release --artifacts-path (Join-Path $root 'build') --disable-build-servers -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE){throw 'LEAN host build failed.'}
$engine=Join-Path $root 'build/bin/LeanHost/release'
dotnet build (Join-Path $PSScriptRoot 'LeanOrbComparison.Algorithm.csproj') -c Release --artifacts-path (Join-Path $root 'build') --disable-build-servers -m:1 -p:UseSharedCompilation=false "-p:LeanBin=$engine"
if ($LASTEXITCODE){throw 'LEAN algorithm build failed.'}
