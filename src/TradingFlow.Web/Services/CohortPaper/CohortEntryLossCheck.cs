using TradingFlow.Engine.Execution;

namespace TradingFlow.Web.Services.CohortPaper;

/// <summary>Asks the account loss guard that every other buy of the site already asks.</summary>
public sealed class CohortEntryLossCheck(AccountLossGuard guard, IBrokerClient broker, ReconciliationRunContext run,
    ILogger<CohortEntryLossCheck> logger) : ICohortEntryLossCheck
{
    // Read the account anew and evaluate the daily, weekly and peak limits. An account that cannot be read refuses the buy.
    public async Task<string?> GetRefusalAsync(DateOnly session, CancellationToken ct)
    {
        try
        {
            var account = await broker.GetAccountSnapshotAsync(ct);
            return guard.Refusal(await guard.ObserveAsync(run.Run, broker, account, ct), session);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The account loss limits could not be checked; the automatic buyer waits.");
            return $"The loss limits could not be checked: {exception.Message}";
        }
    }
}
