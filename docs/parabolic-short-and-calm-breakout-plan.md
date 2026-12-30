# Two later setups: parabolic short and calm breakout long

**State:** specification from the user, 29 December 2026; approved for building on 30 December 2026. Built as evening signals without orders, stage 7 of [integrated-plan.md](integrated-plan.md); how: "Stage 7 as built" in
[signals-first-design.md](signals-first-design.md). No backtest has run: it first needs a simulated stop order for the next day, a sale of one half and a stop that follows EMA10, and a period chosen by the user.

**Stocks and funds:** US stocks and commodity funds (for example GLD, SLV, USO).

## How it fits the existing way of working

- Both Finviz screens become two entries in `configs/paper/strategy-finviz-screens.json`. They are then read once at 22:30 Berlin with the others, and never during the day.
- What a Finviz link cannot express (distance from an average in ATR, today's range against ATR) is calculated from our own daily candles after the evening save.
- Each setup is one strategy file with its own version in `configs/strategy-catalog.json` and one entry in `configs/desk-groups.json`. No code for one single strategy: missing rules are
  added as general building blocks that any strategy file can use.

## Finviz screens (evening)

| Screen | Link | Meaning |
|---|---|---|
| A, parabolic short | `https://elite.finviz.com/screener.ashx?v=111&f=sh_avgvol_o1000,sh_relvol_o2,ta_perf_1w20o,ta_sma20_pa&o=-perf1w` | Average volume over 1 million, volume over 2 times normal, week up more than 20%, price above the 20-day average, strongest week first |
| B, calm breakout long | `https://elite.finviz.com/screener.ashx?v=111&f=sh_avgvol_o1000,ta_highlow20d_b0to3h,ta_sma20_pa,ta_sma50_pa&o=-relativevolume` | Average volume over 1 million, at most 3% below the 20-day high, above the 20- and 50-day averages, highest volume against normal first |

Checked afterwards with our own candles: A at least 3 ATR(14) above SMA(10) or SMA(20); B today's range below 0.75 ATR(14) and at most 2 ATR(14) above SMA(10).

## Values at the daily close of day t

| Value | Calculation |
|---|---|
| True range TR | Largest of high - low, abs(high - previous close), abs(low - previous close) |
| ATR14 | Wilder: (previous ATR14 x 13 + TR) / 14. The simple average of 14 TR is the alternative |
| SMA10, SMA20, SMA50 | Simple averages of the close |
| EMA10 | close x k + previous EMA10 x (1 - k), k = 2 / 11 |
| ADV20 | Average volume of 20 days |
| Extension | (high - SMA10) / ATR14; with the close instead of the high for the evening scan |

## Setup A: parabolic short

1. **Evening of day t, all needed:** ADV20 at least 1,000,000; volume at least 2 x ADV20; extension with the high at least 3.0 (best zone 3.0 to 5.0); at least 3 closes in a row above the close before.
2. **Day t+1:** sell stop at the low of day t minus one tick. Stop-loss: entry + 1.5 x ATR14. Half is bought back at EMA10, the other half at SMA10 or at the base where the rise began. An
   order that did not fill is cancelled at the end of day t+1.

## Setup B: calm breakout long

1. **Evening of day t, all needed:** ADV20 at least 1,000,000; close > SMA10 > SMA20 > SMA50; extension with the close between 0.5 and 2.0; high - low at most 0.75 x ATR14; close at least 97%
   of the highest high of the last 20 days, day t included.
2. **Day t+1:** buy stop at the high of day t plus one tick. Stop-loss: entry - 1.5 x ATR14. From a gain of 2R the stop follows EMA10; the whole position is sold when the extension reaches 3.5.

## Position size

Risked money = account x risk percent (example: 10,000 dollars x 1% = 100 dollars). Risk per share = abs(entry - stop) = 1.5 x ATR14. Shares = risked money / risk per share, rounded down.

## Check of the specification (29 December 2026)

The text came from Gemini; the user asked for a check. Checked: every formula recalculated, the rules compared with each other and with the screens, our own earlier results, and published
studies (abstracts only). Not checked: how either setup would have earned money. That needs a backtest on a period the user chooses.

**Correct:** true range, Wilder's ATR14, SMA10, EMA10 (k = 0.1818), position size, the use of finished days only, and an order for the next day. Both setups can never fire on the same day:
setup B allows a high of at most 2.0 + 0.75 = 2.75 ATR above SMA10, and setup A needs 3.0.

**Wrong or missing, setup A (parabolic short):**

1. **The first target is often too close for the risk.** The stop is 1.5 ATR away. The entry lies below the day's low, so a wide day uses up most of the distance to the average. In a rise EMA10
   lies above SMA10 (after five days of +5%: 111.6 against 108.0), so the first target is even closer than this table shows.

   | High above SMA10 | Range of day t | Gain to SMA10 | Share of winning trades needed for zero, before costs |
   |---|---|---|---|
   | 3 ATR | 1 ATR | 1.33 R | 43% |
   | 3 ATR | 2 ATR | 0.67 R | 60% |
   | 4 ATR | 2 ATR | 1.33 R | 43% |
   | 5 ATR | 2 ATR | 2.00 R | 33% |

   The design needs a smallest gain-to-risk ratio as a rule.
2. **Studies speak against "very high volume means the price turns".** Cooper (1999): after rising volume, weekly reversals of large US stocks were weaker, and stronger after falling volume.
   Gervais, Kaniel and Mingelgrin (2001): stocks with unusually high volume tended to rise in the following month. So the volume rule must be tested with and without.
3. **Our own earlier version lost.** `technical.parabolic-exhaustion-short@1.0.0`: 26 trades in 2022, 9 gains, 17 losses, negative result, removed on 10 December (`git show 58cff4a`). The new
   rules differ (three rising closes, entry only below the day's low, two exits), but the idea is not proven.
4. **Commodity funds will almost never appear.** Screen A asks for a week of more than +20%, which GLD, SLV or USO reach very rarely. The written rules do not contain this +20%; screen and
   rules disagree. Funds need their own fixed list.
5. **Short selling is left out:** whether the stock can be borrowed, the cost of it, and the SEC rule that after a fall of 10% limits short sales for the rest of that day and the next day, so
   the entry may not fill. A gap over the stop loses more than 1R; earnings dates are not looked at.
6. **"Best zone 3.0 to 5.0" has no source**, and the rules do not use the 5.0. "Structural breakout origin base" is not defined, so a program cannot calculate it.

**Wrong or missing, setup B (calm breakout long):**

1. **The early exit cuts off the big gains it needs.** The position is sold when the price is 3.5 ATR above SMA10. An entry 2.0 ATR above it gets there after 1.0 R while SMA10 stands still, and an
   entry 1.25 ATR above it after 1.5 R. The stop that follows EMA10 starts only at 2 R, so it would often never start. The two rules must be tested separately.
2. **The screen is sorted the wrong way.** Highest volume against normal first shows the loudest stocks, while the setup looks for quiet ones. It matters if the list is cut off.
3. **The calculation in the program text leaves out** the stop that follows EMA10, and does not say whether the exit at 3.5 uses the high or the close.
4. **No rule needs volume on the day of the breakout.** Bollinger and Minervini both ask for it. It also overlaps with both; the test must show whether it finds other stocks.

**Both:**

1. **"Average volume, 20 days" is not what Finviz filters.** Finviz averages about three months (63 trading days, according to users, not confirmed on Finviz's own pages). ADV20 of the rules must come
   from our candles. Because day t is part of ADV20, "2 times ADV20" really means 2.11 times the 19 days before.
2. **No smallest price or company size in either screen**, so penny stocks and leveraged or inverse funds come in. Our present screens ask for at least 15 or 20 dollars and stocks only.
3. **The position size has no upper limit.** At 1% risk and an ATR of 0.5% of the price, the rule buys for 133% of the account. The existing limits per position, sector and account must stay; the
   present paper limit is 0.5% risk per trade.
4. **No market rule:** Bollinger and Minervini trade only while SPY and QQQ have the right trend and the VIX allows it. For gold, silver or oil that rule says little.
5. **Filter codes:** `sh_avgvol_o1000`, `ta_highlow20d_b0to3h` and `ta_sma50_pa` are in our working screens. `ta_perf_1w20o`, `sh_relvol_o2` and `ta_sma20_pa` are not yet confirmed; check them once
   with the first evening read.

**Built on 30 December 2026 for the daily backtest only:** the entry by stop order for the next day, selling one half, the stop that follows EMA10 and the exit by distance from the average. State on 29 December: daily entries now fill at the next open; an entry by stop order exists only for the opening range. Selling one half, a stop that follows EMA10 and an
exit by distance from the average were not found in the strategy settings or the exit code.

**Judgement:** setup B is worth testing first, without the 3.5 ATR exit and with it. Setup A only with a smallest gain-to-risk ratio, and with and without the volume rule.

Sources: [Cooper 1999](https://ideas.repec.org/a/oup/rfinst/v12y1999i4p901-35.html), [Gervais, Kaniel, Mingelgrin 2001](https://sites.duke.edu/sgervais/?p=64),
[SEC on Rule 201](https://www.sec.gov/divisions/marketreg/rule201faq.htm), [Finviz relative volume, user forum](https://usethinkscript.com/threads/finviz-relative-volume.7109/post-71673).

## Versions 1.1.0 (approved and built 30 December 2026)

From the audit of another assistant and our own check above. Versions 1.0.0 stay as they are for comparison. The Desk uses 1.1.0, for the funds calm breakout 1.0.0. Neither 1.1.0 is backtested.

| Change | Calm breakout (long) | Parabolic short | Work |
|---|---|---|---|
| No signal within 5 trading days of earnings | yes | yes | settings |
| At least 20 million dollars traded per day on average | yes | yes | settings |
| Smallest share price | Finviz list already asks for 20 dollars | raise the Finviz list from 5 to 15 dollars | settings |
| Company size | Finviz list already asks for 10 billion dollars | at least 2 billion dollars in the Finviz list | settings |
| Market rule: SPY above its rising 50-day average, QQQ too for Nasdaq stocks | yes for stocks; GLD, SLV and USO keep 1.0.0 | no | settings, one more Desk setting for the funds |
| First target at least 1.5 times the risk away, otherwise no signal | no | yes | small general rule in the program |
| Sale at 3.5 average daily ranges above the 10-day average | raise to 5.0, so that the following stop can start | - | settings |
| SEC limit after a fall of 10%, and a borrowing cost of 5% per year | - | yes | settings |

- **Not proposed:** selling before earnings while a position is open. These two setups refuse every other rule for selling, so it needs program code; with signals only, the user decides that.
- **What the 1.5 rule removes:** of the 48 filled trades of version 1.0.0 in the cautious 2026 run, 18 had a first target at least 1.5 times the risk away (11 of them won), counted from the saved daily candles. This is a count of old trades, no backtest of 1.1.0: with fewer orders per day others could have been filled.
- **The number 5.0** is a first guess, not a result. It must be compared with 3.5 on years that the user chooses.
