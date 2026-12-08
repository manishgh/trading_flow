# Checkpoint 3 Package C — Phase C1 Controlled A/B Audit (May–Oct 2026) & Phase C2 Unblock Options

**Audit Date:** 2026-12-08  
**Build Verified:** Local `main` commit `8f5f6e6` (Release build deployed to `C:\project\tradingflow-site`, `TradingFlow.Web` healthy on `http://127.0.0.1:10088/health`)  
**Execution Path:** 100% config-driven YAML via official `TradingFlow.Cli.exe backtest` admitted under `C:\project\tradingflow-site\research-reviews-local.json` (`allowCliBacktests: true`, `allowSavedPlans: true`, `research_only_diagnostic: 1`, `HoldoutState: Unopened`). Zero custom C# experiment runners.  
**Evaluation Window:** `2026-05-01` through `2026-10-30` (`127` New York regular sessions; calm bull regime: SPY above rising 50-day SMA, FRED `VIXCLS < 18` on `104/131` sessions).  
**Universe & Data:** `618` stocks from frozen screen `swing-adr25-top500-20260501-20261030` (`daily_dataset: 5fdf1ee37753...`, `exchange_sessions_dataset: e565a03b7554...`, `corporate_actions_dataset: 864016f2b87b...`, `security_master_dataset: 6720a7d927ab...`), offline `cache_only` replay (`ALPACA_*` env vars stripped). Catalyst-enabled runs used `61,281 / 61,281` usable cached Alpaca news records scored by `ProsusAI/finbert`. Pre-earnings-enabled `v2` runs read `V:\trading_flow\data\tradingflow.db` `EarningsCalendarEvents` (`CoverageStartDate: 2026-06-16`, `CoverageEndDate: 2026-12-08`; May 1 – June 15 had no archived schedule coverage and is explicitly counted in `SignalsWithoutScheduleCoverage = 15,355`).

> **Reporting Convention (8 October 2026):** Every strategy identity and semantic version is reported separately and strictly by calendar month using New York source-session dates and month-opening equity. No accumulated-period headline returns or pooled multi-strategy totals are shown. Both **Marked-to-Market (MTM)** close equity and **Realized (closed-trade)** P&L are labeled explicitly; open positions at the `2026-10-30` exclusive cutoff remain unliquidated.

---

## 1. End-to-End Verification Status (Checkpoints 1, 2, Flexible CLI Admission & Phase C1)

| Component | Commit | Tests & Dual Review | End-to-End Phase C1 Proof |
| --- | --- | --- | --- |
| Checkpoint 1 (`2.1`, `1C`, `2.3` fee rounding, `2.5`, `2.2`, `Bug-S1`) | `deab558` | `66/66` Release tests; dual independent reviews APPROVED | `cash_reserve_pct: 5.0` kept `ema21@1.1.0` minimum cash at `\$4,801.35` (zero cash overdraft vs prior `-\$149.81` failure); `CatalystDiagnostics` confirmed `61,281/61,281` usable records with `0` drops |
| Checkpoint 2 (`1A` pre-earnings, `1B` shared ranker + LiveRunner parity, `1D` trailing stop parity) | `efb179e` | `142/142` Release tests; dual independent reviews APPROVED | `EarningsScheduleDiagnostics` evaluated `55,359` covered signals (`15,355` uncovered May–mid-June), blocked `11` pre-earnings entries across the three `v2` books, and triggered `2` pre-earnings exits on `ema21@2.0.0` (blocking `ILMN` Oct 29 `-\$1,163.40`) |
| Checkpoint 3 `v2` Research Strategy YAMLs | `27d5873` | `8/8` catalog tests | Registered `ema21-trend-pullback@2.0.0`, `rubber-band-reclaim@2.0.0`, `bollinger-squeeze-breakout@2.0.0` (`v1` hashes untouched) |
| Flexible CLI Diagnostic Admission | `59741f3` | `97/97` Release tests; dual independent reviews APPROVED | Admitted all 5 Phase C1 official CLI runs cleanly via `research-reviews-local.json` with trial accounting and `HoldoutState: Unopened` intact |
| `2.3` Follow-Up (`unified_completed_trades` exit-timestamp ordering + shared `CalculateMaxDrawdown` tie-break) | `8f5f6e6` | `82/82` Release tests; dual independent reviews APPROVED | All **5 / 5** official `TradingFlow.Cli backtest` runs exited **`rc=0`**, passed full `BacktestArtifactIntegrity.VerifyManifestAsync`, and recorded `Admitted` + verified publication in `research-trials.db` |

---

## 2. Phase C1 Monthly Performance (Separate Per Strategy & Version, NY Source-Session Dates)

All 5 runs used `$100,000` starting capital, `0.5%` account risk/trade, `20%` max position notional, `10` max concurrent positions, `cash_reserve_pct: 5.0`, `$1/side` fixed fee + SEC/FINRA fees + `5 bps` slippage, native daily next-open execution (`prior-close-plan-next-open-fill-kept-gap-exits-as-traded-v1`). All 6 calendar months (`2026-05` through `2026-10`) are full regular-session months (`20`, `21`, `22`, `21`, `21`, `22` NY sessions respectively).

### 2.1 `technical.rubber-band-reclaim@2.0.0` (`c1-rubber-band-2.0.0-may-oct-2026`)
- **Treatment vs `@1.0.0`:** Adds `exclude_days_before_earnings: 5`, `exit_before_earnings_close: true`, `enable_atr_trailing_stop: true` (`trailing_activation_r: 1.5`, `trailing_stop_atr_multiple: 1.5`, `max_hold_bars: 20`), plus run controls `cash_reserve_pct: 5.0`, `max_new_entries_per_session: 3`.
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `69` accepted / `68` closed (`30W/38L`) / `1` open at cutoff, max close drawdown **`3.03%`** (improved from `3.96%` on `@1.0.0`), minimum session cash `\$24,979.16`.
- **Diagnostics:** `EntriesBlockedByEarnings: 4`, `ExitsTriggeredBeforeEarnings: 0`; `CatalystDiagnostics: 61,281 / 61,281` usable (`0` dropped).
- **Exit Attribution (Closed Trades):** `take_profit`: `19` (`+\$19,043.79`), `trailing_stop`: `10` (`+\$1,818.45`), `max_hold_bars`: `1` (`+\$166.41`), `stop_loss`: `37` (`-\$13,971.53`), `gap_fill_through_structural_stop`: `1` (`-\$568.76`).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-952ef3b88acc28d34f0ea2e8853ce86dd3f4d43ee49deedd06f114541242a62d\05e9ddca39e54d6c91424dfe950993a5\result.json`

| Month (NY) | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % | Notes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2026-05 | \$100,000.00 | \$104,468.67 | +\$4,468.67 | **+4.47%** | \$100,000.00 | 12 (6W/6L) | +\$4,050.48 | \$27.26 | +\$4,023.23 | +4.02% | Full month (`@1.0.0` realized: `+2.68%`) |
| 2026-06 | \$104,468.67 | \$104,636.74 | +\$168.06 | **+0.16%** | \$104,023.23 | 17 (7W/10L) | -\$589.13 | \$38.50 | -\$627.63 | -0.60% | Full month (`@1.0.0` realized: `-2.05%`) |
| 2026-07 | \$104,636.74 | \$104,166.47 | -\$470.26 | **-0.45%** | \$103,395.60 | 10 (4W/6L) | +\$793.57 | \$22.69 | +\$770.88 | +0.75% | Full month (`@1.0.0` realized: `+1.87%`) |
| 2026-08 | \$104,166.47 | \$108,092.40 | +\$3,925.92 | **+3.77%** | \$104,166.47 | 9 (6W/3L) | +\$3,946.47 | \$20.83 | +\$3,925.64 | +3.77% | Full month (`@1.0.0` realized: `+3.71%`) |
| 2026-09 | \$108,092.40 | \$106,926.67 | -\$1,165.73 | **-1.08%** | \$108,092.12 | 13 (3W/10L) | -\$1,658.85 | \$30.10 | -\$1,688.95 | -1.56% | Full month (`@1.0.0` realized: `-0.10%`) |
| 2026-10 | \$106,926.67 | \$107,542.65 | +\$615.97 | **+0.58%** | \$106,403.17 | 7 (4W/3L) | +\$101.30 | \$16.13 | +\$85.18 | +0.08% | Full month; 1 open pos at cutoff (`@1.0.0` realized: `-0.58%`) |

---

### 2.2 `technical.ema21-trend-pullback@1.1.0` (`c1-ema21-1.1.0-cash5-may-oct-2026`)
- **Treatment vs `@1.0.0`:** Untouched `@1.1.0` strategy YAML (`volatility_unit: mtr14`, `max_hold_bars: 10`, no trailing stop, no earnings filter) paired with run control `cash_reserve_pct: 5.0` (which fixed the prior `-\$149.81` cash overdraft on `2026-09-02`).
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `235` accepted / `230` closed (`93W/137L`) / `5` open at cutoff, max close drawdown **`8.21%`**, minimum session cash **`\$4,801.35`**.
- **Exit Attribution (Closed Trades):** `take_profit`: `64` (`+\$51,323.08`), `max_hold_bars`: `29` (`+\$7,111.98`), `split_exit_before_ex_date`: `1` (`+\$459.03`), `stop_loss`: `131` (`-\$49,999.80`), `gap_fill_through_structural_stop`: `5` (`-\$543.37`). Still exposed to unscreened pre-earnings gap (`ILMN` `2026-10-29..10-30`, `-\$1,163.40`).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-fe5d24062d6ed9d90a84563ad0f536418ca46c71b1884676e06a2fae86e0e16e\5f8a2dca26664669a6e00b5a199fcfc8\result.json`

| Month (NY) | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % | Notes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2026-05 | \$100,000.00 | \$101,129.48 | +\$1,129.48 | **+1.13%** | \$100,000.00 | 44 (14W/30L) | -\$389.46 | \$99.45 | -\$488.91 | -0.49% | Full month (`@1.0.0` realized: `-3.76%`) |
| 2026-06 | \$101,129.48 | \$102,360.15 | +\$1,230.67 | **+1.22%** | \$99,511.09 | 44 (17W/27L) | +\$888.04 | \$98.49 | +\$789.55 | +0.79% | Full month (`@1.0.0` realized: `-1.14%`) |
| 2026-07 | \$102,360.15 | \$98,706.95 | -\$3,653.20 | **-3.57%** | \$100,300.64 | 35 (13W/22L) | -\$1,755.90 | \$79.00 | -\$1,834.90 | -1.83% | Full month (`@1.0.0` realized: `-0.62%`) |
| 2026-08 | \$98,706.95 | \$103,535.26 | +\$4,828.31 | **+4.89%** | \$98,465.74 | 29 (15W/14L) | +\$4,424.96 | \$66.21 | +\$4,358.74 | +4.43% | Full month (`@1.0.0` realized: `+4.22%`) |
| 2026-09 | \$103,535.26 | \$98,935.28 | -\$4,599.98 | **-4.44%** | \$102,824.49 | 39 (11W/28L) | -\$4,668.63 | \$89.12 | -\$4,757.75 | -4.63% | Full month (`@1.0.0` realized: `-6.43%`) |
| 2026-10 | \$98,935.28 | \$108,067.79 | +\$9,132.50 | **+9.23%** | \$98,066.73 | 39 (23W/16L) | +\$10,373.78 | \$89.59 | +\$10,284.19 | +10.49% | Full month; 5 open pos at cutoff (`@1.0.0` realized: `+7.05%`) |

---

### 2.3 `technical.ema21-trend-pullback@2.0.0` (`c1-ema21-2.0.0-may-oct-2026`)
- **Treatment vs `@1.1.0`:** Adds `portfolio_rank_mode: close_vs_52w_high_descending`, `exclude_days_before_earnings: 5`, `exit_before_earnings_close: true`, `enable_atr_trailing_stop: true` (`trailing_activation_r: 1.5`, `trailing_stop_atr_multiple: 2.0`, `max_hold_bars: 20`), plus `cash_reserve_pct: 5.0`, `max_new_entries_per_session: 3`.
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `237` accepted / `233` closed (`85W/148L`) / `4` open at cutoff, max close drawdown **`12.26%`**, minimum session cash `\$4,952.80`.
- **Diagnostics:** `EntriesBlockedByEarnings: 4`, `ExitsTriggeredBeforeEarnings: 2` (successfully avoided `ILMN` Oct 29 `-\$1,163.40`; `FDX` `2026-05-28..06-01` `-\$2,050.80` fell before the `2026-06-16` earnings DB coverage start).
- **Exit Attribution (Closed Trades — Key Regression Finding):** `take_profit`: `65` (`+\$51,024.31`), `stop_loss`: `130` (`-\$50,681.51`), `gap_fill_through_structural_stop`: `5` (`+\$67.47`), **`trailing_stop`: `33` (`-\$140.52`)**. Replacing `max_hold_bars: 10` (`+\$7,111.98` in `@1.1.0`) with a loose `2.0x ATR` trail over `20` bars turned those working winners into a net loss (`-\$140.52`) while raising drawdown from `8.21%` to `12.26%`. **Verdict:** Do not promote `@2.0.0`; keep `@1.1.0` (`MTR-14` + `max_hold_bars: 10`) and consider adding only pre-earnings protection in a clean follow-up test.
- **Result File:** `V:\tf\r\research-starts\cli-backtest-34a247ca99fb561583fb7d18112e2e4b485c365d97820fbb32e94f5ea81d5063\3533b42f0e004d4a87f743e0f4742206\result.json`

| Month (NY) | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % | Notes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2026-05 | \$100,000.00 | \$106,077.42 | +\$6,077.42 | **+6.08%** | \$100,000.00 | 42 (15W/27L) | +\$5,763.09 | \$94.87 | +\$5,668.22 | +5.67% | Full month |
| 2026-06 | \$106,077.42 | \$105,566.49 | -\$510.92 | **-0.48%** | \$105,668.22 | 46 (20W/26L) | -\$35.30 | \$103.46 | -\$138.76 | -0.13% | Full month |
| 2026-07 | \$105,566.49 | \$101,412.14 | -\$4,154.36 | **-3.94%** | \$105,529.46 | 34 (9W/25L) | -\$4,649.84 | \$77.55 | -\$4,727.39 | -4.48% | Full month |
| 2026-08 | \$101,412.14 | \$100,290.06 | -\$1,122.08 | **-1.11%** | \$100,802.07 | 34 (12W/22L) | -\$926.63 | \$77.49 | -\$1,004.12 | -1.00% | Full month |
| 2026-09 | \$100,290.06 | \$96,507.80 | -\$3,782.26 | **-3.77%** | \$99,797.96 | 39 (10W/29L) | -\$3,761.31 | \$88.61 | -\$3,849.92 | -3.86% | Full month |
| 2026-10 | \$96,507.80 | \$99,977.66 | +\$3,469.86 | **+3.60%** | \$95,948.04 | 38 (19W/19L) | +\$4,408.37 | \$86.66 | +\$4,321.71 | +4.50% | Full month; 4 open pos at cutoff |

---

### 2.4 `technical.bollinger-squeeze-breakout@2.0.0` (`c1-bollinger-2.0.0-may-oct-2026`)
- **Treatment vs `@1.0.0`:** Adds `portfolio_rank_mode: close_vs_52w_high_descending`, `exclude_days_before_earnings: 5`, `exit_before_earnings_close: true`, `enable_atr_trailing_stop: true` (`trailing_activation_r: 1.5`, `trailing_stop_atr_multiple: 2.0`, `max_hold_bars: 20`), plus `cash_reserve_pct: 5.0`, `max_new_entries_per_session: 3`.
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `61` accepted / `59` closed (`22W/37L`) / `2` open at cutoff, max close drawdown **`6.32%`** (vs `5.67%` on `@1.0.0`), minimum session cash `\$32,036.43`.
- **Diagnostics:** `EntriesBlockedByEarnings: 3`, `ExitsTriggeredBeforeEarnings: 0`.
- **Exit Attribution (Closed Trades):** `take_profit`: `19` (`+\$17,584.98`), `gap_fill_through_structural_stop`: `2` (`+\$119.86`), `stop_loss`: `32` (`-\$15,140.14`), **`trailing_stop`: `6` (`-\$673.45`)** (vs `@1.0.0`'s `6` `max_hold_bars: 10` exits making `+\$741.24`). Same lesson as `ema21@2.0.0`: the `2.0x ATR` trailing stop gave back `\$1,415` relative to `max_hold_bars: 10`.
- **Result File:** `V:\tf\r\research-starts\cli-backtest-f6a88b1bfc58677dfbd8f59dbedc5dc3638782e5ea66386c12d6ed660e44ef77\1f96a6656bc4411893a964e8a9ac1452\result.json`

| Month (NY) | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % | Notes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2026-05 | \$100,000.00 | \$98,566.93 | -\$1,433.07 | **-1.43%** | \$100,000.00 | 13 (3W/10L) | -\$2,065.67 | \$29.52 | -\$2,095.19 | -2.10% | Full month (`@1.0.0` realized: `-2.64%`) |
| 2026-06 | \$98,566.93 | \$96,230.13 | -\$2,336.80 | **-2.37%** | \$97,904.81 | 18 (5W/13L) | -\$2,754.23 | \$40.42 | -\$2,794.65 | -2.85% | Full month (`@1.0.0` realized: `-1.25%`) |
| 2026-07 | \$96,230.13 | \$95,652.58 | -\$577.56 | **-0.60%** | \$95,110.16 | 4 (2W/2L) | +\$551.44 | \$9.03 | +\$542.41 | +0.57% | Full month (`@1.0.0` realized: `+0.68%`) |
| 2026-08 | \$95,652.58 | \$97,353.56 | +\$1,700.98 | **+1.78%** | \$95,652.58 | 11 (5W/6L) | +\$1,726.09 | \$25.11 | +\$1,700.98 | +1.78% | Full month (`@1.0.0` realized: `+0.45%`) |
| 2026-09 | \$97,353.56 | \$99,070.65 | +\$1,717.09 | **+1.76%** | \$97,353.56 | 4 (2W/2L) | +\$1,668.95 | \$9.13 | +\$1,659.82 | +1.70% | Full month (`@1.0.0` realized: `+2.20%`) |
| 2026-10 | \$99,070.65 | \$102,629.60 | +\$3,558.95 | **+3.59%** | \$99,013.38 | 9 (5W/4L) | +\$2,898.60 | \$20.72 | +\$2,877.88 | +2.91% | Full month; 2 open pos at cutoff (`@1.0.0` realized: `+2.34%`) |

---

### 2.5 `technical.news-orb-swing@2.0.0` (`c1-news-orb-swing-2.0.0-cap2-may-oct-2026`)
- **Treatment vs Uncapped `@2.0.0`:** Untouched `@2.0.0` strategy YAML paired with `cash_reserve_pct: 5.0` and `max_new_entries_per_session: 2`.
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `32` accepted / `29` closed (`10W/19L`) / `3` open at cutoff, max close drawdown **`2.14%`** (down from `2.67%` uncapped), minimum session cash `\$30,355.35`.
- **Diagnostics:** `CatalystDiagnostics: 61,281 / 61,281` usable (`0` dropped).
- **Finding:** Capping to `2` entries/session halved August's realized loss (`-\$1,517.45` vs `-\$2,504.16` uncapped) and cut max DD to `2.14%`, but also dropped clustered May earnings winners (`May` realized shifted from `+\$525.90` uncapped to `-\$1,286.57` capped).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-f47bf6acbea6b07262d61a07fcfb530babc5eb00b1594e5ba49034951ffb5451\c71c06033adf440a918c1f5b10db39e4\result.json`

| Month (NY) | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % | Notes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2026-05 | \$100,000.00 | \$100,039.14 | +\$39.14 | **+0.04%** | \$100,000.00 | 14 (4W/10L) | -\$1,254.62 | \$31.94 | -\$1,286.57 | -1.29% | Full month (uncapped realized: `+0.53%`) |
| 2026-06 | \$100,039.14 | \$100,370.62 | +\$331.48 | **+0.33%** | \$98,713.43 | 5 (2W/3L) | +\$513.41 | \$11.44 | +\$501.97 | +0.51% | Full month (uncapped realized: `+0.51%`) |
| 2026-07 | \$100,370.62 | \$101,044.48 | +\$673.86 | **+0.67%** | \$99,215.41 | 3 (3W/0L) | +\$1,835.78 | \$6.71 | +\$1,829.07 | +1.84% | Full month (uncapped realized: `+1.81%`) |
| 2026-08 | \$101,044.48 | \$99,796.87 | -\$1,247.61 | **-1.23%** | \$101,044.48 | 4 (0W/4L) | -\$1,508.33 | \$9.12 | -\$1,517.45 | -1.50% | Full month (uncapped realized: `-2.43%`) |
| 2026-09 | \$99,796.87 | \$99,306.94 | -\$489.93 | **-0.49%** | \$99,527.02 | 1 (0W/1L) | -\$217.81 | \$2.27 | -\$220.08 | -0.22% | Full month (uncapped realized: `-0.22%`) |
| 2026-10 | \$99,306.94 | \$98,883.56 | -\$423.38 | **-0.43%** | \$99,306.94 | 2 (1W/1L) | +\$295.20 | \$4.47 | +\$290.73 | +0.29% | Full month; 3 open pos at cutoff (uncapped realized: `+0.92%`) |

---

## 3. Operational Findings Discovered During Execution

### 3.1 Phase C2 (`2017–2023` & `2022` Bear Market) Dataset Partition Boundary
- **What was completed:** Published two new frozen swing research screens with frozen FRED `VIXCLS` (`9,332` closes, SHA-256 `bae0bc59...`):
  - `V:\trading_flow\data\research\screens\swing-adr25-top500-20170101-20231231` (`1,759` sessions, manifest SHA-256 `7d9012d6...`)
  - `V:\trading_flow\data\research\screens\swing-adr25-top500-20220101-20221231` (`251` sessions, manifest SHA-256 `c98a4230...`)
- **What stopped Phase C2 execution (exact observed error):**
  - In `V:\trading_flow\data\research\evidence\catalog.db`, the only multi-year daily bar dataset (`64ac6058b54e0ab01e4e1f63df0d6953fc7b6a83489f40c915dfcf41fdf20781`) consists of `152` Parquet partitions chunked by symbol, where **every** partition has `minimumSourceTimestampUtc = 2016-01-04T05:00:00Z` and `maximumSourceTimestampUtc = 2026-10-30T04:00:00Z`.
  - When running a `2022-01-01..2022-12-31` backtest under the standing diagnostic policy, `ResearchObservationBoundary` locks `ProtectedObservationStartUtc = 2023-01-01T05:00:00Z`.
  - `EvidenceCatalogMarketDataProvider.RequireBeforeProtected` (`src/TradingFlow.Data/Evidence/EvidenceCatalogMarketDataProvider.cs:311-313`) inspects each partition's `maximumSourceTimestampUtc` (`2026-10-30`) against `ProtectedCutoff` (`2023-01-01`) and refuses to open the physical Parquet file because it also contains `2023–2026` rows alongside `2016–2022` rows (`"Evidence partition 'request-daily-bars-00000' crosses the protected research boundary 2023-01-01T05:00:00.0000000+00:00. Use a separately published development partition with no holdout observations."`).
  - `TradingFlow.Cli` does not currently have an offline dataset-slicing command to derive a `2016–2023` (or `2016–2022`) development-only dataset from `64ac6058b54e...`.
- **Concrete options to unblock Phase C2 (awaiting user decision):**
  1. **Option A (Recommended — clean physical holdout isolation, offline, zero Alpaca API calls):** Approve a small CLI command (`TradingFlow.Cli evidence-slice-development`) that reads local immutable Parquet partitions from `64ac6058b54e...`, drops rows `>= <end-before>`, writes SHA-256-verified immutable partitions with `maximumSourceTimestampUtc < <end-before>`, and registers the new development-only dataset in `catalog.db`.
  2. **Option B (No code change, uses Alpaca network):** Re-collect a separate `2016-01-01..2023-12-31` daily bar dataset from Alpaca via existing `evidence-collect-normalize`.
  3. **Option C (Fastest diagnostic-only, no code change):** Authorize exact-hash `CliDiagnostics` entries in `research-reviews-local.json` with `observationCutoffUtc: "2026-10-31T04:00:00+00:00"` (simulating only `2022-01-01..2022-12-31` via `time_window`, while noting that `RequireBeforeProtected` is not physically guarding `2024–2025` inside those exact diagnostic runs).

### 3.2 Windows `MAX_PATH` (`260`-Character Limit) in `RollingCandleSeriesStore`
- `BacktestRunner` nests `results_root\research-starts\cli-backtest-<64>\<32>\.run-inputs-<32>\candles\rolling-input-<32>.sqlite` (~`235` characters of fixed suffix).
- Any `results_root` longer than `~15` characters exceeds Windows `MAX_PATH = 259` in native `sqlite3.dll` (`RollingCandleSeriesStore.cs:37`) and fails with `SQLite Error 14: 'unable to open database file'`.
- Phase C1 used `results_root: "V:/tf/r"` (`240`-character path) and succeeded `5/5`. A tiny future design can shorten `.run-inputs-<32>` / `cli-backtest-<64>` nesting or enable `\\?\` extended-length paths if desired.
