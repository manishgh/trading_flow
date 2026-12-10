# Architecture

## Current System View

```mermaid
flowchart LR
    A["Alpaca Market Data"] --> N["OHLCV Normalizer"]
    CSV["CSV Replay"] --> N
    F["Finviz Screener"] --> D["Discovery Snapshot"]
    W["Database Wishlist"] --> D
    D --> U["Persist + Deduplicate + Warm"]
    U --> A

    N --> S["Hot Candle Cache"]
    Blob["TradingFlow candle archive"] --> S
    S --> TF["Required Timeframe Builder"]
    TF --> I["Indicator Engine"]
    I --> K["Strategy Decision Kernel"]

    News["Alpaca / Finviz / FinBERT Sidecar"] --> PT["Point-in-Time Catalyst Snapshot"]
    PT --> K
    D --> K

    FE["Finviz Earnings Calendar"] --> EM["Earnings Monitor"]
    News --> EM
    S --> EM
    EM --> EA["Advisory Earnings API"]

    K --> J["Candidate Transition Journal"]
    J --> R["Risk Engine"]
    R --> O{"Mode Router"}
    O --> B["Backtest Simulator"]
    O --> P["Alpaca Paper Router"]
    O --> L["Live Router Disabled By Default"]

    B --> BA["data/backtest/results"]
    P --> PA["data/paper/results"]
    L --> LA["data/live/results"]
```

## Assembly Map

*(For detailed namespace, CLI subcommand, Web route, and test-pinned asset locations, see [Code Map](code-map.md). Standalone `TradingFlow.WarmupService` is no longer part of the repository; candle warming runs via `TradingFlow.Cli` and the hosted Alpaca stream in `TradingFlow.Web`.)*

| Project | Responsibility |
|---|---|
| `TradingFlow.Domain` | Pure records and enums: strategies, run config, backtest results, orders, wishlists, news. No I/O. |
| `TradingFlow.Contracts` | Shared transport/API DTOs and boundary contracts consumed by Web, Mobile, and tests. |
| `TradingFlow.Engine` | Shared decision brain: indicators, signal generation, evaluator, risk/order planning, candle pipeline, universe screen, sessions, config parsing. |
| `TradingFlow.Backtesting` | Batch simulator (`BacktestRunner`) and `LiveRunner` (paper/live loop) built on `TradingFlow.Engine`. |
| `TradingFlow.Application` | Shared operator workflow orchestration services consumed by Web and CLI. |
| `TradingFlow.Data` | Persistence: local candle store, immutable evidence repository, SQLite (jobs, production order journal, wishlists, news, authorizations). |
| `TradingFlow.Alpaca` / `TradingFlow.Finviz` | Centralized Alpaca endpoint/broker/market-data/news adapters and Finviz screener support behind Engine interfaces. |
| `TradingFlow.Earnings` | Point-in-time earnings schedule/result monitoring and completed-bar reaction analysis; advisory only. |
| `TradingFlow.Web` | ASP.NET Core Razor Pages UI + `/api/v1` endpoints + SSE streams. Resolves config/credentials and calls application/engine services; does not compute indicators. |
| `TradingFlow.Cli` | Command-line entry point for backtests, data collection, and research workflows. |
| `TradingFlow.Research` / `.Orchestration` / `.Workflows` | Compiler-isolated research studies, trial registration, partition enforcement, immutable evidence publication, and promotion decisions. |
| `TradingFlow.PaperExperiment` | Isolated paper-experiment runner pinned to Alpaca's paper REST endpoint via `AlpacaEndpointResolver`. |
| `TradingFlow.Mobile` | .NET MAUI Android client targeting `TradingFlow.Web` APIs. |
| `TradingFlow.Etoro` | Dormant reference-only adapter excluded from production solution composition. |
| `sidecars/finbert-sentiment` | Optional Python FastAPI FinBERT sidecar (`POST /analyze`, pinned Hugging Face commit via `FINBERT_MODEL_REVISION`); falls back to VADER if unavailable. |

## One Brain Model

Backtest, paper, and live modes use the same strategy evaluation path:

```text
OHLCV candles
  -> required timeframe derivation
  -> indicator snapshots
  + persisted discovery/universe/regime evidence
  + point-in-time catalyst revisions
  -> immutable strategy admission profile
  -> shared decision kernel
  -> Discovered / DataWarming / Qualified / Armed / Triggered journal
  -> canonical pre-risk order plan
  -> twelve entry gates
  -> portfolio/risk sizing
  -> simulated, paper, or live execution sink
```

The source, candidate-journal implementation, and execution sink change by mode.
The strategy artifact, semantic decision kernel, transition graph, completed-bar
timing, and reasons do not. Backtests use an isolated in-memory candidate journal;
every discovery/decision is also flushed to a per-worker recovery journal before
evaluation continues. Paper/live use the SQLite operational journal. Completed
backtests atomically publish the candidate records and transition evidence in a
dedicated decision-audit sidecar and remove the recovery spools; interrupted workers
leave their uniquely named spools for diagnosis.
Candidate IDs include the owning run, so parallel runs cannot consume or revalidate
each other's setup.

The kernel's canonical order plan freezes strategy direction, trigger reference,
completed pre-fill stop, target policy/reference, slippage, and expiry. Account risk,
portfolio reservations, fills, and position protection remain downstream
responsibilities. Triggered candidates commit atomically (`Triggered -> Consumed`)
alongside the immutable order intent, its initial `INTENT` event, and the evidence
hashes that bind them. A database invariant permits only one intent per candidate.
An exact candidate that expires before reservation is atomically moved to `Expired`
without creating an intent. Strategy authorization and authoritative provider-session
evidence are resolved in the ordered gate chain; the provider trade date, rather than
a caller timestamp, owns the session-scoped intent identity.

Protective-stop reconciliation derives one deterministic owner intent per persisted
position generation, symbol, side, and replacement revision. A nonterminal owner is
reused when it is absent from a potentially stale broker snapshot, preventing changed
prices from creating a sibling stop. Broker-visible active coverage may add a
deterministic supplemental revision for only the remaining deficit. Canceled or
rejected owners may advance. A filled owner advances only after fresh broker queries
confirm both the fill and the exact remaining position. Broker/local quantity
mismatches continue through protective handling under EXE-08/09 while globally
blocking new entries. Account-scoped risk reservation commits with candidate
consumption and the intent. A leased dispatcher adopts exact broker contracts by
client order ID, recovers unsent intents, and leaves ambiguous submissions pending
instead of posting duplicates. Exact cumulative fills are projected idempotently
into account-scoped position and risk journals. Protective-stop replacement commands
and verified successor IDs are durable and recoverable. Replacement verification and
the successor lifecycle event commit atomically, and chained commands resolve the
latest verified successor. Recovery expires protection work from stale position
generations, resumes exits that crashed before preparation using their original
intent, and publishes its initial-cycle result into trading readiness.

A deterministic execution kernel models time-valid quote-side or explicitly synthetic
fills, shared bar liquidity, partial/no-fill outcomes, spread, slippage, impact, fees,
partial exits, stop-limit activation, and stable replay. Its stateful execution book
cannot reverse a position through competing exits, rejects conflicting idempotency
contracts, applies regulatory fees only to sell fills, and resolves ambiguous
stop/target bars conservatively. A conditional fill overlapping a mid-slice cancel
or replacement fails closed and requires a smaller input slice. The central
chronological coordinator uses that stateful book for the portfolio replay,
including shared liquidity, persistent remainders, and causally resting stop/target
orders. Live fills are protected before remainder or abort decisions.

Provider publication, receipt, update, and sentiment-completion timestamps remain
separate. A catalyst can influence a decision only at its recorded decision-known
time. Missing receipt, classification-version, or decision-availability evidence
fails closed; provider publication time is never promoted into receipt evidence.
Adapter provenance remains in canonical audit JSON but cannot alter the semantic
decision hash.

Wishlist setup observations and Market Predictor output are decision-support views.
They do not qualify, prioritize for execution, veto, or authorize an order. Manual
operator entry is a typed, paper-only policy; a selected strategy manages its exit
but the override cannot claim strategy authorization.

Short decisions are supported for deterministic research parity. Paper/live short
execution remains explicitly fail-closed until short-specific broker, borrow, risk,
protection, and reconciliation invariants are approved and verified.

## Operating Boundary Enforcement

The concise binding boundary is
[TradingFlow Operating Boundaries](operating-boundaries.md). Architecture enforces
it at four separate planes:

```mermaid
flowchart LR
    E["Immutable Evidence Plane"] --> U["Point-in-Time Universe Plane"]
    U --> Q["Research And Promotion Plane"]
    Q --> D["Shared Decision Brain"]
    D --> X["Mode-Specific Execution Sink"]

    E1["Real bars, quotes, news, calendar, actions"] --> E
    U1["Membership, issuer identity, listing dates"] --> U
    Q1["Registry, partitions, inference, holdout"] --> Q
    X --> B["Backtest"]
    X --> P["Paper"]
    X --> L["Live disabled"]
```

- `TradingFlow.Data/Evidence` stores and catalogs immutable content-addressed
  evidence and exact observed coverage.
- `TradingFlow.Engine/Universe` ranks and deduplicates point-in-time candidates and
  fails promotion closed when membership provenance is incomplete.
- `TradingFlow.Research` computes frozen swing studies without
  depending on UI or broker adapters.
- `TradingFlow.Research.Orchestration` and `TradingFlow.Research.Workflows` own trial
  registration, partition access, immutable output publication, and promotion
  decisions.

The earliest research observation is provider-supported 2016 evidence, not a minimum
company age. A later listing enters on its real effective membership date and remains
cold only until its own required completed-bar history exists. No layer may synthesize
pre-listing observations.

## Strategy Catalog Separation

Strategy files are classified explicitly by `configs/strategy-catalog.json`:

```text
configs/strategy-catalog.json
  explicit lifecycle & identity manifest; folder membership never implies promotion

configs/backtest/strategies/
  versioned strategy YAML recipes (canonical baselines and research variants)
```

Do not mutate a canonical strategy for experiments. Copy it into the
research/backtest strategy area, change the copy, run it, and capture the result in
the immutable research evidence catalog. Folder location is never lifecycle authority.

The immutable artifact identity is `(strategy_id, semantic_version,
content_sha256)`. Research/archive is catalog disposition; paper experiment, paper
shadow, and validated are exact-identity authorization grants. A run snapshot
records the explicit operation (`backtest`, `run_paper_experiment`, or
`run_paper_shadow`) and cannot mint a grant. Changed resolved content must use a new
semantic version.

Paper experiments are persisted under
`data/strategy-artifacts/paper-experiments` using atomic, content-addressed
directories and a bounded cross-process catalog lock. Publication writes the
immutable artifact before committing its grant; catalog visibility requires both,
so an interrupted publication can leave only an inert orphan artifact. The unified
authorization ledger is
`data/research/evidence/strategy-authorizations.db`. Paper shadow and validated
selection comes only from active ledger grants. Revocation, supersession,
identity-wide suspension, and prerequisite loss fail closed; protection and exits
continue during suspension.

The exact artifact identity and explicit run mode travel with the resolved strategy
through paper/live execution. Immediately before an entry order is persisted and
sent to the broker, the order service records an idempotent entry-admission token
against the current grant. A token already admitted for the same intent may finish
after a later revocation; no new intent can cross the boundary. Operator overrides
are separately identified and cannot claim strategy authorization.

Promotion requires an immutable authorization decision bound to the exact strategy
content hash. The current integrated decision is
`RETAIN_RESEARCH`; no strategy is paper-shadow or validated.

The deterministic execution book supports partial entry and exit fills and carries
their remainders across later bars. `BacktestTrade` remains the final aggregated
trade projection; execution-leg detail remains in the stateful replay events.

## Research Control Plane

Promotable research is restricted to one swing baseline and isolated additions:

```text
Swing:
  point-in-time universe
  -> frozen 12-1 momentum rank
  -> fixed portfolio slots
  -> isolated trend, VCP, or classified-catalyst additions
  -> optional completed sub-daily entry confirmation
  -> shared portfolio simulation
```

Every run is registered before outcomes are read. Exact observed coverage,
development, validation, embargo, and one-use holdout boundaries are immutable run
evidence. Dates cannot precede 2016 or the dataset's later complete point-in-time
coverage. A consumed holdout cannot be reopened under another label.

Research output is one canonical immutable package: report, formation/event ledger,
audit, statistical evidence, exclusions, effective sample size, cost stresses, and
promotion decision. Missing evidence produces `RETAIN_RESEARCH` or `REJECT`, never an
implicit pass.

## Web UI And Mobile

`TradingFlow.Web` is an ASP.NET Core Razor Pages app for local research and paper operations. Its
primary navigation follows the operator's workflow:

```text
Desk        -> wishlist monitoring, current evidence, news, and explicit symbol selection
Positions   -> broker positions, protection state, P/L, and reviewed close workflow
Research    -> backtests, optimization jobs, result details, and decision audits
Operations  -> paper runs, paper-job details, and wishlist administration
```

Trade Desk rows are read-only. A protected paper buy starts only after explicit symbol selection and
a server-owned review on the dedicated order ticket. The review token is short-lived and the server
revalidates broker and market evidence before confirmation. UI code calls application APIs; strategy,
risk, admission, execution, and orchestration remain outside Razor page logic.

The Android shell (`TradingFlow.Mobile`) uses `Watch`, `Earnings`, `Positions`, `Activity`, and `More`.
Symbol details and the reviewed paper-order ticket are secondary routes, so monitoring stays compact
while execution remains deliberate. See [UI Operator Runbook](ui-operator-runbook.md) for the
implemented navigation and safety boundaries.

The earnings calendar (`TradingFlow.Earnings`) is a separate advisory application module. It combines
point-in-time Finviz schedule/results, shared news, and completed Alpaca SIP bars, then exposes read
models to the web and Android clients. It does not call strategy execution or broker routing.

## Timeframe Model And Swing Execution Contract

Each strategy owns three timeframe roles:

```text
timeframe             -> signal/setup timeframe
execution.timeframe   -> entry, stop, target, trailing, and exit fill timeframe
confluence.timeframe  -> optional higher-timeframe trend filter
```

The run config declares provider downloads and a derivation source. The engine derives only the strategy-required missing timeframes.

For daily swing setups with sub-daily execution, a daily structural or multi-ATR stop is commonly
wider than 1% of entry price. That is valid when quantity is reduced so the planned dollar loss
remains within the account-equity risk budget while position notional is constrained independently.
The shared execution contract:

1. form the setup from a completed daily bar,
2. confirm on a completed 1h or 15m bar,
3. fill no earlier than the next executable bar,
4. derive the initial stop only from data known before that fill,
5. retain daily technical management while continuously honoring the hard broker stop, and
6. use the same planner and state machine in backtest, paper, and live modes.

## Portfolio Allocation And Stop Provenance

Each strategy is tested independently from the configured starting capital. Within one strategy test,
all tickers compete for simultaneous positions. Allocation is controlled by:

```text
portfolio.max_concurrent_positions
portfolio.max_position_notional_pct
portfolio.account_risk_budget_pct
```

With `max_concurrent_positions: 5` and `max_position_notional_pct: 20.0`,
each accepted trade gets at most one fifth of current equity. Candidate generation resolves the
strategy stop before portfolio admission and persists whether that resolved price came from an ATR
rule or a structural rule. Unified portfolio admission passes both the resolved price and its stop
kind to `SharedOrderRiskPlanner` so audit codes remain accurate. The planner never tightens a
strategy stop merely to force admission; it reduces quantity until estimated stop loss plus costs
fit `account_risk_budget_pct` of current account equity, subject to the separate notional cap.

The result contains per-strategy research portfolios and a unified portfolio.
The unified portfolio orders candidates by timestamp, explicit strategy ranking
score, and ticker, then makes all strategies share the same capital and slots.
Long and short exit simulation loops in `BacktestRunner` are intentionally kept as explicit
mirror implementations guarded by `BacktestSimulationCharacterizationTests`.

## Data Isolation And Repository Paths

Market-data and result roots are repository-relative, discovered using `TradingFlow.sln` as the
repository root marker so nested `configs` folders cannot create duplicate caches. Backtest, paper,
and live modes write to separate roots:

```text
data/backtest/raw, data/backtest/normalized, data/backtest/results
data/paper/raw,    data/paper/normalized,    data/paper/results
data/live/raw,     data/live/normalized,     data/live/results
```

Original market data, operational SQLite databases, paper-trading state, and published research
outcomes are preserved under [Backtesting And Research Retention](backtesting-research-retention.md).
Full retention keeps trade-level detail, rejection context, diagnostics, and accepted order detail
so failed strategies can be explained without rerunning.

## Storage And Operational State

In single-node and AKS deployments, storage is split across three tiers:

```text
/app/data     -> single-writer disk for SQLite and operational state
/app/backups  -> separate durable backup mount with optional Azure Blob archival
/app/cache    -> pod-local working files for high-churn candle/indicator state
```

SQLite runs in WAL mode with `synchronous=FULL` and must not live on Azure Files or another network
filesystem. Online backups are integrity-checked and SHA-256 manifested under `/app/backups`.
TradingFlow owns its own candle cache and archive; external ML/research tooling reads shared
analytical datasets without coupling TradingFlow's hot path to Parquet or feature-store writes.

SQLite persists:

- job persistence
- decision audit records
- ticker locks and local/single-node stream-owner leases
- active paper order projections
- the versioned production journal, including write-ahead order intents

The production order journal is the source of truth for order lifecycle. An order
intent and its initial `INTENT` event commit atomically. The shared submission
service then appends `SUBMITTED` before broker I/O and `ACKED` only from a broker
receipt. `LiveRunner` and mobile automation project typed broker updates through the
same `OrderLifecycleService`; cumulative partial fills and cancel requests are
append-only events. Mutable paper-order rows remain UI projections and must not be
used to infer terminal broker state. In particular, absence from an open-order
snapshot is not evidence of fill, cancellation, rejection, or expiry.

Order intents, symbol ownership, and account-scoped buying-power, gross-exposure,
heat, and position-slot reservations commit in one immediate SQLite transaction.
The dispatcher writes `SUBMITTED` before broker I/O, leases each intent across
processes, and first queries Alpaca by deterministic client order ID. Adoption
requires an exact symbol, side, quantity, type, time-in-force, order class,
extended-hours flag, and price/protection match. Ambiguous HTTP failures stay
`SUBMITTED`; recovery retries broker lookup and only resubmits after the configured
orphan window. Inactive runs cannot start a fresh broker post. Cancellations write
`CANCEL_PENDING` before DELETE and are retried by the recovery host. Trailing-stop
replacement verifies successor broker and client IDs atomically before advancing
caller state.

Position exits and protective stops are serialized by account, symbol, side, and a
stable position-generation ID. Every committed partial fill enters a visible
protection-pending state and is reconciled to broker-resting coverage before a
remainder or abort decision. Graceful shutdown closes a shared broker-mutation fence,
drains producers, and restores protection if flattening does not complete.
Extended-hours entries remain rejected because Alpaca cannot attach equivalent
broker-resting protection there; eligible risk-reducing exits may use an explicit
limit/DAY contract when enabled and a fresh quote is available. Regular-session
entries are standalone orders followed by an independently owned GTC stop.

Every broker position is subject to the EXE-09 protective-order invariant: startup
and periodic account reconciliation, plus immediate REST cross-checks after fills,
verify full opposite-side broker-resting stop coverage and repair deficits with a
risk-reducing `BACKSTOP` GTC stop while journaling an operator-acknowledged mismatch.
Position ownership is strategy-tagged in the append-only ledger (EXE-10) using
durable namespaced ticker leases that serialize concurrent entries without delaying
exits or protective stops.

`appsettings.local.json` and `launchSettings.json` are developer-machine files and are
ignored by Git. The local settings file is loaded only in Development. Production
credentials must be supplied by the deployment configuration and secret provider.

## Candle Event Pipeline And Market Evidence

Market data preparation runs through `CandlePipelineEngine` (batch/research) and
`StreamingMarketStateProcessor` (paper/live), both using bounded TPL Dataflow,
ordered per-ticker work, explicit backpressure, and `ICandleStore`:

```mermaid
flowchart LR
    R["Batched Market Data Reader / Leased SIP Stream"] --> B["Bounded Candle Channel"]
    B --> N["Normalize / Validate"]
    N --> T["Timeframe Derivation"]
    T --> I["Indicator Snapshots"]
    I --> S["Per-Ticker Strategy Workers"]
    S --> A["Audit / UI Events"]
    S --> Risk["Risk + Portfolio"]
    Risk --> X["Execution Sink"]
```

- A single leased Alpaca SIP owner fans normalized completed bars into per-symbol pipelines.
- Snapshot publication is fenced to the active stream ownership generation, including startup
  warming and immediate lease-loss invalidation.
- The local stream journal is fenced, recovers a torn final append, and applies deterministic
  `stream > provider > derived > other` precedence.
- Alpaca-declared no-trade intervals can complete a derived bucket without synthesizing price
  or volume; providers without declared omission semantics remain fail-closed.
- `TradingFlow.Web` does not compute indicators or strategy decisions; it resolves config/credentials
  and calls module APIs.

### RVOL And Cache Provenance

`IndicatorEngine` applies the immutable `us_equities_same_time_rvol_v1` profile.
Production participation evidence requires one SIP feed and `adjustment=all`; mixed,
unknown, or unexpected provenance produces no RVOL. The primary strategy value is
current cumulative cohort volume through the completed bar divided by the median at
the same New York exchange clock time over the exact 20 prior exchange sessions.
Overnight, premarket, regular, and postmarket cohorts never share samples. The Alpaca
calendar is required in production so holidays and early closes fail closed instead
of being inferred.

Historical cache manifests bind every reusable slice to its exact UTC range, provider,
feed, adjustment, schema, checksum, and coverage. Cache data files are immutable and
versioned; the manifest is the sole commit marker under a cross-process filesystem lock.
Adjusted candle snapshots expire under the versioned 24-hour freshness policy or
immediately when their explicit restatement revision changes.

Every strategy selects its measure through the typed `RelativeVolumeMeasure` value.
The shared `StrategyDecisionBrain` owns readiness and threshold rejection for
backtest, paper/live, API evaluation, wishlist monitoring, and mobile automation.
Finviz `vendor_reported_rvol` is retained only on discovery membership evidence and
has no reference path into engine/backtest strategy code.

Wishlist observation adds its symbols to the same reference-counted Alpaca stream and
reads `IMarketStateSnapshotProvider`; it never creates a parallel REST polling loop.

## Sentiment Sidecar (FinBERT)

`sidecars/finbert-sentiment` scores Alpaca news over HTTP (`POST /analyze`) without
embedding a Python/Hugging Face runtime inside .NET. Startup requires an explicitly
reviewed 40-character Hugging Face commit in `FINBERT_MODEL_REVISION` and loads only
from the local cache (`local_files_only`). If the sidecar is unavailable, TradingFlow
falls back to VADER so paper operations do not halt.
