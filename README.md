# TradingFlow

`trading_flow` is a config-driven US-equities research, backtesting, and paper-trading system built around one shared decision brain (`TradingFlow.Engine`) across backtest, paper, and future live modes.

Start with the [Documentation Index](docs/README.md), [Code Map](docs/code-map.md), [Architecture](docs/architecture.md), and [User Guide](docs/user-guide.md). The binding product, market, provider, historical-data, execution, and promotion rules are in [Operating Boundaries](docs/operating-boundaries.md).

---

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
| **Execution & Simulation** | `TradingFlow.Backtesting`, `TradingFlow.PaperExperiment` |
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

### 3. Run the Web UI (`TradingFlow.Web`)
```powershell
dotnet run --project src\TradingFlow.Web --urls http://127.0.0.1:5088
```

Create the initial local administrator account from an interactive terminal:

```powershell
dotnet run --project src\TradingFlow.Web -- users add --username YOUR_NAME --admin
```

Local Release site deployment (configured on `http://127.0.0.1:10088`) is managed separately via `C:\project\tradingflow-site\update-site.ps1`.

### 4. Build & Test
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
- Latest empirical research audits (immutable published records):
  - [Checkpoint 5 Audit (Path A/B, 3:1 ATR A/B, Mid-Cap Tier A/B & Paper Readiness)](docs/research/checkpoint5-path-ab-3r-midcap-paper-readiness-audit.md)
  - [Checkpoint 4 Audit (Execution Guards, EMA-21 V3 & News-Reversal Exits)](docs/research/checkpoint4-execution-guards-ema21v3-news-reversal-audit.md)
  - [Checkpoint 3 Phase C2 Audit (Multi-Regime Development Stress)](docs/research/checkpoint3-package-c-phase-c2-audit.md)
  - [Latest Consolidated Strategy Audit](docs/research/latest-strategy-audit.md)
- Retention and cleanup rules: [docs/backtesting-research-retention.md](docs/backtesting-research-retention.md).

---

## Safety & Deployment

- Durable broker commands (`OrderSubmissionService`) persist intent and account-scoped risk reservations before broker I/O, adopt ambiguous submissions by deterministic client order ID, and maintain broker-native protective stops.
- Extended-hours entries remain disabled by default because Alpaca bracket protection is unavailable outside regular hours.
- Container and Azure deployment templates live under `deploy/docker`, `deploy/azure`, and `deploy/aks`.
- For operator controls and confirmation guardrails, see [UI Operator Runbook](docs/ui-operator-runbook.md).
