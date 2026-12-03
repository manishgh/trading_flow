using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingFlow.Application.Jobs;
using TradingFlow.Contracts.Transport;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Engine.Storage;
using TradingFlow.Web;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class PreparedComparisonExecutionTests
{
    // The public plan workflow accepts and freezes cache-only selection without requesting source data when saved.
    [Fact]
    public async Task SavedPlans_AcceptExplicitCacheOnly()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 1);
        var request = fixture.Request with { CachePolicy = "cache_only" };

        var saved = await fixture.Plans.SaveAsync(new(request, 1));

        Assert.Equal("cache_only", saved.Run.CachePolicy);
        Assert.Equal(0, fixture.HistoricalBarsCaptureCount);
        Assert.Equal(0, fixture.HistoricalCalendarCaptureCount);
    }

    // Independent ordinary books overlap only on daily settings; adding hourly confluence consumes the first book's daily projection.
    [Fact]
    public async Task SavedPlans_ReuseDailyDependencyWhenSecondBookAddsHourlySetup()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 2, overlappingProjections: true);
        var dailyRequest = fixture.Request with { IdempotencyKey = "overlap-daily", Strategies = [fixture.Request.Strategies[0]] };
        var dailyPlan = await fixture.Plans.SaveAsync(new(dailyRequest, 1));
        var daily = await fixture.Plans.StartAsync(dailyPlan.PlanId, new("1.0", "overlap-daily-start"));
        await ExecuteComparisonAsync(fixture, daily);
        var firstEvents = fixture.ProjectionEvents.ToArray();
        Assert.Single(firstEvents, item => item.Event == "IndicatorProjectionCalculated" && item.Timeframe == "1d");
        var dailySeal = Assert.Single(Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories), path => path.Contains("_indicator-projections", StringComparison.Ordinal));
        var dailySealBytes = await File.ReadAllBytesAsync(dailySeal);
        var dailyStored = (await fixture.Jobs.GetJobAsync(Assert.Single(daily.Jobs).JobId, default))!;
        var dailyJson = await File.ReadAllTextAsync(dailyStored.ResultReference!);

        var hourlyRequest = fixture.Request with
        {
            IdempotencyKey = "overlap-hourly", Strategies = [fixture.Request.Strategies[1]], StartingCapital = 25000m
        };
        var hourlyPlan = await fixture.Plans.SaveAsync(new(hourlyRequest, 1));
        var hourly = await fixture.Plans.StartAsync(hourlyPlan.PlanId, new("1.0", "overlap-hourly-start"));
        await ExecuteComparisonAsync(fixture, hourly);
        var secondEvents = fixture.ProjectionEvents.Skip(firstEvents.Length).ToArray();
        Assert.Single(secondEvents, item => item.Event == "IndicatorProjectionCacheHit" && item.Timeframe == "1d");
        Assert.DoesNotContain(secondEvents, item => item.Event == "IndicatorProjectionCalculated" && item.Timeframe == "1d");
        Assert.Single(secondEvents, item => item.Event == "IndicatorProjectionCalculated" && item.Timeframe == "1h");
        Assert.Equal(2, Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories)
            .Count(path => path.Contains("_indicator-projections", StringComparison.Ordinal)));
        Assert.Equal(dailySealBytes, await File.ReadAllBytesAsync(dailySeal));
        Assert.Equal(dailyJson, await File.ReadAllTextAsync(dailyStored.ResultReference!));
        var hourlyStored = (await fixture.Jobs.GetJobAsync(Assert.Single(hourly.Jobs).JobId, default))!;
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var dailyResult = JsonSerializer.Deserialize<BacktestResult>(dailyJson, options)!;
        var hourlyResult = JsonSerializer.Deserialize<BacktestResult>(await File.ReadAllTextAsync(hourlyStored.ResultReference!), options)!;
        Assert.Equal(10000m, dailyResult.StartingCapital);
        Assert.Equal(25000m, hourlyResult.StartingCapital);
        Assert.NotEqual(dailyStored.ResultReference, hourlyStored.ResultReference);
        Assert.True(dailyResult.EconomicResultsComplete);
        Assert.True(hourlyResult.EconomicResultsComplete);
        Assert.NotEmpty(dailyResult.CompletedTrades);
        Assert.NotEmpty(hourlyResult.CompletedTrades);
    }

    // Normal saved plans borrow identical prepared calculations while their separately admitted capital and results remain private.
    [Fact]
    public async Task SavedPlans_ReuseIndicatorFilesAcrossSeparateBooksWithoutSharingCapital()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 2);
        var screenedRequest = fixture.Request with { Eligibility = new(0m, "prior_close", 1, 1) };
        var firstPlan = await fixture.Plans.SaveAsync(new(screenedRequest with { IdempotencyKey = "projection-first" }, 1));
        var first = await fixture.Plans.StartAsync(firstPlan.PlanId, new("1.0", "projection-first-start"));
        await ExecuteComparisonAsync(fixture, first);
        var firstProjectionEvents = fixture.ProjectionEvents.Count;
        Assert.Contains(fixture.ProjectionEvents, item => item.Event == "IndicatorProjectionCalculated" && item.Timeframe == "1d");
        var firstResults = await ReadResultsAsync(first);
        var firstJson = await ReadResultJsonAsync(first);
        var sealedFiles = Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories)
            .Where(path => path.Contains("_indicator-projections", StringComparison.Ordinal)).Order().ToArray();
        Assert.NotEmpty(sealedFiles);
        var seals = await Task.WhenAll(sealedFiles.Select(path => File.ReadAllTextAsync(path)));
        var spools = Directory.GetFiles(fixture.Root, "snapshots.sqlite", SearchOption.AllDirectories).Order().ToArray();
        var pending = Directory.GetDirectories(fixture.Root, ".pending-*", SearchOption.AllDirectories).Order().ToArray();

        var secondRequest = screenedRequest with { IdempotencyKey = "projection-second", StartingCapital = 25000m };
        var secondPlan = await fixture.Plans.SaveAsync(new(secondRequest, 1));
        var second = await fixture.Plans.StartAsync(secondPlan.PlanId, new("1.0", "projection-second-start"));
        await ExecuteComparisonAsync(fixture, second);
        var reusedProjectionEvents = fixture.ProjectionEvents.Skip(firstProjectionEvents).ToArray();
        Assert.Contains(reusedProjectionEvents, item => item.Event == "IndicatorProjectionCacheHit" && item.Timeframe == "1d");
        Assert.DoesNotContain(reusedProjectionEvents, item => item.Event == "IndicatorProjectionCalculated" && item.Timeframe == "1d");
        var secondResults = await ReadResultsAsync(second);
        Assert.Equal(sealedFiles, Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories)
            .Where(path => path.Contains("_indicator-projections", StringComparison.Ordinal)).Order().ToArray());
        Assert.Equal(seals, await Task.WhenAll(sealedFiles.Select(path => File.ReadAllTextAsync(path))));
        Assert.Equal(spools, Directory.GetFiles(fixture.Root, "snapshots.sqlite", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal(pending, Directory.GetDirectories(fixture.Root, ".pending-*", SearchOption.AllDirectories).Order().ToArray());
        Assert.All(firstResults, result => Assert.Equal(10000m, result.StartingCapital));
        Assert.All(secondResults, result => Assert.Equal(25000m, result.StartingCapital));
        Assert.All(firstResults.Concat(secondResults), result => { Assert.True(result.EconomicResultsComplete); Assert.NotEmpty(result.CompletedTrades); });
        Assert.Equal(firstJson, await ReadResultJsonAsync(first));
        Assert.Empty(first.Jobs.Select(job => job.JobId).Intersect(second.Jobs.Select(job => job.JobId)));

        var shorterRequest = screenedRequest with
        {
            IdempotencyKey = "projection-shorter", TestWindowEndUtc = fixture.Request.TestWindowEndUtc.AddDays(-1)
        };
        var shorterPlan = await fixture.Plans.SaveAsync(new(shorterRequest, 1));
        var shorter = await fixture.Plans.StartAsync(shorterPlan.PlanId, new("1.0", "projection-shorter-start"));
        await ExecuteComparisonAsync(fixture, shorter);
        Assert.True(Directory.GetFiles(fixture.Root, "seal.json", SearchOption.AllDirectories)
            .Count(path => path.Contains("_indicator-projections", StringComparison.Ordinal)) > sealedFiles.Length);

        async Task<string[]> ReadResultJsonAsync(BacktestPlanStartResponse started) => await Task.WhenAll(started.Jobs.Select(async job =>
        {
            var stored = (await fixture.Jobs.GetJobAsync(job.JobId, default))!;
            return await File.ReadAllTextAsync(stored.ResultReference!);
        }));
        async Task<BacktestResult[]> ReadResultsAsync(BacktestPlanStartResponse started) => (await ReadResultJsonAsync(started))
            .Select(json => JsonSerializer.Deserialize<BacktestResult>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!).ToArray();
    }

    /// <summary>Exercises API admission, durable preparation and every real book against archived synthetic sources, then proves cache reuse.</summary>
    [Fact]
    public async Task ApiComparison_RefreshCapturesEachQueryOnceAndNextComparisonReusesEveryVersion()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(2, 2);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(fixture.Plans);
        await using var app = builder.Build();
        app.MapGroup("/api/v1").MapBacktestPlanEndpoints();
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient();
            var client = new TradingWorkflowClient(http, () => address);
            var refreshRequest = fixture.Request with { CachePolicy = "refresh", IdempotencyKey = "synthetic-refresh" };
            var reviewed = await client.PreviewBacktestPlanAsync(new(refreshRequest, 1));
            var plan = await client.SaveBacktestPlanAsync(new(reviewed.Run, 1));
            var started = await client.StartBacktestPlanAsync(plan.PlanId, new("1.0", "synthetic-refresh-start"));
            Assert.Equal(4, started.Jobs.Count);
            var firstJob = (await fixture.Jobs.GetJobAsync(started.Jobs[0].JobId, default))!;
            var normalizedRoot = new TradingFlow.Engine.Configuration.SimpleYamlReader().ReadBacktestRun(firstJob.ConfigPath).NormalizedRoot;
            Assert.All(started.Jobs, job => Assert.Null(job.PreparedMarketData));
            Assert.Equal(0, fixture.HistoricalBarsCaptureCount);
            Assert.Equal(0, fixture.HistoricalCalendarCaptureCount);

            var refresh = await ExecuteComparisonAsync(fixture, started);
            Assert.Equal(2, fixture.HistoricalBarsCaptureCount);
            Assert.Equal(2, fixture.HistoricalCalendarCaptureCount);
            Assert.Equal(2, fixture.HistoricalBarCaptures.Count);
            Assert.All(fixture.HistoricalBarCaptures.Values, captures => Assert.Equal(1, captures));
            Assert.All(refresh, summary => { Assert.Equal(0, summary.ReusedQueryCount); Assert.Equal(4, summary.DownloadedQueryCount); });
            Assert.Single(refresh.Select(summary => summary.SnapshotId).Distinct(StringComparer.Ordinal));
            Assert.Single(refresh.Select(summary => summary.SnapshotSha256).Distinct(StringComparer.Ordinal));

            var versions = Directory.EnumerateFiles(Path.Combine(normalizedRoot, "_historical"), "version-*.json", SearchOption.AllDirectories).Order().ToArray();
            Assert.Equal(4, versions.Length);
            var receipts = Directory.EnumerateFiles(Path.Combine(fixture.Root, "raw"), "*.manifest.json", SearchOption.AllDirectories).Order().ToArray();
            Assert.Equal(4, receipts.Length);
            foreach (var path in receipts)
            {
                var receipt = JsonSerializer.Deserialize<RawArchiveManifest>(await File.ReadAllTextAsync(path),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.Equal("true", receipt.Attributes["syntheticFixture"]);
                Assert.Equal("false", receipt.Attributes["originalHistoricalReceiptClaim"]);
                Assert.Equal("true", receipt.Attributes["paginationCompleted"]);
                Assert.Null(receipt.Http);
                Assert.NotEqual(default, receipt.ReceivedAtUtc);
                Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, receipt.PayloadFileName)));
            }
            var replay = await client.StartBacktestPlanAsync(plan.PlanId, new("1.0", "synthetic-refresh-start"));
            Assert.Equal(started.Jobs.Select(job => job.JobId), replay.Jobs.Select(job => job.JobId));
            Assert.Equal(2, fixture.HistoricalBarsCaptureCount);

            var reuseRequest = fixture.Request with { CachePolicy = "use_cache", IdempotencyKey = "synthetic-reuse" };
            var reuseReviewed = await client.PreviewBacktestPlanAsync(new(reuseRequest, 1));
            var reusePlan = await client.SaveBacktestPlanAsync(new(reuseReviewed.Run, 1));
            var reuseStarted = await client.StartBacktestPlanAsync(reusePlan.PlanId, new("1.0", "synthetic-reuse-start"));
            Assert.Equal(4, reuseStarted.Jobs.Count);
            var reused = await ExecuteComparisonAsync(fixture, reuseStarted);
            Assert.All(reused, summary => { Assert.Equal(4, summary.ReusedQueryCount); Assert.Equal(0, summary.DownloadedQueryCount); });
            Assert.Single(reused.Select(summary => summary.SnapshotId).Distinct(StringComparer.Ordinal));
            Assert.Single(reused.Select(summary => summary.SnapshotSha256).Distinct(StringComparer.Ordinal));
            Assert.NotEqual(refresh[0].SnapshotId, reused[0].SnapshotId);
            Assert.Equal(2, fixture.HistoricalBarsCaptureCount);
            Assert.Equal(2, fixture.HistoricalCalendarCaptureCount);
            Assert.All(fixture.HistoricalBarCaptures.Values, captures => Assert.Equal(1, captures));
            Assert.Equal(versions, Directory.EnumerateFiles(Path.Combine(normalizedRoot, "_historical"), "version-*.json", SearchOption.AllDirectories).Order().ToArray());
            Assert.Equal(receipts, Directory.EnumerateFiles(Path.Combine(fixture.Root, "raw"), "*.manifest.json", SearchOption.AllDirectories).Order().ToArray());
            Assert.NotEmpty(Directory.EnumerateDirectories(fixture.Root, ".run-inputs-*", SearchOption.AllDirectories));
            await using var database = fixture.Database.CreateDbContext();
            Assert.Empty(await database.Wishlists.ToArrayAsync());
            Assert.Empty(await database.ScreenerPresets.ToArrayAsync());
            Assert.Empty(await database.Candidates.ToArrayAsync());
        }
        finally { await app.StopAsync(); }
    }

    /// <summary>Proves the prepared source path preserves candidate decisions, execution timestamps, fills, costs and independently labeled monthly records.</summary>
    [Fact]
    public async Task PreparedAndDirectReads_PreserveDecisionsTradesAndMonthlyResults()
    {
        await using var fixture = await BacktestMatrixFixture.CreateAsync(1, 1);
        var plan = await fixture.Plans.SaveAsync(new(fixture.Request, 1));
        var started = await fixture.Plans.StartAsync(plan.PlanId, new("1.0", "synthetic-parity"));
        var accepted = Assert.Single(started.Jobs);
        await ExecuteComparisonAsync(fixture, started);
        var stored = (await fixture.Jobs.GetJobAsync(accepted.JobId, default))!;
        var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var prepared = JsonSerializer.Deserialize<BacktestResult>(await File.ReadAllTextAsync(stored.ResultReference!), json)!;
        var publishedMonthly = JsonSerializer.Deserialize<MonthlyRunResultReport>(await File.ReadAllTextAsync(
            Path.ChangeExtension(stored.ResultReference!, ".monthly.json")), json)!;
        var direct = await fixture.RunDirectAsync(accepted.JobId);
        Assert.NotNull(prepared.PreparedMarketData);
        Assert.Null(direct.Result.PreparedMarketData);
        Assert.True(prepared.EconomicResultsComplete);
        Assert.True(direct.Result.EconomicResultsComplete);
        Assert.Equal(prepared.CandidateTradeCount, direct.Result.CandidateTradeCount);
        Assert.Equal(prepared.AcceptedTradeCount, direct.Result.AcceptedTradeCount);
        Assert.Equal(prepared.RejectedTradeCount, direct.Result.RejectedTradeCount);
        Assert.Equal(prepared.ProcessedBarCount, direct.Result.ProcessedBarCount);
        Assert.Equal(prepared.CompletedTrades.OrderBy(trade => trade.CandidateId), direct.Result.CompletedTrades.OrderBy(trade => trade.CandidateId));
        Assert.Equal(prepared.StartingCapital, direct.Result.StartingCapital);
        Assert.Equal(prepared.EndingCapital, direct.Result.EndingCapital);
        Assert.NotEmpty(publishedMonthly.Results);
        Assert.Null(publishedMonthly.UnavailableReason);
        Assert.Null(direct.Monthly.UnavailableReason);
        Assert.Equal(publishedMonthly.Results, direct.Monthly.Results);
        Assert.All(direct.Monthly.Results, month => {
            Assert.Equal(accepted.Cohort!.Strategy, month.Strategy);
            Assert.Equal(accepted.Cohort.CohortName, month.CohortName);
        });
        var preparedDecisions = await CandidateAuditFixtureReader.ReadAsync(prepared);
        var directDecisions = await CandidateAuditFixtureReader.ReadAsync(direct.Result);
        Assert.NotEmpty(preparedDecisions);
        Assert.Equal(preparedDecisions.OrderBy(item => item.Candidate.CandidateId).Select(item =>
            (item.Candidate.CandidateId, item.Candidate.DiscoveredAtUtc, item.Candidate.RevalidatedAtUtc, item.Candidate.State, item.Candidate.SemanticDecisionSha256)),
            directDecisions.OrderBy(item => item.Candidate.CandidateId).Select(item =>
            (item.Candidate.CandidateId, item.Candidate.DiscoveredAtUtc, item.Candidate.RevalidatedAtUtc, item.Candidate.State, item.Candidate.SemanticDecisionSha256)));
        Assert.Equal(preparedDecisions.OrderBy(item => item.Candidate.CandidateId).SelectMany(item => item.Transitions.OrderBy(change => change.Sequence).Select(change =>
            (change.CandidateId, change.Sequence, change.OccurredAtUtc, change.PreviousState, change.NewState, change.ReasonCode, change.SemanticDecisionSha256))),
            directDecisions.OrderBy(item => item.Candidate.CandidateId).SelectMany(item => item.Transitions.OrderBy(change => change.Sequence).Select(change =>
            (change.CandidateId, change.Sequence, change.OccurredAtUtc, change.PreviousState, change.NewState, change.ReasonCode, change.SemanticDecisionSha256))));
    }

    /// <summary>Runs only accepted jobs, verifies every persisted result carries its common selection and checks reload evidence survives.</summary>
    private static async Task<IReadOnlyList<PreparedMarketDataSummary>> ExecuteComparisonAsync(BacktestMatrixFixture fixture,
        BacktestPlanStartResponse started)
    {
        var handler = fixture.CreateHandler();
        await handler.InitializeAsync(default);
        var processor = new DurableJobProcessor(fixture.Jobs);
        for (var index = 0; index < started.Jobs.Count; index++)
            Assert.True(await processor.ProcessNextAsync("synthetic-prepared-worker", handler, BacktestMatrixFixture.WorkerOptions, default));
        Assert.False(await processor.ProcessNextAsync("synthetic-prepared-worker", handler, BacktestMatrixFixture.WorkerOptions, default));
        var summaries = new List<PreparedMarketDataSummary>();
        foreach (var accepted in started.Jobs)
        {
            var stored = await fixture.Jobs.GetJobAsync(accepted.JobId, default);
            Assert.NotNull(stored);
            Assert.True(stored.Status == "completed", stored.ErrorMessage ?? stored.Status);
            Assert.NotNull(stored.ResultReference);
            var result = JsonSerializer.Deserialize<BacktestResult>(await File.ReadAllTextAsync(stored.ResultReference),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            var summary = Assert.IsType<PreparedMarketDataSummary>(result.PreparedMarketData);
            Assert.Equal(64, summary.SnapshotSha256.Length);
            Assert.Equal(new[] { "synthetic-matrix-v1" }, summary.Providers);
            Assert.Equal(new[] { "sip" }, summary.DataFeeds);
            Assert.Equal(new[] { "all" }, summary.PriceAdjustments);
            Assert.NotEmpty(summary.HistoricalEvidenceNote);
            Assert.NotEmpty(result.CompletedTrades);
            Assert.Equal(accepted.Cohort!.StartingCapital, result.StartingCapital);
            Assert.All(result.CompletedTrades, trade => Assert.Contains(trade.Ticker, accepted.Cohort.Symbols));
            var snapshot = await handler.GetSnapshotAsync(accepted.JobId);
            Assert.Equal(summary.SnapshotSha256, snapshot!.PreparedMarketData?.SnapshotSha256);
            summaries.Add(summary);
        }
        var restored = fixture.CreateHandler();
        await restored.InitializeAsync(default);
        foreach (var accepted in started.Jobs)
            Assert.Equal(summaries[0].SnapshotSha256, (await restored.GetSnapshotAsync(accepted.JobId))!.PreparedMarketData?.SnapshotSha256);
        return summaries;
    }
}
