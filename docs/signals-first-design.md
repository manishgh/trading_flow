# Signals first: what the desk shows, and when

**State:** approved by the user on 29 December 2026 with all its proposals. Step 1 is built and installed the same day; its evening check, with all listed stocks loaded after 22:31 Berlin, is still open. Step 2, the view before the open, is built; `handoff.md` names its state. Steps 3 and 4 follow in order.

## What the user wants

1. TradingFlow's own strategies place no automatic orders for now. They show signals, and the user decides. The function stays in the program.
2. Market Predictor's picks are still bought automatically on paper, as a test.
3. Two swing and two intraday strategies, not ten of each.
4. A list per strategy, saved once in the evening and unchanged the next day.
5. One hour before the open: which of these stocks move because of news, including news of the last days that still has an effect.

**Example:** the evening list of a strategy holds MU. At night the US allows chip makers to sell to China. At 14:30 Berlin the desk shows MU at the top: the headline and
its time, the price change since yesterday's close, the volume so far compared with normal, which rules of the strategy MU meets and which not, and Market Predictor's rank.

## A day (Berlin time; New York is six hours behind)

| Time | What happens | Exists today |
|---|---|---|
| 22:30 | One Finviz read. One saved list per strategy | Yes |
| 22:31 | Loading of candles for all listed stocks starts by itself, and news of the last 60 trading days | Partly: daily prices load by themselves; minute candles and news only after a list was opened once |
| 22:30 to 14:30 | News of listed stocks is collected, scored and marked good or bad | Yes, except the order by importance |
| From 10:00 | One-minute candles before the open, refreshed every minute | Yes, for listed stocks |
| 14:30 | The "Before the open" view is complete, one hour before the open | Yes |
| 15:30 to 22:00 | Signals of the chosen strategy on the desk and in the chart | Partly: the desk checks a strategy when asked; the chart shows no entry signal |

## The screen

**Group list, seven entries:** Market Predictor (its lists in one entry, each stock tagged with its list), `volatile`, `long`, swing 1, swing 2, intraday 1, intraday 2. The other
screens and strategies are hidden, not deleted. Held stocks stay visible in every group.

**Sorting:** volume today against normal (first choice), volume, price change, latest news, A to Z.

**"Before the open" view** of the chosen group, one row per stock:

| Column | Content |
|---|---|
| Price | Change since the last close, and volume before the open against the average of the last 20 days at the same time |
| News | The newest important headline, its time, good or bad, and "since yesterday" or "2 days old, still moving" |
| Rules | Met and missing rules of the strategy, in words, for example "above the 20-day high: yes; volume 1.5 times normal: not yet" |
| Market Predictor | Its rank and list, only as a tag |

**When old news counts as still working:** it is at most three trading days old, the price is still at least half of its first-day move away from the price before the news, and
yesterday's volume was above normal. These three limits are a first proposal and would be checked on past news before anyone relies on them.

**Order of the rows:** first stocks with important news and a price move in the same direction, then stocks near their entry, then the rest. The order is no order to buy.

**In the chart:** entry, stop and target of the strategy as lines, and a mark on the candle where the rules were met. These use the same rule code as the backtests.

**Sector news** ("chip makers may sell to China") often names no stock. First version: news that names a stock, plus the news of its sector fund (for MU the chip fund SMH). A text
model that finds the affected stocks by itself is not part of this proposal.

## Which strategies

**Swing 1: Bollinger squeeze, one entry for both directions.** Long 1.2.0 while the market rises, short 1.1.0 while it falls (since 30 December 2026; before that 1.0.0). The long and the short 1.0.0 have the most tested periods; short 1.1.0 is not backtested.

| Version | Tested period | Months with a gain / with a loss (marked to market) | Best and worst month |
|---|---|---|---|
| Long 1.2.0 | 2020 | 3 / 1, other months no trades | +1.38% / -0.82% |
| Long 1.2.0 | 2022 | 1 / 2, other months no trades | +0.08% / -0.58% |
| Long 1.2.0 | 2023 | 4 / 6, two months no trades | +4.21% / -0.95% |
| Long 1.2.0 | May to October 2026 | 4 / 2 | +2.79% / -4.06% |
| Short 1.0.0 | 2022 | 5 / 2, other months no trades | +4.81% / -0.48% |

**Swing 2: Minervini 1.0.0.** It lost little but is not proven: 9 trades in 2020 with an average of -0.02 times the risked amount, 17 trades in 2023 with +0.01, 6 trades in 2026 with
+0.70. O'Neil 1.0.0 had -0.81 (10 trades), +0.23 (12) and +0.98 (1). Minervini is proposed because its 2020 loss was much smaller. The later versions 1.1.0 and 1.2.0 of both never
finished a backtest over these periods.

**Swing 4: O'Neil 1.0.0. Swing 5: rubber band 2.0.0 and 21-EMA 3.1.0** (user, 30 December 2026: "add them"). O'Neil uses the two saved Finviz screens that already existed; Swing 5 has two new ones in
`configs/paper/strategy-finviz-screens.json`. Monthly results of rubber band and 21-EMA: [active-swing-baseline.md](research/active-swing-baseline.md). The nightly check asks for news before the checked day's end and counts it from its publication. The 21-EMA strategy uses news
only for its way out, so its signal asks for none.

**Intraday: ORB 1.2.0 as signals on QQQ and TQQQ only (result below); nothing for stocks yet.** The opening-range breakout (ORB) lost in all 12 runs of October 2026, from -0.13% to -18.74% in the month (versions 1.2.0, 2.0.0 and 2.1.0 on
four groups of stocks). The other same-day methods in the project have no good result either. The proposal: the two intraday entries first show only stocks, news and volume without entry signals. ORB
gets one of them if the 2026 test on QQQ and TQQQ, or a test on stocks with unusual opening volume, ends with a gain after costs.

**Result of the 2026 test (29 December, information only):** version 1.2.0 with its 3R target meets that condition. With 1 dollar per order and one cent spread per share it gained in 9 of 12 months on QQQ and 6 of 12
on TQQQ. February carries much of it, and it is one year, so it may show signals on QQQ and TQQQ but is not proven for automatic orders. The 10R variant and versions 2.0.0 and 2.1.0 did worse. Monthly tables are
in [handoff.md](handoff.md).

An evening list can only hold stocks that usually move a lot. Which of them are busy today is known at 15:35 Berlin, after the first five minutes, so the intraday entries would be sorted
again at that time by our own candles, not by another Finviz read.

## Market Predictor

- The evening lists are sent to it, and its answer appears as a tag. Today it ranks only its own stock lists; for other stocks the tag says "not rated". Rating them needs a change in
  Market Predictor.
- Its automatic paper buyer goes on. **Only the mid-cap list can be bought today** (30,000 dollars, at most 10 stocks). Since its change of 23 December, Market Predictor no longer
  offers the S&P 500 list and the earnings list over the address the site reads; the site gets an error for them. The 20,000 dollars set aside for S&P 500 stay unused. Its S&P 500 picks still
  arrive as labels on the desk.
- Proposal: the group list's Market Predictor entry shows the mid-cap list and the stocks with an S&P 500 label; the buyer keeps the mid-cap list only.

## What is reused and what is new

Reused: the evening Finviz save, `NightlyPriceLoader`, the news and candle services, `StockListSender`, the desk's strategy check, the shared rule code, the news marks.
New: collecting starts with the saved list instead of the first opening; the short group list and the volume sorting; the view before the open; signal marks in the chart; one intraday
check during the day.

| Step | Content | Checked by |
|---|---|---|
| 1 | Short group list, sorting by volume, loading starts at 22:31 | Browser tests; one evening with all listed stocks loaded |
| 2 | View before the open with news, price, volume and the Market Predictor tag | Five mornings compared with the news and prices themselves |
| 3 | Rules in words and signal marks for the two swing strategies | Marks equal the signals of a backtest over the same days |
| 4 | The same for the intraday strategies | The same, and only for a strategy that has passed its backtest |

### Step 3 as built (29 December 2026)

- **Settings only.** Each swing screen in `configs/desk-groups.json` names its strategy, for example `"strategy": "technical.minervini-vcp@1.0.0"`. Another strategy of the catalogue on
  another evening Finviz list needs one line there and no code.
- **When.** The stocks of the evening lists are checked once, five minutes after midnight in New York (06:05 Berlin), when the day's candle is final. Stocks with a missing fact are asked again every
  30 minutes until the open and every ten minutes until two hours after it. Then the day is closed with notes: stocks without data, signals seen too late, a list that was not saved, days on which the site was off.
- **The VIX close comes too late.** All three strategies need the VIX close of the finished day. FRED, the only source in the code, published the close of 28 December on 29 December at 09:38 New York, eight minutes after the
  open. Until then a stock whose other rules are all met shows `Maybe long` or `Maybe short` with its entry, stop and target; it becomes a signal after the open and is then noted, not counted. So with FRED the signal record stays
  almost empty. Another source, for example Cboe's own file, needs the user's decision.
- **Warm-up.** A stock needs as many finished days as in a backtest: 260, for the calm breakout and the parabolic short 100.
- **Which code decides.** `StrategyDecisionKernel`, the one that backtests and paper runs use, with the same as-traded daily prices. Each rule in words is judged by the same code with the other rules switched off.
  A test compares both for every strategy of the catalogue on many days.
- **Near** means that only the breakout itself is still open. The desk then names the price that the next close must pass.
- **A split** inside the days a strategy reads: the stock is not checked, with that reason. Backtests leave these days out too. A dividend moves a signal's stop and target together with the older candles.
- **Marks** in the daily chart cover the last two years, about as many days as the chart reads at once. Before 6 October 2026 no earnings dates were saved, so the earnings rule could not refuse a day.
  Whether shares could be borrowed is known only for today, so marks of a short strategy do not check it. A test runs the real backtest on made-up days and compares its entries with these checks.
- **Signal record** (page Research, "Signal record"): own tables in the operator database, `StrategySignals`, `StrategySignalOutcomes` and `StrategyDayNotes`. The database itself refuses changes and deletions; a
  corrected later price is added as a new revision. `WishlistSignals` is not used, because its entries can be changed. A signal seen only after the open is noted and not counted.
- **Later prices** are measured from the next open, in the direction of the signal, without costs and without the strategy's own exit rules. When one day touches stop and target, the order is unknown and it counts as the stop.
  When the next open is too far from the signal's price, the record says that a backtest would not enter there.
- **The automatic buyer** hands its skipped stocks over and goes on at once; a locked database cannot delay it. Stocks it already holds or bought that day are not noted.
- **No order** reads any of this. A row gets no buy button from it.

### Step 4 as built (opening range on QQQ and TQQQ)

- **Settings only.** The group `opening-range` in `configs/desk-groups.json` names its stocks and `"strategy": "technical.opening-range-breakout@1.2.0"`. The strategy file is the retired one, unchanged (the content hash is pinned by a test).
- **Locked.** `configs/strategy-catalog.json` lists it as disabled and `signalsOnly`. Disabled is what every backtest, paper run and order route already refuses; the new mark only lets the desk read it. A "signals only" entry that is
  not disabled stops the catalogue from loading. Tests ask the catalogue in every mode, even with a grant that names the strategy, and the check that every backtest and paper run passes when it reads a strategy file.
- **When.** After each finished five-minute candle from 09:35 New York, ten seconds after its end; a candle that is late is asked for once a minute until 30 minutes after the close.
- **Which code decides.** The breakout rules are the backtest's own `OpeningRangeBreakoutEvaluator`, the raised stop and target its `ContinuationProtectionPolicy`. A second breakout counts only after the first trade ended
  and a candle closed inside the opening range again, so `OpeningRangeDayReplay` follows the exits too. It was compared once with the 2026 backtests of the user's test: QQQ 153 of 153 trades equal; TQQQ 137 of 143, the other six because of the backtest's limit on the size of a position (five) and one cent of rounding in a target (one).
  The raised stop covers the spread, not the fees of a backtest, so it can be a cent or two nearer to the entry.
- **Signal record.** A breakout is recorded only during the five minutes after its candle; one seen later is noted and not counted. The strategy's own stop, target or the last open of the day (15:55) gives the end. A stock without
  candles, a day that was not watched and a day on which the site did not run are noted.
- **Marks** show the last 20 trading days on charts with candles shorter than a day.
- **Evidence is thin:** one year (2026) on two funds. No order reads any of this.

### Stage 7 as built (calm breakout and parabolic short, 30 December 2026)

Rules and our check of them: [parabolic-short-and-calm-breakout-plan.md](parabolic-short-and-calm-breakout-plan.md). Both only give signals on the site.

- **Settings only.** Group "Swing 3 · Calm breakout and parabolic short" in `configs/desk-groups.json`, two strategy files, two evening screens. The new rules are general building blocks that any strategy file can use:
  `entry_rules.daily_shape` (shares traded, distance from the 10-day average, closes in a row, range of the day, distance from the 20-day high) and `execution.next_day_stop_order`.
- **The entry is a stop order for the next day,** one cent beyond the signal day's highest (long) or lowest (short) price. The "Signals" text gives the order, the stop, both targets with their averages of the evening, and how many times
  the risk the first target is away. If a target already lies before the entry, there is no signal, and the rule list says why.
- **Locked.** The catalogue lists both as disabled and "signals only". In addition every paper and live run refuses a strategy with such an order. The daily backtest can fill it since 30 December 2026
  (`BacktestRunner.NextDayStop.cs`, `ChronologicalBacktestExecutionCoordinator.NextDayStop.cs`); tests use a copy under its own name.
- **Tighter lists than the links (Claude's choice).** Measured over 22 trading days in October 2026 the calm breakout's link gives about 426 stocks an evening and 43 signals a day. The list therefore uses the filters of the Bollinger list:
  stocks only, large companies, price over 20 dollars, usual movement over 3%. The parabolic list only adds "stocks only" and "price over 5 dollars" (about 13 stocks an evening). GLD, SLV and USO are checked together with the lists; a night whose list was not saved checks them neither.
- **Versions 1.1.0 (user approval 30 December 2026).** What changed: end of [parabolic-short-and-calm-breakout-plan.md](parabolic-short-and-calm-breakout-plan.md). New general settings: `min_first_target_r` in `execution.next_day_stop_order`
  (no signal when the first target of the evening is nearer than this many times the risk), and `symbolsStrategy` in `configs/desk-groups.json` (the fixed funds of a list follow their own strategy). The funds keep calm breakout 1.0.0.
  The parabolic list now asks for 15 dollars and a company of 2 billion dollars; it is a new saved screen with its own name, because the program never changes a screen that is already saved.
- **Signal record.** The later prices start from the fill of the order: its own price during the day, the open when that is already beyond it, or "the next day did not reach the entry, no trade". The first target counts as it stood on the signal's evening, for the short only one half of the position. Notes say when short sales were probably limited (order 10% below the close or lower) and when a dividend moved the prices.

### Catalyst beside the Minervini and O'Neil signals (user order, 2 January 2027)

The user trades; the strategies only give signals. Both methods look for a reason behind a breakout, such as strong earnings, so the desk shows it beside the rules. It changes no signal, and no order, signal record or backtest reads it.

- **Settings only.** `"showsCatalyst": true` on a group in `configs/desk-groups.json`; today `minervini` and `oneil`. It applies to every stock on which the group's strategies were checked, also without a signal.
- **Last earnings.** The newest report of the last 100 days from the saved Finviz calendar; while its result is not saved yet, the desk says so and names the one before. It gives earnings per share against the estimate of the same kind (without special items where saved), sales against the estimate, and the price move Finviz gives for one day. A miss is shown too.
  The growth against the year before is not saved (results start in June 2026); three of the four evening lists ask for more than 25%.
- **Good news.** The newest event of each kind in the last three months, at most three, with its age, source and link. The news service gives kinds whose rules were not checked by hand only when asked for every kind
  (`GET /v1/good-news?symbols=&everyKind=true`) and still names them in `notShown`; the desk then adds "not checked by hand yet; read the article". At the start that is every kind.
- **Measured on 2 January 2027:** since 29 September the rules found 898 analyst upgrades, 438 buybacks, 332 raised outlooks, 211 contracts, 94 drug approvals, 74 takeover offers, 34 trial successes and 1 earnings beat. The headlines
  seldom say "beat" in a clear form, so earnings come from the calendar.
- **Honest when it does not know.** "No good news found", "News check incomplete" and "Earnings not checked" are different lines.

## Decisions for the user

1. The two swing and two intraday strategies.
2. The three limits for news that still works.
3. Whether the buyer may also buy Market Predictor's S&P 500 picks again; the proposal is mid-cap only.
4. Whether to start with steps 1 and 2, which do not depend on the strategies.
