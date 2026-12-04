using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Data.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Tests;

/// <summary>
/// Focused Tier-2 unit and parity tests for Offline Replay Track 1B:
/// bounded-tail StrategyDecisionRequestAssembler audit identity, catalyst memoization & dual-clock windows,
/// buffered zero-idle-handle BacktestCandidateJournal, single-pass BuildDataQuality, and streaming BuildMissedMoveAudits.
/// </summary>
public sealed class OfflineReplayTrack1BTests
{
    // Bounded-tail slicing (both via maxBarsPerTimeframe and via pre-sliced ring buffer + totalCompletedBarsByTimeframe)
    // must produce byte-identical StrategyMarketStateEvidence.Hash, CandidateId, and decision outcomes vs full-prefix assembly.
    [Fact]
    public void BoundedTailSlicing_PreservesExactMarketStateHashCandidateIdAndDecisionOutcome()
    {
        var root = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        var artifact = catalog.GetSnapshot().ExecutableArtifacts
            .Single(item => item.Identity.StrategyId == "technical.ema21-trend-pullback" &&
                            item.Identity.SemanticVersion == "1.1.0");
        var runtime = new AuthorizedRuntimeStrategy(
            artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);

        var start = new DateTimeOffset(2025, 1, 2, 5, 0, 0, TimeSpan.Zero);
        var bars = Enumerable.Range(0, 265)
            .Select(i =>
            {
                var close = 100m + (i * 0.25m) + (i % 4 == 0 ? -0.4m : 0.3m);
                var ts = start.AddDays(i);
                return new OhlcvBar("AAPL", ts, "1d", close - 0.3m, close + 1.2m, close - 1.1m, close,
                    1_200_000m + (i * 1_000m), "sip", "raw", KnownAtUtc: ts.AddDays(1),
                    CoverageVerifiedThroughUtc: ts.AddDays(1));
            })
            .ToArray();
        var rawProfile = new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion, 20, 10, "America/New_York",
            operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
        var snapshots = new IndicatorEngine(rawProfile).Compute(bars);
        var asOfUtc = bars[^1].Timestamp.AddDays(1);
        var runId = Guid.NewGuid();
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", bars[^1].Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("AAPL", setupKey, asOfUtc, asOfUtc.AddDays(1)) with { IsPersisted = true };
        var eligible = new StrategyEligibilityEvidence(true, "ok", "ok", asOfUtc, "{}");
        var kernel = new StrategyDecisionKernel();

        var fullRequest = StrategyDecisionRequestAssembler.Create(
            runtime, "AAPL",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = snapshots },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 260, runId);

        var boundedCapRequest = StrategyDecisionRequestAssembler.Create(
            runtime, "AAPL",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = snapshots },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 260, runId,
            maxBarsPerTimeframe: 80);

        var tailBars = bars[^80..];
        var tailSnaps = snapshots.Skip(snapshots.Count - 80).ToArray();
        var ringBufferRequest = StrategyDecisionRequestAssembler.Create(
            runtime, "AAPL",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = tailBars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = tailSnaps },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 260, runId,
            totalCompletedBarsByTimeframe: new Dictionary<string, int> { ["1d"] = bars.Length });

        Assert.Equal(80, boundedCapRequest.BarsByTimeframe["1d"].Length);
        Assert.Equal(80, ringBufferRequest.BarsByTimeframe["1d"].Length);
        Assert.Equal(fullRequest.Candidate.MarketState.CompletedBarsByTimeframe["1d"],
            boundedCapRequest.Candidate.MarketState.CompletedBarsByTimeframe["1d"]);
        Assert.Equal(fullRequest.Candidate.MarketState.CompletedBarsByTimeframe["1d"],
            ringBufferRequest.Candidate.MarketState.CompletedBarsByTimeframe["1d"]);
        Assert.Equal(fullRequest.Candidate.MarketState.IsWarm, boundedCapRequest.Candidate.MarketState.IsWarm);
        Assert.Equal(fullRequest.Candidate.MarketState.IsWarm, ringBufferRequest.Candidate.MarketState.IsWarm);
        Assert.Equal(fullRequest.Candidate.MarketState.StateFingerprint, boundedCapRequest.Candidate.MarketState.StateFingerprint);
        Assert.Equal(fullRequest.Candidate.MarketState.StateFingerprint, ringBufferRequest.Candidate.MarketState.StateFingerprint);
        Assert.Equal(fullRequest.Candidate.CandidateId, boundedCapRequest.Candidate.CandidateId);
        Assert.Equal(fullRequest.Candidate.CandidateId, ringBufferRequest.Candidate.CandidateId);

        var fullDecision = kernel.Evaluate(fullRequest);
        var boundedDecision = kernel.Evaluate(boundedCapRequest);
        var ringDecision = kernel.Evaluate(ringBufferRequest);
        Assert.NotNull(fullDecision.Signal);
        Assert.NotNull(boundedDecision.Signal);
        Assert.NotNull(ringDecision.Signal);
        Assert.Equal(fullDecision.State, boundedDecision.State);
        Assert.Equal(fullDecision.State, ringDecision.State);
        Assert.Equal(fullDecision.Direction, boundedDecision.Direction);
        Assert.Equal(fullDecision.Direction, ringDecision.Direction);
        Assert.Equal(fullDecision.NoEntryReason, boundedDecision.NoEntryReason);
        Assert.Equal(fullDecision.NoEntryReason, ringDecision.NoEntryReason);
        Assert.Equal(fullDecision.OrderPlan, boundedDecision.OrderPlan);
        Assert.Equal(fullDecision.OrderPlan, ringDecision.OrderPlan);
        Assert.Equal(fullDecision.SemanticDecisionSha256, boundedDecision.SemanticDecisionSha256);
        Assert.Equal(fullDecision.SemanticDecisionSha256, ringDecision.SemanticDecisionSha256);
    }

    // On a TRIGGERED (OrderPlan != null) setup, bounded-tail slicing must canonicalize OrderPlan.StopContextIndex onto
    // the full completed series so OrderPlan, SemanticDecisionSha256, and CreateExecutionSignal match full-prefix bit-for-bit.
    [Fact]
    public void BoundedTailSlicing_TriggeredTradePreservesCanonicalStopContextIndexOrderPlanHashAndExecutionSignal()
    {
        var root = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        var artifact = catalog.GetSnapshot().ExecutableArtifacts
            .Single(item => item.Identity.StrategyId == "technical.bollinger-squeeze-breakout" &&
                            item.Identity.SemanticVersion == "1.0.0");
        var runtime = new AuthorizedRuntimeStrategy(
            artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);

        var start = new DateTimeOffset(2025, 1, 6, 5, 0, 0, TimeSpan.Zero); // Monday
        var bars = new OhlcvBar[265];
        for (var i = 0; i < 265; i++)
        {
            var ts = start.AddDays(i + (i / 5 * 2));
            if (i < 245)
            {
                // Steadily tapering volatility across bars 0..244 so bar 263's width ranks strictly in the bottom 15% of its 60-bar window.
                var amplitude = 6m * (1m - (i / 300m));
                var close = 100m + ((i % 2 == 0 ? 1m : -1m) * amplitude);
                bars[i] = new OhlcvBar("AAPL", ts, "1d", close - 0.5m, close + 2m, close - 2m, close,
                    1_000_000m, "sip", "raw", KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
            }
            else if (i < 264)
            {
                // Tight Bollinger squeeze in the final 19 completed sessions (bars 245..263) with monotonically tightening closes.
                var amplitude = Math.Max(0.02m, 0.25m - ((i - 245) * 0.012m));
                var close = 100m + ((i % 2 == 0 ? 1m : -1m) * amplitude);
                bars[i] = new OhlcvBar("AAPL", ts, "1d", close - 0.05m, close + 0.15m, close - 0.15m, close,
                    1_000_000m, "sip", "raw", KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
            }
            else
            {
                // Bar 264: strong breakout above 10-session high on 2.5x RVOL with CLV >= 0.75.
                bars[i] = new OhlcvBar("AAPL", ts, "1d", 101m, 108m, 100.5m, 107.8m,
                    2_500_000m, "sip", "raw", KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
            }
        }

        var rawProfile = new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion, 20, 10, "America/New_York",
            operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
        var snapshots = new IndicatorEngine(rawProfile).Compute(bars);
        var asOfUtc = bars[^1].Timestamp.AddDays(1);
        var runId = Guid.NewGuid();
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", bars[^1].Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("AAPL", setupKey, asOfUtc, asOfUtc.AddDays(1)) with { IsPersisted = true };
        var eligible = new StrategyEligibilityEvidence(true, "ok", "ok", asOfUtc, "{}");
        var kernel = new StrategyDecisionKernel();

        var fullRequest = StrategyDecisionRequestAssembler.Create(
            runtime, "AAPL",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = snapshots },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 260, runId);

        var boundedCapRequest = StrategyDecisionRequestAssembler.Create(
            runtime, "AAPL",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = snapshots },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 260, runId,
            maxBarsPerTimeframe: 80);

        var tailBars = bars[^80..];
        var tailSnaps = snapshots.Skip(snapshots.Count - 80).ToArray();
        var ringBufferRequest = StrategyDecisionRequestAssembler.Create(
            runtime, "AAPL",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = tailBars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = tailSnaps },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 260, runId,
            totalCompletedBarsByTimeframe: new Dictionary<string, int> { ["1d"] = bars.Length });

        var fullDecision = kernel.Evaluate(fullRequest);
        var boundedDecision = kernel.Evaluate(boundedCapRequest);
        var ringDecision = kernel.Evaluate(ringBufferRequest);

        Assert.True(fullDecision.IsTriggered, $"Expected full breakout trigger; reason={fullDecision.NoEntryReason}");
        Assert.NotNull(fullDecision.OrderPlan);
        Assert.Equal(264, fullDecision.OrderPlan!.StopContextIndex);
        Assert.Equal(fullDecision.OrderPlan, boundedDecision.OrderPlan);
        Assert.Equal(fullDecision.OrderPlan, ringDecision.OrderPlan);
        Assert.Equal(fullDecision.SemanticDecisionSha256, boundedDecision.SemanticDecisionSha256);
        Assert.Equal(fullDecision.SemanticDecisionSha256, ringDecision.SemanticDecisionSha256);

        // CreateExecutionSignal works identically whether given full 265-bar snapshots or 80-bar tail snapshots.
        var fullExec = StrategyDecisionRequestAssembler.CreateExecutionSignal(fullDecision.Signal!, fullDecision.OrderPlan, snapshots);
        var tailExec = StrategyDecisionRequestAssembler.CreateExecutionSignal(ringDecision.Signal!, ringDecision.OrderPlan!, tailSnaps);
        Assert.Equal(fullExec.Timestamp, tailExec.Timestamp);
        Assert.Equal(fullExec.CurrentPrice, tailExec.CurrentPrice);
        Assert.Equal(fullExec.CurrentAtr, tailExec.CurrentAtr);
        Assert.Equal(fullExec.SetupStructuralStopPrice, tailExec.SetupStructuralStopPrice);
    }

    // Catalyst snapshot hashing must scale O(articles) across repeated decision bars, and windowed reads must preserve
    // both backfilled publication timestamps (News ORB +5m) and observed-receipt timestamps (Rubber Band 48h veto).
    [Fact]
    public async Task CatalystHistoryWindowAndMemoization_PreservesDualClocksAndHashesOncePerArticle()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-catalyst-1b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var origin = new DateTimeOffset(2026, 3, 1, 14, 0, 0, TimeSpan.Zero);
            var articles = new List<CatalystEvent>();
            for (var i = 0; i < 20; i++)
            {
                var published = origin.AddDays(i);
                articles.Add(new CatalystEvent(
                    "NVDA", published, CatalystType.EarningsRelease, $"Article {i}", 0.5m, Provider: "alpaca", ExternalId: $"ext-{i}",
                    ReceivedAt: published.AddMinutes(2), DecisionAvailableAt: published.AddMinutes(3),
                    ClassificationVersion: "finbert-v1", AvailabilityEvidence: "observed_receipt"));
            }

            // Backfilled historical article: published on day 18, observed receipt 40 days later (must appear in News ORB window).
            var backfilledPublished = origin.AddDays(18).AddHours(1);
            var backfilled = new CatalystEvent(
                "NVDA", backfilledPublished, CatalystType.EarningsRelease, "Backfilled Earnings", 0.7m, Provider: "alpaca", ExternalId: "ext-backfill",
                ReceivedAt: origin.AddDays(58), DecisionAvailableAt: origin.AddDays(58),
                ClassificationVersion: "finbert-v1", AvailabilityEvidence: "historical_backfill");
            articles.Add(backfilled);

            // Delayed-receipt article: published 10 days earlier, received on day 18 (must appear in Rubber Band window).
            var delayedReceipt = new CatalystEvent(
                "NVDA", origin.AddDays(8), CatalystType.RegulatoryFiling, "Late Receipt Filing", -0.4m, Provider: "alpaca", ExternalId: "ext-late",
                ReceivedAt: origin.AddDays(18).AddHours(2), DecisionAvailableAt: origin.AddDays(18).AddHours(2),
                ClassificationVersion: "finbert-v1", AvailabilityEvidence: "observed_receipt");
            articles.Add(delayedReceipt);

            using var history = new BacktestCatalystHistory(Path.Combine(root, "catalysts.sqlite"));
            var series = await history.AddAsync("NVDA", ToAsync(articles), CancellationToken.None);

            // Window around day 18 [day 17..day 19] must include backfilled (by published), delayedReceipt (by available), and day 17/18/19 ordinary articles.
            var window = series.ReadWindow(origin.AddDays(17), origin.AddDays(19));
            Assert.Contains(window, item => item.ExternalId == "ext-backfill");
            Assert.Contains(window, item => item.ExternalId == "ext-late");
            Assert.DoesNotContain(window, item => item.ExternalId == "ext-0");
            Assert.DoesNotContain(window, item => item.ExternalId == "ext-10");

            // Memoization check across 50 sequential Create() calls using BacktestCatalystHistory.Series.
            var repoRoot = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var artifact = catalog.GetSnapshot().ExecutableArtifacts
                .Single(item => item.Identity.StrategyId == "technical.rubber-band-reclaim" &&
                                item.Identity.SemanticVersion == "1.0.0");
            var runtime = new AuthorizedRuntimeStrategy(
                artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);

            var dailyBars = Enumerable.Range(0, 60).Select(i =>
            {
                var ts = origin.AddDays(i - 30);
                return new OhlcvBar("NVDA", ts, "1d", 100m, 102m, 99m, 101m, 1_000_000m, "sip", "split_only",
                    KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
            }).ToArray();
            var dailySnaps = new IndicatorEngine().Compute(dailyBars);
            var runId = Guid.NewGuid();
            var eligible = new StrategyEligibilityEvidence(true, "ok", "ok", origin, "{}");

            var hashesBefore = StrategyDecisionRequestAssembler.CatalystHashComputations;
            for (var barIndex = 10; barIndex < 60; barIndex++)
            {
                var asOfUtc = dailyBars[barIndex].Timestamp.AddDays(1);
                var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", dailyBars[barIndex].Timestamp);
                var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("NVDA", setupKey, asOfUtc, asOfUtc.AddDays(1));
                StrategyDecisionRequestAssembler.Create(
                    runtime, "NVDA",
                    new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars },
                    new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
                    series, asOfUtc, discovery, eligible, eligible,
                    StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
                    requiredWarmupBars: 20, runId,
                    maxCatalystLookback: TimeSpan.FromHours(72));
            }
            var seriesHashes = StrategyDecisionRequestAssembler.CatalystHashComputations - hashesBefore;
            Assert.True(seriesHashes <= articles.Count,
                $"Expected O(articles) <= {articles.Count} catalyst hashes across 50 bars, but computed {seriesHashes}.");

            // Memoization check for in-memory array passed across 50 bars.
            var memoryBefore = StrategyDecisionRequestAssembler.CatalystHashComputations;
            for (var barIndex = 10; barIndex < 60; barIndex++)
            {
                var asOfUtc = dailyBars[barIndex].Timestamp.AddDays(1);
                var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", dailyBars[barIndex].Timestamp);
                var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("NVDA", setupKey, asOfUtc, asOfUtc.AddDays(1));
                StrategyDecisionRequestAssembler.Create(
                    runtime, "NVDA",
                    new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars },
                    new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
                    articles, asOfUtc, discovery, eligible, eligible,
                    StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
                    requiredWarmupBars: 20, runId);
            }
            var memoryHashes = StrategyDecisionRequestAssembler.CatalystHashComputations - memoryBefore;
            Assert.Equal(articles.Count, memoryHashes);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Buffered BacktestCandidateJournal holds zero idle file streams or SQLite connections, batches OS flushes,
    // and preserves exact NDJSON + SQLite compatibility with CandidateAuditExporter.
    [Fact]
    public async Task BufferedCandidateJournal_HoldsZeroIdleHandlesBatchesFlushesAndExportsExactAudit()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-journal-1b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "buffered.ndjson");
        try
        {
            var run = BacktestCandidateJournal.CreateRun(new { Fixture = "buffered-1b" }, "buffered-1b", DateTimeOffset.UnixEpoch);
            var ids = new List<Guid>();
            long flushes;
            using (var journal = new BacktestCandidateJournal(path))
            {
                Assert.Equal(0, journal.OpenJournalStreamCount);
                Assert.Equal(0, journal.ActiveStateConnections);

                for (var i = 0; i < 40; i++)
                {
                    var candidate = new CandidateRecord
                    {
                        CandidateId = Guid.NewGuid(),
                        RunId = run.RunId,
                        Symbol = "SYM" + (i % 5),
                        State = StrategyCandidateState.Discovered,
                        DiscoveredAtUtc = DateTimeOffset.UnixEpoch.AddMinutes(i)
                    };
                    ids.Add(candidate.CandidateId);
                    await journal.UpsertDiscoveryAsync(run, candidate);
                    await journal.ApplyDecisionAsync(run, candidate.CandidateId, 0, "hash-" + i,
                        candidate.DiscoveredAtUtc.AddHours(1),
                        [new(StrategyCandidateState.Discovered, StrategyCandidateState.DataWarming,
                            candidate.DiscoveredAtUtc, "warm", "test", "{}")]);
                    Assert.Equal(0, journal.OpenJournalStreamCount);
                    Assert.Equal(0, journal.ActiveStateConnections);
                }

                // Read-your-own-writes works seamlessly even for buffered entries, and exceeding 64 writes auto-flushes before explicit Flush().
                Assert.True(journal.JournalFlushCount >= 1);
                var last = await journal.GetAsync(ids[^1]);
                Assert.Equal(1, last!.Version);
                Assert.Single(await journal.GetTransitionsAsync(ids[^1]));

                journal.Flush(flushToDisk: true);
                flushes = journal.JournalFlushCount;
                Assert.Equal(0, journal.OpenJournalStreamCount);
                Assert.Equal(0, journal.ActiveStateConnections);
                journal.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => journal.GetAsync(ids[0]));
            }

            // 80 logical writes (40 discoveries + 40 decisions) must batch into far fewer than 80 OS flushes.
            Assert.InRange(flushes, 1, 4);

            var ndjsonRecords = File.ReadLines(path)
                .Select(line => JsonSerializer.Deserialize<BacktestCandidateJournalEntry>(line)!)
                .ToArray();
            Assert.Equal(80, ndjsonRecords.Length);

            using var exported = new MemoryStream();
            using var evidence = new CandidateEvidenceIndex(Path.Combine(root, "evidence.sqlite"), Guid.NewGuid().ToString("D"), create: true);
            var exportedCount = await CandidateAuditExporter.WriteAsync(exported, [path], evidence, CancellationToken.None);
            Assert.Equal(40, exportedCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Single-pass BuildDataQuality matches the exact duplicate, invalid OHLC, negative/zero volume, and warning counts
    // on both sorted and unsorted collections.
    [Fact]
    public void BuildDataQuality_SinglePassMatchesExactCountsOnSortedAndUnsortedSeries()
    {
        var profile = new SimpleYamlReader().ReadBacktestRun(Path.Combine(TestRepository.FindRoot(),
            "configs", "backtest", "swing-backtest-profile.yaml"));
        var t0 = new DateTimeOffset(2026, 1, 5, 5, 0, 0, TimeSpan.Zero);
        var sorted = new OhlcvBar[]
        {
            new("AAA", t0, "1d", 10m, 11m, 9m, 10.5m, 1000m),
            new("AAA", t0, "1d", 10m, 11m, 9m, 10.5m, 1000m), // Duplicate
            new("AAA", t0.AddDays(1), "1d", 10m, 9m, 11m, 10m, 0m), // Invalid OHLC + zero volume
            new("BBB", t0, "1d", 20m, 21m, 19m, 20.5m, -5m), // Negative volume
            new("BBB", t0.AddDays(1), "1d", 20m, 21m, 19m, 20.5m, 500m)
        };

        var sortedQuality = BacktestValidator.BuildDataQuality(profile, sorted);
        Assert.Equal(5, sortedQuality.TotalBarCount);
        Assert.Equal(1, sortedQuality.DuplicateBarCount);
        Assert.Equal(1, sortedQuality.InvalidOhlcCount);
        Assert.Equal(1, sortedQuality.NegativeVolumeCount);
        Assert.Equal(1, sortedQuality.ZeroVolumeCount);
        Assert.Contains(sortedQuality.Warnings, w => w.Contains("Duplicate bar count 1", StringComparison.Ordinal));
        Assert.Contains(sortedQuality.Warnings, w => w.Contains("Invalid OHLC bar count 1", StringComparison.Ordinal));
        Assert.Contains(sortedQuality.Warnings, w => w.Contains("Zero-volume bar percentage", StringComparison.Ordinal));

        // Unsorted order containing a non-adjacent duplicate must still report the exact same counts.
        var unsorted = new OhlcvBar[] { sorted[2], sorted[0], sorted[4], sorted[1], sorted[3] };
        var unsortedQuality = BacktestValidator.BuildDataQuality(profile, unsorted);
        Assert.Equal(sortedQuality.TotalBarCount, unsortedQuality.TotalBarCount);
        Assert.Equal(sortedQuality.DuplicateBarCount, unsortedQuality.DuplicateBarCount);
        Assert.Equal(sortedQuality.InvalidOhlcCount, unsortedQuality.InvalidOhlcCount);
        Assert.Equal(sortedQuality.NegativeVolumeCount, unsortedQuality.NegativeVolumeCount);
        Assert.Equal(sortedQuality.ZeroVolumeCount, unsortedQuality.ZeroVolumeCount);
        Assert.Equal(sortedQuality.Warnings, unsortedQuality.Warnings);
    }

    // Streaming BuildMissedMoveAudits produces exact field-for-field parity with the full-history reference algorithm
    // across interleaved timestamps, >100 surges, tie-breaking, peak-skip semantics, and captured trades.
    [Fact]
    public void BuildMissedMoveAudits_StreamingMatchesReferenceExactTop100AcrossInterleavedAndUnsortedBars()
    {
        var strategy = new SimpleYamlReader().ReadStrategy(Path.Combine(TestRepository.FindRoot(),
            "configs", "backtest", "strategies", "bollinger-squeeze-breakout.bt-v1.yaml"));
        var t0 = new DateTimeOffset(2025, 1, 2, 5, 0, 0, TimeSpan.Zero);
        var perSymbolBars = new List<OhlcvBar>();
        var interleavedBars = new List<OhlcvBar>();

        // 25 symbols x 90 daily bars with periodic >= 10% surges (produces > 100 total audits to test top-100 heap eviction).
        var tickers = Enumerable.Range(0, 25).Select(i => $"S{i:D2}").ToArray();
        var barsByTicker = new Dictionary<string, OhlcvBar[]>();
        for (var s = 0; s < tickers.Length; s++)
        {
            var arr = new OhlcvBar[90];
            for (var d = 0; d < 90; d++)
            {
                var baseClose = 100m;
                var surge = (d % 10 == 4) ? 10m + (s * 0.5m) + (d / 10) : 1m;
                arr[d] = new OhlcvBar(tickers[s], t0.AddDays(d), "1d", baseClose, baseClose + surge, baseClose - 1m, baseClose, 1_000_000m);
            }
            barsByTicker[tickers[s]] = arr;
            perSymbolBars.AddRange(arr);
        }
        for (var d = 0; d < 90; d++)
        {
            foreach (var ticker in tickers) interleavedBars.Add(barsByTicker[ticker][d]);
        }

        var trades = new List<BacktestTrade>
        {
            new("S05", strategy.StrategyName, "long", t0.AddDays(3), t0.AddDays(6), 10, 100m, 110m, 95m, 110m, "target", 100m, 2m, 98m, StrategyId: strategy.StrategyId)
        };

        var expected = ReferenceBuildMissedMoveAudits([strategy], trades, perSymbolBars);
        var actualGrouped = BacktestRunner.BuildMissedMoveAudits([strategy], trades, perSymbolBars);
        var actualInterleaved = BacktestRunner.BuildMissedMoveAudits([strategy], trades, interleavedBars);
        var actualReversed = BacktestRunner.BuildMissedMoveAudits([strategy], trades, Enumerable.Reverse(perSymbolBars).ToArray());

        // Mid-stream out-of-order bar arriving AFTER > lookaheadBars sorted bars must still match reference exactly.
        var midStreamUnsorted = new List<OhlcvBar>(perSymbolBars);
        var lateOutOfOrder = midStreamUnsorted[5];
        midStreamUnsorted.RemoveAt(5);
        midStreamUnsorted.Insert(45, lateOutOfOrder);
        var actualMidStreamUnsorted = BacktestRunner.BuildMissedMoveAudits([strategy], trades, midStreamUnsorted);

        Assert.Equal(100, expected.Count);
        AssertAuditsEqual(expected, actualGrouped);
        AssertAuditsEqual(expected, actualInterleaved);
        AssertAuditsEqual(expected, actualReversed);
        AssertAuditsEqual(expected, actualMidStreamUnsorted);
    }

    // Windowed catalyst assembly anchored at latestBar.Timestamp preserves Rubber Band's 48h fresh-news veto even when
    // the daily bar's KnownAtUtc / asOfUtc is delayed 12+ hours past midnight, and BacktestCatalystHistory indexes UpdatedAt.
    [Fact]
    public async Task RubberBandDelayedDailyKnownAt_PreservesFreshNewsVetoAndUpdatedAtUnderWindowedCatalysts()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-rb-window-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repoRoot = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
            var artifact = catalog.GetSnapshot().ExecutableArtifacts
                .Single(item => item.Identity.StrategyId == "technical.rubber-band-reclaim" &&
                                item.Identity.SemanticVersion == "1.0.0");
            var runtime = new AuthorizedRuntimeStrategy(
                artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);
            var featureSet = StrategySubscriptionPlan.ResolveFeatureSet(runtime.Definition);

            var start = new DateTimeOffset(2025, 1, 6, 5, 0, 0, TimeSpan.Zero); // Monday
            var bars = Enumerable.Range(0, 80).Select(i =>
            {
                var close = 100m + (i * 0.2m);
                var ts = start.AddDays(i + (i / 5 * 2));
                return new OhlcvBar("META", ts, "1d", close - 0.5m, close + 1.5m, close - 1.5m, close,
                    1_500_000m, "sip", "raw", KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
            }).ToArray();
            var rawProfile = new MarketEvidenceProfile(
                MarketEvidenceProfile.ProductionVersion, 20, 10, "America/New_York",
                operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
            var snapshots = new IndicatorEngine(rawProfile).Compute(bars);

            var latestTs = bars[^1].Timestamp;
            // Delayed decision cutoff: 36 hours after latestBar.Timestamp (12h past midnight).
            var delayedAsOfUtc = latestTs.AddHours(36);
            // Fresh news article published 47 hours before latestBar.Timestamp (inside 48h veto, 83h before delayedAsOfUtc!).
            var freshArticle = new CatalystEvent(
                "META", latestTs.AddHours(-47), CatalystType.NewsReport, "Fresh Material News", -0.2m,
                Provider: "alpaca", ExternalId: "rb-fresh-47h",
                ReceivedAt: latestTs.AddHours(-46), DecisionAvailableAt: latestTs.AddHours(-46),
                ClassificationVersion: "finbert-v1", AvailabilityEvidence: "observed_receipt");
            // Older article whose UpdatedAt falls inside the window must also be returned by ReadWindow.
            var revisedArticle = new CatalystEvent(
                "META", latestTs.AddDays(-20), CatalystType.RegulatoryFiling, "Updated Filing", 0.1m,
                Provider: "alpaca", ExternalId: "rb-updated",
                ReceivedAt: delayedAsOfUtc.AddDays(5), UpdatedAt: latestTs.AddHours(-10),
                DecisionAvailableAt: delayedAsOfUtc.AddDays(5),
                ClassificationVersion: "finbert-v1", AvailabilityEvidence: "historical_backfill");

            // Pre-window old article (> 20 days ago) should be excluded by windowed read without changing trade veto outcome.
            var oldArticle = new CatalystEvent(
                "META", latestTs.AddDays(-30), CatalystType.NewsReport, "Old Historical News", 0.5m,
                Provider: "alpaca", ExternalId: "rb-old-30d",
                ReceivedAt: latestTs.AddDays(-30).AddMinutes(1), DecisionAvailableAt: latestTs.AddDays(-30).AddMinutes(2),
                ClassificationVersion: "finbert-v1", AvailabilityEvidence: "observed_receipt");

            using var history = new BacktestCatalystHistory(Path.Combine(root, "catalysts.sqlite"));
            var series = await history.AddAsync("META", ToAsync([oldArticle, freshArticle, revisedArticle]), CancellationToken.None);

            var windowHit = series.ReadWindow(latestTs.AddHours(-48), delayedAsOfUtc);
            Assert.Contains(windowHit, item => item.ExternalId == "rb-fresh-47h");
            Assert.Contains(windowHit, item => item.ExternalId == "rb-updated");
            Assert.DoesNotContain(windowHit, item => item.ExternalId == "rb-old-30d");

            var runId = Guid.NewGuid();
            var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", latestTs);
            var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("META", setupKey, delayedAsOfUtc, delayedAsOfUtc.AddDays(1)) with { IsPersisted = true };
            var eligible = new StrategyEligibilityEvidence(true, "ok", "ok", delayedAsOfUtc, "{}");

            var fullReq = StrategyDecisionRequestAssembler.Create(
                runtime, "META",
                new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
                new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = snapshots },
                [oldArticle, freshArticle], delayedAsOfUtc, discovery, eligible, eligible,
                StrategyCandidateState.Discovered, 0, setupKey, delayedAsOfUtc, delayedAsOfUtc.AddDays(1),
                requiredWarmupBars: 70, runId);
            var windowedReq = StrategyDecisionRequestAssembler.Create(
                runtime, "META",
                new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = bars },
                new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = snapshots },
                series, delayedAsOfUtc, discovery, eligible, eligible,
                StrategyCandidateState.Discovered, 0, setupKey, delayedAsOfUtc, delayedAsOfUtc.AddDays(1),
                requiredWarmupBars: 70, runId,
                maxCatalystLookback: featureSet.MaxCatalystLookback);

            Assert.Contains(windowedReq.Catalysts, c => c.ProviderArticleId == "rb-fresh-47h");
            var kernel = new StrategyDecisionKernel();
            var fullDecision = kernel.Evaluate(fullReq);
            var windowedDecision = kernel.Evaluate(windowedReq);
            Assert.NotNull(fullDecision.Signal);
            Assert.NotNull(windowedDecision.Signal);
            Assert.Equal("rb-fresh-47h", windowedDecision.Signal!.Catalyst?.ExternalId);
            Assert.Equal(fullDecision.NoEntryReason, windowedDecision.NoEntryReason);
            Assert.Equal(fullDecision.State, windowedDecision.State);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Daily News ORB auxiliary 5m slicing under extended-hours feeds (~192 bars/day across 25 sessions) retains
    // >= 21 sessions so OpeningRelativeVolume matches full-history computation identically.
    [Fact]
    public void NewsOrbExtendedHoursAuxiliary5m_RetainsTwentySessionBaselineUnderBoundedSlicing()
    {
        var repoRoot = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
        var artifact = catalog.GetSnapshot().ExecutableArtifacts
            .Single(item => item.Identity.StrategyId == "technical.news-orb-swing" &&
                            item.Identity.SemanticVersion == "1.0.0");
        var runtime = new AuthorizedRuntimeStrategy(
            artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);

        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var d = new DateOnly(2026, 1, 1); d <= new DateOnly(2026, 4, 30); d = d.AddDays(1))
        {
            var open = d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            schedules[d] = open
                ? new MarketSessionSchedule(d, true, new TimeOnly(9, 30), new TimeOnly(16, 0))
                : MarketSessionSchedule.Closed(d);
        }

        var tradingDays = schedules.Values.Where(s => s.IsTradingDay).OrderBy(s => s.TradeDate).Take(25).ToArray();
        var dailyBars = new List<OhlcvBar>(25);
        var fiveMinBars = new List<OhlcvBar>(25 * 192);
        foreach (var day in tradingDays)
        {
            var dayLocal = day.TradeDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var dayUtc = new DateTimeOffset(dayLocal, ny.GetUtcOffset(dayLocal)).ToUniversalTime();
            dailyBars.Add(new OhlcvBar("AMZN", dayUtc, "1d", 100m, 105m, 99m, 104m, 2_000_000m,
                "sip", "raw", KnownAtUtc: dayUtc.AddDays(1), CoverageVerifiedThroughUtc: dayUtc.AddDays(1)));

            // 192 extended-hours 5m bars per session (04:00 - 20:00 NY) = 4,800 bars across 25 sessions.
            var startLocal = day.TradeDate.ToDateTime(new TimeOnly(4, 0), DateTimeKind.Unspecified);
            var startUtc = new DateTimeOffset(startLocal, ny.GetUtcOffset(startLocal)).ToUniversalTime();
            for (var slot = 0; slot < 192; slot++)
            {
                var ts = startUtc.AddMinutes(slot * 5);
                fiveMinBars.Add(new OhlcvBar("AMZN", ts, "5m", 100m, 103m, 99.5m, 102m, 10_000m,
                    "sip", "raw", KnownAtUtc: ts.AddMinutes(5), CoverageVerifiedThroughUtc: startUtc.AddHours(16)));
            }
        }

        var rawProfile = new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion, 20, 10, "America/New_York", schedules,
            MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
        var dailySnaps = new IndicatorEngine(rawProfile).Compute(dailyBars);
        var asOfUtc = dailyBars[^1].Timestamp.AddDays(1);
        var runId = Guid.NewGuid();
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", dailyBars[^1].Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("AMZN", setupKey, asOfUtc, asOfUtc.AddDays(1)) with { IsPersisted = true };
        var eligible = new StrategyEligibilityEvidence(true, "ok", "ok", asOfUtc, "{}");

        var fullReq = StrategyDecisionRequestAssembler.Create(
            runtime, "AMZN",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = fiveMinBars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 21, runId, sessionSchedules: schedules);
        var boundedReq = StrategyDecisionRequestAssembler.Create(
            runtime, "AMZN",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = fiveMinBars },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 21, runId, sessionSchedules: schedules, maxBarsPerTimeframe: 80);

        Assert.Equal(fullReq.Candidate.MarketState.StateFingerprint, boundedReq.Candidate.MarketState.StateFingerprint);
        Assert.Equal(fullReq.Candidate.MarketState.CompletedBarsByTimeframe["5m"], boundedReq.Candidate.MarketState.CompletedBarsByTimeframe["5m"]);
        var kernel = new StrategyDecisionKernel();
        var fullDecision = kernel.Evaluate(fullReq);
        var boundedDecision = kernel.Evaluate(boundedReq);
        Assert.True(boundedDecision.Signal?.OpeningRelativeVolume is not null,
            $"state={boundedDecision.State} reason={boundedDecision.NoEntryReason} orDetail={boundedDecision.Signal?.OpeningRangeRejectionDetail}");
        Assert.Equal(fullDecision.Signal!.OpeningRelativeVolume, boundedDecision.Signal!.OpeningRelativeVolume);
    }

    // IWindowedCandleSeries containing a late-receipt KnownAtUtc > asOfUtc bar before the bounded tail window must still
    // exclude that bar from CompletedBarsByTimeframe identically to full-prefix assembly.
    [Fact]
    public void WindowedCandleSeries_DelayedReceiptBeforeTail_MatchesFullPrefixCount()
    {
        var repoRoot = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), reader);
        var artifact = catalog.GetSnapshot().ExecutableArtifacts
            .Single(item => item.Identity.StrategyId == "technical.news-orb-swing" &&
                            item.Identity.SemanticVersion == "1.0.0");
        var runtime = new AuthorizedRuntimeStrategy(
            artifact.Identity, StrategySelectionMode.Backtest, artifact.ResolvedStrategy, artifact.AdmissionProfile);

        var start = new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.Zero);
        var dailyBars = Enumerable.Range(0, 25).Select(i =>
        {
            var ts = start.AddDays(i);
            return new OhlcvBar("TSLA", ts, "1d", 100m, 102m, 99m, 101m, 1_000_000m, "sip", "raw",
                KnownAtUtc: ts.AddDays(1), CoverageVerifiedThroughUtc: ts.AddDays(1));
        }).ToArray();
        var asOfUtc = dailyBars[^1].Timestamp.AddDays(1);
        var rawProfile = new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion, 20, 10, "America/New_York",
            operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
        var dailySnaps = new IndicatorEngine(rawProfile).Compute(dailyBars);

        // Auxiliary 5m bars spanning 60 days so early bar index 0 falls before the 45-day tail cutoff and has KnownAtUtc > asOfUtc.
        var earlyStart = asOfUtc.AddDays(-60);
        var aux5m = new List<OhlcvBar>();
        for (var i = 0; i < 60; i++)
        {
            var ts = earlyStart.AddDays(i);
            var knownAt = i == 0 ? asOfUtc.AddHours(2) : ts.AddMinutes(5);
            aux5m.Add(new OhlcvBar("TSLA", ts, "5m", 100m, 101m, 99m, 100m, 10_000m, "sip", "raw", KnownAtUtc: knownAt));
        }

        var windowed5m = new TestWindowedSeries(aux5m);
        var runId = Guid.NewGuid();
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(runtime.Identity.StrategyId, "1d", dailyBars[^1].Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("TSLA", setupKey, asOfUtc, asOfUtc.AddDays(1));
        var eligible = new StrategyEligibilityEvidence(true, "ok", "ok", asOfUtc, "{}");

        var fullReq = StrategyDecisionRequestAssembler.Create(
            runtime, "TSLA",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = windowed5m },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 21, runId);
        var boundedReq = StrategyDecisionRequestAssembler.Create(
            runtime, "TSLA",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = dailyBars, ["5m"] = windowed5m },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = dailySnaps },
            Array.Empty<CatalystEvent>(), asOfUtc, discovery, eligible, eligible,
            StrategyCandidateState.Discovered, 0, setupKey, asOfUtc, asOfUtc.AddDays(1),
            requiredWarmupBars: 21, runId, maxBarsPerTimeframe: 20);

        Assert.Equal(59, fullReq.Candidate.MarketState.CompletedBarsByTimeframe["5m"]);
        Assert.Equal(59, boundedReq.Candidate.MarketState.CompletedBarsByTimeframe["5m"]);
        Assert.Equal(fullReq.Candidate.MarketState.StateFingerprint, boundedReq.Candidate.MarketState.StateFingerprint);
    }

    // Exceeding the 512-item per-series snapshot cache in one pass must compute each article once without re-reading evicted misses.
    [Fact]
    public async Task CatalystHistory_Exceeding512ArticlesInOnePass_ComputesEachArticleOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-cat-600-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var origin = new DateTimeOffset(2026, 1, 1, 14, 0, 0, TimeSpan.Zero);
            var articles = Enumerable.Range(0, 600).Select(i => new CatalystEvent(
                "MSFT", origin.AddHours(i), CatalystType.NewsReport, $"News {i}", 0.2m,
                Provider: "alpaca", ExternalId: $"m-{i}",
                ReceivedAt: origin.AddHours(i).AddMinutes(1), DecisionAvailableAt: origin.AddHours(i).AddMinutes(2),
                ClassificationVersion: "finbert-v1", AvailabilityEvidence: "observed_receipt")).ToArray();

            using var history = new BacktestCatalystHistory(Path.Combine(root, "cat600.sqlite"));
            var series = await history.AddAsync("MSFT", ToAsync(articles), CancellationToken.None);
            var factoryCalls = 0;
            var snapshots = series.ReadAllSnapshots(ev =>
            {
                factoryCalls++;
                return new StrategyCatalystSnapshot("alpaca", ev.ExternalId!, "rev", ev.Timestamp, null,
                    ev.ReceivedAt, ev.DecisionAvailableAt!.Value, ev.ClassificationVersion!, ev.AvailabilityEvidence!, "dedup", ev);
            });

            Assert.Equal(600, snapshots.Count);
            Assert.Equal(600, factoryCalls);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Minimal IWindowedCandleSeries wrapper used to verify causal delayed-receipt handling on windowed sources.
    private sealed class TestWindowedSeries(IReadOnlyList<OhlcvBar> inner) : IWindowedCandleSeries
    {
        public OhlcvBar this[int index] => inner[index];
        public int Count => inner.Count;
        public IEnumerator<OhlcvBar> GetEnumerator() => inner.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Exact copy of the pre-Track-1B GroupBy+OrderBy reference algorithm for parity assertions.
    private static IReadOnlyList<MissedMoveAudit> ReferenceBuildMissedMoveAudits(
        IReadOnlyCollection<StrategyDefinition> strategies,
        IReadOnlyList<BacktestTrade> completedTrades,
        IReadOnlyCollection<OhlcvBar> allBars)
    {
        var strategyNames = strategies.Select(s => s.StrategyName).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        var executionFrames = strategies.Select(s => s.Execution.Timeframe).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var audits = new List<MissedMoveAudit>();
        foreach (var group in allBars.Where(b => executionFrames.Contains(b.Timeframe))
            .GroupBy(b => $"{b.Ticker.ToUpperInvariant()}|{b.Timeframe}", StringComparer.OrdinalIgnoreCase))
        {
            var parts = group.Key.Split('|', 2);
            var ticker = parts[0];
            var timeframe = parts[1];
            var bars = group.OrderBy(b => b.Timestamp).ToArray();
            for (var startIndex = 0; startIndex < bars.Length - 1; startIndex++)
            {
                var startBar = bars[startIndex];
                if (startBar.Close <= 0m) continue;
                var endIndex = Math.Min(bars.Length - 1, startIndex + 20);
                var peakIndex = startIndex + 1;
                var peakHigh = bars[peakIndex].High;
                for (var i = startIndex + 2; i <= endIndex; i++)
                {
                    if (bars[i].High > peakHigh) { peakHigh = bars[i].High; peakIndex = i; }
                }
                var movePct = ((peakHigh - startBar.Close) / startBar.Close) * 100m;
                if (movePct < 8m) continue;
                var peakTs = bars[peakIndex].Timestamp;
                var span = TimeframeParser.Parse(timeframe);
                var entries = completedTrades.Where(t => t.ShareQuantity > 0 &&
                        t.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) &&
                        t.EntryTimestamp >= startBar.Timestamp.Add(span) &&
                        t.EntryTimestamp <= peakTs.Add(span))
                    .Select(t => t.StrategyName).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
                var missing = strategyNames.Where(s => !entries.Contains(s, StringComparer.OrdinalIgnoreCase)).ToArray();
                audits.Add(new MissedMoveAudit(ticker, timeframe, startBar.Timestamp, peakTs,
                    Decimal.Round(startBar.Close, 4), Decimal.Round(peakHigh, 4), Decimal.Round(movePct, 4),
                    peakIndex - startIndex, entries, missing));
                startIndex = Math.Max(startIndex, peakIndex - 1);
            }
        }
        return audits.OrderByDescending(a => a.MovePct).ThenBy(a => a.Ticker, StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
    }

    // Asserts exact field-by-field equality across two MissedMoveAudit sequences.
    private static void AssertAuditsEqual(IReadOnlyList<MissedMoveAudit> expected, IReadOnlyList<MissedMoveAudit> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Ticker, actual[i].Ticker);
            Assert.Equal(expected[i].Timeframe, actual[i].Timeframe);
            Assert.Equal(expected[i].StartTimestamp, actual[i].StartTimestamp);
            Assert.Equal(expected[i].PeakTimestamp, actual[i].PeakTimestamp);
            Assert.Equal(expected[i].StartClose, actual[i].StartClose);
            Assert.Equal(expected[i].PeakHigh, actual[i].PeakHigh);
            Assert.Equal(expected[i].MovePct, actual[i].MovePct);
            Assert.Equal(expected[i].BarsToPeak, actual[i].BarsToPeak);
            Assert.Equal(expected[i].StrategiesWithEntries, actual[i].StrategiesWithEntries);
            Assert.Equal(expected[i].StrategiesWithoutEntries, actual[i].StrategiesWithoutEntries);
        }
    }

    // Streams an in-memory sequence as IAsyncEnumerable for BacktestCatalystHistory fixtures.
    private static async IAsyncEnumerable<CatalystEvent> ToAsync(IEnumerable<CatalystEvent> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
        await Task.CompletedTask;
    }
}
