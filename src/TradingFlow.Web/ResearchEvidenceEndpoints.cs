using TradingFlow.Web.Services;

namespace TradingFlow.Web;

/// <summary>
/// Maps authenticated REST endpoints under <c>/api/v1/backtests/research-screens</c> exposing
/// <see cref="ResearchEvidenceJobService"/> for offline screen builds and two-step 5-minute bar collection.
/// </summary>
public static class ResearchEvidenceEndpoints
{
    /// <summary>Registers research-screen options, build, 5m dry-run planning, confirmed collection, and job polling routes.</summary>
    public static void MapResearchEvidenceEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/backtests/research-screens")
            .RequireAuthorization();

        group.MapGet("/options", async (
            bool? refresh,
            ResearchEvidenceJobService evidence,
            CancellationToken cancellationToken) =>
        {
            var options = await evidence.GetOptionsAsync(cancellationToken, forceRefresh: refresh == true);
            return Results.Ok(options);
        });

        group.MapPost("/build", async (
            BuildResearchScreenHttpRequest request,
            ResearchEvidenceJobService evidence,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var job = await evidence.StartBuildScreenAsync(request, cancellationToken);
                return Results.Accepted($"/api/v1/backtests/research-screens/jobs/{job.JobId:D}", job);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or FileNotFoundException)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });

        group.MapPost("/plan-5m", async (
            PlanMinuteBarsHttpRequest request,
            ResearchEvidenceJobService evidence,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var plan = await evidence.PlanFiveMinuteBarsAsync(request, cancellationToken);
                return Results.Ok(plan);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or FileNotFoundException)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });

        group.MapPost("/collect-5m", async (
            CollectMinuteBarsHttpRequest request,
            ResearchEvidenceJobService evidence,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var job = await evidence.StartCollectFiveMinuteBarsAsync(request, cancellationToken);
                return Results.Accepted($"/api/v1/backtests/research-screens/jobs/{job.JobId:D}", job);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or FileNotFoundException)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });

        group.MapGet("/jobs/{jobId:guid}", async (
            Guid jobId,
            ResearchEvidenceJobService evidence,
            CancellationToken cancellationToken) =>
        {
            var snapshot = await evidence.GetJobAsync(jobId, cancellationToken);
            return snapshot is null
                ? Results.NotFound(new { error = $"Research evidence job '{jobId:D}' was not found." })
                : Results.Ok(snapshot);
        });
    }
}
