# Checkpoint 3 Package C — Phase C2 Multi-Regime Stress Audit (`2020`, `2022`, `2023`, Point-in-Time Top-150 Universe)

**Audit Date:** 2026-12-09  
**Build Verified:** Local `main` commit `7750694` (Release build deployed to `C:\project\tradingflow-site`; at `2026-12-09 00:30` local check, `TradingFlow.Web` returned `{"status":"ok","service":"TradingFlow.Web"}` on `http://127.0.0.1:10088/health`, `TradingFlow.PaperExperiment.SectorFive20261127` and `TradingFlow.NewsReadOnly.Logon` were `Running`; FinBERT sidecar on `http://127.0.0.1:8088/health` was not running at that check — unused by Phase C2's offline `news.enabled: false` runs)  
**Execution Path:** 100% config-driven YAML via official `TradingFlow.Cli.exe backtest` admitted under `C:\project\tradingflow-site\research-reviews-local.json` (`allowCliBacktests: true`, `allowSavedPlans: true`, `research_only_diagnostic: 1`, `HoldoutState: Unopened`). Zero custom C# experiment runners, zero Alpaca network calls (`cache_only`, `ALPACA_*` stripped).  
**Host Resource Envelope:** Executed sequentially with `worker_count: 4` and `DOTNET_GCHeapHardLimitPercent=30`; total host RAM stayed between `46%` and `62%` across all 10 runs (well below the operator's `90%` RAM limit).

> **Reporting Convention (8 October 2026):** Every strategy identity, semantic version, and yearly regime batch is reported separately and strictly by calendar month using New York source-session dates and month-opening equity. No accumulated-period headline returns or pooled multi-strategy totals are shown. Both **Marked-to-Market (MTM)** close equity and **Realized (closed-trade)** P&L are labeled explicitly; open positions at each year's exclusive cutoff (`2021-01-01`, `2023-01-01`, `2024-01-01` NY) remain unliquidated and are noted per run.

---

## 1. Holdout Isolation, Derived Development Datasets & Frozen Point-in-Time `top-150` Screens

All three historical stress windows were sliced offline from local `MarketBarsAsTraded` source dataset `64ac6058b54e0ab01e4e1f63df0d6953fc7b6a83489f40c915dfcf41fdf20781` using the approved `TradingFlow.Cli evidence-slice-development` command (`7750694`). Every derived Parquet dataset physically ends strictly before `2024-01-01T05:00:00Z`, leaving the `2024–2025` protected holdout (`HoldoutState: Unopened`) untouched and physically absent from disk inside every Phase C2 dataset.

Per the operator's universe approval, each yearly stress screen uses point-in-time `--liquidity-tier 1-150` ranked daily by 20-session prior average dollar volume (targeting institutional large-cap liquidity without introducing late-2026 market-cap survivorship bias), combined with prior close `>= \$5`, 20-day ADV `>= \$20M`, 20-day ADR `>= 2.5%`, `>= 253` trading sessions of prior history, 253-session split exclusion, ETF/fund exclusion (`finviz-funds-20261102.txt`, SHA-256 `bd5d1289...`), and frozen FRED `VIXCLS` (`fred-vixcls.csv`, SHA-256 `bae0bc59...`).

| Stress Window & Market Regime | Derived Daily Bars Dataset ID | Retained Rows & Max Source Timestamp (UTC) | Frozen `top-150` Screen Folder (`eligible.csv` SHA-256) | NY Sessions & Unique Tickers |
| --- | --- | --- | --- | --- |
| **`2022` Bear Market** (sustained rate-hike drawdown, SPY below falling 50-SMA for most of year, VIX elevated) | `a3c43000218e3c6eea9f9b5a1fdb844affc3310389ea8943174c827fcbaf3e7d` | `11,840,061` rows (`2016-01-04T05:00:00Z` to `2022-12-30T05:00:00Z`, `< 2023-01-01T05:00:00Z`) | `swing-adr25-top150-20220101-20221231` (`073594a3...`) | `251` sessions, `396` unique tickers |
| **`2020` COVID Crash & V-Recovery** (sharp Feb–Mar shock, sustained high VIX Mar–Jul & Sep–Nov, late-year melt-up) | `4dd80a341c09ee416157adbb4262643293eadbd10d38cae9ff7c492fc674b971` | `7,970,778` rows (`2016-01-04T05:00:00Z` to `2020-12-31T05:00:00Z`, `< 2021-01-01T05:00:00Z`) | `swing-adr25-top150-20200101-20201231` (`f0b06a94...`) | `253` sessions, `622` unique tickers |
| **`2023` Choppy Narrow-Breadth Transition** (regional bank shock, narrow mega-cap leadership, Aug–Oct correction, Dec rally) | `4127d911ee6029fbdafd787f6c9daf9a458144f8eb548595fc3317b7d34234c2` | `13,882,513` rows (`2016-01-04T05:00:00Z` to `2023-12-29T05:00:00Z`, `< 2024-01-01T05:00:00Z`) | `swing-adr25-top150-20230101-20231231` (`a0ad204d...`) | `250` sessions, `523` unique tickers |

### Explicit Historical Data Gaps & Fail-Closed Disclusions

1. **No Archived `2020–2023` Alpaca News (`news.enabled: false`):** The local research catalog (`V:\trading_flow\data\research\evidence\catalog.db`) does not contain archived `2020`, `2022`, or `2023` Alpaca news across these 396–622 ticker universes. All 10 completed Phase C2 runs are pure-technical strategies that do not declare a news catalyst requirement, run with `news.enabled: false`.
2. **`technical.rubber-band-reclaim@2.0.0` Properly Refused (`2020`, `2022`, `2023`):** Because `rubber-band-reclaim@2.0.0` declares `veto_fresh_news_hours: 48.0`, `BacktestRunner.ValidateRun` fails closed whenever `news.enabled` is `false`. We intentionally did **not** disable or weaken its news veto to force a synthetic run. Its `2020–2023` behavior remains **unverified due to missing historical Alpaca news archives**; verifying it on `2020–2023` requires either archiving historical `2020–2023` Alpaca news for those symbols or approving a separate pure-technical research variant (`@2.1.0-nonews`) with distinct strategy identity.
3. **No Pre-Earnings Schedule Coverage Prior to `2026-06-16`:** `EarningsCalendarEvents` in `tradingflow.db` begins `2026-06-16`. None of the 10 tested `@1.0.0` / `@1.1.0` Phase C2 strategies declare `exclude_days_before_earnings`, so no silent missing-schedule skip occurred, and real earnings gap risk is fully present inside their historical stop-loss/gap-fill outcomes.

---

## 2. Shared Execution & Risk Controls Across All 10 Runs

All 10 completed runs used `\$100,000` starting capital, `0.5%` account risk per trade, `20%` max position notional, `10` max concurrent positions, `cash_reserve_pct: 5.0`, `max_new_entries_per_session: 3`, `\$1/side` fixed commission + SEC/FINRA fees + `5 bps` slippage, native daily next-open execution (`prior-close-plan-next-open-fill-kept-gap-exits-as-traded-v1`), and for short strategies `1.0%` annual borrow cost + SEC Rule 201 uptick/SSR enforcement. Every single run exited **`rc=0`**, set `EconomicResultsComplete: true`, and passed full `BacktestArtifactIntegrity.VerifyManifestAsync` verification.

---

## 3. `2022` Bear Market Stress Tests (`2022-01-01` to `2022-12-31`, `251` NY Sessions)

### 3.1 `technical.bollinger-squeeze-breakdown@1.0.0` (`c2-top150-2022-bollinger-breakdown-1.0.0` — Short Bear Hedge)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `22` accepted / `22` closed (`13W/9L`, `59.1%` win rate) / `0` open at cutoff, max close drawdown **`2.49%`**, minimum session cash `\$100,000.00`.
- **Exit Attribution (Closed Trades):** `take_profit`: `10` (`+\$10,842.55`), `max_hold_bars`: `3` (`+\$1,582.13`), `stop_loss`: `9` (`-\$3,641.35`).
- **Best / Worst Trades:** Best `BILL` (`2022-04-22..05-06`, `+\$1,606.12`), `JD` (`+\$1,435.72`), `CCL` (`+\$1,315.37`); Worst `META` (`2022-04-22..04-28`, `-\$692.30`), `DDOG` (`-\$519.30`), `ASML` (`-\$477.41`).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-9ba2019ef443854e20c202cf94efd655bfccc8bf2c8bf886d52b444a8f68a215\3748c0be1af245f9be0f3716859c8da5\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees & Borrow | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2022-01 | 20 | \$100,000.00 | \$100,000.00 | +\$0.00 | **+0.00%** | \$100,000.00 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-02 | 19 | \$100,000.00 | \$100,000.00 | +\$0.00 | **+0.00%** | \$100,000.00 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-03 | 23 | \$100,000.00 | \$102,392.99 | +\$2,392.99 | **+2.39%** | \$100,000.00 | 2 (2W/0L) | +\$2,399.67 | \$6.68 | +\$2,392.99 | +2.39% |
| 2022-04 | 20 | \$102,392.99 | \$102,875.30 | +\$482.31 | **+0.47%** | \$102,392.99 | 1 (0W/1L) | -\$688.32 | \$3.98 | -\$692.30 | -0.68% |
| 2022-05 | 21 | \$102,875.30 | \$107,824.75 | +\$4,949.45 | **+4.81%** | \$101,700.69 | 10 (7W/3L) | +\$6,171.21 | \$47.15 | +\$6,124.07 | +6.02% |
| 2022-06 | 21 | \$107,824.75 | \$109,195.68 | +\$1,370.93 | **+1.27%** | \$107,824.75 | 5 (3W/2L) | +\$1,392.85 | \$21.92 | +\$1,370.93 | +1.27% |
| 2022-07 | 20 | \$109,195.68 | \$108,852.23 | -\$343.45 | **-0.31%** | \$109,195.68 | 1 (0W/1L) | -\$341.03 | \$2.42 | -\$343.45 | -0.31% |
| 2022-08 | 23 | \$108,852.23 | \$108,852.23 | +\$0.00 | **+0.00%** | \$108,852.23 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-09 | 21 | \$108,852.23 | \$108,852.23 | +\$0.00 | **+0.00%** | \$108,852.23 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-10 | 21 | \$108,852.23 | \$109,302.63 | +\$450.39 | **+0.41%** | \$108,852.23 | 2 (1W/1L) | +\$456.49 | \$6.09 | +\$450.39 | +0.41% |
| 2022-11 | 21 | \$109,302.63 | \$108,783.33 | -\$519.30 | **-0.48%** | \$109,302.63 | 1 (0W/1L) | -\$516.49 | \$2.81 | -\$519.30 | -0.48% |
| 2022-12 | 21 | \$108,783.33 | \$108,783.33 | +\$0.00 | **+0.00%** | \$108,783.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |

---

### 3.2 `technical.ema21-rejection-short@1.1.0` (`c2-top150-2022-ema21-rejection-short-1.1.0` — Short MTR-14)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `186` accepted / `186` closed (`54W/132L`, `29.0%` win rate) / `0` open at cutoff, max close drawdown **`21.53%`**, minimum session cash `\$88,493.38`.
- **Exit Attribution (Closed Trades):** `take_profit`: `40` (`+\$38,342.48`), `max_hold_bars`: `21` (`+\$4,043.70`), `stop_loss`: `122` (`-\$52,317.34`), `gap_fill_through_structural_stop`: `3` (`-\$1,575.46`).
- **Diagnostic Finding:** Overtraded violent bear-market short-covering rallies (`Jul 2022`: `3W/22L`, `-7.04%` MTM; `Oct 2022`: `3W/26L`, `-8.68%` MTM; `Nov 2022`: `3W/12L`, `-3.48%` MTM). **Verdict: Eliminate.**
- **Result File:** `V:\tf\r\research-starts\cli-backtest-90f51dce04a91483be06e6ebdaa0d26d147c4f89865de7f373a99a6ee647e0d3\5c7575278fc54e80bbc8bbd88e8c64eb\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees & Borrow | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2022-01 | 20 | \$100,000.00 | \$98,875.19 | -\$1,124.81 | **-1.12%** | \$100,000.00 | 2 (0W/2L) | -\$1,119.09 | \$5.73 | -\$1,124.81 | -1.12% |
| 2022-02 | 19 | \$98,875.19 | \$98,727.39 | -\$147.80 | **-0.15%** | \$98,875.19 | 16 (7W/9L) | +\$307.16 | \$69.44 | +\$237.72 | +0.24% |
| 2022-03 | 23 | \$98,727.39 | \$103,578.17 | +\$4,850.78 | **+4.91%** | \$99,112.91 | 27 (12W/15L) | +\$4,572.94 | \$107.67 | +\$4,465.27 | +4.51% |
| 2022-04 | 20 | \$103,578.17 | \$105,756.00 | +\$2,177.83 | **+2.10%** | \$103,578.17 | 13 (5W/8L) | -\$169.63 | \$52.30 | -\$221.93 | -0.21% |
| 2022-05 | 21 | \$105,756.00 | \$101,225.76 | -\$4,530.24 | **-4.28%** | \$103,356.24 | 32 (8W/24L) | -\$2,006.92 | \$123.56 | -\$2,130.48 | -2.06% |
| 2022-06 | 21 | \$101,225.76 | \$107,999.51 | +\$6,773.75 | **+6.69%** | \$101,225.76 | 27 (13W/14L) | +\$5,892.86 | \$103.91 | +\$5,788.96 | +5.72% |
| 2022-07 | 20 | \$107,999.51 | \$100,400.37 | -\$7,599.14 | **-7.04%** | \$107,014.72 | 25 (3W/22L) | -\$6,507.75 | \$106.60 | -\$6,614.35 | -6.18% |
| 2022-08 | 23 | \$100,400.37 | \$100,400.37 | +\$0.00 | **+0.00%** | \$100,400.37 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-09 | 21 | \$100,400.37 | \$100,400.37 | +\$0.00 | **+0.00%** | \$100,400.37 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-10 | 21 | \$100,400.37 | \$91,686.76 | -\$8,713.61 | **-8.68%** | \$100,400.37 | 29 (3W/26L) | -\$8,529.59 | \$94.14 | -\$8,623.72 | -8.59% |
| 2022-11 | 21 | \$91,686.76 | \$88,493.38 | -\$3,193.38 | **-3.48%** | \$91,776.65 | 15 (3W/12L) | -\$3,231.50 | \$51.77 | -\$3,283.27 | -3.58% |
| 2022-12 | 21 | \$88,493.38 | \$88,493.38 | +\$0.00 | **+0.00%** | \$88,493.38 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |

---

### 3.3 `technical.parabolic-exhaustion-short@1.0.0` (`c2-top150-2022-parabolic-exhaustion-short-1.0.0` — Short Exhaustion)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `26` accepted / `26` closed (`9W/17L`, `34.6%` win rate) / `0` open at cutoff, max close drawdown **`3.57%`**, minimum session cash `\$99,697.54`.
- **Exit Attribution (Closed Trades):** `take_profit`: `7` (`+\$5,950.92`), `max_hold_bars`: `3` (`+\$650.64`), `stop_loss`: `15` (`-\$6,631.24`), `gap_fill_through_structural_stop`: `1` (`-\$272.79`).
- **Diagnostic Finding:** Gave back Q1–Q2 gains during Oct–Nov energy/cyclical squeezes (`0W/6L` in Nov 2022). Clearly dominated by `bollinger-squeeze-breakdown@1.0.0`. **Verdict: Eliminate.**
- **Result File:** `V:\tf\r\research-starts\cli-backtest-549db6349b6ad558e0a8ab6727e9c6a03c05260eeef45b6ce24a32a14ebda408\3b38d53a1c274415b33a059b0c35c85f\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees & Borrow | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2022-01 | 20 | \$100,000.00 | \$100,000.00 | +\$0.00 | **+0.00%** | \$100,000.00 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-02 | 19 | \$100,000.00 | \$102,377.00 | +\$2,377.00 | **+2.38%** | \$100,000.00 | 5 (3W/2L) | +\$2,584.69 | \$15.16 | +\$2,569.53 | +2.57% |
| 2022-03 | 23 | \$102,377.00 | \$101,170.20 | -\$1,206.80 | **-1.18%** | \$102,569.53 | 5 (1W/4L) | -\$1,380.20 | \$19.13 | -\$1,399.33 | -1.36% |
| 2022-04 | 20 | \$101,170.20 | \$101,480.90 | +\$310.70 | **+0.31%** | \$101,170.20 | 3 (1W/2L) | -\$224.99 | \$12.43 | -\$237.42 | -0.23% |
| 2022-05 | 21 | \$101,480.90 | \$103,392.74 | +\$1,911.83 | **+1.88%** | \$100,932.78 | 3 (3W/0L) | +\$2,477.95 | \$17.99 | +\$2,459.96 | +2.44% |
| 2022-06 | 21 | \$103,392.74 | \$102,904.97 | -\$487.76 | **-0.47%** | \$103,392.74 | 1 (0W/1L) | -\$484.37 | \$3.39 | -\$487.76 | -0.47% |
| 2022-07 | 20 | \$102,904.97 | \$102,904.97 | +\$0.00 | **+0.00%** | \$102,904.97 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-08 | 23 | \$102,904.97 | \$102,904.97 | +\$0.00 | **+0.00%** | \$102,904.97 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-09 | 21 | \$102,904.97 | \$102,904.97 | +\$0.00 | **+0.00%** | \$102,904.97 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-10 | 21 | \$102,904.97 | \$101,554.76 | -\$1,350.22 | **-1.31%** | \$102,904.97 | 3 (1W/2L) | -\$1,133.39 | \$15.05 | -\$1,148.45 | -1.12% |
| 2022-11 | 21 | \$101,554.76 | \$99,697.54 | -\$1,857.22 | **-1.83%** | \$101,756.53 | 6 (0W/6L) | -\$2,038.31 | \$20.68 | -\$2,058.99 | -2.02% |
| 2022-12 | 21 | \$99,697.54 | \$99,697.54 | +\$0.00 | **+0.00%** | \$99,697.53 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |

---

### 3.4 `technical.ema21-trend-pullback@1.1.0` (`c2-top150-2022-ema21-1.1.0` — Long MTR-14 Bear-Gate Test)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `25` accepted / `25` closed (`4W/21L`, `16.0%` win rate) / `0` open at cutoff, max close drawdown **`3.55%`**, minimum session cash `\$56,300.85`.
- **Exit Attribution (Closed Trades):** `take_profit`: `4` (`+\$2,402.70`), `max_hold_bars`: `1` (`-\$34.09`), `stop_loss`: `20` (`-\$5,514.40`).
- **Diagnostic Finding:** The SPY/VIX regime gate kept the long book flat across `Feb–Jul` and `Oct–Nov` 2022, limiting damage to the brief August bear-market rally trap (`1W/14L`, `-2.86%` MTM).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-9a6c09145fcec679f506316a2f5c1745ec26dd2904e63dea43e7c6d1dcc23890\af0954275e2344de9f32f1e7e0541f16\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2022-01 | 20 | \$100,000.00 | \$100,063.90 | +\$63.90 | **+0.06%** | \$100,000.00 | 8 (3W/5L) | +\$82.29 | \$18.39 | +\$63.90 | +0.06% |
| 2022-02 | 19 | \$100,063.90 | \$100,063.90 | +\$0.00 | **+0.00%** | \$100,063.90 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-03 | 23 | \$100,063.90 | \$100,063.90 | +\$0.00 | **+0.00%** | \$100,063.90 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-04 | 20 | \$100,063.90 | \$100,063.90 | +\$0.00 | **+0.00%** | \$100,063.90 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-05 | 21 | \$100,063.90 | \$100,063.90 | +\$0.00 | **+0.00%** | \$100,063.90 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-06 | 21 | \$100,063.90 | \$100,063.90 | +\$0.00 | **+0.00%** | \$100,063.90 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-07 | 20 | \$100,063.90 | \$100,063.90 | +\$0.00 | **+0.00%** | \$100,063.90 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-08 | 23 | \$100,063.90 | \$97,197.68 | -\$2,866.22 | **-2.86%** | \$100,063.90 | 15 (1W/14L) | -\$2,862.42 | \$32.82 | -\$2,895.24 | -2.89% |
| 2022-09 | 21 | \$97,197.68 | \$97,134.57 | -\$63.10 | **-0.06%** | \$97,168.66 | 1 (0W/1L) | -\$31.95 | \$2.14 | -\$34.09 | -0.04% |
| 2022-10 | 21 | \$97,134.57 | \$97,134.57 | +\$0.00 | **+0.00%** | \$97,134.57 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-11 | 21 | \$97,134.57 | \$97,134.57 | +\$0.00 | **+0.00%** | \$97,134.57 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-12 | 21 | \$97,134.57 | \$96,854.22 | -\$280.36 | **-0.29%** | \$97,134.57 | 1 (0W/1L) | -\$278.07 | \$2.29 | -\$280.36 | -0.29% |

---

### 3.5 `technical.bollinger-squeeze-breakout@1.0.0` (`c2-top150-2022-bollinger-1.0.0` — Long Breakout Bear-Gate Test)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `8` accepted / `8` closed (`4W/4L`, `50.0%` win rate) / `0` open at cutoff, max close drawdown **`0.79%`**, minimum session cash `\$79,697.75`.
- **Exit Attribution (Closed Trades):** `take_profit`: `3` (`+\$1,572.19`), `max_hold_bars`: `1` (`+\$206.11`), `stop_loss`: `4` (`-\$1,486.42`).
- **Diagnostic Finding:** Exceptional bear-market capital preservation: only `8` entries fired all year (`Jan` energy breakouts + `Aug` bear-rally window), closing the 2022 bear market slightly above `\$100,000` with just `0.79%` max drawdown.
- **Result File:** `V:\tf\r\research-starts\cli-backtest-a2000f970d10d3dde9b448dbf6dfd74fb41487e7b11379d8d956103bd41644eb\9d3475274061456f99981370faeb6908\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2022-01 | 20 | \$100,000.00 | \$100,628.33 | +\$628.33 | **+0.63%** | \$100,000.00 | 3 (2W/1L) | +\$635.38 | \$7.06 | +\$628.33 | +0.63% |
| 2022-02 | 19 | \$100,628.33 | \$100,628.33 | +\$0.00 | **+0.00%** | \$100,628.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-03 | 23 | \$100,628.33 | \$100,628.33 | +\$0.00 | **+0.00%** | \$100,628.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-04 | 20 | \$100,628.33 | \$100,628.33 | +\$0.00 | **+0.00%** | \$100,628.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-05 | 21 | \$100,628.33 | \$100,628.33 | +\$0.00 | **+0.00%** | \$100,628.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-06 | 21 | \$100,628.33 | \$100,628.33 | +\$0.00 | **+0.00%** | \$100,628.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-07 | 20 | \$100,628.33 | \$100,628.33 | +\$0.00 | **+0.00%** | \$100,628.33 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-08 | 23 | \$100,628.33 | \$100,213.32 | -\$415.00 | **-0.41%** | \$100,628.33 | 4 (1W/3L) | -\$534.03 | \$8.52 | -\$542.56 | -0.54% |
| 2022-09 | 21 | \$100,213.32 | \$100,291.88 | +\$78.56 | **+0.08%** | \$100,085.77 | 1 (1W/0L) | +\$208.29 | \$2.18 | +\$206.11 | +0.21% |
| 2022-10 | 21 | \$100,291.88 | \$100,291.88 | +\$0.00 | **+0.00%** | \$100,291.88 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-11 | 21 | \$100,291.88 | \$100,291.88 | +\$0.00 | **+0.00%** | \$100,291.88 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2022-12 | 21 | \$100,291.88 | \$100,291.88 | +\$0.00 | **+0.00%** | \$100,291.88 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |

---

## 4. `2020` COVID Crash & V-Recovery Stress Tests (`2020-01-01` to `2020-12-31`, `253` NY Sessions)

### 4.1 `technical.ema21-trend-pullback@1.1.0` (`c2-top150-2020-ema21-1.1.0` — Long MTR-14)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `110` accepted / `105` closed (`34W/71L`, `32.4%` win rate) / `5` open at cutoff, max close drawdown **`5.73%`**, minimum session cash `\$9,395.41`.
- **Exit Attribution (Closed Trades):** `take_profit`: `29` (`+\$21,303.28`), `max_hold_bars`: `8` (`+\$922.39`), `gap_fill_through_structural_stop`: `1` (`+\$294.05`), `stop_loss`: `67` (`-\$22,208.78`).
- **Diagnostic Finding:** The FRED `VIXCLS <= 22` gate cleanly sat out `Mar–Jul` and `Oct 2020`, preventing catastrophic COVID-crash drawdowns (`5.73%` max DD across the whole year).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-4049606f281a51cbe4d6ee6100530aeefde95b8fccdc71cfe51f1c534d8d4c9b\9f3ee9d7a65648889b657d012c076f5f\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2020-01 | 21 | \$100,000.00 | \$96,796.17 | -\$3,203.83 | **-3.20%** | \$100,000.00 | 40 (9W/31L) | -\$2,579.49 | \$92.00 | -\$2,671.49 | -2.67% |
| 2020-02 | 19 | \$96,796.17 | \$98,178.40 | +\$1,382.24 | **+1.43%** | \$97,328.51 | 32 (11W/21L) | +\$923.57 | \$73.68 | +\$849.89 | +0.87% |
| 2020-03 | 22 | \$98,178.40 | \$98,178.40 | +\$0.00 | **+0.00%** | \$98,178.40 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-04 | 21 | \$98,178.40 | \$98,178.40 | +\$0.00 | **+0.00%** | \$98,178.40 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-05 | 20 | \$98,178.40 | \$98,178.40 | +\$0.00 | **+0.00%** | \$98,178.40 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-06 | 22 | \$98,178.40 | \$98,178.40 | +\$0.00 | **+0.00%** | \$98,178.40 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-07 | 22 | \$98,178.40 | \$98,178.40 | +\$0.00 | **+0.00%** | \$98,178.40 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-08 | 21 | \$98,178.40 | \$100,031.59 | +\$1,853.19 | **+1.89%** | \$98,178.40 | 4 (3W/1L) | +\$1,370.64 | \$8.90 | +\$1,361.73 | +1.39% |
| 2020-09 | 21 | \$100,031.59 | \$100,111.59 | +\$80.00 | **+0.08%** | \$99,540.13 | 2 (2W/0L) | +\$575.73 | \$4.28 | +\$571.45 | +0.57% |
| 2020-10 | 22 | \$100,111.59 | \$100,111.59 | +\$0.00 | **+0.00%** | \$100,111.59 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-11 | 20 | \$100,111.59 | \$99,992.32 | -\$119.27 | **-0.12%** | \$100,111.59 | 2 (1W/1L) | +\$248.28 | \$4.36 | +\$243.91 | +0.24% |
| 2020-12 | 22 | \$99,992.32 | \$100,862.51 | +\$870.19 | **+0.87%** | \$100,355.50 | 25 (8W/17L) | +\$10.38 | \$54.94 | -\$44.57 | -0.04% |

*(5 open positions remained unliquidated at the `2020-12-31` session close; MTM close equity `\$100,862.51` reflects unrealized open mark vs realized close equity `\$100,310.94`.)*

---

### 4.2 `technical.bollinger-squeeze-breakout@1.0.0` (`c2-top150-2020-bollinger-1.0.0` — Long Breakout)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `32` accepted / `32` closed (`12W/20L`, `37.5%` win rate) / `0` open at cutoff, max close drawdown **`4.25%`**, minimum session cash `\$20,676.76`.
- **Exit Attribution (Closed Trades):** `take_profit`: `9` (`+\$5,648.25`), `max_hold_bars`: `3` (`+\$724.02`), `stop_loss`: `20` (`-\$8,705.31`).
- **Diagnostic Finding:** The VIX gate kept the strategy out of `Mar–Jul` and `Sep–Nov` 2020; losses were concentrated in pre-COVID `Jan 2020` (`-3.08%`, including `NKTR` `-\$1,553.17` gap stop), keeping full-year crash drawdown tightly capped at `4.25%`.
- **Result File:** `V:\tf\r\research-starts\cli-backtest-706f0e517367f038a86a73bdf51fb2cc6df189334e73196f49d6f9ed811d1d7a\88fc3d95658242338faedbd5bac518bf\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2020-01 | 21 | \$100,000.00 | \$96,918.07 | -\$3,081.93 | **-3.08%** | \$100,000.00 | 19 (6W/13L) | -\$3,037.72 | \$44.20 | -\$3,081.93 | -3.08% |
| 2020-02 | 19 | \$96,918.07 | \$97,854.30 | +\$936.23 | **+0.97%** | \$96,918.07 | 5 (3W/2L) | +\$947.72 | \$11.49 | +\$936.23 | +0.97% |
| 2020-03 | 22 | \$97,854.30 | \$97,854.30 | +\$0.00 | **+0.00%** | \$97,854.30 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-04 | 21 | \$97,854.30 | \$97,854.30 | +\$0.00 | **+0.00%** | \$97,854.30 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-05 | 20 | \$97,854.30 | \$97,854.30 | +\$0.00 | **+0.00%** | \$97,854.30 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-06 | 22 | \$97,854.30 | \$97,854.30 | +\$0.00 | **+0.00%** | \$97,854.30 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-07 | 22 | \$97,854.30 | \$97,854.30 | +\$0.00 | **+0.00%** | \$97,854.30 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-08 | 21 | \$97,854.30 | \$98,514.42 | +\$660.11 | **+0.67%** | \$97,854.30 | 3 (2W/1L) | +\$666.83 | \$6.71 | +\$660.11 | +0.67% |
| 2020-09 | 21 | \$98,514.42 | \$98,514.42 | +\$0.00 | **+0.00%** | \$98,514.42 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-10 | 22 | \$98,514.42 | \$98,514.42 | +\$0.00 | **+0.00%** | \$98,514.42 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-11 | 20 | \$98,514.42 | \$98,514.42 | +\$0.00 | **+0.00%** | \$98,514.42 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2020-12 | 22 | \$98,514.42 | \$97,666.96 | -\$847.45 | **-0.86%** | \$98,514.42 | 5 (1W/4L) | -\$836.46 | \$10.99 | -\$847.45 | -0.86% |

---

### 4.3 `technical.bollinger-squeeze-breakdown@1.0.0` (`c2-top150-2020-bollinger-breakdown-1.0.0` — Short Bear Hedge)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `0` accepted / `0` closed / `0` open, max close drawdown **`0.00%`**, minimum session cash `\$100,000.00`.
- **Diagnostic Finding:** The 3-week March 2020 COVID plunge expanded volatility immediately rather than forming compressed Bollinger squeezes under a 20-day falling SPY 50-SMA, so `0` short entries fired — cleanly avoiding the violent April–May 2020 short-covering squeeze while proving the breakdown filter fires selectively in persistent bear trends (`2022`) rather than V-shaped shocks (`2020`).
- **Result File:** `V:\tf\r\research-starts\cli-backtest-044b977da1e9b78313780d86b937750137a4961359345cf9c0818d29e0ce68fe\b7596af6172b458592a90931b78fd702\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees & Borrow | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2020-01 through 2020-12 (all 12 months) | 253 total (`19–22/mo`) | \$100,000.00 | \$100,000.00 | +\$0.00 | **+0.00%** | \$100,000.00 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |

---

## 5. `2023` Choppy Post-Bear Transition Stress Tests (`2023-01-01` to `2023-12-31`, `250` NY Sessions)

### 5.1 `technical.ema21-trend-pullback@1.1.0` (`c2-top150-2023-ema21-1.1.0` — Long MTR-14 — **Critical Kill Finding**)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `243` accepted / `233` closed (`65W/168L`, `27.9%` win rate) / `10` open at cutoff, max close drawdown **`21.24%`**, minimum session cash `\$3,648.19`.
- **Exit Attribution (Closed Trades):** `take_profit`: `49` (`+\$27,576.81`), `max_hold_bars`: `24` (`+\$2,118.21`), `gap_fill_through_structural_stop`: `1` (`+\$64.77`), `stop_loss`: `159` (`-\$47,633.71`).
- **Diagnostic Finding:** **This single stress test saved the desk from promoting a regime-fragile strategy.** Although `ema21@1.1.0` had strong months during the calm broad-breadth `May–Oct 2026` run, narrow mega-cap leadership and recurring pullbacks in `2023` produced `159` stop-losses (`Feb`: `-5.38%`, `Apr`: `-7.43%`, `Aug`: `-7.13%`, `Sep`: `-4.45%`) and a **`21.24%` close drawdown**. **Verdict: Do not promote `ema21@1.1.0`.**
- **Result File:** `V:\tf\r\research-starts\cli-backtest-a8547f9a397b34475acee6c43e56a421614a04ade269c6f22bdb6563b38faf1b\11e43b24ee8d44a7b9b94dc381efafa4\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2023-01 | 20 | \$100,000.00 | \$97,959.88 | -\$2,040.12 | **-2.04%** | \$100,000.00 | 13 (2W/11L) | -\$2,475.46 | \$28.54 | -\$2,504.00 | -2.50% |
| 2023-02 | 19 | \$97,959.88 | \$92,690.30 | -\$5,269.58 | **-5.38%** | \$97,496.00 | 29 (4W/25L) | -\$4,887.10 | \$64.08 | -\$4,951.18 | -5.08% |
| 2023-03 | 23 | \$92,690.30 | \$92,061.66 | -\$628.64 | **-0.68%** | \$92,544.82 | 18 (4W/14L) | -\$1,299.19 | \$39.61 | -\$1,338.80 | -1.45% |
| 2023-04 | 19 | \$92,061.66 | \$85,225.51 | -\$6,836.15 | **-7.43%** | \$91,206.02 | 28 (3W/25L) | -\$6,132.72 | \$61.82 | -\$6,194.54 | -6.79% |
| 2023-05 | 22 | \$85,225.51 | \$86,641.04 | +\$1,415.53 | **+1.66%** | \$85,011.49 | 31 (12W/19L) | +\$1,192.27 | \$69.38 | +\$1,122.89 | +1.32% |
| 2023-06 | 21 | \$86,641.04 | \$89,478.97 | +\$2,837.93 | **+3.28%** | \$86,134.37 | 23 (11W/12L) | +\$1,117.14 | \$51.80 | +\$1,065.34 | +1.24% |
| 2023-07 | 20 | \$89,478.97 | \$89,141.94 | -\$337.04 | **-0.38%** | \$87,199.71 | 32 (14W/18L) | +\$207.48 | \$72.26 | +\$135.22 | +0.16% |
| 2023-08 | 23 | \$89,141.94 | \$82,785.63 | -\$6,356.31 | **-7.13%** | \$87,334.93 | 26 (3W/23L) | -\$5,244.42 | \$58.27 | -\$5,302.69 | -6.07% |
| 2023-09 | 20 | \$82,785.63 | \$79,097.86 | -\$3,687.76 | **-4.45%** | \$82,032.24 | 15 (1W/14L) | -\$2,900.86 | \$33.52 | -\$2,934.38 | -3.58% |
| 2023-10 | 22 | \$79,097.86 | \$79,097.86 | +\$0.00 | **+0.00%** | \$79,097.86 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2023-11 | 21 | \$79,097.86 | \$79,097.86 | +\$0.00 | **+0.00%** | \$79,097.86 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2023-12 | 20 | \$79,097.86 | \$81,225.36 | +\$2,127.49 | **+2.69%** | \$79,097.86 | 18 (11W/7L) | +\$3,068.85 | \$40.63 | +\$3,028.21 | +3.83% |

*(10 open positions remained unliquidated at the `2023-12-29` session close; MTM close equity `\$81,225.36` vs realized close equity `\$82,126.08`.)*

---

### 5.2 `technical.bollinger-squeeze-breakout@1.0.0` (`c2-top150-2023-bollinger-1.0.0` — Long Breakout — **Durable Core**)
- **Audit Metadata:** `rc=0`, `EconomicResultsComplete: true`, `71` accepted / `68` closed (`24W/44L`, `35.3%` win rate) / `3` open at cutoff, max close drawdown **`5.54%`**, minimum session cash `\$20,364.11`.
- **Exit Attribution (Closed Trades):** `take_profit`: `18` (`+\$15,030.20`), `max_hold_bars`: `7` (`+\$2,364.57`), `stop_loss`: `43` (`-\$15,499.00`).
- **Best / Worst Trades:** Best `OKTA` (`2023-12-04..12-14`, `+\$1,193.27`), `LSCC` (`+\$1,155.06`), `LI` (`+\$1,014.79`); Worst `NIO` (`2023-01-24..02-03`, `-\$942.85`), `NET` (`-\$722.20`), `BEKE` (`-\$699.42`).
- **Diagnostic Finding:** In the exact same choppy `2023` tape that inflicted `-21.24%` drawdown on `ema21@1.1.0`, `bollinger-squeeze-breakout@1.0.0` kept drawdown to **`5.54%`**, absorbed Q1 chop cleanly, captured the summer (`Jun` `+3.12%`, `Jul` `+2.53%`) and `Dec` (`+2.80%`) breakout expansions, and finished above `\$100,000` on both MTM (`\$101,788.47`) and realized (`\$101,895.76`) bases.
- **Result File:** `V:\tf\r\research-starts\cli-backtest-e672e581de2564e96f1969dd8768e8280b9f4a9029f1f34cdc2bcd23f89e68cf\d4232085616146be8773c008844d4486\result.json`

| Month (NY) | Sessions | MTM Open Equity | MTM Close Equity | MTM Monthly P&L | MTM Monthly % | Realized Open Equity | Closed (W/L) | Gross P&L | Fees | Realized Net P&L | Realized Monthly % |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2023-01 | 20 | \$100,000.00 | \$99,229.22 | -\$770.78 | **-0.77%** | \$100,000.00 | 3 (0W/3L) | -\$680.61 | \$6.52 | -\$687.13 | -0.69% |
| 2023-02 | 19 | \$99,229.22 | \$96,461.75 | -\$2,767.47 | **-2.79%** | \$99,312.87 | 10 (1W/9L) | -\$2,829.37 | \$21.75 | -\$2,851.13 | -2.87% |
| 2023-03 | 23 | \$96,461.75 | \$96,194.22 | -\$267.53 | **-0.28%** | \$96,461.75 | 1 (0W/1L) | -\$265.30 | \$2.23 | -\$267.53 | -0.28% |
| 2023-04 | 19 | \$96,194.22 | \$95,170.34 | -\$1,023.87 | **-1.06%** | \$96,194.22 | 5 (1W/4L) | -\$1,024.70 | \$11.18 | -\$1,035.88 | -1.08% |
| 2023-05 | 22 | \$95,170.34 | \$95,295.28 | +\$124.94 | **+0.13%** | \$95,158.34 | 12 (4W/8L) | +\$164.68 | \$27.74 | +\$136.94 | +0.14% |
| 2023-06 | 21 | \$95,295.28 | \$98,272.26 | +\$2,976.98 | **+3.12%** | \$95,295.28 | 5 (3W/2L) | +\$2,159.62 | \$11.56 | +\$2,148.06 | +2.25% |
| 2023-07 | 20 | \$98,272.26 | \$100,756.85 | +\$2,484.59 | **+2.53%** | \$97,443.34 | 17 (9W/8L) | +\$3,460.64 | \$39.26 | +\$3,421.38 | +3.51% |
| 2023-08 | 23 | \$100,756.85 | \$99,974.20 | -\$782.65 | **-0.78%** | \$100,864.72 | 5 (1W/4L) | -\$878.99 | \$11.54 | -\$890.52 | -0.88% |
| 2023-09 | 20 | \$99,974.20 | \$99,014.74 | -\$959.46 | **-0.96%** | \$99,974.20 | 4 (1W/3L) | -\$950.25 | \$9.21 | -\$959.46 | -0.96% |
| 2023-10 | 22 | \$99,014.74 | \$99,014.74 | +\$0.00 | **+0.00%** | \$99,014.74 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2023-11 | 21 | \$99,014.74 | \$99,014.74 | +\$0.00 | **+0.00%** | \$99,014.74 | 0 (0W/0L) | +\$0.00 | \$0.00 | +\$0.00 | +0.00% |
| 2023-12 | 20 | \$99,014.74 | \$101,788.47 | +\$2,773.73 | **+2.80%** | \$99,014.74 | 6 (4W/2L) | +\$2,895.13 | \$14.10 | +\$2,881.03 | +2.91% |

*(3 open positions remained unliquidated at the `2023-12-29` session close; MTM close equity `\$101,788.47` vs realized close equity `\$101,895.76`.)*

---

## 6. Cross-Regime Synthesis (Phase C1 `May–Oct 2026` + Phase C2 `2020`, `2022`, `2023`)

*Per the 8 October 2026 reporting convention, each strategy and regime is compared by risk/drawdown behavior and monthly consistency without pooling returns across strategies or periods.*

| Strategy Identity & Version | `2020` COVID Crash/Recovery (`top-150`) | `2022` Bear Market (`top-150`) | `2023` Choppy Narrow Bull (`top-150`) | `May–Oct 2026` Calm Bull (`top-500`, Phase C1) | Research Classification |
| --- | --- | --- | --- | --- | --- |
| **`technical.bollinger-squeeze-breakout@1.0.0`** | `32` trades, `4.25%` max DD (VIX gate sat out Mar–Jul) | `8` trades, **`0.79%` max DD** (bear gate preserved capital) | `68` closed, **`5.54%` max DD**, strong Jun/Jul/Dec | `5.67%` max DD (Phase C1 baseline; `@2.0.0` `2.0x ATR` trail degraded to `6.32%`) | **Durable Core Long Candidate** — max DD `<= 5.67%` across all 4 regimes |
| **`technical.bollinger-squeeze-breakdown@1.0.0`** | `0` trades, `0.00%` max DD (avoided Apr V-recovery squeeze) | `22` trades (`13W/9L`), **`2.49%` max DD**, strong Mar/May/Jun | Not applicable (bull/chop year) | `0` trades (`0.00%` max DD in calm bull) | **Durable Core Bear-Hedge Candidate** — dormant in bulls & V-shocks, strong in sustained bears |
| **`technical.rubber-band-reclaim@2.0.0`** | Unverified (no archived `2020` news; properly refused) | Unverified (no archived `2022` news; properly refused) | Unverified (no archived `2023` news; properly refused) | `68` closed, **`3.03%` max DD**, `61,281/61,281` catalysts, `4` earnings blocked | **Conditional Bull Mean-Reversion Candidate** — strong in news-backed May–Oct 2026; requires either `2020–2023` news archive or forward paper observation |
| **`technical.ema21-trend-pullback@1.1.0`** | `105` closed, `5.73%` max DD | `25` closed, `3.55%` max DD | `233` closed, **`21.24%` max DD** (`159` stops) | `8.21%` max DD (`cash_reserve_pct: 5.0`) | **Eliminate / Do Not Promote** — fails choppy narrow-breadth regime badly |
| **`technical.ema21-trend-pullback@2.0.0`** | Not run (superseded by C1 regression) | Not run (superseded by C1 regression) | Not run (superseded by C1 regression) | `12.26%` max DD (`trailing_stop` lost `-\$140.52`) | **Eliminate / Do Not Promote** |
| **`technical.ema21-rejection-short@1.1.0`** | Not run | `186` closed, **`21.53%` max DD** (`122` stops) | Not run | `0` trades | **Eliminate / Do Not Promote** — whipsawed by bear-market rallies |
| **`technical.parabolic-exhaustion-short@1.0.0`** | Not run | `26` closed (`9W/17L`), `3.57%` max DD, negative net | Not run | `0` trades | **Eliminate / Do Not Promote** — dominated by `bollinger-squeeze-breakdown@1.0.0` |

---

## 7. Governance & Next Operator Decisions

- **No promotion or broker order has been executed.** `HoldoutState` remains `Unopened` (`2024–2025` untouched).
- **Recommended Next Options for Operator Approval:**
  1. **Prepare a Clean Follow-Up Strategy Candidate (`bollinger-squeeze-breakout@1.1.0`):** Keep `@1.0.0`'s proven `max_hold_bars: 10` exit (without `@2.0.0`'s loose `2.0x ATR` trail) and add only pre-earnings protection (`exclude_days_before_earnings: 5`, `exit_before_earnings_close: true`) + `cash_reserve_pct: 5.0`, paired alongside `bollinger-squeeze-breakdown@1.0.0` for eventual formal holdout evaluation (`2024–2025`) or Alpaca paper shadow observation.
  2. **Decide on `rubber-band-reclaim@2.0.0`:** Either archive `2020–2023` Alpaca news for the `top-150` tickers to stress-test it historically, or observe it forward in Alpaca paper trading alongside the Bollinger pair where live FinBERT news and `EarningsCalendarEvents` are actively collected.
