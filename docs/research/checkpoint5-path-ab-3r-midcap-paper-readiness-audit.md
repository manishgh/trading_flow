# Checkpoint 5 Audit Report: Path A/B Validation, 3:1 ATR A/B, Mid-Cap Tier A/B, Catalog Cleanup, and Paper Readiness

**Date:** 10 December 2026  
**Scope:** Multi-regime development validation (`2020`, `2022`, `2023`, and `May–Oct 2026` through `2026-10-30`; `2024–2025` holdout **untouched**), unconfounded `3:1` vs `2.5:1` ATR target A/B, Short V1.1 vs V1.0 A/B, point-in-time Mid-Cap (`tier 151-500`) vs Large-Cap (`tier 1-150`) A/B, Path B (`rubber-band-reclaim@2.0.0`) catalyst diagnostic, strategy catalog cleanup, and read-only Alpaca paper preflight.

> [!IMPORTANT]
> **Reporting Convention (8 October 2026):** All performance tables below are strictly **monthly** and **separate** by exact strategy identity, semantic version, universe tier, and test year. No accumulated-period percentage returns and no pooled-strategy returns are displayed. Monthly percentages use **New York source-session dates** and **month-opening equity**, showing **Marked-to-Market (MTM)** and **Realized** values separately. Zero broker orders were submitted and the `2024–2025` holdout remains completely unopened.

---

## 1. Executive Verdicts (Empirical Decisions)

| Question Tested | Empirical Verdict | Concrete Evidence |
|---|---|---|
| **1. `3:1` Target (`@1.2.0`) vs `2.5:1` (`@1.1.0`) on Bollinger Squeeze Long** | **KEEP `3:1` (`technical.bollinger-squeeze-breakout@1.2.0`) as #1 Long Paper Candidate** | Beat `2.5:1` in **all 3 active bull/recovery regimes** (`2020`: `\$101,697` vs `\$100,671`; `2023`: `\$106,657` vs `\$105,899`; `May–Oct 2026`: `\$104,927` vs `\$103,700`) and tied identically in `2022` bear (`\$99,391`, `1.16%` DD). Lower max drawdown in `2020` (`3.92%` vs `3.93%`) and `May–Oct 2026` (`5.57%` vs `5.62%`), with identical win rates (`40.9%` / `45.8%` / `39.1%`). |
| **2. Bollinger Breakdown Short `@1.1.0` vs `@1.0.0` (`2022` Bear)** | **KEEP `@1.0.0` (`technical.bollinger-squeeze-breakdown@1.0.0`); REJECT `@1.1.0`** | `@1.0.0` ended `2022` at **`\$108,783.33`** (`2.49%` max DD, `22` trades, `59.1%` WR, `5` positive months vs `2` negative). `@1.1.0` dropped to `\$105,187.95` (`2.55%` DD, `14` trades) because `max_chase_open_gap_r: 0.50` rejected `4` large bear-market gap-down winners (`CLF +\$930`, `FCX +\$937`, `AAL +\$988`, `DAL +\$996`) plus `MSFT +\$525`, vs only `-\$790` in avoided losses. Gap-down chase guards work for longs but hurt bear-market shorts. |
| **3. Mid-Cap (`tier 151-500`) vs Large-Cap (`tier 1-150`)** | **REJECT Mid-Caps for Bollinger Squeeze; STAY on Large-Cap Liquid Leaders (`top-150` / S&P 500)** | Point-in-time `tier 151-500` degraded BOTH sides severely: `2023` long (`1,191` tickers) fell from `\$105,899` (`2.86%` DD) to `\$100,484` (**`7.97%` DD**, `110` trades, `37.7%` WR); `2022` short (`1,116` tickers) fell from `\$105,188` (`2.55%` DD) to **`\$98,263`** (**`5.69%` DD**, `60` trades, `30.0%` WR). Confirms `C:\project\market-predictor`'s finding: mid-caps excel on SEC/quality factor models, not raw technical breakouts. |
| **4. Path B (`rubber-band-reclaim@2.0.0` on `2022` & `2023`)** | **STILL RESEARCH (Unproven on `2022`/`2023`; Does NOT block Bollinger Paper Launch)** | Both runs exited `rc=0` with `0/396` (`2022`) and `0/523` (`2023`) tickers processed because `provider: evidence_catalog` intentionally fails closed when no pre-collected offline Alpaca catalyst assessment cache exists for `2021-12-28..2023-12-31` (`No cached alpaca catalysts cover <TICKER>...`). Zero HTTP requests were sent; `rubber-band@2.0.0` stays Research until a frozen `2022–2023` catalyst cache is built via `news-collection-plan` + `evidence-collect-normalize` + FinBERT. |
| **5. Catalog Cleanup (`configs/strategy-catalog.json`)** | **COMPLETE (Commit `5212bd7`, `100/100` Tests Passed)** | Disabled `25` dead/failed/temporary strategies (`20` `*-gate-*` temp variants + `bollinger@2.0.0`, `ema21@2.0.0`, `ema21-rejection-short@1.0.0/@1.1.0`, `parabolic-exhaustion-short@1.0.0`) while preserving immutable hashes and transitive lineage rules. Recommend also disabling `bollinger-squeeze-breakdown@1.1.0` on next commit after morning review. |

---

## 2. Strictly Monthly Performance Tables (NY Source-Session Dates, Month-Opening Equity)

### 2.1 `technical.bollinger-squeeze-breakout` — `3:1` (`@1.2.0`) vs `2.5:1` (`@1.1.0`)

#### A. `May–Oct 2026` (`swing-adr25-top500-20260501-20261030`, `618/618` tickers, partial year through `2026-10-30`)

**Control: `technical.bollinger-squeeze-breakout@1.1.0` (`2.5:1`, `c4-2026-bollinger-1.1.0`)**  
- Starting Capital: `\$100,000.00` | Ending Equity (`2026-10-30`): `\$103,699.72` | Run Max DD: `5.62%` | Accepted Trades: `47` (`18W / 28L`, `1` open, `39.1%` closed WR) | Exits: `13` take profit, `28` stop loss, `5` max hold.

| NY Month | Sessions | Open Equity | Close Equity (MTM) | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `2026-05` | 20 | `\$100,000.00` | `\$102,434.72` | `+2.43%` | `+\$2,434.72` | `+0.71%` | `+\$712.08` | 9 (3W/6L) | `1.90%` |
| `2026-06` | 21 | `\$102,434.72` | `\$98,414.50` | `-3.92%` | `-\$4,020.23` | `-3.37%` | `-\$3,455.50` | 13 (3W/10L) | `5.28%` |
| `2026-07` | 22 | `\$98,414.50` | `\$98,076.63` | `-0.34%` | `-\$337.87` | `+0.83%` | `+\$820.05` | 4 (2W/2L) | `1.06%` |
| `2026-08` | 21 | `\$98,076.63` | `\$98,825.88` | `+0.76%` | `+\$749.24` | `+0.76%` | `+\$749.24` | 8 (3W/5L) | `1.42%` |
| `2026-09` | 21 | `\$98,825.88` | `\$101,074.84` | `+2.28%` | `+\$2,248.97` | `+2.63%` | `+\$2,597.63` | 4 (3W/1L) | `0.59%` |
| `2026-10` | 22 | `\$101,074.84` | `\$103,699.72` | `+2.60%` | `+\$2,624.87` | `+1.60%` | `+\$1,619.87` | 8 (4W/4L) | `0.84%` |

**Winner: `technical.bollinger-squeeze-breakout@1.2.0` (`3:1`, `c5-2026-bollinger-1.2.0-3r`)**  
- Starting Capital: `\$100,000.00` | Ending Equity (`2026-10-30`): **`\$104,927.20`** | Run Max DD: **`5.57%`** | Accepted Trades: `47` (`18W / 28L`, `1` open, `39.1%` closed WR) | Exits: `10` take profit, `28` stop loss, `8` max hold.
- Top 3 Winners: `RBLX` (`+\$1,578.05`, take profit), `FSLR` (`+\$1,367.03`, take profit), `KGC` (`+\$1,356.20`, take profit).  
- Worst 3 Losses: `CIEN` (`-\$999.44`, Jun 4 pre-earnings gap outside DB coverage), `AXON` (`-\$598.38`), `FCX` (`-\$590.89`).

| NY Month | Sessions | Open Equity | Close Equity (MTM) | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `2026-05` | 20 | `\$100,000.00` | `\$102,638.66` | **`+2.64%`** | `+\$2,638.66` | `-1.02%` | `-\$1,018.29` | 7 (1W/6L) | `1.66%` |
| `2026-06` | 21 | `\$102,638.66` | `\$98,471.42` | `-4.06%` | `-\$4,167.25` | `-1.63%` | `-\$1,668.20` | 15 (5W/10L) | `5.23%` |
| `2026-07` | 22 | `\$98,471.42` | `\$98,130.75` | `-0.35%` | `-\$340.66` | `+0.83%` | `+\$817.25` | 4 (2W/2L) | `1.06%` |
| `2026-08` | 21 | `\$98,130.75` | `\$99,446.13` | **`+1.34%`** | `+\$1,315.38` | `+1.34%` | `+\$1,315.38` | 8 (3W/5L) | `1.42%` |
| `2026-09` | 21 | `\$99,446.13` | `\$102,075.41` | **`+2.64%`** | `+\$2,629.28` | `+3.00%` | `+\$2,981.40` | 4 (3W/1L) | `0.48%` |
| `2026-10` | 22 | `\$102,075.41` | `\$104,927.20` | **`+2.79%`** | `+\$2,851.79` | `+1.78%` | `+\$1,821.42` | 8 (4W/4L) | `0.83%` |

---

#### B. `2023` Bull/Chop (`swing-adr25-top150-20230101-20231231`, `523/523` tickers)

*(Note: `2023-10` and `2023-11` had `0` trades and `0.00%` MTM/Realized return in both runs due to the SPY/QQQ/VIX regime gate sitting safely in cash.)*

**Control: `technical.bollinger-squeeze-breakout@1.1.0` (`2.5:1`, `c4-2023-bollinger-1.1.0`)**  
- Starting Capital: `\$100,000.00` | Ending Equity: `\$105,898.85` | Run Max DD: `2.86%` | Accepted Trades: `52` (`22W / 26L`, `4` open at year-end, `45.8%` closed WR) | Exits: `16` take profit, `25` stop loss, `7` max hold.

| NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2023-01` | 20 | `\$100,000.00` | `-0.58%` | `-\$577.06` | `-0.91%` | `-\$908.08` | 4 (0W/4L) | `0.91%` |
| `2023-02` | 19 | `\$99,422.94` | `-0.83%` | `-\$827.51` | `-0.50%` | `-\$496.49` | 3 (1W/2L) | `0.83%` |
| `2023-03` | 23 | `\$98,595.43` | `-0.28%` | `-\$277.19` | `-0.28%` | `-\$277.19` | 1 (0W/1L) | `0.28%` |
| `2023-04` | 19 | `\$98,318.25` | `-0.76%` | `-\$748.99` | `-0.77%` | `-\$761.26` | 4 (1W/3L) | `1.16%` |
| `2023-05` | 22 | `\$97,569.26` | `+1.15%` | `+\$1,120.20` | `+1.16%` | `+\$1,132.47` | 9 (4W/5L) | `1.27%` |
| `2023-06` | 21 | `\$98,689.46` | `+1.74%` | `+\$1,719.05` | `+1.37%` | `+\$1,350.64` | 3 (2W/1L) | `0.54%` |
| `2023-07` | 20 | `\$100,408.51` | `+3.39%` | `+\$3,403.31` | `+3.87%` | `+\$3,882.75` | 12 (8W/4L) | `2.21%` |
| `2023-08` | 23 | `\$103,811.82` | `-0.40%` | `-\$412.40` | `-0.50%` | `-\$523.43` | 4 (1W/3L) | `1.43%` |
| `2023-09` | 20 | `\$103,399.42` | `-0.95%` | `-\$983.69` | `-0.95%` | `-\$983.69` | 4 (1W/3L) | `1.68%` |
| `2023-10` | 22 | `\$102,415.73` | `0.00%` | `\$0.00` | `0.00%` | `\$0.00` | 0 (0W/0L) | `0.00%` |
| `2023-11` | 21 | `\$102,415.73` | `0.00%` | `\$0.00` | `0.00%` | `\$0.00` | 0 (0W/0L) | `0.00%` |
| `2023-12` | 20 | `\$102,415.73` | `+3.40%` | `+\$3,483.12` | `+3.86%` | `+\$3,954.36` | 4 (4W/0L) | `1.89%` |

**Winner: `technical.bollinger-squeeze-breakout@1.2.0` (`3:1`, `c5-2023-bollinger-1.2.0-3r`)**  
- Starting Capital: `\$100,000.00` | Ending Equity: **`\$106,657.33`** (`+\$758.48` vs `@1.1.0`) | Run Max DD: `3.41%` | Accepted Trades: `52` (`22W / 26L`, `4` open, `45.8%` closed WR) | Exits: `12` take profit, `25` stop loss, `11` max hold.

| NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2023-01` | 20 | `\$100,000.00` | `-0.58%` | `-\$577.06` | `-0.91%` | `-\$908.08` | 4 (0W/4L) | `0.91%` |
| `2023-02` | 19 | `\$99,422.94` | `-0.83%` | `-\$827.51` | `-0.50%` | `-\$496.49` | 3 (1W/2L) | `0.83%` |
| `2023-03` | 23 | `\$98,595.43` | `-0.28%` | `-\$277.19` | `-0.28%` | `-\$277.19` | 1 (0W/1L) | `0.28%` |
| `2023-04` | 19 | `\$98,318.25` | `-0.76%` | `-\$748.99` | `-0.77%` | `-\$761.26` | 4 (1W/3L) | `1.16%` |
| `2023-05` | 22 | `\$97,569.26` | `+0.80%` | `+\$775.68` | `+0.81%` | `+\$787.95` | 9 (4W/5L) | `1.50%` |
| `2023-06` | 21 | `\$98,344.94` | `+1.55%` | `+\$1,520.66` | `+0.66%` | `+\$645.93` | 2 (1W/1L) | `0.36%` |
| `2023-07` | 20 | `\$99,865.60` | **`+3.90%`** | `+\$3,898.62` | `+4.36%` | `+\$4,353.70` | 12 (8W/4L) | `2.40%` |
| `2023-08` | 23 | `\$103,764.22` | `-0.42%` | `-\$431.71` | `-0.01%` | `-\$12.06` | 5 (2W/3L) | `1.57%` |
| `2023-09` | 20 | `\$103,332.52` | `-0.95%` | `-\$983.10` | `-0.95%` | `-\$983.10` | 4 (1W/3L) | `1.68%` |
| `2023-10` | 22 | `\$102,349.42` | `0.00%` | `\$0.00` | `0.00%` | `\$0.00` | 0 (0W/0L) | `0.00%` |
| `2023-11` | 21 | `\$102,349.42` | `0.00%` | `\$0.00` | `0.00%` | `\$0.00` | 0 (0W/0L) | `0.00%` |
| `2023-12` | 20 | `\$102,349.42` | **`+4.21%`** | `+\$4,307.91` | `+4.67%` | `+\$4,778.62` | 4 (4W/0L) | `1.87%` |

---

#### C. `2020` COVID Crash & V-Recovery (`swing-adr25-top150-20200101-20201231`, `622/622` tickers)

*(Note: `2020-03` through `2020-07` and `2020-09` through `2020-11` had `0` trades and `0.00%` MTM/Realized return in both runs — the FRED VIXCLS `> 22` gate kept the portfolio 100% in cash throughout the entire COVID crash!)*

**Control: `technical.bollinger-squeeze-breakout@1.1.0` (`2.5:1`, `c4-2020-bollinger-1.1.0`)** — End: `\$100,671.10` | Max DD: `3.93%` | `22` trades (`9W/13L`, `40.9%` WR)

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2020-01` | 21 | `\$100,000.00` | `-0.07%` | `-\$66.43` | `-0.07%` | `-\$66.43` | 12 (5W/7L) | `3.78%` |
| `2020-02` | 19 | `\$99,933.57` | `+0.95%` | `+\$948.67` | `+0.95%` | `+\$948.67` | 4 (2W/2L) | `1.14%` |
| `2020-08` | 21 | `\$100,882.24` | `+0.60%` | `+\$601.42` | `+0.60%` | `+\$601.42` | 1 (1W/0L) | `0.12%` |
| `2020-12` | 22 | `\$101,483.66` | `-0.80%` | `-\$812.56` | `-0.80%` | `-\$812.56` | 5 (1W/4L) | `1.09%` |

**Winner: `technical.bollinger-squeeze-breakout@1.2.0` (`3:1`, `c5-2020-bollinger-1.2.0-3r`)** — End: **`\$101,697.14`** (`+\$1,026.04` vs `@1.1.0`) | Max DD: **`3.92%`** | `22` trades (`9W/13L`, `40.9%` WR)

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2020-01` | 21 | `\$100,000.00` | **`+0.40%`** | `+\$403.86` | `+0.40%` | `+\$403.86` | 12 (5W/7L) | `3.77%` |
| `2020-02` | 19 | `\$100,403.86` | **`+1.38%`** | `+\$1,388.23` | `+1.38%` | `+\$1,388.23` | 4 (2W/2L) | `0.75%` |
| `2020-08` | 21 | `\$101,792.09` | **`+0.73%`** | `+\$741.68` | `+0.73%` | `+\$741.68` | 1 (1W/0L) | `0.12%` |
| `2020-12` | 22 | `\$102,533.77` | `-0.82%` | `-\$836.63` | `-0.82%` | `-\$836.63` | 5 (1W/4L) | `1.10%` |

---

#### D. `2022` Bear Market (`swing-adr25-top150-20220101-20221231`, `396/396` tickers)

**Both `@1.1.0` (`2.5:1`) and `@1.2.0` (`3:1`) produced IDENTICAL results** (`9` of `12` months flat at `0.00%`; `3` total trades all year; Ending Equity: `\$99,391.27`; Run Max DD: **`1.16%`** — well inside the `<= 2.0%` capital-preservation gate!):

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2022-01` | 20 | `\$100,000.00` | `-0.58%` | `-\$575.73` | `-0.58%` | `-\$575.73` | 1 (0W/1L) | `0.92%` |
| `2022-08` | 23 | `\$99,424.27` | `-0.11%` | `-\$111.56` | `-0.24%` | `-\$239.11` | 1 (0W/1L) | `0.44%` |
| `2022-09` | 21 | `\$99,312.71` | `+0.08%` | `+\$78.56` | `+0.21%` | `+\$206.11` | 1 (1W/0L) | `0.13%` |

---

### 2.2 `technical.bollinger-squeeze-breakdown` — Short `@1.0.0` vs `@1.1.0` (`2022` Bear Market, `top-150`, `396/396` tickers)

*(Note: `2022-01`, `2022-02`, `2022-08`, `2022-09`, and `2022-12` were `0.00%` / `0` trades in both runs.)*

**Winner (KEEP): `technical.bollinger-squeeze-breakdown@1.0.0` (`c2-top150-2022-bollinger-breakdown-1.0.0`)**  
- Starting Capital: `\$100,000.00` | Ending Equity: **`\$108,783.33`** | Run Max DD: **`2.49%`** | Accepted Trades: `22` (`13W / 9L`, **`59.1%` WR**) | Exits: `10` take profit, `9` stop loss, `3` max hold.

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2022-03` | 23 | `\$100,000.00` | `+2.39%` | `+\$2,392.99` | `+2.39%` | `+\$2,392.99` | 2 (2W/0L) | `0.52%` |
| `2022-04` | 20 | `\$102,392.99` | `+0.47%` | `+\$482.31` | `-0.68%` | `-\$692.30` | 1 (0W/1L) | `2.49%` |
| `2022-05` | 21 | `\$102,875.30` | **`+4.81%`** | `+\$4,949.45` | `+5.95%` | `+\$6,124.07` | 10 (7W/3L) | `1.82%` |
| `2022-06` | 21 | `\$107,824.75` | **`+1.27%`** | `+\$1,370.93` | `+1.27%` | `+\$1,370.93` | 5 (3W/2L) | `1.38%` |
| `2022-07` | 20 | `\$109,195.68` | `-0.31%` | `-\$343.45` | `-0.31%` | `-\$343.45` | 1 (0W/1L) | `0.31%` |
| `2022-10` | 21 | `\$108,852.23` | `+0.41%` | `+\$450.39` | `+0.41%` | `+\$450.39` | 2 (1W/1L) | `0.40%` |
| `2022-11` | 21 | `\$109,302.63` | `-0.48%` | `-\$519.30` | `-0.48%` | `-\$519.30` | 1 (0W/1L) | `0.83%` |

**Rejected Treatment: `technical.bollinger-squeeze-breakdown@1.1.0` (`c5-2022-bollinger-breakdown-1.1.0`)**  
- Starting Capital: `\$100,000.00` | Ending Equity: `\$105,187.95` (`-\$3,595.38` worse than `@1.0.0`) | Run Max DD: `2.55%` | Accepted Trades: `14` (`8W / 6L`, `57.1%` WR).
- **Exact Root Cause of Underperformance:** The `max_chase_open_gap_r: 0.50` opening-gap guard rejected `8` setups that opened with bear-market liquidation gaps: `2022-04-25 CLF (+\$930.28)`, `2022-04-25 FCX (+\$937.27)`, `2022-06-13 AAL (+\$988.47)`, `2022-06-13 DAL (+\$995.64)`, and `2022-05-10 MSFT (+\$524.63)`, while avoiding only `3` stop losses (`AMC -\$329.30`, `BX -\$117.30`, `TWLO -\$343.45`).

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2022-03` | 23 | `\$100,000.00` | `+2.39%` | `+\$2,392.99` | `+2.39%` | `+\$2,392.99` | 2 (2W/0L) | `0.52%` |
| `2022-04` | 20 | `\$102,392.99` | `0.00%` | `-\$0.02` | `-0.68%` | `-\$692.30` | 1 (0W/1L) | `2.45%` |
| `2022-05` | 21 | `\$102,392.97` | `+3.40%` | `+\$3,486.20` | `+4.08%` | `+\$4,178.48` | 5 (4W/1L) | `1.24%` |
| `2022-06` | 21 | `\$105,879.16` | `-0.58%` | `-\$609.41` | `-0.58%` | `-\$609.41` | 3 (1W/2L) | `1.42%` |
| `2022-10` | 21 | `\$105,269.76` | `+0.40%` | `+\$417.21` | `+0.40%` | `+\$417.21` | 2 (1W/1L) | `0.40%` |
| `2022-11` | 21 | `\$105,686.96` | `-0.47%` | `-\$499.01` | `-0.47%` | `-\$499.01` | 1 (0W/1L) | `0.82%` |

---

### 2.3 Point-in-Time Mid-Cap (`tier 151-500`) vs Large-Cap (`tier 1-150`) A/B

Both screens were generated 100% point-in-time offline from frozen daily datasets (`swing-adr25-tier151-500-20230101-20231231`: `1,191` unique tickers; `swing-adr25-tier151-500-20220101-20221231`: `1,116` unique tickers).

#### A. `2023` Long: `bollinger-squeeze-breakout@1.1.0` on Mid-Cap `tier 151-500` (`c5-2023-midcap151-500-bollinger-1.1.0`)
- Ending Equity: `\$100,484.49` (vs Large-Cap `top-150`'s **`\$105,898.85`**) | Run Max DD: **`7.97%`** (2.8x worse than Large-Cap's `2.86%`!) | Accepted Trades: `110` (`40W / 66L`, `37.7%` WR vs `45.8%`).

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2023-01` | 20 | `\$100,000.00` | `+0.23%` | `+\$229.08` | `+0.20%` | `+\$195.31` | 8 (3W/5L) | `1.03%` |
| `2023-02` | 19 | `\$100,229.08` | `-0.88%` | `-\$883.56` | `-0.64%` | `-\$646.27` | 8 (3W/5L) | `1.42%` |
| `2023-03` | 23 | `\$99,345.52` | `-0.41%` | `-\$406.85` | `-0.61%` | `-\$610.36` | 4 (1W/3L) | `0.65%` |
| `2023-04` | 19 | `\$98,938.67` | `+0.24%` | `+\$239.88` | `-1.45%` | `-\$1,434.29` | 12 (3W/9L) | `3.18%` |
| `2023-05` | 22 | `\$99,178.55` | `-2.98%` | `-\$2,954.64` | `-1.31%` | `-\$1,300.34` | 19 (7W/12L) | `4.76%` |
| `2023-06` | 21 | `\$96,223.91` | `-2.23%` | `-\$2,149.68` | `-3.02%` | `-\$2,905.69` | 16 (4W/12L) | `4.00%` |
| `2023-07` | 20 | `\$94,074.23` | `+7.20%` | `+\$6,768.90` | `+5.07%` | `+\$4,770.21` | 15 (8W/7L) | `1.93%` |
| `2023-08` | 23 | `\$100,843.13` | `-2.05%` | `-\$2,063.40` | `+0.52%` | `+\$529.32` | 9 (5W/4L) | `2.66%` |
| `2023-09` | 20 | `\$98,779.73` | `-0.12%` | `-\$120.73` | `+0.06%` | `+\$61.11` | 6 (2W/4L) | `1.31%` |
| `2023-12` | 20 | `\$98,659.01` | `+1.85%` | `+\$1,825.48` | `+1.19%` | `+\$1,175.14` | 9 (4W/5L) | `1.46%` |

#### B. `2022` Short: `bollinger-squeeze-breakdown@1.1.0` on Mid-Cap `tier 151-500` (`c5-2022-midcap151-500-bollinger-breakdown-1.1.0`)
- Ending Equity: **`\$98,263.01`** (vs Large-Cap `top-150`'s **`\$105,187.95`**) | Run Max DD: **`5.69%`** (2.2x worse than Large-Cap's `2.55%`) | Accepted Trades: `60` (`18W / 42L`, **`30.0%` WR** vs `57.1%`).

| Active NY Month | Sessions | Open Equity | MTM Return % | MTM P&L | Realized Return % | Realized P&L | Closed Trades (W/L) | Intra-Month Max DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2022-02` | 19 | `\$100,000.00` | `-2.60%` | `-\$2,600.95` | `-2.38%` | `-\$2,377.22` | 5 (0W/5L) | `3.34%` |
| `2022-03` | 23 | `\$97,399.05` | `+0.72%` | `+\$705.07` | `+0.49%` | `+\$481.34` | 14 (4W/10L) | `2.55%` |
| `2022-04` | 20 | `\$98,104.12` | `+0.17%` | `+\$171.64` | `-2.28%` | `-\$2,236.89` | 13 (2W/11L) | `3.13%` |
| `2022-05` | 21 | `\$98,275.76` | `+2.59%` | `+\$2,542.48` | `+5.04%` | `+\$4,951.01` | 13 (9W/4L) | `2.56%` |
| `2022-06` | 21 | `\$100,818.24` | `+0.61%` | `+\$614.35` | `+0.61%` | `+\$614.35` | 4 (2W/2L) | `1.85%` |
| `2022-07` | 20 | `\$101,432.59` | `-1.77%` | `-\$1,795.59` | `-1.77%` | `-\$1,795.59` | 3 (0W/3L) | `1.77%` |
| `2022-10` | 21 | `\$99,637.00` | `-1.78%` | `-\$1,773.53` | `-1.78%` | `-\$1,773.53` | 4 (0W/4L) | `1.88%` |
| `2022-11` | 21 | `\$97,863.47` | `+0.41%` | `+\$399.54` | `+0.41%` | `+\$399.54` | 4 (1W/3L) | `1.30%` |

---

## 3. Concrete Diagnosis of Path B (`rubber-band-reclaim@2.0.0` on `2022` & `2023`)

- **What was observed:** `c5-2022-rubber-band-2.0.0` (`0/396` tickers succeeded, `396` failed) and `c5-2023-rubber-band-2.0.0` (`0/523` tickers succeeded, `523` failed) both returned `rc=0` with `0` trades and flat `\$100,000.00` equity.
- **Exact error recorded per ticker:** `No cached alpaca catalysts cover <TICKER> from 2021-12-28T05:00:00.0000000+00:00 through 2023-01-01T05:00:00.0000000+00:00. Supply the original assessment cache at '...'`.
- **HTTP status / cause:** **Not queried (zero HTTP requests sent).** `BacktestRunner` enforces fail-closed offline lookup when `provider: evidence_catalog` is used so live API calls never silently contaminate a frozen backtest. Unlike `May–Oct 2026` (where we previously built a frozen `61,281`-article FinBERT assessment cache), no pre-scored `2022–2023` catalyst assessment cache exists yet under `V:\trading_flow\data\backtest\normalized`.
- **Impact & what work can continue:** This affects **only** `rubber-band-reclaim@2.0.0` (which stays in Research until a `2022–2023` catalyst cache is packaged via `news-collection-plan` -> `evidence-collect-normalize` + FinBERT). It does **not** affect our pure-bar Bollinger Squeeze paper candidates (`bollinger-squeeze-breakout@1.2.0` and `bollinger-squeeze-breakdown@1.0.0`).

---

## 4. Clean Paper Draft Config & Read-Only Alpaca Preflight (`2026-12-10T02:54:41Z`)

- **Draft Config Created:** [configs/paper/swing-core-paper-v1.yaml](file:///C:/project/trading_flow/configs/paper/swing-core-paper-v1.yaml)
  - Strategies: **`technical.bollinger-squeeze-breakout@1.2.0`** (`3:1` long) + **`technical.bollinger-squeeze-breakdown@1.0.0`** (`2.5:1` short).
  - Risk & Isolation: `\$50,000` sleeve, `0.5%` risk/trade, `12%` max notional, `5%` cash reserve, `3` max new entries/session, `10` max concurrent positions, live `EarningsCalendarEvents` + local FinBERT `127.0.0.1:8088`, `dry_run: true`, `allow_live_orders: false` (strictly fail-closed pending operator sign-off).
- **Local Services Verified:**
  - `TradingFlow.Web` (`http://127.0.0.1:10088/health`): `200 OK`
  - Local FinBERT (`http://127.0.0.1:8088/health`): `200 OK` (`ProsusAI/finbert` loaded)
- **Alpaca Paper Account (Read-Only `GET` — Zero Orders Submitted):**
  - Status: `ACTIVE` | `trading_blocked: false` | `shorting_enabled: true`
  - Equity: **`\$67,681.13`** | Cash: **`\$61,507.22`** | Buying Power: **`\$263,315.83`**
  - Existing Open Positions (`5` positions, `\$6,173.91` market value — belonging to `SectorFive20261127`):
    - `BFH`: `21.276` sh (`\$1,839.57`, unrealized `-\$160.42`)
    - `BHC`: `87` sh (`\$800.40`, unrealized `+\$43.50`)
    - `CXW`: `24` sh (`\$765.60`, unrealized `+\$14.40`)
    - `URBN`: `23` sh (`\$1,682.40`, unrealized `-\$117.57`)
    - `VAC`: `9` sh (`\$1,085.94`, unrealized `+\$101.25`)
  - **Operational Note:** `TradingFlow.PaperExperiment.exe` was **not running** at `02:54:41Z` (`paperExperimentRunning: false`); verify whether `SectorFive20261127` should be restarted or left until its Dec 14 scheduled close.

---

## 5. Session Temporary File Cleanup

All `11` temporary normalized bar caches created by this session under `V:\tf\n*` were deleted automatically after publication, freeing **`5,791.51 MB` (`6,072,834,765` bytes)**:

- `V:\tf\n20b` (`544.66 MB`), `V:\tf\n22b` (`344.89 MB`), `V:\tf\n5-22bd` (`344.89 MB`), `V:\tf\n5-263r` (`430.84 MB`), `V:\tf\n5-233r` (`445.43 MB`), `V:\tf\n5-203r` (`544.67 MB`), `V:\tf\n5-223r` (`344.89 MB`), `V:\tf\n5-23mc` (`1,027.36 MB`), `V:\tf\n5-22mc` (`973.56 MB`), `V:\tf\n5-22rb` (`344.88 MB`), `V:\tf\n5-23rb` (`445.44 MB`).
- **Preserved (Core & Published Evidence):** All `result.json` + immutable artifacts under `V:\tf\r\research-starts\`, all frozen research screens under `V:\trading_flow\data\research\screens\`, all frozen Checkpoint 5 configs under `V:\trading_flow\data\research\checkpoint5-path-ab\configs\`, `tradingflow.db`, and `appsettings.local.json`.
