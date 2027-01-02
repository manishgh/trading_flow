# TradingFlow handoff

The one standing handoff for TradingFlow work. Update it after every verified step, with measured state only:
what changed, what is true on disk now, what is running, and the exact next action. Never record unrun tests or
unverified results as done. Dated handoff and review notes are not kept; the longer history of this file is in git.

**Last updated:** 2 January 2027, 18:15 Europe/Berlin.

## Current state

**Catalyst beside the Minervini and O'Neil signals** (user, 2 January 2027): a selected stock of these two lists shows its last earnings against the estimate and up to three good headlines with age and link, above the rules. Information only; no signal, record or order reads it. Setting `showsCatalyst` in `configs/desk-groups.json`; design in [signals-first-design.md](signals-first-design.md). The headline rules for good news were not checked by hand yet, and the desk says so. Two independent reviews, all six findings worked in.

**Original provider pages for Market Predictor** (Codex's code, reviewed and committed by Claude on the user's order, 2 January 2027): both services answer `POST /v1/market-data`; library `src/TradingFlow.MarketData`, described in [news-service-design.md](news-service-design.md). Changed in the review: TradingFlow may read too, split-only and dividend-only prices are passed on, the public FRED file gets the asked days and is read with TradingFlow's own FRED reader, and Cboe's redirect is followed (both gave no data at the first real request). Installed: news service 18:09 (11 kinds of pages asked once for real; Finviz screens and FINRA short interest not), site 18:05, copies from before `bin-before-catalyst-20270102` and `news-service-bin-before-catalyst-20270102`. Candle service installed on the user's order at 18:11 (copy from before: `candle-service-bin-before-market-data-20270102`); candle, quote, trade and option pages answered one real request each and all 11 file sources are ready. `candle-service-bin-staged-20270102-1746` is Codex's unused older copy. Next action: Codex connects Market Predictor to the new request. 882 C# tests of both changes and 7 browser tests pass.

**Alpaca news with the full article text** (user, 2 January 2027): the requests for single stocks (backtests, paper runs, strategy checks on the Desk) use `include_content=true` too; the news service already did. The news score now reads the article text without HTML, as far as FinBERT accepts it. Only the 21-EMA trend pullback 3.1.0 decides by this score (it sells on very bad news), so a new backtest of it can differ from the published one. 236 news tests pass; two short reviews, findings worked in. FinBERT needs at most 1.5 seconds for four long articles at once; the limit is 3. Copy of the site from before: `bin-before-full-news-text-20270102`.

**No fixed test period in TradingFlow any more** (user, 30 December): the signal study, the price-turn study, the screen builder and the stock preview take every period the user chooses, and the chart marks cover the last two years instead of starting on 1 November 2025. A backtest that is registered with its own held-back period still keeps that period itself. Two independent reviews, their findings worked in; 193 tests of the changed parts pass. Installed at 23:45 Berlin; copy from before: `bin-before-free-test-periods-20261230`. The two-year marks were not opened on the site yet, because the check had no sign-in.

**The candle and news services block nothing any more** (user, 30 December). Both were installed at 23:20 Berlin; copies from before: `candle-service-bin-before-no-blocks-20261230`, `news-service-bin-before-no-blocks-20261230`. 273 tests of both services pass; two independent reviews, all findings worked in. After the installation the candle service goes through about 8,900 older files of Market Predictor that the old rule kept back; until it is done it answers file requests with "still going through these files". The live candles and the news are not affected. No real 410-day request was made (user: a short check is enough).

- **Branch `main`.** Everything is committed and pushed to GitHub (30 December, user order). The 43 old program copies in the site folder were deleted the same day (user order, 2.4 GB); one earlier copy of the site and of each service remains.
- **Site** `http://127.0.0.1:10088`, **news service** `10090`, **candle service** `10091`. Site installed on 30 December at 19:50 Berlin with the removal of the strategies (copy from before: `bin-before-strategy-removal-20261230`); news service and candle service at 23:20 the same day.
- **Paper trading is on, real-money trading is off** (user, 23 December).
- **Automatic orders:** only Market Predictor's picks are bought automatically on paper, as a test. TradingFlow's own strategies give signals on the Desk and place no orders. Do not start a paper run of one.
- **Alpaca is always right.** What it no longer holds, the user has closed; no step waits for a confirmation of that.
- **Held on paper** (read on 29 December): ABNB 15 shares (stop 171.23) and BDX 13 shares (stop 196.59).
- **Backtests are off** until the user allows them again. Tests run one small group at a time, because memory is short.
- **The candle and news services block nothing** (user, 30 December). A backtest or training run chooses its own days.
- **Who does what:** Claude writes TradingFlow and the two services, Codex writes Market Predictor, research and reviews go to other agents.
- **Data** is on `V:\trading_flow\data`; a second site on the same database (port 5088) must not be started.

## Strategies

The user keeps, for signals: calm breakout, parabolic short, Bollinger long and short, Minervini, O'Neil, rubber band and 21-EMA (daily), and opening range for QQQ and TQQQ (intraday).
All other strategies were removed on 30 December from settings, code and tests ("Start removing").

- **Removed:** Connors RSI-2, snapback, the fund strategies, deciding in the last trading hour, news opening range, VWAP breakdown after news, the recovery (drawdown) rule and the frozen news files, which only
  removed strategies could read, with their choice in the backtest form and the phone.
- **Kept on purpose:** unused fields that belong to a strategy's checksum; two always empty fields in saved plans and requests (`EvidenceSummary`, `DecisionContextEvidence`), because these are compared by checksum;
  the readers of published results; the company news assessments of the news page.
- The checksums of the kept strategies did not change (`KeptStrategyIdentityTests`).
- **Tests of the shared engine** use neutral strategies in `src/TradingFlow.Tests/Fixtures/TestStrategies/`.
- **Tests on 30 December:** complete C# suite, one group after another: 5,098 passed, 6 skipped, 0 failed. After the repairs of the reviews 674 affected tests and then 108 passed (one test needed its own sample file). Browser tests: 221 of 224 passed; the other three expected the Research menu without "After bad news", were corrected and pass.
- **Reviews:** trading rules and code, two rounds each. No rule for signals, size, orders or exits of a kept strategy changed. Repaired: settings and saved plans that name the removed news files are now refused at every start and can still be read; two lost tests are back (free capacity of the account, missing calendar days); leftovers deleted.
  The last repair (profiles chosen on the site) was tested but not reviewed again.
- **Checked after the installation:** site ready, no account difference, news and candles arrive. Eight old published results open with the installed code, among them removed strategies.

Results of the runs of 2026, and the rule for choosing between the Minervini and O'Neil versions: [research/backtests-2026.md](research/backtests-2026.md).

## What was built since 21 December, and where it is described

| Part | Description |
|---|---|
| Signals on the Desk, opening range, calm breakout and parabolic short | [signals-first-design.md](signals-first-design.md) |
| Calm breakout and parabolic short 1.1.0 | [parabolic-short-and-calm-breakout-plan.md](parabolic-short-and-calm-breakout-plan.md) |
| News service, bad-news flag, one shared news store | [news-service-design.md](news-service-design.md) |
| Candle service and shared candle store | [candle-service-design.md](candle-service-design.md) |
| Read-only addresses for Market Predictor | [market-predictor-read-interface/README.md](market-predictor-read-interface/README.md) |
| Plan shared with Codex, stages 1 to 7 | [integrated-plan.md](integrated-plan.md) |
| Desk, charts, alerts, lists for the user | [user-guide.md](user-guide.md) |
| Files of each part | [code-map.md](code-map.md) |

## How the parts behave

**Desk**
- When bid and ask are more than 1% apart, or one is missing, the Desk shows Alpaca's last trade with its New York time. Orders, the ticket and the automatic buyer do not use this price.
- Finviz lists are read once, at 22:30 Berlin. Nothing is read from Finviz screens during the day.
- The nightly signal check runs at 06:05 Berlin. The VIX comes from FRED; days it lacks come from Cboe.
- Alerts about held stocks: price turns against the position, with or without bad news, separate for long and short. Serious news is checked in the article text.
- Prices after bad news are saved for one hour, one day and five days (Research > After bad news).

**Automatic buyer**
- Buys only when the list carries the approved model's checksum, the list and all sell checks are complete, and no account difference is open. An unknown answer never means "keep and buy more".
- An open account difference closes by itself as soon as a new comparison with Alpaca shows none.
- The S&P 500 part buys nothing (`AllowNewEntries` false).

**Services**
- Both serve TradingFlow and Market Predictor. They answer reading requests of both; no stream and no period is kept back.
- A stock is collected while a stock group, a saved Finviz list, a registration or a holding needs it.

## Off or missing, waiting for the user

- **Phone messages:** no topic is set (`PhoneAlerts:Topic` in `appsettings.local.json`).
- **Measurement of the alerts** (`research-price-turn-study`): the user chooses the period and the stocks. It needs about seven months of prices before its first day.
- **Good news and four kinds of bad news** stay hidden until 100 examples of each were checked by hand and at least 90 were right.
- **Selling on bad news** by the automatic buyer: only after the prices after bad news were measured, a test on a period the user chooses, and the user's approval.
- **Bad-news rules:** the next 31 new guidance-cut flags should be read by hand; under the newest rules only 69 examples were checked, 62 of them right.
- **Backtest queue** (`.tmp/audit-2026/queue.sh`): stopped. Still owed: parabolic short 1.0.0 and calm breakout 1.0.0 for 2026 without the stop on the entry day, the repeat of Minervini, and 26 runs of the outside audit.

## Known faults and limits

- **No S&P 500 list for the buyer:** Market Predictor's address answers only for the mid-cap list, so the S&P 500 entries of the Desk stay empty.
- **After a stock split** the saved level of an open price alert is out of date, and the site's loaded candles can mix old and new prices until it restarts.
- **Saved signals** still store the middle between bid and ask.
- **Nine backtests started on the site in November** have no full result file any more: `backtest/results/.durable-attempts` is empty since 6 December. Who emptied it is not known. Results of runs from the command line are in `V:/tf/r/research-starts`.
- **The site stops itself** when its database is locked for about half a minute. Cause of the lock not found.
- **The table of account comparisons** grows by about 5,000 rows a day, and one finished preparation of 13 November holds 73 MB. Deleting needs the user's approval.
- **Buyer:** a buy that is only partly filled has no stop until its remainder ends. A held stock that leaves the mid-cap list, or has no short-interest data, holds up all buying until it is back or sold. Parked SPY has no stop.
- **Order preparation on paper** checks the fill limits of Minervini and O'Neil against the latest price before the order, not against the fill. This must be fixed before one of them may trade.
- **Unproved without a real order:** how Alpaca lists a stop that was moved twice.
- **Next-day stop orders** (calm breakout, parabolic short) exist in the daily backtest only; paper and live trading refuse them.
- **View "Before the open":** a stock that no list collects shows no volume.
- **Provider answers of 30 December, 07:10,** used to compare chart marks with backtests, were deleted by mistake; candles can be downloaded again, the receipts cannot. No result is affected.
- **The phone app** installed on the phone needs a new build to show the page "Candles and news".
- `docs/operating-boundaries.md` still describes the removed same-day backtests and the PaperExperiment program; new wording needs the user's approval.
- Finviz screen "parabolic short" of 1.0.0 stays saved until the user deletes it.

## Next actions, in order

1. Older folders in `.tmp` belong to earlier sessions and hold database copies and run inputs; they stay until the user decides. `run-2026` and `audit-2026` there stay for the owed backtests.
2. After 22:30 Berlin: check that all evening lists are saved, among them the new ones for O'Neil, rubber band, 21-EMA and parabolic short 1.1.0, and that both services follow their stocks.
3. When the user allows backtests again: the owed runs above, one at a time with `worker_count: 1`, then the monthly tables.
4. Codex: moves Market Predictor to the read-only addresses and counts three clean nights; the count is at zero.
5. Shared candle store, steps B to D ([candle-service-design.md](candle-service-design.md)).
