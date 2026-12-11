# Documentation Index

This index is the entry point for living TradingFlow documentation.
Generated run artifacts and local databases are not documentation.

## Living Documents

- [Operating Boundaries](operating-boundaries.md) — binding product, market, provider, historical-data, later-listing, research, execution, and promotion limits.
- [Code Map](code-map.md) — navigable map of all solution projects, namespaces, config/data roots, CLI commands, Web surfaces, and test-pinned assets.
- [Architecture](architecture.md) — current system design across Engine, Backtesting, Paper/Live, Data, Web, Mobile, PaperExperiment, and the FinBERT sentiment sidecar.
- [Configuration](configuration.md) — run config, strategy YAML, catalog lifecycle, provider settings, and mode configuration reference.
- [User Guide](user-guide.md) — local setup, running backtests, and paper-trading workflow guide.
- [UI Operator Runbook](ui-operator-runbook.md) — Web and Android navigation, review/confirmation safety boundaries, and operator controls.
- [Backtesting And Research Retention](backtesting-research-retention.md) — evidence retention policy and reviewed-input cleanup rules.

## Learning & Daily Discipline

- [40-Minute Swing Trading Tutorial](swing-trading-tutorial.md) — hands-on guide to market stages, indicators, risk/R-multiples, earnings momentum (PEAD), and vetted YouTube/book resources.
- [Daily Discipline & Learning Plan](daily-discipline-plan.md) — 35-minute daily routine, 5-gate Buy/Sell checklists, and 8-week skill curriculum.

## Latest Research Audits

- [Checkpoint 6 Audit](research/checkpoint6-holdout-2024-2025-and-5m-replay-audit.md) — `May–Oct 2026` 5m replay, `2024–2025` holdout status, and 2-day winners ledger.
- [Checkpoint 5 Audit](research/checkpoint5-path-ab-3r-midcap-paper-readiness-audit.md) — Path A/B validation, `3:1` vs `2.5:1` ATR A/B, Mid-Cap `tier 151-500` vs Large-Cap `top-150` A/B, catalog cleanup, and Alpaca paper preflight.
- [Latest Consolidated Strategy Audit](research/latest-strategy-audit.md) — consolidated historical benchmark ledger.

## Code-Referenced Specifications

Retained because automated contract tests or CLI packaging read them directly:

- [Production Specification](spec/automated_trading_production_spec_v1.md) — binding parameter appendix and reject-code contract verified by `ProductionParameterRegistryTests` and `RejectCodeContractTests`.
- [Catalyst Human Labeling Guide](research/catalyst-human-labeling-v1.md) — packaged with `TradingFlow.Cli` for blind review packet generation (`NewsAssessmentWorkflowTests`).
