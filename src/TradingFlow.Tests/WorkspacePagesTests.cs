using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System.Net;
using System.Text.Encodings.Web;
using TradingFlow.Application.Jobs;
using TradingFlow.Contracts.V1;
using TradingFlow.Data.Context;
using TradingFlow.Data.Jobs;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Storage;
using TradingFlow.Web;
using TradingFlow.Web.Models;
using TradingFlow.Web.Pages;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Tests;

/// <summary>
/// Focused tests for the workspace pages: plan-scoped SQLite lookup with fault isolation,
/// saved-plan monthly matrix builder (strictly monthly, non-pooled, batch/hash aware), and Razor/JS/CSS contracts.
/// </summary>
public sealed class WorkspacePagesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 15, 0, 0, TimeSpan.Zero);

    // Creates a minimal saved plan fixture for testing monthly matrix projection without disk or database IO.
    private static BacktestPlanResponse CreatePlan(long planId, string runName, params StrategyReference[] strategies)
    {
        var universeId = Guid.NewGuid();
        var run = new StartBacktestRequest(
            ContractVersions.VersionOne,
            runName,
            universeId,
            strategies,
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 10, 30, 21, 0, 0, TimeSpan.Zero),
            100_000m,
            0.5m,
            20m,
            10,
            "use_cache",
            "full",
            "idem-plan-test");
        var source = new UniversePreviewResponse(
            ContractVersions.VersionOne,
            universeId,
            "swing",
            Now.AddMinutes(-5),
            Now.AddMinutes(25),
            "sha-universe",
            [],
            []);
        var cohorts = new[] { new BacktestCohort("Group 1", ["AAPL", "MSFT"], 100_000m) };
        return new BacktestPlanResponse(planId, Now, run, cohorts, strategies.Length, 32, "Research screen cohort", source, "sha-cfg");
    }

    // Creates a BacktestJobSnapshot fixture with explicit creation timestamp, monthly rows, and diagnostics.
    private static BacktestJobSnapshot CreateJob(
        long planId,
        string cohortName,
        StrategyReference strategy,
        string strategyName,
        string status,
        IReadOnlyList<MonthlyRunResult> monthly,
        IReadOnlyDictionary<string, int>? rejections = null,
        DateTimeOffset? createdAtUtc = null,
        string? errorMessage = null,
        string? monthlyUnavailableReason = null)
    {
        var created = createdAtUtc ?? Now.AddMinutes(-10);
        BacktestResult? result = null;
        if (rejections is not null)
        {
            var dailyPnl = new DailyPnlSummary(20, 5, 3, 2, 1200m, 60m, 240m, 500m, new DateOnly(2026, 5, 10), -200m, new DateOnly(2026, 5, 12));
            var diagnostic = new StrategyDiagnosticReport(
                strategy.StrategyId,
                strategyName,
                100,
                20,
                5,
                60m,
                400m,
                -150m,
                2.6m,
                dailyPnl,
                [],
                new Dictionary<string, int>(),
                rejections,
                new Dictionary<string, IReadOnlyList<string>>(),
                []);
            result = new BacktestResult(
                $"run-{strategy.StrategyId}",
                "result.json",
                created,
                created.AddMinutes(5),
                100_000m,
                101_200m,
                1_200m,
                1.2m,
                0.06m,
                20,
                1.1m,
                null,
                100,
                20,
                5,
                15,
                3,
                2,
                [],
                [],
                null!,
                [],
                [diagnostic],
                [],
                []);
        }

        return new BacktestJobSnapshot(
            Guid.NewGuid(),
            $"run-{strategy.StrategyId}",
            "config.yaml",
            status,
            created,
            created.AddSeconds(5),
            created.AddMinutes(5),
            errorMessage,
            status,
            2,
            2,
            [],
            result,
            [],
            MonthlyResults: monthly,
            MonthlyUnavailableReason: monthlyUnavailableReason,
            Cohort: new BacktestCohortExecution(planId, cohortName, ["AAPL", "MSFT"], 100_000m, strategy));
    }

    [Fact]
    public void SavedPlanMatrixPreservesPerStrategyBatchHashValuationUnavailableReasonAndRejectionsWithoutPooling()
    {
        var longRef = new StrategyReference("swing_long_v1", "1.0.0", "aaaa1111bbbb2222cccc3333dddd4444");
        var shortRef = new StrategyReference("swing_short_v1", "1.0.0", "ffff9999eeee8888dddd7777cccc6666");
        var plan = CreatePlan(42, "may-oct-diagnostic", longRef, shortRef);

        var olderBatchTime = Now.AddHours(-3);
        var newerBatchTime = Now.AddHours(-1);

        var longOlderFailedJob = CreateJob(
            42,
            "Group 1",
            longRef,
            "Long Breakout V1",
            "failed",
            [],
            createdAtUtc: olderBatchTime,
            errorMessage: "Market data feed timed out during warmup.");

        var longNewerJob = CreateJob(
            42,
            "Group 1",
            longRef,
            "Long Breakout V1",
            "completed",
            [
                new MonthlyRunResult(longRef, "Group 1", "2026-06", 102_500m, 101_000m, -1.46m, 3, "marked_to_market_daily_close", PartialMonth: true, UnavailableReason: null, MaxDrawdownPct: 2.1m, StrategyName: "Long Breakout V1", OpenPositions: 1),
                new MonthlyRunResult(longRef, "Group 1", "2026-05", 100_000m, 102_500m, 2.50m, 4, "marked_to_market_daily_close", PartialMonth: false, UnavailableReason: null, MaxDrawdownPct: 0.9m, StrategyName: "Long Breakout V1", OpenPositions: 0)
            ],
            new Dictionary<string, int>
            {
                ["min_average_range_pct_not_met"] = 12,
                ["vix_above_long_limit"] = 28,
                ["earnings_blackout"] = 4
            },
            createdAtUtc: newerBatchTime);

        var shortJob = CreateJob(
            42,
            "Group 1",
            shortRef,
            "Short Breakdown V1",
            "completed",
            [
                new MonthlyRunResult(shortRef, "Group 1", "2026-05", 100_000m, null, null, 0, "realized_closed_trade_equity", PartialMonth: false, UnavailableReason: "Benchmark close missing", MaxDrawdownPct: null, StrategyName: "Short Breakdown V1", OpenPositions: 0)
            ],
            new Dictionary<string, int>
            {
                ["vix_below_short_limit"] = 19
            },
            createdAtUtc: newerBatchTime);

        // Unrelated plan job must never leak into plan 42's matrix.
        var otherPlanJob = CreateJob(
            999,
            "Group 1",
            longRef,
            "Other Plan Strategy",
            "completed",
            [new MonthlyRunResult(longRef, "Group 1", "2026-07", 100_000m, 110_000m, 10.0m, 5, "marked_to_market_daily_close", false, null)]);

        var matrix = SavedPlanMonthlyMatrixBuilder.Build(plan, [shortJob, otherPlanJob, longOlderFailedJob, longNewerJob]);

        Assert.Equal(ContractVersions.VersionOne, matrix.ContractVersion);
        Assert.Equal(42, matrix.PlanId);
        Assert.Equal("may-oct-diagnostic", matrix.RunName);
        Assert.Equal(["2026-05", "2026-06"], matrix.Months);
        Assert.Equal(3, matrix.Rows.Count);

        // Two batches of the same strategy/cohort stay separate and ordered newest CreatedAtUtc first.
        var longRows = matrix.Rows.Where(r => r.StrategyId == "swing_long_v1").ToArray();
        Assert.Equal(2, longRows.Length);
        Assert.Equal(newerBatchTime, longRows[0].CreatedAtUtc);
        Assert.Equal(olderBatchTime, longRows[1].CreatedAtUtc);
        Assert.Equal(longRef.ContentSha256, longRows[0].ContentSha256);
        Assert.Null(longRows[0].MonthlyUnavailableReason);
        Assert.Equal("Market data feed timed out during warmup.", longRows[1].MonthlyUnavailableReason);

        var longRow = longRows[0];
        Assert.Equal("Long Breakout V1", longRow.StrategyName);
        Assert.Equal(["2026-05", "2026-06"], longRow.Cells.Select(c => c.Month));
        Assert.Equal(2.50m, longRow.Cells[0].ReturnPct);
        Assert.False(longRow.Cells[0].PartialMonth);
        Assert.Equal("marked_to_market_daily_close", longRow.Cells[0].ValuationBasis);
        Assert.Equal(-1.46m, longRow.Cells[1].ReturnPct);
        Assert.True(longRow.Cells[1].PartialMonth);
        Assert.Equal(1, longRow.Cells[1].OpenPositions);
        Assert.Equal(["vix_above_long_limit", "min_average_range_pct_not_met", "earnings_blackout"], longRow.TopRejections.Select(x => x.Code));
        Assert.Equal([28, 12, 4], longRow.TopRejections.Select(x => x.Count));
        // The drawer shows the sentence the server sends; the script holds no thresholds or labels of its own.
        Assert.All(longRow.TopRejections, item => Assert.False(String.IsNullOrWhiteSpace(item.Explanation)));

        var shortRow = Assert.Single(matrix.Rows, r => r.StrategyId == "swing_short_v1");
        Assert.Equal(shortRef.ContentSha256, shortRow.ContentSha256);
        var unavailableCell = Assert.Single(shortRow.Cells);
        Assert.Null(unavailableCell.ReturnPct);
        Assert.Equal("realized_closed_trade_equity", unavailableCell.ValuationBasis);
        Assert.Equal("Benchmark close missing", unavailableCell.UnavailableReason);
        Assert.Equal("vix_below_short_limit", Assert.Single(shortRow.TopRejections).Code);

        // Oct 8 governance rule: matrix contracts must never expose accumulated or pooled return fields.
        var forbiddenTokens = new[] { "TotalReturn", "Cumulative", "Pooled", "AverageReturn", "CombinedReturn" };
        foreach (var type in new[] { typeof(SavedPlanMonthlyMatrixResponse), typeof(SavedPlanMonthlyMatrixRow), typeof(SavedPlanMonthlyMatrixCell) })
        {
            foreach (var prop in type.GetProperties())
            {
                Assert.DoesNotContain(forbiddenTokens, token => prop.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public async Task SqlitePlanJobQueryFiltersByPlanIdAndIsolatesMalformedLegacyRequestJson()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tf-ui2-plan-query-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<TradingFlowDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;
            var factory = new InlineContextFactory(options);
            await using (var setup = new TradingFlowDbContext(options))
            {
                await setup.Database.EnsureCreatedAsync();
            }

            var repo = new SqliteJobRepository(factory);
            var olderPlan42Id = Guid.NewGuid();
            var newerPlan42Id = Guid.NewGuid();
            var otherPlanId = Guid.NewGuid();
            var malformedJsonId = Guid.NewGuid();
            var incompleteSchemaId = Guid.NewGuid();
            var nullJsonId = Guid.NewGuid();

            Assert.True(await repo.TryEnqueueBatchAsync(
                [
                    BuildPersistedJob(olderPlan42Id, "backtest", Now.AddMinutes(-20), """{"schemaVersion":1,"files":[{"path":"a.yaml","length":1,"sha256":"abc"}],"workflow":{"cohort":{"planId":42}}}"""),
                    BuildPersistedJob(newerPlan42Id, "backtest", Now.AddMinutes(-5), """{"schemaVersion":1,"files":[{"path":"b.yaml","length":1,"sha256":"def"}],"workflow":{"cohort":{"planId":42}}}"""),
                    BuildPersistedJob(otherPlanId, "backtest", Now.AddMinutes(-10), """{"schemaVersion":1,"files":[{"path":"c.yaml","length":1,"sha256":"ghi"}],"workflow":{"cohort":{"planId":999}}}"""),
                    BuildPersistedJob(malformedJsonId, "backtest", Now.AddMinutes(-15), "{not-valid-json"),
                    BuildPersistedJob(incompleteSchemaId, "backtest", Now.AddMinutes(-12), """{"schemaVersion":1,"files":[]}"""),
                    BuildPersistedJob(nullJsonId, "backtest", Now.AddMinutes(-11), "null")
                ],
                maximumNonTerminalJobs: 20,
                CancellationToken.None));

            var plan42Jobs = await repo.GetJobsForPlanAsync("backtest", 42, CancellationToken.None);
            Assert.Equal([newerPlan42Id, olderPlan42Id], plan42Jobs.Select(job => job.Id));

            // Light JsonDocument parser also isolates malformed / legacy / null payloads without throwing.
            Assert.Equal(42L, TradingFlow.Data.Jobs.SqliteJobRepository.TryExtractPlanId("""{"workflow":{"cohort":{"planId":42}}}"""));
            Assert.Null(TradingFlow.Data.Jobs.SqliteJobRepository.TryExtractPlanId("{not-valid-json"));
            Assert.Null(TradingFlow.Data.Jobs.SqliteJobRepository.TryExtractPlanId("null"));
            Assert.Null(TradingFlow.Data.Jobs.SqliteJobRepository.TryExtractPlanId("""{"schemaVersion":1,"files":[]}"""));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void DeskExposesAlwaysVisibleReadinessCompactPausedPreparationAndCascadeSafeLayout()
    {
        var layout = WebFile("Pages/Shared/_Layout.cshtml");
        var stylesSectionIdx = layout.IndexOf("@await RenderSectionAsync(\"Styles\", required: false)", StringComparison.Ordinal);
        var tokensCssIdx = layout.IndexOf("tokens.css", StringComparison.Ordinal);
        var componentsCssIdx = layout.IndexOf("components.css", StringComparison.Ordinal);
        var workspacesCssIdx = layout.IndexOf("workspaces.css", StringComparison.Ordinal);
        Assert.True(stylesSectionIdx >= 0 && stylesSectionIdx < tokensCssIdx && tokensCssIdx < componentsCssIdx && componentsCssIdx < workspacesCssIdx,
            "_Layout.cshtml must render page Styles section strictly before tokens.css, components.css, and workspaces.css.");
        Assert.DoesNotContain("ui2-foundation.css", layout);
        // One base sheet replaced the ten older ones; page styles and the three workspace sheets still follow it.
        var baseIdx = layout.IndexOf("base.css", StringComparison.Ordinal);
        Assert.True(baseIdx >= 0 && baseIdx < stylesSectionIdx);
        foreach (var name in new[] { "site", "modernist", "desk-grid", "polish", "features", "workspace", "desk-universe", "orders-screen", "order-workflow", "desk-theme" })
            Assert.False(File.Exists(Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web", "wwwroot", "css", name + ".css")), name);

        var desk = WebFile("Pages/Desk.cshtml");
        var focusStart = desk.IndexOf("id=\"watch-focus-content\"", StringComparison.Ordinal);
        var chartWindowStart = desk.IndexOf("id=\"watch-chart-window\"", StringComparison.Ordinal);
        var technicalsStart = desk.IndexOf("id=\"watch-technicals-block\"", StringComparison.Ordinal);
        var inspectorStart = desk.IndexOf("id=\"watch-inspector\"", StringComparison.Ordinal);
        var strategyStart = desk.IndexOf("id=\"watch-strategy-block\"", StringComparison.Ordinal);
        var planSummaryStart = desk.IndexOf("id=\"watch-ticket-plan-summary\"", StringComparison.Ordinal);
        var orderHelpStart = desk.IndexOf("id=\"watch-order-help\"", StringComparison.Ordinal);
        var exitHelpStart = desk.IndexOf("id=\"watch-exit-help\"", StringComparison.Ordinal);
        var holdingStart = desk.IndexOf("id=\"watch-holding-block\"", StringComparison.Ordinal);
        var newsStart = desk.IndexOf("<section class=\"watch-news\" id=\"watch-news\"", StringComparison.Ordinal);

        Assert.True(focusStart >= 0 && focusStart < chartWindowStart && chartWindowStart < technicalsStart &&
                    technicalsStart < inspectorStart && inspectorStart < strategyStart && strategyStart < planSummaryStart &&
                    planSummaryStart < orderHelpStart && orderHelpStart < exitHelpStart &&
                    exitHelpStart < holdingStart && holdingStart < newsStart,
            "Chart window (with embedded completed-1d indicators) must sit in #watch-focus-content, and strategy readiness with order hints, holding and news must sit in #watch-inspector with no ticket buttons below news.");
        // The group & catalyst tools and the strategy-runs panel left the Desk (operator feedback, 22 Nov 2026).
        Assert.DoesNotContain("watch-evidence", desk);
        Assert.DoesNotContain("_CandidateWorkflow", desk);
        Assert.DoesNotContain("_PreparationSummary", desk);
        Assert.DoesNotContain("desk-options-selected", desk);
        Assert.DoesNotContain("watch-today-support", desk);
        Assert.Contains("@section Styles", desk);

        var deskJs = DeskScripts();
        foreach (var token in new[]
                 {
                     "function humanizeCheck(", "check?.explanation ||", "check.gateName", "check.rejectionCode", "check.inputs", "ArrowDown", "ArrowUp", "selectStock("
                 })
        {
            Assert.Contains(token, deskJs);
        }

        // The wording comes from the server; the script must not carry its own copy of the check labels.
        Assert.DoesNotContain("checkLabels", deskJs);

        var css = CssBundle();
        foreach (var token in new[]
                 {
                     "@media (min-width: 1440px)", "html body.workspace-app .watch-desk .watch-grid",
                     "minmax(480px, 36fr) minmax(430px, 42fr) minmax(240px, 22fr)", ".watch-strategy-check-item"
                 })
        {
            Assert.Contains(token, css);
        }
    }

    [Fact]
    public void StrategyLabWiresDirectionPillsWindowPresetsResearchScreenAutoGroupAndMonthlyMatrix()
    {
        var lab = WebFile("Pages/Backtests.cshtml");
        foreach (var token in new[]
                 {
                     "data-direction=\"@strategy.Definition.Direction.ToString().ToLowerInvariant()\"",
                     "data-strategy-select=\"long\"", "data-strategy-select=\"short\"", "data-strategy-select=\"clear\"",
                     // The test-window preset comes from the selected profile's time_window, never a date written in the page.
                     "data-window-preset=\"profile\"", "BacktestTestWindows.ProfileWindow(config.Config.TimeWindow", "data-held-back-period", "data-held-back-warning", "Clear dates",
                     "id=\"saved-plan-matrix-panel\"", "data-current-plan-id=\"@(job?.Cohort?.PlanId)\"",
                     "@section Styles"
                 })
        {
            Assert.Contains(token, lab);
        }

        var workflowJs = LabScripts();
        foreach (var token in new[]
                 {
                     "/monthly-matrix", "research_screen", "groupSize.value = '1000'",
                     "▲ +", "(partial)", "/Backtests?jobId=", "wireStrategyDirectionHelpers", "wireWindowPresetHelpers", "function syncProfileWindowPreset(", "function syncHeldBackPeriods(", "/trades?month=",
                     "hideSavedPlanMatrix", "row.contentSha256", "row.createdAtUtc", "row.monthlyUnavailableReason",
                     "lab-matrix-reason"
                 })
        {
            Assert.Contains(token, workflowJs);
        }

        var endpoints = WebFile("BacktestPlanEndpoints.cs");
        Assert.Contains("/backtests/plans/{id:long}/monthly-matrix", endpoints);
        Assert.Contains("Results.NotFound()", endpoints);
    }

    [Fact]
    public void CatalystsAndOptionsHeadersKeepScreenReaderTitleAndContextualDeskLinks()
    {
        // The sidebar and sub-tab name the screen, so the visible eyebrow/heading/subtitle are gone and the
        // heading stays for screen readers only.
        var news = WebFile("Pages/News.cshtml");
        Assert.Contains("<h1 class=\"visually-hidden\">News</h1>", news);
        Assert.DoesNotContain("class=\"eyebrow\"", news);
        Assert.Contains("asp-route-symbol=\"@Model.Ticker\">Open Desk ↗</a>", news);
        Assert.Contains("@section Styles", news);

        var earnings = WebFile("Pages/Earnings.cshtml");
        Assert.Contains("<h1 class=\"visually-hidden\">Earnings monitor</h1>", earnings);
        Assert.DoesNotContain("class=\"eyebrow\"", earnings);
        Assert.Contains("asp-page=\"/Desk\">Open Desk ↗</a>", earnings);
        Assert.Contains("@section Styles", earnings);
    }

    [Fact]
    public void SavedPlanMonthTradesListEveryTradeOfTheClickedMonthWithNyExitMonthAndRMultiple()
    {
        var strategyRef = new StrategyReference("swing_long_v1", "1.0.0", "aaaa1111bbbb2222cccc3333dddd4444");
        var plan = CreatePlan(77, "drawer-sample-check", strategyRef);
        var trades = new List<BacktestTrade>();
        // 30 June trades for swing_long_v1 plus 1 unrelated strategy trade: the June drawer lists all 30 (no 25-trade cap), only this strategy's, newest first.
        for (var i = 0; i < 30; i++)
        {
            var exitDate = new DateOnly(2026, 6, 1).AddDays(i % 20);
            var exitStamp = new DateTimeOffset(exitDate.ToDateTime(new TimeOnly(20, 0)), TimeSpan.Zero);
            trades.Add(new BacktestTrade(
                Ticker: $"T{i:00}",
                StrategyName: "Long Breakout V1",
                Direction: "long",
                EntryTimestamp: exitStamp.AddDays(-2),
                ExitTimestamp: exitStamp,
                ShareQuantity: 10,
                EntryPrice: 100m,
                ExitPrice: 106m,
                StopLossPrice: 97m,
                TakeProfitPrice: 109m,
                ExitReason: "target_hit",
                GrossProfit: 60m,
                Fees: 1m,
                NetProfit: 59m,
                StrategyId: strategyRef.StrategyId)
            {
                ExitFillTiming = new BacktestFillTiming(exitDate, exitStamp, "completed_bar", exitStamp, exitStamp)
            });
        }

        // Cross-month UTC vs NY boundary: 2026-06-01 01:30 UTC is 2026-05-31 21:30 NY -> must stamp "2026-05" on intraday valuation.
        var boundaryExitUtc = new DateTimeOffset(2026, 6, 1, 1, 30, 0, TimeSpan.Zero);
        trades.Add(new BacktestTrade(
            Ticker: "NVDA",
            StrategyName: "Long Breakout V1",
            Direction: "long",
            EntryTimestamp: boundaryExitUtc.AddHours(-4),
            ExitTimestamp: boundaryExitUtc,
            ShareQuantity: 5,
            EntryPrice: 200m,
            ExitPrice: 210m,
            StopLossPrice: 195m,
            TakeProfitPrice: 215m,
            ExitReason: "session_close",
            GrossProfit: 50m,
            Fees: 0.5m,
            NetProfit: 49.5m,
            StrategyId: strategyRef.StrategyId));

        // Unrelated strategy trade must never leak into swing_long_v1 sample trades.
        trades.Add(new BacktestTrade(
            Ticker: "OTHER",
            StrategyName: "Other Strategy",
            Direction: "short",
            EntryTimestamp: Now.AddDays(-2),
            ExitTimestamp: Now.AddDays(-1),
            ShareQuantity: 10,
            EntryPrice: 50m,
            ExitPrice: 48m,
            StopLossPrice: 52m,
            TakeProfitPrice: 46m,
            ExitReason: "stop",
            GrossProfit: 20m,
            Fees: 0m,
            NetProfit: 20m,
            StrategyId: "different_strategy"));

        var portfolioState = new BacktestPortfolioState(
            ValuationBasis: TradingFlow.Backtesting.IntradayPortfolioExecution.ValuationBasis,
            CutoffUtc: new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero),
            AdmittedOrderCount: 31,
            FilledCandidateCount: 31,
            ClosedTradeCount: 31,
            Fills: [],
            OpenPositions: [],
            PendingOrders: [],
            PendingExits: [],
            Sessions: [])
        {
            StartUtc = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)
        };
        var strategyResult = new StrategyBacktestResult(
            strategyRef.StrategyId, "Long Breakout V1", "research", 100_000m, 101_000m, 1_000m, 1.0m, 0.05m, 20, 0.5m,
            31, 31, 0, 31, 0, trades)
        {
            PortfolioState = portfolioState
        };
        var result = new BacktestResult(
            "drawer-run", "result.json", Now.AddMinutes(-10), Now, 100_000m, 101_000m, 1_000m, 1.0m, 0.05m, 20, 0.5m,
            null, 100, 31, 31, 0, 31, 0, [strategyResult], [], null!, trades, [], [], []);
        var job = new BacktestJobSnapshot(
            Guid.NewGuid(), "drawer-run", "config.yaml", "completed", Now.AddMinutes(-10), Now.AddMinutes(-9), Now,
            null, "completed", 2, 2, [], result, [],
            MonthlyResults: [new MonthlyRunResult(strategyRef, "Group 1", "2026-06", 100_000m, 101_000m, 1.0m, 30, portfolioState.ValuationBasis, false, null)],
            Cohort: new BacktestCohortExecution(77, "Group 1", ["NVDA"], 100_000m, strategyRef));

        // The matrix no longer carries trades; the drawer loads them per month.
        var matrix = SavedPlanMonthlyMatrixBuilder.Build(plan, [job]);
        Assert.Null(Assert.Single(matrix.Rows).SampleTrades);
        var noPublishedResult = new PublishedTrades(null, "The original result file is not accessible.");
        var storedJune = SavedPlanMonthlyMatrixBuilder.BuildMonthTrades(job, "2026-06", noPublishedResult);
        Assert.False(storedJune.FromPublishedResult);
        Assert.Equal("The original result file is not accessible.", storedJune.UnavailableReason);
        var june = storedJune.Trades;
        Assert.Equal(30, june.Count);
        Assert.DoesNotContain(june, t => t.Ticker == "OTHER");
        Assert.True(june.Zip(june.Skip(1)).All(pair => pair.First.ExitTimestampUtc >= pair.Second.ExitTimestampUtc));
        Assert.All(june, t => Assert.Equal(2.0m, t.RMultiple));
        // Stored trades carry the strategy document's own ID while the job carries the catalog ID; they must still be listed.
        const string documentId = "research.long-breakout.bt-v1";
        var documentTrades = trades.Select(trade => trade.StrategyId == strategyRef.StrategyId ? trade with { StrategyId = documentId } : trade).ToArray();
        var documentJob = job with { Result = result with { StrategyResults = [strategyResult with { StrategyId = documentId }], CompletedTrades = documentTrades } };
        Assert.Equal(june, SavedPlanMonthlyMatrixBuilder.BuildMonthTrades(documentJob, "2026-06", noPublishedResult).Trades);

        // The published result wins over the job's stored, shortened trade list.
        var shortened = job with { Result = result with { CompletedTrades = trades.Take(5).ToArray() } };
        var publishedJune = SavedPlanMonthlyMatrixBuilder.BuildMonthTrades(shortened, "2026-06", new PublishedTrades(trades, null));
        Assert.True(publishedJune.FromPublishedResult);
        Assert.Equal(june, publishedJune.Trades);
        // The trades endpoint accepts only real "yyyy-MM" month keys.
        Assert.True(SavedPlanMonthlyMatrixBuilder.IsMonthKey("2017-01"));
        Assert.True(SavedPlanMonthlyMatrixBuilder.IsMonthKey("2026-12"));
        foreach (var bad in new[] { null, "", "2026-13", "2026-1", "26-01", "2026-01-01", "abcd-ef" })
            Assert.False(SavedPlanMonthlyMatrixBuilder.IsMonthKey(bad));

        // Verify NY boundary trade stamps 2026-05 when included as newest trade.
        var boundaryOnlyResult = result with { CompletedTrades = [trades.Single(t => t.Ticker == "NVDA")] };
        var boundarySample = Assert.Single(SavedPlanMonthlyMatrixBuilder.BuildMonthTrades(job with { Result = boundaryOnlyResult }, "2026-05", noPublishedResult).Trades);
        Assert.Equal("2026-05", boundarySample.Month);
        Assert.Equal(2.0m, boundarySample.RMultiple);

        // Governance check: SavedPlanMonthlyTradeSample never exposes pooled/accumulated return fields.
        var forbiddenTokens = new[] { "TotalReturn", "Cumulative", "Pooled", "AverageReturn", "CombinedReturn" };
        foreach (var prop in typeof(SavedPlanMonthlyTradeSample).GetProperties())
        {
            Assert.DoesNotContain(forbiddenTokens, token => prop.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void DeskTicketPlanKeepsAShortStrategyOnItsOwnSideAndRefusesEitherWayStrategies()
    {
        var shortStrategy = new TradingFlow.Domain.Strategies.StrategyDefinition(
            StrategyId: "short_breakdown_v1",
            StrategyName: "Short Breakdown V1",
            Source: "research",
            Version: 1,
            Timeframe: "1d",
            Direction: "short",
            EntryRules: null!,
            Confluence: null!,
            ExitRules: new TradingFlow.Domain.Strategies.ExitRules(1m, 2.5m, 120m, false, 1m, 1m, false, false, false, 0),
            Execution: null!,
            Session: null!);
        // Without bars a short plan has no levels yet, but it is still labelled short (never inverted to a long plan).
        var plan = DeskTicketPlanService.Build(shortStrategy, 150m, [], [], [], [], 250m);
        Assert.Null(plan.Stop);
        Assert.Null(plan.Target);
        Assert.Equal("short", plan.Direction);
        Assert.Equal(250m, plan.RiskBudget);

        // A strategy that may enter either way has no single side to plan.
        var either = DeskTicketPlanService.Build(shortStrategy with { Direction = "both" }, 150m, [], [], [], [], 250m);
        Assert.Null(either.Stop);
        Assert.Contains("either way", either.StopNote);
    }

    [Fact]
    public void PagesCoverCompactScannerChartLevelsRiskTicketLabDrawerAndCatalystsOpra()
    {
        // 1. 40% left compact 6-col Desk scanner (keeps News col 6!) + 60% right chart window with embedded basic indicators & pinned OPRA
        var desk = WebFile("Pages/Desk.cshtml");
        // The SPY/QQQ options panel partial was removed: the strip chip and the selected-stock line replaced it.
        Assert.False(File.Exists(Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web", "Pages", "Shared", "_OptionsSentimentPanel.cshtml")));
        var chartPartial = WebFile("Pages/Shared/_StockChart.cshtml");
        // One fixed stock table: Stock · Price now · Indicators (day) · Strategy · RVOL/ATR · Trade, no column modes and no News column.
        Assert.DoesNotContain("watch-density-toggle", desk);
        Assert.DoesNotContain("data-scanner-density", desk);
        foreach (var column in new[] { ">Price now</th>", ">Indicators (day)</th>", ">Strategy</th>", ">Trade</th>" }) Assert.Contains(column, desk);
        Assert.DoesNotContain(">News</th>", desk);
        // Outside regular hours the column is relabelled so an after-hours move is never called "Day %".
        Assert.Contains("id=\"watch-change-head\"", desk);
        var deskJs = DeskScripts();
        Assert.Contains("'Price · since close'", deskJs);
        Assert.Contains("Latest quote (session unknown)", deskJs);
        Assert.Contains("function changeBasisTitle(row)", deskJs);
        Assert.Contains("RVOL · ATR", desk);
        Assert.Contains("class=\"watch-chart-window\"", desk);
        Assert.Contains("class=\"watch-strategy-group\"", desk);
        Assert.Contains("id=\"watch-strategy-refresh\"", desk);
        Assert.DoesNotContain("data-chart-inline-studies", chartPartial);
        Assert.Contains("class=\"stock-chart-more\"", chartPartial);
        var chartIdx = desk.IndexOf("<partial name=\"_StockChart\"", StringComparison.Ordinal);
        var orderHelpIdx = desk.IndexOf("id=\"watch-order-help\"", StringComparison.Ordinal);
        Assert.True(chartIdx >= 0 && chartIdx < orderHelpIdx,
            "_StockChart must sit inside #watch-focus-content before the inspector order help.");
        Assert.DoesNotContain("id=\"desk-options-selected\"", desk);
        Assert.DoesNotContain("desk-options.js", desk);

        // 2. Chart Entry / Stop / Target reference lines + Desk defaultStudies
        var plotJs = WebFile("wwwroot/js/stock-chart-plot.js");
        foreach (var token in new[] { "function setTradePlanLevels(", "createPriceLine(", "removePriceLine(", "title: tradePlan.direction === 'short' ? 'Bid' : 'Ask'", "title: 'Stop'", "title: 'Target'", "paintTradePlanLines()" })
        {
            Assert.Contains(token, plotJs);
        }

        var chartJs = WebFile("wwwroot/js/stock-chart.js");
        Assert.Contains("function setTradePlanLevels(", chartJs);
        Assert.Contains("setTradePlanLevels,", chartJs);
        Assert.Contains("defaultStudies", chartJs);
        Assert.DoesNotContain("get('inline-studies')", chartJs);

        var watchDeskJs = DeskScripts();
        foreach (var token in new[] { "function formatRowDayChange(", "deskDefaultChartStudies", "defaultStudies: deskDefaultChartStudies", "ATR ", "function clearChartTradePlan(", "async function syncChartTradePlan(", "function tradePlanOutdated(", "tradePlanMoveShare = 0.005, tradePlanMinimumGapMs = 30000", "/api/v1/orders/plan", "plan?.stop == null && plan?.target == null", "setTradePlanLevels(" })
        {
            Assert.Contains(token, watchDeskJs);
        }

        // 3. Risk-first bracket order ticket
        var orderPartial = WebFile("Pages/Shared/_OrderWorkflow.cshtml");
        foreach (var token in new[] { "data-order-risk-strip", "data-risk-budget", "data-risk-stop-dist", "data-risk-dollar", "data-risk-rr", "<details class=\"order-options\" data-entry-only open>" })
        {
            Assert.Contains(token, orderPartial);
        }

        var orderJs = WebFile("wwwroot/js/order-workflow.js");
        Assert.Contains("function refreshRiskStrip()", orderJs);
        Assert.Contains("lastRiskBudget", orderJs);

        // 4. Strategy Lab slide-over drawer + Provenance popover
        var lab = WebFile("Pages/Backtests.cshtml");
        foreach (var token in new[] { "lab-provenance-popover", "ⓘ Provenance", "<dialog id=\"lab-matrix-drawer\"", "Open full job report ↗" })
        {
            Assert.Contains(token, lab);
        }

        var workflowJs = LabScripts();
        foreach (var token in new[] { "const planId = shownPlanId;", "shownPlanId = matrix.planId;", "function openMatrixDrawer(", "function renderDrawerRejections(", "function renderDrawerSampleTrades(", "lab-drawer-progress", "MonthlyRunResult", "lab-matrix-inspect-btn" })
        {
            Assert.Contains(token, workflowJs);
        }

        // 5. Catalysts pages keep News and Earnings clean without out-of-scope OPRA strips
        var news = WebFile("Pages/News.cshtml");
        var earnings = WebFile("Pages/Earnings.cshtml");
        Assert.DoesNotContain("data-catalysts-opra", news);
        Assert.DoesNotContain("catalysts-opra.js", news);
        Assert.DoesNotContain("data-catalysts-opra", earnings);
        Assert.DoesNotContain("catalysts-opra.js", earnings);

        var earningsJs = WebFile("wwwroot/js/earnings.js");
        Assert.Contains("tradingflow:earnings-symbols-changed", earningsJs);

        // CSS rules for the Desk and Lab features (3-column Desk; compact scanner must NEVER hide News col 6)
        var css = CssBundle();
        foreach (var token in new[] { "minmax(480px, 36fr) minmax(430px, 42fr) minmax(240px, 22fr)", ".watch-col-trend", ".watch-chart-window", ".stock-chart-bar", ".order-risk-strip", ".lab-provenance-popover", ".lab-matrix-drawer" })
        {
            Assert.Contains(token, css);
        }
        Assert.DoesNotContain("nth-child(6)", css);
    }

    // Verifies completed-bar 1D / 5-session week / 21-session month volatility percentages and short/invalid bar null guards.
    [Fact]
    public void DailyObservationComputeVolatilityCoversOneDayWeekMonthAndShortHistoryNullGuards()
    {
        // Build 21 completed daily bars with distinct highs/lows in the 21d, 5d, and 1d windows ending on Close = 100.
        var session = new DateOnly(2026, 11, 20);
        var bars21 = Enumerable.Range(0, 21).Select(index =>
        {
            var date = session.AddDays(index - 20);
            var low = index == 2 ? 80m : index == 17 ? 92m : 98m;
            var high = index == 5 ? 115m : index == 19 ? 104m : 101m;
            if (index == 20) { low = 97.5m; high = 102.5m; }
            return new OhlcvBar("AAPL", new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "1d",
                Open: 99m, High: high, Low: low, Close: 100m, Volume: 1_000_000m);
        }).ToArray();

        var full = DailyObservationService.ComputeVolatility(bars21);
        Assert.NotNull(full);
        Assert.Equal(5.00m, full!.DailyRangePct);    // (102.5 - 97.5) / 100 * 100
        Assert.Equal(12.00m, full.WeekRangePct);     // (104 - 92) / 100 * 100 over trailing 5 bars (indices 16..20)
        Assert.Equal(35.00m, full.MonthRangePct);    // (115 - 80) / 100 * 100 over trailing 21 bars

        // Fewer than 21 bars (e.g., 10 bars): 1D and 1W populated, 1M stays null.
        var tenBars = bars21[^10..];
        var partialMonth = DailyObservationService.ComputeVolatility(tenBars);
        Assert.NotNull(partialMonth);
        Assert.Equal(5.00m, partialMonth!.DailyRangePct);
        Assert.Equal(12.00m, partialMonth.WeekRangePct);
        Assert.Null(partialMonth.MonthRangePct);

        // Fewer than 5 bars (e.g., 4 bars): only 1D populated, 1W and 1M stay null.
        var fourBars = bars21[^4..];
        var shortHistory = DailyObservationService.ComputeVolatility(fourBars);
        Assert.NotNull(shortHistory);
        Assert.Equal(5.00m, shortHistory!.DailyRangePct);
        Assert.Null(shortHistory.WeekRangePct);
        Assert.Null(shortHistory.MonthRangePct);

        // Empty history and invalid latest close fail closed to null.
        Assert.Null(DailyObservationService.ComputeVolatility([]));
        var zeroClose = bars21.ToArray();
        zeroClose[^1] = zeroClose[^1] with { Close = 0m };
        Assert.Null(DailyObservationService.ComputeVolatility(zeroClose));
    }

    // Verifies the Desk chart minimal-words polish, 30/70 split, no-Inspect compact 5-col table, zero More button,
    // zero duplicate inline MA readout, and single-line SMA20/50/200 + Today support + ATR + 1D/1W/1M Volatility strip.
    [Fact]
    public void DeskChartMinimalWordsPolishHidesVerboseDiagnosticsAndExposesCompactSmaAndTodaySupportStrip()
    {
        var chartPartial = WebFile("Pages/Shared/_StockChart.cshtml");
        var moreStart = chartPartial.IndexOf("<details class=\"stock-chart-more\">", StringComparison.Ordinal);
        var announcementIdx = chartPartial.IndexOf("data-chart-settings-announcement", StringComparison.Ordinal);
        var studiesIdx = chartPartial.IndexOf("data-chart-studies", StringComparison.Ordinal);
        var contextIdx = chartPartial.IndexOf("data-chart-context-label", StringComparison.Ordinal);
        var sourceIdx = chartPartial.IndexOf("data-chart-source", StringComparison.Ordinal);
        Assert.True(moreStart >= 0 && moreStart < studiesIdx && studiesIdx < contextIdx && contextIdx < sourceIdx && sourceIdx < announcementIdx,
            "Selected studies, context label, and source text must sit inside <details class=\"stock-chart-more\"> above the chart stage.");
        Assert.DoesNotContain("data-chart-inline-studies", chartPartial);

        var indicatorsJs = WebFile("wwwroot/js/stock-chart-indicators.js");
        Assert.Contains("const preferenceKey = 'tradingflow.stock-chart';", indicatorsJs);
        Assert.Contains("localStorage.getItem(preferenceKey) ?? localStorage.getItem(earlierPreferenceKey)", indicatorsJs);
        Assert.Contains("row.title = item.reason ||", indicatorsJs);
        Assert.DoesNotContain("[reason, item.reason]", indicatorsJs);

        var chartJs = WebFile("wwwroot/js/stock-chart.js");
        Assert.Contains("defaultInterval, defaultStudies, onZones", chartJs);
        Assert.Contains("minimumFractionDigits: 2, maximumFractionDigits: 2", chartJs);
        Assert.DoesNotContain("inline-studies", chartJs);
        var zoneKeyStart = chartJs.IndexOf("function renderZoneKey(", StringComparison.Ordinal);
        var renderZonesStart = chartJs.IndexOf("function renderZones(", StringComparison.Ordinal);
        Assert.True(zoneKeyStart >= 0 && zoneKeyStart < renderZonesStart);
        var renderZoneKeyBody = chartJs[zoneKeyStart..renderZonesStart];
        Assert.DoesNotContain("element('small'", renderZoneKeyBody);
        Assert.DoesNotContain("Inputs available ' + zone.effectiveAtUtc", renderZoneKeyBody);
        Assert.Contains("item.title =", renderZoneKeyBody);
        Assert.Contains("onZones?.(visible,", renderZoneKeyBody);

        var desk = WebFile("Pages/Desk.cshtml");
        var stripStart = desk.IndexOf("class=\"watch-chart-indicators-strip\"", StringComparison.Ordinal);
        var studyIdx = desk.IndexOf("id=\"watch-study-pills\"", StringComparison.Ordinal);
        var atrIdx = desk.IndexOf("id=\"watch-atr\"", StringComparison.Ordinal);
        var volIdx = desk.IndexOf("id=\"watch-volatility\"", StringComparison.Ordinal);
        Assert.True(stripStart >= 0 && stripStart < studyIdx && studyIdx < atrIdx && atrIdx < volIdx,
            "Desk chart strip must present the selected indicators, ATR, and Vol 1D/1W/1M on one unified line.");
        Assert.DoesNotContain("id=\"watch-today-support\"", desk);
        Assert.DoesNotContain("watch-chart-ind-more", desk);
        Assert.DoesNotContain("watch-tech-more", desk);

        var watchDeskJs = DeskScripts();
        foreach (var token in new[]
                 {
                     "const deskDefaultChartStudies = ['ema21:1d', 'sma50:1d', 'sma200:1d'];",
                     "defaultInterval: '1d'",
                     "function deskReferencePrice(",
                     "function renderStudyPills(",
                     "onStudies: handleDeskStudies",
                     "function openRowOrder(",
                     "function renderTrendCell(",
                     "function renderAtrPill(",
                     "function renderVolatilityPill(",
                     "row?.observation?.volatility"
                 })
        {
            Assert.Contains(token, watchDeskJs);
        }
        Assert.DoesNotContain("renderTodaySupportPill", watchDeskJs);

        var css = CssBundle();
        foreach (var token in new[]
                 {
                     "minmax(480px, 36fr) minmax(430px, 42fr) minmax(240px, 22fr)",
                     ".watch-table .watch-col-stock { width: 11%; }",
                     ".watch-table .watch-col-price { width: 25%; }",
                     ".watch-table .watch-col-trade { width: 23%; }",
                     ".watch-table[data-has-strategy=\"false\"] .watch-col-strategy { display: none; }",
                     ".watch-chart-window [data-chart-zone-key]",
                     ".watch-chart-indicators-strip",
                     ".watch-ind-pill",
                     ".watch-ind-pill[data-role=\"support\"]",
                     ".watch-ind-pill[data-role=\"resistance\"]"
                 })
        {
            Assert.Contains(token, css);
        }
        Assert.DoesNotContain("nth-child(6)", css);
        Assert.DoesNotContain("nth-child(10)", css);
    }

    // Verifies the unified top status/regime strip (D4/D5/G1/G2/G4/G9), 34px scanner & strategy/news rules (D1/D2/G5/G6/G14/G15),
    // chart marker grouping & overlay autoscale fix (D6), neutral resistance pills (D7), compact chart header/overlay readout (G3/G7/G8/D8), and 3-column Desk (D3).
    [Fact]
    public void DeskDenseLayoutChartScaleAndUnifiedRegimeStripHold()
    {
        var layout = WebFile("Pages/Shared/_Layout.cshtml");
        Assert.DoesNotContain("};    var systemPages =", layout);
        Assert.DoesNotContain("}        @RenderBody()", layout);
        Assert.DoesNotContain("class=\"workspace-location\"", layout);
        foreach (var token in new[]
                 {
                     "data-workspace-status", "data-workspace-runtime-chip", "workspace-freshness-popover",
                     "data-regime-pulse"
                 })
        {
            Assert.Contains(token, layout);
        }
        Assert.DoesNotContain("id=\"desk-options-stress-chip\"", layout);
        Assert.DoesNotContain("id=\"desk-preparation-chip\"", layout);

        var regimeJs = WebFile("wwwroot/js/regime-pulse.js");
        // Short chip words keep the whole strip on one line; the rule name (for example "50-day") comes from the server,
        // which reads it from the strategy configurations, and the explanation sits in the tooltip.
        Assert.Contains("\"▲ \" + rule + \": longs\"", regimeJs);
        Assert.Contains("\"▼ \" + rule + \": shorts\"", regimeJs);
        Assert.Contains("b.ruleLabel", regimeJs);
        Assert.DoesNotContain("50-day", regimeJs);
        Assert.Contains("Each strategy applies its own regime settings.", regimeJs);

        var desk = WebFile("Pages/Desk.cshtml");
        Assert.Contains("<h1 class=\"visually-hidden\">Desk</h1>", desk);
        Assert.DoesNotContain("<partial name=\"_OptionsSentimentPanel\"", desk);
        Assert.Contains("data-has-strategy=\"false\"", desk);
        Assert.DoesNotContain("Fewer columns", desk);
        Assert.DoesNotContain("watch-news-summary", DeskScripts());
        Assert.Contains("id=\"watch-focus-info\"", desk);
        Assert.Contains("data-quick-interval=\"1d\"", desk);
        Assert.Contains("id=\"watch-inspector\"", desk);
        Assert.Contains("class=\"watch-mid-tabs\"", desk);
        Assert.Contains("Why &amp; News", desk);
        Assert.Contains("class=\"watch-strategy-label\"", desk);
        // #265: No ticket dock or preview-bracket button beneath News; Buy/Sell sit compactly inside .watch-focus-head.
        Assert.DoesNotContain("id=\"watch-ticket-dock\"", desk);
        Assert.DoesNotContain("id=\"watch-preview-bracket\"", desk);
        Assert.Contains("id=\"watch-focus-trade\" hidden", desk);
        // News must sit directly inside .watch-inspector outside hidden #watch-inspector-body and never inside a closed <details>.
        Assert.DoesNotContain("watch-news-drawer\"", desk);
        var inspectorBodyIdx = desk.IndexOf("id=\"watch-inspector-body\"", StringComparison.Ordinal);
        var inspectorBodyCloseIdx = desk.IndexOf("<section class=\"watch-news\" id=\"watch-news\"", StringComparison.Ordinal);
        var inspectorEndIdx = desk.IndexOf("</aside>", inspectorBodyCloseIdx, StringComparison.Ordinal);
        Assert.True(inspectorBodyIdx >= 0 && inspectorBodyIdx < inspectorBodyCloseIdx && inspectorBodyCloseIdx < inspectorEndIdx,
            "#watch-news must sit directly inside .watch-inspector outside #watch-inspector-body at the bottom of the inspector with zero buttons below it.");
        var betweenBodyAndNews = desk[inspectorBodyIdx..inspectorBodyCloseIdx];
        Assert.Contains("</div>", betweenBodyAndNews);
        var afterNewsBeforeInspectorClose = desk[inspectorBodyCloseIdx..inspectorEndIdx];
        Assert.DoesNotContain("id=\"watch-buy\"", afterNewsBeforeInspectorClose);
        Assert.DoesNotContain("id=\"watch-sell\"", afterNewsBeforeInspectorClose);
        Assert.Contains("id=\"watch-news-drawer-count\"", desk);

        var watchDeskJs = DeskScripts();
        foreach (var token in new[]
                 {
                     "function syncTableStrategyState(", "function setActiveDeskPane(",
                     "function signalOutcome(", "'✓ Ready'", "'◐ Near'", "'✕ Gate'",
                     "resistance (above price)", "support (below price)", "compactDesk: true"
                 })
        {
            Assert.Contains(token, watchDeskJs);
        }

        var plotJs = WebFile("wwwroot/js/stock-chart-plot.js");
        Assert.Contains("text: count > 1 ? String(count) : ''", plotJs);
        Assert.Contains("paneIndex === 0 ? { autoscaleInfoProvider: () => null } : {}", plotJs);

        var chartJs = WebFile("wwwroot/js/stock-chart.js");
        foreach (var token in new[] { "compactDesk", "function applyCompactDeskLayout(", "quickIntervalHost", "onSeriesInfo" })
        {
            Assert.Contains(token, chartJs);
        }

        var css = CssBundle();
        foreach (var token in new[]
                 {
                     ".sr-only {",
                     "clip-path: inset(50%);",
                     ".workspace-authenticated .regime-pulse-strip { margin-left: var(--workspace-sidebar-width); }",
                     ".regime-pulse-chips {",
                     "display: contents;",
                     "details.workspace-freshness-popover[open]",
                     ".workspace-app .watch-desk [data-preparation-summary][data-compact=\"true\"]",
                     "minmax(480px, 36fr) minmax(430px, 42fr) minmax(240px, 22fr)",
                     "[data-has-strategy=\"false\"] .watch-col-strategy",
                     "height: 34px;",
                     ".watch-chart-window .stock-chart-stage .stock-chart-readout",
                     ".watch-mid-tabs",
                     "html body.workspace-app .watch-desk .watch-grid[data-active-pane=\"inspector\"] .watch-detail { display: none !important; }",
                     "--stock-chart-study-0:",
                     "min-height: 460px; max-height: calc(100vh - 190px)",
                     "flex: 1 1 340px; min-width: 280px; max-width: 460px;",
                     "width: 100%; max-width: none;"
                 })
        {
            Assert.Contains(token, css);
        }
        // Program.cs must honor an explicit ASPNETCORE_WEBROOT override so published hosts serve matched bin\wwwroot assets.
        var program = WebFile("Program.cs");
        Assert.Contains("Environment.GetEnvironmentVariable(\"ASPNETCORE_WEBROOT\")", program);
        Assert.Contains("static string ResolveWebRootPath(", program);
        // Header controls and info badge must stay hidden until a stock is selected.
        Assert.Contains("id=\"watch-focus-controls\" hidden", desk);
        Assert.Contains("id=\"watch-focus-info\"", desk);
        Assert.Contains("el('focus-controls').hidden=!row;", watchDeskJs);
        Assert.DoesNotContain("function rowQuoteAge(", watchDeskJs);
        Assert.DoesNotContain("function signalLabel(", watchDeskJs);
        // D7: Resistance pills must NEVER use red/rose (--color-loss / --bad-border).
        var resStart = css.IndexOf(".watch-ind-pill[data-role=\"resistance\"]", StringComparison.Ordinal);
        Assert.True(resStart >= 0);
        var resEnd = css.IndexOf('}', resStart);
        var resRule = css[resStart..resEnd];
        Assert.DoesNotContain("--color-loss", resRule);
        Assert.DoesNotContain("--bad-border", resRule);
        Assert.DoesNotContain("nth-child(6)", css);
    }

    // Verifies the active catalog cleanup, G10-G13, D9, 3-file CSS consolidation,
    // scoped button heights, repo-relative mockup links, toolbar widths, header Buy/Sell placement, no Next action column,
    // and distinct study color swatches + click-to-highlight.
    [Fact]
    public void PagesCoverCatalogPickersLabColumnsCompactNewsEarningsTooltipsHighlightsAndStylesheets()
    {
        var root = TestRepository.FindRoot();

        // 1. The retired ETFs stay out of the catalog. StrategyArtifactCatalogTests verifies the restored research-only ORB versions.
        var catalogJson = File.ReadAllText(Path.Combine(root, "configs", "strategy-catalog.json"));
        foreach (var removed in new[] { "etf-trend-10m", "etf-buy-and-hold-control", "etf-rotation-12-1" })
        {
            Assert.DoesNotContain(removed, catalogJson);
            Assert.False(File.Exists(Path.Combine(root, "configs", "backtest", "strategies", removed + ".yaml")));
        }

        // 2. G10 & G11: Strategy direction optgroups + short labels and explicit source optgroups.
        var watchDeskJs = DeskScripts();
        foreach (var token in new[]
                 {
                     "function shortStrategyName(", "['Long', []]", "['Short', []]", "['Other', []]",
                     "option.title =", "group:'Prepared'", "function syncDeskHighlightUi(", "function toggleDeskHighlight(",
                     "onHighlightChange: syncDeskHighlightUi", "Price range as a share of the close, (high − low) ÷ close"
                 })
        {
            Assert.Contains(token, watchDeskJs);
        }
        // #268: No Next action column or Inspect button in Desk table.
        var desk = WebFile("Pages/Desk.cshtml");
        Assert.DoesNotContain("Next action", desk);
        Assert.DoesNotContain("watch-action-col", desk);
        Assert.DoesNotContain("watch-row-action", watchDeskJs);

        // 3. G12: Strategy Lab single research note + 2-column Long/Short layout without repeated RESEARCH ONLY tags.
        var lab = WebFile("Pages/Backtests.cshtml");
        Assert.Contains("All listed strategies are research only.", lab);
        Assert.DoesNotContain("RESEARCH ONLY", lab);

        // 4. G13 & D9: Compact 1-row News items and /Earnings clean 1-line empty state.
        var newsPartial = WebFile("Pages/Shared/_NewsEvidence.cshtml");
        Assert.Contains("news-compact-row", newsPartial);
        Assert.Contains("news-sentiment-chip", newsPartial);
        Assert.Contains("class=\"sr-only\">Provider symbols:", newsPartial);
        var earnings = WebFile("Pages/Earnings.cshtml");
        Assert.Contains("data-empty=\"true\"", earnings);
        Assert.Contains("earnings-empty-line", earnings);
        var earningsJs = WebFile("wwwroot/js/earnings.js");
        Assert.Contains("feed.dataset.empty =", earningsJs);
        Assert.Contains("Next scheduled reporting day:", earningsJs);

        // 5. #266 & #267: Distinct study color swatches, interactive click-to-highlight, and instant [data-tooltip] on pills.
        foreach (var key in new[] { "id=\"watch-study-pills\"", "data-tooltip=\"Price range, not volatility" })
        {
            Assert.Contains(key, desk);
        }
        var plotJs = WebFile("wwwroot/js/stock-chart-plot.js");
        foreach (var token in new[] { "function matchesHighlightedStudy(", "function setHighlightedOverlay(", "lastValueVisible: isMatch", "0.28", ".48" })
        {
            Assert.Contains(token, plotJs);
        }
        var chartJs = WebFile("wwwroot/js/stock-chart.js");
        foreach (var token in new[] { "function renderStudyLegend(", "function setHighlightedOverlay(", "stock-chart-study-chip", "onHighlightChange" })
        {
            Assert.Contains(token, chartJs);
        }

        // 6. 3-file CSS consolidation, scoped 40px height, and repo-relative mockup links.
        Assert.False(File.Exists(Path.Combine(root, "src", "TradingFlow.Web", "wwwroot", "css", "ui2-foundation.css")));
        var tokensCss = WebFile("wwwroot/css/tokens.css");
        var componentsCss = WebFile("wwwroot/css/components.css");
        var workspacesCss = WebFile("wwwroot/css/workspaces.css");
        Assert.Contains(".btn:not(.btn-sm), .btn-md, select.input, input.input { min-height: 40px; }", tokensCss);
        Assert.Contains("--stock-chart-study-0: #3b82f6;", tokensCss);
        Assert.Contains("--stock-chart-study-1: #f59e0b;", tokensCss);
        Assert.Contains("--stock-chart-study-2: #a855f7;", tokensCss);
        Assert.Contains("select optgroup {", componentsCss);
        Assert.Contains("[data-tooltip]:not([data-tooltip=\"\"]):hover::after", componentsCss);
        Assert.Contains(".news-entry.news-compact-row", componentsCss);
        Assert.Contains(".lab-page .lab-strategy-list > .lab-strategy-option[data-direction=\"long\"]", workspacesCss);
        Assert.Contains(".lab-page .lab-strategy-list > .lab-strategy-option[data-direction=\"short\"]", workspacesCss);
        Assert.Contains(".earnings-page .earnings-timeline[data-empty=\"true\"]", workspacesCss);
        Assert.Contains("width: 190px; max-width: 210px;", workspacesCss);
        Assert.Contains("width: 155px; max-width: 175px;", workspacesCss);
        Assert.Contains("flex: 1 1 340px; min-width: 280px; max-width: 460px;", workspacesCss);
        Assert.Contains("flex: 1 1 auto; width: auto; max-width: none; min-width: 0;", workspacesCss);
        Assert.DoesNotContain("nth-child(6)", tokensCss + componentsCss + workspacesCss);

        var planDoc = File.ReadAllText(Path.Combine(root, "docs", "design-review", "2026-11-20", "ui-redesign-v2-plan.md"));
        Assert.DoesNotContain("No UI source files have been modified yet", planDoc);
        Assert.DoesNotContain("C:/Users/", planDoc);
        foreach (var img in new[]
                 {
                     "ui_mockup_1_desk_workspace_v3_1795179211829.jpg",
                     "ui_mockup_2_strategy_lab_v3_1795179220754.jpg",
                     "ui_mockup_3_catalysts_options_hub_v2_1795179177276.jpg",
                     "ui_mockup_4_accessibility_command_mobile_v2_1795179187896.jpg"
                 })
        {
            Assert.Contains($"({img})", planDoc);
            Assert.True(File.Exists(Path.Combine(root, "docs", "design-review", "2026-11-20", img)));
        }
    }

    // Verifies lean production navigation, stripped out-of-scope panels, merged /Orders#TradingPositions KPIs/exit dialog,
    // deleted dead pages/partials/JS bundles, and preservation of TradingView Lightweight Charts 5.0.9.
    [Fact]
    public void SimplifiedWorkspaceKeepsLeanNavigationMergedOrdersPositionsAndCleanKeptPages()
    {
        var root = TestRepository.FindRoot();
        var webRoot = Path.Combine(root, "src", "TradingFlow.Web");

        // 1. Removed Razor pages, partials, charting helpers, and dead JS bundles must not exist.
        var removedFiles = new[]
        {
            "Pages/Preparation.cshtml", "Pages/ResearchLedger.cshtml", "Pages/ResearchLedger.cshtml.cs",
            "Pages/OptimizationJob.cshtml", "Pages/OptimizationJob.cshtml.cs", "Pages/CandidateAudit.cshtml",
            "Pages/Job.cshtml", "Pages/Job.cshtml.cs", "Pages/Warmup.cshtml", "Pages/Warmup.cshtml.cs",
            "Pages/Users.cshtml", "Pages/Users.cshtml.cs", "Pages/RunningTrades.cshtml", "Pages/RunningTrades.cshtml.cs",
            "Pages/_JobsTable.cshtml", "Pages/Shared/_CandidateWorkflow.cshtml", "Pages/Shared/_PreparationSummary.cshtml",
            "Pages/Shared/_PreparationWorkspace.cshtml", "Pages/Shared/_PrivatePaperChart.cshtml",
            "Pages/Shared/_ResearchScreensPanel.cshtml", "ChartAcceptanceEndpoints.cs", "PrivatePaperChartEndpoints.cs",
            "DeskOptionsEndpoints.cs", "ResearchScreenEndpoints.cs",
            "wwwroot/js/candidate-workflow.js", "wwwroot/js/desk-presets.js", "wwwroot/js/preparation.js",
            "wwwroot/js/preparation-summary.js", "wwwroot/js/desk-options.js", "wwwroot/js/catalysts-opra.js",
            "wwwroot/js/research-screens.js", "wwwroot/js/stock-chart-private.js", "wwwroot/js/chart-acceptance.js",
            "wwwroot/js/warmup-form.js", "wwwroot/js/running-trades.js"
        };
        foreach (var relative in removedFiles)
        {
            Assert.False(File.Exists(Path.Combine(webRoot, relative)), $"Expected removed file to be absent: {relative}");
        }
        Assert.False(File.Exists(Path.Combine(root, "src", "TradingFlow.Engine", "Indicators", "ChartSupportResistance.cs")));
        Assert.True(File.Exists(Path.Combine(webRoot, "wwwroot", "lib", "lightweight-charts-5.0.9", "lightweight-charts.standalone.production.js")));

        // 2. Lean layout & command palette navigation.
        var layout = WebFile("Pages/Shared/_Layout.cshtml");
        foreach (var keptRoute in new[] { "/Desk", "/Wishlists", "/Chart", "/Orders", "/Paper", "/PaperJob", "/Audit", "/OrderTicket", "/Backtests", "/Earnings", "/News", "/Operations", "/AccountLossReview" })
        {
            Assert.Contains(keptRoute, layout);
        }
        foreach (var removedRoute in new[] { "/Preparation", "/ResearchLedger", "/CandidateAudit", "/Warmup", "/Users", "/RunningTrades", "desk-presets.js", "desk-options-stress-chip", "desk-preparation-chip" })
        {
            Assert.DoesNotContain(removedRoute, layout);
        }
        var palette = WebFile("wwwroot/js/command-palette.js");
        Assert.Contains("/Orders#TradingPositions", palette);
        foreach (var removedRoute in new[] { "/RunningTrades", "/ResearchLedger", "/Preparation", "/Warmup" })
        {
            Assert.DoesNotContain(removedRoute, palette);
        }

        // 3. /Orders merges RunningTrades 5 risk KPIs, source filter chips, strategy/reference columns, and ExitReviewDialog.
        var orders = WebFile("Pages/Orders.cshtml");
        foreach (var token in new[]
                 {
                     "id=\"TradingPositions\"", "data-positions-summary", "data-total-pl", "data-trade-count",
                     "data-gross-exposure", "data-unprotected-count", "data-slots-used", "class=\"tab-strip positions-sources\"",
                     "data-trade-source", "data-trade-strategy", "data-trade-reference", "id=\"ExitReviewDialog\"",
                     "asp-page-handler=\"ClosePosition\"", "data-review-exit"
                 })
        {
            Assert.Contains(token, orders);
        }
        Assert.DoesNotContain("_PrivatePaperChart", orders);
        Assert.DoesNotContain("stock-chart-private.js", orders);

        var positionsJs = WebFile("wwwroot/js/trading-positions.js");
        foreach (var token in new[] { "/api/v1/running-trades?source=", "ExitReviewDialog", "function openExitReview(", "function updateRiskSummary(", "data-review-exit" })
        {
            Assert.Contains(token, positionsJs);
        }

        // 4. Out-of-scope panels stripped from kept pages.
        Assert.DoesNotContain("Predictor score", WebFile("Pages/Wishlists.cshtml"));
        var backtests = WebFile("Pages/Backtests.cshtml");
        Assert.DoesNotContain("_ResearchScreensPanel", backtests);
        Assert.DoesNotContain("Research snapshots", backtests);
        Assert.DoesNotContain("research-screens.js", backtests);
        Assert.DoesNotContain("OptimizationJobs", WebFile("Pages/Backtests.cshtml.cs"));

        var paper = WebFile("Pages/Paper.cshtml");
        Assert.DoesNotContain("paper-experiments-title", paper);
        Assert.DoesNotContain("ExperimentOverrideDetails", paper);
        Assert.DoesNotContain("OnGetConfigDetails", WebFile("Pages/Paper.cshtml.cs"));

        var paperJob = WebFile("Pages/PaperJob.cshtml");
        Assert.DoesNotContain("_PrivatePaperChart", paperJob);
        Assert.DoesNotContain("profilerTitle", paperJob);
        Assert.DoesNotContain("stock-chart-private.js", paperJob);

        var audit = WebFile("Pages/Audit.cshtml");
        Assert.DoesNotContain("Realised equity overlay", audit);
        Assert.DoesNotContain("audit-equity-chart", audit);

        var operations = WebFile("Pages/Operations.cshtml");
        Assert.DoesNotContain("data-chart-acceptance", operations);
        Assert.DoesNotContain("chart-acceptance.js", operations);
        Assert.DoesNotContain("asp-page=\"/Warmup\"", operations);
    }

    // Verifies that every preserved TradingFlow.Mobile API endpoint remains mapped in the Web host source.
    [Fact]
    public void PreservedMobileApiEndpointsRemainMapped()
    {
        var apiV1 = WebFile("TradingApiV1Endpoints.cs");
        var program = WebFile("Program.cs");
        var auth = WebFile("AuthApiEndpoints.cs");
        var backtestPlans = WebFile("BacktestPlanEndpoints.cs");
        var orders = WebFile("OrderWorkflowEndpoints.cs");
        var warmupQueue = WebFile("WarmupQueueEndpoints.cs");
        var preparation = WebFile("PreparationEndpoints.cs");
        var candidates = WebFile("CandidateWorkflowEndpoints.cs");
        var operationalStreams = WebFile("OperationalStreamEndpoints.cs");

        foreach (var route in new[]
                 {
                     "/news/company-assessments", "/warmup/watchlist", "/warmup/run-now", "/warmup/runs",
                     "/running-trades", "/automation/sessions", "/automation/entry", "/notifications",
                     "/news/latest", "/news/refresh", "/news/feed",
                     "/wishlists/{wishlistId:guid}/desk", "/symbols/{ticker}/intelligence",
                     "/backtests/jobs", "/orders", "/catalog"
                 })
        {
            Assert.Contains(route, apiV1);
        }
        Assert.Contains("MapOperationalStreamEndpoints()", program);
        Assert.Contains("/api/v1/wishlists/{wishlistId:guid}/quotes/stream", operationalStreams);
        Assert.Contains("/api/v1/wishlists/{wishlistId:guid}/activity/stream", operationalStreams);
        Assert.Contains("/health", operationalStreams);
        Assert.Contains("/api/operations/reconciliations/{reconciliationId:guid}/ack", operationalStreams);
        Assert.Contains("/login", auth);
        Assert.Contains("/me", auth);
        Assert.Contains("/logout", auth);
        Assert.Contains("/backtests/plans", backtestPlans);
        Assert.Contains("/orders/journal", orders);
        Assert.Contains("/warmup/jobs", warmupQueue);
        Assert.Contains("/preparation", preparation);
        Assert.Contains("/candidate-runs", candidates);

        // Dead Web-only endpoints removed from Program.cs and TradingApiV1Endpoints.cs.
        Assert.DoesNotContain("/api/profiler/alpaca", program);
        Assert.DoesNotContain("/api/finviz-screen-capture/status", program);
        Assert.DoesNotContain("/api/v1/desk/activity/stream", program);
        Assert.DoesNotContain("MapChartAcceptance", program);
        Assert.DoesNotContain("MapPrivatePaperChart", program);
        Assert.DoesNotContain("MapDeskOptionsEndpoints", apiV1);
        Assert.DoesNotContain("MapResearchScreenEndpoints", apiV1);
        Assert.DoesNotContain("\"/pulse\"", apiV1);
        Assert.DoesNotContain("/events/batch", WebFile("CandidateStreamEndpoints.cs"));
    }

    // Boots an isolated Razor Pages router against the compiled TradingFlow.Web assembly to verify removed pages return 404 (not 500).
    [Fact]
    public async Task RemovedRazorRoutesReturnNotFound()
    {
        var webRoot = Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development",
            ContentRootPath = webRoot
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddRazorPages()
            .AddApplicationPart(typeof(OrdersModel).Assembly);

        await using var app = builder.Build();
        app.UseRouting();
        app.MapRazorPages();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var removedRazorRoutes = new[]
            {
                "/Preparation",
                "/ResearchLedger",
                "/OptimizationJob/" + Guid.NewGuid(),
                "/CandidateAudit",
                "/Job/" + Guid.NewGuid(),
                "/Warmup",
                "/Users",
                "/RunningTrades"
            };
            foreach (var route in removedRazorRoutes)
            {
                using var response = await client.GetAsync(route);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // Boots a real API-mapped host using the production endpoint builders to prove removed /api/* routes 404 while preserved Mobile/core endpoints match routing.
    [Fact]
    public async Task MappedApiHostReturnsNotFoundForRemovedEndpointsAndMatchesPreservedMobileRoutes()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication("probe")
            .AddScheme<AuthenticationSchemeOptions, UnauthenticatedProbeAuth>("probe", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery();
        builder.Services.AddSignalR();
        builder.Host.UseServiceProviderFactory(new RouteProbeServiceProviderFactory());

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapTradingFlowAuthApi();
        app.MapTradingFlowApiV1();
        app.MapResearchEvidenceEndpoints();
        app.MapDeskEndpoints();
        app.MapChartEndpoints();
        app.MapAccountLossReviewEndpoints();
        app.MapTradingFlowEarningsApi();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var removedApiRoutes = new[]
            {
                "/api/profiler/alpaca",
                "/api/finviz-screen-capture/status",
                "/api/v1/desk/options-sentiment",
                "/api/v1/catalysts/options-adr",
                "/api/operations/chart-acceptance",
                "/api/v1/pulse",
                "/api/v1/desk/activity/stream"
            };
            foreach (var route in removedApiRoutes)
            {
                using var response = await client.GetAsync(route);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            // Preserved /api/v1 endpoints require auth, so matching routing returns 401 (never 404).
            var preservedApiRoutes = new[]
            {
                "/api/v1/orders",
                "/api/v1/running-trades",
                "/api/v1/news/company-assessments",
                "/api/v1/backtests/research-screens/options"
            };
            foreach (var route in preservedApiRoutes)
            {
                using var response = await client.GetAsync(route);
                Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // Verifies OrdersModel preserves partial broker holdings on SSR, strips ?ticker= on position close redirects, reports close failures, and enforces TradingMutationsPaused.
    [Fact]
    public async Task OrdersModelClosePositionStripsTickerAndPreservesPartialBrokerHoldings()
    {
        var repoRoot = TestRepository.FindRoot();
        var tempRoot = Path.Combine(Path.GetTempPath(), "trading-flow-orders-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var dbConnection = new SqliteConnection("Data Source=:memory:");
            await dbConnection.OpenAsync();
            var dbOptions = new DbContextOptionsBuilder<TradingFlowDbContext>().UseSqlite(dbConnection).Options;
            await using (var db = new TradingFlowDbContext(dbOptions)) await db.Database.EnsureCreatedAsync();

            var dbFactory = new InlineContextFactory(dbOptions);
            var configuration = new ConfigurationBuilder().Build();
            var credentials = new AlpacaCredentialProvider(configuration);
            var yaml = new SimpleYamlReader();
            var paths = new ProjectPaths(repoRoot, tempRoot, Path.Combine(tempRoot, "cache"));
            var strategyCatalog = new StrategyArtifactCatalog(
                repoRoot,
                Path.Combine(repoRoot, "configs", "strategy-catalog.json"),
                yaml);
            var experiments = new StrategyExperimentArtifactStore(
                Path.Combine(tempRoot, "experiments"),
                strategyCatalog,
                yaml,
                AtomicFileArtifactWriter.Instance);
            var catalog = new ConfigCatalogService(paths, yaml, strategyCatalog, experiments, new StrategyAuthorizationTestRegistry());
            var environments = new TradingEnvironmentService();

            var orderActivity = new Mock<IOrderActivityQuery>();
            orderActivity.Setup(x => x.ListRecentAsync(It.IsAny<OrderState?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<OrderActivitySnapshot>());

            var wishlists = new Mock<IWishlistRepository>();
            wishlists.Setup(x => x.ListAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<Wishlist>());
            using var memoryCache = new MemoryCache(new MemoryCacheOptions());
            var sources = new DeskSources(
                dbFactory,
                wishlists.Object,
                new ScreenerPresetService(dbFactory, TimeProvider.System),
                Mock.Of<IScreenerSnapshotSource>(),
                memoryCache);

            var readAt = Now;
            var partialAccount = new DeskAccount(
                Available: true,
                Detail: "Paper account read with one partial holding.",
                ReadAtUtc: readAt,
                Holdings:
                [
                    new DeskHolding("AAPL", 10m, 150m, 1500m, 1550m, 50m),
                    new DeskHolding("MSFT", 5m, 300m, null, null, null)
                ]);
            var accountReader = new Mock<IDeskAccountReader>();
            accountReader.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(partialAccount);

            var synchronization = new Mock<IOrderSynchronizationCoordinator>();
            synchronization.Setup(x => x.GetHealth())
                .Returns(new OrderSynchronizationHealth(true, readAt, readAt, new Dictionary<string, int>()));
            var reconciliation = new Mock<IAccountReconciliationService>();
            reconciliation.Setup(x => x.GetHealth())
                .Returns(new AccountReconciliationHealth(true, readAt, "healthy", null, 0));
            var admission = new Mock<IEntryAdmissionControl>();
            admission.Setup(x => x.GetSnapshot())
                .Returns(new EntryAdmissionSnapshot(true, []));
            using var predictorHttp = new HttpClient();
            using var operationalStatus = new OperationalStatusService(
                credentials,
                Mock.Of<IRawArchiveWriter>(),
                synchronization.Object,
                reconciliation.Object,
                admission.Object,
                new MarketPredictorHttpClient(
                    predictorHttp,
                    new MarketPredictorOptions(null, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5)),
                    TimeProvider.System,
                    NullLogger<MarketPredictorHttpClient>.Instance),
                environments,
                TimeProvider.System,
                NullLogger<OperationalStatusService>.Instance);

            var paperJobs = new PaperJobService(
                yaml,
                Mock.Of<IServiceScopeFactory>(),
                credentials,
                paths,
                configCatalog: catalog,
                durableJobs: Mock.Of<IDurableJobRepository>());
            var automation = new MobileAutomationService(
                yaml,
                new PaperRuntimeFactory(credentials, paths, rawArchiveWriter: Mock.Of<IRawArchiveWriter>()),
                paths,
                new MobileAutomationSessionStore(paths, AtomicFileArtifactWriter.Instance),
                catalog);

            var protectionReader = new Mock<IPositionProtectionReader>();
            protectionReader.Setup(x => x.GetAsync(It.IsAny<IReadOnlyList<DeskHolding>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, PositionProtection>(StringComparer.OrdinalIgnoreCase)
                {
                    ["AAPL"] = new PositionProtection("AAPL", true, true, "Broker stop active"),
                    ["MSFT"] = new PositionProtection("MSFT", false, true, "No broker stop")
                });

            var limitStore = new Mock<IOperationalTradingLimitStore>();
            limitStore.Setup(x => x.GetAsync("paper", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OperationalTradingLimits("paper", 5, 10, 1, readAt));
            var limits = new TradingLimitsService(limitStore.Object, TimeProvider.System);

            OrdersModel CreateModel(RuntimeHostedServiceOptions runtime)
            {
                return new OrdersModel(
                    orderActivity.Object,
                    Mock.Of<IOrderWorkflowService>(),
                    Mock.Of<IOrderIntentRepository>(),
                    environments,
                    sources,
                    accountReader.Object,
                    operationalStatus,
                    catalog,
                    paperJobs,
                    automation,
                    protectionReader.Object,
                    limits,
                    runtime)
                {
                    PageContext = new PageContext { HttpContext = new DefaultHttpContext() },
                    TempData = new TempDataDictionary(new DefaultHttpContext(), Mock.Of<ITempDataProvider>())
                };
            }

            // 1. SSR preserves both broker holdings even when DeskAccountSummary.Summarize returns null.
            var activeModel = CreateModel(new RuntimeHostedServiceOptions(Enabled: true, EnableEarningsMonitor: false));
            await activeModel.OnGetAsync(CancellationToken.None);

            Assert.True(activeModel.Account.Available);
            Assert.False(activeModel.PortfolioAvailable);
            Assert.True(activeModel.PositionAccountAvailable);
            Assert.Equal(2, activeModel.PositionTrades.Count);
            Assert.Contains(activeModel.PositionTrades, trade => trade.Ticker == "AAPL");
            Assert.Contains(activeModel.PositionTrades, trade => trade.Ticker == "MSFT");

            // 2. Closing a position strips ?ticker= from the redirect and surfaces failure when close returns false.
            activeModel.Ticker = "NVDA";
            var closeResult = await activeModel.OnPostClosePositionAsync(
                closeKind: "paper_job",
                jobId: Guid.NewGuid(),
                sessionId: null,
                exitTicker: "AAPL",
                CancellationToken.None);

            var redirect = Assert.IsType<RedirectToPageResult>(closeResult);
            Assert.Equal("/Orders", redirect.PageName);
            Assert.Equal("TradingPositions", redirect.Fragment);
            Assert.False(redirect.RouteValues?.ContainsKey("ticker") ?? false);
            Assert.Contains("Could not close AAPL", activeModel.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal(activeModel.ErrorMessage, activeModel.TempData["Orders.ErrorMessage"]);

            // 3. Paused host rejects close requests server-side without redirecting.
            var pausedModel = CreateModel(new RuntimeHostedServiceOptions(Enabled: false, EnableEarningsMonitor: false, MutationPause: true));
            var pausedResult = await pausedModel.OnPostClosePositionAsync(
                closeKind: "paper_job",
                jobId: Guid.NewGuid(),
                sessionId: null,
                exitTicker: "AAPL",
                CancellationToken.None);

            Assert.IsType<PageResult>(pausedResult);
            Assert.Contains("Trading is paused", pausedModel.ErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    // Minimal authentication handler returning NoResult so Authorize endpoints challenge with 401 while unmatched routes return 404.
    private sealed class UnauthenticatedProbeAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    // Supplies a custom IServiceProviderIsService so Minimal API route compilation recognizes DI service parameters without executing handlers.
    private sealed class RouteProbeServiceProviderFactory : IServiceProviderFactory<IServiceCollection>
    {
        public IServiceCollection CreateBuilder(IServiceCollection services) => services;
        public IServiceProvider CreateServiceProvider(IServiceCollection containerBuilder) =>
            new RouteProbeServiceProvider(containerBuilder.BuildServiceProvider());
    }

    private sealed class RouteProbeServiceProvider(ServiceProvider inner) : IServiceProvider, IDisposable, IAsyncDisposable
    {
        private readonly RouteProbeServiceProviderIsService probe = new();
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProviderIsService) ? probe : inner.GetService(serviceType);
        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // Tells Minimal API endpoint compilation which handler parameters are DI services so the real route builders map without executing handlers.
    private sealed class RouteProbeServiceProviderIsService : IServiceProviderIsService
    {
        public bool IsService(Type serviceType)
        {
            if (serviceType.IsPrimitive || serviceType.IsEnum || serviceType == typeof(string) ||
                serviceType == typeof(Guid) || serviceType == typeof(decimal) ||
                serviceType == typeof(DateTimeOffset) || serviceType == typeof(DateOnly) ||
                Nullable.GetUnderlyingType(serviceType) is not null)
            {
                return false;
            }
            if (serviceType.IsInterface) return true;
            var ns = serviceType.Namespace ?? String.Empty;
            if (ns.StartsWith("TradingFlow.Contracts", StringComparison.Ordinal)) return false;
            if (serviceType.Name.EndsWith("Request", StringComparison.Ordinal) ||
                serviceType.DeclaringType?.Name.EndsWith("Endpoints", StringComparison.Ordinal) == true)
            {
                return false;
            }
            return true;
        }
    }

    // Creates a minimal queued PersistedJob row for testing SQLite plan-scoped filtering.
    private static PersistedJob BuildPersistedJob(Guid id, string jobType, DateTimeOffset createdAt, string requestJson) => new()
    {
        Id = id,
        JobType = jobType,
        RunName = $"job-{id:N}",
        ConfigPath = "config.yaml",
        RequestJson = requestJson,
        SnapshotJson = "{}",
        Status = "queued",
        CreatedAt = createdAt,
        CreatedAtUtcTicks = createdAt.UtcTicks
    };

    // Reads a source file from src/TradingFlow.Web relative to the active worktree root.
    [Fact]
    public async Task DeskSources_HideBuiltInFinvizPresetsByDefault_KeepSavedScreens_AndLeadWithMarketPredictorCohorts()
    {
        await using var db = new CandidateWorkflowTestDatabase(); await db.InitializeAsync();
        var presets = new ScreenerPresetService(db, TimeProvider.System);
        var saved = await presets.SaveAsync("Mean revision snapback", ScreenerScope.Swing, "cap_midover,ta_rsi_os30", default);
        var fake = new FakeMarketPredictor();
        fake.Shortlists["sp500"] = ["NVDA", "AAPL"];
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var screener = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        DeskSources Sources(DeskOptions? options) => new(db, new TradingFlow.Data.Wishlists.SqliteWishlistRepository(db), presets,
            screener.Object, cache, marketPredictor: fake.CreateClient(), options: options);

        var catalog = await Sources(null).CatalogAsync(default);
        Assert.Equal(["mp:sp500", "mp:midcap_liquid", "mp:catalyst_earnings", "all"], catalog.Take(4).Select(source => source.Key));
        Assert.All(catalog.Take(3), source => Assert.Equal("Market Predictor", source.Group));
        Assert.Contains(catalog, source => source.Key == "saved:" + saved.Id && source.Group == "Saved screens");
        Assert.DoesNotContain(catalog, source => source.Key.StartsWith("signal:", StringComparison.Ordinal) || source.Key.StartsWith("swing:", StringComparison.Ordinal));
        var enabled = await Sources(new DeskOptions(ShowBuiltInFinvizSignals: true)).CatalogAsync(default);
        Assert.Contains(enabled, source => source.Key == "swing:trend");
        Assert.Equal(TradingFlow.Finviz.FinvizSignalCatalog.All.Count, enabled.Count(source => source.Key.StartsWith("signal:", StringComparison.Ordinal)));

        var shortlist = await Sources(null).ResolveAsync("mp:sp500", default);
        Assert.Null(shortlist.Error);
        Assert.Equal(["NVDA", "AAPL"], shortlist.Members.Select(member => member.Symbol));
        Assert.Contains("decision 2026-12-09", shortlist.Source.Description);
        Assert.Contains("not an order signal", shortlist.Source.Description);
        Assert.StartsWith("#1 · BUY · weight 10%", shortlist.Members[0].Name);
        fake.Failures["latest-shadow?cohort=midcap_liquid"] = HttpStatusCode.ServiceUnavailable;
        var failed = await Sources(null).ResolveAsync("mp:midcap_liquid", default);
        Assert.Empty(failed.Members);
        Assert.Contains("HTTP 503", failed.Error);
        screener.VerifyNoOtherCalls();
    }

    [Fact]
    public void GuardrailBadges_ShowActionLandminesDtcAndAtr_AndSayNaInsteadOfZero()
    {
        var crowded = Item("MSFT", action: "VETO_HIGH_DTC", dtc: 12.4m, dtcVeto: true, overnight: true, catalyst: "NEGATIVE_VETO", atr: 0.0213m);
        var badges = MarketPredictorGuardrails.Badges(crowded);
        Assert.Equal(["VETO_HIGH_DTC", "AVOID_OVERNIGHT_BINARY", "VETO_NEGATIVE_CATALYST", "DTC", "ATR_PCT"], badges.Select(badge => badge.Code));
        Assert.Equal("DTC 12.4d", badges.Single(badge => badge.Code == "DTC").Label);
        Assert.Equal("warn", badges.Single(badge => badge.Code == "DTC").Tone);
        Assert.Equal("ATR 2.1%", badges.Single(badge => badge.Code == "ATR_PCT").Label);
        Assert.All(badges.Take(3), badge => Assert.Equal("bad", badge.Tone));

        var unknown = MarketPredictorGuardrails.Badges(Item("NVDA", action: "BUY", dtc: null, dtcVeto: null, overnight: null, catalyst: null, atr: null));
        Assert.Equal(["BUY", "DTC", "ATR_PCT"], unknown.Select(badge => badge.Code));
        Assert.Equal("DTC n/a", unknown[1].Label);
        Assert.Equal("ATR% n/a", unknown[2].Label);
        Assert.Equal(["finra_days_to_cover", "overnight_earnings_binary", "catalyst_news_signal", "atr_14_pct"],
            MarketPredictorGuardrails.MissingFields(Item("NVDA", "BUY", null, null, null, null, null)).Where(field => field != "ref_close_usd" && field != "macro_2of3_stress"));
        Assert.Empty(MarketPredictorGuardrails.LongVetoes(Item("NVDA", "BUY", null, null, null, null, null)));

        var stress = MarketPredictorGuardrails.Posture(new CohortMacroRegime("2026-12-09", true, false, true, null), null, "2026-12-09", isLive: true);
        Assert.Equal(("Macro 2-of-3: STRESS", "bad"), (stress.Label, stress.Tone));
        Assert.Equal("Macro 2-of-3: unavailable", MarketPredictorGuardrails.Posture(new CohortMacroRegime("2026-12-09", null, null, false, "inputs missing"), null, null, true).Label);
        Assert.Equal("Macro 2-of-3: no live snapshot", MarketPredictorGuardrails.Posture(null, false, "2019-07-09", isLive: false).Label);
    }

    [Theory]
    [InlineData(106, "outside", "above the chase bound")]
    [InlineData(94, "outside", "below the unfavourable-gap bound")]
    [InlineData(101, "inside", "inside")]
    public void TicketGapGuard_ComparesLiveMidWithReferenceCloseBounds(double mid, string status, string message)
    {
        var gap = MarketPredictorGuardrails.EvaluateGap((decimal)mid, 100m, -0.05m, 0.04m);
        Assert.Equal(status, gap.Status);
        Assert.Contains(message, gap.Message);
        Assert.Equal((decimal)mid / 100m - 1m, gap.GapPct);
        Assert.Equal("unavailable", MarketPredictorGuardrails.EvaluateGap((decimal)mid, null, -0.05m, 0.04m).Status);
        Assert.Equal("unavailable", MarketPredictorGuardrails.EvaluateGap(null, 100m, -0.05m, 0.04m).Status);
    }

    [Fact]
    public async Task TicketGuardrail_WarnsOnGapAndLongLandmines_AndNeverClaimsClearWithoutEvidence()
    {
        var fake = new FakeMarketPredictor();
        fake.Cohorts["sp500"] = new()
        {
            ["AAPL"] = new(Action: "AVOID_OVERNIGHT_BINARY", OvernightBinary: true, EarningsDate: "2026-12-10"),
            ["CLEAN"] = new(Action: "BUY", DaysToCover: 2.0m, DtcVeto: false, OvernightBinary: false, CatalystState: "NEUTRAL", RefClose: 100m),
            ["NODTC"] = new(Action: "BUY", DaysToCover: null, DtcVeto: null, OvernightBinary: false, CatalystState: "NEUTRAL", RefClose: 100m)
        };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new MarketPredictorGuardrailService(fake.CreateClient(), cache, NullLogger<MarketPredictorGuardrailService>.Instance);

        var warning = await service.EvaluateTicketAsync("AAPL", 105m, null, default);
        Assert.Equal("warning", warning.Status);
        Assert.Equal("outside", warning.Gap!.Status);
        Assert.Contains(warning.Warnings, text => text.StartsWith("Gap guard:", StringComparison.Ordinal));
        Assert.Contains(warning.Warnings, text => text.StartsWith("AVOID_OVERNIGHT_BINARY:", StringComparison.Ordinal) && text.Contains("2026-12-10"));
        Assert.Contains("Ticket prices and the server review are unchanged", warning.Summary);

        var clear = await service.EvaluateTicketAsync("CLEAN", 101m, null, default);
        Assert.Equal("clear", clear.Status);
        Assert.Empty(clear.Warnings);

        var noQuote = await service.EvaluateTicketAsync("CLEAN", null, null, default);
        Assert.Equal("unavailable", noQuote.Status);
        Assert.Contains("No live midpoint", noQuote.Summary);

        var missingDtc = await service.EvaluateTicketAsync("NODTC", 101m, null, default);
        Assert.Equal("unavailable", missingDtc.Status);
        Assert.Contains("finra_days_to_cover", missingDtc.Summary);

        var absent = await service.EvaluateTicketAsync("ZZZZ", 50m, null, default);
        Assert.Equal("unavailable", absent.Status);
        Assert.Empty(absent.Warnings);
        Assert.Contains("No gap or landmine check was made", absent.Summary);

        using var otherCache = new MemoryCache(new MemoryCacheOptions());
        var unconfigured = new MarketPredictorGuardrailService(new MarketPredictorHttpClient(new HttpClient(),
            new MarketPredictorOptions(null, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)), TimeProvider.System,
            NullLogger<MarketPredictorHttpClient>.Instance), otherCache, NullLogger<MarketPredictorGuardrailService>.Instance);
        Assert.Equal("not_configured", (await unconfigured.EvaluateTicketAsync("AAPL", 100m, null, default)).Status);
    }

    [Fact]
    public void DeskAndTicket_RenderServerWrittenGuardrailsWithoutClientRules()
    {
        Assert.Contains("id=\"watch-macro-posture\"", WebFile("Pages/Desk.cshtml"));
        var desk = DeskScripts();
        foreach (var token in new[] { "function renderGuardrailBadges(", "row.guardrail?.badges", "renderMacroPosture(snapshot.macroPosture)", "chip.title=badge.detail", "sourceKey.startsWith('mp:')" })
            Assert.Contains(token, desk);
        Assert.DoesNotContain("finraDaysToCover>", desk);
        Assert.Contains("data-order-guardrail", WebFile("Pages/OrderTicket.cshtml"));
        var ticket = WebFile("wwwroot/js/order-workflow.js");
        Assert.Contains("orders/guardrail?symbol=", ticket);
        Assert.Contains("function clearGuardrail()", ticket);
        Assert.DoesNotContain("refClose", ticket);
        Assert.Contains(".watch-guardrail-badge[data-tone=\"bad\"]", WebFile("wwwroot/css/watch-desk.css"));
        var baseCss = WebFile("wwwroot/css/base.css");
        Assert.Contains(".status-banner[data-tone=\"warning\"]", baseCss);
        Assert.Contains(".status-banner[data-tone=\"unavailable\"]", baseCss);
    }

    private static CohortMonitorItem Item(string ticker, string action, decimal? dtc, bool? dtcVeto, bool? overnight, string? catalyst, decimal? atr) =>
        CohortMonitorItem.Missing(ticker, false, "monitored", "fixture") with
        {
            CombinedSignalAction = action, FinraDaysToCover = dtc, FinraDtcVeto = dtcVeto, OvernightEarningsBinary = overnight,
            CatalystNewsSignal = catalyst is null ? null : new CohortCatalystSignal(catalyst, null, null, null, null, false, []),
            Atr14Pct = atr, RefCloseUsd = 100m, Macro2Of3Stress = false
        };

    private static string WebFile(string relativePath) =>
        File.ReadAllText(Path.Combine(TestRepository.FindRoot(), "src", "TradingFlow.Web", relativePath));

    // The Desk page's own scripts, in the order the page loads them.
    private static string DeskScripts() => String.Join("\n", new[] { "desk-format", "desk-quote-stream", "desk-market-view", "desk-chart-panel", "watch-desk" }
        .Select(name => WebFile($"wwwroot/js/{name}.js")));

    // The Backtests page's run scripts, in the order the page loads them.
    private static string LabScripts() => String.Join("\n", new[] { "lab-matrix", "lab-setup", "run-workflow" }
        .Select(name => WebFile($"wwwroot/js/{name}.js")));

    // Concatenates the three consolidated UI 2.0 stylesheets (tokens, components, workspaces) in cascade order.
    private static string CssBundle() =>
        String.Join("\n", WebFile("wwwroot/css/tokens.css"), WebFile("wwwroot/css/components.css"), WebFile("wwwroot/css/workspaces.css"));

    private sealed class InlineContextFactory(DbContextOptions<TradingFlowDbContext> options) : IDbContextFactory<TradingFlowDbContext>
    {
        public TradingFlowDbContext CreateDbContext() => new(options);
    }
}
