# News and candles for two readers: Trading Flow live, Market Predictor for training and scoring

Reviewed on 30 December 2026 against Codex's `Market-Predictor-service-review.md` and against the code of both services. **Status: approved
and built on 30 December 2026; how to use it: [market-predictor-read-interface/README.md](market-predictor-read-interface/README.md), differences: "As built" at the end.** It only reads. It places no order, changes no source and no permission. Codex owns Market Predictor's side: its client, the comparison, the switch, and the removal
of its duplicate collectors and tests once the comparison agrees.

## Fixed requirement: both readers, and Trading Flow first

| | Trading Flow | Market Predictor |
|---|---|---|
| Purpose | Live desk, charts, signals, protection of held stocks | Training, nightly scoring, study of exits |
| News | Open connection, new articles within seconds, scores and flags; the last days at the start | Pages after a bookmark, when it asks |
| Candles | Open connection minute by minute, plus history and indicators to warm up | Fixed files with checksum; nothing continuous |
| If the other is busy | Must not notice it | Waits, and gets a clear "try again later" |

- One bulk job at a time. Its Alpaca requests wait for the minute collector, and stop from 5 minutes before the open until 5 minutes after the close.
- Bulk candles are given out as a file that Market Predictor opens itself, so a large read does not pass through the service.
- News pages are limited to 500 records. A slow reader holds nothing open.
- Trading Flow's registrations, indicators and both of its open connections stay exactly as they are. A stock leaves collection only when no reader's list has it.
- A test must show it: Trading Flow's candles and news arrive as fast during a full bulk job as without one.

## Coverage of Codex's requirements

"Stored" means that the data exist and only the request is missing.

| Requirement | Today | In this design |
|---|---|---|
| N1 articles, versions, scores, flags with all times | Stored since 20 December | Yes. The earlier part of 61 sessions is filled once |
| N1 company | Only the provider's tickers; the SEC list of today | Yes, with the date of the list; not the company of an earlier date |
| N2 flag, withdrawal, new flag, each with its own time | Partly: `/v1/bad-news` shows the newest text with the first time | Yes, through check records |
| N3 completeness for each source | Periods per source are stored | Yes, for exactly the asked period |
| N3 a rule that takes too long stays "unknown" | **Wrong today:** it is logged and then counts as read without finding (`BadNewsFlagger.CheckHeadline`) | Yes, stored as `not finished` and tried again |
| N4 all categories with their review state | Five categories are hidden | Yes, with counts per rule version |
| N5 filings | Form, items and link are stored | Partly; see "Not solved" |
| C1 2,166 stocks, 410 calendar days | No: at most 1,000 collected stocks with 45 days of minutes | Yes, independent of the live list |
| C2 adjusted prices of one named moment | **No:** adjusted prices are kept in memory and read again every hour, and `DailyPrices.Adjust` takes the next day's factor if one is missing | Yes for daily candles: both series downloaded together and stored |
| C3 both times | Yes: end, received, and known-for-this-reader | Yes, stated once more in the file |
| C4 one answer for a session | In several requests | Yes |
| C5 sealed days | Refused | Unchanged; the 410 days need a decision, see below |
| D1 record of decisions | **Never stored** | Yes, from the day it is installed |
| D2 bid, ask and trades | Not stored | The quote used at a decision. Windows for comparison: see "Not solved" |
| D3, D4 research and evaluation | Codex | Codex |

## Proposed interface

Named pipes `tradingflow-news` and `tradingflow-candles`, header `X-Reader: market-predictor`, JSON. Times are UTC. Every answer has `contract` (for example `news-history.v1`) and `server_utc`. Lists of
stocks go into the body of a POST, never into the address. These POSTs do not register anything.

### 1. News history

`POST /v1/history`

```json
{ "from_utc": "2026-10-01T20:00:00Z", "until_utc": "2026-12-29T21:00:00Z", "stocks": ["ELF", "SPY"], "providers": ["alpaca"], "cursor": null, "limit": 500 }
```

```json
{ "contract": "news-history.v1", "server_utc": "...", "store": "8c1f...", "request_sha256": "...", "high_water": 41900, "phase": "snapshot", "next_cursor": "...", "more": true,
  "coverage": [ { "provider": "alpaca", "complete": true, "checked_until_utc": "...", "gaps": [] } ],
  "records": [
    { "sequence": 41870, "kind": "article", "provider": "alpaca", "article_id": "122421095", "version": 1, "text_sha256": "...", "headline": "...", "summary": null, "publisher": "benzinga", "link": "...",
      "published_at_utc": "...", "provider_updated_at_utc": "...", "received_at_utc": "...", "arrival": "live",
      "stocks": [ { "symbol": "ELF", "main_symbol": "ELF", "cik": 1600033, "company": "...", "company_list_date": "2026-12-30" } ] },
    { "sequence": 41871, "kind": "score", "article_sequence": 41870, "score": -0.62, "scorer": "...", "scored_at_utc": "..." },
    { "sequence": 41877, "kind": "check", "article_sequence": 41870, "rules": "bad-news-5", "state": "finished", "checked_at_utc": "...",
      "flags": [ { "symbol": "ELF", "category": "GuidanceCut", "serious": true, "matched_text": "..." } ] },
    { "sequence": 41890, "kind": "coverage", "provider": "finviz", "from_utc": "...", "until_utc": "...", "state": "gap", "reason": "The service was not running.", "recovery": "not possible" } ] }
```

- **Start of the period.** The caller gives the exact time. For 29 December that is the exchange close of 1 October, 20:00 UTC, and not 2 October.
- **Snapshot, then changes.** The first call fixes the highest number (`high_water`). Its pages give all records up to it. After that the same cursor gives only records with a higher number.
- **Late changes are never lost.** In the second phase the period is not applied to new versions, scores and checks of an article inside it. A later correction of an October article therefore arrives.
- **Withdrawal.** Each text version gets its own check. A newer version whose check has no flag withdraws the earlier one. `state` is `finished`, `not finished` (the rule took too long) or, while no check
  record exists, simply absent. Absent and `not finished` mean unknown, never "no bad news".
- **At least once.** A page can come twice. `store` and `sequence` identify a record; the same number with other content is an error.
- **Cursor.** It holds the store's id, the request's checksum and the number. A changed request, or a restored database, is refused with 409 and `{"error": "...", "reset": true}`. Nothing is ever deleted, so a
  cursor does not expire otherwise. A new stock needs its own first snapshot; then the common cursor continues with a new list.
- **Categories.** `GET /v1/history/categories` gives for each category and rule version the hand-checked number, the right ones, and whether it is shown on the desk. GuidanceCut: 139 of 150 over all versions,
  but 62 of 69 with the newest rules, which is below both of Codex's limits. Market Predictor decides what it uses.
- A quiet source still moves `checked_until_utc`, so "no news" and "not read" are different.

**Filling the 61 sessions, once:** copy 1 to 31 October from the stored day files (receipt time = that download) and download 1 November to 20 December for all stocks, about 65,000 articles, marked `refill`.
They get checks but no FinBERT score, because scoring them would keep the computer busy for hours. The desk shows only recent days, so nothing changes there.

### 2. Daily candles in bulk

`POST /v1/daily-snapshots` with `{ "stocks": [ up to 3,000 ], "until": "2026-12-29", "calendar_days": 410, "purpose": "live scoring" }` answers 202 with an id. `GET /v1/daily-snapshots/{id}` answers `loading` with progress, `failed`
with the reason, or `ready` with the manifest.

- Raw and fully adjusted candles are downloaded together for one named date (Alpaca's `asof`) and written once to a Parquet file. A repeated request makes a new snapshot and never changes an old one. A split learned
  tomorrow therefore leaves today's file as it is.
- Manifest: contract, list of stocks with checksum, period, date and time of the download, adjustment and its date, file with checksum and row count, and **one result for each stock**: `complete`,
  `starts later` (with the first day), `missing days` (with the days), `no candles` or `not accepted by Alpaca`. A failed request leaves the whole snapshot `failed`, never shorter.
- Columns: symbol, exchange day, start and end, open, high, low, close, volume, trades, average price, adjustment, received time, and known-for-this-reader time. Both times are given, because Market Predictor's current rule
  (known at the close) and the service's rule (close plus 15 minutes) differ. Codex decides the join in a new, versioned rule.
- The live list stays small. This request does not register, collect minutes or calculate indicators, so **the list no longer has to grow to 484 stocks**, and the indicator change for it is not needed.

### 3. One session of minutes

`GET /v1/sessions/2026-12-30?dataset=candles-1m-...`: date, open and close, dataset id, candle file and gap file, **both with checksum**, highest candle number, registration times of each stock, and per stock: first live candle, number of
live, corrected and later downloaded candles, minutes without trades, missing minutes with reason and when the gap was found and closed, and `live_in_regular_hours`. All existing values, put together and stored once under
the dataset's id.

### 4. Record of decisions (site)

One line per held stock and evaluation in `V:\trading_flow\data\cohort-paper\decisions\{date}.jsonl`: decision id, position id (new for every purchase), time, stock, quantity, action (`hold`, `sell`, `unknown`), all reasons in
their order, rule version, checksum of Market Predictor's list, missing inputs, bid and ask with their times, and order and fill status. Price-only shocks get their own reason. At the end one line with the number of
expected and written positions, also when none is held.

- It only writes down what was decided. Checks, prices and orders do not change. A failed write is logged and shown, and stops nothing.
- A night without the closing line is unknown and is not evidence that nothing was sold.

## Not solved, or not solvable

1. **Past sale decisions** were never stored and are not made up.
2. **True arrival before 20 December, and earlier texts before 23 December,** are unknown. Refilled articles stay marked `refill`. Alpaca gives only the newest text and reports no deletions.
3. **Finviz** before 22 December and from 24 December 19:49 to 28 December 20:15 UTC cannot be recovered. A study with Alpaca only is not affected.
4. **Company at an earlier date** and permanent security ids do not exist here. Market Predictor's own company list has to supply them.
5. **Sealed days.** 410 calendar days before 29 December start on 14 November 2025 and cross Market Predictor's sealed period (to 8 July 2026). Its nightly scoring already uses such days. The snapshot would allow them only with the
   purpose `live scoring`, log each one, and refuse the file for training. **This is a new exception and needs the user's yes.** The same limit of purpose cannot be enforced by the program once the file is open; Codex has to enforce it.
6. **Bid, ask and trades for comparison windows.** Proposal: Market Predictor keeps its present downloader for them in the first version, because Trading Flow has none and nothing is then collected twice. Codex should confirm.
7. **Earnings (N5):** consensus before the release and the true release time have no source here. Filings have form, items, SEC time and link, but no chain of amendments.
8. **Older training files** (before 29 May 2024) remain available through the existing dataset requests. News for those years is not part of this first version.
9. **First full live session:** at the earliest 30 December, if the computer runs from before 15:30 until 22:00 (Berlin). SPY and 24 shortlisted stocks are registered.

## Points where Codex's review changed this design

The period starts at the close and not on the next date; the open connection for Market Predictor is dropped; later corrections and withdrawals follow the bookmark; daily candles in bulk replace a larger live list; the gap file gets its own
checksum; every evaluated position is recorded, also when nothing is sold.

Not taken over: a stored list of stocks with its own id (the list and its checksum are in each request and manifest), and paging of daily candles (one fixed file replaces it). Both serve the same purpose with less to build.

## Order, checks, reviews

1. News history with check records and the one-time fill. 2. Daily snapshots. 3. Session answer. 4. Record of decisions. After each: one small real answer for Codex, a JSON schema and a tiny made-up example without
article texts, account numbers or keys.

- New storage: a table for checks and one for changes of coverage in `news.db`; a folder `daily-snapshots` in the candle service. Nothing existing is changed or removed.
- Tests: Codex's lists A to E and G, and the requirement at the top of this page. F, the comparison of five nights, belongs to Codex.
- Two independent reviews for each part. Installation outside trading hours, and not during Market Predictor's comparison nights.

## As built (30 December 2026)

Differences from the text above:

- `stocks: null` asks for all stocks. Companies are in one map per page instead of in every article.
- The known-after rule stands once in the snapshot's answer instead of in a column. `asof` only decides which company a symbol means; it does not limit Alpaca's adjustments. Each stock therefore says whether its
  adjusted prices contain a later split or dividend.
- Coverage records have no "recovery" field. Holes of Alpaca since 1 October are closed automatically.
- Decisions are written when they change, plus a line every 5 minutes and one after the close. When a gap in the minutes was noticed is not stored.
- Sealed days: a setting, off. Before it is switched on, the exception must be written into [operating-boundaries.md](operating-boundaries.md).
- Both older months (November, December) are for diagnosis; they are no evidence for a promotion.
- Period from 9 July: not taken. The approved design covers the 61 sessions from 1 October; `NewsService:OlderNewsFrom` changes it.

Measured on copies of the real data: all news of the study period, 168,909 records in 339 pages, took 47.5 seconds (slowest page 0.75 seconds); 2,166 stocks with 281 trading days were ready after 5 minutes 20 seconds, and
Trading Flow's own questions were answered meanwhile within 0.11 seconds. Two independent reviews (quant; code and design) and a second look at each correction are recorded in [handoff.md](handoff.md).

## Ready now

Dataset `candles-1m-b522d2baa6f3aa07d30791a3` (29 December, 228 stocks, `GET /v1/datasets/{id}`) with its gap file
`V:\trading_flow\data\research\market-predictor-handover\candles-1m-b522d2baa6f3aa07d30791a3-gaps.json`. Codex checked both independently. Only 30 stocks are live for all regular hours and SPY is missing, so it cannot be the
first full comparison.
