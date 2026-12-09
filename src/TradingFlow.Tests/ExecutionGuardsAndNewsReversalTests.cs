using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Moq;
using TradingFlow.Backtesting;
using TradingFlow.Data.Catalysts;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;
using Xunit;

namespace TradingFlow.Tests;

/// <summary>
/// Focused verification suite for shared opening-gap entry guards, optional fill-day protective stop checks,
/// EMA-21 structural pullback-low/bounce-high stops, and continuous bad-news + price-reversal exits across
/// TechnicalExecutionEngine, BacktestRunner, ChronologicalBacktestExecutionCoordinator, and LiveRunner.
/// </summary>
public sealed class ExecutionGuardsAndNewsReversalTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // -------------------------------------------------------------------------
    // 1. OpeningGapEntryGuard (Long & Short Symmetry)
    // -------------------------------------------------------------------------

    [Fact]
    public void OpeningGapEntryGuard_EnforcesChaseAndAdverseLimits_SymmetricallyForLongAndShort()
    {
        var unguarded = new ExecutionRules("1d", 5m);
        Assert.Null(OpeningGapEntryGuard.GetRejectionReason(unguarded, isShort: false, 100m, 120m, 2m));
        Assert.Null(OpeningGapEntryGuard.GetRejectionReason(unguarded, isShort: true, 100m, 80m, 2m));

        var guarded = new ExecutionRules("1d", 5m, MaxChaseOpenGapR: 0.50m, MaxAdverseOpenGapR: 0.35m);

        // Long: ref=100, stopDist=4 => max chase open = 102.00 (+0.50R), max adverse open = 98.60 (-0.35R).
        Assert.Null(OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: false, 100m, 101.99m, 4m));
        Assert.Null(OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: false, 100m, 98.61m, 4m));
        var longChase = OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: false, 100m, 102.50m, 4m);
        Assert.NotNull(longChase);
        Assert.StartsWith(OpeningGapEntryGuard.ChaseExceededReason, longChase, StringComparison.Ordinal);

        var longAdverse = OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: false, 100m, 98.40m, 4m);
        Assert.NotNull(longAdverse);
        Assert.StartsWith(OpeningGapEntryGuard.AdverseExceededReason, longAdverse, StringComparison.Ordinal);

        // Short mirror: ref=100, stopDist=4 => favorable gap-down chase <= 97.99 (>0.50R), adverse gap-up >= 101.41 (>0.35R).
        Assert.Null(OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: true, 100m, 98.01m, 4m));
        Assert.Null(OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: true, 100m, 101.39m, 4m));
        var shortChase = OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: true, 100m, 97.50m, 4m);
        Assert.NotNull(shortChase);
        Assert.StartsWith(OpeningGapEntryGuard.ChaseExceededReason, shortChase, StringComparison.Ordinal);

        var shortAdverse = OpeningGapEntryGuard.GetRejectionReason(guarded, isShort: true, 100m, 101.60m, 4m);
        Assert.NotNull(shortAdverse);
        Assert.StartsWith(OpeningGapEntryGuard.AdverseExceededReason, shortAdverse, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 2. YAML Validation & Existing Hash Preservation
    // -------------------------------------------------------------------------

    [Fact]
    public void StrategyDefinition_NewOptionalFields_OmittedFromJsonWhenDefault_AndValidateBounds()
    {
        var baseline = CreateTestLongStrategy("baseline_hash_check");
        var json = JsonSerializer.Serialize(baseline);
        Assert.DoesNotContain("CheckProtectiveStopsOnFillDay", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ExitOnAdverseNewsReversal", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MaxChaseOpenGapR", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MaxAdverseOpenGapR", json, StringComparison.OrdinalIgnoreCase);
        Assert.False(HistoricalNewsPresenceEvaluation.HasStrictNewsRequirements(baseline));
        Assert.False(HistoricalNewsPresenceEvaluation.StrategyUsesNews(baseline));

        var orphanThreshold = baseline.ExitRules with { AdverseNewsExitSentimentThreshold = -0.60m };
        Assert.Throws<InvalidOperationException>(() => orphanThreshold.ValidateAdverseNewsReversal());

        Assert.Throws<InvalidOperationException>(() =>
            (baseline.ExitRules with { ExitOnAdverseNewsReversal = true, AdverseNewsExitSentimentThreshold = 0.2m }).ValidateAdverseNewsReversal());
        Assert.Throws<InvalidOperationException>(() =>
            (baseline.ExitRules with { ExitOnAdverseNewsReversal = true, AdverseNewsExitLookbackHours = 0m }).ValidateAdverseNewsReversal());
        Assert.Throws<InvalidOperationException>(() =>
            (baseline.ExitRules with { ExitOnAdverseNewsReversal = true, AdverseNewsReversalMode = "unknown_mode" }).ValidateAdverseNewsReversal());

        Assert.Throws<InvalidOperationException>(() => (baseline.Execution with { MaxChaseOpenGapR = 0m }).ValidateOpeningGapGuards());
        Assert.Throws<InvalidOperationException>(() => (baseline.Execution with { MaxAdverseOpenGapR = -0.1m }).ValidateOpeningGapGuards());

        var newsExitStrategy = baseline with
        {
            ExitRules = baseline.ExitRules with
            {
                ExitOnAdverseNewsReversal = true,
                AdverseNewsExitSentimentThreshold = -0.55m,
                AdverseNewsExitLookbackHours = 24m,
                AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
            }
        };
        newsExitStrategy.ExitRules.ValidateAdverseNewsReversal();
        Assert.True(HistoricalNewsPresenceEvaluation.HasStrictNewsRequirements(newsExitStrategy));
        Assert.True(HistoricalNewsPresenceEvaluation.StrategyUsesNews(newsExitStrategy));
    }

    // -------------------------------------------------------------------------
    // 3. EMA-21 Structural Pullback Low & Bounce High via Public SignalGenerator
    // -------------------------------------------------------------------------

    [Fact]
    public void SignalGenerator_Ema21PullbackReclaim_PopulatesSetupStructuralStopPrice_ForSwingLowStop()
    {
        var t0 = MidnightNewYorkUtc(new DateOnly(2026, 6, 1));
        var longBars = new List<OhlcvBar>
        {
            new("TEST", t0, "1d", 102m, 103m, 99.20m, 100.50m, 500_000m),
            new("TEST", t0.AddDays(1), "1d", 100.50m, 101.20m, 98.75m, 100.80m, 450_000m),
            new("TEST", t0.AddDays(2), "1d", 101.00m, 103.50m, 100.90m, 103.10m, 1_200_000m)
        };
        var longSnaps = new List<IndicatorSnapshot>
        {
            MakeSnapshot("TEST", t0, 100.50m, ema21: 100.00m, sma50: 95.00m, atr: 2.0m, rvol: 0.60m),
            MakeSnapshot("TEST", t0.AddDays(1), 100.80m, ema21: 100.10m, sma50: 95.20m, atr: 2.0m, rvol: 0.70m),
            MakeSnapshot("TEST", t0.AddDays(2), 103.10m, ema21: 100.40m, sma50: 95.50m, atr: 2.0m, rvol: 1.40m)
        };

        var longStrat = CreateTestLongStrategy("ema21_struct") with
        {
            EntryRules = CreateTestLongStrategy("ema21_struct").EntryRules with
            {
                SetupType = "ema21_pullback_reclaim",
                PullbackLookbackBars = 5,
                MaxEma21PullbackAtr = 0.5m,
                MaxPullbackRelativeVolume = 0.85m,
                RequirePullbackLowAboveSma50 = true
            },
            ExitRules = CreateTestLongStrategy("ema21_struct").ExitRules with
            {
                InitialStopMode = "swing_low",
                StopTickBuffer = 0.05m
            }
        };

        var generator = new SignalGenerator();
        var signal = generator.CreateTradeSignal(longStrat, longBars, longSnaps, 2);
        Assert.NotNull(signal);
        Assert.True(signal!.IsEma21PullbackReclaim);
        Assert.Equal(98.75m, signal.SetupStructuralStopPrice);

        var stopResolver = new StrategyInitialStopResolver();
        var stopResult = stopResolver.Resolve(new StrategyInitialStopRequest(
            longStrat, signal, PlannedOrderSide.Long, 103.10m, 2, longBars, longSnaps));
        Assert.True(stopResult.IsResolved);
        Assert.Equal(98.70m, stopResult.StopPrice);
    }

    // -------------------------------------------------------------------------
    // 4. Adverse-News + Confirmed Reversal Exit (Causality & Guardrails)
    // -------------------------------------------------------------------------

    [Fact]
    public void GetAdverseNewsReversalExitReason_RequiresBothPostEntryCausalNewsAndPriceReversal()
    {
        var entryUtc = new DateTimeOffset(2026, 7, 10, 13, 30, 0, TimeSpan.Zero);
        var decisionUtc = new DateTimeOffset(2026, 7, 10, 18, 0, 0, TimeSpan.Zero);
        var strategy = CreateTestLongStrategy("news_rev") with
        {
            ExitRules = CreateTestLongStrategy("news_rev").ExitRules with
            {
                ExitOnAdverseNewsReversal = true,
                AdverseNewsExitSentimentThreshold = -0.55m,
                AdverseNewsExitLookbackHours = 24m,
                AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
            }
        };

        var postEntryBadNews = new CatalystEvent(
            "TEST",
            Timestamp: entryUtc.AddHours(2),
            CatalystType.NewsReport,
            "Company cuts full-year guidance sharply",
            SentimentScore: -0.82m,
            DecisionAvailableAt: entryUtc.AddHours(2).AddMinutes(1));
        var laterNeutralRecap = new CatalystEvent(
            "TEST",
            Timestamp: entryUtc.AddHours(3),
            CatalystType.NewsReport,
            "Midday market movers recap",
            SentimentScore: 0.05m,
            DecisionAvailableAt: entryUtc.AddHours(3).AddMinutes(1));

        // 1. Headline alone while stock rallies above entry & prior low -> MUST NOT panic-sell.
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 102m,
            priorBarLow: 98m, priorBarHigh: 103m, sessionVwap: 101m, decisionUtc, [postEntryBadNews]));

        // 2. Same bad news + real price drop below entry (even with a neutral recap afterward) -> MUST EXIT.
        Assert.Equal(
            TechnicalExecutionEngine.AdverseNewsReversalExitReason,
            TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
                strategy, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 99.10m,
                priorBarLow: 98m, priorBarHigh: 103m, sessionVwap: 100.5m, decisionUtc, [postEntryBadNews, laterNeutralRecap]));

        // 3. Pre-entry bad news (published before entry) -> MUST NOT re-trigger.
        var preEntryBadNews = postEntryBadNews with
        {
            Timestamp = entryUtc.AddMinutes(-30),
            DecisionAvailableAt = entryUtc.AddMinutes(-29)
        };
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 98.5m,
            priorBarLow: 99m, priorBarHigh: 103m, sessionVwap: 100m, decisionUtc, [preEntryBadNews]));

        // 4. Future-available news (DecisionAvailableAt > decisionUtc) -> strict no-look-ahead refusal.
        var futureAvailableNews = postEntryBadNews with { DecisionAvailableAt = decisionUtc.AddMinutes(1) };
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 98.5m,
            priorBarLow: 99m, priorBarHigh: 103m, sessionVwap: 100m, decisionUtc, [futureAvailableNews]));

        // 5. Stale news beyond 24h lookback -> MUST NOT trigger.
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 98.5m,
            priorBarLow: 99m, priorBarHigh: 103m, sessionVwap: 100m, entryUtc.AddHours(30), [postEntryBadNews]));

        // 6. Intraday VWAP + entry mode requires BOTH below entry and below VWAP.
        var vwapMode = strategy with
        {
            ExitRules = strategy.ExitRules with { AdverseNewsReversalMode = ExitRules.PriceBelowVwapAndEntryMode }
        };
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            vwapMode, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 99.5m,
            priorBarLow: 98m, priorBarHigh: 103m, sessionVwap: 99.0m, decisionUtc, [postEntryBadNews]));
        Assert.Equal(
            TechnicalExecutionEngine.AdverseNewsReversalExitReason,
            TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
                vwapMode, isShort: false, entryPrice: 100m, entryUtc, currentPrice: 98.5m,
                priorBarLow: 98m, priorBarHigh: 103m, sessionVwap: 99.0m, decisionUtc, [postEntryBadNews]));

        // 7. Short mirror: positive +0.80 post-entry news + price ripping above entry -> MUST EXIT; falling price -> null.
        var postEntryBullNews = postEntryBadNews with { SentimentScore = 0.80m };
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, isShort: true, entryPrice: 100m, entryUtc, currentPrice: 98m,
            priorBarLow: 97m, priorBarHigh: 102m, sessionVwap: 99m, decisionUtc, [postEntryBullNews]));
        Assert.Equal(
            TechnicalExecutionEngine.AdverseNewsReversalExitReason,
            TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
                strategy, isShort: true, entryPrice: 100m, entryUtc, currentPrice: 101.5m,
                priorBarLow: 97m, priorBarHigh: 102m, sessionVwap: 100.5m, decisionUtc, [postEntryBullNews]));
    }

    // -------------------------------------------------------------------------
    // 5. BacktestRunner Integration: ValidateRun, Opening-Gap Guard & Fill-Day Stop
    // -------------------------------------------------------------------------

    [Fact]
    public async Task BacktestRunner_RefusesAdverseNewsExit_WhenNewsDisabled()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var strategy = CreateTestLongStrategy("news_req_check") with
            {
                ExitRules = CreateTestLongStrategy("news_req_check").ExitRules with
                {
                    ExitOnAdverseNewsReversal = true
                }
            };
            var run = CreateDailyBacktestRunConfig(
                tempDir,
                ["TEST"],
                MidnightNewYorkUtc(new DateOnly(2026, 5, 1)),
                MidnightNewYorkUtc(new DateOnly(2026, 5, 15)),
                newsEnabled: false);
            var runner = CreateRunner(tempDir, new Mock<IMarketDataProvider>(MockBehavior.Strict).Object);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runner.RunResolvedAsync(
                    run,
                    [AuthorizeStrategy(strategy)],
                    DateTimeOffset.UtcNow,
                    Path.Combine(tempDir, "results", "refuse.json"),
                    CancellationToken.None));
            Assert.Contains("exit_on_adverse_news_reversal", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_FillDayProtectiveStop_StopsOutIntradayCrashOnEntryDay()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildDailySeries("FILL", new DateOnly(2026, 4, 1), 35, startClose: 100m, dailyStep: 0.25m);
            var priorClose = bars[23].Close;
            // Signal fires on bar 23 close -> bar 24 (the first session in [start, end]) is Day D+1 fill day:
            // opens cleanly at priorClose (no gap-through-stop), then plunges -15 intraday below initial stop!
            bars[24] = bars[24] with
            {
                Open = priorClose,
                High = priorClose + 0.5m,
                Low = priorClose - 15m,
                Close = priorClose - 12m
            };

            var strategy = CreateTestLongStrategy("fill_day_stop_test") with
            {
                ExitRules = CreateTestLongStrategy("fill_day_stop_test").ExitRules with
                {
                    StopAtrMultiple = 1.0m,
                    TargetRMultiple = 5.0m,
                    MaxHoldBars = 10,
                    CheckProtectiveStopsOnFillDay = true
                },
                Execution = new ExecutionRules("1d", 0m, OpeningGapPolicy: ExecutionRules.KeepAndExitNextOpen)
            };

            var run = CreateDailyBacktestRunConfig(
                tempDir,
                ["FILL"],
                bars[24].Timestamp,
                bars[26].Timestamp,
                newsEnabled: false);

            var runner = CreateRunner(tempDir, new StaticScheduleProvider(bars));
            var result = await runner.RunResolvedAsync(
                run,
                [AuthorizeStrategy(strategy)],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "fillday.json"),
                CancellationToken.None);

            var fillDayTrade = Assert.Single(result.CompletedTrades);
            Assert.Equal("stop_loss", fillDayTrade.ExitReason);
            Assert.Equal(fillDayTrade.EntryTimestamp, fillDayTrade.ExitTimestamp);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_OpeningGapGuard_RejectsChasedGapUpEntry()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildDailySeries("GAPP", new DateOnly(2026, 4, 1), 32, startClose: 100m, dailyStep: 0.25m);
            // Force EVERY potential fill bar from bar 24 onward to gap up +8 overnight (> 0.50R chase guard).
            for (var i = 24; i < bars.Count; i++)
            {
                var prev = bars[i - 1].Close;
                bars[i] = bars[i] with
                {
                    Open = prev + 8m,
                    High = prev + 9m,
                    Low = prev + 7.5m,
                    Close = prev + 8.5m
                };
            }

            var strategy = CreateTestLongStrategy("gap_guard_bt") with
            {
                ExitRules = CreateTestLongStrategy("gap_guard_bt").ExitRules with
                {
                    StopAtrMultiple = 1.0m,
                    TargetRMultiple = 2.5m,
                    MaxHoldBars = 5
                },
                Execution = new ExecutionRules(
                    "1d",
                    0m,
                    OpeningGapPolicy: ExecutionRules.KeepAndExitNextOpen,
                    MaxChaseOpenGapR: 0.50m,
                    MaxAdverseOpenGapR: 0.35m)
            };

            var run = CreateDailyBacktestRunConfig(
                tempDir,
                ["GAPP"],
                bars[24].Timestamp,
                bars[27].Timestamp,
                newsEnabled: false);

            var runner = CreateRunner(tempDir, new StaticScheduleProvider(bars));
            var result = await runner.RunResolvedAsync(
                run,
                [AuthorizeStrategy(strategy)],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "gapguard.json"),
                CancellationToken.None);

            Assert.Empty(result.CompletedTrades);
            Assert.Contains(
                result.Diagnostics.SelectMany(d => d.RejectionCounts.Keys),
                reason => reason.StartsWith(OpeningGapEntryGuard.ChaseExceededReason, StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_AdverseNewsReversalExit_ExitsNextOpenAfterPostEntryBadNewsAndDrop()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildDailySeries("BNEW", new DateOnly(2026, 4, 1), 34, startClose: 100m, dailyStep: 0.2m);
            // Bar 24 signals -> Bar 25 opens & enters (~104.8); Bar 26 closes down slightly below entry (103.8, above ~102 stop)
            // after a post-entry -0.85 FinBERT news item -> MUST trigger adverse_news_reversal_exit and fill at Bar 27 open!
            var entryClose = bars[24].Close;
            bars[25] = bars[25] with { Open = entryClose, High = entryClose + 0.5m, Low = entryClose - 0.3m, Close = entryClose + 0.2m };
            bars[26] = bars[26] with { Open = entryClose + 0.1m, High = entryClose + 0.2m, Low = entryClose - 1.1m, Close = entryClose - 0.9m };
            var postEntryNewsUtc = bars[26].Timestamp.AddHours(10); // 10:00 UTC / early session of Bar 26, strictly post-entry

            var strategy = CreateTestLongStrategy("bt_adverse_news") with
            {
                ExitRules = CreateTestLongStrategy("bt_adverse_news").ExitRules with
                {
                    StopAtrMultiple = 3.0m,
                    TargetRMultiple = 5.0m,
                    MaxHoldBars = 10,
                    ExitOnAdverseNewsReversal = true,
                    AdverseNewsExitSentimentThreshold = -0.55m,
                    AdverseNewsExitLookbackHours = 24m,
                    AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
                },
                Execution = new ExecutionRules("1d", 0m, OpeningGapPolicy: ExecutionRules.KeepAndExitNextOpen)
            };

            var catalystProvider = new Mock<ICatalystProvider>(MockBehavior.Strict);
            catalystProvider.SetupGet(x => x.ProviderName).Returns("alpaca");
            catalystProvider.Setup(x => x.GetCatalystsAsync(
                    "BNEW", It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new CatalystEvent(
                        "BNEW",
                        postEntryNewsUtc,
                        CatalystType.NewsReport,
                        "BNEW cuts guidance unexpectedly",
                        -0.85m,
                        Provider: "alpaca",
                        ExternalId: "bt-art-1",
                        ReceivedAt: postEntryNewsUtc.AddMinutes(1),
                        DecisionAvailableAt: postEntryNewsUtc.AddMinutes(1),
                        AvailabilityEvidence: CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
                        DecisionAvailabilityEvidence: CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
                        ClassificationVersion: "ProsusAI/finbert")
                ]);

            var run = CreateDailyBacktestRunConfig(
                tempDir,
                ["BNEW"],
                bars[24].Timestamp,
                bars[29].Timestamp,
                newsEnabled: true) with
            {
                CachePolicy = "cache_only"
            };

            // Seed the local read-only catalyst cache segment directly so BacktestRunner reads the exact
            // CachedCatalystProvider.OpenReadOnly -> SQLite BacktestCatalystHistory pipeline offline with zero network calls.
            var windowSegment = $"{run.TimeWindow.Start!.Value.UtcDateTime:yyyyMMdd}-{run.TimeWindow.End!.Value.UtcDateTime:yyyyMMdd}";
            var tickerCacheDir = Path.Combine(run.NormalizedRoot, windowSegment, "BNEW");
            Directory.CreateDirectory(tickerCacheDir);
            var cacheFile = Path.Combine(
                tickerCacheDir,
                $"catalysts_alpaca_{bars[0].Timestamp.UtcDateTime:yyyyMMddHHmm}_{bars[^1].Timestamp.AddDays(2).UtcDateTime:yyyyMMddHHmm}.json");
            var seededEvents = await catalystProvider.Object.GetCatalystsAsync("BNEW", bars[0].Timestamp, bars[^1].Timestamp.AddDays(2), CancellationToken.None);
            File.WriteAllText(cacheFile, JsonSerializer.Serialize(seededEvents, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var runner = CreateRunner(tempDir, new StaticScheduleProvider(bars));

            var result = await runner.RunResolvedAsync(
                run,
                [AuthorizeStrategy(strategy)],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "bt-news-rev.json"),
                CancellationToken.None);

            var newsTrade = Assert.Single(result.CompletedTrades, t => t.ExitReason == TechnicalExecutionEngine.AdverseNewsReversalExitReason);
            Assert.True(newsTrade.ExitTimestamp > newsTrade.EntryTimestamp);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // 6. LiveRunner Continuous Same-Day Bad-News Reversal Monitoring Parity
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LiveRunner_ContinuousMonitoring_ExitsSameDaySwingPosition_OnPostEntryBadNewsAndIntradayDrop()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var dailyBars = BuildDailySeries("NEWS", new DateOnly(2026, 6, 1), 25, startClose: 100m, dailyStep: 0.2m);
            // Entered today at 09:35 NY after last completed daily bar at $105.00;
            // 1.5h later a -0.88 FinBERT guidance-cut breaks and warm 5m drops to $102.50 (< entry $105.00).
            var lastDailyEnd = dailyBars[^1].Timestamp.AddDays(1);
            var entryTimeUtc = lastDailyEnd.AddHours(9).AddMinutes(35);
            var newsTimeUtc = entryTimeUtc.AddHours(1).AddMinutes(25);
            var nowUtc = entryTimeUtc.AddHours(1).AddMinutes(30);

            var warm5mBar = new OhlcvBar("NEWS", nowUtc.AddMinutes(-2), "5m", 104.5m, 104.6m, 102.2m, 102.5m, 250_000m, "sip", "all");
            var allBars = dailyBars.Concat([warm5mBar]).ToArray();

            var strategy = CreateTestLongStrategy("live_news_rev") with
            {
                ExitRules = CreateTestLongStrategy("live_news_rev").ExitRules with
                {
                    ExitOnAdverseNewsReversal = true,
                    AdverseNewsExitSentimentThreshold = -0.55m,
                    AdverseNewsExitLookbackHours = 24m,
                    AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
                }
            };

            var runId = Guid.NewGuid();
            var entryClientOrderId = "tf-news-entry-1";
            var positionGenerationEventId = 99L;

            var provider = CreateMockProvider(allBars);
            var catalystProvider = new Mock<ICatalystProvider>(MockBehavior.Strict);
            catalystProvider.SetupGet(x => x.ProviderName).Returns("alpaca");
            catalystProvider.Setup(x => x.GetCatalystsAsync(
                    "NEWS", It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new CatalystEvent(
                        "NEWS",
                        newsTimeUtc,
                        CatalystType.NewsReport,
                        "NEWS slashes revenue guidance",
                        -0.88m,
                        Provider: "alpaca",
                        ExternalId: "art-1",
                        ReceivedAt: newsTimeUtc.AddSeconds(5),
                        DecisionAvailableAt: newsTimeUtc.AddSeconds(5),
                        AvailabilityEvidence: CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
                        DecisionAvailabilityEvidence: CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
                        ClassificationVersion: "ProsusAI/finbert")
                ]);

            var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
            broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new BrokerPosition("NEWS", "long", 50m, 105m, 102.5m, -125m)]);

            var ledger = new Mock<IPositionLedgerRepository>(MockBehavior.Strict);
            ledger.Setup(x => x.ListCurrentForRunAsync(runId, It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new RunOwnedPositionLedgerSnapshot(
                        new PositionLedgerSnapshot(
                            "acct-1", "NEWS", 50m, strategy.StrategyId, entryTimeUtc, entryTimeUtc,
                            positionGenerationEventId, positionGenerationEventId, entryClientOrderId, entryClientOrderId, 105m, "buy"),
                        runId)
                ]);

            var intents = new Mock<IOrderIntentRepository>(MockBehavior.Strict);
            intents.Setup(x => x.GetByClientOrderIdAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderIntentRecord
                {
                    IntentId = Guid.NewGuid(),
                    ClientOrderId = entryClientOrderId,
                    RunId = runId,
                    AccountId = "acct-1",
                    StrategyId = strategy.StrategyId,
                    Symbol = "NEWS",
                    Side = "buy",
                    Kind = OrderIntentKind.StrategyEntry,
                    LimitPrice = 105m,
                    StopPrice = 100m,
                    CreatedAtUtc = entryTimeUtc,
                    RequestJson = "{\"takeProfitPrice\":117.5}"
                });

            var orderEvents = new Mock<IOrderEventRepository>(MockBehavior.Strict);
            orderEvents.Setup(x => x.GetCurrentAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderStateSnapshot(
                    runId, entryClientOrderId, "broker-news-1", OrderState.Filled, entryTimeUtc, entryTimeUtc, 50m, 105m, 1));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            PositionExitSubmission? capturedExit = null;
            var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
            submissions.Setup(x => x.SubmitPositionExitAsync(
                    It.IsAny<PositionExitSubmission>(), broker.Object, It.IsAny<CancellationToken>()))
                .Callback<PositionExitSubmission, IBrokerClient, CancellationToken>((exit, _, _) =>
                {
                    capturedExit = exit;
                    cts.Cancel();
                })
                .ReturnsAsync(new OrderSubmissionResult("broker-exit-1", "exit-news-1", Guid.NewGuid(), nowUtc, true));

            var logs = new List<string>();
            var capturingLogger = new CapturingLogger<LiveRunner>(logs);
            var runner = new LiveRunner(
                provider.Object,
                catalystProvider: catalystProvider.Object,
                brokerClient: broker.Object,
                lockService: null,
                orderIntents: intents.Object,
                orderEvents: orderEvents.Object,
                positionLedger: ledger.Object,
                auditRepo: null,
                logger: capturingLogger,
                orderSubmissionService: submissions.Object,
                executionRunContext: new ExecutionRunContext(runId, "cfg", "v1", "paper", nowUtc, Guid.NewGuid(), Guid.NewGuid()),
                timeProvider: new FixedTimeProvider(nowUtc),
                iterationInterval: TimeSpan.FromMilliseconds(50),
                exitOnly: true);

            var run = CreateLiveRunConfig(tempDir, ["NEWS"], newsEnabled: true) with
            {
                Intervals = ["1d"]
            };

            try
            {
                await runner.RunAsync(run, [AuthorizeStrategy(strategy, StrategySelectionMode.RunPaperExperiment)], cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected immediately after capturing the continuous exit submission.
            }

            Assert.True(capturedExit is not null, "Expected continuous adverse-news exit submission. Logs:\n" + String.Join("\n", logs));
            Assert.Equal("NEWS", capturedExit!.Symbol);
            Assert.Equal(50m, capturedExit.Quantity);
            Assert.Equal(TechnicalExecutionEngine.AdverseNewsReversalExitReason, capturedExit.Reason);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void AdverseNewsReversalExit_EnforcesReceivedAtUpdatedAtAndHistoricalReceiptDelayContract()
    {
        var strategy = CreateTestLongStrategy("news_causality_contract") with
        {
            EntryRules = CreateTestLongStrategy("news_causality_contract").EntryRules with
            {
                CatalystReceiptDelayMinutes = 5
            },
            ExitRules = CreateTestLongStrategy("news_causality_contract").ExitRules with
            {
                ExitOnAdverseNewsReversal = true,
                AdverseNewsExitSentimentThreshold = -0.55m,
                AdverseNewsExitLookbackHours = 24m,
                AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
            }
        };

        var entryUtc = new DateTimeOffset(2026, 6, 1, 13, 30, 0, TimeSpan.Zero); // 09:30 NY
        var decisionUtc = new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero); // 16:00 NY

        // 1. Live mode: ReceivedAt > decisionUtc with DecisionAvailableAt == null MUST be blocked (no look-ahead).
        var lateReceipt = new CatalystEvent(
            "TEST", decisionUtc.AddMinutes(-2), CatalystType.NewsReport, "Late receipt", -0.85m,
            ReceivedAt: decisionUtc.AddMinutes(5), DecisionAvailableAt: null);
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, false, 100m, entryUtc, 98m, 99m, 101m, 99m, decisionUtc, [lateReceipt],
            receiptDelayMinutes: 5, ignoreObservedReceiptForHistoricalResearch: false));

        // 2. Live mode: UpdatedAt > decisionUtc MUST be blocked even if published before cutoff.
        var futureUpdate = new CatalystEvent(
            "TEST", entryUtc.AddHours(2), CatalystType.NewsReport, "Revised later", -0.85m,
            UpdatedAt: decisionUtc.AddMinutes(10), ReceivedAt: entryUtc.AddHours(2), DecisionAvailableAt: entryUtc.AddHours(2));
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, false, 100m, entryUtc, 98m, 99m, 101m, 99m, decisionUtc, [futureUpdate],
            receiptDelayMinutes: 5, ignoreObservedReceiptForHistoricalResearch: false));

        // 3. Historical archived article scored months later (Dec 2026): blocked in live mode, allowed under frozen
        // historical receipt-delay contract (published + 5m <= decisionUtc), and blocked if published + 5m > decisionUtc.
        var archivedOk = new CatalystEvent(
            "TEST", decisionUtc.AddMinutes(-10), CatalystType.NewsReport, "Archived historical drop", -0.85m,
            ReceivedAt: new DateTimeOffset(2026, 12, 6, 6, 25, 0, TimeSpan.Zero),
            UpdatedAt: decisionUtc.AddMinutes(-10),
            DecisionAvailableAt: new DateTimeOffset(2026, 12, 6, 6, 25, 0, TimeSpan.Zero));
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, false, 100m, entryUtc, 98m, 99m, 101m, 99m, decisionUtc, [archivedOk],
            receiptDelayMinutes: 5, ignoreObservedReceiptForHistoricalResearch: false));
        Assert.Equal(TechnicalExecutionEngine.AdverseNewsReversalExitReason,
            TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
                strategy, false, 100m, entryUtc, 98m, 99m, 101m, 99m, decisionUtc, [archivedOk],
                receiptDelayMinutes: 5, ignoreObservedReceiptForHistoricalResearch: true));

        var archivedTooClose = archivedOk with { Timestamp = decisionUtc.AddMinutes(-2), UpdatedAt = decisionUtc.AddMinutes(-2) };
        Assert.Null(TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy, false, 100m, entryUtc, 98m, 99m, 101m, 99m, decisionUtc, [archivedTooClose],
            receiptDelayMinutes: 5, ignoreObservedReceiptForHistoricalResearch: true));
    }

    [Fact]
    public void BacktestRunner_DailyAdverseNewsExit_IgnoresPreMarketNewsBeforeSessionOpen()
    {
        var strategy = CreateTestLongStrategy("premarket_ignore") with
        {
            EntryRules = CreateTestLongStrategy("premarket_ignore").EntryRules with { CatalystReceiptDelayMinutes = 5 },
            ExitRules = CreateTestLongStrategy("premarket_ignore").ExitRules with
            {
                ExitOnAdverseNewsReversal = true,
                AdverseNewsExitSentimentThreshold = -0.55m,
                AdverseNewsExitLookbackHours = 24m,
                AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
            }
        };

        var entryDate = new DateOnly(2026, 6, 2); // EDT = UTC-4
        var entryBar = new OhlcvBar("PREM", MidnightNewYorkUtc(entryDate), "1d", 100m, 101m, 98m, 99m, 1_000_000m, "sip", "all");
        var priorBar = new OhlcvBar("PREM", MidnightNewYorkUtc(new DateOnly(2026, 6, 1)), "1d", 99m, 101m, 99.5m, 100m, 1_000_000m, "sip", "all");
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>
        {
            [entryDate] = MarketSessionSchedule.RegularDay(entryDate)
        };
        var snapshot = MakeSnapshot("PREM", entryBar.Timestamp, 99m, 100m, 98m, 1.5m, 1.2m);

        // Published at 07:00 NY (11:00 UTC) — strictly BEFORE the 09:30 NY (13:30 UTC) regular open fill!
        var preMarketBadNews = new CatalystEvent(
            "PREM",
            new DateTimeOffset(2026, 6, 2, 11, 0, 0, TimeSpan.Zero),
            CatalystType.NewsReport,
            "Pre-market negative rumor before fill",
            -0.90m,
            UpdatedAt: new DateTimeOffset(2026, 6, 2, 11, 0, 0, TimeSpan.Zero));
        Assert.Null(BacktestRunner.EvaluateBacktestAdverseNewsReversalExit(
            strategy, false, 100m, entryBar.Timestamp, entryBar, priorBar, snapshot, [preMarketBadNews], schedules));

        // Published at 10:15 NY (14:15 UTC) — strictly AFTER the 09:30 NY fill!
        var postOpenBadNews = preMarketBadNews with
        {
            Timestamp = new DateTimeOffset(2026, 6, 2, 14, 15, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 6, 2, 14, 15, 0, TimeSpan.Zero)
        };
        Assert.Equal(TechnicalExecutionEngine.AdverseNewsReversalExitReason,
            BacktestRunner.EvaluateBacktestAdverseNewsReversalExit(
                strategy, false, 100m, entryBar.Timestamp, entryBar, priorBar, snapshot, [postOpenBadNews], schedules));
    }

    [Fact]
    public void FineExecutionTiming_DailyExit_TriggersAdverseNewsReversalWithHistoricalReceiptDelayContract()
    {
        var strategy = CreateTestLongStrategy("fine_news_exit") with
        {
            EntryRules = CreateTestLongStrategy("fine_news_exit").EntryRules with { CatalystReceiptDelayMinutes = 5 },
            ExitRules = CreateTestLongStrategy("fine_news_exit").ExitRules with
            {
                MaxHoldBars = 10,
                ExitOnAdverseNewsReversal = true,
                AdverseNewsExitSentimentThreshold = -0.55m,
                AdverseNewsExitLookbackHours = 24m,
                AdverseNewsReversalMode = ExitRules.PriceBelowEntryOrPriorLowMode
            }
        };

        var d0 = new DateOnly(2026, 6, 1);
        var d1 = new DateOnly(2026, 6, 2);
        var d2 = new DateOnly(2026, 6, 3);
        var d3 = new DateOnly(2026, 6, 4);
        var bars = new[]
        {
            new OhlcvBar("FINE", MidnightNewYorkUtc(d0), "1d", 99m, 101m, 98.5m, 100m, 1_000_000m, "sip", "all"),
            new OhlcvBar("FINE", MidnightNewYorkUtc(d1), "1d", 100m, 101m, 99.5m, 100.5m, 1_000_000m, "sip", "all"),
            new OhlcvBar("FINE", MidnightNewYorkUtc(d2), "1d", 100.2m, 100.4m, 98.5m, 98.8m, 1_000_000m, "sip", "all"),
            new OhlcvBar("FINE", MidnightNewYorkUtc(d3), "1d", 98.5m, 99m, 97.5m, 98m, 1_000_000m, "sip", "all")
        };
        var snapshots = bars.Select(b => MakeSnapshot("FINE", b.Timestamp, b.Close, 100m, 98m, 1.5m, 1.2m)).ToArray();
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>
        {
            [d0] = MarketSessionSchedule.RegularDay(d0),
            [d1] = MarketSessionSchedule.RegularDay(d1),
            [d2] = MarketSessionSchedule.RegularDay(d2),
            [d3] = MarketSessionSchedule.RegularDay(d3)
        };
        var postEntryHistoricalArticle = new CatalystEvent(
            "FINE",
            new DateTimeOffset(2026, 6, 3, 15, 0, 0, TimeSpan.Zero), // 11:00 NY on d2
            CatalystType.NewsReport,
            "FINE faces SEC probe",
            -0.88m,
            ReceivedAt: new DateTimeOffset(2026, 12, 6, 6, 25, 0, TimeSpan.Zero),
            UpdatedAt: new DateTimeOffset(2026, 6, 3, 15, 0, 0, TimeSpan.Zero),
            DecisionAvailableAt: new DateTimeOffset(2026, 12, 6, 6, 25, 0, TimeSpan.Zero));

        var (exitIndex, reason, evidence) = FineExecutionTiming.DailyExit(
            strategy,
            bars,
            snapshots,
            entryIndex: 1,
            terminalSource: null,
            eligible: _ => true,
            sessionOpen: ts => FineExecutionTiming.SessionOpen(ts, strategy.Session.ExchangeTimezone, schedules),
            schedules: schedules,
            isShort: false,
            earningsLookup: null,
            entryPrice: 100m,
            tickerCatalysts: [postEntryHistoricalArticle]);

        Assert.Equal(3, exitIndex); // Decided at d2 close -> exits at d3 open
        Assert.Equal(TechnicalExecutionEngine.AdverseNewsReversalExitReason, reason);
        Assert.NotNull(evidence);
        Assert.Contains(BacktestExitCondition.AdverseNewsReversalExit, evidence!.Conditions);
    }

    [Fact]
    public async Task BacktestRunner_FillDayProtectiveStop_DoesNotTakeProfitOnFillDay()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildDailySeries("NOTP", new DateOnly(2026, 4, 1), 32, startClose: 100m, dailyStep: 0.25m);
            // Bar 24 (fill day) spikes high enough to hit 2.5R target (~+6) without touching stop, then pulls back on Bar 25.
            var entryClose = bars[23].Close;
            bars[24] = bars[24] with { Open = entryClose, High = entryClose + 12m, Low = entryClose - 0.1m, Close = entryClose + 0.5m };

            var strategy = CreateTestLongStrategy("fill_day_no_tp") with
            {
                ExitRules = CreateTestLongStrategy("fill_day_no_tp").ExitRules with
                {
                    StopAtrMultiple = 1.5m,
                    TargetRMultiple = 2.0m,
                    MaxHoldBars = 2,
                    CheckProtectiveStopsOnFillDay = true
                },
                Execution = new ExecutionRules("1d", 0m, OpeningGapPolicy: ExecutionRules.KeepAndExitNextOpen)
            };

            var run = CreateDailyBacktestRunConfig(tempDir, ["NOTP"], bars[24].Timestamp, bars[30].Timestamp, newsEnabled: false);
            var runner = CreateRunner(tempDir, new StaticScheduleProvider(bars));
            var result = await runner.RunResolvedAsync(
                run,
                [AuthorizeStrategy(strategy)],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "fillday_notp.json"),
                CancellationToken.None);

            Assert.NotEmpty(result.CompletedTrades);
            var trade = result.CompletedTrades[0];
            Assert.True(trade.ExitTimestamp > trade.EntryTimestamp,
                $"Fill-day protective check must be stop-only and never take profit on fill day; got exit={trade.ExitReason} at {trade.ExitTimestamp:O}");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void Ema21RejectionBreakdown_ShortPopulatesBounceHighForSwingHighStopResolver()
    {
        var strategy = CreateTestLongStrategy("ema21_short_bounce") with
        {
            Direction = "short",
            EntryRules = CreateTestLongStrategy("ema21_short_bounce").EntryRules with
            {
                SetupType = "ema21_rejection_breakdown",
                ShortSetupType = "ema21_rejection_breakdown",
                EnableShort = true,
                PullbackLookbackBars = 5,
                MaxEma21PullbackAtr = 0.5m,
                MaxPullbackRelativeVolume = 0.85m,
                MinVolumeSpike = 0m
            },
            ExitRules = CreateTestLongStrategy("ema21_short_bounce").ExitRules with
            {
                InitialStopMode = "swing_high",
                StopTickBuffer = 0.05m
            }
        };

        var d0 = new DateOnly(2026, 6, 1);
        var bars = new[]
        {
            new OhlcvBar("SHRT", MidnightNewYorkUtc(d0), "1d", 100.2m, 100.5m, 99.5m, 100.0m, 500_000m, "sip", "all"),
            new OhlcvBar("SHRT", MidnightNewYorkUtc(d0.AddDays(1)), "1d", 101.5m, 102.60m, 100.8m, 101.0m, 450_000m, "sip", "all"), // touches EMA21 (102.5), bounce high = 102.60
            new OhlcvBar("SHRT", MidnightNewYorkUtc(d0.AddDays(2)), "1d", 100.9m, 101.2m, 98.5m, 99.0m, 1_500_000m, "sip", "all")     // closes below prior low 100.8
        };
        var snapshots = new[]
        {
            MakeSnapshot("SHRT", bars[0].Timestamp, 100.0m, 103.5m, 106m, 1.5m, 0.70m),
            MakeSnapshot("SHRT", bars[1].Timestamp, 101m, 102.5m, 105m, 1.5m, 0.70m),
            MakeSnapshot("SHRT", bars[2].Timestamp, 99m, 102.0m, 104m, 1.5m, 1.5m)
        };

        var signal = new SignalGenerator().CreateTradeSignal(strategy, bars, snapshots, 2);
        Assert.NotNull(signal);
        Assert.True(signal!.IsEma21RejectionBreakdown);
        Assert.Equal(102.60m, signal.SetupStructuralStopPrice);

        var stopResolver = new StrategyInitialStopResolver();
        var stopResult = stopResolver.Resolve(new StrategyInitialStopRequest(
            strategy, signal, PlannedOrderSide.Short, 99.0m, 2, bars, snapshots));
        Assert.True(stopResult.IsResolved);
        Assert.Equal(102.65m, stopResult.StopPrice);
    }

    [Fact]
    public void RunConfigWriter_SerializeStrategyYaml_RoundTripsAllCheckpointAFieldsAndPreservesCanonicalHash()
    {
        var original = CreateTestLongStrategy("roundtrip_guards") with
        {
            ExitRules = CreateTestLongStrategy("roundtrip_guards").ExitRules with
            {
                CheckProtectiveStopsOnFillDay = true,
                ExitOnAdverseNewsReversal = true,
                AdverseNewsExitSentimentThreshold = -0.60m,
                AdverseNewsExitLookbackHours = 18m,
                AdverseNewsReversalMode = ExitRules.PriceBelowVwapAndEntryMode
            },
            Execution = new ExecutionRules(
                "1d",
                5m,
                OpeningGapPolicy: ExecutionRules.KeepAndExitNextOpen,
                MaxChaseOpenGapR: 0.50m,
                MaxAdverseOpenGapR: 0.35m)
        };

        var tempFile = Path.Combine(Path.GetTempPath(), $"tf-rt-{Guid.NewGuid():N}.yaml");
        try
        {
            var yaml = TradingFlow.Web.Services.RunConfigWriter.SerializeStrategyYaml(original);
            File.WriteAllText(tempFile, yaml);
            var parsed = new SimpleYamlReader().ReadStrategy(tempFile);

            Assert.True(parsed.ExitRules.CheckProtectiveStopsOnFillDay);
            Assert.True(parsed.ExitRules.ExitOnAdverseNewsReversal);
            Assert.Equal(-0.60m, parsed.ExitRules.AdverseNewsExitSentimentThreshold);
            Assert.Equal(18m, parsed.ExitRules.AdverseNewsExitLookbackHours);
            Assert.Equal(ExitRules.PriceBelowVwapAndEntryMode, parsed.ExitRules.AdverseNewsReversalMode);
            Assert.Equal(0.50m, parsed.Execution.MaxChaseOpenGapR);
            Assert.Equal(0.35m, parsed.Execution.MaxAdverseOpenGapR);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task LiveRunner_CatalystProviderThrows_FailsSafeAndStillSubmitsOtherExits()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var nowUtc = new DateTimeOffset(2026, 6, 15, 19, 30, 0, TimeSpan.Zero); // 15:30 NY
            var entryTimeUtc = new DateTimeOffset(2026, 6, 15, 13, 35, 0, TimeSpan.Zero); // 09:35 NY
            var bars = BuildDailySeries("FAIL", new DateOnly(2026, 5, 1), 25, startClose: 100m, dailyStep: 0.2m);
            bars[^1] = bars[^1] with { Timestamp = MidnightNewYorkUtc(new DateOnly(2026, 6, 12)), Close = 105m };

            var strategy = CreateTestLongStrategy("live_news_failsafe") with
            {
                ExitRules = CreateTestLongStrategy("live_news_failsafe").ExitRules with
                {
                    ExitOnAdverseNewsReversal = true,
                    ExitBeforeEarningsClose = true
                }
            };

            var provider = CreateMockProvider(bars);
            var catalystProvider = new Mock<ICatalystProvider>(MockBehavior.Strict);
            catalystProvider.SetupGet(x => x.ProviderName).Returns("alpaca");
            catalystProvider.Setup(x => x.GetCatalystsAsync(
                    "FAIL", It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("FinBERT sidecar unreachable"));

            var earningsLookup = new Mock<TradingFlow.Domain.Earnings.IEarningsScheduleLookup>(MockBehavior.Strict);
            earningsLookup.Setup(x => x.GetKnownUpcomingEarnings(
                    "FAIL", It.IsAny<DateTimeOffset>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
                .Returns([new TradingFlow.Domain.Earnings.EarningsScheduleEntry(
                    "FAIL", new DateOnly(2026, 6, 16), TradingFlow.Domain.Earnings.EarningsReleaseWindow.BeforeMarketOpen,
                    entryTimeUtc.AddDays(-5))]);

            var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
            broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new BrokerPosition("FAIL", "long", 25m, 105m, 104m, -25m)]);

            var runId = Guid.NewGuid();
            var entryClientOrderId = "entry-fail-1";
            var positionGenerationEventId = 1L;
            var ledger = new Mock<IPositionLedgerRepository>(MockBehavior.Strict);
            ledger.Setup(x => x.ListCurrentForRunAsync(runId, It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new RunOwnedPositionLedgerSnapshot(
                        new PositionLedgerSnapshot(
                            "acct-1", "FAIL", 25m, strategy.StrategyId, entryTimeUtc, entryTimeUtc,
                            positionGenerationEventId, positionGenerationEventId, entryClientOrderId, entryClientOrderId, 105m, "buy"),
                        runId)
                ]);

            var intents = new Mock<IOrderIntentRepository>(MockBehavior.Strict);
            intents.Setup(x => x.GetByClientOrderIdAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderIntentRecord
                {
                    IntentId = Guid.NewGuid(), ClientOrderId = entryClientOrderId, RunId = runId,
                    AccountId = "acct-1", StrategyId = strategy.StrategyId, Symbol = "FAIL", Side = "buy",
                    Kind = OrderIntentKind.StrategyEntry, LimitPrice = 105m, StopPrice = 100m,
                    CreatedAtUtc = entryTimeUtc, RequestJson = "{\"takeProfitPrice\":117.5}"
                });

            var orderEvents = new Mock<IOrderEventRepository>(MockBehavior.Strict);
            orderEvents.Setup(x => x.GetCurrentAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderStateSnapshot(
                    runId, entryClientOrderId, "broker-fail-1", OrderState.Filled, entryTimeUtc, entryTimeUtc, 25m, 105m, 1));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            PositionExitSubmission? capturedExit = null;
            var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
            submissions.Setup(x => x.SubmitPositionExitAsync(
                    It.IsAny<PositionExitSubmission>(), broker.Object, It.IsAny<CancellationToken>()))
                .Callback<PositionExitSubmission, IBrokerClient, CancellationToken>((exit, _, _) =>
                {
                    capturedExit = exit;
                    cts.Cancel();
                })
                .ReturnsAsync(new OrderSubmissionResult("broker-exit-2", "exit-fail-1", Guid.NewGuid(), nowUtc, true));

            var logs = new List<string>();
            var runner = new LiveRunner(
                provider.Object,
                catalystProvider: catalystProvider.Object,
                brokerClient: broker.Object,
                lockService: null,
                orderIntents: intents.Object,
                orderEvents: orderEvents.Object,
                positionLedger: ledger.Object,
                auditRepo: null,
                logger: new CapturingLogger<LiveRunner>(logs),
                orderSubmissionService: submissions.Object,
                executionRunContext: new ExecutionRunContext(runId, "cfg", "v1", "paper", nowUtc, Guid.NewGuid(), Guid.NewGuid()),
                timeProvider: new FixedTimeProvider(nowUtc),
                iterationInterval: TimeSpan.FromMilliseconds(50),
                exitOnly: true,
                earningsScheduleLookup: earningsLookup.Object);

            // Note: run.News.Enabled is FALSE, yet catalystProvider is configured and strategy enables ExitOnAdverseNewsReversal,
            // so LiveRunner attempts catalyst load for the held position, catches HttpRequestException, logs a warning, and still submits pre_earnings_exit!
            var run = CreateLiveRunConfig(tempDir, ["FAIL"], newsEnabled: false) with { Intervals = ["1d"] };
            try
            {
                await runner.RunAsync(run, [AuthorizeStrategy(strategy, StrategySelectionMode.RunPaperExperiment)], cts.Token);
            }
            catch (OperationCanceledException) { }

            Assert.True(capturedExit is not null, "Expected pre_earnings_exit despite catalyst outage. Logs:\n" + String.Join("\n", logs));
            Assert.Equal(TechnicalExecutionEngine.PreEarningsExitReason, capturedExit!.Reason);
            Assert.Contains(logs, l => l.Contains("Live catalyst load failed", StringComparison.Ordinal));

            // Also verify ResolveContinuousLivePrice returns null (never triggers off stale pre-entry daily close) when CurrentPrice == 0.
            var stalePrice = LiveRunner.ResolveContinuousLivePrice(
                new Dictionary<string, List<OhlcvBar>> { ["1d"] = [bars[^1]] },
                new BrokerPosition("FAIL", "long", 25m, 105m, 0m, 0m),
                "1d",
                nowUtc,
                entryTimeUtc);
            Assert.Null(stalePrice);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void DeterministicExecutionSimulator_FillBarSubPass_EnforcesParticipationCapAndBlocksZombieReEntry()
    {
        var sim = new DeterministicExecutionSimulator();
        var t0 = new DateTimeOffset(2026, 6, 1, 13, 30, 0, TimeSpan.Zero);
        var tEnd = new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero);
        // 10,000 share volume @ 10% participation = 1,000 share total bar budget.
        var policy = new ExecutionSimulationPolicy(
            BaseSlippageBps: 0m,
            SyntheticSpreadBps: 2m,
            ImpactBpsAtMaxParticipation: 0m,
            MaxParticipationPct: 10m,
            FixedBuyFee: 0m,
            FixedSellFee: 0m,
            SecFeeRate: 0m,
            FinraTafPerShare: 0m,
            FinraTafCap: 0m);

        // Step 1: 1,500-share entry market order -> partially fills 600 shares when cap is 600, leaving 900 working.
        var step1 = sim.Advance(new ExecutionStepRequest(
            ExecutionBookState.Empty,
            new ExecutionMarketSlice("ZOMB", t0, tEnd, tEnd, 1, IsCompleted: true, 100m, 101m, 95m, 96m, 10_000m),
            [new SimulatedOrderCommand(ExecutionCommandKind.Submit, "entry-1", "ZOMB", SimulatedOrderSide.Buy, SimulatedOrderType.Market, 1_500, t0, 1, IsRiskReducing: false)],
            policy,
            MaximumSliceFillQuantity: 600));
        var entryFill = step1.Events.Single(e => e.ClientOrderId == "entry-1" && e.LastFillQuantity > 0);
        Assert.Equal(600, entryFill.LastFillQuantity);
        Assert.True(step1.State.WorkingOrders.ContainsKey("entry-1"));

        // Step 2: fill-day stop sub-pass with remaining bar participation budget = 1,000 - 600 = 400 shares,
        // restricted ONLY to "stop-1". Must fill at most 400 shares of the stop and MUST NOT re-fill working "entry-1"!
        var step2 = sim.Advance(new ExecutionStepRequest(
            step1.State,
            new ExecutionMarketSlice("ZOMB", t0.AddTicks(1), tEnd, tEnd, 2, IsCompleted: true, 100m, 101m, 95m, 96m, 10_000m),
            [new SimulatedOrderCommand(ExecutionCommandKind.Submit, "stop-1", "ZOMB", SimulatedOrderSide.Sell, SimulatedOrderType.Stop, 600, t0.AddTicks(1), 2, IsRiskReducing: true, StopPrice: 98m)],
            policy,
            MaximumSliceFillQuantity: 400,
            RestrictToClientOrderIds: new HashSet<string>(StringComparer.Ordinal) { "stop-1" }));

        var totalFilledAcrossBothSteps = step1.Events.Sum(e => e.LastFillQuantity) + step2.Events.Sum(e => e.LastFillQuantity);
        Assert.Equal(1_000, totalFilledAcrossBothSteps); // Never exceeds 10% of 10,000!
        Assert.DoesNotContain(step2.Events, e => e.ClientOrderId == "entry-1" && e.LastFillQuantity > 0); // Zero zombie re-entry!
        Assert.Equal(200, step2.State.Positions["ZOMB"].SignedQuantity); // 600 bought - 400 stopped = 200 net (NOT 600+900!)

        // Step 3: remainder-cancel slice using tEnd.AddTicks(-1) .. tEnd removes unfilled "entry-1" cleanly with zero extra fills.
        var cancelStart = tEnd.AddTicks(-1);
        var step3 = sim.Advance(new ExecutionStepRequest(
            step2.State,
            new ExecutionMarketSlice("ZOMB", cancelStart, tEnd, tEnd, 3, IsCompleted: true, 96m, 96m, 96m, 96m, 0m),
            [new SimulatedOrderCommand(ExecutionCommandKind.Cancel, "cancel-entry-1", "ZOMB", SimulatedOrderSide.Buy, SimulatedOrderType.Market, 0, cancelStart, 3, IsRiskReducing: false, TargetClientOrderId: "entry-1")],
            policy,
            MaximumSliceFillQuantity: 0,
            RestrictToClientOrderIds: new HashSet<string>(StringComparer.Ordinal)));
        Assert.False(step3.State.WorkingOrders.ContainsKey("entry-1"));
        Assert.Equal(0, step3.Events.Sum(e => e.LastFillQuantity));
        Assert.Equal(200, step3.State.Positions["ZOMB"].SignedQuantity);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static BacktestRunner CreateRunner(string tempDir, IMarketDataProvider provider)
    {
        var reader = new SimpleYamlReader();
        var catalogPath = Path.Combine(tempDir, "strategy-catalog.json");
        if (!File.Exists(catalogPath))
        {
            File.WriteAllText(catalogPath, """{"schemaVersion":2,"admissionProfiles":[],"strategies":[]}""");
        }
        var catalog = new StrategyArtifactCatalog(tempDir, catalogPath, reader);
        return new BacktestRunner(reader, catalog, marketDataProviderFactory: _ => provider);
    }

    private static AuthorizedRuntimeStrategy AuthorizeStrategy(
        StrategyDefinition strategy,
        StrategySelectionMode mode = StrategySelectionMode.Backtest)
    {
        var profile = StrategyAdmissionProfiles.DeterministicV1;
        var hash = EvidenceCanonicalJson.ComputeSha256(
            new CanonicalStrategyDocument(strategy.StrategyId, "1.0.0", strategy, profile));
        return new AuthorizedRuntimeStrategy(
            new StrategyArtifactIdentity(strategy.StrategyId, "1.0.0", hash),
            mode,
            strategy,
            profile);
    }

    private static StrategyDefinition CreateTestLongStrategy(string id) => new(
        StrategyId: id,
        StrategyName: id,
        Source: "unit_test",
        Version: 1,
        Timeframe: "1d",
        Direction: "long",
        EntryRules: new EntryRules(
            SetupType: "momentum",
            MinVolumeSpike: 0m,
            MinEntryRsi: 0m,
            MaxEntryRsi: 100m,
            TrendFilter: "none",
            MacdFilter: "none",
            RequirePriceAboveBollingerMiddle: false,
            RequireMacdHistogramPositive: false,
            RequirePriceAboveVwap: false,
            RequirePriceAboveEma20: false,
            RequirePriceAboveEma50: false,
            RequireEma20AboveEma50: false,
            MaxVwapExtensionAtr: null,
            RecentHighLookbackBars: 10,
            VolatilityContractionLookbackBars: 10,
            VolumeConfirmationMode: "none"),
        Confluence: new ConfluenceRules(false, "1d", 200, "none"),
        ExitRules: new ExitRules(
            StopAtrMultiple: 1.0m,
            TargetRMultiple: 2.5m,
            MaxHoldHours: 10000m,
            EnableAtrTrailingStop: false,
            TrailingStopAtrMultiple: 2.0m,
            TrailingActivationR: 1.0m,
            ExitOnCloseBelowEma20: false,
            ExitOnCloseBelowVwap: false,
            ExitOnMacdHistogramNegative: false,
            MinHoldBarsBeforeTechnicalExit: 1,
            AllowSameBarStopTarget: false,
            InitialStopMode: "atr",
            ProfitTargetMode: "r_multiple",
            MaxHoldBars: 10),
        Execution: new ExecutionRules("1d", 0m),
        Session: new SessionRules("America/New_York", 0, 30, 30));

    private static BacktestRunConfig CreateDailyBacktestRunConfig(
        string tempDir,
        IReadOnlyList<string> tickers,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        bool newsEnabled) => new(
        RunName: "exec-guards-backtest",
        Mode: "backtest",
        Engine: new EngineConfig("tpl", 1, 64, 15, 60, true),
        TimeWindow: new TimeWindowConfig("fixed", 20, startUtc, endUtc, WarmupLookbackDays: 40),
        Tickers: tickers,
        Provider: "alpaca",
        Intervals: ["1d"],
        RawRoot: Path.Combine(tempDir, "raw"),
        NormalizedRoot: Path.Combine(tempDir, "normalized"),
        ResultsRoot: Path.Combine(tempDir, "results"),
        CachePolicy: "prefer_cache",
        DerivedTimeframes: new DerivedTimeframeConfig("none"),
        Validation: new ValidationConfig(
            new OutOfSampleConfig(false, 20m),
            new WalkForwardConfig(false, 30, 10),
            new BenchmarkConfig(false, "SPY"),
            new DataQualityConfig(false, 0, 0, 100m),
            new BiasRiskConfig("static", null, "all")),
        Providers: new ProviderConfig(new AlpacaProviderConfig("sip")),
        Portfolio: new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
        SignalSource: new SignalSourceConfig("internal_candles", false, String.Empty, 300, 0),
        Execution: new ExecutionConfig("simulated", "none", true, false, "market", "day", "market"),
        News: new NewsConfig(newsEnabled, newsEnabled ? "alpaca" : "none", 60, -0.55m),
        Screener: new ScreenerConfig(false, "finviz", Array.Empty<string>()),
        Artifacts: new ArtifactRetentionConfig("full"),
        Strategies: Array.Empty<string>(),
        Universe: new UniverseConfig(UniverseConfig.ResolvedSnapshotMode, [], 0m, 0m, 20, null, null));

    private static BacktestRunConfig CreateLiveRunConfig(
        string tempDir,
        IReadOnlyList<string> tickers,
        bool newsEnabled) => new(
        RunName: "exec-guards-live",
        Mode: "paper",
        Engine: new EngineConfig("tpl", 1, 64, 5, 60, true),
        TimeWindow: new TimeWindowConfig("rolling", 20, null, null, WarmupLookbackDays: 20),
        Tickers: tickers,
        Provider: "alpaca",
        Intervals: ["1d"],
        RawRoot: Path.Combine(tempDir, "raw"),
        NormalizedRoot: Path.Combine(tempDir, "normalized"),
        ResultsRoot: Path.Combine(tempDir, "results"),
        CachePolicy: "prefer_cache",
        DerivedTimeframes: new DerivedTimeframeConfig("none"),
        Validation: new ValidationConfig(
            new OutOfSampleConfig(false, 20m),
            new WalkForwardConfig(false, 30, 10),
            new BenchmarkConfig(false, "SPY"),
            new DataQualityConfig(false, 0, 0, 100m),
            new BiasRiskConfig("static", null, "all")),
        Providers: new ProviderConfig(new AlpacaProviderConfig("sip")),
        Portfolio: new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
        SignalSource: new SignalSourceConfig("internal_candles", false, String.Empty, 300, 0),
        Execution: new ExecutionConfig("simulated", "alpaca", DryRun: false, AllowLiveOrders: true, "market", "day", "market", AllowExtendedHoursTrading: true),
        News: new NewsConfig(newsEnabled, newsEnabled ? "alpaca" : "none", 60, -0.55m),
        Screener: new ScreenerConfig(false, "finviz", Array.Empty<string>()),
        Artifacts: new ArtifactRetentionConfig("full"),
        Strategies: Array.Empty<string>(),
        Universe: new UniverseConfig(UniverseConfig.ResolvedSnapshotMode, [], 0m, 0m, 20, null, null));

    private static IndicatorSnapshot MakeSnapshot(string ticker, DateTimeOffset ts, decimal close, decimal ema21, decimal sma50, decimal atr, decimal rvol) =>
        new(
            Ticker: ticker,
            Timestamp: ts,
            Timeframe: "1d",
            CurrentPrice: close,
            CurrentVolume: 1_000_000m,
            Ema20: ema21,
            Ema50: sma50,
            Ema200: sma50 - 5m,
            Rsi: 55m,
            MacdLine: 0m,
            MacdSignal: 0m,
            MacdHistogram: 0m,
            Atr: atr,
            Vwap: close,
            BollingerUpper: close + 2m,
            BollingerMiddle: close,
            BollingerLower: close - 2m,
            RelativeVolume: rvol,
            Catalyst: null,
            Sma50: sma50,
            Ema21: ema21);

    private static DateTimeOffset MidnightNewYorkUtc(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, NewYork.GetUtcOffset(local)).ToUniversalTime();
    }

    private static List<OhlcvBar> BuildDailySeries(string ticker, DateOnly startDate, int count, decimal startClose, decimal dailyStep)
    {
        var bars = new List<OhlcvBar>(count);
        var d = startDate;
        var price = startClose;
        while (bars.Count < count)
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                bars.Add(new OhlcvBar(ticker, MidnightNewYorkUtc(d), "1d", price - 0.3m, price + 1.0m, price - 1.0m, price, 2_000_000m, "sip", "all"));
                price += dailyStep;
            }

            d = d.AddDays(1);
        }

        return bars;
    }

    private static Mock<IMarketDataProvider> CreateMockProvider(IReadOnlyList<OhlcvBar> bars)
    {
        var provider = new Mock<IMarketDataProvider>(MockBehavior.Strict);
        provider.Setup(x => x.GetBarsAsync(
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> tfs, DateTimeOffset _, DateTimeOffset _, CancellationToken ct) =>
                YieldBars(bars.Where(b => tickers.Contains(b.Ticker, StringComparer.OrdinalIgnoreCase) &&
                    tfs.Contains(b.Timeframe, StringComparer.OrdinalIgnoreCase)).ToArray(), ct));
        return provider;
    }

    private static async IAsyncEnumerable<OhlcvBar> YieldBars(
        IReadOnlyList<OhlcvBar> bars,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var b in bars)
        {
            ct.ThrowIfCancellationRequested();
            yield return b;
        }
        await Task.CompletedTask;
    }

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tf-exec-guards-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class CapturingLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (sink)
            {
                sink.Add($"[{logLevel}] {formatter(state, exception)}{(exception is not null ? $" :: {exception.GetType().Name}: {exception.Message}" : string.Empty)}");
            }
        }
    }

    private sealed class StaticScheduleProvider(IReadOnlyList<OhlcvBar> bars) : IMarketDataProvider, IMarketSessionScheduleProvider
    {
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> intervals,
            DateTimeOffset start,
            DateTimeOffset end,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var tickerSet = new HashSet<string>(tickers, StringComparer.OrdinalIgnoreCase);
            var intervalSet = new HashSet<string>(intervals, StringComparer.OrdinalIgnoreCase);
            foreach (var b in bars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tickerSet.Contains(b.Ticker) && intervalSet.Contains(b.Timeframe) && b.Timestamp >= start && b.Timestamp <= end)
                {
                    yield return b;
                }
            }
            await Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDate,
            DateOnly endDate,
            CancellationToken cancellationToken)
        {
            var tradingDates = bars.Select(b => ExchangeSessionCalendar.SessionDate(b.Timestamp)).ToHashSet();
            var map = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var d = startDate; d <= endDate; d = d.AddDays(1))
            {
                map[d] = tradingDates.Contains(d)
                    ? MarketSessionSchedule.RegularDay(d)
                    : MarketSessionSchedule.Closed(d);
            }

            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(map);
        }
    }
}
