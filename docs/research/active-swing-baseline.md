# Active Swing Strategy Baseline & Holdout Status

**Updated:** 19 December 2026  
**Holdout Status (`2024–2025`):** **No result calculated yet for these strategies** (`0` economic results emitted; Q4-2025 corporate-action partition `corporate-actions-actions-20251001` spans `2025-11-01`). Since 30 December 2026 each study, screen or backtest gets the period the user chooses for it. Only a study registered earlier with this held-back period keeps it for its own backtests; a new study does not have it. Once a strategy was tried on them, they no longer count as an untouched test of that strategy.  
**Catalog Scope:** Pure Swing-only lineup (`5` active strategies; all failed/superseded intraday ORB, News-ORB, PEAD, and older swing variants pruned on 19 December 2026).  
**Reporting Convention (8 October 2026):** All performance tables below are strictly **monthly** and **separate** by exact strategy identity, semantic version, and batch window, using **America/New_York** source-session dates and **month-opening equity**, showing **Marked-to-Market (MTM)** and **Realized** monthly percentages separately. No accumulated-period percentage returns or pooled-strategy returns are shown; partial months are labeled explicitly.

---

## 1. Active Strategy Lineup (`configs/strategy-catalog.json`)

| Strategy Identity | Role | Direction | Key Rules | Live Nightly Screening Profile |
|---|---|---|---|---|
| `technical.bollinger-squeeze-breakout@1.2.0` | **Paper Core Long** (`swing-core-paper-v1.yaml`) | Long | 60-bar BB width ≤ 15th pct, 10-bar high breakout, RVOL ≥ 1.5, CLV ≥ 0.75, 1.0× ATR stop, 3.0R target, 10-bar hold, 5d pre-earnings blackout, SPY/QQQ/VIX gate | `largecap-squeeze-long` |
| `technical.bollinger-squeeze-breakdown@1.0.0` | **Paper Core Short** (`swing-core-paper-v1.yaml`) | Short | Bearish mirror under SPY/QQQ falling 50-SMA + short VIX sizing, 1.0× ATR stop, 2.5R target, 10-bar hold, SEC Rule 201 + 1% borrow APR | `largecap-squeeze-short` |
| `technical.rubber-band-reclaim@2.0.0` | **Research Candidate** | Long | Combined lower BB + RSI(2) < 10 stretch, 48h no-news veto, 5d pre-earnings exit, 1.5R ATR trail, 20-bar hold | `stable-largecap-reversion` |
| `technical.ema21-trend-pullback@3.1.0` | **Research Candidate** | Long | Stage-2 structure, 1–5 bar dry-up pullback to EMA21 (`≤ 0.5× ATR`), reclaim CLV ≥ 0.65 / RVOL ≥ 1.1, adverse news-reversal exit (`+5m` receipt delay) | `highbeta-stage2-leaders` |
| `technical.minervini-vcp@1.0.0` | **Research Control (Upgrading to `@2.0.0`)** | Long | Stage-2 8-point template, 65/8 VCP contraction, contraction-low stop ≤ 8%, 1.5R ATR trail, 30-bar hold | `highbeta-stage2-leaders` |

---

## 2. Verified Monthly Baselines (Development Partition Only, Separate Per Strategy & Batch)

### 2.1 `technical.bollinger-squeeze-breakout@1.2.0` (Paper Core Long)

#### Batch A — `2020` COVID Crash & Recovery (`top-150`, `622` tickers, Run Max DD `3.92%`)
*(Flat `0.00%` MTM / `0.00%` Realized with `0` trades during `2020-03`–`2020-07` and `2020-09`–`2020-11` under the VIX `> 22` gate.)*

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2020-01` | 21 | `$100,000.00` | `+0.40%` | `+0.40%` | 12 (5W/7L) | `3.77%` | Full month |
| `2020-02` | 19 | `$100,403.86` | `+1.38%` | `+1.38%` | 4 (2W/2L) | `0.75%` | Full month |
| `2020-03`–`2020-07` | 106 | `$101,792.09` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (VIX > 22 gate) |
| `2020-08` | 21 | `$101,792.09` | `+0.73%` | `+0.73%` | 1 (1W/0L) | `0.12%` | Full month |
| `2020-09`–`2020-11` | 63 | `$102,533.77` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (VIX > 22 gate) |
| `2020-12` | 22 | `$102,533.77` | `-0.82%` | `-0.82%` | 5 (1W/4L) | `1.10%` | Full month |

#### Batch B — `2022` Bear Market (`top-150`, `396` tickers, Run Max DD `1.16%`)
*(Flat `0.00%` MTM / `0.00%` Realized with `0` trades during `2022-02`–`2022-07` and `2022-10`–`2022-12`.)*

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2022-01` | 20 | `$100,000.00` | `-0.58%` | `-0.58%` | 1 (0W/1L) | `0.92%` | Full month |
| `2022-02`–`2022-07` | 124 | `$99,424.27` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (bear regime gate) |
| `2022-08` | 23 | `$99,424.27` | `-0.11%` | `-0.24%` | 1 (0W/1L) | `0.44%` | Full month |
| `2022-09` | 21 | `$99,312.71` | `+0.08%` | `+0.21%` | 1 (1W/0L) | `0.13%` | Full month |
| `2022-10`–`2022-12` | 63 | `$99,391.27` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (bear regime gate) |

#### Batch C — `2023` Bull/Chop (`top-150`, `523` tickers, Run Max DD `3.41%`)

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2023-01` | 20 | `$100,000.00` | `-0.58%` | `-0.91%` | 4 (0W/4L) | `0.91%` | Full month |
| `2023-02` | 19 | `$99,422.94` | `-0.83%` | `-0.50%` | 3 (1W/2L) | `0.83%` | Full month |
| `2023-03` | 23 | `$98,595.43` | `-0.28%` | `-0.28%` | 1 (0W/1L) | `0.28%` | Full month |
| `2023-04` | 19 | `$98,318.25` | `-0.76%` | `-0.77%` | 4 (1W/3L) | `1.16%` | Full month |
| `2023-05` | 22 | `$97,569.26` | `+0.80%` | `+0.81%` | 9 (4W/5L) | `1.50%` | Full month |
| `2023-06` | 21 | `$98,344.94` | `+1.55%` | `+0.66%` | 2 (1W/1L) | `0.36%` | Full month |
| `2023-07` | 20 | `$99,865.60` | `+3.90%` | `+4.36%` | 12 (8W/4L) | `2.40%` | Full month |
| `2023-08` | 23 | `$103,764.22` | `-0.42%` | `-0.01%` | 5 (2W/3L) | `1.57%` | Full month |
| `2023-09` | 20 | `$103,332.52` | `-0.95%` | `-0.95%` | 4 (1W/3L) | `1.68%` | Full month |
| `2023-10` | 22 | `$102,349.42` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (regime gate) |
| `2023-11` | 21 | `$102,349.42` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (regime gate) |
| `2023-12` | 20 | `$102,349.42` | `+4.21%` | `+4.67%` | 4 (4W/0L) | `1.87%` | 4 open at year-end cutoff |

#### Batch D — `May–Oct 2026` Calm Bull (`top-500`, `618` tickers, Run Max DD `5.57%`)

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2026-05` | 20 | `$100,000.00` | `+2.64%` | `-1.02%` | 7 (1W/6L) | `1.66%` | Full month |
| `2026-06` | 21 | `$102,638.66` | `-4.06%` | `-1.63%` | 15 (5W/10L) | `5.23%` | Full month |
| `2026-07` | 22 | `$98,471.42` | `-0.35%` | `+0.83%` | 4 (2W/2L) | `1.06%` | Full month |
| `2026-08` | 21 | `$98,130.75` | `+1.34%` | `+1.34%` | 8 (3W/5L) | `1.42%` | Full month |
| `2026-09` | 21 | `$99,446.13` | `+2.64%` | `+3.00%` | 4 (3W/1L) | `0.48%` | Full month |
| `2026-10` | 22 | `$102,075.41` | `+2.79%` | `+1.78%` | 8 (4W/4L) | `0.83%` | Partial month through `2026-10-30`; 1 open |

---

### 2.2 `technical.bollinger-squeeze-breakdown@1.0.0` (Paper Core Short)

#### Batch A — `2022` Bear Market (`top-150`, `396` tickers, Run Max DD `2.49%`)
*(Flat `0.00%` MTM / `0.00%` Realized with `0` trades during `2022-01`, `2022-02`, `2022-08`, `2022-09`, and `2022-12`.)*

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2022-01`–`2022-02` | 39 | `$100,000.00` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (gate off) |
| `2022-03` | 23 | `$100,000.00` | `+2.39%` | `+2.39%` | 2 (2W/0L) | `0.52%` | Full month |
| `2022-04` | 20 | `$102,392.99` | `+0.47%` | `-0.68%` | 1 (0W/1L) | `2.49%` | Full month |
| `2022-05` | 21 | `$102,875.30` | `+4.81%` | `+5.95%` | 10 (7W/3L) | `1.82%` | Full month |
| `2022-06` | 21 | `$107,824.75` | `+1.27%` | `+1.27%` | 5 (3W/2L) | `1.38%` | Full month |
| `2022-07` | 20 | `$109,195.68` | `-0.31%` | `-0.31%` | 1 (0W/1L) | `0.31%` | Full month |
| `2022-08`–`2022-09` | 44 | `$108,852.23` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (gate off) |
| `2022-10` | 21 | `$108,852.23` | `+0.41%` | `+0.41%` | 2 (1W/1L) | `0.40%` | Full month |
| `2022-11` | 21 | `$109,302.63` | `-0.48%` | `-0.48%` | 1 (0W/1L) | `0.83%` | Full month |
| `2022-12` | 21 | `$108,783.33` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (gate off) |

---

### 2.3 `technical.rubber-band-reclaim@2.0.0` (Research Candidate)

#### Batch A — `May–Oct 2026` Calm Bull (`top-500`, `618` tickers, Run Max DD `3.03%`)

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Note |
|---|---:|---:|---:|---:|---:|---|
| `2026-05` | 20 | `$100,000.00` | `+4.47%` | `+4.02%` | 12 (6W/6L) | Full month |
| `2026-06` | 21 | `$104,468.67` | `+0.16%` | `-0.60%` | 17 (7W/10L) | Full month |
| `2026-07` | 22 | `$104,636.74` | `-0.45%` | `+0.75%` | 10 (4W/6L) | Full month |
| `2026-08` | 21 | `$104,166.47` | `+3.77%` | `+3.77%` | 9 (6W/3L) | Full month |
| `2026-09` | 21 | `$108,092.40` | `-1.08%` | `-1.56%` | 13 (3W/10L) | Full month |
| `2026-10` | 22 | `$106,926.67` | `+0.58%` | `+0.08%` | 7 (4W/3L) | Partial month through `2026-10-30`; 1 open |

- **Gap to Paper:** Requires offline `2022–2023` FinBERT catalyst assessment cache before multi-regime validation.

---

### 2.4 `technical.ema21-trend-pullback@3.1.0` (Research Candidate)

#### Batch A — `May–Oct 2026` Calm Bull (`top-500`, `618` tickers, Run Max DD `5.51%`, `13` adverse news-reversal exits)

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Note |
|---|---:|---:|---:|---:|---:|---|
| `2026-05` | 20 | `$100,000.00` | `+9.05%` | `+3.38%` | 25 (8W/17L) | Full month |
| `2026-06` | 21 | `$109,047.76` | `-3.00%` | `+0.86%` | 29 (14W/15L) | Full month |
| `2026-07` | 22 | `$105,775.94` | `-0.28%` | `+0.97%` | 18 (10W/8L) | Full month |
| `2026-08` | 21 | `$105,482.94` | `-0.48%` | `-0.12%` | 13 (7W/6L) | Full month |
| `2026-09` | 21 | `$104,978.68` | `+0.60%` | `+0.02%` | 18 (6W/12L) | Full month |
| `2026-10` | 22 | `$105,604.79` | `+6.52%` | `+6.35%` | 20 (11W/9L) | Partial month through `2026-10-30` |

---

### 2.5 `technical.minervini-vcp@1.0.0` (Research Control Baseline)

#### Batch A — `2020` COVID Crash & Recovery (`stage2-rs80-leaders`, `786` tickers, Run Max DD `2.04%`)

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2020-01` | 21 | `$100,000.00` | `+0.42%` | `+0.64%` | 2 (1W/1L) | `1.82%` | Full month |
| `2020-02` | 19 | `$100,421.32` | `-0.23%` | `-0.45%` | 6 (3W/3L) | `1.83%` | Full month |
| `2020-03`–`2020-12` | 213 | `$100,193.80` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Cash (`vix_no_new_longs_above: 22`) |

#### Batch B — `2022` Bear Market (`stage2-rs80-leaders`, `786` tickers, Run Max DD `0.00%`)
- All `12` NY months (`2022-01`–`2022-12`): Month-Open Equity `$100,000.00`, `0.00%` MTM, `0.00%` Realized, `0` trades (`25,929` `market_regime_off` rejections).

#### Batch C — `2023` Bull/Chop (`stage2-rs80-leaders`, `858` tickers, Run Max DD `2.26%`)

| NY Month | Sessions | Month-Open Equity | MTM % | Realized % | Closed Trades (W/L) | Intra-Month Max DD | Note |
|---|---:|---:|---:|---:|---:|---:|---|
| `2023-01` | 20 | `$100,000.00` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Flat |
| `2023-02` | 19 | `$100,000.00` | `-0.22%` | `0.00%` | 0 (0W/0L) | `0.27%` | Open position MTM only |
| `2023-03` | 23 | `$99,777.47` | `+0.06%` | `-0.23%` | 1 (0W/1L) | `0.01%` | Full month |
| `2023-04` | 19 | `$99,833.85` | `-0.57%` | `-0.73%` | 3 (0W/3L) | `0.82%` | Full month |
| `2023-05` | 22 | `$99,264.22` | `0.00%` | `+0.39%` | 3 (2W/1L) | `0.45%` | Full month |
| `2023-06` | 21 | `$99,261.96` | `+2.91%` | `+0.51%` | 1 (1W/0L) | `0.53%` | Full month |
| `2023-07` | 20 | `$102,145.71` | `+0.39%` | `+2.40%` | 2 (2W/0L) | `0.83%` | Full month |
| `2023-08` | 23 | `$102,542.04` | `-0.54%` | `-0.38%` | 4 (2W/2L) | `0.89%` | Full month |
| `2023-09` | 20 | `$101,990.35` | `-0.56%` | `-0.56%` | 1 (0W/1L) | `0.56%` | Full month |
| `2023-10` | 22 | `$101,417.07` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Flat (regime gate) |
| `2023-11` | 21 | `$101,417.07` | `0.00%` | `0.00%` | 0 (0W/0L) | `0.00%` | Flat (regime gate) |
| `2023-12` | 20 | `$101,417.07` | `+0.01%` | `-0.47%` | 1 (0W/1L) | `0.55%` | 2 open at year-end cutoff |

#### Batch D — `May–Oct 2026` Partial Year (`highbeta-stage2-rs80-adv200m`, `238` tickers, Run Max DD `0.00%`)
- All `6` NY months (`2026-05`–`2026-10`, partial through `2026-10-30`): Month-Open Equity `$100,000.00`, `0.00%` MTM, `0.00%` Realized, `0` trades (`4,131` `breakout_volume_below_prior_50_day_average_threshold`, `1,396` `market_regime_off`, `788` `setup_vcp_contraction_breakout_not_triggered`).
- **Upgrade Motivation (`@2.0.0` + O'Neil CAN SLIM):** Trade-starved by hard `VIX <= 22` during post-crash leadership rallies, rigid single-window 65/8 geometry, `ADR >= 3%` / `$10B+` mismatch, and fixed 30-bar exit cap.
