# Checkpoint 4 Audit: Execution Upgrades, EMA-21 V3, Bollinger V1.1, and Continuous Bad-News Reversal Exits

**Date:** 9 December 2026  
**Code Commits (local `main`, GitHub not synced):** `57301ec` (Checkpoint A engine/live upgrades, dual-reviewed & deployed to `C:\project\tradingflow-site`) and `cb4038d` (Checkpoint B research YAMLs & catalog registration)  
**Holdout Status:** `2024–2025` holdout remains **Unopened** (`development` partition only).  
**Promotion Status:** **Diagnostic research only.** No strategy is promoted or authorized for paper/live orders.  
**Reporting Convention:** All returns below are strictly **monthly** and **separate by exact strategy ID/version and batch**, using **America/New_York** source-session dates and **month-opening equity** as denominator, with **Mark-to-Market (MTM)** and **Realized** columns shown separately. No accumulated-period or pooled-strategy return percentages are displayed.

---

## 1. Executive Scrutiny Verdict (Honest Assessment of Every Idea)

Per your explicit request to scrutinize every trading idea rigorously against hard data:

1. **Your continuous bad-news + real-reversal exit (`exit_on_adverse_news_reversal`) — GENUINELY HELPED in the unconfounded May–Oct 2026 A/B test, with honest caveats:**
   - Testing `technical.ema21-trend-pullback@3.1.0` vs `@3.0.0` on identical `252` candidates (`May–Oct 2026`, `top-500`, `61,281` FinBERT articles, explicit frozen `+5m` provider-update historical receipt delay):
   - Triggered **13** `adverse_news_reversal_exit` exits: **10 saved money**, **1 tied (\$0.00)**, and **only 2 gave back small gains** (`DINO -\$154.90`, `TWLO -\$308.66`).
   - Direct 13-trade savings were **+\$1,410.99** (`83.3%` non-tie hit rate), **Max Drawdown fell from `6.13%` to `5.51%`**, and worst month (`2026-06`) improved from **`-4.29%` to `-3.00%`** MTM.
   - **Honest caveats:** (a) Sample size is **`N = 13` triggered exits** over 6 months — encouraging, not yet statistically conclusive across multiple market cycles; (b) **it cannot stop unscheduled overnight gaps** (`FDX` gapped `-21%` overnight on `2026-06-02` for `-\$2,050.80` = `4.1R` on BOTH `@3.0.0` and `@3.1.0`); (c) historical May–Oct 2026 articles carry `2026-12-06` FinBERT classification timestamps, so this historical backtest relies on the frozen `+5m` provider-update-time assumption (`catalyst_receipt_delay_minutes: 5`), whereas paper/live enforces actual observed receipt times.

2. **`technical.bollinger-squeeze-breakout@1.1.0` (proven 10-bar hold + 52w-high rank + pre-earnings + fill-day stop + opening-gap guards) — STRONGEST UPGRADE OF THIS CHECKPOINT:**
   - **In `2023` (`top-150`):** Cut **Max Drawdown nearly in half (`5.54% -> 2.86%`)**, cut worst month from **`-2.79% -> -0.95%`**, lifted win rate from **`35.3% -> 45.8%`** (`22W/26L` vs `24W/44L`), and eliminated the `-\$942.85` `NIO` gap blowup (`16` adverse-gap and `7` chase-gap opens blocked; `3` fill-day stops caught intraday reversals).
   - **In `May–Oct 2026` (`top-500`):** Beat `bollinger@2.0.0` on **Max Drawdown (`5.62%` vs `6.32%`)** and positive MTM months (`4/6` vs `3/6`), though `2026-06` (`-3.92%` MTM, `8` fill-day stops) was rougher than `@2.0.0`'s `-2.37%`. Keeping `max_hold_bars: 10` without `@2.0.0`'s slow trailing stop was clearly the right call.

3. **`technical.ema21-trend-pullback@3.0.0` (Stage-2 `SMA200` + `EMA20>50`, `CLV >= 0.65`, `RVOL >= 1.1`, 52w-high rank, `1.5x ATR` stop, gap guards, fill-day stop) — MAJOR RISK REDUCTION, BUT STILL NEGATIVE IN `2023`:**
   - **What it fixed:** Eliminated alphabetical bias (`A–F` dropped from `69.1%` on `@1.1.0` to `34.7%` in `2026` and `35.7%` in `2023`), cut `2023` Max Drawdown from **`21.24% -> 14.42%`**, and cut `2026` Max Drawdown from **`12.26%` (`@2.0.0`) / `8.21%` (`@1.1.0`) down to `6.13%` (`5.51%` with news exit)**.
   - **What it did NOT fix (brutal honesty):** `ema21@3.0.0` **still struggled in `2023`** (`4/12` positive MTM months, `35W/80L = 30.4%` win rate, `14.42%` Max DD, `-6.55%` in Aug 2023 and `-4.24%` in Apr 2023). Two concrete causes:
     1. **Structural narrow-breadth chop in `2023`:** Cap-weighted `SPY`/`QQQ` stayed above their rising 50-day SMAs during `Apr` and `Aug 2023` while equal-weight breadth deteriorated, repeatedly whipsawing broad-universe EMA-21 pullbacks.
     2. **Missing `2023` historical earnings calendar:** `2023` had no earnings table loaded, so two worst losses were unblocked overnight earnings gaps (`GNRC -\$1,783.99` on `2023-08-03`, `SPOT -\$1,008.71` on `2023-07-26`). Even excluding those two trades, `2023` EMA-21 was still modestly negative — confirming **EMA-21 pullback is a strong broad-bull strategy (`2026`), NOT an all-weather strategy in narrow/choppy regimes (`2023`)** like `bollinger@1.1.0` or `rubber-band@2.0.0`.

---

## 2. Batch 1: `2023` (`top-150`, Holdout-Isolated, `news.enabled: false`, No 2023 Earnings Calendar)

- **Derived Daily Dataset:** `4127d911ee6029fbdafd787f6c9daf9a458144f8eb548595fc3317b7d34234c2` (`< 2024-01-01T05:00:00Z`)
- **Frozen Screen:** `swing-adr25-top150-20230101-20231231` (`523/523` tickers succeeded, `0` failed, `EconomicResultsComplete: true`)

### 2A. `technical.ema21-trend-pullback@1.1.0` (Prior Baseline — `c2-top150-2023-ema21-1.1.0`)
- **Max Drawdown:** `21.24%` | **Closed Trades:** `233` (`65W / 168L`, `27.9%` WR) | **Positive MTM Months:** `3/12` | **A–F Share:** `55.8%` | **Worst Single Trade:** `ENVX -\$1,232.66`

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2023-01 | 20 | \$100,000.00 | -\$2,040.12 | -2.04% | -\$2,510.00 | -2.51% | 10 | 2/8 |
| 2023-02 | 19 | \$97,959.88 | -\$5,269.58 | -5.38% | -\$4,951.18 | -5.05% | 31 | 3/28 |
| 2023-03 | 23 | \$92,690.30 | -\$628.64 | -0.68% | -\$1,337.80 | -1.44% | 18 | 4/14 |
| 2023-04 | 19 | \$92,061.66 | -\$6,836.15 | -7.43% | -\$6,193.54 | -6.73% | 29 | 4/25 |
| 2023-05 | 22 | \$85,225.51 | +\$1,415.53 | +1.66% | +\$1,123.89 | +1.32% | 29 | 12/17 |
| 2023-06 | 21 | \$86,641.04 | +\$2,837.93 | +3.28% | +\$1,059.34 | +1.22% | 24 | 10/14 |
| 2023-07 | 20 | \$89,478.97 | -\$337.04 | -0.38% | +\$135.22 | +0.15% | 32 | 14/18 |
| 2023-08 | 23 | \$89,141.94 | -\$6,356.31 | -7.13% | -\$5,299.69 | -5.95% | 27 | 4/23 |
| 2023-09 | 20 | \$82,785.63 | -\$3,687.76 | -4.45% | -\$2,928.38 | -3.54% | 15 | 1/14 |
| 2023-10 | 22 | \$79,097.86 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-11 | 21 | \$79,097.86 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-12 | 20 | \$79,097.86 | +\$2,127.49 | +2.69% | +\$3,018.21 | +3.82% | 18 | 11/7 |

### 2B. `technical.ema21-trend-pullback@3.0.0` (NEW — `c4-2023-ema21-3.0.0`)
- **Max Drawdown:** **`14.42%`** (`-6.82` pp vs `@1.1.0`) | **Closed Trades:** `115` (`35W / 80L`, `30.4%` WR) | **Positive MTM Months:** `4/12` | **A–F Share:** `35.7%`
- **Guard Activity:** `17` `open_gap_adverse_exceeded`, `15` `open_gap_chase_exceeded`, `1` fill-day stop | **Worst Single Trade:** `GNRC -\$1,783.99` (unblocked Q2 earnings gap; no 2023 earnings calendar)

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2023-01 | 20 | \$100,000.00 | -\$1,078.70 | -1.08% | -\$1,264.80 | -1.26% | 5 | 0/5 |
| 2023-02 | 19 | \$98,921.30 | -\$1,506.26 | -1.52% | -\$1,543.61 | -1.56% | 13 | 2/11 |
| 2023-03 | 23 | \$97,415.03 | -\$967.66 | -0.99% | -\$1,482.98 | -1.52% | 9 | 1/8 |
| 2023-04 | 19 | \$96,447.37 | -\$4,091.97 | -4.24% | -\$3,364.29 | -3.49% | 14 | 2/12 |
| 2023-05 | 22 | \$92,355.40 | +\$3,335.80 | +3.61% | +\$3,547.39 | +3.84% | 12 | 5/7 |
| 2023-06 | 21 | \$95,691.20 | +\$596.96 | +0.62% | -\$174.00 | -0.18% | 6 | 2/4 |
| 2023-07 | 20 | \$96,288.16 | +\$4,884.67 | +5.07% | +\$4,286.66 | +4.45% | 23 | 13/10 |
| 2023-08 | 23 | \$101,172.83 | -\$6,629.08 | -6.55% | -\$6,300.42 | -6.23% | 13 | 1/12 |
| 2023-09 | 20 | \$94,543.74 | -\$3,358.02 | -3.55% | -\$2,702.69 | -2.86% | 10 | 2/8 |
| 2023-10 | 22 | \$91,185.72 | -\$32.89 | -0.04% | +\$151.57 | +0.17% | 1 | 1/0 |
| 2023-11 | 21 | \$91,152.83 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-12 | 20 | \$91,152.83 | +\$2,606.56 | +2.86% | +\$1,278.49 | +1.40% | 9 | 6/3 |

### 2C. `technical.bollinger-squeeze-breakout@1.0.0` (Prior Baseline — `c2-top150-2023-bollinger-1.0.0`)
- **Max Drawdown:** `5.54%` | **Closed Trades:** `68` (`24W / 44L`, `35.3%` WR) | **Positive MTM Months:** `4/12` | **Worst Single Trade:** `NIO -\$942.85`

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2023-01 | 20 | \$100,000.00 | -\$770.78 | -0.77% | -\$690.13 | -0.69% | 3 | 0/3 |
| 2023-02 | 19 | \$99,229.22 | -\$2,767.47 | -2.79% | -\$2,848.13 | -2.87% | 10 | 1/9 |
| 2023-03 | 23 | \$96,461.75 | -\$267.53 | -0.28% | -\$267.53 | -0.28% | 1 | 0/1 |
| 2023-04 | 19 | \$96,194.22 | -\$1,023.87 | -1.06% | -\$1,036.88 | -1.08% | 5 | 1/4 |
| 2023-05 | 22 | \$95,170.34 | +\$124.94 | +0.13% | +\$137.94 | +0.14% | 12 | 4/8 |
| 2023-06 | 21 | \$95,295.28 | +\$2,976.98 | +3.12% | +\$2,146.06 | +2.25% | 5 | 3/2 |
| 2023-07 | 20 | \$98,272.26 | +\$2,484.59 | +2.53% | +\$3,420.38 | +3.48% | 17 | 9/8 |
| 2023-08 | 23 | \$100,756.85 | -\$782.65 | -0.78% | -\$887.52 | -0.88% | 5 | 1/4 |
| 2023-09 | 20 | \$99,974.20 | -\$959.46 | -0.96% | -\$959.46 | -0.96% | 4 | 1/3 |
| 2023-10 | 22 | \$99,014.74 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-11 | 21 | \$99,014.74 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-12 | 20 | \$99,014.74 | +\$2,773.73 | +2.80% | +\$2,878.03 | +2.91% | 6 | 4/2 |

### 2D. `technical.bollinger-squeeze-breakout@1.1.0` (NEW — `c4-2023-bollinger-1.1.0`)
- **Max Drawdown:** **`2.86%`** (`-2.68` pp vs `@1.0.0`!) | **Closed Trades:** `48` (`22W / 26L`, **`45.8%` WR**) | **Positive MTM Months:** `4/12` | **Worst Month:** **`-0.95%`** (vs `-2.79%`)
- **Guard Activity:** `16` `open_gap_adverse_exceeded`, `7` `open_gap_chase_exceeded`, `3` fill-day stops | **Worst Single Trade:** `NET -\$743.86`

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2023-01 | 20 | \$100,000.00 | -\$577.06 | -0.58% | -\$909.08 | -0.91% | 4 | 0/4 |
| 2023-02 | 19 | \$99,422.94 | -\$827.51 | -0.83% | -\$495.49 | -0.50% | 3 | 1/2 |
| 2023-03 | 23 | \$98,595.43 | -\$277.19 | -0.28% | -\$277.19 | -0.28% | 1 | 0/1 |
| 2023-04 | 19 | \$98,318.25 | -\$748.99 | -0.76% | -\$762.26 | -0.78% | 4 | 1/3 |
| 2023-05 | 22 | \$97,569.26 | +\$1,120.20 | +1.15% | +\$1,133.47 | +1.16% | 9 | 4/5 |
| 2023-06 | 21 | \$98,689.46 | +\$1,719.05 | +1.74% | +\$1,349.64 | +1.37% | 3 | 2/1 |
| 2023-07 | 20 | \$100,408.51 | +\$3,403.31 | +3.39% | +\$3,880.75 | +3.86% | 12 | 8/4 |
| 2023-08 | 23 | \$103,811.82 | -\$412.40 | -0.40% | -\$520.43 | -0.50% | 4 | 1/3 |
| 2023-09 | 20 | \$103,399.42 | -\$983.69 | -0.95% | -\$983.69 | -0.95% | 4 | 1/3 |
| 2023-10 | 22 | \$102,415.73 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-11 | 21 | \$102,415.73 | +\$0.00 | +0.00% | +\$0.00 | +0.00% | 0 | 0/0 |
| 2023-12 | 20 | \$102,415.73 | +\$3,483.12 | +3.40% | +\$3,950.36 | +3.86% | 4 | 4/0 |

---

## 3. Batch 2: `May–Oct 2026` (`top-500`, `61,281` FinBERT News + `EarningsCalendarEvents`)

- **Frozen Screen:** `swing-adr25-top500-20260501-20261030` (`618/618` tickers succeeded, `0` failed, `EconomicResultsComplete: true`, `2026-05-01` to `2026-10-30`)

### 3A. `technical.ema21-trend-pullback@1.1.0` (Prior Baseline — `c1-ema21-1.1.0-cash5-may-oct-2026`)
- **Max Drawdown:** `8.21%` | **Closed Trades:** `230` (`93W / 137L`, `40.4%` WR) | **Positive MTM Months:** `4/6` | **A–F Share:** **`69.1%`** (`A–F -\$7,117.18` vs `G–Z +\$15,468.10`)

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-05 | 20 | \$100,000.00 | +\$1,129.48 | +1.13% | -\$497.91 | -0.50% | 44 | 14/30 |
| 2026-06 | 21 | \$101,129.48 | +\$1,230.67 | +1.22% | +\$790.55 | +0.78% | 42 | 16/26 |
| 2026-07 | 22 | \$102,360.15 | -\$3,653.20 | -3.57% | -\$1,827.90 | -1.79% | 36 | 14/22 |
| 2026-08 | 21 | \$98,706.95 | +\$4,828.31 | +4.89% | +\$4,350.74 | +4.41% | 29 | 15/14 |
| 2026-09 | 21 | \$103,535.26 | -\$4,599.98 | -4.44% | -\$4,757.75 | -4.60% | 39 | 10/29 |
| 2026-10 | 22 | \$98,935.28 | +\$9,132.50 | +9.23% | +\$10,288.19 | +10.40% | 40 | 24/16 |

### 3B. `technical.ema21-trend-pullback@2.0.0` (Prior V2 — `c1-ema21-2.0.0-may-oct-2026`)
- **Max Drawdown:** `12.26%` | **Closed Trades:** `233` (`85W / 148L`, `36.5%` WR) | **Positive MTM Months:** `2/6` | **A–F Share:** `35.6%`

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-05 | 20 | \$100,000.00 | +\$6,077.42 | +6.08% | +\$5,659.22 | +5.66% | 42 | 15/27 |
| 2026-06 | 21 | \$106,077.42 | -\$510.92 | -0.48% | -\$135.75 | -0.13% | 46 | 20/26 |
| 2026-07 | 22 | \$105,566.49 | -\$4,154.36 | -3.94% | -\$4,722.39 | -4.47% | 34 | 9/25 |
| 2026-08 | 21 | \$101,412.14 | -\$1,122.08 | -1.11% | -\$1,007.12 | -0.99% | 28 | 11/17 |
| 2026-09 | 21 | \$100,290.06 | -\$3,782.26 | -3.77% | -\$3,854.92 | -3.84% | 44 | 10/34 |
| 2026-10 | 22 | \$96,507.80 | +\$3,469.86 | +3.60% | +\$4,326.71 | +4.48% | 39 | 20/19 |

### 3C. `technical.ema21-trend-pullback@3.0.0` (NEW Control — `c4-2026-ema21-3.0.0`, `news.enabled: false`)
- **Max Drawdown:** **`6.13%`** | **Closed Trades:** `121` (`56W / 65L`, **`46.3%` WR**) | **Positive MTM Months:** `3/6` | **A–F Share:** `34.7%` (`A–F +\$5,348.87`, `G–Z +\$2,947.33`)
- **Guard Activity:** `35` `open_gap_adverse_exceeded`, `12` `open_gap_chase_exceeded`, `4` `upcoming_earnings_blackout`, `1` fill-day stop | **Worst Single Trade:** `FDX -\$2,050.80` (unscheduled `-21%` overnight gap on `2026-06-02`)

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-05 | 20 | \$100,000.00 | +\$8,803.23 | +8.80% | +\$3,157.87 | +3.16% | 25 | 9/16 |
| 2026-06 | 21 | \$108,803.23 | -\$4,668.07 | -4.29% | -\$472.75 | -0.43% | 26 | 12/14 |
| 2026-07 | 22 | \$104,135.15 | -\$510.63 | -0.49% | +\$802.86 | +0.77% | 19 | 11/8 |
| 2026-08 | 21 | \$103,624.52 | -\$470.29 | -0.45% | -\$96.14 | -0.09% | 13 | 7/6 |
| 2026-09 | 21 | \$103,154.23 | +\$821.61 | +0.80% | -\$168.32 | -0.16% | 17 | 6/11 |
| 2026-10 | 22 | \$103,975.84 | +\$4,852.52 | +4.67% | +\$5,070.68 | +4.88% | 21 | 11/10 |

### 3D. `technical.ema21-trend-pullback@3.1.0` (NEW Unconfounded News-Reversal Exit A/B — `c4-2026-ema21-3.1.0-news`)
- **Identical `252` candidates and identical entry rules to `@3.0.0`** — differs **ONLY** by `exit_on_adverse_news_reversal: true` (`FinBERT <= -0.55`, `24h` post-entry, `price_below_entry_or_prior_low`, frozen `+5m` historical receipt delay).
- **Max Drawdown:** **`5.51%`** (`-0.62` pp vs `@3.0.0`) | **Closed Trades:** `123` (`56W / 67L`, `45.5%` WR) | **Positive MTM Months:** `3/6` | **Adverse-News Reversal Exits:** **`13`**

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-05 | 20 | \$100,000.00 | +\$9,047.76 | +9.05% | +\$3,376.72 | +3.38% | 25 | 8/17 |
| 2026-06 | 21 | \$109,047.76 | -\$3,271.82 | -3.00% | +\$942.41 | +0.86% | 29 | 14/15 |
| 2026-07 | 22 | \$105,775.94 | -\$293.00 | -0.28% | +\$1,025.58 | +0.97% | 18 | 10/8 |
| 2026-08 | 21 | \$105,482.94 | -\$504.26 | -0.48% | -\$126.34 | -0.12% | 13 | 7/6 |
| 2026-09 | 21 | \$104,978.68 | +\$626.11 | +0.60% | +\$22.43 | +0.02% | 18 | 6/12 |
| 2026-10 | 22 | \$105,604.79 | +\$6,885.55 | +6.52% | +\$6,706.65 | +6.35% | 20 | 11/9 |

#### Complete Trade-by-Trade Audit of All 13 `adverse_news_reversal_exit` Triggers (`@3.1.0` vs `@3.0.0`)

| Ticker | Entry Date (NY) | News Exit Date (NY) | `@3.1.0` PnL | Control Exit Date & Reason | `@3.0.0` PnL | Direct Delta | Verdict |
|---|---|---|---:|---|---:|---:|---|
| VLO | 2026-05-02 | 2026-05-05 | -\$69.52 | 2026-05-07 (`stop_loss`) | -\$426.48 | **+\$356.96** | Saved full stop |
| DINO | 2026-05-05 | 2026-05-16 | -\$123.18 | 2026-05-20 (`max_hold_bars`) | +\$31.72 | -\$154.90 | Early exit on recovery |
| FANG | 2026-05-05 | 2026-05-07 | -\$523.75 | 2026-05-07 (`stop_loss`) | -\$552.94 | **+\$29.19** | Slight slippage savings |
| VLO | 2026-05-19 | 2026-05-28 | -\$272.46 | 2026-05-28 (`stop_loss`) | -\$272.46 | \$0.00 | Tie (same exit bar) |
| ODFL | 2026-06-03 | 2026-06-12 | +\$441.15 | 2026-06-18 (`max_hold_bars`) | +\$165.35 | **+\$275.79** | Locked profit on reversal |
| CHRW | 2026-06-11 | 2026-06-17 | -\$2.92 | 2026-06-24 (`stop_loss`) | -\$182.72 | **+\$179.79** | Exited flat before stop |
| JBHT | 2026-07-02 | 2026-07-08 | -\$434.41 | 2026-07-08 (`stop_loss`) | -\$472.08 | **+\$37.67** | Modest open savings |
| OKTA | 2026-07-16 | 2026-07-22 | -\$412.03 | 2026-07-22 (`stop_loss`) | -\$571.94 | **+\$159.91** | Beat full stop |
| DE | 2026-09-02 | 2026-09-10 | +\$402.68 | 2026-09-18 (`max_hold_bars`) | +\$292.53 | **+\$110.15** | Locked profit on reversal |
| FTI | 2026-09-02 | 2026-09-12 | -\$405.32 | 2026-09-12 (`stop_loss`) | -\$605.17 | **+\$199.86** | Beat full stop |
| TGT | 2026-09-19 | 2026-10-01 | -\$49.07 | 2026-10-06 (`max_hold_bars`) | -\$312.20 | **+\$263.14** | Cut bleed early |
| TWLO | 2026-09-23 | 2026-09-29 | -\$122.82 | 2026-10-08 (`max_hold_bars`) | +\$185.84 | -\$308.66 | Early exit on recovery |
| SNOW | 2026-10-13 | 2026-10-14 | -\$267.29 | 2026-10-15 (`stop_loss`) | -\$529.38 | **+\$262.09** | Cut loss in half |

- **Direct 13-trade total:** **10 wins / 1 tie / 2 losses**, net **+\$1,410.99** direct savings; freeing occupied slots early enabled 2 additional accepted trades that contributed another **+\$2,251** of portfolio slot-recycling lift.

### 3E. `technical.bollinger-squeeze-breakout@2.0.0` (Prior V2 — `c1-bollinger-2.0.0-may-oct-2026`)
- **Max Drawdown:** `6.32%` | **Closed Trades:** `59` (`22W / 37L`, `37.3%` WR) | **Positive MTM Months:** `3/6`

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-05 | 20 | \$100,000.00 | -\$1,433.07 | -1.43% | -\$2,101.19 | -2.10% | 13 | 3/10 |
| 2026-06 | 21 | \$98,566.93 | -\$2,336.80 | -2.37% | -\$2,790.65 | -2.83% | 17 | 5/12 |
| 2026-07 | 22 | \$96,230.13 | -\$577.56 | -0.60% | +\$544.41 | +0.57% | 5 | 2/3 |
| 2026-08 | 21 | \$95,652.58 | +\$1,700.98 | +1.78% | +\$1,700.98 | +1.78% | 10 | 5/5 |
| 2026-09 | 21 | \$97,353.56 | +\$1,717.09 | +1.76% | +\$1,657.82 | +1.70% | 5 | 2/3 |
| 2026-10 | 22 | \$99,070.65 | +\$3,558.95 | +3.59% | +\$2,877.88 | +2.90% | 9 | 5/4 |

### 3F. `technical.bollinger-squeeze-breakout@1.1.0` (NEW — `c4-2026-bollinger-1.1.0`)
- **Max Drawdown:** **`5.62%`** (`-0.70` pp vs `@2.0.0`) | **Closed Trades:** `46` (`18W / 28L`, `39.1%` WR) | **Positive MTM Months:** **`4/6`**
- **Guard Activity:** `11` `open_gap_adverse_exceeded`, `7` `open_gap_chase_exceeded`, `3` `upcoming_earnings_blackout`, `8` fill-day stops | **Worst Single Trade:** `CIEN -\$999.44`

| Month (NY) | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Closed | W/L |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 2026-05 | 20 | \$100,000.00 | +\$2,434.72 | +2.43% | +\$707.08 | +0.71% | 9 | 3/6 |
| 2026-06 | 21 | \$102,434.72 | -\$4,020.23 | -3.92% | -\$3,452.50 | -3.37% | 12 | 2/10 |
| 2026-07 | 22 | \$98,414.50 | -\$337.87 | -0.34% | +\$822.05 | +0.84% | 5 | 3/2 |
| 2026-08 | 21 | \$98,076.63 | +\$749.24 | +0.76% | +\$749.24 | +0.76% | 7 | 3/4 |
| 2026-09 | 21 | \$98,825.88 | +\$2,248.97 | +2.28% | +\$2,596.63 | +2.63% | 5 | 3/2 |
| 2026-10 | 22 | \$101,074.84 | +\$2,624.87 | +2.60% | +\$1,619.87 | +1.60% | 8 | 4/4 |

---

## 4. Verification & Evidence Trail

- **Checkpoint A Engineering Verification (Risk-Based Tier 2 Component Checkpoint):**
  - Release build (`dotnet build src/TradingFlow.Tests/TradingFlow.Tests.csproj -c Release --no-restore -m:1 /p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)** across all 16 projects.
  - Focused Release test suites: **221/221 passed** (`17/17` in `ExecutionGuardsAndNewsReversalTests` covering opening-gap guard long/short, fill-day stop-only non-TP, `DeterministicExecutionSimulator` participation cap + anti-zombie-re-entry + Step 3 remainder cancellation, `ReceivedAt`/`UpdatedAt`/frozen historical receipt-delay causality, pre-market `07:00 NY` ignore, `FineExecutionTiming.DailyExit`, `LiveRunner` continuous same-day monitoring + catalyst-outage fail-safe, short EMA-21 `swing_high` stops, and `RunConfigWriter` round-trip; plus `StrategyArtifactCatalogTests` `7/7`, `BacktestSimulationCharacterizationTests` `32/32`, `FineExecution`, `DecisionHour`, `LiveRunner`, `Checkpoint1`, `Checkpoint2`, `SwingCausalityAndMethodTests`).
  - Dual independent reviews: **Plan & Execution Reviewer = APPROVE**, **Senior Engineer / Code & Design Reviewer = APPROVE**.
  - Release site deployment: `C:\project\tradingflow-site\update-site.ps1` succeeded, `http://127.0.0.1:10088/health` returned `ok` (`TradingFlow.Web`), FinBERT sidecar started on `127.0.0.1:8088`, and `TradingFlow.PaperExperiment` (`PID 1140`) remained running untouched.
- **Checkpoint B Official CLI Result Artifacts (`V:\tf\r\research-starts\`):**
  - `c4-2026-ema21-3.0.0`: `cli-backtest-04163a060254620c41140140b7974d9af5238772e717f163ec08b73ee26b503a\e9d70ba564834ff2b52c9f9fda8c6192\result.json`
  - `c4-2026-ema21-3.1.0-news`: `cli-backtest-1bc36d3594a3d9f855eee86c75dbc53249f82f7515222e06f427200d83346d63\e8be690736ec4459b3f34ac46d77b00b\result.json`
  - `c4-2026-bollinger-1.1.0`: `cli-backtest-12eda98bc2eccbdb6079d9c80e3fd52f7ec0f809c7a5571b286ed438d8b3659a\ef528dfc28b742a6abf0dbe69a4469c5\result.json`
  - `c4-2023-ema21-3.0.0`: `cli-backtest-a680a6167a8d8d2abf62f99fa40ea2cbc8006e1831eb7b0b9fd6055f67a3e95b\b81b2c37cc77499a905902c2cedd72da\result.json`
  - `c4-2023-bollinger-1.1.0`: `cli-backtest-7ee118bd4072ba595f1d8ce1df6b4f4e816764a09d27d1f7b18aa44fb8628b4f\f9ee908894ff41dca0cc127ef96d1383\result.json`

## 5. Concrete Next Recommendations (Awaiting User Approval)

1. **Test `bollinger@1.1.0` on `2020` & `2022` (`top-150`)** to verify whether its `2.86%` Max DD breakthrough in `2023` holds across bear (`2022`) and high-volatility (`2020`) regimes — and test adding `exit_on_adverse_news_reversal: true` to `bollinger@1.1.0` on `May–Oct 2026`.
2. **Tighten single-position notional cap (`max_position_notional_pct: 12%` vs `20%`)** if you want to bound unscheduled `-20%` overnight shock gaps like `FDX -\$2,051` (`4.1R`).
3. **Do NOT promote `ema21@3.0.0` for all-weather use yet:** its `14.42%` Max DD in `2023` shows it needs either an **equal-weight market-breadth gate** (e.g., `RSP` or `% of universe > SMA50`) or restriction to broad-breadth bull regimes, whereas **`bollinger@1.1.0` and `rubber-band@2.0.0`** remain the far cleaner, lower-drawdown candidates.
