# TradingFlow Operating Boundaries

**Status:** Binding system boundary

**Updated:** 2026-10-31

TradingFlow is an API-first US-equities research, backtesting, and paper-trading
system. These boundaries prevent research assumptions from leaking into execution
and prevent local backtests from being presented as validated trading edge.

## Product Boundary

TradingFlow supports:

- deterministic non-ML research;
- historical backtesting;
- paper trading through Alpaca;
- operator monitoring, audit, and reviewed order workflows.

Live routing remains disabled until a frozen strategy passes its research,
holdout, paper-shadow, execution-calibration, and explicit human promotion gates.
ML model development belongs to the separate Market Predictor project. Options,
futures, crypto, and latency-sensitive high-frequency trading are outside the
current system scope.

## Market And Provider Boundary

- Instruments: US-listed equities.
- Market clock: New York exchange time with the applicable exchange calendar.
- Persistence clock: UTC.
- Primary bars, quotes, news, and broker: Alpaca.
- Volume-sensitive research and execution require SIP coverage; IEX-only evidence
  is not interchangeable with SIP.
- Finviz supplies current screening and optional news enrichment. A current Finviz
  export may form today's operational wishlist but may not be projected backward as
  historical point-in-time membership.
- CSV/local data is valid for deterministic replay only when its provenance,
  adjustment policy, timestamps, and coverage are recorded.

Premarket, regular, postmarket, and overnight observations remain distinct cohorts.
Observing extended-hours data does not authorize an extended-hours order.
Extended-hours execution is a separate opt-in policy and must satisfy the broker's
eligible-asset, limit-order, and expiration requirements.

## Historical Coverage And Listing Boundary

The global research floor is the earliest real provider-supported observation in
2016. A dataset may begin later when its manifest shows later coverage. TradingFlow
does not fabricate earlier rows to fill a requested interval.

The 2016 floor is **not** an issuer-age requirement:

- a company listed after 2016 is not permanently excluded;
- point-in-time membership begins on its real effective listing or universe date;
- pre-listing absence is expected, not a data-quality failure;
- no pre-listing candles, quotes, news, or membership rows may be synthesized;
- a security becomes eligible only after it has enough real completed history for
  the selected study or strategy.

Conceptually:

```text
eligible_at =
    max(
        real_point_in_time_membership_at,
        strategy_history_warmup_completed_at,
        required_evidence_available_at
    )
```

The current swing momentum benchmark requires at least 252 genuine completed daily
sessions for each admitted security. Declared sub-daily swing confirmation uses its
own indicator stabilization depth and never substitutes for daily warm-up.

## Universe Boundary

Any rule-based stock list may be researched. The rule, its inputs and its dates are
frozen before any result is read.

- Backtest lists may come from database wishlists, Finviz screens, or price, volume
  and liquidity screens applied to every listed stock on each date. Paper lists still
  come from wishlists and Finviz discovery followed by normal admission.
- A rule may use only information available before the date it selects for. Price and
  dollar-volume screens use as-traded prices, never prices later adjusted for splits or
  dividends. Indicators may use only the split adjustments known by that date.
- Today's wishlists and Finviz screens are not proof of historical membership. Results
  from them are diagnostics: the list already reflects which stocks survived and moved.
- Promotable historical research requires provider-backed point-in-time membership,
  delistings, symbol changes, issuer identity, share-class deduplication, sectors,
  and terminal outcomes. A stock that delists while held closes with a recorded final
  outcome; it never drops out of the results.
- One listed share class per issuer is retained by deterministic score and identity
  ordering.
- Generated run files are immutable audit artifacts, not hand-maintained ticker
  universes.
- Missing point-in-time universe evidence fails strategy promotion closed. It does not
  block diagnostic research.

## Research Boundary

On 31 October 2026 the user replaced the earlier two-track limit. Any strategy type
may be researched when it comes from a published method or the user asks for it, swing
or same-day, long or short. Each experiment records its source and lists every
difference from that source. New experiments, components and execution paths still need
the design approval required by `AGENTS.md`. Research permission does not authorize
paper or live trading: same-day strategies stay backtest-only until a paper driver is
designed and approved, and live trading still requires the promotion gates.

The next two paragraphs remain the recorded terms of those earlier approved baselines.

On 25 October 2026 the user separately approved one research-only regular-session
five-minute previous-session breakout baseline, registered as
`technical.previous-day-breakout@1.0.0`. This narrow authorization covers both
directions, the approved pattern-selected pending limit, exact breakout-candle
stop, 3R initial target with shared continuation protection, one-bar entry expiry,
and cancellation/liquidation five minutes before the exchange session close.
It uses the shared decision, risk, chronological execution and saved-plan workflow.
It does not inherit a daily swing indicator warm-up; it requires complete real
preceding-session price context and the applicable exchange calendar.

Its `intraday-rth5m-limit-portfolio-v1` execution is an explicit OHLC diagnostic.
Retrospective bar participation, the documented opening-liquidation liquidity
assumption, and unproved historical short borrow must remain visible in retained
evidence. Missing setup or execution intervals suppress the affected economic
suffix; they cannot be interpreted as observed non-trades. A current wishlist
remains a frozen diagnostic cohort, not historical point-in-time membership.
This authorization does not enable paper/live day trading or waive data,
retention, holdout, execution-calibration or promotion requirements.

On 27 October 2026 the user also approved the fifteen-minute opening-range breakout research baseline described in `docs/design-review/2026-10-19/12-opening-range-breakout-2026-10-27.md`: completed opening range, relative opening volume and opening direction, stop-market entry, opposite-range protective stop, 3R initial target and shared continuation protection. The limit is two filled parent entries per stock per session, with no overlap and a completed return inside the range before a second breakout. It remains an OHLC diagnostic through the existing shared saved-plan workflow, without paper/live authorization.

On 29 December 2026 the user approved version 1.2.0 of these rules as signals on QQQ and TQQQ only. The strategy catalogue lists it as disabled and "signals only": the desk shows its breakouts and keeps them in the signal record, and every backtest, paper run and order route refuses it. The result behind it is one year on two funds; it is no proof and no authorization to trade.

On 30 December 2026 the user approved two more setups from their own specification as evening signals only: calm breakout (long) and parabolic short, each version 1.0.0. The strategy catalogue lists both as disabled and "signals only". Their entry is a stop order for the next day and one of them closes in halves; paper and live runs refuse that. Since the user's request of 30 December 2026 the daily backtest can fill it, for copies under their own name. A backtest result authorizes no trade. On the same day the user approved their versions 1.1.0 (tighter rules, listed at the end of `docs/parabolic-short-and-calm-breakout-plan.md`) under the same limits.

Generic sentiment, present-day universes projected backward, and parameter searches
remain diagnostic and cannot promote. A result can promote only when the number of
variants tried is known from the trial registry. New saved-plan starts are now registered
through the reviewed admission path. Missing historical registrations leave earlier try
counts unknown. Registration alone does not establish eligibility or grant promotion.

Every experiment freezes its exact observed data coverage and chronological
development, validation, embargo, and untouched holdout boundaries in the trial
registry before outcomes are read. No partition may begin before the manifest's
actual complete point-in-time coverage or before 2016. Holdout is one-use; a viewed
or failed holdout cannot be relabeled or retuned. A period viewed for one strategy counts
as viewed for later strategies on overlapping stocks and dates.

## Information-Time Boundary

- Indicators and features use completed bars only.
- A setup cannot fill on the bar that created it.
- Confirmation uses a later completed bar; execution occurs no earlier than the
  next eligible executable bar.
- Initial stops use only information completed before the fill.
- On 1 November 2026 the user decided that a strategy with a protective stop is judged on
  five-minute execution from the fill, because a daily bar cannot show whether the fill
  or the stop came first. Daily-only results for such a strategy are diagnostic.
- Derived candles are built chronologically from already available lower-timeframe
  bars.
- News availability is the latest defensible trading-time timestamp, including
  observed receipt and classifier completion when available.
- A later news revision cannot be moved backward to the original publication time.
- Historical REST news without proven first receipt and revision lineage is
  diagnostic unless a conservative provider-update-time contract is explicitly
  frozen.

## Execution And Risk Boundary

Backtest, paper, and future live modes share the same strategy evaluation,
order-planning, risk, and audit contracts. Only the data source and execution sink
change.

- Orders are modeled from executable quote sides where evidence is available.
- Spread, slippage, fees, participation, non-fill, partial-fill, and impact
  assumptions are explicit evidence, never hidden optimism.
- Account-risk budget and maximum position notional are separate controls.
- The planner preserves the strategy's structural invalidation price and reduces
  quantity; it does not tighten a stop merely to admit a trade.
- Multi-strategy results use one chronological capital pool and shared position
  slots. Independent strategy balances are research diagnostics, not deployable
  combined equity.
- Broker writes require idempotent intent, lifecycle journaling, reconciliation,
  and protective-stop coverage.

## Promotion Boundary

Research may end in only one explicit decision:

- `REJECT`
- `RETAIN_RESEARCH`
- `ADVANCE_TO_HOLDOUT`
- `PROMOTE_TO_PAPER_SHADOW`

Promotion requires the binding track-specific statistical, concentration, cost,
drawdown, sample-size, execution, and human-approval criteria. Missing evidence is a
blocker, never an implied pass.

The current integrated decision is `RETAIN_RESEARCH`. No current swing research
configuration is eligible for a new paper-shadow promotion from the available
evidence.

### November 29 rolling sector-five Alpaca paper experiment

The operator authorized an isolated $10,000 simulated allocation for the frozen Market Predictor sector-five rule and subsequently approved rolling that same allocation every ten XNYS sessions. The initial receipt is `766de34d25e9881e41bb8d22a05a2b26256602d05e96553385fb54ea399d8a8a`. The five November 30 long entries request $2,000 each. December 14 is their scheduled exit. Restart reconciliation, fractional market orders, a paper-only account binding and regular-session trading apply to every cycle. Each scheduled exit sells the filled shares without a protective stop.

The worker must reconcile all prior orders and verify the sleeve is flat before buying a later basket. Each qualifying name receives at most $2,000, subject to the sleeve cash ledger, broker cash and buying power. The ledger carries losses forward and reserves 10 basis points on filled buy and sell value. A fresh decision must match the original model and rule and have a recorded publication before entry. An expired five-minute entry window leaves the allocation in cash. The unfiltered list and SPY are research comparisons. [Dated selection, approvals, tests and publication evidence](../../market-predictor/docs/reviews/active_edge_rebuild_handoff.md#alpaca-paper-order-flow-review-november-29)

### December 10 Bollinger Core Swing Alpaca paper experiment

On 10 December 2026 the operator explicitly authorized an isolated $50,000 virtual Alpaca paper-trading experiment sleeve (`configs/paper/swing-core-paper-v1.yaml`) covering two exact immutable strategies bound by SHA-256 in `strategy-authorizations.db`:

- Long (`3:1` ATR target): `technical.bollinger-squeeze-breakout@1.2.0`
- Short (`2.5:1` ATR target): `technical.bollinger-squeeze-breakdown@1.0.0`

Scope and guardrails: Alpaca **paper account only** (`mode: paper`, `router: paper`, paper `ExpectedAccountId`); real-money live routing remains disabled. Risk limits stay at 0.5% account risk per trade, 12% max position notional, 10 max concurrent positions, 5% cash reserve, 3 max new entries per session, regular market hours only, protective bracket stops/targets, live FinBERT (`127.0.0.1:8088`), and `EarningsCalendarEvents` pre-earnings blackout (5-session blackout + exit-before-earnings configured on `technical.bollinger-squeeze-breakout@1.2.0`) against large-cap liquid leaders (`Large-Cap Liquid Leaders (S&P 500)`). Because the `2024–2025` holdout remains unopened and `May–Oct 2026` 5-minute replay halted on `JBHT` (`2026-05-21T15:30:00Z`), this authorization is an isolated `PaperExperiment` for live execution/slippage observation on virtual capital, not a formal live-trading promotion. `technical.ema21-trend-pullback@3.1.0` remains research-only.

## Persistence And Deployment Boundary

- Backtest, paper, and live data roots remain isolated.
- SQLite is the local operational source of truth and must have one writer.
- Immutable research artifacts are content-addressed, hashed, cataloged, and written
  conditionally.
- Azure Blob archival is outside the hot candle, signal, risk, and broker path.
- Local secrets, paper state, and cached candles are preserved unless explicitly
  removed.

## Related Research Documents

- [Documentation Index](README.md) — entry point for living architecture, code map, configuration, and retention docs.
- [Active Swing Strategy Baseline](research/active-swing-baseline.md) — verified monthly development baselines, active swing catalog, and untouched `2024–2025` holdout status.
