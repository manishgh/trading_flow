using TradingFlow.Application.Jobs;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Persistence;

namespace TradingFlow.Web;

public static class BacktestPlanEndpoints
{
    /// <summary>Exposes the same saved-plan workflow to Web and Android; saving never starts jobs.</summary>
    public static RouteGroupBuilder MapBacktestPlanEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/backtests/sources", ([Microsoft.AspNetCore.Mvc.FromServices] TradingFlow.Web.Services.Desk.DeskSources sources, CancellationToken token) =>
            sources.BacktestChoicesAsync(token));
        group.MapPost("/backtests/plans/preview", (SaveBacktestPlanRequest request, BacktestPlanService service, CancellationToken token) =>
            Execute(() => service.PreviewAsync(request, token)));
        group.MapPost("/backtests/plans", (SaveBacktestPlanRequest request, BacktestPlanService service, CancellationToken token) =>
            Execute(() => service.SaveAsync(request, token)));
        group.MapPost("/backtests/plans/{id:long}/retrospective-subset", (long id, SaveRetrospectiveSubsetPlanRequest request, BacktestPlanService service, CancellationToken token) =>
            Execute(() => service.SaveRetrospectiveSubsetAsync(id, request, token)));
        group.MapGet("/backtests/plans", (BacktestPlanService service, CancellationToken token) => service.ListAsync(token));
        group.MapGet("/backtests/plans/{id:long}", async (long id, BacktestPlanService service, CancellationToken token) =>
            await service.GetAsync(id, token) is { } plan ? Results.Ok(plan) : Results.NotFound());
        group.MapGet("/backtests/plans/{id:long}/monthly-matrix", async (long id, BacktestPlanService service,
            [Microsoft.AspNetCore.Mvc.FromServices] TradingFlow.Web.Services.BacktestJobService jobs, CancellationToken token) =>
        {
            var plan = await service.GetAsync(id, token);
            if (plan is null) return Results.NotFound();
            var snapshots = await jobs.GetSnapshotsForPlanAsync(id, token);
            return Results.Ok(TradingFlow.Web.Services.SavedPlanMonthlyMatrixBuilder.Build(plan, snapshots));
        });
        // Trades of one job in one New York month, loaded when the Strategy Lab drawer opens on that month.
        group.MapGet("/backtests/plans/{id:long}/jobs/{jobId:guid}/trades", async (long id, Guid jobId, string? month,
            [Microsoft.AspNetCore.Mvc.FromServices] TradingFlow.Web.Services.BacktestJobService jobs,
            [Microsoft.AspNetCore.Mvc.FromServices] TradingFlow.Web.Services.PublishedBacktestTrades published, CancellationToken token) =>
        {
            if (!TradingFlow.Web.Services.SavedPlanMonthlyMatrixBuilder.IsMonthKey(month))
                return Results.BadRequest(new { error = "month must be yyyy-MM." });
            var job = await jobs.GetSnapshotAsync(jobId, token);
            if (job is null || job.Cohort?.PlanId != id) return Results.NotFound();
            return Results.Ok(TradingFlow.Web.Services.SavedPlanMonthlyMatrixBuilder.BuildMonthTrades(job, month, await published.ReadAsync(job, token)));
        });
        group.MapPost("/backtests/plans/{id:long}/start", (long id, StartBacktestPlanRequest request, BacktestPlanService service, CancellationToken token) =>
            Execute(() => service.StartAsync(id, request, token)));
        group.MapPost("/backtests/strategy-tweak", (
            BacktestStrategyTweakRequest request,
            [Microsoft.AspNetCore.Mvc.FromServices] TradingFlow.Web.Services.RunConfigWriter writer,
            System.Security.Claims.ClaimsPrincipal user) =>
            Execute(() =>
            {
                if (String.IsNullOrWhiteSpace(request.StrategyPath))
                    throw new ArgumentException("StrategyPath is required.");
                var actor = user.Identity?.Name ?? "web-operator";
                var artifact = writer.RegisterBacktestTweak(
                    request.StrategyPath,
                    request.StopAtrMultiple,
                    request.TargetRMultiple,
                    request.MaxHoldBars,
                    request.EnableAtrTrailingStop,
                    request.TrailingStopAtrMultiple,
                    request.SlippageBps,
                    actor);
                return Task.FromResult(new
                {
                    path = artifact.SourcePath,
                    strategyId = artifact.Identity.StrategyId,
                    semanticVersion = artifact.Identity.SemanticVersion,
                    contentSha256 = artifact.Identity.ContentSha256,
                    tweaked = artifact.Identity != artifact.DerivedFromIdentity && artifact.DerivedFromIdentity is not null
                });
            }));
        return group;
    }

    public sealed record BacktestStrategyTweakRequest(
        string StrategyPath,
        decimal? StopAtrMultiple = null,
        decimal? TargetRMultiple = null,
        int? MaxHoldBars = null,
        bool? EnableAtrTrailingStop = null,
        decimal? TrailingStopAtrMultiple = null,
        decimal? SlippageBps = null);

    /// <summary>Returns explicit invalid-choice and conflicting-retry errors without accepting partial work.</summary>
    private static async Task<IResult> Execute<T>(Func<Task<T>> action)
    {
        try { return Results.Ok(await action()); }
        catch (IdempotencyKeyConflictException exception)
        { return Results.Conflict(new ApiErrorResponse(ContractVersions.VersionOne, "idempotency_key_conflict", exception.Message)); }
        catch (Exception exception) when (exception is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        { return Results.BadRequest(new ApiErrorResponse(ContractVersions.VersionOne, "backtest_source_unavailable", exception.Message)); }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or OverflowException)
        { return Results.BadRequest(new ApiErrorResponse(ContractVersions.VersionOne, "backtest_plan_rejected", exception.Message)); }
    }
}
