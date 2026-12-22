# TradingFlow handoff

The one standing handoff for TradingFlow work. Update it after every verified step, with measured state only:
what changed, what is true on disk now, what is running, and the exact next action. Never record unrun tests or
unverified results as done. Dated handoff and review notes are not kept; their history is in git.

**Last updated:** 22 December 2026, late morning Europe/Berlin.

## Current state

- Branch `main`, pushed to GitHub on 22 December 2026 at the user's request (up to the unused-code cleanup, `a4b78d0`).
- **Minervini 2.0.0 is registered for research only in the working tree, not committed:** the strategy file, its catalog
  entry and four updated test files. The two independent reviews are not done. Results are below.
- **The local site is not running.** `C:\project\tradingflow-site` (`http://127.0.0.1:10088`) shut down on 20 December at
  22:00 Berlin time and still holds the 19 December build. Starting it also starts CohortPaper, which is enabled with
  dry run off and can place paper orders at the next open. Neither the installed build nor the commits can restore
  missing cohort stops; that code is in the uncommitted CohortPaper work. Ask the user before starting it.
- **Still uncommitted, waiting for the user:** CohortPaper; the three protection-check changes below; and an earlier
  agent's changes to `AccountReconciliationService`, `PaperJobRecoveryService`, `SqliteOrderIntentRepository` and their
  tests, for which no review or approval was found.
- The 2024–2025 holdout stays sealed. Monthly baselines for the five active swing strategies are in
  [research/active-swing-baseline.md](research/active-swing-baseline.md).

## Paper stop movement for long strategies (Step 1)

**Purpose:** paper trading now moves a long position's protective stop for break-even and ATR trailing exits, as
the backtest does. Before, those exits silently left the paper stop where it was.

**User approvals (21 December 2026):** "Approve Step 1"; "Support moving it" (move the stop leg attached to the
entry order); "Option A: finish it"; "Fix both services".

**Changes:**

- **Paper runner:** `LiveRunner.Exits.cs`. It moves a stop only when it belongs to the entry that opened this
  position, or to a separately placed stop of the same position generation. The stop may be listed under the
  entry or, after an earlier move, on its own. In that case the verified replacement record names the owner. A
  sell stop it does not own is logged once per order. Short positions are never moved. The fill day counts
  toward break-even only for a fill in the opening five minutes (`FilledAtSessionOpen`), matching replay.
- **Short strategies:** `TechnicalExecutionEngine.RequireNoBacktestOnlyRules` refuses short strategies with
  break-even or ATR trailing before the run starts.
- **Shared short-entry rule:** one `StrategyDefinition.AllowsShortEntries()` replaced four copies.
  `StrategyDecisionKernel.AllowsShort` means something slightly different (no `enable_short`, no `both`) and
  was left alone on purpose.
- **Stop service:** `OrderSubmissionService`. Moving a stop attached to an entry no longer writes into the
  entry's own order history. The rule lives in `ProtectiveStopOwnership`.
- **Order stream and REST poll:** `OrderSynchronizationService`. Updates for a moved entry stop are ignored,
  as they already were before the first move. This stops an account-wide `ORDER_STREAM_APPLY_FAILED` block.
- **Protection check:** `ProtectiveOrderInvariantService`. A moved stop listed on its own counts as coverage
  only when it is exactly the broker order the latest verified replacement for this entry produced.
- **Wiring:** `PaperJobService` passes the replacement records to the runner.

**Evidence:**

- Focused tests: 439 passed, 0 failed (Release, 0 build warnings).
- Each key new test fails when its fix is undone. Checked for the stop service, the runner lookup, the stream
  and the protection check.
- Full suite on the final code (`dotnet test ... -c Release --no-build -- xUnit.MaxParallelThreads=4`):
  4,919 total, 4,879 passed, 34 failed, 6 skipped. All 34 failures were known before this work (see below).
- At full parallelism the test host crashed twice; this machine had about 4 GB of memory free. Run the suite
  with 4 threads.

**Reviews:**

- **Code and design, round 3: PASS.**
- **Plan and execution, round 3:** its main finding (P1) is closed. Still open:
  1. A REST-poll skip test was missing. Added on 21 Dec as
     `OrderSynchronizationCoordinatorTests.CrossCheck_SkipsAMovedEntryStopListedOnItsOwn`. It passes, and it
     fails when the fix is undone.
  2. Three changes in `ProtectiveOrderInvariantService.cs` were not written in this step and were never
     approved; see below.

**Not yet done:** the site install.

**Unproved without real Alpaca evidence:** how Alpaca lists a moved bracket stop (inside the entry's `legs` or
on its own), and whether it still cancels together with the take-profit. To prove it without us placing
orders: the user places one small bracket buy in the Alpaca paper dashboard and, after it fills, edits its
stop price twice. We then only read `GET /v2/orders?status=open&nested=true` and the parent order, and keep the
JSON.

### Changes left uncommitted for the user to decide

`ProtectiveOrderInvariantService.cs` holds three changes from an earlier agent, not from Step 1:

1. **Any unowned stop pauses repair:** any closing stop TradingFlow does not own now counts as "unresolved",
   including a stop placed by hand in Alpaca. Protection repair then pauses and new entries are blocked
   account-wide. Before, only a stop linked to an entry counted.
2. **`replaced` status:** `replaced` was added to the statuses that `IsPotentialClosingStop` excludes.
3. **Missing stop at Alpaca:** a new error when a stop recorded locally as accepted is missing at Alpaca.

Change 1 matters for moved stops. Without it, when Alpaca lists a stop that TradingFlow cannot prove it owns, the
protection check places a second sell stop beside it, and both could execute. The strict test for this is held back with
the change (`MovedEntryStop_...` and `BrokerStopWithoutParentFields_...`).

## Finviz Links A–D nightly screening

Handled in the session "Finviz Links A–D fundamental screening". The user approved the design as written on
21 December 2026. Nothing is committed.

- **What it adds:**
  - six columns on the one nightly Finviz Elite export (`v=152`): industry, EPS growth this year, EPS Q/Q,
    sales Q/Q, institutional ownership, ROE (column IDs 4, 17, 22, 23, 28, 33, checked against a live export
    on 21 Dec 2026);
  - new optional `finvizPreFilter` fields, including industry leadership;
  - four watchlist profiles (`"purpose": "watchlist"`, no strategies): `oneil-ready-breakout`,
    `oneil-watchlist-builder`, `minervini-stage2-growth` and `minervini-stage2-pure`.

  A blank required fundamental drops only that stock. The existing strategy profiles keep their rule
  fingerprints.
- **Measured Finviz shortlists** (one export, 21 Dec 2026 21:40 UTC, HTTP 200, 2,522 rows; the Alpaca step was
  not run):

  | Profile | Shortlist | Cap |
  |---|---|---|
  | A | 16 | 300 |
  | B | 66 | 400 |
  | C | 72 | 300 |
  | D | 550 | 600 (raised from 500 by the user) |
- **Verification:**
  - Release build clean; focused tests 238 passed, 1 skipped (the opt-in live Finviz test). After the cap
    change to 600, the 31 catalog-loading tests were rerun and passed.
  - Two reviews; findings fixed. Two follow-ups remain: the `Program.cs` screen API still counts a failed
    watchlist toward status, and the price/trend pre-filter checks are written twice (in
    `AfterCloseScreenEvaluator` and in `HasRequiredFinvizValueMissing`), so a new rule must be added to both.
- **Not run:**
  - a live Alpaca capture, including how long the larger nightly fetch (up to about 850 watchlist symbols)
    takes before the open;
  - a browser check of /Paper;
  - a SQLite round-trip of a watchlist outcome.
- **Install timing:** the broad query changed, so the stored screen is refused on first start. Install after
  16:15 New York time and before the next open, after checking open positions and queued work.
- **Bind the new strategies later:** bind `technical.minervini-vcp@2.0.0` and `technical.oneil-canslim@1.0.0`
  to Link D only after they exist in the catalog.

## Paper account observations (20 December 2026)

Set aside by the user's narrowing to Minervini/O'Neil.

- **Holdings:** at 15:56 New York time the broker showed 17 cohort paper holdings, matching the 17 recorded lots.
- **Open stops:** only ABNB and BDX had open sell stops. All 17 attached DAY stops expired on 15 December.
- **Unanswered stop requests:** the 15 protective requests from 15 December, still marked submitted locally,
  each returned HTTP 404 by client ID. A missing lookup is not permission to resubmit.
- **Queued work:** nine queued 30 November backtests had no worker. One job labelled running had a lease that
  expired on 2 December. These records were left unchanged.

## Known failing tests (2, both from before this work)

- **`MarketPredictorHttpClientTests.GoldenFixture_MatchesPublishedHashAndLocalProducerCopy`:** the producer's copy of the file
  is missing from `C:\project\market-predictor`.
- **`CohortPaperExecutionEngineTests.RunCycle_BlocksBuyWithoutParity...`:** current evidence, parity_blocked; uncommitted
  paper-trading code.

## Checkpoint B review (21 December 2026): both reviews failed

Both independent reviews (code and design; plan and execution) were read-only. Nothing was built or run for them. Main findings, each checked against the code:

- **Paper and backtest can show different market lights on the same day.**
  - The follow-through-day tracker in `MarketTrafficLightEvaluator.cs:137-320` carries its state forward from the start of whatever history it was given.
  - Paper loads about 89 sessions (`RegimeGateService.cs:102-105`). The backtest evaluates one continuous series from before the run start (`BacktestRunner.Regime.cs:58`).
  - Example: a follow-through day 45 sessions earlier while the market is still below its 50-day average, as in 2022. The backtest shows Yellow and trades at half size; paper shows Red and refuses entries.
  - The parity test feeds both paths the same bars, so it cannot catch this.
- **The light colours differ from the approved plan table** (lines 208-222).
  - Below the average with no follow-through day gives Red in the code (the plan says Yellow).
  - Below the average with a follow-through day gives Yellow in the code (the plan says Green).
- **The 5% extension cap and the 8% stop cap are checked only on the breakout close, not at the next-day fill.** `SetupPivotPrice` is never read at fill time, so a gap up can fill about 8% above the pivot with about 11% risk.
- **The 50-day-average exit's "heavy volume" uses the 20-day median** (`RelativeVolume`). The plan says 1.25 times the 50-day average volume.
- **Smaller findings:**
  - a short strategy's 50-day-average exit is ignored instead of refused;
  - the O'Neil detector accepts 57 bars but looks back 196;
  - the stale-exit holding time is counted two ways across backtest paths;
  - a Yellow light's half-size risk is missing from paper's decision record;
  - double-bottom and heavy-red-bar thresholds differ from the plan;
  - the refusals of incompatible settings are untested;
  - some code is duplicated or unused.
- **Not found:** look-ahead in signals or fills. New fields are omitted when unset, so the existing strategy identities should be unchanged.

Checkpoint B, and therefore Step 1, stays uncommitted until these are fixed and re-reviewed.

**User decisions (21 December 2026):**
1. **Fixed light window on every path.** Paper, backtest and the Desk all evaluate the light over the same trailing window of completed sessions: the 50-day average warm-up plus a declared rally lookback. A test must show that a short history and a long history give the same light.
2. **Keep the code's stricter colours.** Below the average with no follow-through day is Red. Below the average with a follow-through day is Yellow (half size). Record this as the approved deviation from the plan table.
3. **Check the caps at the fill.** Skip the entry at the next open if the fill is more than 5% above the pivot, or if the stop would be more than 8% below the fill. One shared rule for backtest and paper, with tests.
4. **Align all thresholds with the plan:**
   - the 50-day exit uses 1.25 times the 50-day average volume;
   - a double bottom is 12–33% deep, 35–100 bars long, with its two lows within 3% of each other and at least 10 bars apart;
   - a heavy red bar is −2.5% (or a close in the bottom quarter of the bar's range) on at least 1.5 times volume;
   - the stop cap is validated at 8% or less.

   Also make the smaller fixes:
   - refuse a 50-day exit on a short strategy;
   - the O'Neil detector requires 196 bars;
   - test every refusal of incompatible settings;
   - the remaining review cleanups.

**Fixes made (21–22 December 2026, uncommitted, awaiting re-review):**
- **Fixed light window.**
  - Every traffic-light snapshot now comes only from the trailing window of `MarketGateRules.RequiredCloses` completed sessions ending at that session: the trend average's warm-up plus the new `rally_lookback_sessions` (default 60). With the 50-day average that is 110 sessions.
  - Paper, backtest and the Desk already size their benchmark history from `RequiredCloses`. A shorter history fails closed (Red).
  - Code: `MarketTrafficLightEvaluator.EvaluateWindow`, with the rally state in a small class. The regime evidence key now includes every gate setting.
  - New test: `MarketTrafficLight_SameLightWhateverHistoryTheCallerLoaded`. A follow-through day 45 sessions back gives Yellow, and one 75 sessions back gives Red. Full history, paper-length history, the backtest calendar and the paper gate all agree.
  - Five older gate tests were given enough history for the window.
- **Fill-time caps.**
  - `OpeningGapEntryGuard.GetFillCapRejectionReason` re-checks the pivot extension and the stop width at the actual fill. The backtest uses the opening price (the 09:30 five-minute open in five-minute replay); paper uses the fresh live price.
  - VCP v1 has no extension cap, so it is unaffected.
- **50-day exit volume.**
  - The new `IndicatorSnapshot.AverageVolume50` (feature flag `AverageVolume50`) is the mean volume of the 50 bars before the current bar. The batch and incremental indicator calculators give identical values; the existing parity test covers this.
  - The setting is renamed `sma50_exit_min_volume_vs_50_day_average`.
  - A 50-day exit on a short-only strategy is refused.
- **O'Neil and VCP thresholds now match the plan:**
  - double bottom 12–33% deep, at most 100 bars long, lows within 3% and at least 10 bars apart;
  - heavy red bar −2.5% or a bottom-quarter close, on at least 1.5 times volume (both setups);
  - stop caps validated at 8% or less;
  - the detector requires `RequiredHistoryBars` (196 bars by default: the 130-bar cup + 65-bar prior uptrend + the breakout bar), the same value the warm-up and data subscription use.
- **Cleanups:**
  - the progress-rule switch-off is now one helper, `TechnicalExecutionEngine.WithoutProgressRulesUnlessRiskPositive`, instead of three copies;
  - the unreachable progress branch in `PositionGuardianEngine` was removed: mobile automation refuses those rules, and the branch was never committed, so no copy is kept;
  - paper decision evidence now records the traffic-light snapshots and their risk scale;
  - a misplaced comment was moved.
- **New tests:**
  - fill caps;
  - the short-only refusal;
  - the 50-day-average volume boundary, including a strategy with only the confirmed rule;
  - heavy red bars;
  - double-bottom tolerance and spacing;
  - the O'Neil history refusal;
  - the stale-exit boundaries (bar N−1, exactly +0.5R);
  - the refusals of incompatible settings (size-dependent impact, SIP replay, breakeven in decision-hour replay, a portfolio fill that does not match the assumed fill).

  The Minervini/O'Neil test class passes 29 of 29.
- **Not changed, for the re-review to judge:**
  - the stale-trade holding count still differs between decision-hour replay (all scheduled sessions) and the daily paths (bars present);
  - `RegimeCalendar.EntryRiskScaleAt` ignores the QQQ light (its only callers are VIX tests).
- **Full suite on the fixed code (22 Dec):** 4,935 tests; 4,895 passed, 34 failed, 6 skipped. The 34 failures are the same tests that failed before this work. Both independent re-reviews are running.
- **Re-reviews (22 Dec).**
  - **Plan and execution:** PASS.
  - **Code and design:** FAIL on one P1. The split-history guard (`BacktestRunner.LongestIndicatorLookback`) ignored the O'Neil detector's 196-bar reach. A research screen whose split rule covered fewer sessions could therefore feed prices across an unadjusted split.
- **Fixed since:**
  - **Split-history guard:** it now includes `OneilBase.RequiredHistoryBars`, plus 51 bars for the 50-day exit. Test: `SplitHistoryGuard_CoversTheOneilBaseSearchAndThe50DayExit`.
  - **Backtest fill caps:** the caps are checked on the modeled fill (the open plus fixed slippage), not the raw open.
  - **Decision-hour replay:** it now switches off stale-trade and breakeven exits for a fill at or through the stop, as the daily paths do. Before, the run stopped with an error.
  - **50-day exit:** it is refused on any strategy that can enter short, using `AllowsShortEntries()`. Five-case test.
  - **Leftover comments** were removed or corrected.
- **Third code review (22 Dec): PASS**, with no P0 or P1. Its three quick P2 items are done:
  - fill caps are refused with size-dependent impact, with SIP replay and in decision-hour replay (`RequireFillCapPreconditions`, `ValidateDecisionHourExitPolicy`);
  - the 50-day exit's warm-up is 51 sessions;
  - the "Phase 2" test name is now descriptive.

  Tests after these: 181 of 181 focused tests pass (Minervini/O'Neil, research screen, VCP, decision hour, warm-up, fine execution, backtest runner).
- **Full suite** on the code just before those three refusals: 4,940 tests; 4,900 passed, 34 failed, 6 skipped. The 34 failures are the same tests as before this work.
- **Also left for later:**
  - `LongestIndicatorLookback` and `StrategyResearchSettings.IndicatorSessions` are two hand-kept lists that can drift apart. The split guard leaves out EMA50, MACD, ADX and some other lookbacks. This predates Checkpoint B.
  - The paper pre-trade price must be fixed before any capped strategy is allowed to trade on paper.
- **Accepted for later (P2):**
  - **Paper's pre-trade price.** Paper checks the caps against the latest price before the order, not the fill. A pre-market print can pass, so capped strategies must declare the next-open entry window. Alternatively, a limit order at 1.05 times the pivot.
  - **Decision-hour replay** does not check the caps at all. These two strategies use the daily path. Refuse capped setups there.
  - **No call-site test.** No test removes the caps from a backtest or paper call site; only the shared function is tested.
  - **Stale-trade holding count** differs between decision-hour replay and the daily paths. Refuse stale exits in decision-hour replay.
  - **`EntryRiskScaleAt` ignores QQQ.** It has no production callers; delete it.
  - **Duplicate traffic-light series** built in `RegimeCalendarBuilder.Build`, which is never read.
  - **Slow fallback.** After revised benchmark bars, every decision recomputes the light from scratch.
  - **Defaults outside the strategy hash.** A strategy that omits `market_gate` has its gate defaults outside its hash. The VCP v2 and O'Neil files should write `market_gate` out in full.
  - **Fill caps need the extension cap.** The VCP v2 file must set `max_pivot_extension_pct`, or it gets no fill caps.

## Unused-code cleanup (22 December 2026)

The user approved both parts ("lets go"): unused code, and the same-day backtest runner plus the unused research tools.
About 13,000 lines fewer in total.

**Unused code.** Methods, properties and records nothing refers to; three replay counters that were never incremented; the
two Finviz bar/news providers that only threw "not supported"; constructor values stored but never read; 82 style classes
no page can use; four unused browser functions; unused test helpers. `finviz` as a run's bar or news provider is still
refused, now by the general "unsupported provider" error.

**Same-day (opening-range) backtest runner.** Its strategies were retired on 21 November. Removed: the eight
`BacktestRunner.Intraday*` / `IntradayPortfolio*` files, their run settings in the web app, and their tests.

- A run that names a same-day strategy or one of the three `intraday-*` replay policies is refused with one message
  (`ExecutionReplayPolicy.RemovedIntradayReplayMessage`). In the runner, a `technical.*` strategy without a dated
  research screen is told about the missing screen first. Same-day strategies are no longer listed for backtests.
- Published same-day results stay readable. `PublishedIntradayResults.cs` keeps their valuation label and fill wording;
  `PublishedIntradayDecisionTests` covers the stored decision details.
- Refused for every backtest now, because entries fill at the daily open: `price_basis: session_open`, a 09:35 ranking,
  `portfolio.commission_per_share` and `portfolio.max_gross_exposure_pct`. Only the removed runner applied these.
- `IntradayQuietIntervals` stays: the five-minute swing replay uses it.

**Research tools.** `LeanOrbComparison`, `EconomicParityProbe`, `CanonicalSwingDecisionProbe`, `RollingSwingMemoryProbe`,
`AlpacaMetadataCapture` and `SavedPlanChain`. The disabled Windows tasks for `SavedPlanChain` run an installed copy in
`%LOCALAPPDATA%\TradingFlow\SavedPlanChain`; that copy and the tasks were left alone. `AlpacaMetadataCapture` was also the
only code that downloaded Alpaca's trade-condition code lists, which the SIP replay's execution manifests name by hash.
Existing manifests still work; collecting a new one needs that code back from git (commit `58cff4a`).

**Repaired tests.** Four tests used a retired `technical.*` strategy without a research screen and now use a test ID; one
expected 21 catalog strategies. The five-minute swing parity test from the deleted memory probe is `RollingInputParityTests`.

**Checks (22 December).** Release build: 0 errors, 0 warnings. Full suite, one test host: 4,777 tests; 4,768 passed, 3 failed,
6 skipped. One of the three was a test that used an opening-range strategy; it was changed to a daily one and passes (its class:
13 of 13), and the 134 tests around the last edits were rerun. The other two are listed below. Not run: browser tests and a look at
the pages after the unused style classes were removed.

**Reviews.** Two independent reviews (plan and execution; code and design) first asked for changes, then passed the fixes.
Open: `docs/operating-boundaries.md` still says same-day strategies "stay backtest-only"; the user must approve new wording.

Kept, possible later removals (each needs the user's decision):

- Opening-range signal rules in the engine (`OpeningRangeBreakoutEvaluator`, `IntradayBreakoutEvidence`) and the
  first-five-minute ranking (`DailyRankingRules`, ranked screens). No enabled strategy uses them.
- The approval half of the guarded retry journal (`GuardedBacktestRetryLaunchJournal.Approve*`): only `SavedPlanChain`
  called it, so now only tests do.
- Promotion evaluators used only by their own tests: about 1,490 lines. Advice: keep, promotion will need them.
- `src/TradingFlow.Etoro`: 1,372 lines no project uses, documented as kept for a future broker.

## Minervini 2.0.0 on 2026 stored data (22 December 2026)

Settings were fixed before the run. Window 2 January to 30 October 2026, stored daily prices only (no download), 875 stocks
from the daily Stage-2 / relative-strength screen, $100,000, 0.5% risk per trade. Version 1.0.0 ran on the same input.
Config files and logs: `V:/trading_flow/data/research/minervini-v2-2026`. Results: `V:/tf/r/research-starts/`
`cli-backtest-bb634206...` (2.0.0) and `cli-backtest-876955ab...` (1.0.0).

Monthly return on month-opening equity, marked to market / realised. Months not listed had no position and are 0.00%.

| Month | 2.0.0 | 2.0.0 closed trades | 1.0.0 | 1.0.0 closed trades |
|---|---|---|---|---|
| Jan | +0.37 / 0.00 | 0 | +1.91 / +1.94 | 2 won |
| Feb | +0.77 / 0.00 | 0 | +0.04 / +0.01 | 1 won, 1 lost |
| Mar | -0.50 / +0.62 | 1 won | 0.00 / 0.00 | 0 |
| Apr | +0.66 / 0.00 | 0 | 0.00 / 0.00 | 0 |
| May | -0.30 / +0.36 | 1 won | 0.00 / 0.00 | 0 |
| Sep | 0.00 / 0.00 | 0 | -0.01 / 0.00 | 0 |
| Oct | 0.00 / 0.00 | 0 | +0.22 / +0.21 | 1 won, 1 lost |

- **Too few trades to judge:** 2.0.0 made 2 trades (CAT, ADI) and 1.0.0 made 6. Neither result supports promotion.
- All 8 trades were recalculated from the stored prices: signal-day volume and close position, next-open entries with 5 bps
  slippage, stops and the 2.0.0 exits agree with the engine.
- 2.0.0 gave back large gains: CAT reached 6.75 times its risk and closed at 2.72; ADI reached 2.75 and closed at 0.69.
- Stored earnings dates start on 16 June 2026, so the earnings rules did nothing before then, including for both 2.0.0 trades.
- Command-line backtests need `TRADINGFLOW_DATA_ROOT=V:\trading_flow\data` and
  `TRADINGFLOW_RESEARCH_REVIEWS_PATH=C:\project\tradingflow-site\research-reviews-local.json` (the user's 7 December standing
  approval for research runs). Without them the start is refused. One run takes about 45 minutes.
- Tests after registering 2.0.0: 257 selected tests; 255 passed, and the 2 that pinned the old strategy count pass after the
  update. The full suite was not rerun.

## Next actions, in order


1. Run Minervini 2.0.0 with unchanged settings on 2020, 2022 and 2023 (user decision). Do not tune it on the 2026 trades.
2. Two independent reviews of the 2.0.0 change, then commit it; or remove it and record the result if it fails.
3. Install the reviewed build into `C:\project\tradingflow-site` after 16:15 New York time, after checking
   account exposure and queued work. Do not start the site without the user's decision.
4. Draft the `technical.oneil-canslim@1.0.0` parameter file for user approval, then backtest it on the same periods with the
   holdout sealed, reported monthly and per strategy.

## Open issues that need their own task

- **A filled attached stop never closes the position record.** When a bracket stop fills, nothing records the
  position as closed. Reconciliation reports a quantity difference and blocks new entries until the operator
  acknowledges it. This was true before Step 1.
- **NuGet advisories** (GHSA-fq9x-gv3c-8fxr high, GHSA-47j5-f64q-w7xc moderate) for
  `Microsoft.Extensions.Identity.Core` and `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.10.
  A fresh restore fails because warnings are treated as errors (confirmed 22 December). A package update needs approval.
- **Paper stops for the 15 cohort positions without a stop** (see the paper account observations).
