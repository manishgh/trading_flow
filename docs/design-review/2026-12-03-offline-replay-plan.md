# Offline Replay Consolidated Review & Bulk Coding Plan (For Sol)

**Purpose:** Actionable, consolidated implementation and verification plan to read verified historical inputs once where possible, update only required shared market features at each completed close, simulate independently funded books without changing trades, and recover interrupted runs safely.

**Hard constraints (non-negotiable):**
- **Leave the 618-stock job stopped** throughout implementation, verification, and independent review.
- **Zero trade drift:** Every optimization must preserve exact signal timestamps, rejections, order sequences, fills, quantities, prices, slippage, commissions, SEC/FINRA fees, short-borrow fees, monthly per-book equity (New York source-session dates, month-opening equity, explicit realized vs marked-to-market labels), and final equity.
- **No core data deletion:** Preserve all original candles, news, provider receipts, `tradingflow.db`, `appsettings.local.json`, published results, and unreviewed economic workspaces (see `docs/backtesting-research-retention.md`).
- **Keep one decision brain:** Backtest, paper, and future live share `SignalGenerator`, evaluator, risk, portfolio, and `StrategySubscriptionPlan` contracts in `TradingFlow.Engine`.
- **Distinguish planned design from delivered work:** The **Implementation and Evidence Record** at the bottom of this file is authoritative for delivery status.

---

## 0. Current Working-Tree Baseline (Already Coded — Do Not Re-Implement)

Before writing new code, note that **Wave 0** is already present in the current working tree (uncommitted on top of `60f5f0f`). Build on top of it, verify it, and close its remaining gaps rather than duplicating it:

1. **Duplicate `LocalFileCandleStore` skip for prepared runs (done, partial):**
   - `src/TradingFlow.Backtesting/BacktestRunner.cs` (`PrepareMarketAsync`, lines 489–519) passes `PersistCandleArchive: !verifiedCandles` and `UseDeterministicProgress: verifiedCandles`.
   - `src/TradingFlow.Engine/Pipeline/CandlePipelineEngine.cs` (lines 494–500, 571–595) skips `LocalFileCandleStore.UpsertBarsAsync` when `!PersistCandleArchive` and emits deterministic power-of-two `Read N candle event(s)` + timeframe preparation progress.
   - *Still open:* `BacktestRunner.CreateWorkspace` still instantiates `LocalFileCandleStore`; `PrepareProjectionGroupsAsync` and `DeriveMissingTimeframes` still emit zero progress events.
2. **Offline local-only adapters (done for `verifiedPreparedReplay` & `evidence_catalog`, GAP on prepared Alpaca):**
   - `BacktestRunner.Providers.cs` (`UseLocalReplayInputs`, `OpenFrozenCatalog`, `CachedCatalystProvider.OpenReadOnly`), `BacktestRunner.QuietIntervals.cs` (`AlpacaSipIntervalTradePrintSource.OpenReadOnly`), `BacktestRunner.Regime.cs` (`OpenFrozenCatalog`), and `PreparedMarketDataService.Plan.cs` (`BuildQueries(request, committed: true)` → `DescribePreparedMarket`).
   - **CRITICAL GAP STILL OPEN:** `UseLocalReplayInputs(run)` (`BacktestRunner.Providers.cs:21-22`) checks `verifiedPreparedReplay || (preparedData is not null && run.Provider == "evidence_catalog")`. For **prepared Alpaca runs** (such as October ORB plans `63064`, `63065`, `63066` running through `BacktestRunner.EnsurePreparedDataAsync` with `verifiedPreparedReplay == false`), `UseLocalReplayInputs(run)` returns **`false`**, so `CreateIntervalTradePrintSource` still constructs a live `AlpacaSipIntervalTradePrintSource` with an HTTP client (e.g., on `FPS`'s 5m gap), and `CreateNewsProvider` / `LoadListingExchangesAsync` still bypass read-only local mode.
3. **Ranked-screen projection cache & O(1) source lookup (done):**
   - `CandlePipelineEngine.cs:467-483` propagates per-stock `sourceStart` via `IMarketDataRequestBoundsProvider` (`ResearchScreenDataWindows.PerStockStartProvider`).
   - `PreparedMarketDataHandle.cs:40-61` indexes sources via `CreateProjectionSourceLookup`; `BacktestRunner.ProjectionIdentity.cs:34-43` removed the `RankedMembership` cache bypass.
   - *Still open:* `OpenHandleAsync` still hashes/scans files 3×; `PrepareProjectionGroupsAsync` still computes dead `5m` snapshots and double-hashes/copies SQLite spools.
4. **Explicit guarded retry authorization & expired-lease checks (done, needs multi-book & chain integration):**
   - `GuardedBacktestRetryAuthorization`, `GuardedBacktestRetryChecks`, `GuardedBacktestJobCommand` (`--retry-intent` / `--retry-intent-sha256`), `GuardedChainWorker.RequirePriorEvidence`, `PreparedMarketDataEventBindingStore.PinSelectionForRetryAsync`, `DurableJobProcessor.ProcessSelectedBacktestRetryAsync`, and `TradingFlow.SavedPlanChain retry <chain.json> <authorization.json>`.

---

## 1. Frozen Scope & Parity Contracts (All 13 Strategy Variants, 25 Funded Books)

| Population | Exact Inputs, Profiles & Parity Invariants |
| :--- | :--- |
| **10 swing books over 618 stocks** (`swing-research-screen-profile.yaml`, `daily-rth5m-nextslice-ioc-v1`, $100k, 0.5% risk, 20% notional, 10 concurrent, $1/$1 fixed fees, 5% participation, SEC/FINRA fees, cutoff `2026-10-31T04:00:00Z`) | Preserve exact rules for: **Bollinger Squeeze Breakout `1.0.0`** *(omits YAML `ADR%`/`ADV` floor — do NOT inject one!)*, **Bollinger Squeeze Breakdown `1.0.0`**, **EMA21 Trend Pullback `1.0.0` & `1.1.0`**, **EMA21 Rejection Short `1.0.0` & `1.1.0`**, **News ORB Swing `1.0.0`**, **News ORB Breakdown `1.0.0`**, **Parabolic Exhaustion Short `1.0.0`**, **Rubber Band Reclaim `1.0.0`**. Retain per-ticker `ResearchScreenDataWindows.Starts` prefix, 400-calendar-day source request, 260-daily-bar eligibility gate, and `AllowLateWarmup` late-listed eligibility. Keep **Wilder `ATR(14)`** active for `1.1.0` entry signals (`0.5×ATR` zone & `SignalGenerator.cs:36`) while using `MTR(14)` only for stops/targets. Keep **daily `RelativeVolume`** active on all 10 books for `DynamicSlippageModel` (even Parabolic & Rubber Band which have no RVOL entry gate). Keep SPY/QQQ 50-SMA + 20d slope, FRED `VIXCLS` sizing/gating, SEC Rule 201 (bar-D low + D+1 open gap), 1.0% short borrow APR, and both news clock rules (News ORB `+5m` conservative delay + FinBERT veto `<= -0.15`/`>= +0.15` vs Rubber Band observed-receipt `DecisionKnownAtUtc` 48h presence veto). |
| **3 intraday ORB variants × 5 cohorts = 15 separately funded books** (plans `63064`, `63065`, `63066`, $10k, 1% risk, 25-symbol retrospective Oct wishlist excl. `SOXL`, seed `20261109`, cutoff `2026-11-01T04:00:00Z`, **no VIX**) | Preserve **15 separately funded results** (never group by strategy name alone; retain cohort symbols including `SIVE` with 0 bars and `FPS` with a 5m gap). **`1.2.0`** uses `swing-backtest-profile.yaml` (25% cap, 4 concurrent, $1/$1 fees, `NextBarMarket` earliest `09:50 NY`, 15m range, 20-session median opening RVOL `> 1.0`, breakout-candle stop, 3R + continuation protection, 2 filled parents + inside-range rearm, `15:55` deadline). **`2.0.0`** & **`2.1.0`** use `orb-published-recipe-profile.yaml` (100% cap, 20 concurrent, 4× gross cap, $0.0035/share commission, 5m range `09:35 NY` only, 14-session mean opening RVOL `>= 1.0`, `StopMarket` at range, 15-session synthesized 14-day simple-mean ATR `0.1×` stop, no target, 1 fill/day; `2.0.0` stop from trigger + `15:55` deadline; `2.1.0` `stop_from_fill: true` + `exit_at_session_close: true` until `16:00` using official `1d` close). |

**Existing semantic quirks to FREEZE unchanged during this refactor (do not silently "fix" without a separate version bump):**
- Half-day post-`13:00 NY` RVOL returns `null` for 20 trading days (`MinimumValidSamples = 20` on `Regular` cohort).
- `DailyOpeningRangeSummary.Compute` (`DailyOpeningRangeSummary.cs:184-213`) skips incomplete prior sessions past `D-20` (unlike `IncrementalVolumeEvidenceState` / `OpeningRangeBreakoutEvaluator`).
- `CandlePipelineEngine.cs:507-510` stamps `CoverageVerifiedThroughUtc = request.End` on sparse providers when `CoverageVerifiedThroughUtc` is null.
- `IndicatorSnapshot.RelativeVolume` is **cumulative regular-session volume through the bar** (`09:30..barEnd`); single-bar slot volume is `SlotRelativeVolume` (`min_volume_spike_source: slot_bar`). Both remain available at every subscribed 5m close.

---

## 2. Merged Bulk Implementation Packages (For Sol)

Work is merged into **4 bulk coding packages (WP-1 through WP-4)** plus **WP-5 (Verification & Launch Gate)**. Complete and independently review each package before advancing.

---

### Bulk Package 1 (WP-1): Complete Offline Isolation, Stage Telemetry, and Startup Deduplication
*Goal: Guarantee zero external HTTP calls on every offline/prepared path (including prepared Alpaca ORB), measure every stage separately, consolidate redundant startup I/O, and provide O(1) counter progress everywhere.*

#### 1.1 Code changes
- **Close remaining offline-network holes:**
  - `src/TradingFlow.Backtesting/BacktestRunner.Providers.cs` (`UseLocalReplayInputs`): return `true` whenever `verifiedPreparedReplay || preparedData is not null || run.CachePolicy.Equals("cache_only", StringComparison.OrdinalIgnoreCase)` (ensure prepared **Alpaca** intraday runs `63064–63066` also use `AlpacaSipIntervalTradePrintSource.OpenReadOnly` in `BacktestRunner.QuietIntervals.cs:22`, `CachedCatalystProvider.OpenReadOnly` in `BacktestRunner.Providers.cs:34`, and local-only listing resolution in `BacktestRunner.Regime.cs:175`).
  - `src/TradingFlow.Backtesting/BacktestWarmupResolver.cs` (`ResolveAsync`, lines 100–109): honor `run.CachePolicy` instead of hard-coding `"use_cache"`; when offline/cache-only and calendar dates are missing, throw an actionable `InvalidDataException` naming the missing date range rather than calling Alpaca `/v2/calendar`.
  - `src/TradingFlow.Data/Catalysts/CachedCatalystProvider.cs` (`OpenReadOnly` / `StreamWindowAsync`): verify it never constructs `AlpacaNewsProvider`, `FinvizNewsProvider`, `FinbertHttpSentimentAnalyzer`, or VADER rescoring; an absent or unverified assessment window throws an actionable error naming ticker, window, and expected path. Do not rescore historical articles with a different model.
  - `src/TradingFlow.Backtesting/BacktestRunner.cs` (`CreateWorkspace`, line 293): inject `NullCandleStore.Instance` when `preparedData is not null || verifiedPreparedReplay` (preserving `LocalFileCandleStore` for live/paper and non-prepared runs).
- **Stage timing & O(1) counters (`BacktestReplayMetrics`):**
  - Add a lightweight internal counter struct/class recorded in structured logs and optional probe summary: `source_file_opens`, `sha256_passes`, `sha256_bytes_hashed`, `csv_rows_parsed`, `archive_files_written`, `indicator_updates_by_frame`, `catalyst_hashes_computed`, `journal_flushes`, `peak_scratch_bytes`, plus millisecond timings for `open_handle`, `csv_parse`, `pipeline_ingest`, `derive_timeframes`, `indicator_projections`, `candidate_eval`, `execution_spool`, `portfolio_replay`, `validation_and_audits`, `first_decision_ms`, and `first_fill_ms`.
- **Measure first, then consolidate startup verification & redundant scans:**
  - Measure `VerifyPartsAsync` (CSV row parse) vs `GetPreparedEvidenceAsync` + lease-loop SHA-256 hashing separately on a 24-symbol and 100-symbol prepared fixture.
  - Consolidate `PreparedMarketDataHandle.OpenHandleAsync` (`PreparedMarketDataHandle.cs:176-214`) and `PreparedMarketDataService.Replay.cs`: deserialize `snapshot.json` once and SHA-256 hash each leased source/calendar/receipt file **once** while opening its read-only `FileStream` lease (retain exact tamper checks and error semantics; verify `sha256_passes == 1` per file).
  - Replace `MarketPriceBasis.FromBars(...)` full bar enumeration (`BacktestRunner.cs:556-557`) with O(1) aggregation over `marketState.TickerStates[*].BasisByTimeframe` (already computed during ingestion).
- **O(1) counter progress everywhere:**
  - Emit throttled `Interlocked` progress in `BacktestRunner.ProjectionGroups.cs` (`completedTickers / totalTickers`) and `CandlePipelineEngine.DeriveMissingTimeframes` so progress never goes silent between `Read N candle event(s)` and candidate evaluation.

#### 1.2 WP-1 verification
- Offline isolation tests with **configured credentials + throwing `HttpMessageHandler`** on both `evidence_catalog` swing runs AND prepared `alpaca` intraday runs (`63064–63066` shape, including a missing 5m bar on/after `2025-11-03` like `FPS`, missing news window, missing VIX, missing listing, missing calendar): assert **0 outbound HTTP attempts**, actionable failure reasons, and `archive_files_written == 0`.
- Startup verification counter test: assert `sha256_passes == 1` per leased file and identical `PreparedMarketDataSummary` / `VerifiedFiles`.

---

### Bulk Package 2 (WP-2): Demand-Driven Features, Bounded Lookback/Catalyst Slicing, Journal & Post-Run Streaming Fixes
*Goal: Eliminate all single-book dead compute, $O(N^2)$ prefix/catalyst copies, `BacktestCandidateJournal` write-through handle churn, double ORB evaluation, and full-history post-run RAM allocations — while keeping trades AND audit identity bit-identical.*

#### 2.1 Code changes
- **Demand-driven indicator subscription (`StrategySubscriptionPlan` + `CandleCloseIndicators` + `BacktestRunner.Subscriptions.cs`):**
  - Add an immutable `IndicatorFeatureSet` bitmask / descriptor to `StrategySubscription` (resolved declaratively from `StrategyDefinition`, with zero hard-coded strategy-name branches):
    - Flags: `Sma5/10/20/50/150/200`, `Ema5/10/20/21/50/200`, `Rsi14`, `Rsi2`, `Atr14`, `Mtr14`, `Adx14`, `Obv`, `Macd`, `Bollinger20`, `Vwap`, `DailyRvol`, `FiveMinuteRvol`, plus `RequiredLookbackBars` and `MaxCatalystLookback`.
    - **Mandatory rules in resolver:**
      - Always include `Atr14` when `SignalGenerator` is used (required by `SignalGenerator.cs:36` and `1.1.0` EMA21 pullback/rejection entry bands!).
      - Always include `DailyRvol` on swing strategies because `DynamicSlippageModel` consumes `snapshots[stopContextIndex].RelativeVolume`!
      - Never subscribe `"5m"` `volumeOnlyKeys` in `BacktestRunner.Subscriptions.cs:39-46` unless a consumer actually reads `5m` `IndicatorSnapshot` RVOL (**eliminates millions of dead `5m` snapshots on all 10 swing books**).
      - For **ORB `1.2.0`**: request `5m` `FiveMinuteRvol` only (skip all 25+ unused `5m` technical indicators).
      - For **ORB `2.0.0` & `2.1.0`**: request **no numeric `5m` indicators and no `5m` RVOL snapshots** (`EvaluatePublishedRecipe` reads none), **while preserving `5m` bar receipt watermarks (`KnownAtUtc` / monotonic `AvailableAtUtc`), `observation` count, and bar ordering** via `ICandleAvailabilitySeries`!
    - Fix two concrete metadata defects cleanly:
      - `StrategyResearchSettings.cs:32`: require `orb.AtrSessions + 1` (15, not 14) for `MinimumSessions`.
      - `StrategySubscriptionPlan.cs:65`: read `DerivedIndicatorProfileVersion` from the strategy's admission profile rather than hard-coding `"1.0.0"` (keep backward-compatible key migration/tests).
  - In `CandleCloseIndicators` (`CandleCloseIndicators.cs`), skip updating/allocating disabled indicator accumulators while guaranteeing bit-identical outputs for every enabled indicator (still verified against `IndicatorEngine` batch reference).
  - In `SignalGenerator.CreateTradeSignal` (`SignalGenerator.cs:18-351`) and daily exit loops (`BacktestRunner.Simulation.cs:171-182`, `BacktestRunner.FineExecution.cs:255-258`): gate unused heavy scans (252-bar 52-week context, 50-bar volume mean, 12-bar price/volume OLS log trends, `PreviousRegularClose` full prefix scan, VolumeSMA/ADX/OBV trends, 6-bar exit log trends) so they execute only when enabled by strategy rules (confirming no audit/diagnostic field expects them when disabled).
- **Eliminate $O(N^2)$ prefix copies & catalyst re-hashing while preserving audit identity (Astra review requirement):**
  - Update `StrategyDecisionRequestAssembler.Create` (`StrategyDecisionRequestAssembler.cs:30-416`):
    - Accept `int? totalCompletedBarCount` (or an indexed view with `TotalCompletedCount` + bounded lookback window length `K = max(requiredRuleLookback, warmupWindow)`).
    - **Audit identity contract:** Keep `StrategyMarketStateEvidence.CompletedBarsByTimeframe[tf]` equal to the **true full completed count** (`i + 1`, never truncated to `K`) and keep `lastBar`/`lastSnapshot` identical, so `StrategyMarketStateEvidence.Hash` and `CandidateRecord` audit identities remain **100% byte-identical** to full-prefix runs! Copy only the last `K` bars/snapshots needed by `SignalGenerator`/`DailyOpeningRangeSummary` (e.g., ≤ 80 daily bars + ≤ 22 sessions of 5m bars for News ORB instead of `0..23,400` 5m bars on every daily close!).
    - Keep an explicit full-prefix mode (`UseReferenceExecutionInputs`) for direct parity testing.
  - **Catalyst windowing & pre-hashing:**
    - In `BacktestCatalystHistory` / `StrategyDecisionRequestAssembler.cs:195-197`: query only catalysts inside `[asOfUtc - maxCatalystWindow, asOfUtc]` (respecting both `+5m` conservative delay and observed-receipt `DecisionKnownAtUtc`, plus 3-day `HistoricalCatalystView` window) and memoize `StrategyCatalystSnapshot` (its 3 SHA-256 hashes) once per article instead of re-hashing the entire SQLite catalyst table on every decision bar.
    - Remove unnecessary `MaxDegreeOfParallelism = 1` serialization (`BacktestRunner.cs:1226`) where thread-safe read-only catalyst views permit parallel preparation.
- **Eliminate intraday double evaluation, 78×/day audit churn, and `BacktestCandidateJournal` write-through bottleneck:**
  - `BacktestRunner.Intraday.Candidates.cs:117-206`:
    - Eliminate the duplicate `OpeningRangeBreakoutEvaluator.Evaluate` call (line 157 vs line 177 inside `orchestrator.EvaluateAsync`).
    - For ORB `2.0.0`/`2.1.0`, preserve full-day `5m` coverage/availability/quiet checks in O(1) without allocating `completed`/`completedSnapshots` arrays or committing non-entry `BacktestCandidateJournal` rows on bars `index != 0` unless an explicit full-bar audit flag is enabled (`CompactIntradayAudit` default for research runs; full per-bar audit opt-in & tested separately so both modes are verified!). Preserve exact `EvaluatedBarCount`, `observation` count, `unavailableFrom`, and receipt watermarks.
  - `BacktestCandidateJournal.cs:46-51`:
    - Replace `Tickers × Strategies` simultaneously open `FileOptions.WriteThrough` `FileStream`s + per-bar SQLite open/close with **buffered per-book journal writers** (flushed per batch and atomically flushed/closed at book completion; exact same NDJSON/SQLite schema so `CandidateAuditReader` and `BacktestArtifactProjector` require zero format changes).
- **Eliminate full-history post-run RAM spikes & double-spool copies:**
  - `BacktestValidator.cs:109-150` (`BuildDataQuality`): replace `.GroupBy(x => (x.Ticker, x.Timeframe, x.Timestamp))` + 3 extra enumerations with a **single streaming pass** exploiting sorted per-series order (tracks previous timestamp per `(ticker, tf)`, counts duplicates, invalid OHLC, negative/zero volume in O(1) memory — works for `IntradayMarketSeriesView`, `RollingCandleSeriesStore`, `ExecutionCandleSpool`, and arrays alike!).
  - `BacktestRunner.Diagnostics.cs:19-115` (`BuildMissedMoveAudits`): stream one `(ticker, timeframe)` series at a time using a bounded sliding lookahead buffer of size `lookaheadBars + 1` (≤ 241 bars) and a bounded top-100 heap — eliminating full-history `.GroupBy(...).OrderBy(...).ToArray()`.
  - `BacktestRunner.Intraday.cs:149-167` (`LoadMemberMinuteBarsAsync`): stream 1-minute bars directly into `orb-minutes-*.sqlite` without staging through `RollingCandleSeriesStore` first.
  - Evaluate and eliminate `ExecutionCandleSpool.Write` (`BacktestRunner.cs:787-791`) by feeding `ChronologicalBacktestExecutionCoordinator` directly from a bounded k-way chronological merge cursor over `RollingCandleSeriesStore` (removing the full-history second SQLite copy `execution-*.db`).

#### 2.2 WP-2 verification
- Run positive-trade & negative-control parity tests for **all 13 variants** (`UseReferenceExecutionInputs = true` vs optimized WP-2): assert **100% identical** signals, rejections, orders, fills, prices, quantities, fees, borrow, monthly equity, final equity, AND identical `StrategyMarketStateEvidence.Hash` in full-audit mode + explicit compact-audit contract test.
- Measure 300 vs 600 fine-session scaling on 1 stock with news + 2-stock intraday ORB: confirm the quadratic `4.2×` runtime blow-up becomes linear (`<= 2.2×`) and intraday 2-stock 60-session runtime/scratch drops by `>= 10×`.

---

### Bulk Package 3 (WP-3): Single-Process Multi-Book Shared Chronological Replay
*Goal: Run compatible independently funded books (all 10 swing books over 618 stocks; all 15 intraday ORB books across 3 versions × 5 cohorts) in ONE process reading each verified source bar once in bounded chronological batches, updating each distinct indicator once per close, and maintaining strict per-book isolation.*

#### 3.1 Architecture & contracts
- **New coordinator & contracts (`src/TradingFlow.Backtesting/SharedMultiBookReplayRunner.cs` + `MultiBookReplayPlan.cs`):**
  - `ReplayBookSpec`: `(Guid BookId, BacktestRunConfig Run, AuthorizedRuntimeStrategy[] Strategies, IReadOnlyList<string> CohortSymbols, PortfolioConfig Portfolio, string ResultPath, PreparedMarketDataRequestReference? PreparedReference)`. Preserves each book's exact cohort, cost schedule (`swing-backtest-profile.yaml` vs `orb-published-recipe-profile.yaml`), starting balance, risk caps, and result/artifact paths.
  - `SharedReplayCompatibility`: partitions books into compatible single-process groups by `(PreparedSnapshotSha256, ExchangeTimezone, RequiredAdjustmentPolicy, DataFeed, EvaluationCutoffUtc)`.
    - All **10 swing books** execute in **1 shared replay session**.
    - All **15 intraday ORB books** execute in **1 shared replay session** (relaxing `ValidateIntradayRun`'s `strategies.Count != 1` check at the multi-book coordinator boundary while enforcing each individual book's own 1-strategy intraday rules!).
  - **Strict per-book failure isolation:** Each book owns its own `stoppingBatches`, `unavailableFrom`, `BookPortfolioState`, `ExecutionEventJournal`, `BacktestCandidateJournal`, and `BacktestResult`. A failure in one book (e.g., `FPS` 5m gap in one cohort, or missing news in News ORB) suppresses economic claims **only for that book**, never for sibling books.
  - **No unified pooled portfolio:** Skip `BuildUnifiedPortfolioResult` pooling and `BuildStrategyResults` re-replays across independent books; each book emits its own independent `BacktestResult`, monthly ledger, and `ArtifactManifest`.
- **Chronological batched streaming (`SharedChronologicalMarketStream`):**
  - Parameterized by `BatchSessions` (e.g., default `20` sessions; tested across `{1, 5, 20, 60, full}`).
  - Streams each `(ticker, timeframe)` from the leased `PreparedMarketDataHandle` **once** across all books subscribing to that symbol, respecting per-ticker `ResearchScreenDataWindows.Starts` prefixes.
  - **Upfront `MarketSourceBasis` verification (no look-ahead):** Validates uniform `DataFeed` and `AdjustmentPolicy` from `PreparedMarketDataVersion` metadata before batch 1 starts, plus per-bar assertion during streaming (eliminates the whole-series pre-scan trap).
  - **Shared feature registry keyed by `(Ticker, Timeframe, DataFeed, AdjustmentPolicy, PrefixStartUtc, FeatureSpec, CalendarHash)`:**
    - Computes `1d` `EMA(21)`, `SMA(50)` + 20d slope, `BB(20,2)` + 60d width ring, `ATR(14)`, `MTR(14)`, `RSI(2)`, `DailyRvol`, `DailyOpeningRangeSummary(30m)`, and `SPY`/`QQQ`/`VIX` **once** across all 10 swing books; streams `5m` RTH execution slices **once** chronologically to all 10 books' open positions.
    - Computes `5m` `14-session mean 09:30 RVOL` + `15-session synthesized 14d ATR` **once** across ORB `2.0.0` & `2.1.0`; computes `20-session median 15m RVOL` **once** for ORB `1.2.0`; loads `1d` official closes **once** for `2.1.0`.
    - **Prefix-start safety invariant:** Never share recursive IIR state (`EMA`, Wilder `ATR`/`RSI`/`ADX`) between two books whose ticker starts at different `PrefixStartUtc` dates.
- **Complete batch-boundary state preserved continuously across every batch (batch-size invariance checklist):**
  1. Incremental indicator states (`EMA`, `MACD`, Wilder `RSI`, Wilder `ATR`/`ADX`, `CloseWindow` ring, 14-bar exact `decimal` TR ring, `prior` bar, `OBV`, session `VWAP`, monotonic `AvailableAtUtc` carry);
  2. `IncrementalVolumeEvidenceState` 20-session rolling `SessionVolumeState` map + `activeTradeDate` + `priorTradingSessions`;
  3. Bounded per-ticker OHLCV/snapshot lookback ring (max lookback across subscribed books + 21 sessions of 5m opening bars + rolling 48h/18h catalyst window);
  4. Intraday ORB baseline windows (20/15 prior opening sessions, 15 synthesized daily bars, prior full session 5m bars, confirmed quiet intervals) + per-book `IntradayPortfolioExecution.Book` state (`live` intents, `filledParents`, `resolved`, `rangeReturns`, `rearmEvidence`, `ContinuationProtectionState`, `triggerBudget`);
  5. Per-book swing execution state (`cash`, `realizedEquity`, open positions, `ExecutionTracker`, `NextRequiredSlice`, `eligibleBarsHeld`, `highestHigh`/`lowestLow`, stop/target versions, SEC Rule 201 `Close_D`, short borrow entry date & accrual, `SampledBacktestAccountLoss` latches, `RegimeCalendar`).
- **Benchmark before retiring `VerifiedIndicatorProjectionCache` (`_indicator-projections/`):**
  - Keep persistent disk indicator caching toggleable during WP-3 benchmarking. Measure single-process 10-book streaming (cache OFF) vs sequential 10-job replay (cache ON vs OFF). Only retire disk indicator persistence after measurements prove single-process streaming is strictly faster with lower scratch I/O and identical trade digests.
- **Shared decision-brain check:** Wire `LiveRunner` (`src/TradingFlow.Backtesting/LiveRunner.Helpers.cs`) to consume the same `StrategySubscriptionPlan` (or explicitly verify parity tests between `BacktestRunner` and `LiveRunner` feature resolution) and remove dead `news.veto.ttl_minutes` / `news.veto.negative_threshold` profile fields if unused after confirming no tests depend on them.

#### 3.2 WP-3 verification
- Multi-book parity test: run `10` swing books individually (reference) vs all `10` in one `SharedReplaySession`, AND run `15` ORB books individually vs all `15` in one `SharedReplaySession` across batch sizes `{1, 5, 20, 60, full}` — assert **zero difference** in every book's signals, rejections, orders, fills, fees, borrow, monthly equity, final equity, and SHA-256 digests.
- Failure-isolation test: inject a missing 5m gap (`FPS`-like) or missing news in 1 book inside a multi-book run and assert sibling books still publish `EconomicResultsComplete = true` with identical trades.

---

### Bulk Package 4 (WP-4): Recovery, Multi-Book Durable Queue Wiring & Release Readiness
*Goal: Connect single-process multi-book execution to the durable queue, `SavedPlanChain`, and `ResearchWorkerGuard` without violating code-identity governance, lease fencing, or interrupted-attempt retention.*

#### 4.1 Code changes
- **Multi-book guarded worker entry (`TradingFlow.Web/Services/GuardedBacktestJobCommand.cs`, `BacktestJobService.cs`, `SavedPlanChain`):**
  - Support a reviewed multi-book invocation (`--run-backtest-batch <manifest.json> --manifest-sha256 <sha256>`) inside `ResearchWorkerGuard` (`3,000,000,000` bytes private/resident, `90%` host RAM):
    - Atomically acquires renewable leases (`10s` heartbeat / `30s` lease via `DurableJobProcessor`) for every fresh or explicitly retry-authorized job in the batch.
    - Runs ONE `SharedMultiBookReplayRunner` session and publishes **one canonical `BacktestResult`, `ArtifactManifest`, `Jobs` completion, and `research_queue_jobs` outcome per book**, fenced by each job's `LeaseToken` (a stale worker that lost its lease cannot publish!).
    - Preserves single-job `--run-backtest-job` and `--retry-intent` paths unchanged for individual retries and backward compatibility.
- **Code-identity & recovery governance (Astra review requirements):**
  - Use the **saved-queue executable identity and hash algorithm** (`ResearchQueue.CodeSha256` / installed assembly aggregate), never the CLI replay host identity (`ResearchBacktestCommand.Replay.cs:70`).
  - Keep CLI `backtest-prepared-replay`'s existing restrictions (refuses news and intraday policies) until every supplementary input (news assessments, security master, frozen VIX, quiet-interval trade archives) is cryptographically bound into its preview/request contract.
  - **Interrupted first 618-stock book recovery policy (do NOT execute during coding):**
    - Never reset `AttemptCount`, never relabel a new binary as the old `CodeSha256`, and never auto-clear `worker-memory.stop.json`.
    - Retain the prior attempt's `status.jsonl`, stop latch, input hashes, and economic workspace pending per-workspace quant cleanup approval (`docs/backtesting-research-retention.md`).
    - When ready after review, either (a) retry on the same binary via `SavedPlanChain retry <chain.json> <authorization.json>`, or (b) admit a reviewed replacement / migrated saved-plan chain bound to the new Release build's `CodeSha256` and exact original prepared snapshot and cutoffs (`2026-10-31T04:00:00Z` swing, `2026-11-01T04:00:00Z` ORB).
- **Release build & local site installation (15 Nov 2026 policy — after independent reviews pass):**
  - Check bound paper account has zero positions/open orders and durable queue is idle; preserve prior `C:\project\tradingflow-site` binaries, `appsettings.local.json`, `tradingflow.db`, and cached candles; compile Release, install to `C:\project\tradingflow-site`, verify live site health and assembly digests. Keep the 618-stock job stopped.

#### 4.2 WP-4 verification
- Guarded recovery & fencing tests: simulate worker crash (expired lease), stale worker attempting late publication (must fail closed with `DurableJobLeaseLostException`), duplicate claim attempt (must fail), sticky `worker-memory.stop.json` latch (must refuse auto-restart), and explicit authorized retry publishing exactly 1 result per book with `AttemptCount` preserved.

---

## 3. Comprehensive Verification Matrix & 618-Stock Go/No-Go Gate (WP-5)

All checks run under **identical frozen prepared snapshots, exchange calendars, VIX/news inputs, strategy YAMLs, and saved cost profiles**, enforced by `TradingFlow.ResearchWorkerGuard` (**`3,000,000,000` bytes private**, **`3,000,000,000` bytes resident**, **`90%` host physical RAM**).

### 3.1 Parity Fixture Coverage (Every Case Required Before Launch)
1. **All 13 variants** with non-zero positive trades AND negative controls (rejections).
2. **Half-day session (`09:30–13:00 NY`):** verify `10:05 NY` normal RVOL, post-`13:00 NY` 20-session afternoon RVOL null, and `12:55`/`13:00 NY` ORB deadlines.
3. **Absent & delayed-receipt bars (`KnownAtUtc > barEnd`):** verify receipt watermark propagation even on variants with numeric technicals disabled (ORB `2.0.0`/`2.1.0`), and verify missing observations stay absent.
4. **Late-listed stock:** verify `AllowLateWarmup == true` eligibility date and `AllowLateWarmup == false` per-book failure isolation.
5. **Both news clock contracts:** `News ORB Swing/Breakdown` (`+5m` conservative delay + FinBERT negative/positive vetoes) vs `Rubber Band Reclaim` (observed-receipt `DecisionKnownAtUtc` 48h presence veto).
6. **Short execution rules:** SEC Rule 201 (both bar-D low check and D+1 opening-gap check) + multi-day `1.0%` APR short-borrow accrual.
7. **Version diffs:** `EMA21 1.0.0 vs 1.1.0` (`ATR14` entry + `MTR14` stop/target); `ORB 1.2.0 vs 2.0.0 vs 2.1.0` (`swing-backtest-profile.yaml` vs `orb-published-recipe-profile.yaml`, stop-from-trigger vs stop-from-fill, `15:55` vs official `1d` close, 1m entry-bar stop ordering).
8. **Real October ORB cohort edge cases:** `SIVE`-like 0-bar symbol and `FPS`-like 5m gap symbol (verifying offline `OpenReadOnly`, 0 HTTP calls, and cohort isolation).
9. **Exact fields asserted equal across reference vs optimized AND across `BatchSessions ∈ {1, 5, 20, 60, full}` and `Books ∈ {1, 5, 10}` / `{1, 3, 15}`:**
   - Signal timestamps & rejection counts, order sequence, fills, prices, quantities, slippage, fixed & per-share commissions, SEC/FINRA fees, borrow fees, open/closed positions, **monthly per-book equity & returns** (NY session dates, month-opening equity, realized vs MTM labels), final equity, and trade/fill SHA-256 digests.

### 3.2 Scaling & Telemetry Proof Matrix (Under `ResearchWorkerGuard`)

| Dimension | Ladder | Required Pass Criterion |
| :--- | :--- | :--- |
| **Stage breakdown & cache benchmark** | 24 & 100 stocks, 10 swing books (streaming cache OFF vs sequential cache ON/OFF) | Log all `BacktestReplayMetrics` counters (`source_file_opens`, `sha256_passes == 1`, `csv_rows_parsed` 1× across 10 books, `archive_files_written == 0`, `indicator_updates_by_frame`, `peak_scratch_bytes`, `first_decision_ms`, `first_fill_ms`). |
| **History linearity** (10 stocks, 10 swing books, with news) | `50 → 150 → 300 → 600` fine sessions | Runtime & scratch scale linearly (`600/300` runtime ratio `<= 2.2×`, eliminating prior `4.2×` quadratic curve); peak RAM flat across batch sizes. |
| **Full-horizon 618-stock dry run** (300+ daily & **300+ fine sessions**, all 10 swing books) | `24 → 100 → 300 → 618` stocks | Peak private & resident RAM **`< 2,200,000,000` bytes** (≥800 MB headroom under `3,000,000,000` stop); peak host RAM **`< 85%`** (headroom under `90%` stop); `0` archive files; `0` HTTP calls. *(Note: the Nov 30 proof only covered 50 fine sessions and 1 book; full-horizon 10-book measurement is mandatory before launch.)* |
| **Intraday ORB full cohort** (all 15 books: 3 versions × 5 cohorts) | `5 → full Oct cohort` | `0` HTTP calls; runtime per stock-session `>= 10×` faster than prior 177s/2-stock baseline; bit-identical fills & monthly equity vs pinned `60f5f0f` baseline. |

### 3.3 Independent Review Checkpoints (`AGENTS.md` Mandatory Governance)
At the completion of **WP-1+WP-2** (Checkpoint 1) and **WP-3+WP-4+WP-5** (Checkpoint 2), run **two separate independent non-implementing reviewers**:
- **Reviewer A (Plan & Execution):** verifies implementation against this plan, parity/causality proofs, offline isolation, and operating boundaries.
- **Reviewer B (Code & Design):** reviews module boundaries, function complexity, concurrency/resource handling, algorithmic cost, and comments/tests.
Record all findings, resolutions, and test evidence in Section 4 below before marking a checkpoint complete or deploying to `C:\project\tradingflow-site`.

---

## 4. Implementation and Evidence Record *(Authoritative Delivery Ledger)*

### Astra & Neon Design Review Summary (Frozen Constraints)
- **Astra design review:** Preserve receipt watermarks even when a strategy needs no numeric technical indicator. On intraday bars the snapshot availability, observation count and bar ordering can still affect eligibility. The immutable decision request includes historical counts. An optimization that reduces the evidence passed to an evaluator must account for both trade parity and audit identity. Compare monthly equity for each funded book. For recovery, use the original saved-queue code identity and its hash algorithm; the dedicated CLI replay uses a different host identity. Keep its existing admission restrictions until every required supplementary input can be verified. Retain economic workspaces pending the project's per-workspace quant audit.
- **Neon consolidated additions:** Close the prepared-Alpaca gap in `UseLocalReplayInputs` (`BacktestRunner.Providers.cs:21-22`); eliminate dead `5m` `volumeOnlyKeys` snapshots on swing runs and dead `5m` technicals on ORB `1.2.0`/`2.x`; keep `ATR(14)` for `1.1.0` entries and daily `RelativeVolume` for `DynamicSlippageModel`; fix `BacktestCandidateJournal` `WriteThrough` handle churn, double ORB evaluation, full-history `BacktestValidator.BuildDataQuality` / `BuildMissedMoveAudits` allocations, `MarketSourceBasis` streaming look-ahead, and per-book failure isolation; prove full-horizon 618-stock × 300+ fine-session × 10-book capacity under `ResearchWorkerGuard` before launch.

### Delivery Status *(Sol updates this table at each checkpoint)*

| Package | Status | Files Changed | Commands & Test Results | Benchmarks / Receipts | Independent Reviewers (Plan / Code) | Remaining Gaps |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Wave 0** (pre-plan working tree) | Verified locally for handoff, 2026-12-03 | Replay archive bypass, local-only inputs and calendar reuse, indicator reuse across separate books, bounded intraday preparation, compatible-build manual retry | Release tests passed 239/239 for replay and warmup and 39/39 for the saved-plan chain. Astra closed the overlapping-calendar and unresolved-Finviz findings. | Pinned build `60f5f0f` matched all 13 execution cases and four end-to-end fixtures. Peak private memory was 131 MB, peak resident memory was 238 MB, and peak sampled host RAM was 75.52%. | Neon consolidated the design review. Astra reviewed the patch. | WP-1 through WP-5 remain open, including prepared Alpaca paths outside the explicit local-only policy, repeated startup hashing, single-process multi-book replay and full-horizon capacity. |
| **WP-1** (Offline isolation, telemetry, startup dedup) | Pending | — | — | — | Pending | — |
| **WP-2** (Demand features, bounded slices, journal & validator fixes) | Pending | — | — | — | Pending | — |
| **WP-3** (Single-process multi-book shared chronological replay) | Pending | — | — | — | Pending | — |
| **WP-4** (Multi-book durable queue, recovery & Release deploy) | Pending | — | — | — | Pending | — |
| **WP-5** (Full 13-variant parity + 618-stock full-horizon scaling gate) | Pending | — | — | — | Pending | — |

Wave 0 local receipts are under `.tmp/offline-replay-20261203/`. The Release test records are `results/paused-patch-final.trx` and `results/chain-final.trx`. The pinned comparison is `native-common-root-compare/stdout.log`, and memory samples are in `native-common-root-fixture/status.jsonl`. Both builds must use the same absolute configuration directory. The first comparison used two directories and changed the IDs of 50 rejected candidates in one intraday case. Repeating the test with the archived directory matched every input and economic signature, including those IDs. The four end-to-end fixtures cover one representative swing book and three intraday variants.

> *A passing small fixture alone does not establish 618-stock capacity or authorize launch. The 618-stock job remains stopped until WP-1 through WP-5 pass both independent reviews and the operator explicitly authorizes launch.*
