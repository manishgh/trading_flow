# TradingFlow

`trading_flow` is a config-driven US-equities research, backtesting, and paper-trading system built around one shared decision brain (`TradingFlow.Engine`) across backtest, paper, and future live modes.

Start with the [Documentation Index](docs/README.md), [Code Map](docs/code-map.md), [Architecture](docs/architecture.md), and [User Guide](docs/user-guide.md). The binding product, market, provider, historical-data, execution, and promotion rules are in [Operating Boundaries](docs/operating-boundaries.md).

---

## Who decides which candle dates are usable

Market Predictor chooses and records its training, validation and test dates for each experiment. Candle Service supplies the requested history, including the lookback for current scoring. Access to a file never makes its contents eligible for training or establishes when a candle was known.

**Opus, Codex and all other contributors must get explicit owner approval before adding or changing any date restriction on a shared data reader.** Never infer a service restriction from a model's test window. This applies to defaults, file selection, catalogue entries, IPC requests and client libraries. Report real gaps and preserve timestamps, revisions, checksums and reader isolation. TradingFlow's existing research holdout continues to apply to TradingFlow.

## Core Design Principles

- **One Shared Decision Brain:** Backtest, paper, and future live modes execute the exact same indicator (`Skender.Stock.Indicators`), signal (`SignalGenerator`), evaluation (`BasicStrategyEvaluator` + `StrategyDecisionKernel`), risk/order planning (`OrderSubmissionService`), and technical exit (`TechnicalExecutionEngine`) path.
- **Provider Separation:** Alpaca SIP is the primary market-data, news, and paper/live broker adapter. Finviz Elite supplies current screeners, earnings schedules, and optional news enrichment (discovery only — never backward-projected historical membership). Local CSV/evidence catalogs support deterministic offline replay.
- **Immutable Strategy Identity:** Strategies are versioned YAML files under `configs/backtest/strategies/`, registered 1:1 in `configs/strategy-catalog.json` as `(strategyId, semanticVersion, contentSha256)`. Folder location never grants trading authority.
- **No Look-Ahead & Explicit Timing:** Completed-bar indicators, next-open/next-bar executable fills, pre-fill stops, opening-gap entry guards, pre-earnings blackouts, conservative fill-day stop checks, point-in-time news receipt delays, and one-use `2024–2025` holdouts.
- **Strictly Monthly Performance Reporting:** Backtest and paper performance is evaluated monthly using New York source-session dates and month-opening equity, separated by strategy identity/version and cohort — showing Marked-to-Market (MTM) and Realized returns without pooling or cumulative shortcuts.
- **Fail-Closed Safety:** Live routing stays disabled by default (`configs/live/local-live-disabled.yaml`). Paper/live authorization requires explicit exact-identity grants in `strategy-authorizations.db`.

---

## Solution Overview

| Layer | Projects |
|---|---|
| **Core Engine & Domain** | `TradingFlow.Domain`, `TradingFlow.Contracts`, `TradingFlow.Engine`, `TradingFlow.Application` |
| **Execution & Simulation** | `TradingFlow.Backtesting` |
| **Data & Providers** | `TradingFlow.Data`, `TradingFlow.Alpaca`, `TradingFlow.Finviz`, `TradingFlow.Earnings` |
| **Research Governance** | `TradingFlow.Research`, `TradingFlow.Research.Orchestration`, `TradingFlow.Research.Workflows` |
| **Apps & Sidecars** | `TradingFlow.Web` (ASP.NET Core Razor UI + `/api/v1`), `TradingFlow.Cli`, `TradingFlow.Mobile` (Android MAUI), `sidecars/finbert-sentiment` (Python FastAPI) |
| **Dormant Reference** | `TradingFlow.Etoro` (preserved for future broker integration; excluded from active production composition) |

See [docs/code-map.md](docs/code-map.md) for the complete module, route, CLI, and data-root map.

---

## Quick Start (Local Windows Operator Setup)

### 1. Prerequisites & Secrets
- .NET 10 SDK (`TradingFlow.slnx`)
- Python 3.11+ (optional, for the local FinBERT sentiment sidecar)
- Configure Alpaca/Finviz credentials via environment variables, .NET user-secrets, or ignored local settings (`src/TradingFlow.Web/appsettings.local.json`, never committed).

### 2. Optional Local FinBERT Sidecar (`http://127.0.0.1:8088`)
By default, sentiment uses local VADER scoring. To enable FinBERT:

```powershell
cd sidecars\finbert-sentiment
.\.venv\Scripts\uvicorn app:app --host 127.0.0.1 --port 8088
$env:FINBERT_SENTIMENT_URL = "http://127.0.0.1:8088"
```

See [sidecars/finbert-sentiment/README.md](sidecars/finbert-sentiment/README.md) for model revision pinning and setup.

### 3. Optional Market Predictor Advisory Integration (`http://127.0.0.1:8000`)
To display Market Predictor nightly research shortlists (`mp:sp500`, `mp:midcap_liquid`, `mp:catalyst_earnings`), the Macro 2-of-3 regime banner, landmine badges, and advisory Order Ticket Gap Guard warnings:

1. Start Market Predictor's `/v1/` API from `C:\project\market-predictor`:
   ```powershell
   .venv\Scripts\uvicorn.exe market_predictor.api:app --host 127.0.0.1 --port 8000
   ```
2. Add the endpoint to `src\TradingFlow.Web\appsettings.local.json` (never committed; or set `TRADINGFLOW_MARKET_PREDICTOR_URL` / `TRADINGFLOW_MARKET_PREDICTOR_TOKEN`):
   ```json
   {
     "MarketPredictor": { "BaseUrl": "http://127.0.0.1:8000/", "BearerToken": "<predictions.read token>" },
     "Desk": { "ShowBuiltInFinvizSignals": false, "MarketPredictorTopK": 25 }
   }
   ```
All Market Predictor responses remain strictly `research_only: true`, `actionable: false`, and advisory only — they never modify ticket prices, admit/block orders, or alter paper universes. See [docs/configuration.md](docs/configuration.md#market-predictor-research-cohorts-and-desk-sources).

### 4. Run & Publish the Web UI (`TradingFlow.Web`)
For local development:
```powershell
dotnet run --project src\TradingFlow.Web --urls http://127.0.0.1:5088
```

Create the initial local administrator account from an interactive terminal:

```powershell
dotnet run --project src\TradingFlow.Web -- users add --username YOUR_NAME --admin
```

To build and publish the local Release site on `http://127.0.0.1:10088` (preserving `appsettings.local.json`, `V:\trading_flow\data\tradingflow.db`, and prior binaries in `bin-old\`):
```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\project\tradingflow-site\update-site.ps1
```

### 5. Build & Test
```powershell
dotnet build TradingFlow.slnx -c Release
dotnet test src/TradingFlow.Tests/TradingFlow.Tests.csproj -c Release --no-build
```

---

## Key CLI Workflows (`TradingFlow.Cli`)

- **Run a Frozen Research Backtest:**
  ```powershell
  dotnet run --project src\TradingFlow.Cli -c Release -- backtest <path-to-frozen-run.yaml>
  ```
- **Publish an Offline Point-in-Time Daily Screen:**
  ```powershell
  dotnet run --project src\TradingFlow.Cli -c Release -- research-daily-screen --catalog <catalog.db> --artifact-root <objects> --bars <dataset-id> ...
  ```
- **Import Shared Raw News (from Market Predictor):**
  ```powershell
  dotnet run --project src\TradingFlow.Cli -- import-shared-news --trusted-collector-root <path> --plan-sha256 <sha256> --inbox <path>
  ```
- **Clean Reviewed Economic Run Inputs (requires saved quant cleanup approval):**
  ```powershell
  dotnet run --project src\TradingFlow.Cli -- backtest-cleanup-reviewed-inputs ...
  ```

---

## Strategy Catalog & Research Ledger

- Authoritative catalog: [configs/strategy-catalog.json](configs/strategy-catalog.json) (Schema v2, synchronized 1:1 with `configs/backtest/strategies/*.yaml`).
- Current state and next actions: [docs/handoff.md](docs/handoff.md). Earlier dated audits and handoffs are in git history (last present at commit `6f53056`).
- Monthly strategy baselines and holdout status: [docs/research/active-swing-baseline.md](docs/research/active-swing-baseline.md).
- Learning & Daily Discipline Guides:
  - [40-Minute Swing Trading & Indicator Tutorial](docs/swing-trading-tutorial.md)
  - [Daily Trading Discipline & Learning Plan](docs/daily-discipline-plan.md)
- Retention and cleanup rules: [docs/backtesting-research-retention.md](docs/backtesting-research-retention.md).

---

## Safety & Deployment

- Durable broker commands (`OrderSubmissionService`) persist intent and account-scoped risk reservations before broker I/O, adopt ambiguous submissions by deterministic client order ID, and maintain broker-native protective stops.
- Extended-hours entries remain disabled by default because Alpaca bracket protection is unavailable outside regular hours.
- Container and Azure deployment templates live under `deploy/docker`, `deploy/azure`, and `deploy/aks`.
- For operator controls and confirmation guardrails, see [UI Operator Runbook](docs/ui-operator-runbook.md).
