# 40-Minute Hands-On Tutorial: How to Read Charts, Use Indicators, Manage Risk & Trade with Discipline

> [!NOTE]
> **Time needed:** 35â€“45 minutes (5 bite-sized stages).
> **What you need open:** Just this guide â€” plus optionally your local **TradingFlow** app (`http://127.0.0.1:10088`) to try the two 2-minute live chart exercises.
> **How the learning resources work:** After each stage, you get **only 1â€“2 vetted YouTube channels** (free) and **1â€“2 respected paid books/courses** for that exact topic â€” zero hype, zero "get rich quick" gurus.

---

## Stage 1 (Min 0â€“7): How Stocks Actually Move â€” Regime, Trend & Structure
*Rule #1 of professional trading: **Never look at an indicator until you understand the market regime and price structure.***

### 1.1 The 4 Stages of Every Stock
Every stock cycles through four simple stages. You only want to buy Stage 2 (or catch clean Stage 1 -> Stage 2 breakouts):

```mermaid
flowchart LR
    S1["Stage 1: Accumulation<br/>Sideways base, flat MAs"] --> S2["Stage 2: Uptrend<br/>Higher highs & lows<br/>Price > 20 > 50 > 200 MA"]
    S2 --> S3["Stage 3: Distribution<br/>Choppy top, failed breakouts<br/>Heavy-volume red days"]
    S3 --> S4["Stage 4: Downtrend<br/>Lower highs & lows<br/>Price < 50 & 200 MA"]
    S4 --> S1
```

### 1.2 Top-Down Rule: Check the Weather Before Picking a Stock
Roughly **3 out of 4 stocks** follow the broad market (`SPY`). Even a textbook stock chart gets stopped out when institutions liquidate across the board.
1. **Check `SPY` first:** Is `SPY` above its rising **50-day SMA**?
2. **Check Market Predictor's Macro 2-of-3 Banner in TradingFlow:**
   - **RISK ON (`< 2` stress signals, `VIX < VIX3M`):** Normal swing trading allowed.
   - **STRESS (`>= 2` stress signals) or `SELL_MACRO_PANIC` (`VIX > VIX3M`):** Cut position sizes in half or park in defensive/cash (`SPY`/`SGOV`). **Never force long breakouts in a storm.**

### 1.3 Moving Averages (`20 / 50 / 200`) = Your Trend Roadmap
- **`200 SMA` (Long-term institutional tide):** Above rising 200 SMA = healthy bull trend. Below falling 200 SMA = stay away from longs.
- **`50 SMA` (Medium-term swing backbone):** Institutions defend the 50-day line repeatedly during strong uptrends.
- **`20 EMA / SMA` (Short-term momentum):** Leading stocks surf the 10â€“20 day line; a high-volume break below it warns momentum is cooling.

> [!TIP]
> **2-Minute Live Drill (In TradingFlow):**
> Open `http://127.0.0.1:10088/Desk`, click any liquid S&P 500 stock (like `MSFT` or `NVDA`), switch the chart to **1 day**, and ask two questions in 10 seconds:
> 1. *Is price making higher highs & higher lows, or lower highs & lower lows?*
> 2. *Where is the nearest floor (support) where buyers stepped in before, and the nearest ceiling (resistance) where sellers stepped in?*

### Curated Deep-Dive Resources â€” Stage 1 (Trend & Market Structure)
| Type | Pick (Only 1â€“2 Best) | Why It's Worth Your Time |
| :--- | :--- | :--- |
| **YouTube (Free)** | **Brian Shannon â€” AlphaTrends** ([youtube.com/@alphatrends](https://www.youtube.com/@alphatrends)) | Chartered Market Technician (CMT) with 30+ years of clean, indicator-lite trend reading, multiple timeframes, and Anchored VWAP. Zero hype. |
| **Paid Book (Best Value)** | **Adam Grimes â€” *The Art and Science of Technical Analysis*** (~$\$45$) | The most honest, statistically grounded book on what actually works in price structure vs. retail chart myths. *(Companion videos also free on [youtube.com/@MarketLife](https://www.youtube.com/@MarketLife)).* |

---

## Stage 2 (Min 7â€“16): The 4 Indicators That Actually Matter (and Why Beginners Misuse RSI)

Most beginners clutter charts with 6 oscillators (`RSI`, `Stochastic`, `CCI`, `MACD`, `Williams %R`) that all measure the exact same thing â€” momentum â€” creating **false confidence**. You only need **4 indicators doing 4 completely different jobs**:

### 2.1 Bollinger Bands `(20, 2)` â€” Volatility Contraction -> Expansion (The "Spring")
- Markets alternate between **quiet compression** (low volatility) and **explosive movement** (high volatility).
- When the upper and lower Bollinger Bands pinch tightly together (**a Squeeze**), buyers and sellers have reached temporary equilibrium â€” like a coiled spring.
- **How to read it:** A tight squeeze *inside an uptrend* followed by a strong close above the upper band on heavy volume = **Bollinger Squeeze Breakout** (this is the exact core logic behind your active paper strategy `bollinger-squeeze-breakout.bt-v1.2-3r.yaml`!).

### 2.2 `ATR-14%` (Average True Range) â€” Measuring Normal Daily Noise
- `ATR-14` tells you the **average daily high-to-low swing** over the last 14 sessions.
- **Why it saves you from getting shaken out:**
  - Stock A (`PG`, calm staple): `ATR-14% = 1.2%`. A `2.5%` stop (`~2x ATR`) gives it room to breathe.
  - Stock B (fast mid-cap tech): `ATR-14% = 5.0%`. If you put a `2.5%` stop on Stock B, normal midday noise will stop you out *before the stock even goes up*!
- **Rule of thumb:** Place swing stops **`1.5xâ€“2.0x ATR` away** (or just below clear chart support) and **adjust share count down** for high-ATR stocks so your dollar risk stays identical!

### 2.3 `RSI-14` & Relative Strength vs. `SPY` â€” Stopping the #1 Beginner Trap
- **The Trap:** Beginners learn *"RSI < 30 = oversold = BUY!"* In a Stage 4 downtrend, stocks drop to `RSI 25`, bounce to `35`, then crash another `-25%`. That's catching a falling knife.
- **The Pro Way:**
  - In a **strong uptrend (Stage 2)**, healthy pullbacks cool `RSI` down to **`40â€“55`** and then turn back up. That is a low-risk pullback entry!
  - Pair it with **Relative Strength vs. `SPY`**: when `SPY` drops `-2%` over 3 days and your stock holds flat or goes up, institutions are quietly accumulating it.

### 2.4 Relative Volume (`RVOL`) & Institutional Footprints
Price is the *opinion*; **volume is the proof of institutional money**.
- **Breakout confirmation:** Look for **`RVOL >= 1.5xâ€“2.0x`** on the breakout bar. A breakout on `0.6x` volume often fails and traps late buyers.
- **Healthy pullback:** Volume *dries up* (`RVOL < 0.8x`) while price drifts down gently to the 20/50 MA â€” sellers are exhausted.
- **Institutional dumping (`NegativeShockTrigger`):** A **`-7%` single-day drop on `>= 2x` volume** means big funds are heading for the exits. Don't average down â€” get out.

> [!TIP]
> **3-Minute Live Drill (In TradingFlow):**
> On a TradingFlow chart, select **Indicator preset -> Swing Â· 1d** (`SMA50/200`, `RSI14`, `ATR`), then open **Indicator library** and add **Bollinger20/2**. Compare one calm large-cap (e.g., `JNJ` or `PG`) with a fast mover (e.g., `NVDA` or `PLTR`). Notice how much wider `ATR%` and Bollinger Bands are on the fast mover!

### Curated Deep-Dive Resources â€” Stage 2 (Breakouts, Compression & Indicators)
| Type | Pick (Only 1â€“2 Best) | Why It's Worth Your Time |
| :--- | :--- | :--- |
| **YouTube (Free)** | **Qullamaggie (Kristjan KullamÃ¤gi)** ([youtube.com/@Qullamaggie](https://www.youtube.com/@Qullamaggie)) | Verified multi-million-dollar swing trader. Watch his compiled *Breakout / Swing Trading School* uploads on 10/20/50 MA surfing and tight volatility consolidations. |
| **Paid Book (Best Value)** | **Mark Minervini â€” *Trade Like a Stock Market Wizard*** (~$\$20$) | Multi-time US Investing Champion; teaches the **VCP (Volatility Contraction Pattern)**, Relative Strength, and exact breakout entries in crystal-clear English. |
| **Paid Course (Optional)** | **TraderLion â€” *Consolidation Breakout Masterclass*** | Structured video course teaching modern O'Neil/Minervini screening, tight-base breakouts, and execution (only buy *after* finishing the books & 30 paper trades). |

---

## Stage 3 (Min 16â€“25): Entry, Stop-Loss, Gap Guard & Position Sizing Math
*This 9-minute section separates people who make money from people who "know charts" yet still lose.*

### 3.1 Expectancy & `R-Multiples` (Why Win Rate Lies)
Define **`1R`** = the exact maximum dollar amount you are willing to lose if your stop-loss hits (typically **`0.5%â€“1.0%`** of account equity).

$$\text{Expectancy (in } R\text{)} = (\text{Win \%} \times \text{Avg Win } R) - (\text{Loss \%} \times \text{Avg Loss } R)$$

Compare two traders over 100 trades (`1R = \$500`):

| Trader Style | Win Rate | Avg Win | Avg Loss | Expectancy per Trade | Result Over 100 Trades |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Disciplined Swing Trader** | **40%** | **+3.0R** | **-1.0R** | $(0.40 \times 3.0) - (0.60 \times 1.0) = \mathbf{+0.60R}$ | **`+$30,000`** |
| **Emotional "High Win-Rate" Trader** | **75%** | **+0.8R** *(cuts winners early)* | **-3.5R** *(moves stops / hopes)* | $(0.75 \times 0.8) - (0.25 \times 3.5) = \mathbf{-0.275R}$ | **`-$13,750`** |

**Takeaway:** You can be wrong **60% of the time** and still make great money if you cut losers at `-1R` and let winners run to `+2R` / `+3R`.

### 3.2 Worked Numerical Example (Including the Gap Guard Trap!)
Suppose your paper account is **`\$50,000`** and your max risk per trade is **`1%` (`1R = \$500`)**:
- **Yesterday's close (`ref_close_usd`):** `\$100.00`
- **`ATR-14`:** `\$3.00` (`3.0%`)
- **Your Evening Plan:**
  - **Entry:** `\$101.00` (breakout above tight squeeze)
  - **Hard Stop:** `\$95.00` (`2x ATR` below entry -> **`\$6.00` risk per share**)
  - **Target (`3R`):** `\$119.00` (`+\$18.00` reward per share)
- **Exact Share Size Formula:**
  $$\text{Shares} = \left\lfloor \frac{\$500}{\$101.00 - \$95.00} \right\rfloor = \left\lfloor \frac{500}{6} \right\rfloor = \mathbf{83\text{ shares}} \quad (\text{Notional} = \$8,383 = 16.8\%\text{ of account})$$

**Now watch what happens at `09:35 ET` if the stock gaps up overnight to `\$106.50` (`+6.5%`):**
- TradingFlow's **Order Ticket Gap Guard** checks `(106.50 / 100.00) - 1 = +6.5%` -> flags **`outside` (above chase bound)**!
- Why must you **SKIP** it? Look at the math if you chase at `\$106.50` with the same structural stop at `\$95.00`:
  - Your risk per share nearly **doubles** (`\$6.00 -> \$11.50`).
  - Your reward to the `\$119.00` target **shrinks** (`\$18.00 -> \$12.50`).
  - Your awesome **`3.0:1`** trade just collapsed into a terrible **`1.08:1`** gamble!

### 3.3 Exact Sell / Exit Playbook (Never Improvise Exits)
1. **Hard Stop Hit (`-1R`):** Out immediately. Never cancel or widen a stop.
2. **Scale & Trail (Protecting Winners):**
   - Once up **`+1.5R`**, move stop to breakeven (`0R`) so a strong winner can never become a full loser.
   - Take partial profit (e.g., 1/2) at **`+2Râ€“3R`** and trail the remaining shares under the **`10 EMA`** or **`20 SMA`** to ride big multi-week trends!
3. **Catalyst / Shock Exit:** If Market Predictor emits **`SELL_NEGATIVE_NEWS`**, **`VETO_NEGATIVE_CATALYST`**, or a **`-7%` high-volume shock**, exit at the next open.

### Curated Deep-Dive Resources â€” Stage 3 (Risk, Position Sizing & Prop Execution)
| Type | Pick (Only 1â€“2 Best) | Why It's Worth Your Time |
| :--- | :--- | :--- |
| **YouTube (Free)** | **SMB Capital** ([youtube.com/@smbcapital](https://www.youtube.com/@smbcapital)) | Real NYC proprietary trading desk; watch their *Position Sizing, Risk Management & Building a Playbook* sessions to see how pros think in R-multiples. |
| **Paid Book (Must-Read)** | **Van K. Tharp â€” *Trade Your Way to Financial Freedom*** (~$\$25$) | The gold standard on expectancy, `R-multiples`, and volatility-based position sizing. |
| **Paid Course (Optional)** | **SMB Capital â€” *The SMB Swing Trading Course*** | Institutional prop-desk workflow & trade mapping (save for later only if you want deep structured video training). |

---

## Stage 4 (Min 25â€“33): Catalysts, Earnings Momentum (PEAD) & Hidden Landmines
*Charts show what already happened; **catalysts and short positioning** warn you about what can blow up tomorrow morning.*

### 4.1 The 3 Earnings Windows (Backed by Your Own 2019â€“2026 Market Predictor Data)
Across **5,590 real S&P 500 earnings episodes** tested in your own `market-predictor` engine:

| Earnings Window | What Happens | Real Evidence | Your Action Rule |
| :--- | :--- | :--- | :--- |
| **1. Pre-Earnings Run-Up (`T-10 -> T-1`)** | Momentum + fundamental growth stocks drift up into anticipation. | Positive (`+0.74%` avg in `2024â€“2026`, `57.8%` win rate), **exit before the print**. | Allowed only if you **exit before close on `T-1`**. |
| **2. Overnight Binary (`T-1 -> T0`)** | Holding through the announcement itself. | **Lost money out-of-sample (`-0.46%`, `44.1%` win rate)** â€” binary coin flip. | **BLOCKED (`AVOID_OVERNIGHT_BINARY`).** Never hold full swing size through an earnings print! |
| **3. Post-Earnings Drift (`T0 -> T+10`, PEAD)** | Strong fundamentals (or quality pullback like `MSFT` / `APP`) + genuine beat & **no guidance cut** -> institutions accumulate for days/weeks. | Strongest repeatable catalyst edge; guidance cuts immediately vetoed! | **Wait for the print first**, verify positive reaction + no guidance cut + clean volume, then ride the multi-day drift! |

### 4.2 The 3 Landmines Market Predictor Checks for You Every Night
1. **`AVOID_OVERNIGHT_BINARY`:** Earnings scheduled before the next open -> skip new entries / trim existing swings.
2. **`VETO_NEGATIVE_CATALYST` / `SELL_NEGATIVE_NEWS`:** SEC `8-K` distress, `S-3` share dilution, earnings guidance cut, negative news cluster, or `-7%` shock day -> immediate long veto / exit alert.
3. **`FINRA Days-to-Cover (DTC)`:**
   - **Longs (`DTC > 10` days = `VETO_HIGH_DTC`):** Heavy short crowding + illiquidity = landmine for normal long swings (proven out-of-sample in your mid-cap tests!).
   - **Shorts (`DTC > 15` days = `VETO_SHORT_SQUEEZE_DTC`):** Extreme short-squeeze trap â€” never short into a powder keg.

### Curated Deep-Dive Resources â€” Stage 4 (Earnings Momentum, Catalysts & Quant Thinking)
| Type | Pick (Only 1â€“2 Best) | Why It's Worth Your Time |
| :--- | :--- | :--- |
| **YouTube (Free)** | **TraderLion** ([youtube.com/@TraderLion](https://www.youtube.com/@TraderLion)) | Watch their *Episodic Pivot (EP) & Earnings Gap-Up* workshops and interviews with US Investing Champions on how institutions accumulate after earnings surprises. |
| **Paid Book #1 (Discretionary)** | **William J. O'Neil â€” *How to Make Money in Stocks*** (~$\$20$) | The classic blueprint for combining quarterly/annual earnings acceleration with institutional volume breakouts. |
| **Paid Book #2 (Systematic/Quant)** | **Ernest P. Chan â€” *Quantitative Trading*** (~$\$40$) | Great bridge to your own Python `market-predictor` engine â€” explains backtesting traps, survivorship bias, and anomalies like PEAD. |

---

## Stage 5 (Min 33â€“40): Putting It All Together + 5-Question Self-Check Quiz

### 5.1 Your Complete Market Predictor + TradingFlow Decision Loop
```mermaid
flowchart TD
    A["1. Nightly Market Predictor<br/>Macro 2-of-3 + 3 Cohort Shortlists + Landmines"] --> B["2. TradingFlow /Desk<br/>Check mp:* cohorts + your Saved Finviz Screens"]
    B --> C{"Any Red Landmine?<br/>(Earnings / Neg News / DTC > 10d)"}
    C -- Yes --> X["SKIP (Costs $0!)"]
    C -- No --> D["3. Chart Check (Swing 1d)<br/>Stage 2 Trend + Squeeze/Pullback + ATR Stop + >=2R"]
    D --> E["4. Next Open (09:35 ET)<br/>Open /OrderTicket -> Check Gap Guard"]
    E --> F{"Gap Guard Inside Bounds<br/>& Risk <= 1% Equity?"}
    F -- No --> X
    F -- Yes --> G["5. Execute Paper Order w/ Hard Stop<br/>+ Log 5-Line EOD Journal"]
```

---

### 5.2 5-Question Self-Check Quiz (Test Yourself Before Clicking Answers!)

1. **Scenario 1 (The Earnings Trap):** A mid-cap stock breaks out of a textbook 3-week Bollinger Squeeze on `2.4x` volume, `RSI` is `63`, Macro 2-of-3 is **RISK ON**, and `DTC` is `2.1` days â€” but TradingFlow displays **`AVOID_OVERNIGHT_BINARY`** (earnings tomorrow after close). **Buy or Skip?**
2. **Scenario 2 (Position Sizing):** Your account is `\$40,000` and you risk `1%` (`\$400`) per trade. You want to buy at `\$50.00` with a hard stop at `\$46.00` (`2x ATR`). **How many shares should you buy, and what is your `3R` target price?**
3. **Scenario 3 (The Gap Chase):** You planned to buy at `\$100.00` with a stop at `\$94.00` and target at `\$118.00` (`3:1`). Overnight news gaps the stock to `\$106.00` at the open, and Order Ticket Gap Guard turns **`outside`**. **Why is buying anyway mathematically dangerous?**
4. **Scenario 4 (The RSI Trap):** A stock has fallen from `\$80` to `\$42`, trades below a falling `50 SMA` and `200 SMA`, and `RSI-14` just hit `22` ("extremely oversold"). **Should you buy the bounce?**
5. **Scenario 5 (The Shock Exit):** You hold a profitable swing trade (`+1.2R`), and after close the company issues an `8-K` cutting full-year guidance; the next morning it gaps down `-8%` on `3x` average volume and Market Predictor flags **`SELL_NEGATIVE_NEWS`**. **Hold and hope it recovers, or exit?**

<details>
<summary><strong>Click to Check Your Answers</strong></summary>

1. **SKIP.** Holding a normal swing trade through an overnight earnings print turns a structured edge into an uncompensated binary coin flip (`-0.46%` out-of-sample in your own data). Wait for the print â€” if it beats with strong guidance and clean volume, trade **Post-Earnings Drift** *after* the binary risk is gone!
2. **100 shares, Target `\$62.00`.** Risk per share = `\$50 - \$46 = \$4`. Shares = `floor(400 / 4) = 100` shares (`\$5,000` notional). `3R` reward = `3 Ã— \$4 = +\$12`, so Target = `\$50 + \$12 = \$62.00`.
3. **Your Risk:Reward collapses.** Risk per share jumps from `\$6` to `\$12` while reward to `\$118` shrinks from `\$18` to `\$12` (`3:1` becomes `1:1`), and chasing an extended open often reverses intraday right into your stop.
4. **NO (Stage 4 falling knife).** Oversold RSI in a Stage 4 downtrend stays oversold and keeps falling. Save RSI pullback entries (`40â€“55`) strictly for Stage 2 uptrends above rising 50/200 MAs.
5. **EXIT immediately.** A guidance cut + high-volume shock signals institutional liquidation. Protecting capital so you can redeploy into clean leaders is how accounts compound.

</details>

---

### 5.3 Smart Spending Rule (Where to Put Your Budget â€” and Where NOT To)
> [!IMPORTANT]
> **Do NOT buy `\$1,500â€“\$3,000` trading courses on Day 1.**
> 1. **Weeks 1â€“4 (Cost: `\$0` â€“ `\$90`):** Watch the 4 free YouTube channels above (`AlphaTrends`, `Qullamaggie`, `SMB Capital`, `TraderLion`) and buy the **3 core books** (~$\$90$ total: *Minervini*, *Grimes*, *Tharp*).
> 2. **Weeks 5â€“8 (Cost: `\$0`):** Run **30 paper trades** in TradingFlow using [daily_trading_discipline_and_learning_plan.md](daily-discipline-plan.md) and score your Process (`>= 90%` compliance).
> 3. **Only After 30 Paper Trades:** If you still want structured video coaching, pick **ONE** paid course that matches your actual style (**TraderLion** for growth/breakout swings, or **SMB Capital** for institutional playbook execution).
