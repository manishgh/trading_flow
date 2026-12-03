using TradingFlow.Application.Jobs;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Discovery;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Tests;

public sealed partial class BacktestPlanTests
{
    /// <summary>A new restriction keeps every original book, cost, screen and VIX identity while never editing the original saved object.</summary>
    [Fact]
    public async Task RetrospectiveSubset_SavesNewTenBookPlanWithOriginalFrozenInputs()
    {
        using var owner = new TemporaryFolder();
        await using var fixture = await Fixture.CreateAsync(4, 10, maximum: 16, sourceKind: DiscoverySourceKinds.ResearchScreen);
        var roster = fixture.Source.Members.Select(member => member.Symbol).Order(StringComparer.Ordinal).ToArray();
        fixture.ScreenPool = new(ScreenReference('a') with { FredVixSha256 = new('f', 64) }, roster);
        var original = await fixture.Service.SaveAsync(new(fixture.Request, 4));
        var originalHash = EvidenceCanonicalJson.ComputeSha256(original);
        var subset = await WriteSubsetAsync(owner.Path, roster.Take(2), fixture.Clock.Now);
        var saved = await fixture.Service.SaveRetrospectiveSubsetAsync(original.PlanId, new(originalHash, "diagnostic subset", subset));
        Assert.NotEqual(original.PlanId, saved.PlanId);
        Assert.Equal(originalHash, EvidenceCanonicalJson.ComputeSha256((await fixture.Service.GetAsync(original.PlanId))!));
        Assert.Equal(10, saved.ExecutionCount);
        var expectedRun = original.Run with { RunName = saved.Run.RunName, RetrospectiveSubset = saved.Run.RetrospectiveSubset };
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(expectedRun), EvidenceCanonicalJson.ComputeSha256(saved.Run));
        Assert.Equivalent(original.ResolvedSettings, saved.ResolvedSettings, strict: true);
        Assert.Equivalent(original.ResearchScreen, saved.ResearchScreen, strict: true);
        Assert.Equal(original.ConfigurationSha256, saved.ConfigurationSha256);
        Assert.Equal(roster.Take(2), Assert.Single(saved.Cohorts).Symbols);
        Assert.Equal(originalHash, saved.Run.RetrospectiveSubset!.OriginalPlanSha256);
        Assert.Equivalent(original.Source, saved.Source, strict: true);
        Assert.Empty(fixture.Written);
        Assert.Empty(await fixture.Jobs.GetAllJobsAsync(default));
    }

    /// <summary>A changed original identity or retained roster cannot silently create another diagnostic choice.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetrospectiveSubset_RejectsChangedSourceOrCohort(bool changedOriginal)
    {
        using var owner = new TemporaryFolder();
        await using var fixture = await Fixture.CreateAsync(4, 1, sourceKind: DiscoverySourceKinds.ResearchScreen);
        var roster = fixture.Source.Members.Select(member => member.Symbol).Order(StringComparer.Ordinal).ToArray();
        fixture.ScreenPool = new(ScreenReference('a'), roster);
        var original = await fixture.Service.SaveAsync(new(fixture.Request, 4));
        var subset = await WriteSubsetAsync(owner.Path, roster.Take(2), fixture.Clock.Now);
        if (!changedOriginal) await File.AppendAllTextAsync(subset.SymbolsPath, "ZZZ\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.SaveRetrospectiveSubsetAsync(original.PlanId,
            new(changedOriginal ? new('c', 64) : EvidenceCanonicalJson.ComputeSha256(original), "restricted", subset)));
        Assert.Single(await fixture.Service.ListAsync());
    }

    /// <summary>Uses tiny synthetic retained evidence, never a provider or an operator export.</summary>
    private static async Task<RetrospectiveSubsetReference> WriteSubsetAsync(string root, IEnumerable<string> symbols, DateTimeOffset observed)
    {
        var list = Path.Combine(root, "subset.txt");
        var source = Path.Combine(root, "source.csv");
        await File.WriteAllTextAsync(list, String.Join('\n', symbols) + "\n");
        await File.WriteAllTextAsync(source, "ticker,market_cap_usd\nS000,12000000000\nS001,14000000000\n");
        return new(list, ResearchStartIdentity.HashFile(list), source, ResearchStartIdentity.HashFile(source), observed,
            "Synthetic current USD market capitalization >= 10000000000");
    }
}

public sealed class RetrospectiveSubsetMembershipTests
{
    /// <summary>The cohort cannot add a day, rerank remaining names or advance the original 09:35 availability clock.</summary>
    [Fact]
    public void IntersectionRetainsOriginalRanksClockAndKnownSessions()
    {
        var day = new DateOnly(2026, 10, 5);
        var next = day.AddDays(1);
        var original = new UniverseMembership(new Dictionary<string, HashSet<DateOnly>>(StringComparer.OrdinalIgnoreCase)
        { ["A"] = [day], ["B"] = [day, next] })
        {
            KnownFromNewYorkTime = new TimeSpan(9, 35, 0),
            SessionRankings = [new(day, [new(day, 1, new("B", "B", "B"), 200, 100, 2),
                new(day, 2, new("A", "A", "A"), 100, 100, 1)], 2, [])]
        };
        var restricted = original.RestrictTo(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "A", "OUTSIDE" });
        Assert.True(restricted.IsMember("A", day));
        Assert.False(restricted.IsMember("A", next));
        Assert.False(restricted.IsMember("B", day));
        Assert.True(restricted.NamesAnyStockOn(next));
        Assert.Equal(2, Assert.Single(Assert.Single(restricted.SessionRankings).Members).Rank);
        Assert.False(restricted.IsMemberAt("A", new(2026, 10, 5, 13, 34, 59, TimeSpan.Zero)));
        Assert.True(restricted.IsMemberAt("A", new(2026, 10, 5, 13, 35, 0, TimeSpan.Zero)));
        Assert.True(original.IsMember("B", day));
    }
}
