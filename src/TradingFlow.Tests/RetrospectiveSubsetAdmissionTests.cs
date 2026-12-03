using System.Globalization;
using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

namespace TradingFlow.Tests;

public sealed partial class SavedPlanDiagnosticAdmissionTests
{
    /// <summary>Builds an explicitly later-observed restriction over frozen original market inputs for isolated policy tests.</summary>
    private static FrozenResearchStart SubsetRequest(string key)
    {
        var request = Request(key);
        return request with { Variants = [request.Variants[0] with
        {
            DatasetIds = ["screen-manifest:" + Code, "retrospective-subset:" + Plan, "retrospective-subset-source:" + Code],
            Formulas = new Dictionary<string, string>
            {
                ["retrospective_subset"] = "true", ["retrospective_subset_sha256"] = Plan,
                ["retrospective_subset_source_sha256"] = Code, ["retrospective_subset_original_plan_sha256"] = Plan,
                ["retrospective_subset_observed_at_utc"] = Cutoff.AddDays(2).ToString("O", CultureInfo.InvariantCulture),
                ["retrospective_subset_selection_rule"] = "Synthetic later-observed capitalization threshold"
            }
        }] };
    }

    /// <summary>Ordinary diagnostics and wishlist permission cannot silently authorize a hindsight market-cap restriction.</summary>
    [Theory]
    [InlineData("ordinary")]
    [InlineData("wishlist")]
    [InlineData("without-review")]
    public async Task SubsetRequiresItsOwnExactDiagnosticReview(string path)
    {
        using var owner = new TemporaryFolder();
        var review = path == "without-review" ? null : Approval() with { AllowRetrospectiveWishlist = path == "wishlist" };
        var registry = Registry(owner, review);
        var start = await registry.ReserveStartAsync(SubsetRequest("subset-refusal-" + path), default);
        Assert.Equal(ResearchStartState.Refused, start.State);
        Assert.Empty((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Accepted variants preserve frozen screen facts, allocate real trials and retain the retrospective formulas for every outcome.</summary>
    [Fact]
    public async Task ExactSubsetReviewRetainsFrozenScreenAndDiagnosticClassification()
    {
        using var owner = new TemporaryFolder();
        var registry = Registry(owner, Approval() with { AllowRetrospectiveSubset = true });
        var start = await registry.ReserveStartAsync(SubsetRequest("subset-reviewed"), default);
        Assert.Equal(ResearchStartState.Pending, start.State);
        Assert.True(start.Binding.SavedPlanDiagnostic);
        Assert.False(start.Binding.RetrospectiveWishlist);
        Assert.True(Assert.Single(start.Binding.Request.Variants).DatasetEvidenceFrozen);
        var trial = Assert.Single((await registry.ReadLedgerAsync(default)).Trials).Trial;
        Assert.Equal("true", trial.Formulas["retrospective_subset"]);
        Assert.Equal("true", trial.Formulas["research_only_diagnostic"]);
        Assert.Equal(Plan, trial.Formulas["retrospective_subset_sha256"]);
    }

    /// <summary>An altered cutoff, dataset identity or observation time cannot reuse the exact opt-in.</summary>
    [Theory]
    [InlineData("dataset")]
    [InlineData("early-observation")]
    [InlineData("unfrozen")]
    public async Task SubsetRejectsAlteredFacts(string change)
    {
        using var owner = new TemporaryFolder();
        var request = SubsetRequest("subset-altered-" + change);
        var variant = request.Variants[0];
        if (change == "dataset") variant = variant with { DatasetIds = ["screen-manifest:" + Code] };
        if (change == "unfrozen") variant = variant with { DatasetEvidenceFrozen = false };
        if (change == "early-observation")
        {
            var facts = variant.Formulas.ToDictionary();
            facts["retrospective_subset_observed_at_utc"] = Cutoff.AddDays(-1).ToString("O", CultureInfo.InvariantCulture);
            variant = variant with { Formulas = facts };
        }
        var registry = Registry(owner, Approval() with { AllowRetrospectiveSubset = true });
        Assert.Equal(ResearchStartState.Refused, (await registry.ReserveStartAsync(request with { Variants = [variant] }, default)).State);
    }

    /// <summary>Missing or changed cohort provenance cannot reach the canonical completed research ledger.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubsetResultRequiresExactProvenanceAndPromotionRefusal(bool changedRoster)
    {
        using var owner = new TemporaryFolder();
        var request = SubsetRequest("subset-output-" + changedRoster);
        var registry = Registry(owner, Approval() with { AllowRetrospectiveSubset = true });
        await registry.ReserveStartAsync(request, default);
        var job = Assert.Single(await JobsAsync(owner, request));
        await registry.FreezeQueueJobsAsync(request.StartId, [job], default);
        job.Status = "completed";
        job.ResultReference = Path.Combine(owner.Path, "subset-result.json");
        var provenance = changedRoster ? new RetrospectiveSubsetProvenance(Plan, new('e', 64), Code,
            Cutoff.AddDays(2), "Synthetic later-observed capitalization threshold", Code, Code, "Diagnostic only") : null;
        await File.WriteAllTextAsync(job.ResultReference, JsonSerializer.Serialize(new { retrospectiveSubset = provenance }));
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.RecordQueueResultAsync(job, null, default));
        Assert.Empty(Assert.Single((await registry.ReadLedgerAsync(default)).Starts).Executions);
    }
}
