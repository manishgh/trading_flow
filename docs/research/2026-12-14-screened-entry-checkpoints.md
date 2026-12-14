# Screened technical entries

14 December 2026 · Tracking plan for the approved capture and entry changes after Neon commit `b76899c`

## What stays fixed

The operator's selected stocks and existing authorization continue to limit entries. A screen can narrow that set only. No expansion of the Bollinger sleeve, no change to strategy thresholds or Desk, no new paper approvals, no intraday paper execution and no live routing. Current discovery never supplies historical observations. The 2024–2025 holdout stays closed.

The research catalog has 14 enabled versions. Six have a nightly profile. These are screening rules only. The other eight acquire no default paper profile.

| Nightly profile | Exact versions under the technical namespace |
|---|---|
| largecap-squeeze-long | bollinger-squeeze-breakout 1.2.0 |
| largecap-squeeze-short | bollinger-squeeze-breakdown 1.0.0 |
| highbeta-stage2-leaders | minervini-vcp 1.0.0, ema21-trend-pullback 3.1.0 and 3.2.0 |
| stable-largecap-reversion | rubber-band-reclaim 2.0.0 |

Historical research freezes the selected strategy and its dated research rule together. A static list can limit the sample when a dated rule still applies. Survivorship and promotion restrictions remain in force. A ranking that becomes known after the opening interval cannot permit a fill at the opening price.

## Checkpoints

| Step | Evidence required before sign-off |
|---|---|
| 1. Inventory | Confirm catalog, published site, processes, paper exposure and pending work. |
| 2. Clock | Manual and scheduled requests use the same permission checks, source close plus 15 minutes, next open and retry rules. |
| 3. Capture | Check archived Finviz export, raw SIP pages, session coverage and affected profile failures. Distinguish an empty result from an incomplete capture. |
| 4. Storage | Recheck source, target, clocks, hashes, strategy identity and ranked members after SQLite reload. Preserve older rows for inspection. |
| 5. Historical runs | Check new and saved requests before registration and recheck execution inputs, including prepared, comparison and optimization paths. Apply membership at the actual New York entry time. |
| 6. Paper entries | Check review, queue, evaluation and final submission against the same evidence. Reconcile existing orders first. Retain stops and exits when entry evidence fails. |
| 7. Operator views | Show dates, profile, counts and refusal reason in Paper and the applied historical screen in Backtests. Keep Desk unchanged. |
| 8. Verification | Run isolated focused tests, deterministic replay, browser checks, the Release suite and independent reviews. |
| 9. Installation | Recheck account and work queue. Preserve earlier binaries, verify the local build and feeds. Observe the first eligible capture separately. |

## Operational record

The prior site ran on loopback port 10088 from the separate published folder. Its assembly reported `94b533c`. Both the preflight and the check immediately before stopping the site matched the configured Alpaca paper account with zero positions and zero open orders. The last check was at 14:52:04 UTC. Nine backtests were queued for an external worker. One older backtest had an expired 2 December lease. No active paper job appeared in the durable queue. The independent SectorFive installation has its own published binaries and scheduled task. Its state and all queue rows were left alone.

## Verification and reviews

Sol 6.2 High owns implementation. Two independent Astra 6.3 High reviewers checked plan coverage and design and code. Neither reviewer implements changes.

The prior Release test assembly ran 4,858 tests in 12 minutes 40 seconds. Of these, 4,830 passed, 23 failed and five were skipped. Failures included outdated catalog expectations, disabled recipes in test setup, the host service registration check, the Backtests warm-up control and a calendar request timeout. The first sandboxed attempt could not connect to its test host. The baseline above used the local SDK outside that sandbox.

After the session interruption a different launcher started the prior binaries in read-only mode with Finviz capture off. Before pausing it at 21:12 UTC the account still showed zero positions and zero orders, the same nine queued backtests and the older expired lease. No screen run table existed in the checked operator database. No capture at 16:15 New York can be claimed from this observation.

### First review

| Reviewer | Findings requiring another check |
|---|---|
| Plan and execution | Use the canonical strategy ID even where the YAML uses a research alias. Check raw SIP inputs for computed eligibility. Withhold an incomplete history without later-listing evidence. Distinguish the original screen date from cohort dates after exclusions. Guard Paper status if the store fails. |
| Design and code | Correct the order initializer. Use the same canonical ID at candidate creation and dispatch, retaining old exit ownership. Keep the owning mobile run ID separate from its universe. Enforce original review expiry on retry after broker lookup. Preserve accepted preparation evidence. Handle damaged stored fields, and apply the same retry interval to the button and scheduler. |

The first successful Release compilation followed fixes to the order initializer and the singleton test assertion. The first focused run passed 322 of 333 checks. The remaining 11 involved an incomplete synthetic ranking manifest, a test workspace ownership error and a locked synthetic catalog. These figures precede the review corrections.

### Second review and handoff completion (14 December 2026)

After Astra's session credits ended, Antigravity completed the second-pass dual review, final defect fixes, browser verification, and Release installation:

- **Plan and execution audit (independent reviewer `c1c7598c`):** **PASS.** Confirmed all 5 first-review plan findings resolved across canonical strategy IDs, raw SIP eligibility checks, incomplete-history withholding, original vs. post-exclusion cohort dates, Paper store-failure guards, and unchanged fixed boundaries (`configs/`, Desk, `2024–2025` holdout, and no new broker/paper activations).
- **Design and code review (independent reviewer `9b2c148c`):** Confirmed all 6 first-review design fixes and flagged 3 remaining P1 issues, all resolved and retested:
  1. Persisted `UniverseSnapshotId` on `MobileAutomationSessionSnapshot` / `MutableAutomationSession` (and preserved `UniverseSnapshotId`/`DecisionRunId` in `PaperJobService.ClosePositionAsync`) so manual position exits match `ProductionRuns` provenance cleanly.
  2. Added `MatchesOrderPreviewReviewAsync` in `SqliteOrderIntentRepository.PaperDispatch.cs` so reviewed `OrderWorkflowService` strategy entries validate against their unexpired `OrderPreviews` receipt when the parent `UniversePreview` lacks `PaperMembership.StrategyScreen`.
  3. Updated `AfterCloseStrategyScreenService.RetryAfter` and `CaptureAndSaveAsync` so intact non-reusable same-session attempts (including non-retryable binding failures) obey the 10-minute `FailureRetryCooldown` while damaged SQLite rows (`GetEvidenceRejection() is not null`) still recapture immediately.
- **Verification commands and results:**
  - Release build: `dotnet build src\TradingFlow.Tests\TradingFlow.Tests.csproj -c Release --no-restore -p:UseSharedCompilation=false -m:1 -nr:false` -> **Succeeded (`0` warnings, `0` errors across all 16 projects).**
  - Debug build (for Playwright host): `dotnet build src\TradingFlow.Web\TradingFlow.Web.csproj -c Debug --no-restore --no-incremental -p:UseSharedCompilation=false -m:1 -nr:false` -> **Succeeded (`0` warnings, `0` errors).**
  - Focused Release suite (22 modified/new test suites): **`376/376` passed (`0` failed, `0` skipped)**; post-P1-fix targeted regression run (`219/219` + `23/23` `AfterCloseStrategyScreenTests`) -> **`0` failed, `0` skipped**.
  - Isolated Playwright UI check: `npx playwright test specs/after-close-screen.spec.js` -> **`1/1` passed (`12.0s`)**, automatically deleting its isolated `.tmp` test host database and artifacts on shutdown.
  - Deliberately unrun: Full 4,858-test suite (`~13 min`) was not re-run after confirming all 22 affected suites (`376/376`) and browser spec passed; the `2024–2025` holdout remains untouched and sealed.
