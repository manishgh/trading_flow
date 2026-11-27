# Local LEAN replay of October ORB 1.2.0

This experiment replays one portfolio containing BKSY, BXDC, MRVL, OUST and PATH. The algorithm independently implements the frozen TradingFlow policy in C#. It places orders through LEAN and uses a custom fill model for the saved next-open execution rules, partial fills, slippage and fees. It reads the prepared Alpaca SIP data locally, with VIX excluded. The export project alone references TradingFlow for its input reader.

## Build and smoke test

Use PowerShell 7.5+, the .NET 10 SDK and Python 3.11+. From this directory, choose a local runtime path and a new results path. Installation restores the official QuantConnect.Lean 2.5.18257 NuGet package and retrieves three checksum-pinned configuration and reference files from QuantConnect/Lean commit `530072ee159c591b31b14e45843bb59226f7ce60`. The runner executes the official QuantConnect.Lean.Launcher.dll locally.

```powershell
$rt = Join-Path $env:LOCALAPPDATA 'LeanOrbResearch'
$out = Join-Path $rt 'fixture-1'
./Install-Lean.ps1 -RuntimeRoot $rt
dotnet run --project LeanOrbComparison.Fixtures.csproj -c Release --artifacts-path "$rt/build"
python fixture.py "$out-input"
$engine = Join-Path $rt 'build/bin/LeanHost/release'
$algo = Join-Path $rt 'build/bin/LeanOrbComparison.Algorithm/release/LeanOrbComparison.Algorithm.dll'
./Run-Lean.ps1 -EngineDir $engine -ReferenceRoot $rt -AlgorithmDll $algo -InputDir "$out-input" -ResultDir $out
```

## Run the scheduled cohort

Read the local chain and job database to find the Group 2 book, prepared request and journal-selected snapshot.

```powershell
$chain = "$env:LOCALAPPDATA/TradingFlow/SavedPlanChain/chains/20261127-october-orb/chain.json"
$job = python primary.py 'V:/trading_flow/data/tradingflow.db' $chain | ConvertFrom-Json
$job
```

Once the status is `snapshot_ready`, export the inputs to a fresh directory. The exporter checks the serialized resolved strategy, symbols, costs, window and hashes before publishing its input manifest. For a relocated archive, append the original and relocated data roots as positional arguments. If a source interval is absent, only independently verified evidence for this book can establish a quiet interval. The optional exporter arguments are `--quiet report.json report-sha256 result.json result-sha256`. Preserve an inconclusive result where that evidence is unavailable.

```powershell
$inputs = Join-Path $rt '63064-group2-input'
$run = Join-Path $rt '63064-group2-replay'
dotnet run --project Export/Export.csproj -c Release --artifacts-path "$rt/build" -- $job.requestPath $job.requestSha256 $job.snapshotPath $job.snapshotSha256 $job.bookId $inputs
./Run-Lean.ps1 -EngineDir $engine -ReferenceRoot $rt -AlgorithmDll $algo -InputDir $inputs -ResultDir $run
```

When TradingFlow publishes the completed book, obtain its result path and SHA-256 from the publication record. Supply both to the comparator. Retain the native result, order events, input and runtime hashes, and the comparison JSON together.

```powershell
python compare.py $publishedResult $publishedResultSha256 $inputs $run "$run/trade-comparison.json"
```

The comparator joins TradingFlow fills to their source bars through the execution audit. It checks the independent ledger against native LEAN order IDs, status, UTC event time, signed shares, prices, fee totals and messages. The output records differences between source bars, modeled fill times and reasons, and reports comparable end-of-session cash and equity. Five-minute OHLC cannot establish the actual sequence of trades inside each bar.
