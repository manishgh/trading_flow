using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class PaperScreenEntryTests
{
    private static readonly DateOnly Source = new(2026, 12, 11);
    private static readonly DateOnly Target = new(2026, 12, 14);
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 15, 5, 0, TimeSpan.Zero);
    private static readonly StrategyArtifactIdentity Long = new("technical.breakout", "1.2.0", new string('a', 64));
    private static readonly StrategyReference LongApi = new(Long.StrategyId, Long.SemanticVersion, Long.ContentSha256);

    [Fact]
    // A real catalog recipe has two IDs in older and newer intents. Only the exact recorded version owns the exit.
    public void ActualBollingerStrategyOwnsLegacyAndCanonicalEntryIntents()
    {
        var root = TestRepository.FindRoot();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), new SimpleYamlReader());
        var artifact = Assert.Single(catalog.GetSelectable(StrategySelectionMode.Backtest), item =>
            item.Identity.StrategyId == "technical.bollinger-squeeze-breakout" && item.Identity.SemanticVersion == "1.2.0");
        var identity = artifact.Identity;
        var legacy = new OrderIntentRecord { StrategyId = artifact.ResolvedStrategy.StrategyId, RequestJson = "{}" };
        var current = new OrderIntentRecord
        {
            StrategyId = identity.StrategyId,
            RequestJson = JsonSerializer.Serialize(new { strategyIdentity = identity })
        };
        var otherVersion = new StrategyArtifactIdentity(identity.StrategyId, "1.1.0", identity.ContentSha256);

        Assert.True(LiveRunner.OwnsTechnicalExit(legacy, artifact.ResolvedStrategy, identity));
        Assert.True(LiveRunner.OwnsTechnicalExit(current, artifact.ResolvedStrategy, identity));
        Assert.False(LiveRunner.OwnsTechnicalExit(current, artifact.ResolvedStrategy, otherVersion));
    }

    [Fact]
    // Both the strategy bytes and capture fingerprints must still match the original review.
    public void SelectedTickerRequiresMatchingReviewedStrategyCaptureAndMembership()
    {
        var saved = Verified(["MSFT"]);
        var reference = PaperScreenEntry.GetReference(saved, Long, out _, out _);
        Assert.NotNull(reference);
        Assert.Null(PaperScreenEntry.Check(saved, reference, Long, "MSFT", out _));
        Assert.Equal(PaperScreenEntry.NotEligible, PaperScreenEntry.Check(saved, reference, Long, "NVDA", out _));
        var changed = new StrategyArtifactIdentity(Long.StrategyId, Long.SemanticVersion, new string('b', 64));
        Assert.Equal(PaperScreenEntry.Unavailable, PaperScreenEntry.Check(saved, reference, changed, "MSFT", out _));
        Assert.Equal(PaperScreenEntry.ReviewRequired,
            PaperScreenEntry.Check(saved with { Screen = saved.Screen! with { EvidenceHash = new string('d', 64) } },
                reference, Long, "MSFT", out _));
    }

    [Fact]
    // Only the approved discovery and screen intersection is returned, and a verified empty profile remains distinguishable.
    public async Task ReviewReportsIntersectionAndVerifiedEmpty()
    {
        var verifier = new Mock<IAfterCloseScreenVerifier>();
        var current = Verified(["MSFT", "NVDA"]);
        verifier.Setup(item => item.LoadAsync(Now, true, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        var reviews = new PaperScreenReviewService(verifier.Object, new CandidateWorkflowTestClock(Now));

        var review = await reviews.ReviewAsync(LongApi, ["MSFT", "AAPL"], CancellationToken.None);
        Assert.Equal("verified", review.Status);
        Assert.Equal(2, review.MemberCount);
        Assert.Equal(new[] { "MSFT" }, review.EligibleSymbols);
        Assert.Equal(Target, review.TargetSessionDate);
        await reviews.RequireCurrentAsync(LongApi, review, CancellationToken.None);

        current = current with { ProfileRefusals = new Dictionary<string, string> { ["breakout"] = "The approved profile changed." } };
        var refused = await reviews.ReviewAsync(LongApi, ["MSFT", "AAPL"], CancellationToken.None);
        Assert.Equal("unavailable", refused.Status);
        Assert.Equal("The approved profile changed.", refused.RefusalReason);
        Assert.Null(refused.MemberCount);
        Assert.Empty(refused.EligibleSymbols);

        current = Verified([]);
        var empty = await reviews.ReviewAsync(LongApi, ["MSFT", "AAPL"], CancellationToken.None);
        Assert.Equal("verified_empty", empty.Status);
        Assert.Empty(empty.EligibleSymbols);
        Assert.Null(empty.RefusalReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reviews.RequireCurrentAsync(LongApi, review, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    // Recovery may adopt a known broker order even when the screen is unreadable. A new POST must stop.
    public async Task DurableRecoveryLooksAtBrokerFirstAndNeverPostsDuringScreenFailure(bool orderAtBroker)
    {
        var reference = PaperScreenEntry.GetReference(Verified(["MSFT"]), Long, out _, out _);
        var intent = new OrderIntentRecord
        {
            RunId = Guid.NewGuid(), IntentId = Guid.NewGuid(), Kind = OrderIntentKind.StrategyEntry,
            ClientOrderId = "screened-entry", AccountId = "paper-account", StrategyId = Long.StrategyId, Symbol = "MSFT",
            Side = "buy", OrderType = "limit", TimeInForce = "day", SessionDate = Target, RequestedQuantity = 2,
            LimitPrice = 100m, CreatedAtUtc = Now,
            RequestJson = JsonSerializer.Serialize(new { strategyIdentity = Long, paperScreen = reference })
        };
        var state = new OrderStateSnapshot(intent.RunId, intent.ClientOrderId, null, OrderState.Submitted, Now, null, 0m, null, 1);
        var intents = new Mock<IOrderIntentRepository>();
        intents.Setup(item => item.GetByIntentIdAsync(intent.IntentId, It.IsAny<CancellationToken>())).ReturnsAsync(intent);
        var dispatches = new Mock<IOrderDispatchRepository>();
        dispatches.Setup(item => item.ListRecoverableIntentIdsAsync(intent.AccountId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { intent.IntentId });
        dispatches.Setup(item => item.TryAcquireDispatchLeaseAsync(intent.IntentId, intent.AccountId,
                It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderDispatchLease(intent, state.State, Guid.NewGuid(), Now.AddSeconds(30)));
        var events = new Mock<IOrderEventRepository>();
        events.Setup(item => item.GetCurrentAsync(intent.ClientOrderId, It.IsAny<CancellationToken>())).ReturnsAsync(() => state);
        events.Setup(item => item.TransitionAsync(It.IsAny<OrderTransitionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrderTransitionRequest transition, CancellationToken _) =>
            {
                state = state with { State = transition.NewState };
                return new OrderTransitionResult(state, true);
            });
        var broker = new Mock<IBrokerClient>();
        broker.Setup(item => item.GetAccountSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BrokerAccountSnapshot(intent.AccountId, "ACTIVE", false, false, false, true,
                100_000m, 100_000m, 100_000m, 0m, 0m, Now, Now));
        var reconciled = orderAtBroker ? new ActiveBrokerOrder("broker-1", intent.Symbol, intent.Side, "new",
            intent.OrderType, intent.LimitPrice, null, intent.RequestedQuantity, Now, intent.ClientOrderId, 0m, null, Now,
            TimeInForce: intent.TimeInForce, OrderClass: "simple", ExtendedHours: false) : null;
        var lookedUp = false;
        broker.Setup(item => item.GetOrderByClientOrderIdAsync(intent.ClientOrderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                lookedUp = true;
                return reconciled;
            });
        var verifier = new Mock<IAfterCloseScreenVerifier>();
        verifier.Setup(item => item.LoadAsync(Now, false, It.IsAny<CancellationToken>()))
            .Callback(() => Assert.True(lookedUp))
            .ThrowsAsync(new IOException("screen store is inaccessible"));
        var lifecycle = new Mock<IOrderLifecycleService>();
        lifecycle.Setup(item => item.ApplyBrokerUpdateAsync(It.IsAny<OrderUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(state with { State = OrderState.Acked, BrokerOrderId = "broker-1" });
        var service = new OrderDispatchService(intents.Object, dispatches.Object, events.Object, Mock.Of<IPositionLedgerRepository>(),
            new BrokerAccountBindingService(new BrokerAccountBindingOptions(intent.AccountId)), lifecycle.Object,
            new OrderDispatchOptions(30, 30, 5, 1), new CandidateWorkflowTestClock(Now),
            NullLogger<OrderDispatchService>.Instance, paperScreens: verifier.Object);

        var recovered = await service.RecoverPendingAsync(broker.Object);

        Assert.Equal(orderAtBroker ? 1 : 0, recovered);
        Assert.Equal(orderAtBroker ? OrderState.Submitted : OrderState.Expired, state.State);
        broker.Verify(item => item.SubmitOrderAsync(It.IsAny<BrokerEntryOrder>(), It.IsAny<CancellationToken>()), Times.Never);
        verifier.Verify(item => item.LoadAsync(Now, false, It.IsAny<CancellationToken>()), orderAtBroker ? Times.Never() : Times.Once());
        dispatches.Verify(item => item.RecordDispatchAttemptAsync(intent.IntentId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Makes a versioned offline screen with ranked names and its own complete-capture fingerprint.
    private static VerifiedAfterCloseScreen Verified(IReadOnlyList<string> tickers)
    {
        var members = tickers.Select((ticker, index) => new RankedScreenCandidate(ticker, index + 1, 1m)).ToArray();
        var profile = new ProfileScreenOutcome("breakout", [$"{Long.StrategyId}@{Long.SemanticVersion}"],
            members.Length, members.Length, members, ProfileHash: new string('b', 64),
            StrategyIdentities: [Long], MembershipHash: ProfileScreenOutcome.ComputeMembershipHash(members));
        var screen = new SealedAfterCloseScreen(Guid.NewGuid(), Target, Now.AddDays(-3), "succeeded", null, "receipt",
            new string('c', 64), 100, null, [profile], Source, Now.AddDays(-3).AddMinutes(1));
        return new(screen with { EvidenceHash = screen.ComputeEvidenceHash() }, null);
    }
}
