# Candle service design

Status: approved by the user on 23 December 2026 with the recommended decisions. Step 1 is built; see "Step 1 as built".
Companion: `docs/news-service-design.md` (news, a separate service on port 10090). The news service is built first; whichever
service is built first moves `AlpacaCredentialProvider`, and the other reuses it.

## Summary

A candle (or bar) is one row with the open, high, low and close price and the volume of a stock for one
period, such as a minute or a day. This service is a small program that is always running and does three things:

1. **Collects** candles from Alpaca: daily for all listed stocks, one-minute for the stocks a reader asks for.
2. **Tells a reader where the files are**, by stock, year and candle length. The reader opens them directly.
3. **Streams** new candles to any reader that wants them live.

It places no orders, makes no predictions and takes no strategy decisions.

| | What changes |
|---|---|
| Market Predictor | Asks for training files instead of downloading them. Its nightly prices, and later live checks of its models, come from the service |
| TradingFlow | Its screens and charts, and last of all its live trading prices, come from the service instead of its own Alpaca connection |
| You | One more background program, about 10 GB a year of new files for 300 stocks, and a page showing gaps |

**You decide** (details at the end): approve step 1; which stocks get one-minute candles; how sealed months are
handled; and when a daily candle counts as known.

## What exists today

Marks: **[C]** read from code, **[M]** measured on disk on 21-22 December 2026, **[S]** measured on a sample,
**[A]** assumption. TF is `C:\project\trading_flow\src`, MP is `C:\project\market-predictor`.

### Who fetches candles

All are Alpaca, feed `sip` (trades from all US exchanges). "Adjusted" means Alpaca's `all` setting: old prices
are recalculated for splits, dividends and spin-offs. "Raw" means the price as traded.

| Where [C] | Candles | When |
|---|---|---|
| TF `AlpacaMarketDataProvider.cs`, shared by all TF rows below unless noted | 1d, 1h, 15m, 5m, 1m; adjusted by default; 100 stocks a request | On demand |
| TF `NightlyPriceLoader.cs`, `DailyObservationService.cs` | 1d adjusted, 560 days back, in memory only, up to 2,048 stocks | From 30 minutes after the close |
| TF `DeskMarketData.cs`, `ChartHistorySource.cs`, `PreparationAdapters.cs`, `RegimeGateService.cs` | 1d; charts also 1m; preparation also 5m | While pages or checks need them |
| TF `EarningsMarketStateLoader.cs`, `OptionsDailyCollection.cs`, `HistoricalScreenerUniverseProvider.cs` | 5m adjusted | Scheduled and on demand |
| TF `ProtectiveOrderInvariantService.cs` | 1d, to calculate a missing stop price | When a position needs protection |
| TF `AlpacaMarketStateStreamService.cs` | Live 1m candles, corrections, trades, halts and quotes | Only when trading is on |
| TF `StreamingMarketStateProcessor.cs` | 1m adjusted, 45 days back, for start-up and gaps | Only when trading is on |
| TF `CandlePipelineEngine.cs`, `BacktestRunner.cs` | Backtests, and live trading when the live state is missing | Per run |
| TF.Cli `DailyBarsCollectionPlanCommand.cs`, TF.Data `IntradayBarsCollectionPlanner.cs` | Raw research downloads | By hand |
| MP `collection/free_feeds/alpaca_bars_fetcher.py` | 1d adjusted, 410 days back | Nightly, 22:45 |
| MP `swing/datasets/alpaca_incremental/` | 1d raw and adjusted, plus news | Nightly, 23:00 |
| MP `collection/noon_prices.py`, `index_companies.py`, `later_years.py` | 5m at noon; 1d | One-off |

Market Predictor has no live candle reader, so it cannot yet check models during the day.
**One owner of the live connection [C].** `SqliteMarketStreamLeaseRepository.cs` stores a lease: a 30-second
right to connect, renewed every 10 seconds, with a number that rises at each change of owner so an old owner's
data is refused. Its name is `alpaca:paper:sip`. Trading is off at present, so the connection is free; the last
renewal was on 20 December [M].

### What is on disk

| Data | Location | Layout | Size |
|---|---|---|---|
| TF live 1m | `V:\trading_flow\data\cache\candles\market-state\` | Text file per stock and day | 303 stocks, 67 days from 21 Sep to 15 Dec 2026, 5.1 GB [M] |
| TF paper runs; archive lists | `...\cache\candles\paper\`, `_archive-pending\` | Text files | 2.8 GB; 2.1 GB in about 69,000 lists that no code I found reads [M] |
| TF research | `...\research\evidence\` | Parquet, 100 stocks per file, **all years in one file** | 9,211 files, 50 GB [M] |
| - daily raw | dataset `64ac6058b5` | | 21.2 million rows, 15,189 symbols, 4 Jan 2016 to 30 Oct 2026, 9.8 GB [M] |
| - 5m raw | dataset `7671eecece` | | 8.8 million rows, 874 symbols, Apr to Oct 2026 [M] |
| TF backtest cache | `...\backtest\normalized\_historical\` | CSV per request | 8,853 folders, about 1.8 GB (250 sampled) [S] |
| MP daily adjusted | MP `data\research\research_lane\wider_us_universe\bars_adjusted\` | 32 Parquet files | 4.14 million rows, 2,660 stocks, 2016 to 28 May 2024, 84 MB [M] |
| MP 5m adjusted | MP `data\canonical\edge_rebuild_intraday_5m_20260731\` | Parquet per stock | 1,677 files, 1.5 GB, about 39 million rows [S] |
| MP 1m | MP `data\raw\ks4_intraday_one_minute_causal_v2_20260727\` | Parquet per month and stock | 11,459 files, 1.8 GB, Aug 2024 to Jul 2026 [S] |
| MP nightly archive | MP `data\raw\swing_incremental_alpaca_canonical\` | Compressed original answers | 35,713 files, 461 MB [M] |

Not fully scanned: `backtest\raw` (more than 139,000 files). Parquet is a compact table file that C# and Python
both read. TF's rows are about 20 times larger than MP's (465 against 20 bytes) because each repeats long texts.

### Differences and problems found

1. **Both apps use the start of the period as the timestamp.** Alpaca does too
   ([FAQ](https://docs.alpaca.markets/us/docs/market-data-faq)). A daily candle starts at New York midnight.
   One MP panel stores 09:30 instead (`combined_daily`), so daily rows must be matched by date, not by time. [S]
2. **The end of a daily candle differs.** TF research stores the next midnight; MP uses the exchange close. [C, S]
3. **Market Predictor trains and scores with different clocks.** Saved history says a daily candle is known
   15 minutes after a normal close (all 30,683 rows of one checked file). The nightly job says at the close itself.
   History also adds a fixed 16 h 15 min, which is hours too late on half days. [C, S]
4. **TradingFlow labels live candles wrongly.** `AlpacaMarketDataMessageParser.cs:66` marks them adjusted, but a live
   candle is a raw price. After a split or dividend, adjusted history and raw live candles are mixed. It also
   drops the average price and number of trades that Alpaca sends. [C]
5. **Downloaded candles have no received time.** `AlpacaMarketDataProvider.cs:271` leaves it empty and
   `LocalFileCandleStore` then treats the candle as known at its end. [C]
6. **Alpaca missed at least one spin-off** in its adjusted prices; MP corrects it in `spinoff_adjustments.py`. [C]
7. **The PC clock can be wrong.** Live candles normally arrived 0.06 seconds after the minute (1,786 candles on
   12 November, 99% within 1 second). On 14 December they appear 0.6 seconds **before** it ended (57 candles). [S]
8. **Live trading does not stop on late candles.** When the newest minute is over 3 minutes old, `LiveRunner.MarketState.cs`
   downloads history and carries on. [C]

### Does Alpaca allow only one live connection?

Its [streaming page](https://docs.alpaca.markets/us/docs/streaming-market-data) says connections per address depend on
the subscription, that most users can have one, and that one more gives error 406. The limit for this account is
**not proven**: only one owner has ever connected. This design assumes one. The
[plan page](https://docs.alpaca.markets/docs/about-market-data-api) gives the free plan 30 stocks and Algo Trader Plus
no stock limit. TF streamed 266 stocks on one day [M], so this account appears to have the larger plan [A]. News uses a
different address. A forum user reported trouble opening both together, so step 2 checks this.

## What is collected

- **Daily, all listed US stocks** (about 12,000 [A]): 30 minutes after the close. The last three trading days are
  read again each night to catch late changes.
- **One-minute, registered stocks only**, from 04:00 to 20:00 New York time.
- **5m, 15m and 1h** are built from one-minute candles with the existing `BarResampler.cs`, which follows exchange
  sessions and half days. Alpaca's own 5m candles are not collected again.
- **Splits, dividends, spin-offs and symbol changes**, daily. Trades, quotes and halts are only passed on, in the last step.

A reader registers a named list. The service collects the union of all lists; a new stock first gets 45 days of
one-minute history, as in TF today. Removing a list stops collection and deletes nothing. A setting caps the total
at 1,000 stocks. If Alpaca refuses a stock, that stock is reported by name.

## What is stored

Location: `V:\trading_flow\data\candle-service\`. Existing data stays where it is; the service only lists it.

```text
catalogue.db                                     files, coverage, registrations; can be rebuilt from the files
datasets\candles-1d-7f3a....json                 one fixed dataset each; never changed or deleted
1d\history\2026-07-09_2026-10-30.parquet         open months copied from the mixed daily research files
journal\2026\2026-12-23.jsonl                    live candles as they arrive, all stocks
1m\day\2026\2026-12-23.parquet                   finished day, all stocks, sorted by stock
1m\year\2026\AAPL.parquet                        finished year, one file per stock (also 5m)
1d\year\2026\2026-12-23.parquet                  daily candles; one file for all stocks at year end
actions\2026-12-23.parquet                       splits, dividends and so on, as known that day
```

- **Live to finished file.** Each candle is written to the journal before it is sent to readers. After 20:00 the service
  asks Alpaca for the whole day again, adds missing or changed candles, and writes one Parquet file. It is written
  under a temporary name, checked, then renamed. Finished files are never changed.
- **Few files.** About 1,000 a year plus two per registered stock. One daily file per stock and year would mean 12,000
  files of about 252 rows, so daily candles stay together. A reader filters by stock, which is fast on sorted files.
- **Nothing is deleted.** Journals and day files stay after the year files exist. That stores the data more than once;
  the service shows the size and you decide.

**One neutral row:** symbol, permanent security id, candle length, start, end, **received**, open, high, low, close,
volume, average price, trade count, feed, arrival (`live`, `correction`, `refill`, `history`) and sequence number.
All times are UTC. The end of a daily candle is the real exchange close, including half days.

**Received is always the real time.** A candle downloaded today for 2019 has today's received time and is marked
`history`. For existing files without a received time the answer says `received: unknown`.

### Raw prices are the stored truth

Adjusted prices change backwards: a dividend tomorrow alters every earlier adjusted price. Raw prices do not. So the
service stores raw prices and keeps splits and dividends separately. Adjusted prices are calculated when asked for,
always from a **named** version of the actions file.

Alpaca [does not guarantee](https://docs.alpaca.markets/us/reference/corporateactions-1) when an action appears, and
problem 6 shows errors. Each night the service compares its result with Alpaca's adjusted price for stocks with a new
action. A difference above 0.1% is listed and not silently chosen. Until this check has passed for a month, both apps
can still ask for Alpaca's own adjusted daily prices, which are stored as a separate series.

### Corrections and repeatable training

A corrected candle is a new row with its own received time. The earlier row stays. A **dataset** is a fixed list of
files with checksums, one actions version, one clock rule, a last received time and the known gaps. Its id never points
to anything else. A later split or correction creates a new dataset, so an old training run reads the same numbers.

### When a candle counts as known

Each row given to a reader has `available_at_utc` and `available_basis`:

- `received`: live rows. The later of the received time and the rule below, so a slow PC clock cannot make a candle early.
- `modelled`: history and refills. The candle's end plus a fixed delay. This is an estimate and is labelled as one.

| Reader format | 1m | 5m | Daily |
|---|---|---|---|
| `market-predictor.v1` (delays its saved files use) | +30 s | +1 min | close +15 min |
| `tradingflow.v1` (from problem 7) | +1 s | +1 s | close +30 min |

Training files and the live stream use the same table and the same adjustment. That removes problem 3. A live reader
never treats a refilled candle as if it had arrived on time.

## How readers use it

Since 30 December 2026 the service also answers read-only questions of Market Predictor about many stocks' daily candles and about how one session arrived: [market-predictor-read-interface/README.md](market-predictor-read-interface/README.md).

Only on this computer, through the Windows named pipe `tradingflow-candles`: a direct connection between two programs, without
the network. The user chose this on 23 December 2026 in place of a local web connection. The requests below keep their form
(HTTP sent over the pipe), so C# and Python can use their normal tools. Only the signed-in Windows user can open the pipe, so no
keys are needed; each program names itself in the `X-Reader` header, `tradingflow` or `market-predictor`. The browser address
`127.0.0.1:10091` shows the health page and nothing else.

| Request | Purpose |
|---|---|
| `GET /v1/health` | Running, newest candle, connection owner, disk space, late stocks |
| `GET /v1/files?symbol=&timeframe=&year=` | Where the data is |
| `POST /v1/datasets`, `GET /v1/datasets/{id}` | Fix a dataset; read it again |
| `PUT`, `DELETE /v1/registrations/{name}`, `GET /v1/registrations` | Set or remove a named list of stocks; name this reader's lists |
| `GET /v1/stream?after=N` | Live candles and warnings |
| `GET /v1/bars/latest?symbols=&timeframe=&count=` | Recent candles to start live calculations |
| `GET /v1/indicators?symbols=&timeframe=` | TradingFlow's indicators for the newest finished candle |
| `GET /v1/gaps?symbol=&from=&to=` | What is missing and why, at most 31 days |
| `GET /v1/before-open?symbols=` | Volume since 04:00 New York against the average of the last 20 trading days until the same minute, and the last five finished days |

**Files, by stock and year**

```json
GET /v1/files?symbol=AAPL&timeframe=1d&year=2023
{ "symbol": "AAPL", "timeframe": "1d", "year": 2023, "complete": true, "gaps": [],
  "files": [ { "path": "V:\\trading_flow\\data\\research\\evidence\\objects\\...\\content.bin",
    "format": "parquet", "layout": "tradingflow-evidence", "adjustment": "raw",
    "filter": "symbol = 'AAPL' and year = 2023", "rows": 79775, "sha256": "70cb7e3b...", "received": "2026-11" } ] }
```

`rows` counts the whole file. `layout` names the column format, because existing files differ; each is described once,
including price units (TF research stores whole millionths of a dollar).

```json
POST /v1/datasets
{ "timeframe": "1d", "symbols": "all", "from": "2016-01-04", "to": "2023-12-29", "adjustment": "all" }
{ "id": "candles-1d-7f3a...", "files": [ ... ], "actions_version": "2026-12-23", "clock": "market-predictor.v1",
  "received_until_utc": "2026-12-23T22:00:00Z", "gaps": [ ... ] }
```

**Live stream.** Messages that keep arriving over one open pipe connection, in the form (server-sent events) already used in `CandidateStreamEndpoints.cs`. A reader
that was away reconnects with the last number it handled. If that is more than a day old, it is told to read the
finished files first.

```text
id: 88121
event: bar
data: {"symbol":"AAPL","timeframe":"1m","start":"2026-12-23T15:31:00Z","end":"2026-12-23T15:32:00Z","close":"201.14",
       "adjustment":"raw","arrival":"live","received_at_utc":"2026-12-23T15:32:00.06Z", ...}
event: late
data: {"symbols":["AAPL"],"newest_end":"2026-12-23T15:32:00Z","reason":"connection lost"}
```

### Sealed periods

A sealed period is kept unseen so a finished strategy or model can be tested on it honestly.

| Project | Sealed | Source |
|---|---|---|
| TradingFlow | 1 Jan 2024 to 31 Oct 2025 | `ResearchObservationBoundary.cs:9-10` |
| Market Predictor | 29 May 2024 to 8 Jul 2026 | `features/panel.py:25`, `core/run_config.py` |

- File and dataset requests touching January 2024 to October 2025 are refused for both readers. Market Predictor is also
  refused its own longer period. There is no "ignore" option in a request.
- **Many existing files mix sealed and open years**, including the main daily dataset. Their paths are withheld. For
  daily history the service offers the existing cut `4127d911ee` (2016 to 29 December 2023, 13.9 million rows).
  From 1 November 2025 it writes a new file from the existing rows, keeping their original download times.
- The MP one-minute files above lie almost wholly inside its sealed period, so they cannot be offered for training.
- **Conflict:** MP already trained up to 28 May 2024, five months inside TradingFlow's sealed period. See decision 3.
- **Live use needs some sealed prices.** Market Predictor's nightly scoring reads 410 days back, to November 2025, inside
  its own sealed period. TradingFlow's 260 trading days now start in December 2025, which is open, but its loader asks
  for 560 days and charts show more. `bars/latest` may return such candles for live calculation and display only: at
  most 600 days, registered stocks only, each request logged, no file path.
- This prevents mistakes; it is not a lock. A program can still open a file directly, so both apps keep their own checks.

## Gaps and failures

After downtime the service asks Alpaca for everything since the last complete minute and marks it `refill`. Each missing
period has exactly one reason:

| Reason | How it is established |
|---|---|
| No trades | A complete, successful answer contained no candle for that minute |
| Market closed | Exchange calendar |
| Not listed yet, or no longer listed | First and last dates in the security list |
| Missing at Alpaca | Complete answer, but other evidence shows trading (a live candle, or volume in the daily candle) |
| Request failed | HTTP error, or not all pages were read |
| Not requested | The stock was not registered |

An empty answer never counts as "no trades" until all its pages were read successfully.

| Failure | What happens |
|---|---|
| Service crashes | A Windows scheduled task restarts it. It refills, then streams again |
| Connection lost | Retries after 0.5 to 30 seconds; asks Alpaca once a minute meanwhile; sends `late` |
| V: not connected or nearly full | Waits and reports. It never writes to C: instead |
| Candles late or service down | TradingFlow opens **no new positions**. Existing positions keep their stop orders at the broker, which do not need this service |
| Market Predictor data incomplete | The answer says `complete: false`; its run stops and saves nothing |

Three rules matter for trading:

- "Late" means the newest minute is over 3 minutes old during trading hours (today's limit). A stock without trades is not
  late if the connection is healthy. In TradingFlow, late data must set a block through the existing `IEntryAdmissionControl`
  instead of today's quiet fallback (problem 8).
- The newer cohort paper engine (`Services/CohortPaper/`) does not refer to that control [C]. It needs the same block.
- `ProtectiveOrderInvariantService` keeps its direct Alpaca access as the only exception. A position without a stop must
  not wait for this service.

## How it is built

One new C# project, `src/TradingFlow.CandleService` (.NET 10). No cloud, message system or new database server.

| Reused | Change |
|---|---|
| `AlpacaMarketDataProvider`, exchange calendar, raw answer archive | Keep average price, trade count and received time |
| `AlpacaStreamClient`, `SqliteMarketStreamLeaseRepository` | Same lease name, so old and new can never both connect |
| `BarResampler`, corporate action reader, evidence catalogue (read only) | None |
| `AlpacaCredentialProvider` | Move from `TradingFlow.Web` to `TradingFlow.Alpaca` so both programs can use it |

| Added | Job |
|---|---|
| Journal and finished-file writer; catalogue | Storage above |
| Registrations, gaps, datasets, sealed-period check | Rules above |
| `CandleServiceMarketDataProvider` in TF | Replaces the Alpaca provider behind the existing `IMarketDataProvider` |
| Stream client in TF | Plugs into the existing `IAlpacaMarketStateStreamClientFactory`, so the calculation code stays unchanged |
| One reader file in MP | A separate change under that project's own rules |

The live message label (problem 4) is corrected to raw when TradingFlow switches in step 5, with a replay test, because it
can change signals after a dividend or split.

**Safety.** The service can be reached only from this computer. It uses the existing Alpaca settings and never logs keys. It sends
no broker or order request, and a test enforces this. Its one call to Alpaca's trading address reads the exchange calendar.

**Size and memory**

| | 300 stocks | 1,000 stocks | Basis |
|---|---|---|---|
| 1m day files, a year | 1.3 GB | 4.3 GB | 490 minutes a day [S]; 35 bytes a row, tested on 406,256 rows with some made-up columns |
| 1m and 5m year files | 1.6 GB | 5.2 GB | Same, 5m at one fifth |
| Journals, a year | 7.4 GB | 25 GB | 200 bytes a line [A] |
| Daily, 12,000 stocks | 0.1 GB | 0.1 GB | 3 million rows |

V: has 457 GB free [M]. Target memory is under 400 MB, to be measured in step 2. The PC has 16 GB with 2.9 to 4.4 GB free when
checked [M]. Market Predictor refuses to run at 90% memory use, and its log of 21 December ends with that refusal, so
large refills run one at a time and pause when memory is short.

## Order of work

Each step has a setting that returns to the old way. Old collectors are switched off, not removed, until the next step passes.

| Step | What is built | Old collector switched off | Check before moving on |
|---|---|---|---|
| 1 | List existing files, sealed-period check, health, `files` and `datasets` | None | Random stocks and months from 2018 to 2026 (chosen by the user) match the files; sealed months are refused |
| 2 | Collect daily and one-minute candles beside the apps | None | Five sessions; memory; no 406 error; news stream unaffected |
| 3 | Market Predictor: training datasets, then nightly prices | `alpaca_bars_fetcher.py`, then the candle half of `alpaca_incremental` | Five nights with identical prices |
| 4 | TradingFlow screens, charts, earnings and nightly prices | Direct Alpaca reads listed above, except the protective one | Five sessions with identical values |
| 5 | **Live trading prices, last** | TF's own live connection | See below |

Backtests and hand-started research downloads stay as they are.

**Sharing the one connection.** While trading is off, the service may hold the lease in steps 2 to 4. Before you turn trading on,
it is switched to asking Alpaca once a minute (three requests for 300 stocks), and TradingFlow takes the lease. If this is
forgotten, the lease still prevents a second connection, and TradingFlow falls back to downloads as it does today.

**Step 5 in two parts.** First, five sessions with TF on its own connection and the service asking once a minute; every finished
candle must match or be explained. Then five sessions with the service holding the connection and TF reading from it with new
positions blocked. Only then may it open positions. Returning to the old way means stopping the service's connection and
changing one setting. Passing on every trade and quote may be heavy; that volume is not measured yet.

## Step 1 as built

`src/TradingFlow.CandleService`, installed on 23 December 2026 as the Windows task `TradingFlowCandleService`. It lists existing
files only: it downloads nothing, and neither app reads from it yet.

**Differences from the plan**

- The named pipe replaces the local web connection and the access keys (user's choice).
- `complete` for minute files means that every trading day has candles; single missing minutes are not checked yet.
- A year that is only partly sealed is answered with its open files, and the sealed days are listed as a gap.
- Answers name files that are not given out (`not_given_out`, and in the reason of a gap), so a missing day is never explained by a guess.
- A dataset carries `known_after_seconds`, the delay from the table above. One-hour candles have none in that table, so it is empty.
- Files made by this service store times as whole microseconds. For time columns the Parquet library writes wrong summaries, and
  Python then silently skips rows; the random sample found this.

**What it cannot give out yet**

- 1,514 of Market Predictor's 1,677 five-minute files and 7,392 of its 11,459 one-minute files hold days that are sealed for both
  readers. Cutting out their open months needs the user's approval.
- TradingFlow's daily candles of January to 28 May 2024 exist as raw prices only in the mixed file set, so Market Predictor does
  not get them as raw prices. It has them as adjusted prices in its own files.
- A renamed company can appear under both names with the same history (FB and META, PCLN and BKNG), so a dataset with
  `"symbols": "all"` counts it twice. `layouts.json` warns about it; removing duplicates is a later step.
- A dataset lists files; it does not copy them. If a file is rewritten later, its datasets are refused (409) and no longer readable.

**Checks**

- Random sample chosen by the user: 200 stocks, three random months each, 600 in all, read with another library (Python). Daily
  months came from January 2018 to October 2026; one-hour and five-minute months from November 2025 on, where those files begin.
  All 600 agree with the service. All 14,188 stock-years of Market Predictor's daily files agree as well.
- All 2,968,087 copied daily candles equal their originals; half days end at 13:00 New York.
- 24 focused tests in `CandleServiceTests.cs`.

**Reviews (23 December 2026).** The plan reviewer found three faults that had to be fixed: a reason that claimed more than was checked,
a wrong description of renamed companies, and a missing known-at delay. The code reviewer found seven: a damaged file accepted in a later
round, left-out files not mentioned, health still "ok" without the drive, no limit on the period, a copied file not forced to disk
(two rounds), and a wrong error for one kind of request. All are fixed and re-read, except the very last correction (closing the
copied file once, counting changed files once, two equal requests at the same moment), which only the tests cover.

## Integration and one shared candle store (approved 23 December 2026)

The user asked on 23 December for both services to serve both apps, and for one place with one format for the candles used by
experiments, backtests and training. This section changes three things in the approved design: a stock is collected as soon as its
group is opened (since 29 December 2026 all lists on the desk's short group list are collected without opening them), the service keeps indicators calculated, and existing candles are copied into the store instead of only listed.

### The store

The folder of this design, `V:\trading_flow\data\candle-service\`, with the one row format described under "What is stored":

```text
1d\year\2023\...    1m\year\2026\AAPL.parquet    5m\year\2026\AAPL.parquet     prices as traded
adjusted\1d | 5m | 1m \year\...                                               Alpaca's adjusted prices, kept apart
```

| Copied from | Candles | Rows | Prices |
|---|---|---|---|
| TradingFlow research files | daily, 2016 to Oct 2026, 15,189 symbols | 21.2 million | as traded |
| TradingFlow research files | 5-minute, Apr to Oct 2026, 874 symbols | 8.8 million | as traded |
| TradingFlow live files | 1-minute, 21 Sep to 15 Dec 2026, 303 stocks | about 10 million [A] | as traded |
| Market Predictor | daily, 2016 to 28 May 2024, 2,660 stocks | 4.1 million | adjusted |
| Market Predictor | 5-minute, 1,677 stocks | about 39 million | adjusted |
| Market Predictor | 1-minute, Aug 2024 to Jul 2026 | about 81 million | adjusted |

- Expected size: 4 to 6 GB, at the 20 to 35 bytes a row measured above.
- **Originals stay.** Every copied row is compared with its original. Nothing is deleted without a separate approval that names the folder.
- **Sealed months are not copied.** They stay in the original files, and the files of the store then never mix open and sealed months.
  Most of Market Predictor's 1-minute rows are inside its sealed period, so far fewer than 81 million will be copied now.
- **Two sources for the same candle:** both are compared, differences are listed, and the row says which source it came from.
- Prepared copies that belong to one backtest (`backtest\normalized`, `V:\tf`) are not sources. They can be made again.

### Order

| Step | What changes | Check before the next step |
|---|---|---|
| A | Candle service collects: opening a stock group such as `volatile` registers its stocks. It loads 45 days of 1-minute history, then reads new minutes once a minute, all day. Daily candles for all stocks in the evening. Indicators are calculated with TradingFlow's `IndicatorEngine` after each finished candle | One trading day without missing minutes; memory; no refused requests |
| B | The copy above | Every copied row equals its original |
| C | TradingFlow reads it: charts, desk, earnings, nightly prices, then backtests and experiments | Same values on both paths. One backtest on a period the user chooses gives the same trades |
| D | Market Predictor reads it: training files, nightly prices, live candles | Five nights with identical prices; same training inputs |
| E | News: the site and Market Predictor read the news service (steps 2 to 4 of the news design) | The two-day comparison that is running; five nights with the same articles |
| F | Live trading prices, last | Step 5 above |

While paper trading is on, the site keeps the one live Alpaca connection and the service asks once a minute, so its candles arrive
up to a minute later. Trading decisions do not use them: live prices stay directly with Alpaca (user, 30 December 2026; step F is dropped).

## Step A as built

**When a stock is collected** (the user's rule of 23 December 2026). Opening a stock group or a saved Finviz screen on the desk registers
its stocks; "All followed stocks" does the same for all groups. From then on the site compares every list with its source once a minute:

- A Finviz screen's new nightly stocks replace the old ones. A list that could not be read completely changes nothing.
- A deleted group or screen is removed. A stock that is in no list is not collected any longer. Its saved candles stay.
- Open positions of the paper account are a list of their own, `held`, read every five minutes and never refused for size. A bought stock is
  therefore collected until it is sold. While the account cannot be read, stocks are only added and none is taken off any list.
- A stock that comes back is read from where it stopped, and the days it missed get a file of their own.

The site does this only with the setting `CandleService:CollectOpenedGroups`, which the installed site's start script sets. Tests and other
copies of the site never change the lists.

**What is collected**

| | How |
|---|---|
| New stock | 45 days of one-minute candles, one stock at a time, waiting while 88% of the computer's memory is in use |
| During the day | Three seconds after each minute from 04:00 to 20:00 New York time (17:00 on half days), 100 stocks a request. The last five minutes are read again for corrections |
| 5 minutes after that | The whole day is read again; then `1m\day\2026\2026-12-23.parquet` is written with every row, corrections included |
| Daily | 30 minutes after the close for about 13,000 stocks, with the three days before; what changed there goes into the new day's file |
| Indicators | `IndicatorEngine` for 1m, 5m, 15m, 1h and 1d after each finished candle, on prices adjusted for splits and dividends. A correction reaches the longer lengths within five minutes |

**Differences from the plan**

- The journal is one SQLite file, `journal\minutes.db`, not text files, so candles and "read until" are stored together or not at all. It also
  holds the lists of stocks. Rows are only added.
- `AlpacaMarketDataProvider` was not changed, because backtests depend on it. A small new reader, `AlpacaBarReader`, keeps the average price, number of
  trades and received time. The old provider only reads the exchange calendar here.
- "All listed stocks" means every stock with a daily candle since the start of last year, plus all registered ones. A company that lists its shares
  later is missing until someone registers it. A complete list would need one more read-only request to Alpaca's trading address each day.
- Minute prices for indicators are adjusted with the factor between the raw and the adjusted daily close, so they can differ from Alpaca's own by
  about 0.01%. Daily indicators use Alpaca's adjusted prices directly.
- Splits and dividends are not stored yet (`actions\`); they come with the adjusted prices of step B or C.
- The year files are not written yet; the first ones are due after the end of 2026.
- The security id is empty in collected files; step B fills the gap when files are combined.

**Limits.** With 103 stocks a trial used 220 to 290 MB, and a full round of indicators took about 5 seconds before the opening. Rounds get longer
with more stocks; a slow round skips to the newest candle. With several hundred stocks memory can pass the 400 MB target; the health page shows
memory, round time and late stocks. The Alpaca account allows 10,000 requests a minute (read from its answer on 23 December 2026). If Alpaca ever answers
"too many requests", this service waits 55 seconds, because paper trading uses the same keys. In the first 18 minutes measured, every candle was there three
seconds after its minute; the busy hours after the opening are still to be measured.

**Reviews.** Two independent reviewers read the code: one for robustness (6 findings that had to be fixed), one against this plan (4). Among them: daily
files written before all stocks were known, indicators skipping a minute, one odd number stopping all stocks, a refused list stopping the others, and a
bought stock dropping out while the account cannot be read. All were fixed. The first reviewer read the fixes, found
nothing that had to be fixed and 6 smaller points; 5 are fixed since, which no reviewer has read. Left: memory with up to 1,000 stocks.

**Installed** on 23 December 2026 at 13:39 (Berlin). The two held stocks were registered by themselves. The check over one full trading day is still open.

## Checks

Small, focused tests: received time is never moved back; a correction keeps the first row; the same dataset id gives the same
bytes; restart continues without loss or duplicates; each gap reason; half days and clock changes; adjusted prices around a split
and a dividend; sealed periods refused for each reader; two owners can never both connect; late data blocks new entries
in both paper engines. Each reader's format is tested in C# and Python against one sample file.
Two independent reviews per step: one against this plan, one for code and design.

## Limits

- One collector for two apps means one failure affects both. Restart, refill and the block on new positions reduce the harm.
- Refilled candles show what Alpaca says later, not what we would have seen live.
- `available_at_utc` for old data is an estimate. No true received times exist for it.

## Decisions for you

1. **Approve this design, starting with step 1**, which only reads existing files.
2. **Stocks with one-minute candles.** Recommended: the roughly 300 TradingFlow already streams, plus any list Market Predictor
   registers. All 12,000 stocks would need about 40 times the space.
3. **Sealed months.** Recommended: let Market Predictor alone read January to 28 May 2024, because it already trained on them, and
   record that exception; and allow the live-use exception described above. Everything else stays refused.
4. **When a daily candle is known in Market Predictor.** Recommended: 15 minutes after the real close, for training and
   nightly scoring. Its saved models were built with the 15 minutes; the nightly job runs hours later, so its choice of candles should not change.
