# Phase 1 & Phase 2 Research Audit: Strategy-Specific Screening, Minervini VCP v1, EMA-21 v3.2 Chop Gate, and Live After-Close Screening

**Date:** 14 December 2026  
**Holdout Status:** `2024–2025` holdout remains **Unopened** (`development` partition only).  
**Promotion Status:** **Diagnostic research only.** No new strategy is promoted or authorized for broker orders.  
**Reporting Convention (8 Oct 2026):** All performance tables below are strictly **monthly** and **separate by strategy ID/version and universe screen**, using **America/New_York** source-session dates and **month-opening equity**, showing **Mark-to-Market (MTM)** and **Realized** columns separately. Zero accumulated-period percentage returns and zero pooled returns are displayed.

---

## 1. Executive Verdicts (Honest Data-Backed Findings)

| Strategy & Screen | Regimes Tested | Ending Equity / Run Max DD | Closed (W/L) | Honest Verdict |
|---|---|---|---|---|
| **`technical.minervini-vcp@1.0.0`** on `stage2-rs80-leaders` (`786–858` tickers) | `2020`, `2022`, `2023` | `2020`: `\$100,193.80` (`2.04%` DD)<br>`2022`: `\$100,000.00` (`0.00%` DD)<br>`2023`: `\$101,424.27` (`2.26%` DD) | `2020`: `8` (`4W/4L`)<br>`2022`: `0`<br>`2023`: `16` closed / `18` acc (`7W/9L`) | **PARK IN RESEARCH.** Positive in both active years with ultra-low `2.0%–2.3%` DD and `0` trades in the `2022` bear market, but severely trade-starved by `vix_no_new_longs_above: 22` (missed all of May–Nov 2020) and `1.4x vol50`. |
| **`technical.minervini-vcp@1.0.0`** on `highbeta-stage2-rs80-adv200m` (`238` tickers, `ADR 3.0%–8.0%`) | `May–Oct 2026` (partial year) | `\$100,000.00` (`0.00%` DD) | `0` | **CONFIRMS UNIVERSE MISMATCH.** Forcing high-beta `ADR >= 3.0%` + `\$10B+`-tier liquidity (`ADV >= \$200M`) on a tight `<= 10%` 8-bar VCP dry-up + `1.4x vol50` + `VIX <= 22` produced `0` trades (`4,131` failed `vol50`, `1,396` `regime_off`, `788` `vcp_not_triggered`). Future `@1.1.0` belongs on `\$2B+` growth leaders without hard `VIX <= 22`. |
| **`technical.ema21-trend-pullback@3.2.0`** (`SPY/QQQ > EMA21` + `T-1 breadth >= 50%`) on `highbeta-stage2-rs80-adv200m` (`111` / `238` tickers) | `2023` & `May–Oct 2026` (partial year) | `2023`: `\$99,428.68` (`1.55%` DD)<br>`2026`: `\$95,304.44` (`7.57%` DD) | `2023`: `8` closed / `9` acc (`2W/6L`)<br>`2026`: `51` closed / `52` acc (`18W/33L`) | **DO NOT PROMOTE.** Cut `2023` chop Max DD dramatically (`14.42% -> 1.55%` vs `EMA21@3.0.0`), **but broke `May–Oct 2026`** (`\$95,304` vs `\$112,490` for `@3.1.0` on `top-500`): `30` stop-losses vs only `4` take-profits on high-beta `ADR >= 3.0%` names, and `breadth >= 50%` shut off the entire `+6.52%` Oct 2026 rally (`0` closed trades in Oct). |
| **`technical.rubber-band-reclaim@2.0.0`** on `stable-largecap-adr35-adv250m` (`201` tickers, `May–Oct 2026`) | `May–Oct 2026` | *Not run (zero-download policy)* | — | **BLOCKED BY MISSING CATALYST CACHE (`31/201` tickers).** `stable-largecap-adr35-adv250m` (`ADR 1.2%–3.5%`, `ADV >= \$250M`, `> SMA200`) has `170/201` (`84.6%`) tickers in `V:\trading_flow\data\backtest\normalized\20260501-20261031` and no `2022–2023` catalyst cache. Kept in research; live Phase 2 profile tightened to `\$10B+` and `ADR 1.2%–3.5%`. |
| **Live Paper Core (`Bollinger@1.2.0` Long + `Bollinger@1.0.0` Short)** | Validated in Checkpoint 5 | Unchanged — remains #1 Long & #1 Bear Short | — | **KEEP AS CORE PAIR.** Live Phase 2 Finviz profiles (`largecap-squeeze-long` & `largecap-squeeze-short`) tightened to enforce `\$10B+` (`minMarketCapMillions: 10000`) and `ADV >= \$150M`. |

---

## 2. Phase 2 Live After-Close Strategy Screening (Deployed to `C:\project\tradingflow-site`)

Implemented and deployed config-driven nightly screening ([strategy-screening-profiles.json](file:///C:/project/trading_flow/configs/paper/strategy-screening-profiles.json)) using a single Finviz Elite `v=152` broad liquid snapshot (`~2,486` US stocks in `1.05s`) + exact shared `DailyScreen.Evaluate` & 4-quarter Minervini RS verification on completed `T-1` Alpaca SIP daily bars + SQLite persistence (`AfterCloseScreenRuns`, `StrategyScreenMembers`) + strict per-strategy isolation in `LiveRunner` + live `T-1` breadth into `RegimeGateService` + `/Paper` status card and manual Run button.

All 4 live profiles enforce **`minMarketCapMillions: 10000` (`\$10B+`)** and strategy-specific volatility/beta separation:
1. **`highbeta-stage2-leaders`** (`minervini-vcp@1.0.0`, `ema21-trend-pullback@3.1.0/@3.2.0`): `\$10B+`, `ADV >= \$150M`, Stage-2 template, `ADR 3.0%–8.0%`, `RS >= 80th`, max `100`.
2. **`stable-largecap-reversion`** (`rubber-band-reclaim@2.0.0`): `\$10B+`, `ADV >= \$200M`, `> SMA200`, `ADR 1.2%–3.5%` (excludes high-beta blowups), max `100`.
3. **`largecap-squeeze-long`** (`bollinger-squeeze-breakout@1.2.0`): `\$10B+`, `ADV >= \$150M`, `ADR 2.5%–6.0%`, max `150`.
4. **`largecap-squeeze-short`** (`bollinger-squeeze-breakdown@1.0.0`): `\$10B+`, `ADV >= \$150M`, `ADR 2.5%–6.5%`, max `150`.

---

## 3. Strictly-Monthly Breakdowns (NY Source-Session Dates, Month-Opening Equity)

### 3.1 `technical.minervini-vcp@1.0.0` — `2020` (`stage2-rs80-leaders`, `786/786` tickers, `EconomicResultsComplete: true`)
- **Result Path:** `V:\tf\r\research-starts\cli-backtest-71a2fae14325b4632c8c97142704d8c1701c5a8a00d040ac6956dad937f8de10\92489c0d33bd4222a8ee364d7aa11a5f\result.json`
- **Ending Equity (MTM):** `\$100,193.80` | **Run Max DD:** `2.04%` | **Accepted:** `8` (`4W/4L`) | **Best/Worst:** `RNG +\$1,159`, `FIVN -\$580`
- *(Note: `2020-03` through `2020-12` were `0.00%` / `0` trades under `vix_no_new_longs_above: 22` — `24,299` `market_regime_off` rejections.)*

| NY Month | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Mo Max DD | Closed (W/L) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2020-01` | 21 | `\$100,000.00` | `+\$421.32` | `+0.42%` | `+\$643.60` | `+0.64%` | `1.82%` | 2 (1W/1L) |
| `2020-02` | 19 | `\$100,421.32` | `-\$227.52` | `-0.23%` | `-\$449.80` | `-0.45%` | `1.83%` | 6 (3W/3L) |
| `2020-03`–`2020-12` | 213 | `\$100,193.80` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |

### 3.2 `technical.minervini-vcp@1.0.0` — `2022` Bear (`stage2-rs80-leaders`, `786/786` tickers, `EconomicResultsComplete: true`)
- **Result Path:** `V:\tf\r\research-starts\cli-backtest-50fd2cba3d427ed82d7ceb05032219107909686e6e36e0ef429c8b9acf685b29\ef4811d4e23249d78acea9a92e5ee641\result.json`
- **All 12 months (`2022-01`–`2022-12`):** `\$100,000.00` flat, `0.00%` MTM, `0.00%` Realized, `0.00%` Max DD, `0` trades (`25,929` `market_regime_off` rejections — stayed 100% in cash through the bear market).

### 3.3 `technical.minervini-vcp@1.0.0` — `2023` (`stage2-rs80-leaders`, `858/858` tickers, `EconomicResultsComplete: true`)
- **Result Path:** `V:\tf\r\research-starts\cli-backtest-8b799c80c2285301d35e4fb51d9c5536a717554bc6ce95cab2b4a0ca5a934ade\66b4339b3d7e4efcac24f97651572e37\result.json`
- **Ending Equity (MTM):** `\$101,424.27` | **Run Max DD:** `2.26%` | **Accepted:** `18` (`16` closed: `7W/9L`, `2` open at year-end) | **Best/Worst:** `ALGM +\$1,242`, `APG +\$1,205`, `CPA -\$683`

| NY Month | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Mo Max DD | Closed (W/L) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2023-01` | 20 | `\$100,000.00` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |
| `2023-02` | 19 | `\$100,000.00` | `-\$222.53` | `-0.22%` | `\$0.00` | `0.00%` | `0.27%` | 0 (0W/0L) |
| `2023-03` | 23 | `\$99,777.47` | `+\$56.38` | `+0.06%` | `-\$229.18` | `-0.23%` | `0.01%` | 1 (0W/1L) |
| `2023-04` | 19 | `\$99,833.85` | `-\$569.63` | `-0.57%` | `-\$728.20` | `-0.73%` | `0.82%` | 3 (0W/3L) |
| `2023-05` | 22 | `\$99,264.22` | `-\$2.26` | `0.00%` | `+\$383.02` | `+0.39%` | `0.45%` | 3 (2W/1L) |
| `2023-06` | 21 | `\$99,261.96` | `+\$2,883.75` | `+2.91%` | `+\$509.82` | `+0.51%` | `0.53%` | 1 (1W/0L) |
| `2023-07` | 20 | `\$102,145.71` | `+\$396.33` | `+0.39%` | `+\$2,446.99` | `+2.40%` | `0.83%` | 2 (2W/0L) |
| `2023-08` | 23 | `\$102,542.04` | `-\$551.69` | `-0.54%` | `-\$392.09` | `-0.38%` | `0.89%` | 4 (2W/2L) |
| `2023-09` | 20 | `\$101,990.35` | `-\$573.28` | `-0.56%` | `-\$573.28` | `-0.56%` | `0.56%` | 1 (0W/1L) |
| `2023-10` | 22 | `\$101,417.07` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |
| `2023-11` | 21 | `\$101,417.07` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |
| `2023-12` | 20 | `\$101,417.07` | `+\$7.20` | `+0.01%` | `-\$480.97` | `-0.47%` | `0.55%` | 1 (0W/1L) |

### 3.4 `technical.ema21-trend-pullback@3.2.0` — `2023` (`highbeta-stage2-rs80-adv200m`, `111/111` tickers, `EconomicResultsComplete: true`)
- **Result Path:** `V:\tf\r\research-starts\cli-backtest-c6e104c52546cbf5e22c0923b8bb09f5d2f4b77b185b5a7485b2053f901fd6ef\23285018b7d24f7c8ea777374728568f\result.json`
- **Ending Equity (MTM):** `\$99,428.68` | **Run Max DD:** **`1.55%`** (vs `14.42%` for `@3.0.0` on `top-150`) | **Accepted:** `9` (`8` closed: `2W/6L`, `1` open at year-end) | **Best/Worst:** `UBER +\$659`, `DKNG +\$564`, `ROKU -\$455`

| NY Month | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Mo Max DD | Closed (W/L) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2023-01` | 20 | `\$100,000.00` | `-\$251.95` | `-0.25%` | `-\$251.95` | `-0.25%` | `0.25%` | 1 (0W/1L) |
| `2023-02`–`2023-03` | 42 | `\$99,748.05` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |
| `2023-04` | 19 | `\$99,748.05` | `-\$376.77` | `-0.38%` | `-\$376.77` | `-0.38%` | `0.53%` | 1 (0W/1L) |
| `2023-05`–`2023-06` | 43 | `\$99,371.27` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |
| `2023-07` | 20 | `\$99,371.27` | `+\$931.99` | `+0.94%` | `+\$931.99` | `+0.94%` | `0.69%` | 3 (2W/1L) |
| `2023-08` | 23 | `\$100,303.26` | `-\$1,213.05` | `-1.21%` | `-\$1,213.05` | `-1.21%` | `1.45%` | 3 (0W/3L) |
| `2023-09`–`2023-11` | 63 | `\$99,090.21` | `\$0.00` | `0.00%` | `\$0.00` | `0.00%` | `0.00%` | 0 (0W/0L) |
| `2023-12` | 20 | `\$99,090.21` | `+\$338.46` | `+0.34%` | `\$0.00` | `0.00%` | `0.39%` | 0 (0W/0L) |

### 3.5 `technical.ema21-trend-pullback@3.2.0` — `May–Oct 2026` Partial Year (`highbeta-stage2-rs80-adv200m`, `238/238` tickers, `EconomicResultsComplete: true`)
- **Result Path:** `V:\tf\r\research-starts\cli-backtest-fc3606f087b9ef97f17d5d1ef7f8657f6ce909d9111de596b21858d689818e73\8924e6966aab47329e6aad4a35462491\result.json`
- **Ending Equity (MTM):** `\$95,304.44` | **Run Max DD:** `7.57%` | **Accepted:** `52` (`51` closed: `18W/33L`, `1` open) | **Exits:** `30` `stop_loss`, `17` `max_hold_bars`, `4` `take_profit` | **Best/Worst:** `LSCC +\$1,458`, `RRX -\$673`, `CMI -\$647`

| NY Month | Sessions | Month-Open Equity | MTM \$ | MTM % | Realized \$ | Realized % | Mo Max DD | Closed (W/L) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `2026-05` | 20 | `\$100,000.00` | `+\$327.97` | `+0.33%` | `-\$1,431.10` | `-1.43%` | `3.87%` | 15 (5W/10L) |
| `2026-06` | 21 | `\$100,327.97` | `-\$3,987.04` | `-3.97%` | `-\$2,383.03` | `-2.38%` | `4.90%` | 18 (5W/13L) |
| `2026-07` | 22 | `\$96,340.93` | `-\$1,368.54` | `-1.42%` | `-\$1,213.48` | `-1.26%` | `1.83%` | 10 (4W/6L) |
| `2026-08` | 21 | `\$94,972.39` | `+\$630.67` | `+0.66%` | `+\$382.17` | `+0.40%` | `1.23%` | 7 (3W/4L) |
| `2026-09` | 21 | `\$95,603.07` | `-\$116.83` | `-0.12%` | `+\$131.67` | `+0.14%` | `0.56%` | 1 (1W/0L) |
| `2026-10` *(partial through 10-30)* | 22 | `\$95,486.24` | `-\$181.79` | `-0.19%` | `\$0.00` | `0.00%` | `0.19%` | 0 (0W/0L) |

### 3.6 `technical.minervini-vcp@1.0.0` — `May–Oct 2026` Partial Year (`highbeta-stage2-rs80-adv200m`, `238/238` tickers, `EconomicResultsComplete: true`)
- **Result Path:** `V:\tf\r\research-starts\cli-backtest-8fbecbacac6f52d34a468fcae6a299f05dc06a1f7320d4059f9bc0c9b982d96f\c70a95ad565540788ea147de5e6c56b5\result.json`
- **All 6 months (`2026-05`–`2026-10`):** `\$100,000.00` flat, `0.00%` MTM, `0.00%` Realized, `0.00%` Max DD, `0` trades (`4,131` `breakout_volume_below_prior_50_day_average_threshold`, `1,396` `market_regime_off`, `788` `setup_vcp_contraction_breakout_not_triggered`).
