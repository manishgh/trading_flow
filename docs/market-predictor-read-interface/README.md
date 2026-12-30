# Contract: what Market Predictor reads from Trading Flow

Installed on 30 December 2026. Nothing here places an order.

## 0. Connection

- Two Windows named pipes on this computer that speak HTTP/1.1: `tradingflow-candles` and `tradingflow-news`. On every request: `Host: localhost` and `X-Reader: market-predictor`. Times are UTC.
- Only the registrations in section 5 change anything, and only Market Predictor's own lists.
- Errors come as `{"error": "..."}`: 400 the question is wrong, 404 not known or not registered, 409 a limit or an old cursor, 429 another job runs, 503 starting, loading or stopped: ask again later.
- **Known rule** (`market-predictor.v1`): a one-minute candle counts as known 30 seconds after its end, a 5-minute, 15-minute or hourly one after 60 seconds, a daily one 15 minutes after the exchange close, or when it was really
  received if that was later. Use `available_at_utc`; do not calculate it again.
- Market Predictor owns experiment dates. The candle reader has no research date exclusion. It still checks the exchange calendar, file integrity and reader identity. Use fixed datasets for history beyond the daily snapshot calendar.

[schemas.json](schemas.json) describes the answers of sections 1 to 4, [examples.json](examples.json) shows each one with made-up values. Design and limits: [market-predictor-read-interface-design.md](../market-predictor-read-interface-design.md).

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

`POST /v1/daily-snapshots` with `stocks` (at most 3,000), `until`, `calendar_days` (within the loaded exchange calendar) and `purpose`. It answers 202 with an `id`; ask `GET /v1/daily-snapshots/{id}` until `state` is `ready` or `failed`.
2,166 stocks with 410 calendar days take about 5 minutes. One job at a time: a second request gets 429. Around the trading session a job is accepted but waits; `waiting_for` says for what. After a restart of the
service an unfinished job is `failed`: ask for a new one.

- The answer names one Parquet file with its checksum. Check it, then open the file yourself. It never changes; asking again makes a new one.
- `stocks` has one result for each stock. `missing days` names the days; a stock is never left out silently.
- Rows come twice: `raw` as traded and `all` with every split and dividend that Alpaca knew at the download. `adjusted_after_until` is true for a stock whose adjusted price already contains a later one.
- `known` is a rule, not an observation: end of the candle plus 15 minutes.
- The purpose is recorded for audit. Market Predictor normally uses 410 days for current scoring.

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

## 5. Live candles: pipe `tradingflow-candles`

Only registered stocks are collected and answered. A stock is collected until no reader's list has it.

| Request | Answer |
| --- | --- |
| `PUT /v1/registrations/{list}` with `{"symbols": ["SPY"]}` | Replaces this list of yours. New stocks load within seconds to minutes. All readers together: at most 1,000 stocks, else 409 and nothing changes |
| `GET /v1/registrations`, `DELETE /v1/registrations/{list}` | Your lists; removes one |
| `GET /v1/bars/latest?symbols=SPY,QQQ&timeframe=5m&count=78&adjustment=raw` | The newest finished candles, oldest first. `timeframe`: `1m`, `5m`, `15m`, `1h`, `1d`; `adjustment`: `raw` or `all`; at most 50,000 candles in one answer |
| `GET /v1/before-open?symbols=SPY` | Volume before the open beside the last 20 trading days |
| `GET /v1/indicators?symbols=SPY&timeframe=5m` | Indicators of the newest finished candle; `null` for a stock means not calculated yet |
| `GET /v1/gaps?symbol=SPY&from=2026-12-30&to=2026-12-30` | Missing minutes with the reason. `No trades` is not a fault |
| `GET /v1/stream?after={sequence}` | Open connection (server-sent events) |

- **The day so far and then live:** read `/bars/latest`, keep the highest `sequence` of the one-minute candles, then open `/stream?after=` with it. After a break open it again with the last event id.
- Events: `bar` (one one-minute candle, as traded), `late` (these stocks are behind; an empty list means all are read again), `behind` (away for more than a day: read the files and the latest candles first, then continue after `continue_after`).
- A correction comes as a new `bar` for the same `start` with a higher `sequence`. The highest one counts.
- `arrival` says how a candle came. `available_basis` is `received` when it was seen live and `modelled` when it was downloaded later; do not treat a modelled time as observed.
- `late: true` or an old `read_until` for a stock: do not score it as current.

One 5-minute candle of SPY as answered on 30 December:

```json
{"symbol":"SPY","timeframe":"5m","start":"2026-12-30T17:10:00+00:00","end":"2026-12-30T17:15:00+00:00","open":731.5,"high":731.63,"low":731.38,"close":731.45,"volume":186132,"adjustment":"all","feed":"sip","arrival":"live","received_at_utc":"2026-12-30T17:15:03.424604+00:00"}
```

It also has `available_at_utc` and `available_basis`; `average_price`, `trade_count` and `sequence` are missing where they are not known.

## 6. Stored candles for training: pipe `tradingflow-candles`

- `GET /v1/files?symbol=SPY&timeframe=1d&year=2026&adjustment=raw`: the files, their checksums, and `gaps` with the reason for every period that is missing.
- `POST /v1/datasets` with `timeframe`, `symbols` (names, or the word `all`), `from`, `to`, `adjustment`: a fixed list of files with an id. The same id always means the same content. `GET /v1/datasets/{id}` reads it again.
- `GET /v1/layouts` explains the columns of each kind of file. Open the files yourself, read only.

## 7. Current news: pipe `tradingflow-news`

| Request | Answer |
| --- | --- |
| `PUT`, `GET`, `DELETE /v1/registrations...` | As in section 5; these lists are separate from the candle lists, so register in both |
| `GET /v1/bad-news?symbols=CASY` | Bad news that still counts, at most 200 stocks |
| `GET /v1/headlines?stocks=NVDA` | Newest scored headlines of at most 200 stocks |
| `POST /v1/history` | Section 1. For news as it arrives, ask again with the last `next_cursor`, about once a minute |

- `/v1/bad-news` answers `stories`, `notShown`, `problem` and `missingNews`. An empty `stories` means "no bad news" only if `problem` is null, `missingNews` names no period you need, and the stock is on a list. Kinds in `notShown` are not checked enough yet and never appear.
- The fields of a story will not change without a new agreement: `symbol`, `kind`, `isSerious`, `headline`, `source`, `publishedAtUtc`, `receivedAtUtc`, `flaggedAtUtc`, `isLive`, `headlines`, `countsUntil`.
- `score` comes from FinBERT on the headline, from -1 to 1.
- The live news stream `GET /v1/tradingflow/stream` is open to Market Predictor too: scored articles as they arrive. Its message format is Trading Flow's and can change; `/v1/history` stays the agreed one.

## 8. Not available

- Live candles of stocks that are on no list, live trades and quotes, news arrival times before 20 December 2026.
- When a stock was on a list is noted only since 30 December, 18:22 Berlin. So 31 December is the first session whose report has the list times from the opening on. The candles of 30 December came live, also around that restart.
- Orders and source switches. Moving Market Predictor's nightly run to these services is Market Predictor's own change.
