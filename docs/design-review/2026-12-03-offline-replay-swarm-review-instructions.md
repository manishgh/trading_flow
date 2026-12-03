# Antigravity Instructions: Carbon High Swarm (Track 1B) & Neon High Planner / Reviewers

**Master plan:** `docs/design-review/2026-12-03-offline-replay-plan.md`
**Companion ChatGPT (Codex) instructions:** `docs/design-review/2026-12-03-offline-replay-codex-carbon-instructions.md`
**Starting commit:** `23aad68d6a0e` on local `main`.
**Role split (No separate Claude process — conserves 15.69 GiB host RAM):**
- **Neon High (Planner & Independent Reviewers):** Owns the Master Plan, enforces contracts/boundaries, and runs both independent non-implementing reviews at Checkpoint 1 and Checkpoint 2 (closed immediately after recording findings per `AGENTS.md`).
- **Carbon High (Antigravity Swarm Coding Agent(s)):** Owns **Track 1B** parallel implementation (zero file overlap with ChatGPT/Codex's Track 1A).
- **ChatGPT (Codex):** Owns **Track 1A** and **Step 2** integration on `main` (see companion file).

> **STOP GATE:** Do NOT launch Carbon High swarm workers, edit C# code, deploy to `C:\project\tradingflow-site`, or start the 618-stock job until the operator approves Section 5 design decisions (D1–D5) in the Master Plan and gives an explicit go-ahead.

---

## Host RAM Safety Protocol (All Carbon High Swarm Workers & Neon High Reviewers)
1. **At most ONE `dotnet build` / `dotnet test` process active on the machine at any time** (`AGENTS.md`: heavyweight verification runs one job at a time). Coordinate build slots with ChatGPT (Codex) before running `dotnet`.
2. Always set `DOTNET_gcServer=0` and `DOTNET_PROCESSOR_COUNT=2` during Release test/probe runs to keep peak RAM predictable.
3. Never spawn more than 2 read-only Neon High reviewer agents at once; close each reviewer immediately after recording its findings in Section 6 of the Master Plan.
4. Keep the 618-stock job stopped at all times.

---

## Part A — Carbon High Swarm Worker Brief: Track 1B (Pure Engine, Bounded Slicing, Journal & Streaming Audits)

### Worktree & Handoff Coordination
- Worktree: `git worktree add ..\trading_flow_wt_1b -b replay-track-1b` from `23aad68d6a0e` (or run sequentially on `main` right after Track 1A if host RAM > 80%).
- Confirm the 3 frozen C# contracts (`IndicatorFeatureSet`, `BacktestReplayMetrics`, `ReplayBookSpec`) in `2026-12-03-offline-replay-codex-carbon-instructions.md` before editing.

### Exclusive File Ownership (ZERO Overlap with Codex's Track 1A!)
- `src/TradingFlow.Domain/Strategies/StrategyResearchSettings.cs`
- `src/TradingFlow.Engine/Indicators/StrategySubscriptionPlan.cs`
- `src/TradingFlow.Engine/Indicators/CandleCloseIndicators.cs`
- `src/TradingFlow.Engine/Strategies/SignalGenerator.cs`
- `src/TradingFlow.Backtesting/StrategyDecisionRequestAssembler.cs`
- `src/TradingFlow.Backtesting/BacktestCatalystHistory.cs`
- `src/TradingFlow.Backtesting/BacktestCandidateJournal.cs`
- `src/TradingFlow.Backtesting/BacktestValidator.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.Diagnostics.cs`
- Focused Track 1B test files (`StrategySubscriptionPlanTests.cs`, `CandleCloseFanoutTests.cs`, `StrategyResearchWarmupTests.cs`, `BacktestCandidateJournalTests.cs`, plus new Track 1B streaming/slicing/RVOL unit tests).
- **Do NOT touch:** `BacktestRunner.cs`, `BacktestRunner.Providers.cs`, `BacktestRunner.QuietIntervals.cs`, `BacktestRunner.Intraday*.cs`, `PreparedMarketData*`, `GuardedBacktest*`, or `SavedPlanChain/*`.

### Concrete Tasks in Track 1B
1. **Declarative `IndicatorFeatureSet` + metadata defect fixes:**
   - In `StrategySubscriptionPlan.cs`: add `IndicatorFeatureFlags` and `IndicatorFeatureSet` (matching the frozen contract in `2026-12-03-offline-replay-codex-carbon-instructions.md`) computed declaratively from `StrategyDefinition` (no strategy-name hardcoding!):
     - **CRITICAL PARITY GUARD 1:** Always include `IndicatorFeatureFlags.Atr14` whenever `SignalGenerator` is used (mandatory for `SignalGenerator.cs:36` AND `EMA21 1.1.0` pullback/rejection entry bands, even though stops use `Mtr14`!).
     - **CRITICAL PARITY GUARD 2:** Always include `IndicatorFeatureFlags.DailyRvol` on swing strategies because `DynamicSlippageModel` reads `snapshots[stopContextIndex].RelativeVolume` even for `Parabolic Exhaustion Short` and `Rubber Band Reclaim`!
     - **CRITICAL PARITY GUARD 3:** Do NOT inject `ADR%`/`ADV` rules for `Bollinger Squeeze Breakout 1.0.0`.
     - **CRITICAL PARITY GUARD 4:** For ORB `1.2.0`, set `Flags = IndicatorFeatureFlags.FiveMinuteRvol`, `RequiresFiveMinuteSnapshots = true` (zero `5m` technicals!). For ORB `2.0.0` & `2.1.0`, set `Flags = IndicatorFeatureFlags.None`, `RequiresFiveMinuteSnapshots = false` (zero `5m` technicals AND zero `5m` RVOL snapshots; Step 2 preserves `5m` receipt watermarks & `observation` counts separately!).
     - Fix line 65 (`DerivedIndicatorProfileVersion`) to read from the strategy's admission profile instead of hard-coding `"1.0.0"` (keep backward-compatible default when profile is absent in unit fixtures).
   - In `StrategyResearchSettings.cs:32`: fix `orb.AtrSessions` → `orb.AtrSessions + 1` (15 sessions required by `OpeningRangeBreakoutEvaluator.TryDailyAtr`).
   - In `CandleCloseIndicators.cs`: accept `IndicatorFeatureFlags` (default `IndicatorFeatureFlags.All` so existing callers stay unchanged) and skip updating/allocating disabled accumulators while guaranteeing bit-exact parity for every enabled indicator vs `IndicatorEngine`.
   - In `SignalGenerator.cs:18-351`: gate unused heavy scans (`Get52WeekPriceContext` 252-bar copy, `BreakoutVolumeVs50DayAverage` 50-bar mean, 12-bar price/volume OLS log trends, `PreviousRegularClose` prefix scan, `GetVolumeSmaTrend`, ADX/OBV trends) behind the strategy rules that actually consume them, verifying zero audit or evaluator field regressions.
2. **Bounded lookback slicing + audit identity preservation + catalyst memoization:**
   - In `StrategyDecisionRequestAssembler.cs:30-416`:
     - Add optional `IReadOnlyDictionary<string, int>? totalCompletedBarsByTimeframe = null` (or bounded-tail parameters) so callers can pass only the bounded lookback window `K` (e.g., ≤ 80 daily bars + ≤ 22 sessions of 5m opening bars for News ORB) while `StrategyMarketStateEvidence.CompletedBarsByTimeframe[tf]` and `StrategyMarketStateEvidence.Hash` still record the **exact full completed bar count** (`i + 1`) and identical `lastBar`/`lastSnapshot`!
     - **Verify:** Bounded-tail mode produces the **exact same `StrategyMarketStateEvidence.Hash`** and `CandidateId` as full-prefix mode!
   - In `BacktestCatalystHistory.cs` & `StrategyDecisionRequestAssembler.cs:195-197`:
     - Add a time-windowed read (`ReadWindow(DateTimeOffset startUtc, DateTimeOffset endUtc)`) returning only catalysts in `[asOfUtc - maxCatalystLookback, asOfUtc]` (preserving BOTH News ORB's `+5m` conservative delay AND Rubber Band's observed-receipt `DecisionKnownAtUtc` + 3-day `HistoricalCatalystView` attach!).
     - Memoize `StrategyCatalystSnapshot` (with its 3 SHA-256 hashes) once per `CatalystEvent` instead of recomputing 3 SHA-256 hashes across every historical article on every decision bar.
3. **Buffered `BacktestCandidateJournal` & O(1)-RAM post-run audits:**
   - In `BacktestCandidateJournal.cs:46-51`:
     - Replace `FileOptions.WriteThrough` per-bar disk flushes and per-bar SQLite open/close with buffered sequential writes + batched SQLite transactions flushed on batch boundary and atomically flushed/disposed at book completion (exact same NDJSON/SQLite schema — verify `CandidateAuditReader` and `BacktestArtifactProjector` read identical records!).
     - Do not hold open file streams for idle/completed tickers when not writing.
   - In `BacktestValidator.cs:109-150` (`BuildDataQuality`):
     - Replace `.GroupBy(x => (x.Ticker, x.Timeframe, x.Timestamp))` + 3 extra full scans with a **single streaming pass** over `allBars` (detecting duplicates via per-`(ticker, tf)` last-seen timestamp on sorted series or `ICandleAvailabilitySeries` — zero full-history hash table on `IntradayMarketSeriesView` or native daily runs!).
   - In `BacktestRunner.Diagnostics.cs:19-115` (`BuildMissedMoveAudits`):
     - Stream one `(ticker, timeframe)` series at a time using a bounded sliding lookahead buffer of size `lookaheadBars + 1` (≤ 241 bars) and a top-100 priority queue — zero full-history `.GroupBy(...).OrderBy(...).ToArray()`.
4. **Track 1B Unit & Parity Tests (Risk-Based Verification Tier 2):**
   - `CandleCloseIndicators` parity test: enabled subset matches `IndicatorEngine` bit-for-bit across all 13 variants' feature masks (including `EMA21 1.1.0` with `Atr14 | Mtr14 | Ema21 | Sma50 | DailyRvol`).
   - `StrategyResearchSettings` test: `AtrSessions = 14` enforces minimum `15` sessions even if RVOL lookback is reduced to 14.
   - `StrategyDecisionRequestAssembler` bounded-tail parity test: identical `StrategyMarketStateEvidence.Hash`, `TradeSignal`, and catalyst snapshots vs full-prefix reference; assert `catalyst_hashes_computed` scales $O(\text{articles})$, NOT $O(\text{bars} \times \text{articles})$.
   - `10:05 NY` 5m RVOL unit test: cumulative (`RelativeVolume`) vs single-slot (`SlotRelativeVolume`), missing prior slot carry-forward, zero day-D leakage, half-day post-`13:00 NY` behavior, and late-receipt `KnownAtUtc` delay.
   - `BacktestCandidateJournal`, `BacktestValidator.BuildDataQuality`, and `BuildMissedMoveAudits` equivalence tests (exact byte/field parity vs previous implementation, O(1) memory).
5. **Track 1B Handoff (Ready for Checkpoint 1):**
   - Report changed files, test output, and contract confirmation to Neon High / ChatGPT (Codex) so `replay-track-1a` + `replay-track-1b` can merge to `main` for Checkpoint 1.

---

## Part B — Neon High Independent Review Briefs (Two Separate Non-Implementing Reviewers)

Per `AGENTS.md`, every checkpoint requires **two separate non-implementing reviewers** (neither implements code). Run them on **Neon High** at **Checkpoint 1 (post-merge of Track 1A + 1B)** and **Checkpoint 2 (post-Step 2 + Acceptance Suite)**, and close each reviewer immediately after recording its findings in Section 6 of the Master Plan.

### Reviewer 1 (Neon High) — Plan, Trade Parity & Operating-Boundary Review
Check every item and record pass/fail with file:line citations:
1. **Plan compliance:** Every deliverable in the active checkpoint of `docs/design-review/2026-12-03-offline-replay-plan.md` is implemented with zero unapproved scope additions or skipped items.
2. **Zero silent behavioral drift:**
   - Verify Section 5 decisions (D1–D5) were followed verbatim; no silent changes to EMA/ATR seeding, 260-bar/400-day prefixes, half-day post-`13:00 NY` RVOL, `DailyOpeningRangeSummary` missing-session behavior, or News ORB `+5m` vs Rubber Band observed-receipt clocks.
   - Verify `EMA21 1.1.0` still uses `ATR(14)` for entry bands and `MTR(14)` only for stops/targets; `Bollinger Squeeze Breakout 1.0.0` still omits YAML ADR%/ADV; all 10 swing books retain daily `RelativeVolume` for `DynamicSlippageModel`.
3. **13-variant end-to-end parity & monthly reporting (Checkpoint 2):**
   - Confirm **all 10 swing variants** and **all 3 ORB variants** (15 cohorts, no VIX) match pinned `60f5f0f` (same absolute root) and reference mode on signals, rejections, order sequence, fills, prices, quantities, slippage, commissions (`$1/$1` vs `$0.0035/sh`), SEC/FINRA fees, borrow fees, monthly per-book equity (NY session dates, month-opening equity, realized vs MTM labels), final equity, and SHA-256 digests.
   - Confirm batch-size invariance across `BatchSessions ∈ {1, 5, 20, 60, full}` and book-count invariance `{1, 5, 10}` / `{1, 3, 15}`.
   - Confirm edge cases covered: half-day, absent/delayed-receipt bars (including ORB `2.x` with zero numeric technicals), late-listed stock, SEC Rule 201 (bar-D + D+1 open), short borrow, `SIVE` (0 bars), and `FPS` (5m gap).
4. **Offline & governance boundaries:**
   - Confirm throwing-`HttpMessageHandler` tests prove **0 HTTP calls** across both `evidence_catalog` swing AND prepared Alpaca ORB (`use_cache` and `cache_only`), with zero article rescoring.
   - Confirm full-horizon **618-stock × 300+ fine-session × 10-book** guarded dry run passed inside `3,000,000,000` bytes private/resident and `90%` host RAM with linear history scaling (`600/300 <= 2.2×`).
   - Confirm no core data or unreviewed economic workspaces were deleted, no GitHub sync occurred, and the 618-stock job remains stopped.

### Reviewer 2 (Neon High) — Code Quality, Concurrency, Recovery & Release Readiness Review
Check every item and record pass/fail with file:line citations:
1. **Module boundaries & reviewability (`AGENTS.md`):** Functions are small, single-responsibility, have concise intent comments (including local helpers), contain zero strategy-name branches in engine primitives, and keep UI strictly free of business orchestration.
2. **Algorithmic cost & memory bounds:**
   - Confirm zero remaining $O(N^2)$ prefix copies, zero per-bar full-history catalyst re-hashing, zero full-history `GroupBy` in `BuildDataQuality` / `BuildMissedMoveAudits`, zero duplicate `OpeningRangeBreakoutEvaluator` calls, zero dead `5m` swing snapshots or `5m` ORB technicals, and `sha256_passes == 1` per leased file.
   - Audit all 5 batch-boundary state categories in `SharedChronologicalMarketStream` (Section 2.4 of Master Plan) and confirm upfront `MarketSourceBasis` verification has zero look-ahead.
3. **Concurrency, resource handles & failure isolation:**
   - Confirm `BacktestCandidateJournal` no longer holds 6,180 open `WriteThrough` handles and preserves exact NDJSON/SQLite schema compatibility with `CandidateAuditReader` and `BacktestArtifactProjector`.
   - Confirm per-book failure isolation in `SharedMultiBookReplayRunner` (failure in one book never poisons sibling books) and zero pooled-capital mixing across independent books.
4. **Recovery, lease fencing & Release deploy preflight (Checkpoint 2):**
   - Confirm multi-book `--run-backtest-batch` uses saved-queue `ResearchQueue.CodeSha256` (not CLI identity), enforces `LeaseToken` fencing (`DurableJobLeaseLostException`), preserves `AttemptCount`, never auto-clears `worker-memory.stop.json`, and keeps CLI `backtest-prepared-replay` restrictions intact.
   - Confirm Risk-Based Verification Tier 2/3 evidence is complete and verify the `C:\project\tradingflow-site` Release install checklist (paper account flat, idle queue, prior binaries + `appsettings.local.json` + `tradingflow.db` preserved) is ready — **without** launching any 618-stock run.
