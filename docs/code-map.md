# TradingFlow Code Map

This map links every solution project, major module, CLI command, Web surface, and test-pinned asset to its exact location in `C:\project\trading_flow`.

> **Preserved Dormant Adapter:** `src/TradingFlow.Etoro/` is intentionally excluded from active production composition and left untouched for future eToro integration.

---

## 1. Solution Projects (`TradingFlow.slnx`)

| Project | Path | Responsibility | Key Entry Points / Files |
|---|---|---|---|
| **Domain** | `src/TradingFlow.Domain` | Pure domain records, enums, strategy definitions, backtest/order/research contracts (zero I/O). | `Strategies/StrategyDefinition.cs`, `Backtesting/ExecutionReplayPolicy.cs`, `Research/CliDiagnosticPolicy.cs`, `Research/ResearchObservationBoundary.cs` |
| **Contracts** | `src/TradingFlow.Contracts` | Shared transport & `/api/v1` DTOs consumed by Web, Mobile, and tests. | `Api/`, `Mobile/`, `Backtesting/` |
| **Application** | `src/TradingFlow.Application` | Operator workflow orchestration services shared by Web and CLI. | `Workflows/`, `Orders/`, `Research/` |
| **Engine** | `src/TradingFlow.Engine` | One shared decision brain: indicators (`Skender.Stock.Indicators`), `SignalGenerator`, `BasicStrategyEvaluator`, `StrategyDecisionKernel`, `TechnicalExecutionEngine`, `OrderSubmissionService`, `CandlePipelineEngine`, YAML & catalog parsing. | `Configuration/StrategyArtifactCatalog.cs`, `Configuration/SimpleYamlReader.cs`, `Strategies/SignalGenerator.cs`, `Execution/TechnicalExecutionEngine.cs`, `Execution/OrderSubmissionService.cs` |
| **Backtesting** | `src/TradingFlow.Backtesting` | Deterministic portfolio simulator (`BacktestRunner`), chronological `5m`/SIP execution replay, and live/paper loop (`LiveRunner`). | `BacktestRunner.cs`, `BacktestRunner.Simulation.cs`, `ChronologicalBacktestExecutionCoordinator.cs`, `LiveRunner.ProcessTicker.cs`, `LiveRunner.Exits.cs` |
| **Data** | `src/TradingFlow.Data` | SQLite persistence (jobs, order intents, wishlists, news, earnings, strategy authorizations), local candle cache, and immutable research evidence catalog (`catalog.db` + content-addressed objects). | `Evidence/SqliteEvidenceCatalog.cs`, `Evidence/Governance/SqliteResearchTrialRegistry.cs`, `Evidence/Governance/SqliteStrategyPromotionRegistry.cs`, `Orders/SqliteOrderIntentRepository.cs` |
| **Alpaca** | `src/TradingFlow.Alpaca` | Alpaca SIP market data, REST/WebSocket streams, historical/live news, and paper/live broker routing. | `AlpacaEndpointResolver.cs`, `AlpacaMarketDataProvider.cs`, `AlpacaBrokerClient.cs`, `AlpacaMarketStateStreamService.cs` |
| **Finviz** | `src/TradingFlow.Finviz` | Finviz Elite screener capture and optional news enrichment (discovery only; never historical membership). | `FinvizClient.Capture.cs`, `FinvizClient.Earnings.cs` |
| **Earnings** | `src/TradingFlow.Earnings` | Advisory earnings calendar ingestion, reaction monitor, and completed-bar reaction analysis. | `EarningsMonitor.cs`, `EarningsAnalyzer.cs` |
| **Research / Orchestration / Workflows** | `src/TradingFlow.Research*` | Compiler-isolated signal studies, partition boundaries, holdout consumption ledger, and evidence packagers. | `CatalogResearchWorkflow.cs`, `CrossSectionalMomentumResearchAnalyzer.cs` |
| **Cli** | `src/TradingFlow.Cli` | Command-line runner for official backtests, offline daily screens, news collection/import, evidence normalization, and input cleanup. | `Program.cs`, `DailyScreenCommand.cs`, `NewsCollectionPlanCommand.cs`, `SharedNewsImportCommand.cs`, `BacktestInputCleanupCommand.cs` |
| **Web** | `src/TradingFlow.Web` | ASP.NET Core Razor Pages UI, `/api/v1` mobile & workspace APIs, SSE live streams, local auth, Market Predictor cohort/guardrail integration, and hosted services. | `Program.cs`, `TradingApiV1Endpoints.cs`, `Services/MarketPredictorHttpClient.Cohorts.cs`, `Services/MarketPredictorGuardrails.cs`, `Pages/`, `wwwroot/` |
| **Mobile** | `src/TradingFlow.Mobile` | .NET MAUI Android client targeting `TradingFlow.Web` `/api/v1` endpoints. | `README.md`, `AppShell.xaml` |
| **Tests** | `src/TradingFlow.Tests` | xUnit unit, parity, durability, governance, and Razor workspace tests. | `StrategyArtifactCatalogTests.cs`, `BacktestSimulationCharacterizationTests.cs`, `ExecutionGuardsAndNewsReversalTests.cs`, `WorkspacePagesTests.cs` |
| **Etoro** *(Dormant)* | `src/TradingFlow.Etoro` | Reference-only adapter excluded from active production composition (`DORMANT.md`). | `TradingFlow.Etoro.csproj`, `DORMANT.md` |
| **News service** | `src/TradingFlow.NewsService` | Separate always-running collector of news and SEC filings (`http://127.0.0.1:10090/v1/health`); information only, no broker access. | `NewsCollector.cs`, `ArticleStore.cs` |
| **Candle service** | `src/TradingFlow.CandleService` | Separate always-running program that tells TradingFlow and Market Predictor where stored candles are, over the Windows pipe `tradingflow-candles`; gives out every period. Health: `http://127.0.0.1:10091/v1/health`. | `CandleFiles.cs`, `FileInventory.cs`, `CandlePipe.cs` |
| **Market data** | `src/TradingFlow.MarketData` | Library of both services: passes original pages of the data providers on over their Windows pipes (`POST /v1/market-data`), without storing them. | `MarketDataRoutes.cs`, `MarketDataPipe.cs` |
| **FinBERT Sidecar** | `sidecars/finbert-sentiment` | Optional Python/FastAPI service (`http://127.0.0.1:8088`, pinned `ProsusAI/finbert` commit) with VADER fallback. | `app.py`, `README.md` |

---

## 2. Configuration & Runtime Data Layout

| Path | Ownership & Purpose |
|---|---|
| `configs/strategy-catalog.json` | Authoritative Schema v2 registry of canonical strategy identities `(strategyId, semanticVersion, contentSha256)`, admission profiles, and availability (`enabled` / `disabledReason`). |
| `configs/backtest/strategies/*.yaml` | Strategy YAML definitions bound 1:1 to `configs/strategy-catalog.json` (`EnsureManifestCompleteness`). |
| `configs/backtest/swing-backtest-profile.yaml` | Unresolved base backtest template (must be resolved against a wishlist or frozen screen before execution). |
| `configs/paper/swing-core-paper-v1.yaml` | Fail-closed draft paper config (`dry_run: true`, `allow_live_orders: false`) for proven Bollinger Core swing winners. |
| `configs/live/local-live-disabled.yaml` | Explicit live-disabled safety profile. |
| `V:\trading_flow\data\` *(configured via `TRADINGFLOW_DATA_ROOT`)* | Operational SQLite (`tradingflow.db`), immutable evidence catalog (`research/evidence/catalog.db` + `objects/`), frozen screens (`research/screens/`), trial ledger (`research/research-trials.db`), and raw provider archives. **Never delete without explicit dataset-specific approval.** |
| `C:\project\tradingflow-site\` | Local Release deployment target (`update-site.ps1`, serving `http://127.0.0.1:10088`). |

---

## 3. Web UI & API Surface (`src/TradingFlow.Web`)

- **Authenticated Operator Pages:** `/Desk` (watch & candidate desk), `/Wishlists` (stock groups & Finviz presets), `/Orders` & `/OrderTicket` (positions, protection & reviewed orders), `/Paper` & `/PaperJob` (paper runs), `/Backtests` (Strategy Lab), `/Audit` (decision tree audit), `/Operations` (system health & Finviz capture), `/AccountLossReview` (admin risk-reset review), `/Chart`, `/Users`.
- **Public Read-Only Pages:** `/Login`, `/Earnings`, `/News`.
- **APIs & Health:** `/health`, `/health/trading-readiness`, `/api/v1/*` (desk, orders, `/api/v1/orders/guardrail`, backtests, paper, earnings, news, mobile automation).
- **Display-only predictions:** `/api/stock-predictions` (`StockPredictionEndpoints.cs`) → `Services/MarketPredictorHttpClient.StockPredictions.cs` (reads and keeps) and `Services/StockPredictionPresenter.cs` (all wording) → `wwwroot/js/stock-predictions.js` on Desk, Earnings and Stock groups. No order code reads them.

---

## 4. Test-Pinned Specifications & Fixtures (Do Not Move Without Updating Tests)

| File / Folder | Referenced By |
|---|---|
| `docs/spec/automated_trading_production_spec_v1.md` | `ProductionParameterRegistryTests`, `RejectCodeContractTests` |
| `docs/research/catalyst-human-labeling-v1.md` | `TradingFlow.Cli` packaging & `NewsAssessmentWorkflowTests` |
| `src/TradingFlow.Tests/Fixtures/TestStrategies/` | `TestStrategies` and the tests of the shared engine |
| `docs/research/active-swing-baseline.md` | Monthly baselines of 19 December 2026 for five swing strategies & holdout status |
