using System.Text.Json;
using System.Text.Json.Nodes;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Strategies;

internal static class SwingDecisionCases
{
    internal static IEnumerable<object> Run(string file, StrategyArtifact artifact, string yamlHash)
    {
        var fixture = SwingFixtures.Create(file);
        yield return Evaluate(file, "positive", artifact, yamlHash, fixture, "on", expectedTrigger: true);
        yield return Evaluate(file, "setup-negative", artifact, yamlHash, SwingFixtures.Create(file, negative: true), "on", expectedTrigger: false);
        yield return Evaluate(file, "spy-off", artifact, yamlHash, fixture, "spy-off", expectedTrigger: false);
        yield return Evaluate(file, "qqq-off", artifact, yamlHash, fixture, "qqq-off", expectedTrigger: false);
        yield return Evaluate(file, "vix-off", artifact, yamlHash, fixture, "vix-off", expectedTrigger: false);
        if (file.StartsWith("news-orb", StringComparison.Ordinal))
        {
            var opposite = SwingFixtures.Story(SwingFixtures.Day(fixture.Daily[^1].Timestamp), !artifact.ResolvedStrategy.Regime!.IsBearishRule);
            yield return Evaluate(file, "news-opposite-veto", artifact, yamlHash, fixture with { News = [.. fixture.News, opposite] }, "on", expectedTrigger: false);
            var future = fixture.News.Select(story => story with { Timestamp = fixture.Daily[^1].Timestamp.AddDays(1).AddMinutes(1),
                UpdatedAt = fixture.Daily[^1].Timestamp.AddDays(1).AddMinutes(1), ReceivedAt = fixture.Daily[^1].Timestamp.AddDays(1).AddMinutes(2),
                DecisionAvailableAt = fixture.Daily[^1].Timestamp.AddDays(1).AddMinutes(2) }).ToArray();
            yield return Evaluate(file, "future-news-unavailable", artifact, yamlHash, fixture with { News = future }, "on", expectedTrigger: false);
        }
        if (file.StartsWith("rubber", StringComparison.Ordinal))
            yield return Evaluate(file, "fresh-news-veto", artifact, yamlHash, fixture with
                { News = [SwingFixtures.Story(SwingFixtures.Day(fixture.Daily[^1].Timestamp), false)] }, "on", expectedTrigger: false);
    }

    private static object Evaluate(string file, string scenario, StrategyArtifact artifact, string yamlHash,
        SwingFixture fixture, string regimeScenario, bool expectedTrigger)
    {
        var strategy = artifact.ResolvedStrategy;
        var asOf = fixture.Daily[^1].Timestamp.AddDays(1);
        var rule = strategy.Regime ?? throw new InvalidDataException("Canonical swing fixture requires the exact regime.");
        OhlcvBar[] Benchmark(string symbol, bool on) => fixture.Daily.Select((bar, index) =>
        {
            var rising = rule.IsBearishRule ? !on : on;
            var close = rising ? 300m + index : 500m - index;
            return new OhlcvBar(symbol, bar.Timestamp, "1d", close, close + 1, close - 1, close, 1_000_000, "sip", "raw");
        }).ToArray();
        var spy = Benchmark(rule.BenchmarkSymbol, regimeScenario != "spy-off");
        var qqq = Benchmark(rule.NasdaqListingBenchmark!, regimeScenario != "qqq-off");
        var vixClose = regimeScenario == "vix-off" ? (rule.IsBearishRule ? 10m : 30m) : (rule.IsBearishRule ? 25m : 15m);
        var vix = fixture.Daily.ToDictionary(bar => SwingFixtures.Day(bar.Timestamp), _ => vixClose);
        var calendar = RegimeCalendarBuilder.Build(spy, rule.SmaPeriod, rule.SlopeLookbackBars, fixture.Calendar, rule.IsBearishRule)
            .WithNasdaqHomeMarket(RegimeCalendarBuilder.Build(qqq, rule.SmaPeriod, rule.SlopeLookbackBars, fixture.Calendar, rule.IsBearishRule),
                new Dictionary<string, string> { ["SYNTH"] = "NASDAQ" });
        if (rule.UsesVix) calendar = calendar.WithVix(rule, VixCloseSeries.From(vix), fixture.Calendar);
        var entry = calendar.EntryDecisionFor(asOf, "SYNTH");
        var eligible = new StrategyEligibilityEvidence(true, "sealed-synthetic-fixture", "fixed-universe", asOf, "{\"synthetic\":true}");
        var regime = new StrategyEligibilityEvidence(entry.Rejection is null, "SPY/QQQ/FRED frozen synthetic rows", rule.EvidenceRule,
            asOf, JsonSerializer.Serialize(entry));
        var runtime = new AuthorizedRuntimeStrategy(artifact.Identity, StrategySelectionMode.Backtest, strategy, artifact.AdmissionProfile);
        var key = StrategyDecisionRequestAssembler.CreateSetupKey(artifact.Identity.StrategyId, "1d", fixture.Daily[^1].Timestamp);
        var discovery = StrategyDecisionRequestAssembler.CreateBacktestDiscovery("SYNTH", key, asOf, asOf.AddDays(2)) with
            { IsPersisted = true, IsActive = true };
        var request = StrategyDecisionRequestAssembler.Create(runtime, "SYNTH",
            new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["1d"] = fixture.Daily, ["5m"] = fixture.Fine },
            new Dictionary<string, IReadOnlyList<IndicatorSnapshot>> { ["1d"] = fixture.Snapshots }, fixture.News, asOf,
            discovery, eligible, regime, StrategyCandidateState.DataWarming, 0, key, asOf, asOf.AddDays(2),
            21, Guid.Parse("7b3a1c29-f5f0-4160-9a91-61ec3d141773"), sessionSchedules: fixture.Calendar);
        var result = new StrategyDecisionKernel().Evaluate(request);
        if (result.IsTriggered != expectedTrigger)
            throw new InvalidDataException($"{file}/{scenario}: expected triggered={expectedTrigger}, got {result.State}/{result.NoEntryReason}. " + result.CanonicalDecisionJson);
        if (expectedTrigger && (result.Signal is null || result.OrderPlan is null))
            throw new InvalidDataException(file + " positive decision lacks its real signal/order plan.");
        var normalizedRequest = JsonSerializer.SerializeToNode(request)!;
        // New catalog-only warmup metadata has no prior-reader counterpart; exact YAML, identity, and actual request bar bounds remain bound.
        RemoveCatalogMetadata(normalizedRequest);
        var inputs = new { artifact.Identity, artifact.AdmissionProfile, StrategyYamlSha256 = yamlHash, Request = normalizedRequest,
            Spy = spy, Qqq = qqq, Vix = vix.OrderBy(pair => pair.Key).ToArray(), RegimeRule = rule,
            FixtureOrigin = "Synthetic supplied snapshots adapted from SwingLongArchetypesTests, SwingShortArchetypesTests, NewsOrbSwingTests; not a calculated-indicator claim" };
        var outcome = new { Clock = asOf, EntryRegime = entry, Decision = result };
        return new { Name = file + "/" + scenario, Strategy = artifact.Identity, Scope = "canonical-synthetic-kernel-supplied-indicators",
            ExpectedTrigger = expectedTrigger, Clock = asOf, InputSha256 = EvidenceCanonicalJson.ComputeSha256(inputs),
            OutcomeSha256 = EvidenceCanonicalJson.ComputeSha256(outcome), InputEvidence = inputs, OutcomeEvidence = outcome };
    }

    private static void RemoveCatalogMetadata(JsonNode node)
    {
        if (node is JsonObject value)
        {
            value.Remove("CatalogResearch");
            foreach (var child in value.ToArray()) if (child.Value is not null) RemoveCatalogMetadata(child.Value);
        }
        else if (node is JsonArray array) foreach (var child in array) if (child is not null) RemoveCatalogMetadata(child);
    }
}
