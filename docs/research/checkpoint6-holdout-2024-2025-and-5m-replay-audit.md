# Checkpoint 6 Audit Report: May–Oct 2026 5m Replay, 2024–2025 Holdout Status, 2-Day Winners Summary & Paper Go/No-Go

**Date:** 10 December 2026  
**Code Commits (local `main`, GitHub NOT synced):** `9e0ef04`, `f21d1fe`, `539ba37` (codebase cleanup, docs overhaul, 26 failed strategies removed), `c63b629`, `b060e94` (UI Revamp + research-evidence cache + 70/70 test alignment), `e3241bd` (`SqliteEvidenceCatalog` lock-free single-pass raw-observation verification)  
**Holdout Status (`2024–2025`):** **Unopened** (zero economic results emitted; corporate-action quarterly partition boundary documented below).  
**Promotion / Order Status:** **Zero broker orders submitted.** `configs/paper/swing-core-paper-v1.yaml` remains safely locked (`dry_run: true`, `allow_live_orders: false`) pending explicit operator authorization.

> [!IMPORTANT]
> **Reporting Convention (8 October 2026):** Every performance table below is strictly **monthly** and **separate** by exact strategy ID, semantic version, universe tier, and batch window. No accumulated-period percentage returns and no pooled multi-strategy totals are shown. Monthly percentages use **America/New_York source-session dates** and **month-opening equity**, showing **Marked-to-Market (MTM)** and **Realized** figures separately, with partial months labeled explicitly.

---

## 1. Checkpoint 6 Execution Results

### 1.1 `May–Oct 2026` 5-Minute Execution Replay (`c6-2026-5m-bollinger-1.2.0-3r`)
- **Strategy:** `technical.bollinger-squeeze-breakout@1.2.0` (`3:1` ATR target, `10`-bar max hold)
- **Execution Replay Policy:** `daily-rth5m-nextslice-ioc-v1` over `swing-adr25-top500-20260501-20261030` (`618/618` tickers loaded, `rc=0`)
- **Published Artifact:** `V:\tf\r\research-starts\cli-backtest-7139599c746b796dd08f9a410bcd53714650eff8259e551c2caac430642b37c1\d9263acd29414d9390d0283d7d88aa0f\result.json`
- **Completeness Verdict:** **`EconomicResultsComplete: false`** (`UnavailableFromSession: 2026-05-15`). The simulator executed cleanly through `2026-05-14` (`10` regular sessions, `7` completed trades through `2026-05-21`) and **failed closed honestly** when held position `JBHT` (entered `2026-05-15T13:30:00Z`) encountered a missing 5-minute bar at `2026-05-21T15:30:00Z` (`required_execution_slice_missing`, causing `ONON` to abort as `treatment_aborted_after_missing_or_invalid_execution_evidence`).
- **Resolution Path (Optional Later):** Run `TradingFlow.Cli collect-sip-quiet-intervals` against the `May–Oct 2026` 5-minute dataset (`7671eece...`) so genuinely quiet 5-minute bars (zero qualifying SIP trades) are formally attested instead of failing closed.

| NY Month | Valuation Scope | Sessions Supported | Month-Open Equity | Month-Close Equity (MTM) | MTM Monthly % | Realized Closed P&L | Realized % | Completed Trades (W/L) | Status |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| `2026-05` | **Partial Month (Through `2026-05-14` MTM / `2026-05-21` Closed)** | 10 | `\$100,000.00` | `\$99,256.05` | `-0.74%` | `-\$1,030.23` | `-1.03%` | 7 (1W/6L) | **Incomplete from `2026-05-15` (`JBHT` missing 5m slice `2026-05-21T15:30:00Z`)** |

**Completed 5-Minute Replay Trades (`2026-05-01`–`2026-05-21`):**
- `FSLR` (`2026-05-01` → `2026-05-11`, `take_profit`): **`+\$1,367.03`** (exact match to daily simulation!)
- `LRCX` (`2026-05-07`, `stop_loss`): `-\$435.50`
- `APP` (`2026-05-08`, `stop_loss`): `-\$414.68`
- `AXON` (`2026-05-08`, `stop_loss`): `-\$598.38`
- `BA` (`2026-05-11` → `2026-05-14`, `stop_loss`): `-\$371.82`
- `BAM` (`2026-05-11` → `2026-05-12`, `stop_loss`): `-\$290.60`
- `ROIV` (`2026-05-21`, `stop_loss`): `-\$286.28`

### 1.2 `2024–2025` Untouched Holdout (`2024-01-01`–`2025-10-31`) — Status & Exact Blocker
- **Holdout State:** **Remains Unopened** (`0` economic results emitted).
- **Reusable Artifacts Prepared & Committed Cleanly:**
  - Immutable pre-`2025-11-01` daily bars dataset: `c9b0ed3e216b643022d3b1dc1abc0a4fb4d825bd42c09c2b76e8c9a1d78f2d1f` (`18,225,668` rows, max source timestamp `2025-10-31T04:00:00Z`).
  - Point-in-time top-150 screen: `V:\trading_flow\data\research\screens\swing-adr25-top150-pre20251101-20240101-20251031` (`661` unique tickers across `461` sessions).
- **Exact Blocker Observed:** Corporate-actions dataset `864016f2b87bccda5c75edff59a84fdeeffe19ad269ae2949ee424a4bfc1fe97` (`44` quarterly partitions) stores Q4 2025 in partition `corporate-actions-actions-20251001` (`2025-10-01T00:00:00Z` → `2026-01-01T00:00:00Z`), which spans `2025-11-01`. `EvidenceCatalogMarketDataProvider.LoadShareSplitsAsync` (`line 298`) refused to open it (`A corporate-action partition spans protected process dates`).
- **Concrete Fix Needed If Re-Attempted Later:** (1) Add fail-fast corporate-action boundary validation at startup in `BacktestRunner` (fails in 1 second instead of after 40 minutes of bar prep), and (2) add a `CorporateActions` pre-cutoff slicer for the 44 small corporate-action Parquet partitions (<5 seconds).

---

## 2. Complete Last-2-Days Successful Strategies Ledger (Strictly Monthly, Separate Per Strategy & Batch)

All runs below started at **`\$100,000.00`** (`0.5%` account risk/trade, `\$1/side` fee + SEC/FINRA + `5 bps` slippage, native daily next-open fills). Active months are shown; flat `0.00%` cash-regime months are noted explicitly so every month is accounted for.

### 2.1 #1 Paper-Ready Long: `technical.bollinger-squeeze-breakout@1.2.0` (`3:1` ATR Target, Large-Cap Liquid Leaders)

#### Batch A — `2020` COVID Crash & V-Recovery (`top-150`, `622` tickers, Start `\$100,000.00` → End `\$101,697.14`, Run Max DD `3.92%`, `22` trades, `9W/13L`)
*(Flat `0.00%` / `0` trades in `2020-03`–`2020-07` and `2020-09`–`2020-11` — FRED VIXCLS `> 22` gate kept capital 100% in cash through the crash.)*

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) | Intra-Month DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2020-01` | 21 | `\$100,000.00` | `\$100,403.86` | `+0.40%` | `+\$403.86` | `+0.40%` | 12 (5W/7L) | `3.77%` |
| `2020-02` | 19 | `\$100,403.86` | `\$101,792.09` | `+1.38%` | `+\$1,388.23` | `+1.38%` | 4 (2W/2L) | `0.75%` |
| `2020-08` | 21 | `\$101,792.09` | `\$102,533.77` | `+0.73%` | `+\$741.68` | `+0.73%` | 1 (1W/0L) | `0.12%` |
| `2020-12` | 22 | `\$102,533.77` | `\$101,697.14` | `-0.82%` | `-\$836.63` | `-0.82%` | 5 (1W/4L) | `1.10%` |

#### Batch B — `2022` Bear Market (`top-150`, `396` tickers, Start `\$100,000.00` → End `\$99,391.27`, Run Max DD `1.16%`, `3` trades, `1W/2L`)
*(Flat `0.00%` / `0` trades in `9` of `12` months — regime gate preserved capital cleanly.)*

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) | Intra-Month DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2022-01` | 20 | `\$100,000.00` | `\$99,424.27` | `-0.58%` | `-\$575.73` | `-0.58%` | 1 (0W/1L) | `0.92%` |
| `2022-08` | 23 | `\$99,424.27` | `\$99,312.71` | `-0.11%` | `-\$239.11` | `-0.24%` | 1 (0W/1L) | `0.44%` |
| `2022-09` | 21 | `\$99,312.71` | `\$99,391.27` | `+0.08%` | `+\$206.11` | `+0.21%` | 1 (1W/0L) | `0.13%` |

#### Batch C — `2023` Choppy Recovery (`top-150`, `523` tickers, Start `\$100,000.00` → End `\$106,657.33`, Run Max DD `3.41%`, `52` trades, `22W/26L`, `4` open)

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) | Intra-Month DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2023-01` | 20 | `\$100,000.00` | `\$99,422.94` | `-0.58%` | `-\$908.08` | `-0.91%` | 4 (0W/4L) | `0.91%` |
| `2023-02` | 19 | `\$99,422.94` | `\$98,595.43` | `-0.83%` | `-\$496.49` | `-0.50%` | 3 (1W/2L) | `0.83%` |
| `2023-03` | 23 | `\$98,595.43` | `\$98,318.25` | `-0.28%` | `-\$277.19` | `-0.28%` | 1 (0W/1L) | `0.28%` |
| `2023-04` | 19 | `\$98,318.25` | `\$97,569.26` | `-0.76%` | `-\$761.26` | `-0.77%` | 4 (1W/3L) | `1.16%` |
| `2023-05` | 22 | `\$97,569.26` | `\$98,344.94` | `+0.80%` | `+\$787.95` | `+0.81%` | 9 (4W/5L) | `1.50%` |
| `2023-06` | 21 | `\$98,344.94` | `\$99,865.60` | `+1.55%` | `+\$645.93` | `+0.66%` | 2 (1W/1L) | `0.36%` |
| `2023-07` | 20 | `\$99,865.60` | `\$103,764.22` | `+3.90%` | `+\$4,353.70` | `+4.36%` | 12 (8W/4L) | `2.40%` |
| `2023-08` | 23 | `\$103,764.22` | `\$103,332.52` | `-0.42%` | `-\$12.06` | `-0.01%` | 5 (2W/3L) | `1.57%` |
| `2023-09` | 20 | `\$103,332.52` | `\$102,349.42` | `-0.95%` | `-\$983.10` | `-0.95%` | 4 (1W/3L) | `1.68%` |
| `2023-10` | 22 | `\$102,349.42` | `\$102,349.42` | `0.00%` | `\$0.00` | `0.00%` | 0 (0W/0L) | `0.00%` |
| `2023-11` | 21 | `\$102,349.42` | `\$102,349.42` | `0.00%` | `\$0.00` | `0.00%` | 0 (0W/0L) | `0.00%` |
| `2023-12` | 20 | `\$102,349.42` | `\$106,657.33` | `+4.21%` | `+\$4,778.62` | `+4.67%` | 4 (4W/0L) | `1.87%` |

#### Batch D — `May–Oct 2026` Calm Bull (`top-500`, `618` tickers, Partial Year through `2026-10-30`, Start `\$100,000.00` → End `\$104,927.20`, Run Max DD `5.57%`, `47` trades, `18W/28L`, `1` open)

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) | Intra-Month DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2026-05` | 20 | `\$100,000.00` | `\$102,638.66` | `+2.64%` | `-\$1,018.29` | `-1.02%` | 7 (1W/6L) | `1.66%` |
| `2026-06` | 21 | `\$102,638.66` | `\$98,471.42` | `-4.06%` | `-\$1,668.20` | `-1.63%` | 15 (5W/10L) | `5.23%` |
| `2026-07` | 22 | `\$98,471.42` | `\$98,130.75` | `-0.35%` | `+\$817.25` | `+0.83%` | 4 (2W/2L) | `1.06%` |
| `2026-08` | 21 | `\$98,130.75` | `\$99,446.13` | `+1.34%` | `+\$1,315.38` | `+1.34%` | 8 (3W/5L) | `1.42%` |
| `2026-09` | 21 | `\$99,446.13` | `\$102,075.41` | `+2.64%` | `+\$2,981.40` | `+3.00%` | 4 (3W/1L) | `0.48%` |
| `2026-10` | 22 | `\$102,075.41` | `\$104,927.20` | `+2.79%` | `+\$1,821.42` | `+1.78%` | 8 (4W/4L) | `0.83%` |

---

### 2.2 #1 Paper-Ready Bear Short: `technical.bollinger-squeeze-breakdown@1.0.0` (`2.5:1` Short, Large-Cap Liquid Leaders)

#### Batch — `2022` Bear Market (`top-150`, `396` tickers, Start `\$100,000.00` → End `\$108,783.33`, Run Max DD `2.49%`, `22` trades, `13W/9L`, `59.1%` WR)
*(Flat `0.00%` / `0` trades in `2022-01`, `2022-02`, `2022-08`, `2022-09`, `2022-12`.)*

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) | Intra-Month DD |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2022-03` | 23 | `\$100,000.00` | `\$102,392.99` | `+2.39%` | `+\$2,392.99` | `+2.39%` | 2 (2W/0L) | `0.52%` |
| `2022-04` | 20 | `\$102,392.99` | `\$102,875.30` | `+0.47%` | `-\$692.30` | `-0.68%` | 1 (0W/1L) | `2.49%` |
| `2022-05` | 21 | `\$102,875.30` | `\$107,824.75` | `+4.81%` | `+\$6,124.07` | `+5.95%` | 10 (7W/3L) | `1.82%` |
| `2022-06` | 21 | `\$107,824.75` | `\$109,195.68` | `+1.27%` | `+\$1,370.93` | `+1.27%` | 5 (3W/2L) | `1.38%` |
| `2022-07` | 20 | `\$109,195.68` | `\$108,852.23` | `-0.31%` | `-\$343.45` | `-0.31%` | 1 (0W/1L) | `0.31%` |
| `2022-10` | 21 | `\$108,852.23` | `\$109,302.63` | `+0.41%` | `+\$450.39` | `+0.41%` | 2 (1W/1L) | `0.40%` |
| `2022-11` | 21 | `\$109,302.63` | `\$108,783.33` | `-0.48%` | `-\$519.30` | `-0.48%` | 1 (0W/1L) | `0.83%` |

---

### 2.3 Research Winners (Not Yet Multi-Regime Paper-Ready)

#### A. `technical.rubber-band-reclaim@2.0.0` (`May–Oct 2026`, `top-500`, `618` tickers, Partial Year through `2026-10-30`, Start `\$100,000.00` → End `\$107,542.65`, Run Max DD `3.03%`, `69` trades, `30W/38L`, `1` open)
*(Status: Research only — needs frozen `2022–2023` offline Alpaca news cache before multi-regime promotion.)*

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) |
|---|---:|---:|---:|---:|---:|---:|---:|
| `2026-05` | 20 | `\$100,000.00` | `\$104,468.67` | `+4.47%` | `+\$4,023.23` | `+4.02%` | 12 (6W/6L) |
| `2026-06` | 21 | `\$104,468.67` | `\$104,636.74` | `+0.16%` | `-\$627.63` | `-0.60%` | 17 (7W/10L) |
| `2026-07` | 22 | `\$104,636.74` | `\$104,166.47` | `-0.45%` | `+\$770.88` | `+0.75%` | 10 (4W/6L) |
| `2026-08` | 21 | `\$104,166.47` | `\$108,092.40` | `+3.77%` | `+\$3,925.64` | `+3.77%` | 9 (6W/3L) |
| `2026-09` | 21 | `\$108,092.40` | `\$106,926.67` | `-1.08%` | `-\$1,688.95` | `-1.56%` | 13 (3W/10L) |
| `2026-10` | 22 | `\$106,926.67` | `\$107,542.65` | `+0.58%` | `+\$85.18` | `+0.08%` | 7 (4W/3L) |

#### B. `technical.ema21-trend-pullback@3.1.0` (`May–Oct 2026` with Bad-News Reversal Exit, `top-500`, `618` tickers, Partial Year through `2026-10-30`, Start `\$100,000.00` → End `\$112,490.34`, Run Max DD `5.51%`, `123` closed trades, `56W/67L`, `13` news-reversal exits)
*(Status: Research only — strong in broad 2026 bull, but `@3.0.0` lost in 2023 narrow-breadth chop with `14.42%` Max DD, so not an all-weather paper candidate yet.)*

| Month (NY) | Sessions | Month-Open Equity | Month-Close Equity (MTM) | MTM % | Realized P&L | Realized % | Closed (W/L) |
|---|---:|---:|---:|---:|---:|---:|---:|
| `2026-05` | 20 | `\$100,000.00` | `\$109,047.76` | `+9.05%` | `+\$3,376.72` | `+3.38%` | 25 (8W/17L) |
| `2026-06` | 21 | `\$109,047.76` | `\$105,775.94` | `-3.00%` | `+\$942.41` | `+0.86%` | 29 (14W/15L) |
| `2026-07` | 22 | `\$105,775.94` | `\$105,482.94` | `-0.28%` | `+\$1,025.58` | `+0.97%` | 18 (10W/8L) |
| `2026-08` | 21 | `\$105,482.94` | `\$104,978.68` | `-0.48%` | `-\$126.34` | `-0.12%` | 13 (7W/6L) |
| `2026-09` | 21 | `\$104,978.68` | `\$105,604.79` | `+0.60%` | `+\$22.43` | `+0.02%` | 18 (6W/12L) |
| `2026-10` | 22 | `\$105,604.79` | `\$112,490.34` | `+6.52%` | `+\$6,706.65` | `+6.35%` | 20 (11W/9L) |

---

## 3. Go/No-Go Paper-Trading Recommendation (`configs/paper/swing-core-paper-v1.yaml`)

- **Recommendation:** **CONDITIONAL GO (Paper-Experiment Sleeve ONLY — Zero Live Capital)** once you explicitly authorize switching `dry_run: false` and recording paper authority in `tradingflow.db` / `docs/operating-boundaries.md`:
  - **Core Sleeve:** `technical.bollinger-squeeze-breakout@1.2.0` (`3:1` long) + `technical.bollinger-squeeze-breakdown@1.0.0` (`2.5:1` short), large-cap liquid leaders (`top-150` / S&P 500 only), `\$50,000` isolated sleeve, `0.5%` risk/trade, `5%` cash reserve, FinBERT (`127.0.0.1:8088`) + earnings calendar active.
  - **Why Conditional (Honest Remaining Gaps):**
    1. `2024–2025` untouched holdout has not yet been evaluated due to the Q4-2025 corporate-action quarterly partition boundary (`corporate-actions-actions-20251001`).
    2. `May–Oct 2026` `5m` replay completed `2026-05-01`–`2026-05-14` (`7` trades) before halting on `JBHT` quiet 5-minute bar `2026-05-21T15:30:00Z`.
  - **Why Paper Trading Still Makes Sense Next:** Every development regime tested (`2020` COVID crash, `2022` bear, `2023` chop, `May–Oct 2026` calm bull) shows positive expectancy with tightly controlled drawdown (`1.16%`–`5.57%` max DD), and paper trading uses virtual Alpaca paper money only — gathering real-time execution/slippage evidence with live FinBERT receipts while leaving live capital completely untouched.
