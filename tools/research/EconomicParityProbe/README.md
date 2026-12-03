# Pinned prior-build economic probe

This is an offline synthetic verification executable. It never starts an operator
job, opens an operator database, obtains provider history, or changes a canonical
strategy. Run it only under the approved single-worker memory guard.

Compile this exact probe source twice. Set `TradingFlowSourceRoot` to an isolated,
verified checkout/export of Git commit
`60f5f0f12fa113170dd1897267cfc714793765d3` for the old build; use the proposed source
tree for the other build. Keep separate artifact directories. Do not substitute
the proposed engine's `UseReferenceExecutionInputs` flag for the old build.
Record the source export/commit check, build commands and emitted assembly hashes
in the verification record. The report's build label alone does not prove source
provenance.

The current engine reads the original schema-2 catalog, including its declared
research warmup. The old reader receives a private catalog copy with only the
unsupported `research` field removed and the format header set to its supported
schema 1. Reports pin both file hashes and a normalized prior-reader-field hash;
all identities, profiles, classifications and active research flags are retained.
Canonical strategy/profile files are never edited. Per-case source rows, actual
seed/evaluation bounds and intended warmup values remain comparison inputs, so a
genuine preparation or decision-clock difference fails rather than being hidden.
This adapter does not claim the old binary supported configurable warmup.

Both processes receive the **same configuration root and archived saved-plan directory**,
for example `outputs/research-restart-plan-20261129`. The probe reads the exact
`source-saved-plan-{36306,63064,63065,63066}.json` files and checks their archived
configuration SHA-256 against the current profile YAML before combining its fees
with the archived run/cohort capital and risk limits. Reading them does not run
their original stock cohorts. Each exact strategy retains its own slippage and
short-borrow settings. The archived `typed-economic-parity` file
proves configuration equality only; it is not a prior economic result.

Invocation after separately guarded compilation:

```text
TradingFlow.EconomicParityProbe.exe run <common-config-root> <archived-plan-directory> <new-old-report.json> git:60f5f0f12fa113170dd1897267cfc714793765d3 <matching-old-Tests.dll>
TradingFlow.EconomicParityProbe.exe run <common-config-root> <archived-plan-directory> <new-current-report.json> proposed <matching-current-Tests.dll>
TradingFlow.EconomicParityProbe.exe compare <old-report.json> <current-report.json>
```

The test assembly argument is optional for the 13 execution-stage cases, but is
required for the end-to-end cases. Its source/binary must match the corresponding
engine build. The swing fixture admits an ordinary saved plan, then executes the
same admitted config through its existing ordinary runner at a short owned result
path. Before/after config hashes prove it was unchanged. Durable dispatch is
covered by separate launcher/claim tests, not this economic fixture. Canonical
ORB v3/v4/v5 use their normal runner paths. The representative momentum
fixture retains its own registered zero-slippage rule; it does not claim to be one
of the ten canonical swing identities. Its saved fees/risk settings are copied
before admission. The 13 canonical execution cases use their exact 5/10-bps rules.

Cost bindings are separate: plan 36306 supplies the ten swing cases and representative
swing book ($100,000, 0.5% risk, 20% notional, ten slots, $1 fixed fees). Plan 63064
supplies ORB v3 ($10,000, 1% risk, 25% notional, four slots, $1 fixed fees). Plans
63065 and 63066 separately supply ORB v4/v5 ($10,000, 1% risk, 100% notional,
twenty slots, zero fixed fees, $0.0035/share and 400% gross). Their old public
`resolvedSettings` omits commission and gross exposure; those values come from
the exact byte-matched `orb-published-recipe-profile.yaml`. Numerical assertions
check these values independently of parity hashes, and each case requires actual
fee-bearing fills with its per-share commission. Each binding retains separate
archive, profile and effective-cost SHA-256 evidence.

The ten canonical swing cases start from frozen synthetic candidates and use the
production five-minute IOC coordinator, shared risk planner and source-session
ledger. The three canonical intraday cases use the production intraday replay
adapter. These establish execution/accounting coverage, **not** canonical swing
setup/news/regime-gate coverage. The optional ORB cases include signal generation,
indicator preparation and normal economic execution for both currently published
entry-mode families. A previously published LEAN result is not imported as a
golden: its different code revision and frozen prepared source/result hashes need
a separate binding before it can support any claim about this build.

Reports retain every synthetic source row/calendar, exact identities/YAML hash,
planning settings, trades, fills, orders, pending state, failures and source-session
cash/equity evidence. Monthly observations are separate by book and explicitly
partial synthetic months. Full-run comparisons normalize only known
workspace-derived candidate IDs and their occurrences in order-ID labels; prices,
costs, quantities, clocks, decisions and cash/equity values remain exact. Compare
rejects unequal input/economic hashes, zero trades/fills, different archived-cost
bytes, and attempts to compare the same Backtesting binary with itself.

The complete 13 execution cases are also retained in a separately scoped
`.execution.json` before end-to-end work; that file cannot stand in for the full
17-case result. Trade fees publish at four decimals while raw fill ledgers retain
charged precision. Assertions respect that output precision and independently
reconcile raw cashflows; old/current hashes compare every recorded value exactly.

Successful compilation or comparison must be reported separately from unperformed
runs and from canonical full-strategy coverage. Synthetic ORB workspaces remain
retained under the temporary directory for review; the existing saved-plan fixture
owns and disposes its own synthetic directory.
