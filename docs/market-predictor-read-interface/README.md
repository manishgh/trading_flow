# What Market Predictor can read from Trading Flow

Read only. Nothing here places an order, changes a list or registers a stock. Header on every request: `X-Reader: market-predictor`. Times are UTC. [schemas.json](schemas.json) describes every
answer, [examples.json](examples.json) shows each one with made-up values. Design and limits: [market-predictor-read-interface-design.md](../market-predictor-read-interface-design.md).

## 1. News history: pipe `tradingflow-news`

`POST /v1/history` with `from_utc`, `until_utc`, and optionally `stocks`, `providers` (`alpaca`, `finviz`, `sec_edgar`, `federal_reserve`, `un_news`), `cursor` and `limit` (at most 500). Without `stocks` all come.

- **Read pages until `more` is false.** Only then does `coverage` count: before that it does not say anything about the period. Keep `next_cursor`; the same request with it later gives only what is new.
- **A stock has no bad news in the period only if** its source is `complete`, and every one of its articles has a check `finished` with the newest rules and without flag. No check, or `not finished`, means unknown.
- A corrected article comes as a new `version` with its own check. The newest version counts; a flag that is gone there is withdrawn.
- A page can come twice: `store` and `sequence` name a record. 409 with `reset: true` means: start again without cursor.
- `companies` names main symbol, company number (CIK) and name for the stocks on the page, from the SEC list of the day in `list_read_at_utc`, not of an earlier date.
- `GET /v1/history/categories`: how many flags of each kind were checked by hand and how many were right.

News before 20 December 2026 is marked `refill`: its true arrival is unknown, and Alpaca gives only the newest text. It has no score. Finviz has a hole from 24 December 19:49 to 28 December 20:15 that cannot be filled.

## 2. Daily candles of many stocks: pipe `tradingflow-candles`

`POST /v1/daily-snapshots` with `stocks` (at most 3,000), `until`, `calendar_days` (at most 410 with sealed days) and `purpose`. It answers 202 with an `id`; ask `GET /v1/daily-snapshots/{id}` until `state` is `ready` or `failed`.
2,166 stocks with 410 calendar days take about 5 minutes. 503 means "later": another job runs, or the exchange is open.

- The answer names one Parquet file with its checksum. Check it, then open the file yourself. It never changes; asking again makes a new one.
- `stocks` has one result for each stock. `missing days` names the days; a stock is never left out silently.
- Rows come twice: `raw` as traded and `all` with every split and dividend that Alpaca knew at the download. `adjusted_after_until` is true for a stock whose adjusted price already contains a later one.
- `known` is a rule, not an observation: end of the candle plus 15 minutes.
- **Days inside Market Predictor's sealed period are refused** until the user allows them for live scoring (setting `CandleService:LiveScoringMayReadSealedDays`, now off).

## 3. How one session arrived: pipe `tradingflow-candles`

First make a dataset of one-minute candles as traded for exactly that day (`POST /v1/datasets`), after its finished file is there. Then `GET /v1/sessions/{date}?dataset={id}`.

- `candle_files` is a list, `gap_file` one file; all have checksums.
- For each stock: when it was on a list, live, corrected and later downloaded minutes, minutes without trades, and missing minutes with the reason. `live_in_regular_hours` is the answer for the comparison.
- Times on lists are noted only since this version runs; before that `from_utc` is empty.

## 4. Decisions about held stocks: files

`V:\trading_flow\data\cohort-paper\decisions\{date}.jsonl`, one JSON object per line, since the day after installation.

- A line `decision` is written when a decision is new or differs from the last one of that position, not every minute.
- A stock without a `sell` line had no reason to be sold only if the file has a `day_end` line with equal `positions_expected` and `positions_written`, `failed_writes` 0 and a short `longest_pause_seconds`.
  After a restart the pause can be up to 5 minutes too long, never too short.
- No line exists for days before the installation, and none is made up.
