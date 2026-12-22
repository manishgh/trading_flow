# Research worker memory guard

This separate Windows x64 launcher supervises one local research worker. It does
not start the Web/paper host, claim an old queue job, change an admission, restart
a stopped worker, or alter historical launch files.

The production kernel process committed-memory cap is exactly **3,000,000,000
bytes**, installed while the child is suspended, before any worker code executes.
The Job Object also forbids a second process and kills its worker when the last
supervisor-owned job handle closes, including an abrupt supervisor death. Only
stdout, stderr and NUL stdin handles are inherited.

The supervisor checks private committed bytes, resident working set and Windows
physical RAM every 100 ms. It stops its owned worker when resident bytes reach
3,000,000,000 or used physical RAM reaches 90% of total physical RAM. The physical
comparison uses total minus available bytes, without percentage rounding. The
same host check runs before process creation. Counter/notification/ownership
failures stop the owned worker and refuse further starts.

Windows' ordinary process-limit messages are advisory. A separate guaranteed
JobObjectNotificationLimitInformation memory notification is installed one OS
page below the hard cap (**2,999,995,904 bytes** with 4 KiB pages), and its violation
receipt is queried. This small conservative notification margin complements the
exact hard cap, advisory rejected-allocation notifications, and sampled counters.
A large allocation beyond the hard cap is denied by the kernel even if its
advisory message is lost. See the Microsoft documentation for
[Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)
and [notification limits](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_notification_limit_information).

Every attempt requires a new output directory with `status.jsonl`, `stdout.log`
and `stderr.log`. Status records contain argv's SHA-256, never the raw potentially
authenticated arguments. Child argv and authentication environment are passed
directly without cmd/PowerShell interpolation. The durable shared stop file is
installed before worker creation. Memory stops, failures, cancellation or
supervisor death leave it present; every later attempt refuses before creating a
worker. Normal exit zero clears only that invocation's temporary pending latch.
There is no automatic latch reset or worker restart.

## Build, publish and native tests

```powershell
dotnet build tools/research/ResearchWorkerGuard/TradingFlow.ResearchWorkerGuard.csproj -c Release -m:1
dotnet publish tools/research/ResearchWorkerGuard/TradingFlow.ResearchWorkerGuard.csproj -c Release -m:1 -o <new-staging-folder>
& '<new-staging-folder>/TradingFlow.ResearchWorkerGuard.exe' --self-test '<new-owned-synthetic-proof-folder>'
```

Publish/install the complete output directory, including its runtime files and
`Invoke-GuardedBacktest.ps1`. The .NET 10 Windows x64 runtime is required. The native
self-tests launch only this executable's bounded synthetic children (at most
256 MiB of allocated native payload). Lower test limits and simulated host
pressure cannot be selected for a caller-supplied production worker.

## Dedicated local replay entry

Use this entry for a newly selected, separately reviewed local cohort. It verifies
the explicit local CLI apphost hash and pins its shared data/registry paths. The
ordinary `backtest-prepared-replay` command still verifies the exact deployed
review, source inputs, snapshot, code identity, cutoff and stale worker ownership.
An unadmitted cohort remains refused. This launcher does not create its admission.

```powershell
& '<installed-guard-folder>/TradingFlow.ResearchWorkerGuard.exe' replay `
  --worker-executable '<approved-new-cli-folder>/TradingFlow.Cli.exe' `
  --worker-sha256 '<approved-apphost-sha256>' `
  --data-root 'V:\trading_flow\data' `
  --operator-db 'V:\trading_flow\data\tradingflow.db' `
  --output-directory '<new-attempt-output-folder>' `
  --original-job '<newly-approved-source-job-guid>' `
  --request-sha256 '<newly-reviewed-request-sha256>'
```

Its stable shared stop latch is
`V:\trading_flow\data\research\worker-memory.stop.json`. The existing deployment
review-file environment remains inherited. The dedicated entry always refuses
the retired original `617d4487-09ea-cf5a-a210-d4943a66d6eb` and retired replacement
request `48d164dd51505391eea10d4c373de1152ae7dafab68b77ebed174550c2362ee3`.
The pinned old `run-once.ps1` is preserved and is not the new entry point.

## Manual retry of an interrupted saved-plan book

The saved-plan chain's source was removed from this repository on 22 December 2026.
This section applies only to a copy that is already installed.

The saved-plan chain has a separate operator-initiated retry for the first
unpublished book. It requires the exact admitted code identity and an expired
lease whose local worker process has exited. Use a retry-capable deployment with
that identity. An admission pinned to a different build requires a separately
reviewed migration or compatible replacement before its chain can advance.

Park automatic launches while reviewing the failed attempt. Retain the previous
intent, supervisor logs, and sticky stop record. Acknowledge the active stop
through the operator process and keep its reviewed bytes at a separate archive
path. The retry command refuses while the active latch exists. It requires the
previous intent, native terminal status and coordinator exit receipt to agree
with the archived stop's PID, outcome and timestamps. An incomplete historical
receipt requires separate review. The coordinator records the new intent in the
application journal. The worker verifies that decision and the native guard's
successful preflight and assignment before it can acquire a lease.

```powershell
& '<installed-chain-folder>/TradingFlow.SavedPlanChain.exe' retry '<chain.json>' '<authorization.json>'
```

In the authorization JSON, use `schemaVersion` 1, a fresh `authorizationId` GUID,
the exact `jobId`, the chain state's `manifestSha256`, and the saved
`codeSha256`. Supply `priorLease` with `token`, `attemptCount`, `owner`, and
`expiresAtUtcTicks` from the expired queue row. The `candleSnapshotSha256` comes
from the original application journal. Use the original attempt directory name
for `priorAttemptId` and the file SHA-256 of its `status.jsonl` for
`priorStatusSha256`. Include the absolute `archivedStopRecordPath`, its file
`archivedStopRecordSha256`, and a `reason` documenting the operator's decision.

The new intent preserves the prior progress, lease and authorization. The
supported scope is a frozen ranked evidence-catalog daily candle book.
The worker checks the captured configuration and strategy definitions against
the original prepared book. News, intraday or SIP trade-print execution,
discovery and decision-context evidence require separately frozen original
selections before retry can support them. The worker reads the original
candles, then atomically increments the attempt count and replaces the expired
lease token under the same job ID.
Attempt files stay separate. Only the winning live lease can complete the
durable job. The chain becomes active again after the queue result and research
publication both confirm completion.

## Generic fixed-policy entry

```powershell
& '<installed-guard-folder>/TradingFlow.ResearchWorkerGuard.exe' run `
  --output-directory '<new-attempt-output-folder>' `
  --stop-latch '<durable-shared-stop-file-outside-run-workspaces>' `
  --working-directory '<existing-working-folder>' `
  -- '<absolute-worker-executable>' <exact-worker-argv>
```

Production entry points have no threshold override. Exit zero means normal worker
completion; 137 means a memory/physical-RAM stop, 130 means operator cancellation,
1 means a worker failure, and 125 means refusal or a supervisor failure. Status
and original worker exit code distinguish these outcomes. Automatic launch,
rollback and scheduling controls must honor the shared latch; changing existing
operator controls is a separate integration step.
