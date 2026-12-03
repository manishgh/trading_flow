[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$WorkerExecutable,
    [Parameter(Mandatory=$true)][string]$WorkerSha256,
    [Parameter(Mandatory=$true)][string]$DataRoot,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [Parameter(Mandatory=$true)][string]$OperatorDatabase,
    [Parameter(Mandatory=$true)][Guid]$OriginalJob,
    [Parameter(Mandatory=$true)][string]$RequestSha256
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$guard = Join-Path $PSScriptRoot 'TradingFlow.ResearchWorkerGuard.exe'
if (-not (Test-Path -LiteralPath $guard -PathType Leaf)) { throw 'Install this launcher beside the published ResearchWorkerGuard executable.' }
# All semantic checks, retired-request refusal and fixed memory limits are enforced in the native guard before process creation.
$guardArguments = @('replay', '--worker-executable', $WorkerExecutable, '--worker-sha256', $WorkerSha256,
    '--data-root', $DataRoot, '--output-directory', $OutputDirectory, '--operator-db', $OperatorDatabase,
    '--original-job', $OriginalJob.ToString('D'), '--request-sha256', $RequestSha256)
& $guard @guardArguments
exit $LASTEXITCODE
