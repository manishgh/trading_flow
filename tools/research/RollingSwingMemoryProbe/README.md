# Guarded rolling swing memory proof

This one-process harness invokes only
`TradingFlow.Tests.RollingSwingMemoryProbe.RunAsync`. It cannot select an operator
job, external provider or saved economic plan. A lazy synthetic source supplies
300–3,000 deterministic weekday sessions of raw daily and regular-session 5m
bars. Its first 270 sessions warm the ordinary indicator path; the last 30 form
the beginning of the normal swing evaluation window. Longer cases extend its end,
keeping the same start, warmup, symbols, one strategy and zero dependency symbols.
After session 310 the synthetic close stays at a positive 80, with no new momentum
setups; this varies history length without growing the economic book indefinitely.
The test uses an isolated registered strategy
and the normal validated BacktestRunner and chronological portfolio.

Reference and rolling modes share exact strategy, price, time, fee, portfolio and
logical candidate-identity settings. The internal reference seam switches only
source storage and disables the downstream execution spool. Each proof requires
nonzero completed trades and fills and records their complete canonical hashes
and evidence. Fixture-owned inputs and intermediate files are removed after all
runner handles close; the copied proof remains.

Build the shared Release test artifacts once, then this lightweight executable:

```powershell
dotnet build src/TradingFlow.Tests/TradingFlow.Tests.csproj -c Release -m:1
dotnet build tools/research/RollingSwingMemoryProbe/TradingFlow.RollingSwingMemoryProbe.csproj -c Release -m:1
```

Focused tests:

```text
FullyQualifiedName~RollingCandleSeriesStoreTests|FullyQualifiedName~RollingCandlePipelineTests|FullyQualifiedName~RollingSwingMemoryProbeTests
```

Run cases sequentially under the real ResearchWorkerGuard, with production
3,000,000,000-byte hard limit and 90% used-physical-RAM stop. Do not run a build
or another probe alongside them. Reuse one durable synthetic stop-latch path for
the entire measurement series; if any case stops, preserve its latch and do not
continue automatically.

```powershell
& '<guard>/TradingFlow.ResearchWorkerGuard.exe' run `
  --output-directory '<new-proof-root>/symbols-4-reference' `
  --stop-latch '<new-proof-root>/series-stop.json' `
  --working-directory '<repository>' `
  -- '<probe>/TradingFlow.RollingSwingMemoryProbe.exe' `
  '<shared-release-tests>/TradingFlow.Tests.dll' 4 reference `
  '<new-proof-root>/logical-symbols-4' `
  '<new-proof-root>/symbols-4-reference/probe.json'
```

The remaining cases change only symbols/storage/physical output paths:
`4 rolling`, `40 reference`, `40 rolling`. Keep the same logical root for each
reference/rolling pair. Those source sizes are 93,600 and 936,000 fine rows,
respectively: a true 10× source-row increase. The sealed fixture accepts at most
80 symbols. Any new comparison size must remain below the actual host's memory
headroom; the real guard refuses or stops it before the host's hard RAM gate.

For the separate **time horizon** comparison, keep the symbol count at 4 and add
the optional sixth argument: `300` versus `3000`. Run reference and rolling once
for each horizon, sequentially under the same series latch, and keep a common
logical root within each pair. These cases read 93,600 and 936,000 fine rows with
identical symbol, strategy and dependency counts. The symbol comparison alone
cannot establish that memory remains bounded as time history grows. If host
headroom prevents 3,000 sessions, record the actual smaller horizon and ratio.

Each `probe.json` reports private bytes sampled every 10 ms, working-set samples,
Windows process peak working set and peak page-file usage, source-row count,
session, strategy and dependency-symbol counts,
nonzero trade/fill counts and hashes. The guard independently retains its native
100 ms samples, terminal outcome and raw stdout/stderr. Report sampled-private
peaks as sampled measurements rather than claiming they are kernel high-water
marks. Compare trade and fill SHA-256 values within each size before interpreting
memory differences. No results from these synthetic fixtures authorize a real
research, paper or broker run.

The optional seventh argument selects `swing` (default), `news`, or `intraday`.
The `news` case uses required positive synthetic news, actual five-minute execution inputs and
one SPY benchmark dependency. Its news cache is generated in the owned workspace,
with explicitly synthetic fixed event/receipt/assessment clocks, and streamed
through the normal cached-news and shared decision paths. No provider or operator
cache is contacted. The `intraday` case uses the existing exact test-owned ORB
artifact and its normal intraday runner, two stocks competing for one position and
one SPY dependency. It accepts 30–3,000 sessions; use two symbols. Source fine-row
counts include both stocks and SPY (`sessions × 78 × 3`). Its twenty prior
sessions warm the baseline and the remaining sessions extend evaluation history.
The focused 30-session reference/rolling pair took 128 seconds on the current host;
start the measured intraday horizon comparison at 30 versus 60 sessions (2×) and
record actual elapsed time before considering denser histories. A 3000-session
case is supported by the fixture bound but is not required or implied by that
2× measurement. All scenarios refuse to publish a successful proof without nonzero completed
trades and fills.

The optional eighth argument selects 1–4 independent books. Each runs sequentially
with its own runner, fixture storage, starting capital, positions and logical
identity; `bookProofs` contains each book's hashes and counts. This measures
sequential book lifetime and does not claim concurrent-book memory scaling.
Keep book count and scenario fixed within every horizon comparison. Passing unit
parity cases alone does not establish memory scaling: retain separate guarded
reference/rolling measurements for each claimed scenario and book count.

The final `capacity` stage is sealed to `618 rolling <logical-root> <proof> 300
capacity 1`. It uses 300 daily sessions for each stock and 50 complete fine
sessions (20 before evaluation plus 30 evaluation): exactly 2,410,200 fine rows,
with required synthetic news, five-minute execution inputs, one SPY benchmark and one
worker. Only this isolated test fixture's replay-row allowance is 3,000,000 and
its candidate allowance is 25,000 (above the 618 × 30 = 18,540 daily opportunity
upper bound). Proofs distinguish candidate counts from completed trades and fills.
An initial attempt stopped at the inherited 10,000-candidate fixture limit after
about 30 minutes, with native peaks of 681,885,696 private bytes and 773,812,224
resident bytes. That attempt did not complete capacity or hit a RAM gate; its
terminal record remains retained before a separately recorded rerun.
Production caps and economic-job source requests are unchanged. The source window
is declared when generating this fixture, never implemented by dropping collected
rows. This capacity case does not cover 300 fine sessions for 618 stocks and cannot
replace a fixed-symbol fine-horizon reference/rolling proof. Report the measured
2–4× or 10× ratio honestly rather than treating the fixture's maximum as measured.

Before launching capacity, use `ScratchBytesBeforeCleanup` from a completed small
news case to estimate source/projection/journal disk costs at 2,410,200 fine rows,
retain space for SQLite temporary writes, and check actual free space on the
fixture temp volume. If necessary, launch with TEMP/TMP set to a separate owned
synthetic scratch volume. Preserve guard samples and require both a history-memory
plateau from the paired horizon cases and an actual 618-stock peak below both RAM
gates before claiming capacity headroom. A fixture that stops at a guard limit
does not establish that headroom.
