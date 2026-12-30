namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>
/// 24/7 background supervisor for automated Alpaca Paper cohort sleeves.
/// Continuously refreshes Market Predictor shadow/monitor state and executes collared Day Limit
/// orders strictly during US regular market hours starting at 09:45 NY.
/// </summary>
public sealed class CohortPaperHostedService(
    CohortPaperOptions options,
    CohortPaperExecutionEngine engine,
    ILogger<CohortPaperHostedService> logger,
    Signals.BuyerNotes? notes = null) : BackgroundService
{
    private volatile CohortPaperStatus? latestStatus;

    public CohortPaperStatus? LatestStatus => latestStatus;

    public async Task<CohortPaperStatus> RunNowAsync(CancellationToken ct)
    {
        var status = await engine.RunCycleAsync(ct);
        latestStatus = status;
        return status;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            latestStatus = new CohortPaperStatus(
                Enabled: false,
                DryRun: options.DryRun,
                ObservedAtUtc: DateTimeOffset.UtcNow,
                MarketWindow: "disabled",
                AccountId: String.Empty,
                BuyingPowerUsd: 0m,
                Sleeves: [],
                Summary: "CohortPaper automation is disabled.");
            return;
        }

        logger.LogInformation(
            "CohortPaperHostedService started (DryRun={DryRun}, Sleeves={Sleeves}, PollSeconds={Poll}, OpenBufferMin={Buffer}).",
            options.DryRun,
            String.Join(", ", options.Sleeves.Select(s => $"{s.Cohort}:${s.BudgetUsd:0}")),
            options.PollIntervalSeconds,
            options.OpeningBufferMinutes);

        engine.BlockEntriesUntilHoldingsChecked();

        // Give Market Predictor / Alpaca clients a brief warmup before first cycle.
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                latestStatus = await engine.RunCycleAsync(stoppingToken);
                _ = notes?.Queue(latestStatus, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "CohortPaper cycle failed; will retry on next poll.");
                latestStatus = new CohortPaperStatus(
                    Enabled: options.Enabled,
                    DryRun: options.DryRun,
                    ObservedAtUtc: DateTimeOffset.UtcNow,
                    MarketWindow: "error",
                    AccountId: options.ExpectedAccountId,
                    BuyingPowerUsd: 0m,
                    Sleeves: latestStatus?.Sleeves ?? [],
                    Summary: $"Last cycle error: {ex.Message}")
                {
                    LastCompletedCheckUtc = latestStatus?.LastCompletedCheckUtc,
                    Problems = latestStatus?.Problems ?? []
                };
            }

            await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken);
        }
    }
}
