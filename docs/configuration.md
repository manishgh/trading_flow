# Configuration

## Research horizon and completed-session warmup

New strategy declarations can include `research.horizon: swing` or `intraday` and
`research.warmup_sessions: 30`. The current catalog uses schema 2: every executable
entry needs either this declaration or explicit catalog research metadata bound to
its exact existing canonical content hash. Catalog metadata does not change the
strategy YAML, its canonical identity, or any historical snapshot. Schema 1 remains
readable for historical catalogs. Changing a canonical declaration requires a new
strategy identity and the ordinary research review.

The Backtests form has an optional **Completed warmup sessions** override. The
saved-plan API exposes the same nullable `warmupSessions` field; direct run YAML
uses `time_window.warmup_sessions`. Preview shows the requested, strategy, minimum
and effective sessions. When a calendar was resolved it also shows the first test
session's scheduled opening. This is a calendar boundary, not a claim that candles
exist or a signal can trade.

Blank historical selections retain their existing history and indicator seeds.
The current exact swing artifacts retain at least 260 observations and their
existing calendar window; their history cannot be shortened by an override.
New canonical declarations may choose a smaller supported seed. A 20-period
Bollinger-only rule can request 30 sessions, but a squeeze ranking 60 historical
widths needs at least 80 observations. A rising 50-session SPY/QQQ regime with a
20-session slope comparison needs 71 completed observations including the prior
decision close. Under-minimum overrides fail before provider reads.

Opted-in runs resolve sessions from the authoritative exchange calendar, including
closed dates, early closes and DST. Effective session counts and the first test
session are frozen in generated YAML before prepared market requests are admitted.
Preparation rejects an unresolved session override. Existing prepared requests and
their exact source windows are replayed unchanged; changing the requested history
requires a new plan/request/review and never rewrites the original queue.

Backtests, paper and live trading are swing-only. Runtime profiles select providers, universe sources,
portfolio limits, execution policy, and exact strategy artifacts; strategy YAML owns
only strategy behavior.

## Retained Profiles

```text
configs/
  backtest/swing-backtest-profile.yaml
  backtest/strategies/*.yaml
  paper/alpaca-paper.yaml
  paper/swing-core-paper-v1.yaml
  live/local-live-disabled.yaml
  strategy-catalog.json
```

There is no intraday run profile. Sub-daily bars may be downloaded or derived only
to confirm or execute a daily-primary swing setup.

## Universe

Backtest and paper runs resolve symbols from a persisted wishlist and, when enabled,
the saved nightly Finviz list. Generated run snapshots contain the resolved symbols and
source provenance for audit; they are not reusable ticker-list configuration.

```yaml
universe:
  mode: unresolved_wishlist
```

The Web/API layer resolves the selected wishlist at run creation. Finviz membership
is discovery evidence only and never bypasses strategy admission.

With `TRADINGFLOW_ENABLE_FINVIZ_SCREEN_CAPTURE=true`, every saved screen is read from Finviz
once a night, 30 minutes after the New York close, and stored under `raw` in the data folder.
Desk, News, wishlist import and paper runs read that file; they never ask Finviz for a screen.
A paper run is refused when the newest due list is missing. The Minervini, O'Neil and Bollinger screens in
`configs/paper/strategy-finviz-screens.json` are added to the saved screens at startup; a name
already in use is left alone, and a screen deleted after its first nightly read stays deleted.
Daily Alpaca prices for every listed stock are then loaded into memory, up to 2,048 stocks.

### Saved-plan group order and daily eligibility (9 November 2026)

A saved backtest plan splits its stocks into groups alphabetically or, with
`groupOrder: random` and a `groupSeed`, in an order set by the SHA-256 of seed and
symbol. The same seed always rebuilds the same groups; the seed is saved with the plan.

A plan may also carry daily eligibility rules. The generated run then writes them under
its fixed stock list:

```yaml
universe:
  mode: resolved_snapshot
  daily_eligibility:
    min_price: 5
    price_basis: prior_close       # the only supported basis
    average_sessions: 14
    min_average_volume: 1000000    # optional, shares
    atr_period: 14                 # optional
    min_atr: 0.5                   # optional, needs atr_period
    min_history_sessions: 14
```

For every session in the test window, each stock is judged with the shared
`DailyScreen` rule from completed earlier daily candles only. `price_basis` must be
`prior_close`, because daily entries fill at the session open. A candidate on a day its stock did not qualify is
refused as `universe_membership_missing`. Each stock's eligible days are published as
`universe/{run}-daily-eligibility.json` beside the results. This removes look-ahead in
which days a listed stock may trade; it does not make today's wishlist or Finviz list
a historical membership record.

## Market Data

The retained profiles use Alpaca SIP:

```yaml
market_data:
  provider: alpaca
  download_timeframes:
    - 1h
    - 1d
  derive_from: 1h

providers:
  alpaca:
    data_feed: sip
```

Daily bars drive swing setup logic. Completed `1h`, `15m`, or `5m` bars may drive a
strategy's declared execution confirmation. They do not create a separate strategy
horizon.

## Warm-Up And Time Window

The backtest profile currently requests a six-month diagnostic evaluation window and
400 calendar days of pre-window history. Promotion-grade research uses frozen,
point-in-time datasets and records exact observed coverage.

```yaml
time_window:
  type: rolling
  lookback_days: 180
  warmup_lookback_days: 400
```

Warm-up bars are never scored or traded. A strategy requiring SMA200 must have at
least 260 completed daily bars available before admission.

## Strategy Identity And Lifecycle

`configs/strategy-catalog.json` is authoritative (Schema v2, mapped 1:1 to `configs/backtest/strategies/*.yaml` and summarized in [Active Swing Strategy Baseline](research/active-swing-baseline.md)). No artifact is authorized for paper or live merely because of its folder location.

Identity is `(strategy_id, semantic_version, content_sha256)`. A generated run file
records that identity but cannot promote it. Unknown YAML keys fail strict parsing;
removed behavior is not accepted through compatibility aliases.

Every executable strategy must:

- declare `holding_period: swing`;
- use `1d` as its primary strategy timeframe;
- declare any completed sub-daily execution timeframe explicitly;
- use completed-bar decisions and next executable-bar fills;
- define a pre-fill stop that satisfies account-risk policy.

### Disabling a strategy for new work

Set `"enabled": false` and a non-blank `"disabledReason"` on the exact entry in
`configs/strategy-catalog.json`.

```json
"enabled": false,
"disabledReason": "Sector rotation is parked for later standalone research."
```

Restart the Web host to apply a change to the catalog it has loaded. The next CLI
invocation reads the updated catalog. Strategy Lab shows the reason under **Disabled
research strategies**. New selections and queued starts refuse the disabled strategy
and snapshots and registered experiments that name it in their source lineage.
A catalog edit does not stop a strategy loop already running in the current process.
After a restart, a disabled paper job cannot resume its strategy loop, including
its automatic technical exits. Broker reconciliation, broker-native protection,
and manual risk-reducing exits remain available. This switch is not an exit-only
mode for a strategy managing open positions.

Set `"enabled": true` or remove the field to restore eligibility under the existing
rules. Historical artifacts and results retain their identity and hashes. The
catalog edit preserves lifecycle and grant records. A disabled research strategy
remains a research strategy when re-enabled, and paper or live use still requires
the separate authorization process.

## Portfolio And Risk

Portfolio configuration owns account-level controls such as starting capital,
account risk budget, maximum position notional, concurrent positions, costs, and
participation limits. Strategy YAML may request a structural stop or target but may
not override the account risk ceiling.

## Execution

Backtests use the deterministic simulator. Paper uses Alpaca paper routing. Live is
disabled. Extended-hours observation is independent from execution permission;
extended-hours entries default to disabled and fail closed when broker-native
protection cannot be attached.

## News

News is optional per run and sourced from Alpaca when enabled. Point-in-time catalyst
evidence uses provider timestamps plus first local receipt time. A strategy without a
declared catalyst rule must not acquire a hidden news gate.

## Market Predictor Research Cohorts And Desk Sources

Market Predictor's research cohort routes (`/v1/research/cohorts/latest-shadow` and
`/v1/research/cohorts/monitor`) are read only when an endpoint is configured. Put the
values in `src/TradingFlow.Web/appsettings.local.json` (never committed):

```json
{
  "MarketPredictor": { "BaseUrl": "http://127.0.0.1:8000/", "BearerToken": "<predictions.read token>" },
  "Desk": { "ShowBuiltInFinvizSignals": false, "MarketPredictorTopK": 25 }
}
```

- The token may instead come from `TRADINGFLOW_MARKET_PREDICTOR_TOKEN`. It is attached
  as a Bearer header and is never logged; `MarketPredictorOptions.ToString()` prints
  only whether it is set.
- Every answer must say `research_only: true` and `actionable: false`. HTTP 401/403/409/503,
  a timeout, malformed JSON, a post-entry recording clock or a missing SHA-256 snapshot
  identity is shown as unavailable with that reason, never as an empty or clean result.
- `GET /api/stock-predictions?tickers=NVDA,BRK.B` (up to 100) serves the display-only predictions on Desk, Earnings
  and Stock groups from `/v1/research/predictions`. Answers are kept in memory for five minutes and a failure for 30
  seconds. The site uses at most 30 of the 60 requests a minute that Market Predictor allows. A visitor who is not
  signed in gets the earnings text only. No order, ticket or paper code reads these predictions.
- Market Predictor's API starts at sign-in through its own Windows task `MarketPredictorApiServer`, which its script
  `scripts\install_api_server_task.ps1` installs.
- The Desk lists `mp:sp500`, `mp:midcap_liquid` and `mp:catalyst_earnings` first. They
  are research lists: strategy checks and paper universes still use wishlists and Finviz
  (`docs/operating-boundaries.md`). Generic built-in Finviz presets are hidden unless
  `Desk:ShowBuiltInFinvizSignals` is `true`; saved screens and stock groups always show.
- Desk rows and the order ticket show advisory guardrails (combined action, landmine
  flags, FINRA days to cover, ATR%, Macro 2-of-3 posture, live gap versus
  `ref_close_usd`). They never change ticket prices, which `DeskTicketPlanService` alone
  computes from live quotes, and never admit, block or size an order.
- `PaperRunUniverseSnapshotResolver.AttachMarketPredictorEodAsync` records an end-of-day
  audit (shortlist ∪ Finviz screen, provenance, long vetoes for overnight binary,
  negative catalyst and DTC above 10 days, short vetoes for overnight binary and DTC above
  15 days). It leaves the snapshot's `Tickers` unchanged.

## Generated Artifacts

Five-minute replay runs evaluate indicators one stock at a time, then keep canonical
candles in run-owned SQLite files with a fixed read cache. Matching uses one shared
portfolio clock, capital balance, admission order and position limit.

This does not admit unlimited single-stock indicator history. Each indicator pass
and the cumulative source and replay candle counts still enforce the accepted
`engine.max_retained_replay_bars` (default 1,000,000); overly long windows fail
before portfolio replay. The existing `max_strategy_work_items` and
`max_retained_candidates` also apply across the complete stock cohort. The disk
projections and failed-run journals remain under the owned run input directory
until the normal independent quant review authorizes cleanup.

Generated run snapshots and results are immutable audit artifacts. They belong under
the run-specific data roots and must use atomic writers. They are not hand-edited
configuration and are not catalog authority.
