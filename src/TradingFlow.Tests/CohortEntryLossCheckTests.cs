using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Persistence;
using TradingFlow.Engine.Execution;
using TradingFlow.Web.Services.CohortPaper;

namespace TradingFlow.Tests;

/// <summary>The automatic buyer may only buy when the account's loss limits were read and are not reached.</summary>
public sealed class CohortEntryLossCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 21, 15, 0, 0, TimeSpan.Zero);
    private readonly Mock<IBrokerClient> broker = new();

    // A reached limit is passed on as the reason not to buy; without one the buy may go on.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetRefusal_RefusesOnlyAtAReachedLimit(bool reached)
    {
        broker.Setup(item => item.GetAccountSnapshotAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new BrokerAccountSnapshot(
            "paper-account", "ACTIVE", false, false, false, true, 90_000m, 90_000m, 90_000m, 0m, 0m, Now, Now));

        Assert.Equal(reached ? "Daily loss 2.50% reached its 2.00% limit." : null,
            await Check(reached).GetRefusalAsync(new DateOnly(2026, 7, 21), CancellationToken.None));
    }

    // An account that cannot be read refuses the buy and says why.
    [Fact]
    public async Task GetRefusal_UnreadableAccount_RefusesTheBuy()
    {
        broker.Setup(item => item.GetAccountSnapshotAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("no answer"));

        Assert.Contains("no answer", await Check().GetRefusalAsync(new DateOnly(2026, 7, 21), CancellationToken.None));
    }

    // Stopping the site is not a loss-limit refusal.
    [Fact]
    public async Task GetRefusal_StoppedSite_EndsTheCheck()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        broker.Setup(item => item.GetAccountSnapshotAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => Check().GetRefusalAsync(new DateOnly(2026, 7, 21), stopped.Token));
    }

    // Build the check over a store that reports a current account, with or without a reached daily limit.
    private CohortEntryLossCheck Check(bool reached = true)
    {
        var limits = new AccountLossLimits(2m, 4m, 10m);
        var clock = new Mock<TimeProvider>();
        clock.Setup(item => item.GetUtcNow()).Returns(Now);
        var store = new Mock<IAccountLossStateStore>();
        store.Setup(item => item.RecordAsync(It.IsAny<AccountLossScope>(), It.IsAny<ProductionRun>(), It.IsAny<AccountLossSample>(),
                It.IsAny<AccountLossGuardOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccountLossState(Now, new DateOnly(2026, 7, 21), null, null, null, null,
                DailyBreach: reached ? new AccountLossBreach("DAILY_LOSS_LIMIT", 2.5m, 2m, Now) : null,
                EvaluatedLimits: limits, LastTrustedRequestUtc: Now));
        var guard = new AccountLossGuard(store.Object, new AccountLossGuardOptions("alpaca", limits, TimeSpan.FromMinutes(1)),
            new BrokerAccountBindingService(new BrokerAccountBindingOptions("paper-account")), clock.Object, NullLogger<AccountLossGuard>.Instance);
        var run = new ProductionRun
        {
            RunId = Guid.NewGuid(), Profile = "paper", Status = "running", StartedAtUtc = Now,
            ConfigHash = new string('a', 64), CodeVersion = new string('b', 40)
        };
        return new CohortEntryLossCheck(guard, broker.Object, new ReconciliationRunContext(run), NullLogger<CohortEntryLossCheck>.Instance);
    }
}
