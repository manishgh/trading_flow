# Daily Trading Discipline & Learning Plan

> [!NOTE]
> **Purpose:** Turn market reading, technical indicators, catalyst checks, and disciplined buying/selling into a repeatable **35-minute daily habit** using your two systems together: **Market Predictor** (nightly EOD brain & landmine radar) and **TradingFlow** (live quotes, charts, Finviz screens, and paper execution desk).
>
> **Golden Rule:** Grade yourself on **Rule Compliance (Process Score)**, not whether any single trade won or lost. Good process compounds; lucky rule-breaking eventually blows up an account.

---

## 1. Your 35-Minute Daily Routine (Zero All-Day Screen Staring)

All times below show **US Eastern (ET)** and **Central European (CET)** side by side.

```mermaid
flowchart LR
    A["Evening Prep (20 min)<br/>After US Close"] --> B["Next-Morning Gate (10 min)<br/>09:30–09:45 ET"]
    B --> C["Hands Off Midday<br/>Alerts & Hard Stops Only"]
    C --> D["End-of-Day Journal (5 min)<br/>Log Process & Lesson"]
    D --> A
```

### Block 1 — Evening Preparation (20 Minutes, After US Market Close)
*Best time: **after 20:30 CET (14:30+ ET close -> 22:00+ CET in winter)**, or first thing in the morning before European midday.*

1. **Check the Weather First — Market Regime (3 min)**
   - Look at `SPY` (S&P 500) on the daily chart: Is price above or below its **20-day** and **50-day moving averages**?
   - Check the **Market Predictor Macro 2-of-3 banner** in TradingFlow (`http://127.0.0.1:10088`):
     - **RISK ON (`< 2` stress signals):** Normal swing sizing (long breakouts & pullbacks allowed).
     - **STRESS (`>= 2` stress signals) or `SELL_MACRO_PANIC` (`VIX > VIX3M`):** Cut size in half or stay in cash/defensive (`SPY`/`SGOV`). Do not force long breakouts into a storm.
2. **Audit Open Positions First — Never Look for New Buys Before Protecting What You Own (5 min)**
   - Check every open position in TradingFlow for **Market Predictor exit triggers**:
     - `SELL_NEGATIVE_NEWS` / `VETO_NEGATIVE_CATALYST` (bad SEC filing, dilution, guidance cut, `-7%` volume shock) -> **plan exit at open**.
     - `AVOID_OVERNIGHT_BINARY` (earnings report before next open) -> **decide before close** (default rule: do **not** gamble overnight binary prints).
     - Trend broken below your stop or key moving average -> **respect the stop, never widen it**.
3. **Build Tomorrow's Watchlist — Max 3 to 5 Stocks (7 min)**
   - Review TradingFlow Desk sources:
     - **Market Predictor Shortlists** (`S&P 500`, `Mid-Cap Liquid`, `Catalyst Earnings`).
     - Your saved Finviz technical screens (`Mean revision Average pullback`, `Mean revision snapback`) and active Bollinger Squeeze candidates.
   - **Throw away** any candidate with a red landmine badge (`AVOID_OVERNIGHT_BINARY`, `VETO_NEGATIVE_CATALYST`, `VETO_HIGH_DTC` > 10 days for longs, or `VETO_SHORT_SQUEEZE_DTC` > 15 days for shorts).
4. **Write the Trade Plan Before Sleep — Never Improvise Live (5 min)**
   - For each of your top 1–3 setups, write down 4 numbers in your journal **before the market opens**:
     1. **Setup type** (e.g., *Bollinger Squeeze Breakout*, *50-MA Pullback*, *Post-Earnings Drift*).
     2. **Entry trigger** (exact price zone, plus max allowed gap).
     3. **Hard stop-loss** (where the setup is objectively wrong, usually `1.5x–2.0x ATR-14` below entry or below structure support).
     4. **Target / Risk-Reward** (minimum **2:1** reward-to-risk; your active long squeeze strategy targets **3:1**).

### Block 2 — Market Open Execution Check (10 Minutes, `09:30–09:45 ET` / `15:30–15:45 CET`)
1. **Wait 5 Minutes After the Opening Bell (`09:30–09:35 ET`):** Opening-minute spreads are wide and noisy. Let initial market-on-open orders settle.
2. **Check the Order Ticket Gap Guard:**
   - Compare live midpoint vs. yesterday's close (`Gap = live mid / ref close - 1`).
   - If the stock gapped **above the chase bound** -> **SKIP IT.** Missing a trade costs \$0; chasing an overextended open is the #1 beginner account killer.
   - If it gapped **below the unfavorable bound** -> **SKIP IT** (something changed overnight — check news!).
3. **Verify Position Size & Attach Stop Immediately:**
   - Risk **at most `0.5%–1.0%` of account equity** per trade:
     $$\text{Shares} = \left\lfloor \frac{\text{Account Equity} \times \text{Risk \%}}{\text{Entry Price} - \text{Stop Price}} \right\rfloor$$
   - Place the entry (paper first while building discipline) with a protective stop-loss.
4. **Close the Chart After `09:50 ET`:** Let stops and targets do their job. Watching 1-minute candles creates emotional overrides.

### Block 3 — End-of-Day 5-Minute Journal
Log every trade taken **and every good trade you skipped on purpose** (skipped trades reinforce discipline!):

| Date | Ticker | Setup & Regime | Entry / Stop / Target | Indicators at Entry | Landmines Checked? | Rule Compliance (`Y/N`) | Outcome (`R`) & 1-Line Lesson |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| *Example* | *NVDA* | *Squeeze BO / Risk-On* | *140 / 133 / 161 (3R)* | *Above 20/50 MA, RVOL 1.8x, RSI 61* | *Clean (DTC 1.2d, no earnings)* | *Y (100%)* | *+1.4R open — waited 5m, no chase* |

---

## 2. The 6 Indicators & Signals You Actually Need (Plain-English Cheat Sheet)

Ignore 50 cluttered oscillators. Master these **6 complementary lenses** (one per job so they don't duplicate each other):

| Lens | Indicator / Signal | What It Actually Tells You | Bullish / Healthy Sign | Warning / Trap (When It Lies) |
| :--- | :--- | :--- | :--- | :--- |
| **1. Trend** | **20 / 50 / 200 SMA & EMA** | Direction of institutional flow & dynamic support/resistance. | Price > 20 MA > 50 MA > 200 MA, rising slopes. | Moving averages whipsaw in sideways chop — check Bollinger width before trusting MA crosses. |
| **2. Volatility & Risk** | **Bollinger Bands (20, 2) + ATR-14%** | Energy storage (squeeze) & normal daily noise (`ATR`). | Tight band compression (squeeze) followed by breakout bar; stop set `>= 1.5x ATR` away so normal noise doesn't shake you out. | High `ATR-14%` (`> 5%`/day) means smaller share size is mandatory — same dollar position has 3x the risk! |
| **3. Momentum** | **RSI-14 & Relative Strength vs. `SPY`** | Speed of move & whether the stock is a leader or laggard. | **Healthy uptrend:** `RSI` pulls back to `40–55` and turns up while stock outperforms `SPY`. | **Classic trap:** Buying `RSI < 30` in a downtrend ("oversold" stocks stay oversold and keep falling!). Always check trend + news first. |
| **4. Volume** | **Relative Volume (`RVOL`) & Shock Volume** | Whether big institutions agree with the price move. | Breakout on `RVOL >= 1.5x` (institutions buying); pullback on light volume (`< 0.8x`). | Low-volume breakout often fails; a **`-7%` drop on `>= 2x` volume** (`NegativeShockTrigger`) signals institutional dumping — exit! |
| **5. Market Regime** | **`SPY` + Macro 2-of-3 + `VIX > VIX3M`** | Whether the tide is lifting or sinking most stocks. | `SPY` above 50 MA, Macro `< 2/3` stress, `VIX < VIX3M` (contango). | Fighting a `VIX > VIX3M` panic or credit-spread spike turns A+ stock charts into stop-outs. |
| **6. Catalysts & Crowding** | **Earnings Date, SEC/News, FINRA `DTC`** | Binary event risk & short-crowd distortion that charts cannot see. | Clean runway (`> 5` days to earnings), positive upgrade/contract news, low `DTC <= 5–10d`. | A textbook breakout right before earnings (`AVOID_OVERNIGHT_BINARY`), an S-3 share offering, or `DTC > 10d` is a hidden landmine. |

---

## 3. Non-Negotiable Buy & Sell Checklists

### The 5-Gate Buy Checklist (All 5 Must Be YES)
1. **Regime OK:** Market Predictor Macro banner is **not** in panic (`SELL_MACRO_PANIC`), or size is explicitly cut for defensive mode.
2. **Chart Structure Clean:** Price respects trend (`20/50 MA`), setup is clearly defined (Squeeze Breakout, Support Pullback, or Post-Earnings Drift), and volume confirms.
3. **Zero Landmines:** No `AVOID_OVERNIGHT_BINARY`, no `VETO_NEGATIVE_CATALYST`, and `FINRA DTC <= 10` days for longs (or `<= 15` days for shorts).
4. **Gap Guard Inside Bounds:** Live open price did not chase past `max_chase_gap_pct` or crack below `max_unfavorable_gap_pct`.
5. **Risk Pre-Defined:** Hard stop-loss placed at invalidation (`>= 1.5x ATR`), max loss `<= 1%` of equity, and realistic reward `>= 2x` risk (`2R+`).

### The 5 Sell Triggers (Act Automatically — No "Hoping It Comes Back")
1. **Hard Stop-Loss Hit:** Exit immediately. Never move a stop further away after entering.
2. **Target / Trailing Stop Hit:** Take profits at your planned `2R–3R` target, or trail a stop under the `10 EMA` / `20 SMA` once up `>= 1.5R` so a big winner never turns into a loser.
3. **Negative Catalyst / Shock Exit:** Market Predictor flags `SELL_NEGATIVE_NEWS`, `VETO_NEGATIVE_CATALYST`, or `-7%` high-volume shock -> sell next open, do not argue with bad news.
4. **Momentum / Trend Breakdown:** Price closes decisively below the `20/50 MA` on heavy volume, or Market Predictor momentum rank drops below `65%`.
5. **Pre-Earnings Rule (`T-1`):** If you hold a swing trade into an upcoming earnings announcement, exit **before the close on `T-1`** (or reduce to a tiny size you don't mind gapping `-15%`) unless you are intentionally trading Post-Earnings Drift *after* the print.

---

## 4. Structured 8-Week Learning Curriculum (15 Min/Day Study)

Build skill in layers instead of trying to learn everything at once:

| Weeks | Focus Topic | Daily 15-Minute Drill | Mastery Milestone |
| :--- | :--- | :--- | :--- |
| **Weeks 1–2** | **Market Structure & Trend** | Pull up **3 stocks** from Market Predictor's daily shortlist. Without looking at indicators first, draw: (1) trend direction, (2) nearest support, (3) nearest resistance. Then turn on `20/50/200 MA` to check your eye. | You can classify any chart as *Uptrend / Downtrend / Chop* in under 10 seconds. |
| **Weeks 3–4** | **Indicators & Volume** | Compare **2 breakouts that worked** vs. **2 that failed** from your Finviz screens. Write down `Bollinger Width`, `ATR-14%`, `RSI-14`, and `RVOL` on the breakout day. | You naturally spot *low-volume fakeouts* and *oversold falling knives* before buying. |
| **Weeks 5–6** | **Risk, Gaps & Execution (Paper)** | Practice sizing every trade in **R-multiples** (`1R = max dollar risk`). Run 10–15 paper setups in TradingFlow obeying the 5-Gate Buy Checklist and Gap Guard strictly. | Zero stop-widening, zero chasing gaps, 100% of trades have pre-written stops before entry. |
| **Weeks 7–8** | **Catalysts, Earnings & System Mastery** | Track **5 earnings stocks** per week: observe Pre-Earnings Run-Up (`T-10 -> T-1`), avoid overnight binary (`T-1 -> T0`), and study Post-Earnings Drift (`T0 -> T+10`) on strong fundamentals + guidance beats. Review FINRA `DTC` & Macro 2-of-3 impact. | You seamlessly combine technical chart timing (TradingFlow) with ML/catalyst hygiene (Market Predictor). |

---

## 5. Weekly Sunday 20-Minute Review & Graduation Gate

Every Sunday evening, review the week's journal and compute just **4 numbers**:
1. **Process Score (%):** `(Trades that followed all 5 Buy/Sell rules) / (Total trades)`. Target: **`>= 90%`**.
2. **Average Win vs. Average Loss (in `R`):** Aim for Average Win `>= 2.0R` and Average Loss `<= 1.0R`.
3. **Top Recurring Mistake:** Pick **only ONE** mistake to eliminate next week (e.g., *"entering before `09:35 ET`"* or *"cutting winners at `+0.5R` out of fear"*).
4. **Best Skipped Trade:** Celebrate 1 trade you skipped because of a landmine or gap guard — discipline is built on the bad trades you *don't* take.

> [!IMPORTANT]
> **Graduation Gate (Before Scaling Real Capital):**
> Complete **at least 30 paper trades** (across at least 6–8 weeks) with:
> - **Process Score `>= 90%`**
> - **Positive net expectancy** after commissions & slippage
> - **Zero emotional stop-widening or overnight earnings gambles**
> - **Worst drawdown within your pre-set comfort limit**
>
> Until then, keep risk tiny or strictly in paper mode — tuition in the stock market is free on paper and very expensive live.
