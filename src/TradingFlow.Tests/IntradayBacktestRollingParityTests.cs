using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed partial class IntradayBacktestIntegrationTests
{
    // The normal preparation entry point retains exact subscribed indicator output, skips dead 5m snapshots for ORB 2.x,
    // and requests each native timeframe only once.
    [Theory]
    [InlineData("opening-range-breakout.bt-v3.yaml")]
    [InlineData("opening-range-breakout.bt-v4.yaml")]
    [InlineData("opening-range-breakout.bt-v5.yaml")]
    public async Task SubscribedOrbPreparation_MatchesBatchSnapshotsAndProviderRequestCount(string file)
    {
        await WithRollingOrbFixtureAsync(file, async (root, reader, artifacts, runtime, run, provider) =>
        {
            var baseline = await new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider)
                { UseReferenceExecutionInputs = true }.PrepareMarketAsync(run, [runtime.Definition], default);
            var requested = provider.RequestedTimeframes.ToArray();
            var subscriberProvider = new SyntheticIntradayProvider(Path.Combine(root, "subscribed-raw"), outwardRounding: false);
            var actual = await new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => subscriberProvider)
                .PrepareMarketAsync(run, [runtime.Definition], default);
            Assert.Equal(requested, subscriberProvider.RequestedTimeframes);
            var features = StrategySubscriptionPlan.ResolveFeatureSet(runtime.Definition);
            if (!features.RequiresFiveMinuteSnapshots)
            {
                // Published ORB 2.x recipes derive opening volume baseline and daily ATR directly from bars without spooling 5m indicators.
                Assert.Equal(0, actual.MarketState.Metrics.IndicatorWorkItemCount);
                foreach (var ticker in run.Tickers)
                {
                    Assert.Equal(JsonSerializer.Serialize(baseline.MarketState.TickerStates[ticker].BarsByTimeframe),
                        JsonSerializer.Serialize(actual.MarketState.TickerStates[ticker].BarsByTimeframe));
                    Assert.False(actual.MarketState.TickerStates[ticker].SnapshotsByTimeframe.ContainsKey("5m"));
                }
                return;
            }

            Assert.Equal(baseline.MarketState.Metrics.IndicatorWorkItemCount, actual.MarketState.Metrics.IndicatorWorkItemCount);
            foreach (var ticker in run.Tickers)
            {
                Assert.Equal(JsonSerializer.Serialize(baseline.MarketState.TickerStates[ticker].BarsByTimeframe),
                    JsonSerializer.Serialize(actual.MarketState.TickerStates[ticker].BarsByTimeframe));
                AssertSubscribedOrbFiveMinuteSnapshotsMatch(
                    baseline.MarketState.TickerStates[ticker].SnapshotsByTimeframe["5m"],
                    actual.MarketState.TickerStates[ticker].SnapshotsByTimeframe["5m"]);
            }
        });
    }

    [Fact]
    public async Task SubscribedOrbPreparation_RetainsPerCloseRvolAndPropagatesLateReceipts()
    {
        await WithRollingOrbFixtureAsync("opening-range-breakout.bt-v3.yaml", async (_, reader, artifacts, runtime, run, provider) =>
        {
            var open = run.TimeWindow.Start!.Value;
            var delayed = new DelayedFiveMinuteSource(provider, open.AddMinutes(25), open.AddMinutes(41));
            var prepared = await new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => delayed)
                .PrepareMarketAsync(run, [runtime.Definition], default);
            foreach (var ticker in run.Tickers)
            {
                var market = prepared.MarketState.TickerStates[ticker];
                var snapshots = market.SnapshotsByTimeframe["5m"];
                Assert.Equal(market.BarsByTimeframe["5m"].Count, snapshots.Count);
                var earlier = Assert.Single(snapshots, snapshot => snapshot.Timestamp == open.AddMinutes(20));
                var atTenOhFive = Assert.Single(snapshots, snapshot => snapshot.Timestamp == open.AddMinutes(30));
                Assert.Equal(8m / 5m, earlier.RelativeVolume);
                Assert.Equal(10m / 7m, atTenOhFive.RelativeVolume);
                Assert.Null(earlier.AvailableAtUtc);
                Assert.Equal(open.AddMinutes(41), atTenOhFive.AvailableAtUtc);
            }
        });
    }

    private sealed class DelayedFiveMinuteSource(SyntheticIntradayProvider inner, DateTimeOffset delayedStart, DateTimeOffset receipt)
        : IMarketDataProvider, IMarketSessionScheduleProvider
    {
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> timeframes,
            DateTimeOffset start, DateTimeOffset end, [EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var bar in inner.GetBarsAsync(tickers, timeframes, start, end, token))
                yield return bar.Timeframe == "5m" && bar.Timestamp == delayedStart ? bar with { KnownAtUtc = receipt } : bar;
        }

        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly start, DateOnly end, CancellationToken token) => inner.LoadMarketSessionSchedulesAsync(start, end, token);
    }

    // Both attempts use the ordinary runner, exact catalog artifact and identical frozen provider request.
    // Two simultaneous stocks compete for one position in one book, rather than receiving independent capital.
    [Theory]
    [InlineData("opening-range-breakout.bt-v3.yaml", "1.2.0", false)]
    [InlineData("opening-range-breakout.bt-v4.yaml", "2.0.0", false)]
    [InlineData("opening-range-breakout.bt-v5.yaml", "2.1.0", false)]
    [InlineData("opening-range-breakout.bt-v3.yaml", "1.2.0", true)]
    public async Task RollingOrb_ExactVersionsMatchPreparedReferenceTradesAndSharedCapital(string file, string version, bool benchmark)
    {
        await WithRollingOrbFixtureAsync(file, async (root, reader, artifacts, runtime, run, provider) =>
        {
            run = run with { Validation = run.Validation with { Benchmark = new(benchmark, "SPY") } };
            Assert.Equal(version, runtime.Identity.SemanticVersion);
            var started = run.TimeWindow.Start!.Value;
            var referencePath = Path.Combine(root, "reference", "result.json");
            var rollingPath = Path.Combine(root, "rolling", "result.json");
            var request = new PreparedMarketDataRequest(1, "orb-rolling-parity", run.TimeWindow.End!.Value,
                [new(run.RunName, run with { Strategies = [] }, [runtime.Definition])]);
            var reference = await PreparedMarketDataService.WriteRequestAsync(request,
                Path.Combine(root, "admission", "request.json"), default);
            var requestHash = SHA256.HashData(await File.ReadAllBytesAsync(reference.Path));
            var baseline = await new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider)
                { UseReferenceExecutionInputs = true }
                .RunAsync(run, [runtime.Definition], started, referencePath, default, preparedDataReference: reference);
            Assert.True(baseline.EconomicResultsComplete);
            Assert.NotEmpty(baseline.CompletedTrades);
            if (benchmark) Assert.Single(provider.RequestedSources, source => source.Ticker == "SPY");
            var captures = provider.BarCaptures;
            var sourceHashes = OrbSourceHashes(run.RawRoot);
            var replacement = await new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider)
                .RunAsync(run, [runtime.Definition], started, rollingPath, default, preparedDataReference: reference);

            Assert.True(replacement.EconomicResultsComplete);
            Assert.Equal(baseline.PreparedMarketData!.SnapshotSha256, replacement.PreparedMarketData!.SnapshotSha256);
            Assert.Equal(captures, provider.BarCaptures);
            if (benchmark) Assert.Single(provider.RequestedSources, source => source.Ticker == "SPY");
            Assert.Equal(requestHash, SHA256.HashData(await File.ReadAllBytesAsync(reference.Path)));
            Assert.Equal(JsonSerializer.Serialize(sourceHashes), JsonSerializer.Serialize(OrbSourceHashes(run.RawRoot)));
            Assert.Equal(JsonSerializer.Serialize(baseline.CompletedTrades), JsonSerializer.Serialize(replacement.CompletedTrades));
            Assert.Equal(JsonSerializer.Serialize(baseline.PortfolioState), JsonSerializer.Serialize(replacement.PortfolioState));
            Assert.Equal(JsonSerializer.Serialize(baseline.UnifiedPortfolio), JsonSerializer.Serialize(replacement.UnifiedPortfolio));
            Assert.Equal(JsonSerializer.Serialize(baseline.StrategyResults), JsonSerializer.Serialize(replacement.StrategyResults));
            Assert.Equal(JsonSerializer.Serialize(baseline.TickerResults), JsonSerializer.Serialize(replacement.TickerResults));
            Assert.Equal(JsonSerializer.Serialize(baseline.Validation), JsonSerializer.Serialize(replacement.Validation));
            Assert.Equal(baseline.ProcessedBarCount, replacement.ProcessedBarCount);
            Assert.Equal(baseline.CandidateTradeCount, replacement.CandidateTradeCount);
            if (StrategySubscriptionPlan.ResolveFeatureSet(runtime.Definition).RequiresFiveMinuteSnapshots)
            {
                Assert.Equal(await File.ReadAllTextAsync(baseline.CandidateDecisionAuditPath!),
                    await File.ReadAllTextAsync(replacement.CandidateDecisionAuditPath!));
            }
            else
            {
                // Published ORB 2.x skips dead 5m RVOL snapshot generation, so only non-semantic market audit RVOL metadata differs.
                await AssertOrbPublishedRecipeDecisionAuditMatchesAsync(baseline, replacement);
            }
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "rolling"), "orb-market-*.sqlite", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "rolling"), "orb-evaluation-*.sqlite", SearchOption.AllDirectories));
            using (var decisions = JsonDocument.Parse(await File.ReadAllTextAsync(replacement.CandidateDecisionAuditPath!)))
            {
                // Every one of the 78 completed native bars for both stocks reaches the persisted shared decision entry point.
                Assert.Equal(78 * run.Tickers.Count, decisions.RootElement.GetArrayLength());
                Assert.All(decisions.RootElement.EnumerateArray(), decision =>
                    Assert.Contains(decision.GetProperty("Transitions").EnumerateArray(), transition =>
                        transition.GetProperty("Source").GetString() == "strategy_decision_kernel"));
            }
            Assert.Equal(await File.ReadAllTextAsync(baseline.CandidateHypothesisAuditPath!),
                await File.ReadAllTextAsync(replacement.CandidateHypothesisAuditPath!));
            Assert.Equal(await File.ReadAllTextAsync(baseline.PortfolioExecutionAuditPath!),
                await File.ReadAllTextAsync(replacement.PortfolioExecutionAuditPath!));
            Assert.Single(replacement.CompletedTrades);
            Assert.Equal("ABC", replacement.CompletedTrades.Single().Ticker);
            Assert.True(replacement.CandidateTradeCount > replacement.AcceptedTradeCount);
            Assert.Equal(benchmark ? 2 : 1, Directory.GetFiles(Path.Combine(root, "rolling"), "rolling-input-*.sqlite", SearchOption.AllDirectories).Length);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "reference"), "orb-*.sqlite", SearchOption.AllDirectories));
        });
    }

    // One stock cannot bypass the indicator history cap; many individually admitted stocks cannot bypass the original global cap.
    [Theory]
    [InlineData(1000, false)]
    [InlineData(2000, true)]
    public async Task RollingOrb_RejectsPerStockAndCumulativeHistoryAboveConfiguredLimit(int maximum, bool cumulative)
    {
        await WithRollingOrbFixtureAsync("opening-range-breakout.bt-v3.yaml", async (root, reader, artifacts, runtime, original, provider) =>
        {
            var run = original with { Tickers = cumulative ? original.Tickers : ["ABC"],
                Engine = original.Engine with { MaxRetainedReplayBars = maximum } };
            var path = Path.Combine(root, "limited", "result.json");
            var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider)
                    .RunAsync(run, [runtime.Definition], run.TimeWindow.Start!.Value, path, default));
            Assert.Contains("max_retained_replay_bars", failure.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(path));
        });
    }

    private static SortedDictionary<string, string> OrbSourceHashes(string directory) => new(
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(directory, path), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))),
        StringComparer.Ordinal);

    // Verifies ORB 1.2.0 subscribed 5m snapshots match reference snapshots on every RVOL and metadata field while omitting unsubscribed technicals.
    private static void AssertSubscribedOrbFiveMinuteSnapshotsMatch(
        IReadOnlyList<IndicatorSnapshot> expected,
        IReadOnlyList<IndicatorSnapshot> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.Equal(e.Ticker, a.Ticker);
            Assert.Equal(e.Timestamp, a.Timestamp);
            Assert.Equal(e.Timeframe, a.Timeframe);
            Assert.Equal(e.CurrentPrice, a.CurrentPrice);
            Assert.Equal(e.CurrentVolume, a.CurrentVolume);
            Assert.Equal(e.RelativeVolume, a.RelativeVolume);
            Assert.Equal(e.RelativeVolumeSampleCount, a.RelativeVolumeSampleCount);
            Assert.Equal(e.RelativeVolumeCohort, a.RelativeVolumeCohort);
            Assert.Equal(e.RelativeVolumeMinimumSamples, a.RelativeVolumeMinimumSamples);
            Assert.Equal(e.SlotRelativeVolume, a.SlotRelativeVolume);
            Assert.Equal(e.SlotMedianVolume, a.SlotMedianVolume);
            Assert.Equal(e.CumulativeSameTimeMedianVolume, a.CumulativeSameTimeMedianVolume);
            Assert.Equal(e.SlotRelativeVolumeSampleCount, a.SlotRelativeVolumeSampleCount);
            Assert.Equal(e.MarketEvidenceProfileVersion, a.MarketEvidenceProfileVersion);
            Assert.Equal(e.DataFeed, a.DataFeed);
            Assert.Equal(e.AdjustmentPolicy, a.AdjustmentPolicy);
            Assert.Equal(e.MarketEvidenceReliability, a.MarketEvidenceReliability);
            Assert.Equal(e.AvailableAtUtc, a.AvailableAtUtc);
            Assert.Null(a.Vwap);
            Assert.Null(a.Rsi);
            Assert.Null(a.Atr);
            Assert.Null(a.Obv);
        }
    }

    // Verifies ORB 2.x candidate decision parity: every candidate, transition, SemanticDecisionSha256, and hydrated
    // CanonicalDecisionJson matches identically except the three unsubscribed 5m RVOL fields in non-semantic audit.market.
    private static async Task AssertOrbPublishedRecipeDecisionAuditMatchesAsync(
        BacktestResult baseline,
        BacktestResult replacement)
    {
        var expected = await CandidateAuditFixtureReader.ReadAsync(baseline);
        var actual = await CandidateAuditFixtureReader.ReadAsync(replacement);
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(JsonSerializer.Serialize(expected[i].Candidate), JsonSerializer.Serialize(actual[i].Candidate));
            Assert.Equal(expected[i].Transitions.Count, actual[i].Transitions.Count);
            for (var j = 0; j < expected[i].Transitions.Count; j++)
            {
                var expT = expected[i].Transitions[j];
                var actT = actual[i].Transitions[j];
                Assert.Equal(expT.TransitionId, actT.TransitionId);
                Assert.Equal(expT.CandidateId, actT.CandidateId);
                Assert.Equal(expT.Sequence, actT.Sequence);
                Assert.Equal(expT.PreviousState, actT.PreviousState);
                Assert.Equal(expT.NewState, actT.NewState);
                Assert.Equal(expT.OccurredAtUtc, actT.OccurredAtUtc);
                Assert.Equal(expT.ReasonCode, actT.ReasonCode);
                Assert.Equal(expT.Source, actT.Source);
                Assert.Equal(expT.SemanticDecisionSha256, actT.SemanticDecisionSha256);
                Assert.Equal(
                    StripUnsubscribedFiveMinuteRvolMarketAudit(expT.EvidenceJson),
                    StripUnsubscribedFiveMinuteRvolMarketAudit(actT.EvidenceJson));
            }
        }
    }

    // Removes only the three non-semantic 5m RVOL audit metadata fields (session, sameTimeRelativeVolume, relativeVolumeSampleCount)
    // from audit.market so published ORB 2.x metadata-only snapshots can be verified field-for-field against full 5m reference snapshots.
    private static string StripUnsubscribedFiveMinuteRvolMarketAudit(string? canonicalDecisionJson)
    {
        Assert.False(string.IsNullOrWhiteSpace(canonicalDecisionJson));
        var root = JsonNode.Parse(canonicalDecisionJson!)!.AsObject();
        if (root["market"] is JsonObject market)
        {
            market.Remove("session");
            market.Remove("sameTimeRelativeVolume");
            market.Remove("relativeVolumeSampleCount");
        }
        return root.ToJsonString();
    }

    private static async Task WithRollingOrbFixtureAsync(string file,
        Func<string, SimpleYamlReader, StrategyArtifactCatalog, AuthorizedRuntimeStrategy, BacktestRunConfig,
            SyntheticIntradayProvider, Task> verify)
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-orb-rolling-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var reader = new SimpleYamlReader();
            var artifacts = RetiredStrategyFixtures.SetAsideEnabledCatalog(root, reader);
            var path = RetiredStrategyFixtures.Strategy(file);
            var runtime = new StrategyRunArtifactValidator(reader, artifacts).ReadAndValidateRuntimeArtifact(path, StrategySelectionMode.Backtest);
            var profile = reader.ReadBacktestRun(Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml"));
            var start = DateTimeOffset.Parse("2026-10-01T13:30:00Z");
            var end = DateTimeOffset.Parse("2026-10-01T20:00:00Z");
            var run = BacktestExecutionProfileResolver.Resolve(profile, [runtime.Definition]) with
            {
                RunName = "synthetic-orb-rolling-parity", Provider = "synthetic-intraday", CachePolicy = "use_cache",
                TimeWindow = new("fixed", 1, start, end, 1), Tickers = ["ABC", "XYZ"], Strategies = [path],
                RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
                Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode,
                    ResolvedSource = "synthetic_fixture", SelectedSourceTickers = ["ABC", "XYZ"], ResolvedAtUtc = start },
                Portfolio = profile.Portfolio with { MaxConcurrentPositions = 1, PreventOverlappingTickerPositions = true },
                Artifacts = new("full")
            };
            Assert.False(run.Validation.Benchmark.Enabled);
            var provider = new SyntheticIntradayProvider(run.RawRoot, outwardRounding: false);
            var calendar = await provider.LoadMarketSessionSchedulesAsync(new(2026, 8, 1), new(2026, 10, 1), default);
            run = BacktestSessionContextResolver.IncludeCompletedSessions(run, start, calendar,
                TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), 20);
            await verify(root, reader, artifacts, runtime, run, provider);
        }
        finally
        {
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(root), ignoreCase: true);
            Directory.Delete(root, recursive: true);
        }
    }
}
