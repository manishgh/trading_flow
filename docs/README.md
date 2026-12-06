# Documentation Index

This index is the entry point for living TradingFlow documentation.
Generated run artifacts and local databases are not documentation.

## Living Documents

- [Operating Boundaries](operating-boundaries.md) — binding product, market, provider, historical-data, later-listing, research, execution, and promotion limits.
- [Architecture](architecture.md) — current system design across Engine, Backtesting, Paper/Live, Data, Web, Mobile, PaperExperiment, and the FinBERT sentiment sidecar.
- [Configuration](configuration.md) — run config, strategy YAML, provider settings, and mode configuration reference.
- [User Guide](user-guide.md) — local setup, running backtests, and paper-trading workflow guide.
- [UI Operator Runbook](ui-operator-runbook.md) — Web and Android navigation, review/confirmation safety boundaries, and operator controls.
- [Backtesting And Research Retention](backtesting-research-retention.md) — evidence retention policy and reviewed-input cleanup rules.

## Code-Referenced Specifications And Assets

Retained because automated contract tests or CLI packaging read them directly:

- [Production Specification](spec/automated_trading_production_spec_v1.md) — binding parameter appendix and reject-code contract verified by `ProductionParameterRegistryTests` and `RejectCodeContractTests`.
- [Catalyst Human Labeling Guide](research/catalyst-human-labeling-v1.md) — packaged with `TradingFlow.Cli` for blind review packet generation (`NewsAssessmentWorkflowTests`).
- [UI Redesign v2 Plan](design-review/2026-11-20/ui-redesign-v2-plan.md) — verified alongside its 4 mockup images by `WorkspacePagesTests`.
