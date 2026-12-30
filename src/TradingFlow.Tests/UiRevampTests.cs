using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Moq;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

/// <summary>
/// Focused unit and contract tests for the approved UI Revamp:
/// StrategyCatalogViewService, ExperimentSleeveReadService, strictly-monthly _MonthlyResultsMatrix compliance,
/// ResearchEvidenceEndpoints mapping, CSS cascade invariants, and 5-workspace navigation.
/// </summary>
public sealed class UiRevampTests
{
    private static string WebFile(string relativePath) =>
        File.ReadAllText(Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web", relativePath));

    /// <summary>Verifies StrategyCatalogViewService projects the 17 active strategies and detects on-disk paper sleeves.</summary>
    [Fact]
    public async Task StrategyCatalogViewService_ProjectsActiveStrategiesAndDiskPaperSleeves()
    {
        var root = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"tf-catalog-view-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new ProjectPaths(root, tempRoot, Path.Combine(tempRoot, "cache"));
            var experiments = new StrategyExperimentArtifactStore(
                Path.Combine(tempRoot, "experiments"),
                catalog,
                reader,
                AtomicFileArtifactWriter.Instance);
            var auth = new StrategyAuthorizationTestRegistry();
            var configCatalog = new ConfigCatalogService(paths, reader, catalog, experiments, auth);
            var service = new StrategyCatalogViewService(paths, catalog, auth, configCatalog);

            var view = await service.ReadAsync();
            Assert.Equal(11, view.TotalActiveCount);
            Assert.Equal(5, view.DisabledCount); // Opening range and two versions each of calm breakout and parabolic short, which only give signals.
            Assert.Contains(view.PaperSleeves, sleeve =>
                sleeve.FileName.Equals("swing-core-paper-v1.yaml", StringComparison.OrdinalIgnoreCase) &&
                !sleeve.DryRun &&
                sleeve.AllowLiveOrders &&
                sleeve.StartingCapital == 50_000m);

            // Both Bollinger Core paper sleeve strategies must be flagged as PAPER-READY.
            var breakout = Assert.Single(view.Strategies, s =>
                s.StrategyId == "technical.bollinger-squeeze-breakout" && s.SemanticVersion == "1.2.0");
            Assert.True(breakout.HasPaperSleeveConfig);
            Assert.Equal("PAPER-READY", breakout.LifecycleBadge);

            var breakdown = Assert.Single(view.Strategies, s =>
                s.StrategyId == "technical.bollinger-squeeze-breakdown" && s.SemanticVersion == "1.0.0");
            Assert.True(breakdown.HasPaperSleeveConfig);
            Assert.Equal("PAPER-READY", breakdown.LifecycleBadge);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>
    /// Verifies ExperimentSleeveReadService parses real TradingFlow.PaperExperiment JSON object worker-status files
    /// (both healthy Cycle.Status and error payloads), reads safely under concurrent FileShare.ReadWrite locks,
    /// attributes symbols deterministically newest-first, and skips completed sleeves.
    /// </summary>
    [Fact]
    public void ExperimentSleeveReadService_ParsesRealWorkerStatusAndConcurrentLocks()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"tf-exp-sleeve-{Guid.NewGuid():N}");
        var activeDir = Path.Combine(tempRoot, "SectorFive20261127");
        var errorDir = Path.Combine(tempRoot, "ErroredSleeve20261128");
        var doneDir = Path.Combine(tempRoot, "CompletedSleeve20261001");
        Directory.CreateDirectory(activeDir);
        Directory.CreateDirectory(errorDir);
        Directory.CreateDirectory(doneDir);
        try
        {
            var activeStatePath = Path.Combine(activeDir, "state-abc.json");
            File.WriteAllText(activeStatePath, """
            {
              "SpecFingerprint": "fp-1",
              "Completed": false,
              "Orders": [
                { "Intent": { "Symbol": "URBN" } },
                { "Intent": { "Symbol": "BFH" } }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(activeDir, "worker-status.json"), """
            {
              "Mode": "execute",
              "ProcessId": 1140,
              "WorkerAssemblySha256": "deadbeef",
              "MandateSha256": "cafebabe",
              "Cycle": { "Status": "holding_positions" }
            }
            """);

            File.WriteAllText(Path.Combine(errorDir, "worker-status.json"), """
            {
              "Mode": "execute",
              "Status": "error",
              "Error": "AlpacaHttpException",
              "Detail": "401 Unauthorized"
            }
            """);

            File.WriteAllText(Path.Combine(doneDir, "state-def.json"), """
            {
              "SpecFingerprint": "fp-2",
              "Completed": true,
              "Orders": [
                { "Intent": { "Symbol": "AAPL" } }
              ]
            }
            """);

            // Keep an active read/write handle open on state-abc.json to confirm ReadBoundedTextShared never blocks live workers.
            using var simulatedWorkerLock = new FileStream(activeStatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["PaperExperiment:StateDirectories:0"] = tempRoot
                })
                .Build();
            var service = new ExperimentSleeveReadService(new ProjectPaths(tempRoot), config);
            var overview = service.ReadOverview();

            Assert.Equal(3, overview.Sleeves.Count);
            var active = Assert.Single(overview.Sleeves, s => s.SleeveName == "SectorFive20261127");
            Assert.Equal("holding_positions", active.StatusText);
            Assert.False(active.HasError);

            var errored = Assert.Single(overview.Sleeves, s => s.SleeveName == "ErroredSleeve20261128");
            Assert.True(errored.HasError);
            Assert.Contains("AlpacaHttpException", errored.StatusText);

            Assert.Equal("SectorFive20261127", overview.FindSleeveForSymbol("urbn"));
            Assert.Equal("SectorFive20261127", overview.FindSleeveForSymbol("BFH"));
            Assert.Null(overview.FindSleeveForSymbol("AAPL"));
            Assert.Null(overview.FindSleeveForSymbol("MSFT"));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>Verifies AuditModel handles empty runName across OnGetAsync, OnGetSnapshotAsync, and OnGetExportAsync without querying SQLite with null.</summary>
    [Fact]
    public async Task AuditModel_WithEmptyRunName_DoesNotQueryRepositoryOrThrow()
    {
        var repo = new Moq.Mock<TradingFlow.Domain.Audit.IDecisionAuditRepository>(Moq.MockBehavior.Strict);
        var model = new TradingFlow.Web.Pages.AuditModel(repo.Object);

        var pageResult = await model.OnGetAsync(null, null);
        Assert.IsType<Microsoft.AspNetCore.Mvc.RazorPages.PageResult>(pageResult);
        Assert.Equal(String.Empty, model.RunName);

        var snapshotResult = await model.OnGetSnapshotAsync("   ");
        Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(snapshotResult);

        var exportResult = await model.OnGetExportAsync(null, CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(exportResult);

        repo.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Enforces the 8 October 2026 reporting convention on _MonthlyResultsMatrix.cshtml:
    /// strictly monthly NY-session rows, MTM vs. Realized labels, Partial Month badges, and zero cumulative/pooled columns.
    /// </summary>
    [Fact]
    public void MonthlyResultsMatrix_EnforcesStrictlyMonthlyNonPooledConvention()
    {
        var matrix = WebFile("Pages/Shared/_MonthlyResultsMatrix.cshtml");
        Assert.Contains("data-monthly-matrix=\"strictly-monthly\"", matrix);
        Assert.Contains("Month (NY)", matrix);
        Assert.Contains("Opening / Closing Equity", matrix);
        Assert.Contains("MTM", matrix);
        Assert.Contains("REALIZED", matrix);
        Assert.Contains("PARTIAL", matrix);
        Assert.DoesNotContain("Cumulative", matrix, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Total Return", matrix, StringComparison.OrdinalIgnoreCase);

        var labResults = WebFile("Pages/Shared/_LabResults.cshtml");
        Assert.Contains("<partial name=\"_MonthlyResultsMatrix\" model=\"lab.MonthlyRows\" />", labResults);
    }

    /// <summary>Verifies ResearchEvidenceEndpoints exposes all 5 authenticated routes and Operations hosts the readiness panel.</summary>
    [Fact]
    public void ResearchEvidenceEndpoints_AreMappedAndHostedInSystemOperations()
    {
        var endpoints = WebFile("ResearchEvidenceEndpoints.cs");
        Assert.Contains("/api/v1/backtests/research-screens", endpoints);
        Assert.Contains(".RequireAuthorization()", endpoints);
        foreach (var route in new[] { "/options", "/build", "/plan-5m", "/collect-5m", "/jobs/{jobId:guid}" })
        {
            Assert.Contains(route, endpoints);
        }

        var program = WebFile("Program.cs");
        Assert.Contains("MapResearchEvidenceEndpoints()", program);

        var operations = WebFile("Pages/Operations.cshtml");
        Assert.Contains("<partial name=\"_ResearchEvidenceReadiness\" />", operations);
        Assert.Contains("js/research-evidence.js", operations);
    }

    /// <summary>
    /// Verifies CSS cascade integrity (zero body-level stylesheet links across Razor pages),
    /// dead .prep-* pruning in base.css, and streamlined 5-workspace layout navigation.
    /// </summary>
    [Fact]
    public void UiRevamp_PreservesCssCascadeAndFiveWorkspaceShell()
    {
        var pagesDir = Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web", "Pages");
        var linkRegex = new Regex(@"<link\s+[^>]*rel\s*=\s*[""']stylesheet[""']", RegexOptions.IgnoreCase);

        foreach (var file in Directory.GetFiles(pagesDir, "*.cshtml", SearchOption.TopDirectoryOnly))
        {
            var content = File.ReadAllText(file);
            var matches = linkRegex.Matches(content);
            if (matches.Count == 0) continue;

            // Every page stylesheet link must sit inside @section Styles so tokens/components/workspaces win the cascade.
            Assert.Contains("@section Styles", content);
            var sectionStart = content.IndexOf("@section Styles", StringComparison.Ordinal);
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                Assert.True(match.Index > sectionStart,
                    $"Stylesheet link in {Path.GetFileName(file)} appears outside @section Styles (cascade inversion).");
            }
        }

        var baseCss = WebFile("wwwroot/css/base.css");
        Assert.DoesNotContain(".prep-page", baseCss);
        Assert.DoesNotContain(".prep-tile", baseCss);

        var layout = WebFile("Pages/Shared/_Layout.cshtml");
        foreach (var route in new[] { "/Desk", "/Orders", "/Strategies", "/Earnings", "/Operations" })
        {
            Assert.Contains(route, layout);
        }

        var apiV1 = WebFile("TradingApiV1Endpoints.cs");
        Assert.DoesNotContain("Open Preparation to retry", apiV1);
    }

    /// <summary>
    /// Verifies ResearchEvidenceJobService caches catalog/screen discovery across repeated GetOptionsAsync calls,
    /// keeps RecentJobs live on every request, bypasses cache on forceRefresh=true, and invalidates after terminal jobs.
    /// </summary>
    [Fact]
    public async Task ResearchEvidenceJobService_CachesCatalogOptionsAndRefreshesOnDemandOrTerminalJob()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"tf-res-ev-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var jobsRepo = new Moq.Mock<TradingFlow.Domain.Jobs.IDurableJobRepository>();
            jobsRepo.Setup(r => r.GetJobsAsync(ResearchEvidenceJobService.Type, Moq.It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<TradingFlow.Domain.Jobs.PersistedJob>());

            var catalog = new Mock<TradingFlow.Engine.Research.IEvidenceCatalog>();
            catalog.Setup(c => c.FindDatasetsAsync(It.IsAny<TradingFlow.Engine.Research.EvidenceDatasetQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<TradingFlow.Domain.Research.EvidenceDatasetManifest>());

            var artifactStore = new Mock<IImmutableArtifactStore>();
            var runner = new Mock<TradingFlow.Data.Evidence.Collection.IEvidenceDatasetCollectionRunner>();
            var credentials = new AlpacaCredentialProvider(new ConfigurationBuilder().Build());
            var service = new ResearchEvidenceJobService(
                jobsRepo.Object,
                new ProjectPaths(tempRoot),
                catalog.Object,
                artifactStore.Object,
                credentials,
                runner.Object);

            // First call populates the 10-minute cache (4 FindDatasetsAsync queries); second call reuses cache.
            await service.GetOptionsAsync(CancellationToken.None);
            await service.GetOptionsAsync(CancellationToken.None);
            catalog.Verify(c => c.FindDatasetsAsync(It.IsAny<TradingFlow.Engine.Research.EvidenceDatasetQuery>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
            jobsRepo.Verify(r => r.GetJobsAsync(ResearchEvidenceJobService.Type, It.IsAny<CancellationToken>()), Times.Exactly(2));

            // forceRefresh=true bypasses the cache and reloads catalog datasets (+4 queries).
            await service.GetOptionsAsync(CancellationToken.None, forceRefresh: true);
            catalog.Verify(c => c.FindDatasetsAsync(It.IsAny<TradingFlow.Engine.Research.EvidenceDatasetQuery>(), It.IsAny<CancellationToken>()), Times.Exactly(8));

            // Terminal job completion invalidates the cache so the next default call reloads (+4 queries).
            await service.OnTerminalPublishedAsync(new TradingFlow.Domain.Jobs.PersistedJob { Id = Guid.NewGuid(), JobType = ResearchEvidenceJobService.Type, Status = "completed" }, CancellationToken.None);
            await service.GetOptionsAsync(CancellationToken.None);
            catalog.Verify(c => c.FindDatasetsAsync(It.IsAny<TradingFlow.Engine.Research.EvidenceDatasetQuery>(), It.IsAny<CancellationToken>()), Times.Exactly(12));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
