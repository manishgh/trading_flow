# One plan for Trading Flow, Market Predictor and the shared services

**State:** in work since 29 December 2026. You started Astra's execution plan that day; it approves this plan's order for Trading Flow and adds research work for Codex. Before that the plan had two independent
reviews and Astra's review. It joins [signals-first-design.md](signals-first-design.md), [news-service-design.md](news-service-design.md) and [candle-service-design.md](candle-service-design.md)
(all approved) and Market Predictor's own handoff. The details stay in those documents; this one says what comes first, who does it and when we stop. Points marked **Decision** still wait for you.

## Goal

1. **You decide with better information.** The desk shows few stocks, with news, price, volume and the rules of tested strategies, one hour before the open.
2. **Market Predictor's list is tested on paper without you.** It is bought automatically; nothing else is. By its own rule no advantage was found after its experiments. Buying goes on
   only to test orders, stops and sales, because you decided so.
3. **We learn from new days.** The old years have been used too often: 99 results for 28 strategy names, and none passed.

## Who does what

| Part | Job | Never does |
|---|---|---|
| News service | Collects all news once, scores it, marks bad news | Orders |
| Candle service | Collects candles once, calculates indicators, later holds the one common candle storage | Orders |
| Market Predictor | Ranks mid-caps each night; gives the expected price range of a stock | Orders, stops |
| Trading Flow | Desk, charts, signals, all orders and all stops | Train models |

Stops lie at Alpaca. They stay active when Market Predictor, a service or the PC is off, but then nobody repairs a missing stop. They work only in regular trading hours, and after a jump in price they can sell below
the stop price.

**One writer per project (user, 29 December 2026).** Codex (Astra) does all work in Market Predictor: code, models, simulator and research. Claude writes Trading Flow and the news and candle services, and
only reads Market Predictor. Neither changes the other's project, its tasks or its programs. A change to a shared interface is described first by the side that supplies it and tested by the side that reads it.
Two agents that wrote none of it review each step. You choose test periods, approve designs and decide on money. Astra's execution plan of 29 December, which you told Claude to start, sets the packages for both sides.

## Correction of my own suggestion of 29 December

I suggested three tests: buying at noon, trading less often, and 5, 10 or 15 stocks. Market Predictor's handoff changes that:

- **Noon was already tested.** It was better than the open for three of three strategies, and still nothing passed. A repeat teaches nothing.
- **Its own limit of eight experiments is already exceeded: twelve were run.** Two more on the same years would break the rule that protects us from a lucky result. Those tests move to new days (research order below).

## Where the parts do not fit today

| # | Observed | Why it matters | Proposal |
|---|---|---|---|
| 1 | **All automatic buys are blocked** since 23 December until you confirm the account differences on the site. The difference is explained: 15 stop orders of stocks sold earlier, and BDX and ABNB, which the check did not yet assign to the buyer. Every comparison since has been clean, the last at 17:24 on 29 December, and both stocks have a stop for all their shares | The mid-cap part holds no stock; there is no paper test yet | Stage 1 first, then you confirm: Operations, "Check account differences" |
| 2 | The buyer does not follow the tested rules. Tested: 50,000 dollars, 15 stocks, chosen anew every 21 trading days, unused money in SPY, a model refitted every quarter. Buyer: 30,000 dollars, 10 stocks, checked every day, unused money in cash, a model frozen on 14 December | Its profit or loss cannot confirm or refute the tests | Treat it as a test of orders, not of profit. Profit is judged from the saved nightly lists (research order) |
| 3 | The buyer starts at 09:45 New York time. The spread costs about 0.20% per order then and 0.08% at noon. But the price also moves while waiting, and the same setting would hold back all sales by rule until noon | The spread alone does not show that waiting pays | Stay at 09:45. Codex compares both times for the same planned buys on new days, with stored quotes. A later start would get its own setting, so that sales do not wait |
| 4 | Without a new nightly list the buyer leaves before its sale rules. The missed night of 24 December left 28 December without them | Stocks are then protected by their stops only | Stage 1: a message on the desk, "no list last night: no buying and no selling by rule, stops are active". Whether to sell without a new list is decided in stage 5 |
| 5 | If a list exists, but the check of the held stocks fails, belongs to another night or lacks a stock, the buyer reads that as "nothing to sell". It gives up a sale it had prepared, and goes on buying | Unknown is treated as good | Stage 1: "unknown" is shown on the desk, a prepared sale is kept until shares and orders at Alpaca are compared, and nothing new is bought |
| 6 | The buyer still asks for the S&P 500 list, which Market Predictor no longer offers. BDX and ABNB belong to that part | An error on every check; these two are sold only by their stops or by you | Stage 1: a new setting "no buying" for that part. Switching the part off would cause a new account difference and block all buys. It is removed once both stocks are sold |
| 7 | The buyer's setting "keep until rank 25" is never read. The real rule is rank 50 and comes from Market Predictor | It looks like a rule but is none | Stage 1: remove the setting |
| 8 | Market Predictor's prediction for any stock cannot tell direction: 0.503 for beating SPY and 0.509 for earnings, where 0.5 is a coin toss. Its price range is useful (76% of cases inside the 80% range), but too narrow in wild markets (67% to 70% in 2020 and 2026). The size of the earnings move is a little better than the past average | A direction on the desk would look like advice | Stage 2: show range and size of the earnings move with this note; show no direction |
| 9 | Three jobs meet in the evening: Trading Flow loads new stocks from 22:31, Market Predictor scores at 22:45 and collects at 23:00. Market Predictor stops when the PC's memory is 90% full, that is 1.6 GB free; today it was 2.6 to 5 GB | A full PC could cost a night | Measure tonight. No restart, build or test from 22:00 until the night is finished. If memory gets tight, Trading Flow loads later |
| 10 | Both programs download news and candles themselves | Double work, and two answers to one question | Stage 4 |

## Order of work

A stage starts when the check of the stage before is done, unless the text says otherwise. No dates, because the checks decide.

| Stage | Content | Who | Done when |
|---|---|---|---|
| 0 | **Let it run.** Tonight's lists arrive and load. Market Predictor needs three clean nights in a row, and the count is at zero: on 22 December 10 groups of price candles failed, on 23 December one company's SEC numbers were still missing, 24 December has no list, and on 28 December the general outlook had to be saved by hand (Astra's finding; the first three checked in the saved files). Earliest: 29, 30 and 31 December. Until then nobody changes its nightly program. The PC must stay plugged in | Claude checks | Three nights saved, all listed stocks loaded, memory below 90% |
| 1 | **Repair the joins** (built 29 December, state in the handoff): points 4 to 7, and a check that both programs still agree on their shared sample answers. Buys stay blocked during this work | Claude | Tests for: no list, old list, list for another day, failed or incomplete check of held stocks, S&P 500 part without buying. Existing tests already cover a restart during a sale, a stop that fills while it is cancelled, and a refused sale; they run again. Then you confirm the account differences, and one trading day on paper follows |
| 2 | **"Before the open" view** (signals design, step 2), with point 8. The old desk browser tests are repaired here | Claude | Five mornings compared with the news and prices themselves |
| 3 | **Signals of the two swing strategies** as rules in words and marks in the chart (step 3), and the **signal record** (below) | Claude | Marks equal the signals of a backtest over the same days |
| 4 | **One source of data.** News first: Market Predictor reads the news service (news step 4). Then one full trading day of candles without a gap, then the common candle storage (candle steps B to D). Its nightly program changes, so its count of three nights starts again | Claude: services. Codex: Market Predictor's reader and the comparison | Five nights with the same articles, prices, scores and sale marks, using only what had arrived at the time of the decision; every difference explained. Tests: a restart, a repeated message, a corrected article, a gap. The old way stays ready until then |
| 5 | **Selling on bad news** (news step 6): measure, test, then your decision. The buyer already sells on Market Predictor's nightly bad-news mark; the decision is whether to keep, replace or extend that rule. The three versions: no sale on news; the buyer's present nightly rule; the new rule (serious news, then a falling price), sold at the first price after both are known. This replaces the FinBERT version in the news design | Codex tests, Claude builds | Three versions on the same buys, month by month, on a period you choose, with avoided losses, missed recoveries and costs. The smallest number of news events is fixed before; with fewer the answer is "not proven" |
| 6 | **Intraday signals** (step 4): opening range 1.2.0 on QQQ and TQQQ only. The strategy file was retired on 21 November; it needs a new entry in the strategy list, a "signals only" mark and a line in `operating-boundaries.md` | Claude | As stage 3 |
| 7 | **Two later setups** of the user: parabolic short and calm breakout long, each with its own evening Finviz screen. Signals built on 30 December 2026; the backtest of 2026 runs since the same day (handoff). Specification and what our check found: [parabolic-short-and-calm-breakout-plan.md](parabolic-short-and-calm-breakout-plan.md) | Claude | Signals and the three parts for a backtest: done. Results of 2026: handoff |

Stages 1 and 2 do not touch Market Predictor's program, so they can start now. The research order runs beside stages 2 to 6. Candle step F, live trading prices, was dropped by the user on 30 December 2026: they stay directly with Alpaca.

## Signal record

Every signal is saved when it appears, so that we can later see which signals helped.

- **Saved at once and never changed:** strategy and version, stock, list, time, price, entry, stop, target, important news, Market Predictor's rank, price of SPY.
- **Saved separately later:** the price after 1, 5 and 21 trading days, and whether stop or target came first.
- **Also saved:** stocks the automatic buyer skipped, with the reason, and days without data. Otherwise only the good cases remain visible.
- **Nothing is entered for past days.**
- **Shown** per strategy version and month, never added together over strategies.
- **Storage:** the operator database already has an empty signal table (`WishlistSignals`). It has no strategy version, entry, stop or outcome. The design of stage 3 decides whether to extend it or
  add one table. No order reads it.

## Research order for Codex

1. **Repair the simulator.** Two filters use later knowledge: one applies a whole 21-day block to earlier days, the other drops companies whose prices stop soon after they left the S&P 500.
   Fiserv's prices are stored under Expro. Each comparison has 10 to 18 company exits without a documented payout, added over all 21 start days. The account can go slightly below zero; the largest case found is 163
   dollars, too small to change a conclusion. Test: changing later prices must not change earlier choices.
2. **Repeat the stored results once with the repaired simulator.** Same strategies, same settings, nothing chosen from it. If a number changes, both numbers are written down.
3. **Compare on new days only.** Each night already saves the score, the sale marks, the market-stress mark and the usual price range of all mid-caps (485 on 28 December). No order and no change to the night is
   needed. Noon prices, volumes, spreads and payouts are collected afterwards. These rules are fixed before the first result:
   - **Four versions** with 50,000 dollars each: 15 stocks at one fifteenth each, about 3,333 dollars (the tested rule); 10 at 4,000; 5 at 8,000;
     and 15 stocks kept until rank 100 instead of 50. With 10 and with 5 stocks 10,000 dollars go into SPY, so both hold 80% in stocks. The simulator allows 8% per stock; the version with 5 needs its own limit of 16%.
     A 20% fall of one of the 5 stocks costs about 3.2% of the account.
   - **New choice every 21 trading days.** Money from a stock sold earlier stays in SPY until then.
   - **Only the first version decides.** The other three are information, because the best of four is often just lucky.
   - **Orders:** at noon, 1 dollar plus half the spread and the price effect of the order size, each shown separately. Buys are at least 3,000 dollars; sales have no minimum. In each minute
     from 12:00 to 12:05 at most 5% of the traded volume is bought, at that minute's price. The rest stays in SPY.
   - **Stops:** the tested rule compares yesterday's close with the stop and sells the next day; the real stop at Alpaca sells during the day. The first rule decides, the second is shown beside it from one-minute prices.
   - **Noon against 09:45** is measured beside it for the same planned buys, including those not filled.
   - **Start:** the first saved night after your approval. 22, 23 and 28 December do not count. All 21 possible start days are shown; they overlap and are one history, not 21.
   - **Missed night:** the account keeps its stocks, its stops go on, and it chooses on the next saved night. Every missed night is listed.
   - **Model:** this tests the model frozen on 14 December. If the model or the nightly rules change, the count starts again. Stage 4 does not restart it if old and new data gave the same scores on its five comparison nights.
   - The four versions are entered in the list of all tried variants before the first result.
4. **New models (changed on 29 December by the execution plan).** Codex now also prepares models for mid-caps, S&P 500 companies and earnings, and a weekly choice of five stocks. This runs beside the stages and
   changes nothing in the nightly run or in the buyer. Each study fixes its main candidate, periods and limits before the first result, counts every attempt, and keeps the existing judge. You choose the periods.
   My caution stays: twelve attempts were already made on the same years, so a good result there proves little until new days confirm it.

**What new days can and cannot show.** One stock choice runs 21 trading days: a month gives about one result, a year twelve. That finds errors and bad costs. Not even a year proves a profit.

**When we stop (Decision).** You set one date before the first result, at least three months after the start, because the program needs about 63 trading days for all start days. On that date we look once, without an extension. The first version must beat
SPY after costs in the middle result and on 14 of 21 start days, and its worst loss must not be larger than SPY's, compared start day by start day and then the middle taken. If data are missing, the answer is
"not decided", which does not count as passed. Failed or not decided: automatic buying ends, stops stay, and Market Predictor stays a tag on the desk.
The loss condition is strict: from May 2024 to July 2026 the live model would have failed it, 28% against 19%. Passing only lets the paper test go on. It does not replace Market Predictor's own harder check, and real money stays off.

## Not part of this plan

New message systems between programs, buying S&P 500 or earnings lists, automatic orders of Trading Flow's own strategies, real money.

Only as written studies ([written on 29 December](service-and-real-money-studies.md)), without switching anything on: one common program for news and candles compared with the two present services; live trading prices from the candle service (candle step F); what would have to be
proved before real money could be discussed.

## Astra's review: taken and not taken

Taken: repair first and confirm afterwards; "unknown" is not "hold"; sales do not wait for a later buying time; noon and 09:45 compared for the same buys; dollar amounts per version; 5% of the volume as it arrives; the
buyer's present rule as the comparison for news sales; skipped stocks are recorded; missing data never count as passed; the honest sentence about stops.

Not taken:

- **Both collectors in one program with one stream.** You approved two separate services, and they run. One program would let one fault stop news and candles together.
- **A new message format with all fields for both services.** The news store already has number, version, publication, provider, received, scored and flagged times and its gaps. Only a field that a reader lacks is added in stage 4.
Taken later, with the execution plan of 29 December: training for three groups of stocks and the weekly choice of five stocks, both by Codex (research order, point 4).

## Decisions

1. Decided: the plan and its order. You confirm the account differences only after stage 1.
2. Decided: the signal record.
3. Decided: Codex changes Market Predictor's code, also in stage 4; Claude supplies the data and the tests of the service side.
4. The date and the rule for ending the comparison on new days. Needed before its first result, not before stage 1.
5. Decided on 29 December: the buyer buys only from lists of the approved model package of 14 December, recognised by its checksum. This replaces the mark `bundle_scorer_parity`, which Market Predictor removed on 23 December
   and which was always "true". A new model needs your approval first; until then nothing is bought, while sales and stops go on.
