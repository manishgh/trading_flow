using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Application.Preparation;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Pages;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.ScreenCaptures;

namespace TradingFlow.Tests;

public sealed class SystemDiagnosticsReadServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 10, 13, 30, 0, TimeSpan.Zero); // 08:30 ET pre-open

    [Fact]
    public async Task ReadAsync_ComputesMarginWarningCandidateDispositionsAndDetectsSymbolCollisions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tf-diag-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var fakePredictor = new FakeMarketPredictor();
            fakePredictor.Cohorts["sp500"] = new()
            {
                ["NVDA"] = new(Action: "BUY", RefClose: 140m, AtrPct: 0.025m),
                ["GME"] = new(Action: "BUY", DaysToCover: 14.2m, DtcVeto: true, RefClose: 28m),
                ["ORCL"] = new(Action: "BUY", OvernightBinary: true, EarningsDate: "2026-12-10", RefClose: 185m),
                ["AAPL"] = new(Action: "HOLD", RefClose: 245m)
            };
            fakePredictor.Shortlists["sp500"] = ["NVDA", "GME", "ORCL", "AAPL"];

            fakePredictor.Cohorts["midcap_liquid"] = new()
            {
                ["ANET"] = new(Action: "BUY", RefClose: 110m, AtrPct: 0.030m),
                ["FTNT"] = new(Action: "BUY", RefClose: 96m, AtrPct: 0.022m)
            };
            fakePredictor.Shortlists["midcap_liquid"] = ["ANET", "FTNT"];

            fakePredictor.Cohorts["catalyst_earnings"] = new()
            {
                ["CRM"] = new(Action: "BUY", RefClose: 350m, AtrPct: 0.020m)
            };
            fakePredictor.Shortlists["catalyst_earnings"] = ["CRM"];

            var predictorClient = fakePredictor.CreateClient(now: FixedNow);
            using var operationalStatus = CreateOperationalStatus(predictorClient);

            // Live cash $67,559.22 against $100,000 configured ML budgets ($50k + $50k) triggers plain-English margin warning.
            // Broker holds MSFT (foreign non-isolated holding) and DUPL (claimed by sleeve without isolated-ledger entry).
            var deskAccount = new DeskAccount(
                Available: true,
                Detail: "Alpaca paper account",
                ReadAtUtc: FixedNow,
                Holdings:
                [
                    new DeskHolding("MSFT", 10m, 420m, 4200m, 4250m, 50m),
                    new DeskHolding("DUPL", 40m, 50m, 2000m, 2040m, 40m),
                    new DeskHolding("SPY", 20m, 600m, 12000m, 12000m, 0m)
                ],
                Cash: 67_559.22m,
                Invested: 18_290m);
            var deskReader = new Mock<IDeskAccountReader>();
            deskReader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(deskAccount);

            var cohortOptions = CohortPaperOptions.FromConfiguration(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CohortPaper:Enabled"] = "true",
                    ["CohortPaper:DryRun"] = "false",
                    ["CohortPaper:ExpectedAccountId"] = "PA-TEST-123",
                    ["CohortPaper:Sleeves:0:Cohort"] = "sp500",
                    ["CohortPaper:Sleeves:0:AllowNewEntries"] = "true",
                    ["CohortPaper:Sleeves:1:Cohort"] = "midcap_liquid"
                }).Build(),
                tempRoot);

            // Seed a fake CohortPaperHostedService state via RunNowAsync with a stub engine holding DUPL in both sleeves
            // while isolatedLedger deliberately omits DUPL so collision detection proves both cross-sleeve and missing-ledger checks.
            var stateStore = new CohortPaperStateStore(cohortOptions.StateDirectory);
            var doc = new CohortPaperStateDocument();
            doc.Sleeves["sp500"] = new CohortSleeveState
            {
                Cohort = "sp500",
                Lots =
                [
                    new CohortHeldLot("DUPL", 20, new DateOnly(2026, 12, 9), 50m, 45m, "cid-1", false),
                    new CohortHeldLot("SPY", 10, new DateOnly(2026, 12, 9), 600m, null, "cid-spy-1", IsDefensiveAsset: true)
                ]
            };
            doc.Sleeves["midcap_liquid"] = new CohortSleeveState
            {
                Cohort = "midcap_liquid",
                Lots =
                [
                    new CohortHeldLot("DUPL", 20, new DateOnly(2026, 12, 9), 50m, 45m, "cid-2", false),
                    new CohortHeldLot("SPY", 10, new DateOnly(2026, 12, 9), 600m, null, "cid-spy-2", IsDefensiveAsset: true)
                ]
            };
            stateStore.Save(doc);

            var brokerStub = new StubCohortBroker(
                cash: 67_559.22m,
                positions:
                [
                    new CohortPositionSnapshot("DUPL", 40m, 2040m, 50m, 40m),
                    new CohortPositionSnapshot("SPY", 20m, 12000m, 600m, 0m)
                ]);
            var engine = new CohortPaperExecutionEngine(
                cohortOptions,
                brokerStub,
                new MarketPredictorCohortSignalSource(predictorClient),
                stateStore,
                new EntryAdmissionControl(),
                new FixedLossCheck(),
                new FixedClock(FixedNow),
                NullLogger<CohortPaperExecutionEngine>.Instance);
            using var hosted = new CohortPaperHostedService(
                cohortOptions,
                engine,
                NullLogger<CohortPaperHostedService>.Instance);
            await hosted.RunNowAsync(CancellationToken.None);

            var emptyLedger = new Mock<IIsolatedSleeveSymbolLedger>();
            emptyLedger.Setup(l => l.GetOwnedSymbols()).Returns(new HashSet<string>(["SPY"], StringComparer.OrdinalIgnoreCase));

            var service = new SystemDiagnosticsReadService(
                deskReader.Object,
                operationalStatus,
                predictorClient,
                new FixedClock(FixedNow),
                NullLogger<SystemDiagnosticsReadService>.Instance,
                cohortPaperService: hosted,
                cohortPaperOptions: cohortOptions,
                isolatedLedger: emptyLedger.Object);

            var report = await service.ReadAsync(CancellationToken.None);

            // Section A assertions
            Assert.Equal(67_559.22m, report.Capital.CashUsd);
            Assert.Equal(100_000m, report.Capital.ConfiguredMlBudgetUsd);
            Assert.Equal("PAPER LIVE", report.Capital.CohortPaperMode);
            Assert.NotNull(report.Capital.MarginWarning);
            Assert.Contains("100,000.00", report.Capital.MarginWarning);
            Assert.Contains("67,559.22", report.Capital.MarginWarning);
            Assert.Contains(report.Capital.SymbolCollisions, c => c.Contains("DUPL", StringComparison.Ordinal) && c.Contains("multiple ML cohort sleeves", StringComparison.Ordinal));
            Assert.Contains(report.Capital.SymbolCollisions, c => c.Contains("DUPL", StringComparison.Ordinal) && c.Contains("IIsolatedSleeveSymbolLedger", StringComparison.Ordinal));
            Assert.DoesNotContain(report.Capital.SymbolCollisions, c => c.Contains("SPY", StringComparison.Ordinal));

            // Section B assertions across all 3 cohorts
            Assert.Equal(["sp500", "midcap_liquid", "catalyst_earnings"], report.Cohorts.Select(c => c.Cohort));

            var sp500 = report.Cohorts.Single(c => c.Cohort == "sp500");
            Assert.Equal("PAPER LIVE", sp500.SleeveRole);
            Assert.True(sp500.IsApprovedModel);
            Assert.Equal(499, sp500.BarsAudit?.SymbolsReturned);
            Assert.Equal(312, sp500.NewsAudit?.ArticlesReturned);

            var nvda = sp500.Candidates.Single(c => c.Ticker == "NVDA");
            Assert.Contains("BUY", nvda.Disposition, StringComparison.Ordinal);
            Assert.NotNull(nvda.EstimatedTargetUsd);
            Assert.True(nvda.EstimatedTargetUsd > 3_000m);
            Assert.NotNull(nvda.EstimatedStopUsd);

            var gme = sp500.Candidates.Single(c => c.Ticker == "GME");
            Assert.Contains("finra_dtc_veto", gme.Disposition, StringComparison.Ordinal);
            Assert.Null(gme.EstimatedTargetUsd);

            var orcl = sp500.Candidates.Single(c => c.Ticker == "ORCL");
            Assert.Contains("overnight_earnings_binary", orcl.Disposition, StringComparison.Ordinal);

            var aapl = sp500.Candidates.Single(c => c.Ticker == "AAPL");
            Assert.Contains("action=HOLD", aapl.Disposition, StringComparison.Ordinal);

            var catalyst = report.Cohorts.Single(c => c.Cohort == "catalyst_earnings");
            Assert.Equal("ADVISORY ONLY", catalyst.SleeveRole);
            Assert.All(catalyst.Candidates, row => Assert.Equal("Advisory only", row.Disposition));

            // Verify settled ML holdings are NOT double-subtracted from live broker cash:
            // Configured budget is $100,000, but ~$14,040+ is already deployed in settled sleeve lots, so $88,000 remaining cash
            // (< $100,000 total budget, >= remaining undeployed budget) produces NO false margin warning and subtracts only unsettled staged buys.
            Assert.True(report.Capital.DeployedMlUsd >= 14_000m);
            var sufficientCashAccount = deskAccount with { Cash = 88_000m };
            deskReader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(sufficientCashAccount);
            var sufficientReport = await service.ReadAsync(CancellationToken.None);
            Assert.Null(sufficientReport.Capital.MarginWarning);
            Assert.Equal(88_000m - sufficientReport.Capital.StagedMlTargetUsd, sufficientReport.Capital.ProjectedCashAfterMlUsd);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsync_SurfacesMacroShieldOtherModelAfterCloseScreenAndAuditRejections()
    {
        var repoRoot = TestRepository.FindRoot();
        var tempRoot = Path.Combine(Path.GetTempPath(), "tf-diag-screen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var fakePredictor = new FakeMarketPredictor
            {
                MacroStress = true,
                ModelSha = new string('c', 64)
            };
            fakePredictor.Shortlists["sp500"] = ["NVDA"];
            fakePredictor.Shortlists["midcap_liquid"] = ["ANET"];
            fakePredictor.Shortlists["catalyst_earnings"] = [];

            var predictorClient = fakePredictor.CreateClient(now: FixedNow);
            using var operationalStatus = CreateOperationalStatus(predictorClient);

            var deskReader = new Mock<IDeskAccountReader>();
            deskReader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeskAccount(true, "Paper account", FixedNow, [], Cash: 120_000m, Invested: 0m));

            var cohortOptions = CohortPaperOptions.FromConfiguration(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CohortPaper:Enabled"] = "true",
                    ["CohortPaper:DryRun"] = "true",
                    ["CohortPaper:ExpectedAccountId"] = "PA-TEST-123",
                    ["CohortPaper:Sleeves:0:Cohort"] = "sp500",
                    ["CohortPaper:Sleeves:0:AllowNewEntries"] = "true",
                    ["CohortPaper:Sleeves:1:Cohort"] = "midcap_liquid"
                }).Build(),
                tempRoot);

            // Seed sealed after-close screen with one verified profile and one refused profile.
            var screenStore = new Mock<IAfterCloseScreenStore>();
            var sourceDate = new DateOnly(2026, 12, 9);
            var targetDate = new DateOnly(2026, 12, 10);
            var verifiedProfile = new ProfileScreenOutcome(
                ProfileId: "largecap-squeeze-long",
                Strategies: ["bollinger-squeeze-breakout@1.2.0"],
                FinvizPreFilterCount: 180,
                AlpacaVerifiedCount: 2,
                VerifiedMembers: [new RankedScreenCandidate("META", 1, 910_000_000m), new RankedScreenCandidate("AMZN", 2, 850_000_000m)],
                Status: "succeeded",
                ProfileHash: new string('b', 64),
                StrategyIdentities: [new StrategyArtifactIdentity("bollinger-squeeze-breakout", "1.2.0", new string('c', 64))],
                MembershipHash: ProfileScreenOutcome.ComputeMembershipHash(
                    [new RankedScreenCandidate("META", 1, 910_000_000m), new RankedScreenCandidate("AMZN", 2, 850_000_000m)]));
            var failedProfile = new ProfileScreenOutcome(
                ProfileId: "highbeta-stage2-leaders",
                Strategies: ["minervini-vcp-breakout@1.0.0"],
                FinvizPreFilterCount: 0,
                AlpacaVerifiedCount: 0,
                VerifiedMembers: [],
                Status: "failed",
                FailureReason: "The exact relative-strength reference population is unverified.",
                ProfileHash: new string('d', 64));
            var sealedScreen = new SealedAfterCloseScreen(
                RunId: Guid.NewGuid(),
                TargetSessionDate: targetDate,
                CapturedAtUtc: new DateTimeOffset(2026, 12, 9, 21, 20, 0, TimeSpan.Zero),
                Status: "partial",
                FailureReason: null,
                FinvizArchiveRef: "raw/finviz.csv",
                FinvizPayloadSha256: new string('e', 64),
                FinvizTotalRows: 1842,
                Breadth: new MarketBreadthObservation(targetDate, 920, 534, 58.04m, 210, 22.83m),
                Profiles: [verifiedProfile, failedProfile],
                SourceSessionDate: sourceDate,
                CompletedAtUtc: new DateTimeOffset(2026, 12, 9, 21, 22, 0, TimeSpan.Zero));
            screenStore.Setup(s => s.LoadForSessionAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>())).ReturnsAsync(sealedScreen);
            screenStore.Setup(s => s.LoadLatestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(sealedScreen);

            var yaml = new SimpleYamlReader();
            var paths = new ProjectPaths(repoRoot, tempRoot, Path.Combine(tempRoot, "cache"));
            var strategyCatalog = new StrategyArtifactCatalog(repoRoot, Path.Combine(repoRoot, "configs", "strategy-catalog.json"), yaml);
            var experiments = new StrategyExperimentArtifactStore(Path.Combine(tempRoot, "exp"), strategyCatalog, yaml, AtomicFileArtifactWriter.Instance);
            var configCatalog = new ConfigCatalogService(paths, yaml, strategyCatalog, experiments, new StrategyAuthorizationTestRegistry());
            var credentials = new AlpacaCredentialProvider(new ConfigurationBuilder().Build());

            var calendar = new Mock<IPreparationCalendar>();
            calendar.Setup(c => c.LoadAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
                .Returns((DateOnly start, DateOnly end, CancellationToken _) => Task.FromResult(new PreparationCalendar(
                    FixedNow,
                    "fixture",
                    Enumerable.Range(0, Math.Max(0, end.DayNumber - start.DayNumber + 1))
                        .Select(start.AddDays)
                        .Select(date => new PreparationSession(
                            date,
                            date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                            new DateTimeOffset(date.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero),
                            new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero)))
                        .ToArray())));

            using var finvizHttp = new HttpClient();
            using var screenService = new AfterCloseStrategyScreenService(
                paths,
                new TradingFlow.Finviz.FinvizClient(finvizHttp, TradingFlow.Finviz.FinvizOptions.CreateDefault(), Mock.Of<IRawArchiveWriter>()),
                new PaperRuntimeFactory(credentials, paths),
                screenStore.Object,
                calendar.Object,
                new FixedClock(FixedNow),
                NullLogger<AfterCloseStrategyScreenService>.Instance,
                new FinvizScreenCaptureOptions(false, false, false, true),
                credentials,
                strategyCatalog);

            // Seed one durable paper job and decision audit records.
            var jobId = Guid.NewGuid();
            var persistedJob = new PersistedJob
            {
                Id = jobId,
                JobType = "paper",
                RunName = "bollinger-long-1-2-0-paper-20261210",
                ConfigPath = Path.Combine(repoRoot, "configs", "alpaca-paper.yaml"),
                Status = "running",
                CreatedAt = FixedNow.AddHours(-2),
                StartedAt = FixedNow.AddHours(-2)
            };
            var durableJobs = new Mock<IDurableJobRepository>();
            durableJobs.Setup(d => d.GetJobsAsync("paper", It.IsAny<CancellationToken>())).ReturnsAsync([persistedJob]);
            durableJobs.Setup(d => d.GetJobAsync(jobId, It.IsAny<CancellationToken>())).ReturnsAsync(persistedJob);

            var paperJobs = new PaperJobService(
                yaml,
                Mock.Of<IServiceScopeFactory>(),
                credentials,
                paths,
                configCatalog: configCatalog,
                durableJobs: durableJobs.Object);
            await paperJobs.InitializeAsync(CancellationToken.None);

            var auditRepo = new Mock<IDecisionAuditRepository>();
            auditRepo.Setup(a => a.GetAuditPageAsync(It.IsAny<string>(), null, null, 0, 50, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DecisionAuditPage(
                [
                    new DecisionAuditRecord { Decision = "Accepted", Ticker = "META", Timestamp = FixedNow },
                    new DecisionAuditRecord { Decision = "Rejected", RejectionReason = "squeeze_not_active", Ticker = "AMZN", Timestamp = FixedNow },
                    new DecisionAuditRecord { Decision = "Rejected", RejectionReason = "squeeze_not_active", Ticker = "GOOGL", Timestamp = FixedNow },
                    new DecisionAuditRecord { Decision = "Rejected", RejectionReason = "volume_below_min_spike", Ticker = "NFLX", Timestamp = FixedNow },
                    new DecisionAuditRecord { Decision = "NoSignal", Ticker = "MSFT", Timestamp = FixedNow }
                ], 5));
            var paperViews = new PaperRunViewService(paths, configCatalog, auditRepo.Object);

            var service = new SystemDiagnosticsReadService(
                deskReader.Object,
                operationalStatus,
                predictorClient,
                new FixedClock(FixedNow),
                NullLogger<SystemDiagnosticsReadService>.Instance,
                cohortPaperOptions: cohortOptions,
                afterCloseScreen: screenService,
                paperJobs: paperJobs,
                paperRunViews: paperViews,
                configCatalog: configCatalog);

            var report = await service.ReadAsync(CancellationToken.None);

            Assert.Null(report.Capital.MarginWarning); // $120k cash > $100k configured budget

            // sp500 has VixBackwardation=null (not stressed), but its list names another model -> no buys
            var sp500 = report.Cohorts.Single(c => c.Cohort == "sp500");
            Assert.Equal("Other model", sp500.Candidates.Single().Disposition);

            // midcap_liquid has MacroStress=true -> Macro shield -> SPY
            var midcap = report.Cohorts.Single(c => c.Cohort == "midcap_liquid");
            Assert.True(midcap.MacroStressActive);
            Assert.Equal("Macro shield -> SPY", midcap.Candidates.Single().Disposition);

            // Section C after-close screen projections
            Assert.True(report.AfterCloseScreen.Available);
            Assert.Equal(1842, report.AfterCloseScreen.FinvizTotalRows);
            Assert.Equal(58.04m, report.AfterCloseScreen.BreadthPctAboveSma50);
            var squeezeProf = report.AfterCloseScreen.Profiles.Single(p => p.ProfileId == "largecap-squeeze-long");
            Assert.Equal(2, squeezeProf.VerifiedMembers.Count);
            Assert.Equal("META", squeezeProf.VerifiedMembers[0].Ticker);
            var minerviniProf = report.AfterCloseScreen.Profiles.Single(p => p.ProfileId == "highbeta-stage2-leaders");
            Assert.False(minerviniProf.IsVerified);
            Assert.Contains("relative-strength", minerviniProf.RefusalReason);

            // Section D paper job audit funnel
            var jobDiag = Assert.Single(report.PaperJobs);
            Assert.Equal("bollinger-long-1-2-0-paper-20261210", jobDiag.RunName);
            Assert.Equal(1, jobDiag.AcceptedAuditCount);
            Assert.Equal(3, jobDiag.RejectedAuditCount);
            Assert.Equal(1, jobDiag.NoSignalAuditCount);
            Assert.Equal("squeeze_not_active", jobDiag.TopRejections[0].Reason);
            Assert.Equal(2, jobDiag.TopRejections[0].Count);

            // DiagnosticsModel loads the report via OnGetAsync and requires [Authorize].
            Assert.NotNull(typeof(DiagnosticsModel).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).SingleOrDefault());
            var pageModel = new DiagnosticsModel(service, new TradingEnvironmentService())
            {
                PageContext = new PageContext { HttpContext = new DefaultHttpContext() }
            };
            await pageModel.OnGetAsync(CancellationToken.None);
            Assert.NotNull(pageModel.Report);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DiagnosticsRazorAndNavigationStayReadOnlyAndWiredInSystemWorkspace()
    {
        var webRoot = Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web");
        var diagnosticsRazor = File.ReadAllText(Path.Combine(webRoot, "Pages", "Diagnostics.cshtml"));
        Assert.DoesNotContain("<form", diagnosticsRazor, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("method=\"post\"", diagnosticsRazor, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?? 0", diagnosticsRazor, StringComparison.Ordinal);
        Assert.DoesNotContain("?? \"sip\"", diagnosticsRazor, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?? \"alpaca\"", diagnosticsRazor, StringComparison.OrdinalIgnoreCase);
        foreach (var marker in new[]
                 {
                     "@page \"/Diagnostics\"",
                     "data-diagnostics-capital",
                     "data-diagnostics-cohorts",
                     "data-diagnostics-screen",
                     "data-diagnostics-jobs"
                 })
        {
            Assert.Contains(marker, diagnosticsRazor, StringComparison.Ordinal);
        }

        var layout = File.ReadAllText(Path.Combine(webRoot, "Pages", "Shared", "_Layout.cshtml"));
        Assert.Contains("\"/Diagnostics\"", layout, StringComparison.Ordinal);

        var palette = File.ReadAllText(Path.Combine(webRoot, "wwwroot", "js", "command-palette.js"));
        Assert.Contains("path: \"/Diagnostics\"", palette, StringComparison.Ordinal);

        var operations = File.ReadAllText(Path.Combine(webRoot, "Pages", "Operations.cshtml"));
        Assert.Contains("asp-page=\"/Diagnostics\"", operations, StringComparison.Ordinal);

        var paper = File.ReadAllText(Path.Combine(webRoot, "Pages", "Paper.cshtml"));
        Assert.Contains("asp-page=\"/Diagnostics\"", paper, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_HandlesSubmittedAndExistingWorkingOrdersMidTickSettlementSlotsBudgetAndNullAudits()
    {
        var activeClock = new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero); // 10:00 ET regular_execution_window
        var tempRoot = Path.Combine(Path.GetTempPath(), "tf-diag-live-actions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var fakePredictor = new FakeMarketPredictor { NullAuditSubfields = true, VixBackwardation = false };
            fakePredictor.Cohorts["sp500"] = new()
            {
                ["NVDA"] = new(Action: "BUY", RefClose: 100m, AtrPct: 0.020m),
                ["AVGO"] = new(Action: "BUY", RefClose: 100m, AtrPct: 0.020m),
                ["LLY"] = new(Action: "BUY", RefClose: 100m, AtrPct: 0.020m)
            };
            fakePredictor.Shortlists["sp500"] = ["NVDA", "AVGO", "LLY"];

            // Tight 1-slot, $2,300 budget sleeve on sp500 (perNameCap = 2300 * 0.25 = $575 -> 5 sh @ $100.25 = $501.25); midcap_liquid disabled.
            var cohortOptions = CohortPaperOptions.FromConfiguration(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CohortPaper:Enabled"] = "true",
                    ["CohortPaper:DryRun"] = "false",
                    ["CohortPaper:ExpectedAccountId"] = "PA-TEST-123",
                    ["CohortPaper:Sleeves:0:Cohort"] = "sp500",
                    ["CohortPaper:Sleeves:0:BudgetUsd"] = "2300",
                    ["CohortPaper:Sleeves:0:MaxPositions"] = "1",
                    ["CohortPaper:Sleeves:0:MaxSinglePositionWeight"] = "0.25",
                    ["CohortPaper:Sleeves:0:Enabled"] = "true",
                    ["CohortPaper:Sleeves:0:AllowNewEntries"] = "true",
                    ["CohortPaper:Sleeves:1:Cohort"] = "midcap_liquid",
                    ["CohortPaper:Sleeves:1:Enabled"] = "false"
                }).Build(),
                tempRoot);

            var predictorClient = fakePredictor.CreateClient(now: activeClock);
            using var operationalStatus = CreateOperationalStatus(predictorClient);

            // Broker regular session open at 10:00 ET:
            // - NVDA has an existing idempotent order (not yet in HeldLots before this tick -> Status == "existing")
            // - AVGO gets newly submitted on this tick (added to HeldLots -> Status == "submitted")
            var nvdaCid = CohortPaperStateStore.BuildClientOrderId("sp500", new DateOnly(2026, 12, 10), "NVDA", "buy");
            var liveBroker = new LiveWindowCohortBroker(
                nowUtc: activeClock,
                cash: 800m,
                existingByClientId: new Dictionary<string, CohortOrderSnapshot>(StringComparer.OrdinalIgnoreCase)
                {
                    [nvdaCid] = new("ord-nvda", nvdaCid, "NVDA", "buy", "limit", "oto", "new", 5m, 0m, null, 100.25m, 94.23m)
                });
            var stateStore = new CohortPaperStateStore(cohortOptions.StateDirectory);
            var engine = new CohortPaperExecutionEngine(
                cohortOptions,
                liveBroker,
                new MarketPredictorCohortSignalSource(predictorClient),
                stateStore,
                new EntryAdmissionControl(),
                new FixedLossCheck(),
                new FixedClock(activeClock),
                NullLogger<CohortPaperExecutionEngine>.Instance);
            using var hosted = new CohortPaperHostedService(
                cohortOptions,
                engine,
                NullLogger<CohortPaperHostedService>.Instance);
            await hosted.RunNowAsync(CancellationToken.None);

            // Case A: Both NVDA ("existing") and AVGO ("submitted") are still UNFILLED at the broker (Holdings = [], Cash = $800).
            // Ask $100.05 * 1.0020 collar = $100.2501 -> RoundUpCent = $100.26 -> 5 sh = $501.30 each -> total unsettled = $1,002.60 > $800 cash!
            var unfilledAccount = new DeskAccount(true, "Paper account", activeClock, [], Cash: 800m, Invested: 0m);
            var deskReader = new Mock<IDeskAccountReader>();
            deskReader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(unfilledAccount);

            var ledger = new Mock<IIsolatedSleeveSymbolLedger>();
            ledger.Setup(l => l.GetOwnedSymbols()).Returns(new HashSet<string>(["NVDA", "AVGO"], StringComparer.OrdinalIgnoreCase));

            var service = new SystemDiagnosticsReadService(
                deskReader.Object,
                operationalStatus,
                predictorClient,
                new FixedClock(activeClock),
                NullLogger<SystemDiagnosticsReadService>.Instance,
                cohortPaperService: hosted,
                cohortPaperOptions: cohortOptions,
                isolatedLedger: ledger.Object);

            var unfilledReport = await service.ReadAsync(CancellationToken.None);
            var sp500Unfilled = unfilledReport.Cohorts.Single(c => c.Cohort == "sp500");
            Assert.Equal("EXISTING BUY (5 sh)", sp500Unfilled.Candidates.Single(c => c.Ticker == "NVDA").Disposition);
            Assert.Equal("SUBMITTED BUY (5 sh)", sp500Unfilled.Candidates.Single(c => c.Ticker == "AVGO").Disposition);
            Assert.Equal("Skip: max_positions_full", sp500Unfilled.Candidates.Single(c => c.Ticker == "LLY").Disposition);
            Assert.Equal(0m, unfilledReport.Capital.DeployedMlUsd); // Neither working order has settled into broker holdings yet
            Assert.Equal(1_002.60m, unfilledReport.Capital.StagedMlTargetUsd);
            Assert.Equal(-202.60m, unfilledReport.Capital.ProjectedCashAfterMlUsd);
            Assert.NotNull(unfilledReport.Capital.MarginWarning);
            Assert.Contains("Unsettled staged/working ML buys ($1,002.60) exceed available broker cash ($800.00)", unfilledReport.Capital.MarginWarning);

            // Null audit subfields stay null on the diagnostic panel (never coerced to 0 or fabricated feed names).
            Assert.Null(sp500Unfilled.BarsAudit?.BarsSource);
            Assert.Null(sp500Unfilled.BarsAudit?.SymbolsReturned);
            Assert.Null(sp500Unfilled.BarsAudit?.BatchesFailed);
            Assert.Null(sp500Unfilled.NewsAudit?.NewsSource);
            Assert.Null(sp500Unfilled.NewsAudit?.ArticlesReturned);
            Assert.Null(sp500Unfilled.FinraDtcCoveredSymbols);

            // Case B: NVDA ("existing", NOT yet in HeldLots!) fills at the broker between CohortPaper ticks
            // (Holdings = [NVDA 5 sh, MV $501.30], Cash = $2,500), while AVGO ("submitted", in HeldLots) remains unfilled.
            // NVDA's settled fill contributes $0 to StagedMlTargetUsd (no double-subtraction from Cash!), while AVGO contributes $501.30.
            var midTickSettledAccount = new DeskAccount(
                true,
                "Paper account",
                activeClock,
                [new DeskHolding("NVDA", 5m, 100.26m, 501.30m, 501.30m, 0m)],
                Cash: 2_500m,
                Invested: 501.30m);
            deskReader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(midTickSettledAccount);

            var midTickReport = await service.ReadAsync(CancellationToken.None);
            Assert.Equal(501.30m, midTickReport.Capital.StagedMlTargetUsd);
            Assert.Equal(2_500m - 501.30m, midTickReport.Capital.ProjectedCashAfterMlUsd);
            Assert.Null(midTickReport.Capital.MarginWarning);
            var sp500MidTick = midTickReport.Cohorts.Single(c => c.Cohort == "sp500");
            Assert.Null(sp500MidTick.Candidates.Single(c => c.Ticker == "NVDA").EstimatedTargetUsd); // already settled
            Assert.Equal(501.30m, sp500MidTick.Candidates.Single(c => c.Ticker == "AVGO").EstimatedTargetUsd); // still working
            Assert.Equal("Skip: max_positions_full", sp500MidTick.Candidates.Single(c => c.Ticker == "LLY").Disposition);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static OperationalStatusService CreateOperationalStatus(MarketPredictorHttpClient predictorClient)
    {
        var sync = new Mock<IOrderSynchronizationCoordinator>();
        sync.Setup(s => s.GetHealth()).Returns(new OrderSynchronizationHealth(true, FixedNow, FixedNow, new Dictionary<string, int>()));
        var reconcile = new Mock<IAccountReconciliationService>();
        reconcile.Setup(r => r.GetHealth()).Returns(new AccountReconciliationHealth(true, FixedNow, "clean", null, 0));
        var admission = new Mock<IEntryAdmissionControl>();
        admission.Setup(a => a.GetSnapshot()).Returns(new EntryAdmissionSnapshot(true, []));
        return new OperationalStatusService(
            new AlpacaCredentialProvider(new ConfigurationBuilder().Build()),
            Mock.Of<IRawArchiveWriter>(),
            sync.Object,
            reconcile.Object,
            admission.Object,
            predictorClient,
            new TradingEnvironmentService(),
            new FixedClock(FixedNow),
            NullLogger<OperationalStatusService>.Instance);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubCohortBroker(decimal cash, IReadOnlyList<CohortPositionSnapshot> positions) : ICohortPaperBroker
    {
        public Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct) =>
            Task.FromResult(new CohortAccountSnapshot("PA-TEST-123", "ACTIVE", cash, cash * 2m, cash + positions.Sum(p => p.MarketValue), false, false));

        public Task<CohortBrokerClock> GetClockAsync(CancellationToken ct) =>
            Task.FromResult(new CohortBrokerClock(FixedNow, IsOpen: false, FixedNow.AddHours(1), FixedNow.AddHours(7.5)));

        public Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct) =>
            Task.FromResult<CohortMarketSession?>(new CohortMarketSession(
                date,
                new DateTimeOffset(2026, 12, 10, 14, 30, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 10, 21, 0, 0, TimeSpan.Zero)));

        public Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct) =>
            Task.FromResult(positions);

        public Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>([]);

        public Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct) =>
            Task.FromResult<CohortOrderSnapshot?>(null);

        // The diagnostics fixture has no recorded broker orders.
        // These fixtures have no finished orders.
        public Task<IReadOnlyList<CohortOrderSnapshot>> GetClosedOrdersAsync(string symbol, DateTimeOffset submittedAfterUtc, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>([]);

        public Task<CohortOrderSnapshot?> FindOrderByIdAsync(string brokerOrderId, CancellationToken ct) =>
            Task.FromResult<CohortOrderSnapshot?>(null);

        // Any protective submission from the read-only diagnostics page is a test failure.
        public Task<CohortOrderSnapshot> SubmitStopOrderAsync(CohortStopOrderRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Read-only diagnostics must never submit a stop.");

        public Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct)
        {
            var mid = symbol switch
            {
                "NVDA" => 140m,
                "ANET" => 110m,
                "FTNT" => 96m,
                "SPY" => 600m,
                _ => 100m
            };
            return Task.FromResult(new CohortQuoteSnapshot(symbol, mid - 0.05m, mid + 0.05m, FixedNow));
        }

        public Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Read-only diagnostic test must never submit orders.");

        public Task CancelOrderAsync(string brokerOrderId, CancellationToken ct) =>
            throw new InvalidOperationException("Read-only diagnostic test must never cancel orders.");
    }

    private sealed class LiveWindowCohortBroker(
        DateTimeOffset nowUtc,
        decimal cash,
        IReadOnlyDictionary<string, CohortOrderSnapshot> existingByClientId) : ICohortPaperBroker
    {
        public Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct) =>
            Task.FromResult(new CohortAccountSnapshot("PA-TEST-123", "ACTIVE", cash, cash * 2m, cash, false, false));

        public Task<CohortBrokerClock> GetClockAsync(CancellationToken ct) =>
            Task.FromResult(new CohortBrokerClock(nowUtc, IsOpen: true, nowUtc.AddDays(1), nowUtc.AddHours(6)));

        public Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct) =>
            Task.FromResult<CohortMarketSession?>(new CohortMarketSession(
                date,
                new DateTimeOffset(2026, 12, 10, 14, 30, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 10, 21, 0, 0, TimeSpan.Zero)));

        public Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortPositionSnapshot>>([]);

        public Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>([]);

        public Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct) =>
            Task.FromResult(existingByClientId.GetValueOrDefault(clientOrderId));

        // Lookup uses the exact broker identity of the seeded order.
        // These fixtures have no finished orders.
        public Task<IReadOnlyList<CohortOrderSnapshot>> GetClosedOrdersAsync(string symbol, DateTimeOffset submittedAfterUtc, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>([]);

        public Task<CohortOrderSnapshot?> FindOrderByIdAsync(string brokerOrderId, CancellationToken ct) =>
            Task.FromResult(existingByClientId.Values.SingleOrDefault(order => order.OrderId == brokerOrderId));

        // No filled holdings exist in this submission fixture.
        public Task<CohortOrderSnapshot> SubmitStopOrderAsync(CohortStopOrderRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("An empty portfolio cannot require a protective stop.");

        public Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct) =>
            Task.FromResult(new CohortQuoteSnapshot(symbol, 99.95m, 100.05m, nowUtc));

        public Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct) =>
            Task.FromResult(new CohortOrderSnapshot(
                "ord-" + request.Symbol.ToLowerInvariant(),
                request.ClientOrderId,
                request.Symbol,
                request.Side,
                "limit",
                "oto",
                "accepted",
                request.WholeQuantity,
                0m,
                null,
                request.LimitPrice,
                request.AttachedStopLossPrice));

        public Task CancelOrderAsync(string brokerOrderId, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
