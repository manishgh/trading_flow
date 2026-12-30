# Three written studies: one or two data services, live prices, real money

Written on 29 December 2026 for "Only as written studies" in [integrated-plan.md](integrated-plan.md). Nothing described here is switched on, and nothing here allows an order.

## 1. One common program for news and candles, or two?

**Recommendation: keep two programs.** One program saves little here, and one fault would then stop both feeds.

Measured on 29 December, about 22:07 Berlin, with 179 stocks collected, 81 minutes after both had started:

| | News service | Candle service |
|---|---|---|
| Memory in use | 60 to 106 MB | 179 to 196 MB |
| Processor time since the start | 34 seconds | 4,873 seconds, almost one full core all the time |
| Reads from the drive | not measured | 6.7 MB per second |
| Connection to Alpaca | one news stream | requests, about once a minute |

- **What one program would save:** one .NET runtime, an estimated 40 to 60 MB. The computer has 15.7 GB; this does not decide anything for Codex's training.
- **What it would cost:** the candle service's work would delay news in the same process, a crash or an update would stop both, and an update of one feed would restart the other. News is the feed that will later matter for held stocks.
- **What both already share:** the way files are finished, the pipe protection and the message format. Reading both through one pipe would save the apps one connection; that is a convenience and needs no common program.
- **Not tested:** the plan asks to replay one day's saved traffic at its busiest rate into both variants, to stop one collector, to pause one reader, and to compare delays. The combined variant does not exist, and building it only for this
  comparison is work without a visible use. If you still want the proof: about 1 common start program and a replay tool, on separate data folders.

**A finding that is worth more than merging.** The candle service calculates all indicators of a stock again for every new minute, each time from 45 days of minutes read from the drive. With the few stocks at the start this was small; with 179 stocks
it takes about one processor core from before the open until 02:00 Berlin. Proposal, not built: calculate the one-minute indicators only for stocks that an app asked for in the last minutes, and all others every five minutes. The values stay the same,
only their age changes. This changes what the approved candle design promises ("indicators are kept calculated"), so it needs your yes.

## 2. Live prices from the candle service (candle step F)

**Dropped by the user on 30 December 2026: live prices and orders stay directly with Alpaca, which the user subscribes to.** The text below is kept only as the study.

**Recommendation of 29 December: not yet.** The steps before it are not done: the apps do not read the service's candles yet, and no full trading day without a gap has been proved.

**Who uses live prices today.** All of them ask Alpaca directly:

| User | What for | Would step F change it? |
|---|---|---|
| `AlpacaMarketStateStreamService` | Alpaca's one live price connection, protected by `MarketStreamLease` | Yes, this is the connection that would move |
| `CohortPaperExecutionEngine` through `AlpacaCohortPaperBroker` | bid and ask before each buy of the automatic paper buyer | No: it should keep asking the broker directly |
| `ManualOrderTicketService`, `DeskTicketPlanService` | bid and ask of an order you prepare | No, same reason |
| `DeskReadService`, `AlpacaQuoteService`, `StockChartHub` | prices on the desk and in charts | Later, from the service |
| Stop protection and order updates | the broker's own messages | Never |

**Limits to fix before the first comparison (proposal):** a quote older than 5 seconds during the session is not used for an order; every finished minute must equal Alpaca's own later answer or be explained; a gap in the feed of more than 60 seconds blocks new
buys; the service adds at most 1 second in 99 of 100 cases. The buyer's present limits for old quotes and wide spreads stay as they are.

**Order, as in the candle design:** five trading days in which TradingFlow keeps the connection and the service only asks once a minute; then five trading days in which the service holds the connection and new buys are blocked; before that a rehearsal of
the way back: stop the service's connection, confirm that the lease is free, change one setting, check stops and prices. A finished minute never proves which bid or ask an order would have met, so quotes are recorded separately.

**Unknown until measured:** how much traffic every trade and quote of about 180 stocks makes, and what that costs in memory and processor time on this computer.

## 3. What must be proved before real money can be discussed

**Answer today: no, for every strategy.** Real-money trading stays off. This list decides nothing and names no amounts; those are yours.

| Candidate | What is there | What is missing |
|---|---|---|
| Market Predictor, mid-cap | nightly picks bought on paper as a test | clean results on new days after costs. From May 2024 to July 2026 its worst loss was 28%, SPY's 19% |
| Bollinger long 1.2.0, short 1.0.0 | backtests; signals on the desk (the short since 30 December as 1.1.0, not backtested) | results on days nobody has looked at; the short side also needs real borrow costs |
| Minervini 1.0.0 | few trades in the tests | enough trades to say anything |
| Opening range 1.2.0 on QQQ and TQQQ | one test year | proof on other periods; real prices in the first minutes |

**For any of them, all of these must be true first:**

1. A result on untouched days, after realistic costs, with the rule for passing written down before.
2. At least three months of paper operation of exactly this version, with every difference between expected and real fills explained. Alpaca's paper account does not show the price effect of an order, the delay, or the place in the queue.
3. Every buy had a working stop at the broker within one minute, and every restart found the same holdings as the broker. A stop is no promise of a price: after a gap the sale happens at the next price.
4. The emergency stop was rehearsed: block new buys, cancel open orders, sell or keep holdings, and go back to the version before.
5. Somebody can be reached while the market is open, and a failed night, a missing stop or a lost connection sends a message to a phone. Today such problems stand only on the site and in its log. The phone app reports prepared lists and earnings beats, and only while it is open.
6. Written limits, chosen by you: which account, the largest loss per day and in total, the largest share per stock, the largest amount overall, and what ends the test. Limits for the loss per day, per week and since the highest account value exist in the code (`AccountLossGuard`) and block new buys.
7. For Market Predictor, from Codex: the exact model version, its largest losses, and the signs on which the model is withdrawn.

**Gap in the code that this shows today:** no message reaches the phone about a failed night, a missing stop or a lost connection (point 5). Paper trading does not need it, and it is not planned without your yes.
