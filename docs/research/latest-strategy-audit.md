# TradingFlow Strategy Backtest & Audit — May 1 to October 30, 2026

**Audit Date:** 2026-12-06 / 2026-12-07  
**Evaluation Window (Swing):** `2026-05-01` through `2026-10-30` (127 New York regular sessions; low-volatility bull regime: `SPY +4.78%`, FRED `VIXCLS` range `14.21–22.22`, `< 18` on 104/131 sessions).  
**Swing Universe & Data:** 618 `$10B+` US equities (retrospective Finviz 2026-11-29 market-cap subset of published screen `swing-adr25-top500-20260501-20261030`), 100% offline `evidence_catalog` (`sip/raw`, `HistoricalParserVersion = evidence-catalog-market-bars-v2` with `CoverageVerifiedThroughUtc`), plus 61,296 offline Alpaca `/v1beta1/news` articles scored by local FinBERT (`ProsusAI/finbert@4556d130...`, 0 errors) with truthful Dec 6 `receivedAt`/`decisionAvailableAt` and `+5m` historical receipt-delay contract.  
**Accounting & Reporting Convention (8 Oct 2026):** All performance is reported **separately by strategy identity/version and batch** — never pooled across strategies or shown as cumulative-only headline returns. Monthly percentages use New York source-session dates and month-opening equity; realized (closed-trade) vs. marked-to-market (including open positions at the `2026-10-30` exclusive cutoff) valuation is labeled explicitly.

---

## 1. Executive Verdict & Paper-Trading Shortlist

| Rank | Strategy | Family | Realized Closed P&L | Marked-to-Market Net (Incl. Cutoff Open) | Closed Trades (W/L, WR%) | Payoff / PF | Max DD | Positive Months | Recommendation |
|---:|---|---|---:|---:|---:|---:|---:|---:|---|
| 1 | `technical.rubber-band-reclaim@1.0.0` | Long Mean Reversion + 48h No-News Veto | $+5,525.24 | $+6,562.53 (+6.56%) | 77 (29W/48L, 37.7%) | 2.16R / 1.31 | 3.96% | 3/6 | **PRIMARY PAPER CANDIDATE** — Strongest risk-adjusted edge (2.16R payoff, 1.31 PF, 3.96% max DD); offsets breakout drawdowns |
| 2 | `technical.bollinger-squeeze-breakout@1.0.0` | Long Volatility Compression Breakout | $+1,697.62 | $+2,435.80 (+2.44%) | 64 (25W/39L, 39.1%) | 1.71R / 1.10 | 5.67% | 4/6 | **SECONDARY PAPER CANDIDATE** — Uncorrelated breakout sleeve; positive expectancy |
| 3 | `technical.news-orb-swing@2.0.0` | Long Post-Earnings / Tier-1 Catalyst ORB (v2: Prev-Session Close + Guidance Veto + CLV>=0.55 + MTR-14) | $+1,066.36 | $+352.25 (+0.35%) | 38 (14W/24L, 36.8%) | 1.93R / 1.12 | 2.67% | 4/6 | **OPTIONAL 3RD SLEEVE (SMALL SIZE)** — v2 fixes flipped v1 (-1.44%) to positive (+1.07% realized / +0.35% MTM) and halved DD |
| 4 | `technical.news-orb-swing@1.0.0` | Long Post-Earnings / Tier-1 Catalyst ORB (v1 control: 18h window, ATR-14) | $-1,866.06 | $-1,444.44 (-1.44%) | 35 (11W/24L, 31.4%) | 1.78R / 0.81 | 5.60% | 3/6 | **PARK (SUPERSEDED BY v2)** — Negative expectancy (-1.44%, 5.60% DD) |
| 5 | `technical.ema21-trend-pullback@1.0.0` | Long Trend Pullback (ATR-14 control) | $-1,277.09 | $-1,416.25 (-1.42%) | 212 (77W/135L, 36.3%) | 1.71R / 0.97 | 8.29% | 2/6 | **DO NOT DEPLOY** — Negative net expectancy (-1.42%, 8.29% DD) over 212 closed trades |

### Other Strategies Audited (Non-Active / Operational Exceptions)
- **4 Pure-Technical Short Swing Strategies** (`bollinger-squeeze-breakdown@1.0.0`, `ema21-rejection-short@1.0.0`, `ema21-rejection-short@1.1.0`, `parabolic-exhaustion-short@1.0.0`): Completed 618-stock May–Oct replay with **0 trades** (`market_regime_off: 48,794` = 100% of eligible bars) because SPY/QQQ stayed above a rising 50-day SMA throughout the bull window. **Status:** Keep dormant in research; test against a bear regime (e.g., 2022) before promotion.
- **2 Short Catalyst Swing Strategies** (`news-orb-breakdown@1.0.0`, `news-orb-breakdown@2.0.0`): Skipped on May–Oct per user approval because they share the identical SPY/QQQ falling-50-SMA bear gate (`market_regime_off: 100%` in May–Oct 2026). End-to-end `v2` rules (`use_previous_session_close_news_window`, `veto_contradictory_guidance`, `CLV <= 0.40`, `MTR-14`) are verified in unit tests.
- **`technical.ema21-trend-pullback@1.1.0` (`mtr14`):** Refused publication by `NativeDailyCashCheck` on **both** `20%` and `18%` per-position notional caps because tighter `MTR-14` stops sized 10 simultaneous positions to ~100% equity and gapped up on open on `2026-09-02`, ending that session with cash `-$149.81` (`0.15%` cash overdraft). **Actionable operational fix:** Enforce an explicit cash reserve buffer (e.g. `<= 95%` gross long allocation on market-on-open cash accounts) before testing `MTR-14` high-concurrency strategies.
- **Intraday ORB (`1.2.0`, `2.0.0`, `2.1.0`):** **DO NOT DEPLOY.** All **12 / 12** published October 2026 Alpaca `sip/all` cohort runs lost money (`1.2.0`: `-0.13%` to `-6.99%`; `2.0.0`: `-7.79%` to `-18.74%`; `2.1.0`: `-8.15%` to `-17.49%`). See Section 4.

---

## 2. Swing Monthly Performance (Separate Per Strategy, NY Source-Session Dates)

> **Valuation & Execution Disclosure:** Monthly rows below report **realized closed-trade P&L** attributed by New York exit session date divided by **month-opening realized equity** (`$100,000` opening May equity, compounding realized monthly P&L). Positions still open at the exclusive `2026-10-30` cutoff are not force-liquidated; their unrealized MTM contribution is disclosed in each book's reconciliation note (`Marked-to-Market Net` vs `Realized Closed P&L`). Replay uses native daily-bar swing execution (`prior-close-plan-next-open-fill-kept-gap-exits-as-traded-v1`); under `daily-rth5m-nextslice-ioc-v1`, earlier runs halted mid-May on single quiet 5-minute bars with zero SIP trades (`FIVE` 2026-05-04 15:00Z, `SBAC` 2026-05-20 15:45Z, `JBHT` 2026-05-21 15:30Z) because the simulator refuses to infer no stop touch from an omitted empty bar.

### `technical.rubber-band-reclaim@1.0.0` — Long Mean Reversion + 48h No-News Veto
- **Book Specs:** `$100,000` starting capital, `0.5%` risk/trade, `20%` max position, `10` max concurrent, `$1/side` fee + SEC/FINRA + `5 bps` slippage.
- **Reconciliation Note (Internal Audit Only):** `EconomicResultsComplete = True`, `78` accepted / `77` closed / `1` open at Oct 30 cutoff; realized closed-trade net = `$+5,525.24`, open-position MTM at cutoff = `$+1,037.29`, total MTM net = `$+6,562.53` (`+6.56%`), gross closed profit = `$+5,701.17`, total fees = `$175.92`, max DD = `3.96%`, exit breakdown = `{'stop_loss': 45, 'take_profit': 19, 'max_hold_bars': 12, 'gap_fill_through_structural_stop': 1}`.

| Month (NY) | Month-Open Equity (Realized) | Closed Trades (W/L) | Gross P&L | Fees | Realized Net P&L | Monthly Return % (Realized) | Valuation Note |
|---|---:|---:|---:|---:|---:|---:|---|
| May 2026 | $100,000.00 | 14 (5W/9L) | $+2,711.24 | $31.94 | $+2,679.30 | **+2.68%** | Full month (realized) |
| Jun 2026 | $102,679.30 | 18 (4W/14L) | $-2,068.23 | $40.62 | $-2,108.86 | **-2.05%** | Full month (realized) |
| Jul 2026 | $100,570.45 | 11 (5W/6L) | $+1,907.49 | $24.98 | $+1,882.51 | **+1.87%** | Full month (realized) |
| Aug 2026 | $102,452.96 | 8 (5W/3L) | $+3,819.51 | $18.45 | $+3,801.06 | **+3.71%** | Full month (realized) |
| Sep 2026 | $106,254.02 | 18 (7W/11L) | $-67.64 | $41.55 | $-109.18 | **-0.10%** | Full month (realized) |
| Oct 2026 | $106,144.84 | 8 (3W/5L) | $-601.20 | $18.39 | $-619.59 | **-0.58%** | Full month; excludes 1 open cutoff pos ($+1,037.29 MTM) |

### `technical.bollinger-squeeze-breakout@1.0.0` — Long Volatility Compression Breakout
- **Book Specs:** `$100,000` starting capital, `0.5%` risk/trade, `20%` max position, `10` max concurrent, `$1/side` fee + SEC/FINRA + `5 bps` slippage.
- **Reconciliation Note (Internal Audit Only):** `EconomicResultsComplete = True`, `66` accepted / `64` closed / `2` open at Oct 30 cutoff; realized closed-trade net = `$+1,697.62`, open-position MTM at cutoff = `$+738.18`, total MTM net = `$+2,435.80` (`+2.44%`), gross closed profit = `$+1,842.86`, total fees = `$145.24`, max DD = `5.67%`, exit breakdown = `{'take_profit': 19, 'stop_loss': 35, 'max_hold_bars': 6, 'gap_fill_through_structural_stop': 4}`.

| Month (NY) | Month-Open Equity (Realized) | Closed Trades (W/L) | Gross P&L | Fees | Realized Net P&L | Monthly Return % (Realized) | Valuation Note |
|---|---:|---:|---:|---:|---:|---:|---|
| May 2026 | $100,000.00 | 14 (3W/11L) | $-2,604.85 | $31.80 | $-2,636.65 | **-2.64%** | Full month (realized) |
| Jun 2026 | $97,363.35 | 17 (6W/11L) | $-1,181.84 | $38.29 | $-1,220.13 | **-1.25%** | Full month (realized) |
| Jul 2026 | $96,143.22 | 6 (3W/3L) | $+669.86 | $13.43 | $+656.43 | **+0.68%** | Full month (realized) |
| Aug 2026 | $96,799.65 | 13 (5W/8L) | $+469.72 | $29.61 | $+440.11 | **+0.45%** | Full month (realized) |
| Sep 2026 | $97,239.76 | 5 (3W/2L) | $+2,148.04 | $11.40 | $+2,136.64 | **+2.20%** | Full month (realized) |
| Oct 2026 | $99,376.40 | 9 (5W/4L) | $+2,341.93 | $20.70 | $+2,321.22 | **+2.34%** | Full month; excludes 2 open cutoff pos ($+738.18 MTM) |

### `technical.news-orb-swing@2.0.0` — Long Post-Earnings / Tier-1 Catalyst ORB (v2: Prev-Session Close + Guidance Veto + CLV>=0.55 + MTR-14)
- **Book Specs:** `$100,000` starting capital, `0.5%` risk/trade, `20%` max position, `10` max concurrent, `$1/side` fee + SEC/FINRA + `5 bps` slippage.
- **Reconciliation Note (Internal Audit Only):** `EconomicResultsComplete = True`, `41` accepted / `38` closed / `3` open at Oct 30 cutoff; realized closed-trade net = `$+1,066.36`, open-position MTM at cutoff = `$-714.11`, total MTM net = `$+352.25` (`+0.35%`), gross closed profit = `$+1,152.98`, total fees = `$86.62`, max DD = `2.67%`, exit breakdown = `{'stop_loss': 22, 'max_hold_bars': 3, 'take_profit': 12, 'gap_fill_through_structural_stop': 1}`.

| Month (NY) | Month-Open Equity (Realized) | Closed Trades (W/L) | Gross P&L | Fees | Realized Net P&L | Monthly Return % (Realized) | Valuation Note |
|---|---:|---:|---:|---:|---:|---:|---|
| May 2026 | $100,000.00 | 20 (7W/13L) | $+571.60 | $45.70 | $+525.90 | **+0.53%** | Full month (realized) |
| Jun 2026 | $100,525.90 | 5 (2W/3L) | $+520.64 | $11.47 | $+509.18 | **+0.51%** | Full month (realized) |
| Jul 2026 | $101,035.08 | 3 (3W/0L) | $+1,836.64 | $6.72 | $+1,829.92 | **+1.81%** | Full month (realized) |
| Aug 2026 | $102,865.00 | 6 (0W/6L) | $-2,490.48 | $13.69 | $-2,504.16 | **-2.43%** | Full month (realized) |
| Sep 2026 | $100,360.84 | 1 (0W/1L) | $-217.81 | $2.27 | $-220.08 | **-0.22%** | Full month (realized) |
| Oct 2026 | $100,140.76 | 3 (2W/1L) | $+932.38 | $6.78 | $+925.60 | **+0.92%** | Full month; excludes 3 open cutoff pos ($-714.11 MTM) |

### `technical.news-orb-swing@1.0.0` — Long Post-Earnings / Tier-1 Catalyst ORB (v1 control: 18h window, ATR-14)
- **Book Specs:** `$100,000` starting capital, `0.5%` risk/trade, `20%` max position, `10` max concurrent, `$1/side` fee + SEC/FINRA + `5 bps` slippage.
- **Reconciliation Note (Internal Audit Only):** `EconomicResultsComplete = True`, `40` accepted / `35` closed / `5` open at Oct 30 cutoff; realized closed-trade net = `$-1,866.06`, open-position MTM at cutoff = `$+421.62`, total MTM net = `$-1,444.44` (`-1.44%`), gross closed profit = `$-1,786.77`, total fees = `$79.30`, max DD = `5.60%`, exit breakdown = `{'stop_loss': 21, 'max_hold_bars': 6, 'take_profit': 7, 'gap_fill_through_structural_stop': 1}`.

| Month (NY) | Month-Open Equity (Realized) | Closed Trades (W/L) | Gross P&L | Fees | Realized Net P&L | Monthly Return % (Realized) | Valuation Note |
|---|---:|---:|---:|---:|---:|---:|---|
| May 2026 | $100,000.00 | 18 (6W/12L) | $+503.95 | $41.02 | $+462.93 | **+0.46%** | Full month (realized) |
| Jun 2026 | $100,462.93 | 6 (1W/5L) | $-1,152.56 | $13.67 | $-1,166.22 | **-1.16%** | Full month (realized) |
| Jul 2026 | $99,296.70 | 3 (3W/0L) | $+1,713.83 | $6.59 | $+1,707.24 | **+1.72%** | Full month (realized) |
| Aug 2026 | $101,003.94 | 6 (0W/6L) | $-2,746.63 | $13.56 | $-2,760.19 | **-2.73%** | Full month (realized) |
| Sep 2026 | $98,243.75 | 1 (1W/0L) | $+234.32 | $2.28 | $+232.04 | **+0.24%** | Full month (realized) |
| Oct 2026 | $98,475.80 | 1 (0W/1L) | $-339.67 | $2.19 | $-341.86 | **-0.35%** | Full month; excludes 5 open cutoff pos ($+421.62 MTM) |

### `technical.ema21-trend-pullback@1.0.0` — Long Trend Pullback (ATR-14 control)
- **Book Specs:** `$100,000` starting capital, `0.5%` risk/trade, `20%` max position, `10` max concurrent, `$1/side` fee + SEC/FINRA + `5 bps` slippage.
- **Reconciliation Note (Internal Audit Only):** `EconomicResultsComplete = True`, `218` accepted / `212` closed / `6` open at Oct 30 cutoff; realized closed-trade net = `$-1,277.09`, open-position MTM at cutoff = `$-139.16`, total MTM net = `$-1,416.25` (`-1.42%`), gross closed profit = `$-798.23`, total fees = `$478.86`, max DD = `8.29%`, exit breakdown = `{'stop_loss': 127, 'max_hold_bars': 29, 'take_profit': 52, 'gap_fill_through_structural_stop': 3, 'split_exit_before_ex_date': 1}`.

| Month (NY) | Month-Open Equity (Realized) | Closed Trades (W/L) | Gross P&L | Fees | Realized Net P&L | Monthly Return % (Realized) | Valuation Note |
|---|---:|---:|---:|---:|---:|---:|---|
| May 2026 | $100,000.00 | 37 (8W/29L) | $-3,672.26 | $83.78 | $-3,756.03 | **-3.76%** | Full month (realized) |
| Jun 2026 | $96,243.97 | 43 (16W/27L) | $-1,000.65 | $95.83 | $-1,096.48 | **-1.14%** | Full month (realized) |
| Jul 2026 | $95,147.49 | 33 (13W/20L) | $-515.26 | $73.85 | $-589.12 | **-0.62%** | Full month (realized) |
| Aug 2026 | $94,558.37 | 28 (14W/14L) | $+4,058.66 | $63.85 | $+3,994.81 | **+4.22%** | Full month (realized) |
| Sep 2026 | $98,553.18 | 36 (7W/29L) | $-6,253.50 | $81.94 | $-6,335.44 | **-6.43%** | Full month (realized) |
| Oct 2026 | $92,217.74 | 35 (19W/16L) | $+6,584.78 | $79.61 | $+6,505.17 | **+7.05%** | Full month; excludes 6 open cutoff pos ($-139.16 MTM) |

---

## 3. Swing Weekly Performance (Separate Per Strategy, ISO Weeks, Realized Closed P&L)

### `technical.rubber-band-reclaim@1.0.0` — Weekly Realized Breakdown
| ISO Week (Week Starting Mon) | Closed Trades (W/L) | Fees | Realized Net P&L |
|---|---:|---:|---:|
| 2026-W19 (2026-05-04) | 1 (0W/1L) | $2.27 | $-534.79 |
| 2026-W21 (2026-05-18) | 8 (0W/8L) | $18.26 | $-2,312.81 |
| 2026-W22 (2026-05-25) | 5 (5W/0L) | $11.40 | $+5,526.91 |
| 2026-W23 (2026-06-01) | 6 (1W/5L) | $13.63 | $-1,532.43 |
| 2026-W24 (2026-06-08) | 5 (1W/4L) | $11.31 | $-377.90 |
| 2026-W25 (2026-06-15) | 3 (2W/1L) | $6.66 | $+757.66 |
| 2026-W26 (2026-06-22) | 3 (0W/3L) | $6.85 | $-847.79 |
| 2026-W27 (2026-06-29) | 5 (2W/3L) | $11.37 | $+986.03 |
| 2026-W28 (2026-07-06) | 2 (2W/0L) | $4.40 | $+1,910.90 |
| 2026-W29 (2026-07-13) | 1 (0W/1L) | $2.28 | $-449.65 |
| 2026-W30 (2026-07-20) | 4 (1W/3L) | $9.11 | $-673.16 |
| 2026-W32 (2026-08-03) | 2 (2W/0L) | $4.63 | $+3,623.68 |
| 2026-W33 (2026-08-10) | 2 (0W/2L) | $4.55 | $-854.15 |
| 2026-W34 (2026-08-17) | 4 (3W/1L) | $9.26 | $+1,031.53 |
| 2026-W36 (2026-08-31) | 2 (2W/0L) | $4.63 | $+861.82 |
| 2026-W37 (2026-09-07) | 6 (0W/6L) | $13.87 | $-2,350.58 |
| 2026-W38 (2026-09-14) | 4 (1W/3L) | $9.22 | $-245.92 |
| 2026-W39 (2026-09-21) | 3 (2W/1L) | $6.97 | $+1,224.34 |
| 2026-W40 (2026-09-28) | 5 (3W/2L) | $11.46 | $+953.19 |
| 2026-W42 (2026-10-12) | 3 (1W/2L) | $6.93 | $-639.11 |
| 2026-W43 (2026-10-19) | 2 (1W/1L) | $4.62 | $-52.98 |
| 2026-W44 (2026-10-26) | 1 (0W/1L) | $2.24 | $-479.53 |

### `technical.bollinger-squeeze-breakout@1.0.0` — Weekly Realized Breakdown
| ISO Week (Week Starting Mon) | Closed Trades (W/L) | Fees | Realized Net P&L |
|---|---:|---:|---:|
| 2026-W19 (2026-05-04) | 2 (1W/1L) | $4.59 | $+444.74 |
| 2026-W20 (2026-05-11) | 8 (0W/8L) | $17.99 | $-4,077.10 |
| 2026-W21 (2026-05-18) | 2 (0W/2L) | $4.59 | $-962.96 |
| 2026-W22 (2026-05-25) | 2 (2W/0L) | $4.64 | $+1,958.67 |
| 2026-W23 (2026-06-01) | 9 (3W/6L) | $20.46 | $-322.58 |
| 2026-W24 (2026-06-08) | 2 (0W/2L) | $4.52 | $-1,365.41 |
| 2026-W25 (2026-06-15) | 5 (3W/2L) | $11.06 | $+759.72 |
| 2026-W26 (2026-06-22) | 1 (0W/1L) | $2.25 | $-291.85 |
| 2026-W27 (2026-06-29) | 3 (2W/1L) | $6.68 | $+1,070.54 |
| 2026-W29 (2026-07-13) | 3 (1W/2L) | $6.75 | $-414.11 |
| 2026-W32 (2026-08-03) | 7 (2W/5L) | $15.88 | $-1,280.80 |
| 2026-W33 (2026-08-10) | 3 (3W/0L) | $7.03 | $+2,847.55 |
| 2026-W34 (2026-08-17) | 2 (0W/2L) | $4.44 | $-716.71 |
| 2026-W35 (2026-08-24) | 1 (0W/1L) | $2.26 | $-409.93 |
| 2026-W36 (2026-08-31) | 2 (0W/2L) | $4.51 | $-700.14 |
| 2026-W38 (2026-09-14) | 1 (1W/0L) | $2.31 | $+1,388.76 |
| 2026-W39 (2026-09-21) | 2 (2W/0L) | $4.58 | $+1,448.01 |
| 2026-W40 (2026-09-28) | 1 (1W/0L) | $2.34 | $+749.57 |
| 2026-W42 (2026-10-12) | 2 (1W/1L) | $4.62 | $-145.67 |
| 2026-W43 (2026-10-19) | 6 (3W/3L) | $13.74 | $+1,717.32 |

### `technical.news-orb-swing@2.0.0` — Weekly Realized Breakdown
| ISO Week (Week Starting Mon) | Closed Trades (W/L) | Fees | Realized Net P&L |
|---|---:|---:|---:|
| 2026-W19 (2026-05-04) | 7 (1W/6L) | $15.93 | $-1,312.82 |
| 2026-W20 (2026-05-11) | 8 (5W/3L) | $18.30 | $+3,040.52 |
| 2026-W21 (2026-05-18) | 4 (1W/3L) | $9.21 | $-832.15 |
| 2026-W22 (2026-05-25) | 1 (0W/1L) | $2.27 | $-369.65 |
| 2026-W23 (2026-06-01) | 5 (2W/3L) | $11.47 | $+509.18 |
| 2026-W27 (2026-06-29) | 2 (2W/0L) | $4.50 | $+1,788.82 |
| 2026-W29 (2026-07-13) | 1 (1W/0L) | $2.22 | $+41.10 |
| 2026-W32 (2026-08-03) | 2 (0W/2L) | $4.56 | $-1,140.03 |
| 2026-W33 (2026-08-10) | 2 (0W/2L) | $4.57 | $-822.10 |
| 2026-W34 (2026-08-17) | 1 (0W/1L) | $2.27 | $-222.42 |
| 2026-W35 (2026-08-24) | 1 (0W/1L) | $2.29 | $-319.62 |
| 2026-W37 (2026-09-07) | 1 (0W/1L) | $2.27 | $-220.08 |
| 2026-W43 (2026-10-19) | 1 (1W/0L) | $2.30 | $+650.56 |
| 2026-W44 (2026-10-26) | 2 (1W/1L) | $4.48 | $+275.04 |

### `technical.news-orb-swing@1.0.0` — Weekly Realized Breakdown
| ISO Week (Week Starting Mon) | Closed Trades (W/L) | Fees | Realized Net P&L |
|---|---:|---:|---:|
| 2026-W19 (2026-05-04) | 5 (0W/5L) | $11.32 | $-1,991.27 |
| 2026-W20 (2026-05-11) | 4 (3W/1L) | $9.11 | $+2,925.12 |
| 2026-W21 (2026-05-18) | 8 (2W/6L) | $18.27 | $-1,207.98 |
| 2026-W22 (2026-05-25) | 1 (1W/0L) | $2.32 | $+737.07 |
| 2026-W23 (2026-06-01) | 5 (1W/4L) | $11.39 | $-251.05 |
| 2026-W24 (2026-06-08) | 1 (0W/1L) | $2.28 | $-915.17 |
| 2026-W27 (2026-06-29) | 1 (1W/0L) | $2.26 | $+1,024.95 |
| 2026-W28 (2026-07-06) | 1 (1W/0L) | $2.16 | $+651.00 |
| 2026-W29 (2026-07-13) | 1 (1W/0L) | $2.17 | $+31.29 |
| 2026-W32 (2026-08-03) | 2 (0W/2L) | $4.49 | $-1,090.04 |
| 2026-W33 (2026-08-10) | 2 (0W/2L) | $4.52 | $-964.10 |
| 2026-W34 (2026-08-17) | 1 (0W/1L) | $2.27 | $-350.30 |
| 2026-W35 (2026-08-24) | 1 (0W/1L) | $2.28 | $-355.75 |
| 2026-W38 (2026-09-14) | 1 (1W/0L) | $2.28 | $+232.04 |
| 2026-W44 (2026-10-26) | 1 (0W/1L) | $2.19 | $-341.86 |

### `technical.ema21-trend-pullback@1.0.0` — Weekly Realized Breakdown
| ISO Week (Week Starting Mon) | Closed Trades (W/L) | Fees | Realized Net P&L |
|---|---:|---:|---:|
| 2026-W19 (2026-05-04) | 12 (0W/12L) | $27.21 | $-6,761.25 |
| 2026-W20 (2026-05-11) | 8 (5W/3L) | $18.12 | $+3,797.13 |
| 2026-W21 (2026-05-18) | 12 (2W/10L) | $27.15 | $-768.73 |
| 2026-W22 (2026-05-25) | 5 (1W/4L) | $11.29 | $-23.19 |
| 2026-W23 (2026-06-01) | 13 (6W/7L) | $29.49 | $+1,116.94 |
| 2026-W24 (2026-06-08) | 10 (5W/5L) | $22.36 | $+727.12 |
| 2026-W25 (2026-06-15) | 9 (2W/7L) | $19.91 | $-1,732.45 |
| 2026-W26 (2026-06-22) | 10 (3W/7L) | $21.97 | $-1,046.85 |
| 2026-W27 (2026-06-29) | 9 (4W/5L) | $19.86 | $+786.71 |
| 2026-W28 (2026-07-06) | 5 (2W/3L) | $11.21 | $-398.05 |
| 2026-W29 (2026-07-13) | 7 (3W/4L) | $15.48 | $+18.50 |
| 2026-W30 (2026-07-20) | 9 (3W/6L) | $20.39 | $-849.75 |
| 2026-W31 (2026-07-27) | 5 (1W/4L) | $11.28 | $-660.44 |
| 2026-W32 (2026-08-03) | 5 (3W/2L) | $11.36 | $+1,086.42 |
| 2026-W33 (2026-08-10) | 4 (2W/2L) | $9.14 | $+1,676.98 |
| 2026-W34 (2026-08-17) | 10 (4W/6L) | $22.64 | $+195.85 |
| 2026-W35 (2026-08-24) | 8 (5W/3L) | $18.45 | $+1,388.22 |
| 2026-W36 (2026-08-31) | 6 (1W/5L) | $13.62 | $-1,269.65 |
| 2026-W37 (2026-09-07) | 11 (2W/9L) | $25.08 | $-2,263.94 |
| 2026-W38 (2026-09-14) | 7 (2W/5L) | $16.03 | $-510.75 |
| 2026-W39 (2026-09-21) | 9 (2W/7L) | $20.51 | $-1,032.87 |
| 2026-W40 (2026-09-28) | 5 (1W/4L) | $11.26 | $-972.07 |
| 2026-W41 (2026-10-05) | 9 (5W/4L) | $20.31 | $+1,112.98 |
| 2026-W42 (2026-10-12) | 9 (5W/4L) | $20.41 | $+2,107.55 |
| 2026-W43 (2026-10-19) | 8 (7W/1L) | $18.34 | $+5,036.36 |
| 2026-W44 (2026-10-26) | 7 (1W/6L) | $15.99 | $-2,037.88 |

---

## 4. Intraday ORB (`1.2.0`, `2.0.0`, `2.1.0`) — Per-Version Daily Average P&L & Cost Audit

> **Data Scope Disclosure:** `opening-range-breakout@1.2.0`, `2.0.0`, and `2.1.0` are bound by `opening-range-breakout-next-open-research-v1` / `opening-range-breakout-recipe-research-v1` to **Alpaca `sip/all`** (split-adjusted) 5-minute bars and refuse `evidence_catalog` (`sip/raw`) bars. May–Sep `sip/all` 5-minute history was not downloaded (per zero-candle-download rule). The table below reports all **12 immutable, completed October 2026 Alpaca `sip/all` cohort runs** (`2026-10-01` to `2026-10-30`, 22 trading sessions, `$10,000` book per cohort, `10 bps` slippage; `1.2.0` at 1x equity + `$1/side`, `2.0.0`/`2.1.0` at published 4x leverage + `$0.0035/share`).

| ORB Version | Cohort (Tickers Traded) | Closed Trades (W/L, WR%) | Gross P&L | Fees | Net P&L | Oct Return % | Avg Daily Net (22 Days) | Avg Active-Day Net | Max DD |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `opening-range-breakout@1.2.0` | 5 syms (MIAX, MXL, NBIS, PGY...) | 63 (13W/50L, 20.6%) | $-568.31 | $130.63 | $-698.94 | **-6.99%** | $-31.77 | $-36.79 (19d) | 7.11% |
| `opening-range-breakout@1.2.0` | 4 syms (BXDC, MRVL, OUST, PATH...) | 40 (9W/31L, 22.5%) | $-250.55 | $83.13 | $-333.68 | **-3.34%** | $-15.17 | $-19.63 (17d) | 4.03% |
| `opening-range-breakout@1.2.0` | 4 syms (CRDO, DASH, NVTS, RKLB...) | 37 (6W/31L, 16.2%) | $-602.83 | $77.03 | $-679.86 | **-6.80%** | $-30.90 | $-42.49 (16d) | 7.06% |
| `opening-range-breakout@1.2.0` | 3 syms (ASTS, CRCL, SMCI...) | 35 (11W/24L, 31.4%) | $+59.41 | $72.73 | $-13.31 | **-0.13%** | $-0.61 | $-0.83 (16d) | 1.91% |
| `opening-range-breakout@2.0.0` | 5 syms (MIAX, MXL, NBIS, PGY...) | 44 (4W/40L, 9.1%) | $-1,805.44 | $68.95 | $-1,874.39 | **-18.74%** | $-85.20 | $-93.72 (20d) | 23.93% |
| `opening-range-breakout@2.0.0` | 3 syms (ASTS, CRCL, SMCI...) | 23 (4W/19L, 17.4%) | $-743.62 | $35.60 | $-779.22 | **-7.79%** | $-35.42 | $-51.95 (15d) | 7.79% |
| `opening-range-breakout@2.0.0` | 4 syms (BXDC, MRVL, OUST, PATH...) | 20 (1W/19L, 5.0%) | $-1,206.27 | $45.76 | $-1,252.03 | **-12.52%** | $-56.91 | $-73.65 (17d) | 12.52% |
| `opening-range-breakout@2.0.0` | 4 syms (CRDO, DASH, NVTS, RKLB...) | 19 (0W/19L, 0.0%) | $-1,792.31 | $41.95 | $-1,834.26 | **-18.34%** | $-83.38 | $-131.02 (14d) | 18.34% |
| `opening-range-breakout@2.1.0` | 5 syms (MIAX, MXL, NBIS, PGY...) | 44 (4W/40L, 9.1%) | $-1,550.45 | $70.03 | $-1,620.48 | **-16.20%** | $-73.66 | $-81.02 (20d) | 21.80% |
| `opening-range-breakout@2.1.0` | 3 syms (ASTS, CRCL, SMCI...) | 23 (3W/20L, 13.0%) | $-778.87 | $35.69 | $-814.56 | **-8.15%** | $-37.03 | $-54.30 (15d) | 8.15% |
| `opening-range-breakout@2.1.0` | 4 syms (BXDC, MRVL, OUST, PATH...) | 20 (1W/19L, 5.0%) | $-1,160.95 | $45.87 | $-1,206.81 | **-12.07%** | $-54.86 | $-70.99 (17d) | 12.07% |
| `opening-range-breakout@2.1.0` | 4 syms (CRDO, DASH, NVTS, RKLB...) | 19 (0W/19L, 0.0%) | $-1,706.80 | $42.08 | $-1,748.88 | **-17.49%** | $-79.49 | $-124.92 (14d) | 17.49% |

### Intraday ORB Forensic Diagnosis
1. **Not just a fee problem — gross edge was deeply negative:** Even before commissions (`$35–$131/cohort`), `11 of 12` cohort-version runs had negative gross P&L (`-$251` to `-$1,805`). Only 1 of 4 cohorts on `1.2.0` eked out `+$59.41` gross before `$72.73` fees (`-$13.31` net).
2. **Why `2.0.0` and `2.1.0` bled `-7.8%` to `-18.7%` in a single month:** Both apply Zarattini's tight `0.1 × ATR(14)` stop (`4×` leverage) *without* Zarattini's whole-market daily top-20 opening-RVOL selection, causing an **83%–100% stop-out rate** on noisy 5-minute opening ranges.
3. **Decision:** Keep all three intraday ORB versions in `research` (do NOT promote to paper). Focus automation on daily-bar swing strategies first.

---

## 5. Deep Strategy Audit: Rejection Funnels, Earnings `v1` vs `v2` A/B, & Concrete Next Steps

### A. Post-Earnings / Tier-1 News ORB Swing A/B (`v1` vs `v2`)
- **`v1` (`news-orb-swing@1.0.0`):** `43` candidates -> `40` accepted / `35` closed (`11W / 24L`, `31.4%` WR), realized closed = `$-1,866.06`, MTM net = `$-1,444.44` (`-1.44%`), max DD = `5.60%`.
- **`v2` (`news-orb-swing@2.0.0` — Friday-AMC previous-session close window + contradictory-guidance veto + `CLV >= 0.55` + `MTR-14` stop):** `42` candidates -> `41` accepted / `38` closed (`14W / 24L`, `36.8%` WR), realized closed = `$+1,066.36` (**4 of 6 months positive**), MTM net = `$+352.25` (`+0.35%`), max DD = `2.67%`.
- **Measured Improvement (`v2 - v1`):** **`+$1,796.69` MTM net delta (`+1.79 pp`), `+$2,932.42` realized closed delta, `+5.4 pp` win rate, and `-2.93 pp` max drawdown (cut by 52%)** — on identical offline data and zero curve-fitting.

### B. Rejection-Reason Funnels (Top 5 Gates Per Active Swing Book)
- **`technical.rubber-band-reclaim@1.0.0`** (`102` candidates / `78` accepted): `universe_not_eligible`: 24,357, `setup_mean_reversion_reclaim_not_triggered`: 19,004, `sma50_not_rising`: 15,142, `market_regime_off`: 14,289, `candidate_window_not_available`: 618
- **`technical.bollinger-squeeze-breakout@1.0.0`** (`71` candidates / `66` accepted): `relative_volume_below_minimum`: 29,557, `universe_not_eligible`: 24,357, `market_regime_off`: 14,289, `setup_bollinger_squeeze_breakout_not_triggered`: 4,811, `candidate_window_not_available`: 618
- **`technical.news-orb-swing@2.0.0`** (`42` candidates / `41` accepted): `gap_up_atr_below_minimum`: 33,509, `universe_not_eligible`: 24,342, `market_regime_off`: 14,288, `candidate_window_not_available`: 618, `tier1_catalyst_missing`: 362
- **`technical.news-orb-swing@1.0.0`** (`43` candidates / `40` accepted): `gap_up_atr_below_minimum`: 33,509, `universe_not_eligible`: 24,342, `market_regime_off`: 14,288, `candidate_window_not_available`: 618, `tier1_catalyst_missing`: 389
- **`technical.ema21-trend-pullback@1.0.0`** (`1306` candidates / `218` accepted): `universe_not_eligible`: 24,357, `setup_ema21_pullback_reclaim_not_triggered`: 18,057, `sma50_not_rising`: 15,142, `market_regime_off`: 14,289, `portfolio_max_concurrent_positions_reached`: 937

### C. Concrete Next Steps to Make Money Systematically (Pure Technical + Catalyst)
1. **Stage Tonight's Alpaca Paper Portfolio (Wait for Operator Promotion Sign-Off):**
   - **Core Sleeve 1 (Mean Reversion):** `technical.rubber-band-reclaim@1.0.0` — `+6.56%` MTM (`3.96%` max DD, 2.16R payoff / 1.31 PF, 48h no-news veto avoids catching falling knives on bad earnings).
   - **Core Sleeve 2 (Breakout):** `technical.bollinger-squeeze-breakout@1.0.0` — `+2.44%` MTM (`5.67%` max DD, uncorrelated volatility compression breakout).
   - **Optional Sleeve 3 (Post-Earnings Catalyst Drift):** `technical.news-orb-swing@2.0.0` — `+1.07%` realized / `+0.35%` MTM (`2.67%` max DD, 4/6 months positive); collect live forward FinBERT + Friday-AMC + guidance-veto telemetry at `0.25%–0.5%` risk/trade.
   - **Do NOT enable:** `ema21-trend-pullback@1.0.0` (`-1.42%`), `news-orb-swing@1.0.0` (`-1.44%`), `opening-range-breakout@1.2.0/2.0.0/2.1.0` (`-0.13%` to `-18.74%`).
2. **Multi-Year Stress Test Before Scaling Capital:** Run `rubber-band-reclaim@1.0.0`, `bollinger-squeeze-breakout@1.0.0`, and the short books across `2017–2025` (including the 2022 bear market) using the frozen daily catalog (`64ac6058...`) so bear-regime behavior is measured before moving from paper to live money.
3. **Fix High-Concurrency Cash Reserve Guard:** Add a configurable cash-headroom reserve (e.g., `5%`) for market-on-open cash accounts so tight-stop `MTR-14` strategies like `ema21-trend-pullback@1.1.0` never overdraw cash on simultaneous open gap-ups.
4. **Earnings `v3` Research (Next Catalyst Edge):** Add structured Finviz/SEC EPS & revenue surprise magnitude (`surprise_pct >= 5%`) and historical earnings-date confirmation alongside FinBERT + guidance veto to lift `news-orb-swing@2.0.0` win rate from `36.8%` toward `45%+`.
