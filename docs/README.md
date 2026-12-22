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

- [Active Swing Strategy Baseline](research/active-swing-baseline.md) — current 5-strategy swing catalog, verified monthly baselines (`2020`, `2022`, `2023`, `May–Oct 2026`), and `2024–2025` untouched holdout status.
- [Handoff](handoff.md) — the one standing handoff: current state, evidence, open issues and next actions. Dated handoff and review notes are not kept; see git history.

## Code-Referenced Specifications

Retained because automated contract tests or CLI packaging read them directly:

- [Production Specification](spec/automated_trading_production_spec_v1.md) — binding parameter appendix and reject-code contract verified by `ProductionParameterRegistryTests` and `RejectCodeContractTests`.
- [Catalyst Human Labeling Guide](research/catalyst-human-labeling-v1.md) — packaged with `TradingFlow.Cli` for blind review packet generation (`NewsAssessmentWorkflowTests`).
