# Runs one saved-plan chain tick. Task Scheduler repeats it until the chain ends.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9._-]+$')][string]$TaskName
)
$ErrorActionPreference = 'Stop'
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
$deps = Join-Path $PSScriptRoot 'TradingFlow.Web.deps.json'
$config = Join-Path $PSScriptRoot 'TradingFlow.Web.runtimeconfig.json'
$launcher = Join-Path $PSScriptRoot 'TradingFlow.SavedPlanChain.dll'
$env:DOTNET_gcServer = '0'
$env:DOTNET_GCConserveMemory = '5'
$resultPath = "$Manifest.scheduler.txt"
try {
    # Windows PowerShell turns redirected native stderr into error records.
    $ErrorActionPreference = 'Continue'
    $output = & $dotnet exec --depsfile $deps --runtimeconfig $config $launcher tick $Manifest 2>&1
    $result = $LASTEXITCODE
    $message = ($output | Out-String).Trim()
} catch {
    $message = $_.Exception.Message
    $result = 75
} finally {
    $ErrorActionPreference = 'Stop'
}
# Keep the last invocation visible and bounded, including failures before the CLR starts.
$temporary = "$resultPath.$PID.tmp"
[IO.File]::WriteAllText($temporary, "$(Get-Date -Format o) exit=$result`r`n$message")
if (Test-Path -LiteralPath $resultPath) {
    [IO.File]::Replace($temporary, $resultPath, [System.Management.Automation.Language.NullString]::Value)
} else {
    [IO.File]::Move($temporary, $resultPath)
}
if ($result -in 10,20) {
    # Terminal chain state is durable even if Windows cannot disable the task.
    Disable-ScheduledTask -TaskName $TaskName -TaskPath '\' -ErrorAction Stop | Out-Null
}
exit $result
