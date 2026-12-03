# ChatGPT (Codex) Implementation Instructions (Offline Replay Next Phase)

**Master plan:** `docs/design-review/2026-12-03-offline-replay-plan.md`
**Companion Antigravity instructions (Carbon High swarm + Neon High planner/reviewer):** `docs/design-review/2026-12-03-offline-replay-swarm-review-instructions.md`
**Starting commit:** `23aad68d6a0e` on local `main`.
**Role split:**
- **ChatGPT (Codex):** Owns **Track 1A** (parallel with Antigravity's Carbon High swarm on Track 1B) and **Step 2** (single-owner integration on `main` after Track 1A + Track 1B merge).
- **Antigravity:** Uses **Neon High** as planner & independent reviewer and **Carbon High** swarm agents for Track 1B parallel coding. No separate Claude process is used (conserves host RAM on the 15.69 GiB machine).

> **STOP GATE:** Do NOT begin coding, modifying C# files, deploying to `C:\project\tradingflow-site`, or starting the 618-stock job until the operator approves Section 5 design decisions (D1–D5) in the Master Plan and gives an explicit go-ahead.

---

## 0. Frozen Interface Contracts & Handoff Protocol

Before Track 1A (Codex) and Track 1B (Antigravity Carbon High swarm) start editing code, both sides lock the **3 shared C# contracts** below (coordinated via the shared huddle / Master Plan) so Track 1A and Track 1B compile cleanly against each other with zero merge conflicts:

### Contract 1 — `IndicatorFeatureSet` (Owned by Track 1B in `TradingFlow.Engine/Indicators/StrategySubscriptionPlan.cs`)
```csharp
[Flags]
public enum IndicatorFeatureFlags : ulong
{
    None = 0,
    Sma5 = 1UL << 0, Sma10 = 1UL << 1, Sma20 = 1UL << 2, Sma50 = 1UL << 3, Sma150 = 1UL << 4, Sma200 = 1UL << 5,
    Ema5 = 1UL << 6, Ema10 = 1UL << 7, Ema20 = 1UL << 8, Ema21 = 1UL << 9, Ema50 = 1UL << 10, Ema200 = 1UL << 11,
    Rsi14 = 1UL << 12, Rsi2 = 1UL << 13,
    Atr14 = 1UL << 14, Mtr14 = 1UL << 15, MaxTr14 = 1UL << 16, Adx14 = 1UL << 17,
    Obv = 1UL << 18, Macd = 1UL << 19, Bollinger20 = 1UL << 20, Vwap = 1UL << 21,
    DailyRvol = 1UL << 22, FiveMinuteRvol = 1UL << 23,
    All = (1UL << 24) - 1
}

public sealed record IndicatorFeatureSet(
    IndicatorFeatureFlags Flags,
    int RequiredLookbackBars,
    TimeSpan MaxCatalystLookback,
    bool RequiresFiveMinuteSnapshots);
```

### Contract 2 — `BacktestReplayMetrics` (Owned by Track 1A in `TradingFlow.Backtesting/BacktestReplayMetrics.cs`)
```csharp
public sealed class BacktestReplayMetrics
{
    public long SourceFileOpens { get; }
    public long Sha256Passes { get; }
    public long Sha256BytesHashed { get; }
    public long CsvRowsParsed { get; }
    public long ArchiveFilesWritten { get; }
    public long CatalystHashesComputed { get; }
    public long JournalFlushes { get; }
    public long PeakScratchBytes { get; }
    public long? FirstDecisionMs { get; }
    public long? FirstFillMs { get; }
    public IReadOnlyDictionary<string, long> IndicatorUpdatesByFrame { get; }
    public IReadOnlyDictionary<string, long> StageMilliseconds { get; }
    // Thread-safe Interlocked increment/observe helpers + immutable snapshot record for logs/probes.
}
```

### Contract 3 — `ReplayBookSpec` (Owned by Track 1A in `TradingFlow.Backtesting/MultiBookReplayPlan.cs`, implemented in Step 2)
```csharp
public sealed record ReplayBookSpec(
    Guid BookId,
    BacktestRunConfig Run,
    IReadOnlyList<AuthorizedRuntimeStrategy> Strategies,
    IReadOnlyList<string> CohortSymbols,
    PortfolioConfig Portfolio,
    string ResultPath,
    PreparedMarketDataRequestReference? PreparedReference,
    int BatchSessions = 20,
    bool CompactIntradayAudit = false);
```

### Host RAM & Worktree Rules (Mandatory)
- **Worktree isolation for parallel Step 1:** Create a short-lived worktree from `23aad68d6a0e` (`git worktree add ..\trading_flow_wt_1a -b replay-track-1a`). Antigravity Swarm uses `..\trading_flow_wt_1b` on `replay-track-1b`.
- **Single heavyweight build/test rule (`AGENTS.md` + 15.69 GiB RAM):** Never run `dotnet build` or `dotnet test` in both worktrees simultaneously! Coordinate test execution with the Antigravity Carbon High swarm (`"Building/testing Track 1A, hold 1B build"`) with `DOTNET_gcServer=0` so host physical RAM never approaches 90%.
- **Sequential fallback:** If host RAM is already tight (> 80%), skip worktrees and run Track 1A → commit on `main` → Track 1B → commit on `main` → Step 2 on `main`.

---

## 1. Track 1A Instructions (Codex — Exclusive Files, Zero Overlap with Track 1B)

### Exclusive File Ownership (Do NOT edit Track 1B files!)
- `src/TradingFlow.Backtesting/BacktestRunner.Providers.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.QuietIntervals.cs`
- `src/TradingFlow.Backtesting/BacktestWarmupResolver.cs`
- `src/TradingFlow.Backtesting/PreparedMarketDataHandle.cs`
- `src/TradingFlow.Backtesting/PreparedMarketDataService.Replay.cs`
- `src/TradingFlow.Backtesting/BacktestReplayMetrics.cs` *(new)*
- `src/TradingFlow.Backtesting/MultiBookReplayPlan.cs` *(new — contracts only in 1A)*
- `src/TradingFlow.Data/Catalysts/CachedCatalystProvider.cs`
- `src/TradingFlow.Web/Services/GuardedBacktestJobCommand.cs`
- `src/TradingFlow.Web/Services/BacktestJobService.cs`
- `tools/research/SavedPlanChain/*`
- New/updated tests for Track 1A only (do not edit Track 1B test files).

### Concrete Tasks in Track 1A
1. **Close the prepared-Alpaca offline gap (`BacktestRunner.Providers.cs:21-22`, `BacktestRunner.QuietIntervals.cs:22-27`):**
   - Update `UseLocalReplayInputs(run)` so **any** run with `verifiedPreparedReplay || preparedData is not null` uses local-only inputs (never constructing live `AlpacaSipIntervalTradePrintSource`, live news adapters, or live listing providers on prepared Alpaca ORB plans `63064–63066`, including `FPS`'s 5m gap!).
   - Verify `CachedCatalystProvider.OpenReadOnly` (`CachedCatalystProvider.cs:50-90`) never constructs `FinbertHttpSentimentAnalyzer` or VADER rescoring and throws an actionable message (ticker, window, expected path) when missing.
   - Confirm `BacktestWarmupResolver.ResolveAsync` (`BacktestWarmupResolver.cs:100-128`) fails closed with missing calendar date range when `cache_only` or prepared local-only.
2. **Implement `BacktestReplayMetrics` & consolidate 3× startup verification (`PreparedMarketDataHandle.cs:176-214`, `PreparedMarketDataService.Replay.cs:31-40`):**
   - **Measure first:** Capture separate timings for `VerifyPartsAsync` (CSV row parse) vs `GetPreparedEvidenceAsync` + lease-loop SHA-256 hashing on a 24-stock fixture and record numbers in the handoff note.
   - **Consolidate:** Deserialize `snapshot.json` once and SHA-256 hash each leased source/calendar/receipt file **once** while opening its read-only `FileStream` lease in `OpenHandleAsync`, keeping every tamper check and `InvalidDataException` contract intact. Verify `sha256_passes == 1` per leased file.
3. **Add multi-book guarded batch runner & fenced publication (`GuardedBacktestJobCommand.cs`, `BacktestJobService.cs`, `SavedPlanChain`):**
   - Add `--run-backtest-batch <manifest.json> --manifest-sha256 <sha256>` (coexisting cleanly with existing `--run-backtest-job` and `--retry-intent`).
   - Atomically claim all fresh or explicitly retry-authorized jobs in the batch under renewable `DurableJobProcessor` leases (`10s` heartbeat / `30s` lease).
   - Wire a clean seam `IMultiBookBacktestExecutor` (implemented by Step 2's `SharedMultiBookReplayRunner`, with sequential fallback stub during 1A tests) that returns one `BacktestResult` per `BookId`, and publish **1 canonical `BacktestResult`, `ArtifactManifest`, `Jobs` completion, and `research_queue_jobs` outcome per book** fenced by each job's `LeaseToken`.
   - Preserve saved-queue `ResearchQueue.CodeSha256` identity (never substitute CLI host identity; keep CLI `backtest-prepared-replay` restrictions intact). Never reset `AttemptCount`, relabel binaries, or auto-clear `worker-memory.stop.json`.
4. **Track 1A Tests (Risk-Based Verification Tier 2):**
   - Throwing-`HttpMessageHandler` offline tests (with dummy Alpaca/Finviz/FinBERT credentials configured in env!) for BOTH `evidence_catalog` swing AND prepared `alpaca` intraday ORB (`use_cache` and `cache_only`, including missing 5m bar on/after `2025-11-03` like `FPS`, missing news window, missing VIX, missing security master, missing calendar) → assert **0 HTTP calls** and actionable errors.
   - Startup `sha256_passes == 1` test + tampered-file rejection test.
   - Multi-book guarded batch crash/stale-lease fencing tests (`DurableJobLeaseLostException` prevents stale worker publication; duplicate claim refused; sticky stop latch refused; retry preserves `AttemptCount`).
5. **Track 1A Handoff (Ready for Checkpoint 1):**
   - Report changed files, measurement table (before/after `OpenHandleAsync` hash vs parse), and Release test output; merge `replay-track-1a` + `replay-track-1b` into `main` for **Checkpoint 1 (Neon High independent reviews)**.

---

## 2. Step 2 Instructions (Codex — Single-Owner Integration on `main`)

**Prerequisite:** Track 1A and Track 1B are merged to `main` and **Checkpoint 1 (both Neon High reviewers)** is signed off in Section 6 of the Master Plan. Delete temporary worktrees (`replay-track-1a`, `replay-track-1b`). Work directly on `main`.

### Exclusive File Ownership for Step 2
- `src/TradingFlow.Backtesting/BacktestRunner.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.Subscriptions.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.ProjectionGroups.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.Intraday.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.Intraday.Candidates.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.Simulation.cs`
- `src/TradingFlow.Backtesting/BacktestRunner.FineExecution.cs`
- `src/TradingFlow.Backtesting/SharedMultiBookReplayRunner.cs` *(new)*
- `src/TradingFlow.Backtesting/SharedChronologicalMarketStream.cs` *(new)*
- `src/TradingFlow.Backtesting/LiveRunner.Helpers.cs` *(align `StrategySubscriptionPlan` if in scope)*

### Concrete Tasks in Step 2
1. **Wire Track 1A + Track 1B & remove all remaining single-book waste:**
   - `BacktestRunner.cs:293`: pass `NullCandleStore.Instance` when `preparedData is not null || verifiedPreparedReplay`.
   - `BacktestRunner.cs:556-557`: replace `MarketPriceBasis.FromBars(...)` full bar enumeration with O(1) rollup from `marketState.TickerStates[*].BasisByTimeframe`.
   - `BacktestRunner.ProjectionGroups.cs` & `CandlePipelineEngine.DeriveMissingTimeframes`: emit throttled O(1) counter progress (`completedTickers / totalTickers`).
   - `BacktestRunner.Subscriptions.cs:39-46`: **stop subscribing dead `"5m"` `volumeOnlyKeys` snapshots for daily swing strategies** (`IndicatorFeatureSet.RequiresFiveMinuteSnapshots == false`). For ORB `1.2.0`, compute only `5m` RVOL (zero `5m` technicals); for ORB `2.0.0`/`2.1.0`, skip ALL numeric `5m` snapshot generation while **preserving `5m` bar receipt watermarks (`AvailableAtUtc` / `KnownAtUtc`) and `observation` counts** via `ICandleAvailabilitySeries`!
   - `BacktestRunner.Intraday.Candidates.cs:191-206`: eliminate duplicate `OpeningRangeBreakoutEvaluator.Evaluate` call (reuse single evaluation result) and implement approved decision **D3** (compact vs full non-decision-bar journaling, preserving all `5m` coverage/quiet/availability checks and exact `EvaluatedBarCount`!).
   - `BacktestRunner.Simulation.cs:171-182` & `BacktestRunner.FineExecution.cs:255-258`: skip 6-bar exit log trends when `exit_on_log_price_fade == false`.
   - `BacktestRunner.Intraday.cs:149-167`: stream 1m ORB bars directly into `orb-minutes-*.sqlite` (no intermediate `RollingCandleSeriesStore`).
   - `BacktestRunner.cs:787-791`: replace `ExecutionCandleSpool.Write` (`execution-*.db` full duplicate copy) with a direct bounded k-way chronological merge cursor over `RollingCandleSeriesStore` (or `SharedChronologicalMarketStream`).
2. **Build `SharedMultiBookReplayRunner` + `SharedChronologicalMarketStream`:**
   - **Partition compatible books** by `(PreparedSnapshotSha256, ExchangeTimezone, RequiredAdjustmentPolicy, DataFeed, EvaluationCutoffUtc)` — runs **all 10 swing books** in 1 process and **all 15 intraday ORB books** (3 versions × 5 cohorts, preserving `swing-backtest-profile.yaml` for `1.2.0` and `orb-published-recipe-profile.yaml` for `2.0.0`/`2.1.0`, no VIX) in 1 process.
   - **Read once, update once, fan out per close:** Stream verified bars in chronological `BatchSessions` chunks (configurable `{1, 5, 20, 60, full}`), validate upfront `MarketSourceBasis` from part metadata (zero look-ahead), update shared feature calculators keyed by `(Ticker, Timeframe, DataFeed, AdjustmentPolicy, PrefixStartUtc, FeatureSpec, CalendarHash)` once per close, and fan out to subscribed books. Never share recursive IIR state (`EMA`/`ATR`/`RSI`/`ADX`) across different `PrefixStartUtc` dates.
   - **Preserve all 5 batch-boundary state categories** from Section 2.4 of the Master Plan and release old bars/snapshots/catalysts/closed-day buffers at each batch boundary.
   - **Enforce strict per-book isolation:** Isolated cash, positions, working orders, fills, slippage/fees/borrow, risk limits, `SampledBacktestAccountLoss`, `RegimeCalendar`, `stoppingBatches`/`unavailableFrom` failure state, journals, monthly ledger, `BacktestResult`, and `ArtifactManifest`. Never run pooled `BuildUnifiedPortfolioResult` across independent books.
3. **Run Benchmarks & Acceptance Suite (Section 4 of Master Plan):**
   - Benchmark single-process 10-book streaming (disk `_indicator-projections` OFF) vs sequential 10-book replay (disk cache ON vs OFF) before deciding D4 retirement.
   - Run all 13-variant end-to-end parity tests (including all **10 swing variants** end-to-end against `60f5f0f` under the same absolute root!), `BatchSessions ∈ {1, 5, 20, 60, full}` invariance, `SIVE`/`FPS`/half-day/late-listing/delayed-receipt/both-news-clocks/Rule-201/borrow, history linearity (`50 → 600`), and the **618-stock × 300+ fine-session × 10-book** guarded dry run under `ResearchWorkerGuard` (`<= 3,000,000,000` bytes / `<= 90%` host RAM).
4. **Update Section 6 Delivery Ledger & Hand Off to Checkpoint 2 (Neon High Reviewers):**
   - Record every changed file, command, test result, TRX/log receipt path, and benchmark number in `docs/design-review/2026-12-03-offline-replay-plan.md`.
   - **STOP before Release deployment or launching the 618-stock job** — wait for both Neon High reviewers and explicit operator approval.
