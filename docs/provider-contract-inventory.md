# What Trading Flow's services give Market Predictor, and what is missing

For Codex, 29 December 2026. This is the first handoff of the execution plan. It lists what exists in the code today, not what is planned, except where a line says "to build".
Claude changes the services; Codex changes Market Predictor's readers. Nothing here changes Market Predictor's nightly run.

## Connection, the same for both services

- Windows named pipes `tradingflow-news` and `tradingflow-candles`, plain web requests under `/v1`. Only the signed-in Windows user can open them.
- Every request names its program: header `X-Reader: market-predictor`. This name decides only when a candle counts as known; it closes no data. It is no password.
- An error is `{"error": "one sentence"}`: 400 wrong request, 401 no program name, 404 browser port, 503 file or service not usable. **An error or an empty answer never means "no news" or "no trades".**

## Monitor answer (Market Predictor gives it, the automatic buyer reads it)

Since 29 December the buyer checks `POST /v1/research/cohorts/monitor` like this. Codex must keep these fields and values, or announce a change first.

| Field | Needed by the buyer |
|---|---|
| `cohort`, `session_date`, `intended_entry_date`, `snapshot_manifest_sha256` | Equal to those of the list in use |
| `source_mode` | `live_shadow_snapshot` |
| `research_only`, `actionable` | `true`, `false`, the second also in every item |
| `monitored_positions` | Exactly one item per asked stock, no other stock |
| `status` | `monitored`; anything else is "unknown" |
| `combined_signal_action` | Keep: `BUY`, `HOLD`, `AVOID_OVERNIGHT_BINARY`. Sell: `SELL_TECHNICAL`, `SELL_NEGATIVE_NEWS`, `SELL_MACRO_PANIC`, `PARK_SPY_STRESS`, `VETO_NEGATIVE_CATALYST`, `VETO_HIGH_DTC`. Any other word is "unknown", also `HOLD_MISSING_FINRA_DTC` (no short-interest data) |
| `finra_dtc_veto`, `catalyst_news_signal.negative_news_or_filing_trigger` | Not empty |
| `macro_regime_summary.available`, `.macro_2of3_stress` | Not false, not empty |

"Unknown" for one held stock means: no purchase, no sale for that reason, a prepared sale stays prepared, the stop stays. A stock that leaves the mid-cap list answers `out_of_universe` and therefore holds up all purchases until it is sold or returns.

**The list must come from the approved model (since 29 December).** The buyer buys only when `bundle_manifest_sha256` in the answer of `latest-shadow` equals the package of 14 December,
`93caf87c4268cbbdb1ce4314f1bf3c39b99984f76139499578931b18b924d4a5` (the checksum of `models/three_cohort_v1/manifest.json`). It replaces `macro_regime_summary.bundle_scorer_parity`, which Market Predictor removed on 23 December.
Any other or missing value stops purchases; sales and stops go on. A new package, also one that changes only another cohort, needs the user's approval and then the setting `CohortPaper:ApprovedModelSha256` in Trading Flow. Announce it before the night that uses it.

**One open point for Codex:** a held stock outside the list has no risk check at all. Useful would be the news and short-interest fields for every stock Market Predictor collects, also outside the 485 scored ones.

## News

| Field in the store (`article_versions`) | Meaning | In a request for Market Predictor today |
|---|---|---|
| `sequence` | Rises with every stored version, also corrections | No |
| `provider`, `article_id`, `version` | One story; a changed text is a new version, the old one stays | No |
| `headline`, `summary`, `body`, `publisher`, `link`, `text_sha256` | Text as received | No |
| `symbols` | Stocks named by the provider | No |
| `published_at_utc`, `provider_updated_at_utc` | The provider's times | No |
| `received_at_utc` | When this computer got it; the only proof of what was known | No |
| `arrival` | `live`, or `refill` when read late | No |
| scores and flags (own tables) | FinBERT score and bad-news mark, each with its time | Bad-news marks only: `GET /v1/bad-news?symbols=` |
| `coverage` | Periods read per source, gaps with reason | Only in `/v1/health` |

**What Market Predictor's reader lacks, to build on the service side (stage 4):** articles for a list of stocks and a period, as known at a given time, with all versions and gaps; a running connection from a given `sequence`.
`/v1/tradingflow/stream` is open to both programs. It begins with the articles of the last five days and then sends new ones as they arrive; older news comes from `/v1/history`.

**Times differ.** Market Predictor treats an article as known at the later of publication and update. The service knows the real arrival. The service will send all three; which one counts is compared on five nights first.

## Candles

| What | Request | State |
|---|---|---|
| Newest candles, 1m, 5m, 15m, 1h, 1d | `GET /v1/bars/latest?symbols=&timeframe=&count=&adjustment=raw\|all` | Works for stocks on a registered list |
| Running one-minute candles | `GET /v1/stream?after=` | Works; as traded, not adjusted |
| Missing minutes with reason | `GET /v1/gaps?symbol=&from=&to=` | Works |
| Files of a stock and year | `GET /v1/files?symbol=&timeframe=&year=&adjustment=` | Works, with hash, rows and gaps |
| Fixed set of files | `POST /v1/datasets`, `GET /v1/datasets/{id}` | Works; same content, same id |

Each candle has: start, end, open, high, low, close, volume, average price, number of trades, `adjustment`, `feed` (sip), `arrival` (`live`, `correction`, `refill`, `history`), `received_at_utc`, `available_at_utc`, `available_basis` and `sequence`.

- **Known at:** `available_basis` is `received` for a real arrival and `modelled` for a later download (end of the candle plus 30 s for 1m, 60 s for 5m, 15 min after the exchange close for 1d for Market Predictor).
- **Correction:** a second row for the same stock and start with a higher `sequence`; the old row stays.
- **Splits and dividends:** stored prices are as traded (`raw`). `all` is calculated at the time of the question, so an old adjusted price can change later. Market Predictor's nightly run uses adjusted daily prices.
- **No closed days:** every day of every undamaged file in the service's list of sources is given out. Market Predictor's own `later_years\adjusted.parquet` (adjusted daily candles after 28 May 2024) is not in that list; `POST /v1/daily-snapshots` loads such candles for about the last 560 days.

**What Market Predictor's reader lacks:** daily candles for its about 2,170 stocks over 410 calendar days as adjusted prices with the version of the splits and dividends used. The service collects only listed stocks, and
`actions_version` is empty for files it did not adjust itself. Spin-offs that Alpaca missed are corrected only in Market Predictor (`spinoff_adjustments.py`).

## First joint check: three cases

Each side runs the same three cases in its own tests. Claude's file: `src/TradingFlow.Tests/Fixtures/market-predictor-monitor-2026-12-28.json`, a real answer without account data.

| Case | Input | Both sides must say |
|---|---|---|
| Missing monitor row | GEO and ABNB asked; ABNB `out_of_universe`, or left out | ABNB unknown, never "hold"; nothing is bought |
| Corrected story | Version 1 received 14:00:05 UTC, version 2 of the same article 14:20:10 UTC | Asked as of 14:10: only version 1. Asked as of 14:30: both, version 2 newest |
| Split | A 2-for-1 split between two days, 100.00 before and 50.50 after as traded | `raw`: 100.00 and 50.50. `all`: 50.00 and 50.50, the volume before the split doubled. Never a mixture |

Case 1 is tested in Trading Flow since 29 December. Cases 2 and 3 are tested with the stage 4 requests, because the news request does not exist yet.
