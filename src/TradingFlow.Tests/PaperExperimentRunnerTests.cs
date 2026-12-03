using System.Text.Json;
using TradingFlow.PaperExperiment;

namespace TradingFlow.Tests;

public sealed class PaperExperimentRunnerTests
{
    // Exercise the entire entry cycle with exactly the approved cash allocation and a durable restart.
    [Fact]
    public async Task Entry_SubmitsFiveTwoThousandDollarBuys_AndRestartDoesNotRepeat()
    {
        using var run = new SimulatedRun();
        run.Broker.Account = run.Broker.Account with { Cash = 10_000m, NonMarginableBuyingPower = 10_000m };

        await run.CycleAsync();
        var result = await run.CycleAsync();

        Assert.Equal("entered_or_pending", result.Status);
        Assert.Equal(run.Spec.Symbols, run.Broker.Submitted.Select(o => o.Symbol));
        Assert.All(run.Broker.Submitted, order =>
        {
            Assert.Equal("buy", order.Side);
            Assert.Equal(2_000m, order.Notional);
            Assert.Null(order.Quantity);
            Assert.InRange(order.ClientOrderId.Length, 1, 48);
        });
        Assert.Equal(5, run.Broker.Submitted.Select(o => o.ClientOrderId).Distinct().Count());
        Assert.Equal(0m, run.Broker.Account.Cash);
        Assert.Equal(5, result.Orders.Count);
    }

    // Preview performs all broker checks without creating submission state or calling a mutation.
    [Fact]
    public async Task Preview_ReadsBrokerWithoutSubmittingOrCanceling()
    {
        using var run = new SimulatedRun();
        var result = await run.CycleAsync(execute: false);

        Assert.Equal("preview", result.Status);
        Assert.Empty(run.Broker.Submitted);
        Assert.Empty(run.Broker.Canceled);
        Assert.Empty(Directory.GetFiles(run.Spec.StateDirectory, "state-*.json"));
    }

    // Any wrong account identity, inactive account or restriction stops the full cohort before a POST.
    [Theory]
    [InlineData("identity")]
    [InlineData("inactive")]
    [InlineData("account_blocked")]
    [InlineData("trading_blocked")]
    [InlineData("suspended")]
    public async Task Entry_RejectsWrongOrRestrictedAccount(string restriction)
    {
        using var run = new SimulatedRun();
        run.Broker.Account = restriction switch
        {
            "identity" => run.Broker.Account with { Id = "22222222-2222-2222-2222-222222222222" },
            "inactive" => run.Broker.Account with { Status = "INACTIVE" },
            "account_blocked" => run.Broker.Account with { AccountBlocked = true },
            "trading_blocked" => run.Broker.Account with { TradingBlocked = true },
            _ => run.Broker.Account with { TradeSuspended = true }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CycleAsync());

        Assert.Empty(run.Broker.Submitted);
        Assert.Empty(run.Broker.Canceled);
    }

    // Margin buying power cannot compensate for either cash-only capacity measure being short.
    [Theory]
    [InlineData("cash")]
    [InlineData("nonmarginable")]
    [InlineData("buyingpower")]
    public async Task Entry_RequiresEntireUnsubmittedCohortCashCapacity(string capacity)
    {
        using var run = new SimulatedRun();
        run.Broker.Account = capacity switch
        {
            "cash" => run.Broker.Account with { Cash = 9_999.99m },
            "nonmarginable" => run.Broker.Account with { NonMarginableBuyingPower = 9_999.99m },
            _ => run.Broker.Account with { BuyingPower = 9_999.99m }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CycleAsync());

        Assert.Empty(run.Broker.Submitted);
    }

    // Entry needs both the frozen opening instant and broker confirmation of a regular session.
    [Theory]
    [InlineData("before_open")]
    [InlineData("broker_closed")]
    [InlineData("after_close")]
    public async Task OutsideRegularEntryWindow_DoesNotWrite(string time)
    {
        using var run = new SimulatedRun();
        if (time == "before_open") run.Clock.UtcNow = run.Spec.Entry.AddSeconds(-1);
        if (time == "broker_closed") run.Broker.IsOpen = false;
        if (time == "after_close") run.Clock.UtcNow = run.Spec.Entry.AddHours(7);

        await run.CycleAsync();

        Assert.Empty(run.Broker.Submitted);
        Assert.Empty(run.Broker.Canceled);
    }

    // A broker-accepted POST that loses its response is recovered from disk by its original client ID.
    [Fact]
    public async Task AmbiguousAcceptedPost_RestartFindsReceiptWithoutDuplicateBuy()
    {
        using var run = new SimulatedRun();
        run.Broker.ThrowAfterNextAcceptance = true;
        await Assert.ThrowsAsync<TimeoutException>(() => run.CycleAsync());
        var accepted = Assert.Single(run.Broker.Submitted);

        var result = await run.CycleAsync();

        Assert.Equal(5, run.Broker.Submitted.Count);
        Assert.Single(run.Broker.Submitted, o => o.Symbol == accepted.Symbol);
        Assert.Contains(result.Orders, o => o.ClientOrderId == accepted.ClientOrderId && o.FilledQuantity == 20m);
    }

    // When no order reached the broker, restart retries exactly the persisted client ID.
    [Fact]
    public async Task AmbiguousUnacceptedPost_RestartRetriesSameClientId()
    {
        using var run = new SimulatedRun();
        run.Broker.ThrowBeforeNextAcceptance = true;
        await Assert.ThrowsAsync<TimeoutException>(() => run.CycleAsync());
        var attempted = Assert.Single(run.Broker.Attempts);

        await run.CycleAsync();

        Assert.Equal(attempted, run.Broker.Attempts[1]);
        Assert.Equal(5, run.Broker.Submitted.Count);
        Assert.Equal(5, run.Broker.Submitted.Select(o => o.ClientOrderId).Distinct().Count());
    }

    // Actual fractional partial fills remain the only ownership; pending entries are canceled at the boundary.
    [Fact]
    public async Task PartialEntries_AreNotToppedUp_CancelAtCutoff_AndExitActualShares()
    {
        using var run = new SimulatedRun();
        run.Broker.PartialBuyQuantity = 7.25m;
        await run.CycleAsync();
        await run.CycleAsync();
        Assert.Equal(5, run.Broker.Submitted.Count);

        run.Clock.UtcNow = run.Spec.Entry.AddMinutes(5);
        var cutoff = await run.CycleAsync();
        Assert.Equal("canceling_entries", cutoff.Status);
        Assert.Equal(5, run.Broker.Canceled.Count);
        await run.CycleAsync();
        Assert.Equal(5, run.Broker.Submitted.Count);

        run.Clock.UtcNow = run.Spec.Exit;
        var completed = await run.CycleAsync();
        Assert.Equal("completed", completed.Status);
        var sells = run.Broker.Submitted.Where(o => o.Side == "sell").ToArray();
        Assert.Equal(5, sells.Length);
        Assert.All(sells, o => Assert.Equal(7.25m, o.Quantity));
        Assert.All(sells, o => Assert.Null(o.Notional));
        Assert.Empty(run.Broker.Positions);
    }

    // Starting at or beyond the five-minute boundary permanently skips the cohort, including after restart.
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task MissedEntryCutoff_NeverCatchesUpOnAnotherSession(int minutes)
    {
        using var run = new SimulatedRun();
        run.Clock.UtcNow = run.Spec.Entry.AddMinutes(minutes);
        await run.CycleAsync();
        run.Clock.UtcNow = run.Spec.Entry.AddDays(1);
        await run.CycleAsync();
        run.Clock.UtcNow = run.Spec.Exit;
        var result = await run.CycleAsync();

        Assert.Equal("completed", result.Status);
        Assert.Empty(run.Broker.Submitted);
    }

    // Entry rechecks time for each POST, so a slow first fill cannot trigger late cohort submissions.
    [Fact]
    public async Task EntryCutoffReachedMidCycle_StopsRemainingBuys()
    {
        using var run = new SimulatedRun();
        run.Broker.AfterSubmit = () => run.Clock.UtcNow = run.Spec.Entry.AddMinutes(5);

        await run.CycleAsync();
        await run.CycleAsync();

        Assert.Single(run.Broker.Submitted);
    }

    // A foreign holding is never adopted as experiment ownership at initial entry.
    [Fact]
    public async Task Entry_RejectsPreexistingSelectedPosition()
    {
        using var run = new SimulatedRun();
        run.Broker.Positions["AAA"] = 3m;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CycleAsync());

        Assert.Empty(run.Broker.Submitted);
    }

    // Existing unrelated holdings and orders survive both cohort entry and its scheduled liquidation.
    [Fact]
    public async Task UnrelatedPositionsAndOrders_ArePreservedDuringEntryAndExit()
    {
        using var run = new SimulatedRun();
        run.Broker.Positions["OTHER"] = 3m;
        var foreign = new OrderObservation("foreign-id", "foreign-client", "OTHER", "buy", "new", 0m,
            null, 500m, null);
        run.Broker.ForeignOpenOrders.Add(foreign);

        await run.CycleAsync();
        run.Clock.UtcNow = run.Spec.Exit;
        Assert.Equal("completed", (await run.CycleAsync()).Status);

        Assert.Equal(3m, run.Broker.Positions["OTHER"]);
        Assert.Equal(foreign, Assert.Single(run.Broker.ForeignOpenOrders));
        Assert.DoesNotContain(run.Broker.Submitted, o => o.Symbol == "OTHER");
        Assert.Empty(run.Broker.Canceled);
    }

    // A same-symbol foreign order cannot be mistaken for the persisted experiment's order.
    [Fact]
    public async Task Entry_RejectsForeignOrderOnSelectedSymbol()
    {
        using var run = new SimulatedRun();
        run.Broker.ForeignOpenOrders.Add(new OrderObservation("foreign-id", "foreign-client", "AAA", "buy",
            "new", 0m, null, 500m, null));

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CycleAsync());

        Assert.Empty(run.Broker.Submitted);
        Assert.Empty(run.Broker.Canceled);
    }

    // Even after the first write gate passes, a slow final client-ID lookup can consume the entry window.
    [Theory]
    [InlineData("cutoff")]
    [InlineData("market_closed")]
    public async Task FinalLookupCrossesWriteBoundary_NoPostIsSent(string boundary)
    {
        using var run = new SimulatedRun();
        run.Broker.OnFind = () =>
        {
            if (run.Broker.ClockReads < 2) return;
            if (boundary == "cutoff") run.Clock.UtcNow = run.Spec.Entry.AddMinutes(5);
            else run.Broker.IsOpen = false;
        };

        await run.CycleAsync();

        Assert.True(run.Broker.ClockReads >= 3);
        Assert.Empty(run.Broker.Submitted);
    }

    // External same-symbol shares added after entry prevent an exit instead of being liquidated.
    [Fact]
    public async Task Exit_RefusesQuantityThatExceedsRunOwnedFills()
    {
        using var run = new SimulatedRun();
        await run.CycleAsync();
        run.Broker.Positions["AAA"] += 3m;
        run.Clock.UtcNow = run.Spec.Exit;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.CycleAsync());

        Assert.DoesNotContain(run.Broker.Submitted, o => o.Side == "sell");
        Assert.Equal(23m, run.Broker.Positions["AAA"]);
    }

    // The Dec 14 open exits once; durable completion prevents both duplicate exits and later reentry.
    [Fact]
    public async Task December14Exit_ClosesOwnedShares_AndFutureRestartNeverRepeats()
    {
        using var run = new SimulatedRun();
        await run.CycleAsync();
        run.Clock.UtcNow = run.Spec.Exit.AddSeconds(-1);
        await run.CycleAsync();
        Assert.Equal(5, run.Broker.Submitted.Count);

        run.Clock.UtcNow = run.Spec.Exit;
        Assert.Equal("completed", (await run.CycleAsync()).Status);
        Assert.Equal("completed", (await run.CycleAsync()).Status);
        run.Clock.UtcNow = run.Spec.Exit.AddDays(1);
        Assert.Equal("completed", (await run.CycleAsync()).Status);

        Assert.Equal(10, run.Broker.Submitted.Count);
        Assert.All(run.Broker.Submitted.Where(o => o.Side == "sell"), o => Assert.Equal(20m, o.Quantity));
        Assert.Empty(run.Broker.Positions);
        var report = Assert.Single(Directory.GetFiles(run.Spec.StateDirectory, "completed-*.json"));
        using var document = JsonDocument.Parse(File.ReadAllText(report));
        Assert.True(document.RootElement.GetProperty("NoStop").GetBoolean());
        Assert.All(document.RootElement.GetProperty("Symbols").EnumerateArray(),
            symbol => Assert.Equal(0m, symbol.GetProperty("RemainingShares").GetDecimal()));
    }

    // A closed broker at the scheduled exit defers all sales until regular trading is confirmed.
    [Fact]
    public async Task Exit_ClosedMarketDefersSalesUntilRegularSession()
    {
        using var run = new SimulatedRun();
        await run.CycleAsync();
        run.Clock.UtcNow = run.Spec.Exit;
        run.Broker.IsOpen = false;
        await run.CycleAsync();
        Assert.Equal(5, run.Broker.Submitted.Count);

        run.Broker.IsOpen = true;
        Assert.Equal("completed", (await run.CycleAsync()).Status);
        Assert.Equal(10, run.Broker.Submitted.Count);
    }

    // A terminal partial exit is recovered by selling only the residual shares under a new stable intent.
    [Fact]
    public async Task Exit_CanceledPartialSell_RestartSellsOnlyResidualWithoutRepeatingCompletedSymbols()
    {
        using var run = new SimulatedRun();
        await run.CycleAsync();
        run.Broker.NextSellTerminalPartialQuantity = 7m;
        run.Clock.UtcNow = run.Spec.Exit;

        Assert.Equal("exiting", (await run.CycleAsync()).Status);
        Assert.Equal(13m, run.Broker.Positions["AAA"]);
        Assert.Equal("completed", (await run.CycleAsync()).Status);
        Assert.Equal("completed", (await run.CycleAsync()).Status);

        var aaaSells = run.Broker.Submitted.Where(o => o.Side == "sell" && o.Symbol == "AAA").ToArray();
        Assert.Equal(2, aaaSells.Length);
        Assert.Equal(20m, aaaSells[0].Quantity);
        Assert.Equal(13m, aaaSells[1].Quantity);
        Assert.NotEqual(aaaSells[0].ClientOrderId, aaaSells[1].ClientOrderId);
        Assert.Equal(11, run.Broker.Submitted.Count);
        Assert.Empty(run.Broker.Positions);
    }

    private sealed class SimulatedRun : IDisposable
    {
        public RunSpec Spec { get; }
        public MutableClock Clock { get; }
        public SimulatedBroker Broker { get; }

        // Give each test a fully isolated synthetic state root and fixed New York opening instants.
        public SimulatedRun()
        {
            var state = Path.Combine(Path.GetTempPath(), "TradingFlow.PaperExperiment.Tests", Guid.NewGuid().ToString("N"));
            Spec = new RunSpec(new string('a', 64), DateTimeOffset.Parse("2026-11-30T14:30:00Z"),
                DateTimeOffset.Parse("2026-12-14T14:30:00Z"), ["AAA", "BBB", "CCC", "DDD", "EEE"],
                2_000m, "11111111-1111-1111-1111-111111111111", state);
            Clock = new MutableClock { UtcNow = Spec.Entry };
            Broker = new SimulatedBroker(Clock, Spec.ExpectedAccountId);
        }

        // Recreate the runner on every call so all continuity comes from saved state and broker observations.
        public async Task<CycleResult> CycleAsync(bool execute = true)
        {
            using var runner = new PaperExperimentRunner(Broker, Clock);
            return await runner.RunOnceAsync(Spec, execute);
        }

        // Remove only this fixture's unique synthetic state directory once all runner handles are disposed.
        public void Dispose()
        {
            var expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TradingFlow.PaperExperiment.Tests")) + Path.DirectorySeparatorChar;
            var owned = Path.GetFullPath(Spec.StateDirectory);
            if (owned.StartsWith(expectedParent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(owned))
                Directory.Delete(owned, recursive: true);
        }
    }

    private sealed class MutableClock : IExperimentClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    private sealed class SimulatedBroker(MutableClock clock, string accountId) : IPaperBroker
    {
        public AccountSnapshot Account { get; set; } = new(accountId, "ACTIVE", 100_000m, 100_000m, 100_000m, false, false, false);
        public bool IsOpen { get; set; } = true;
        public bool ThrowAfterNextAcceptance { get; set; }
        public bool ThrowBeforeNextAcceptance { get; set; }
        public decimal? PartialBuyQuantity { get; set; }
        public decimal? NextSellTerminalPartialQuantity { get; set; }
        public Action? AfterSubmit { get; set; }
        public Action? OnFind { get; set; }
        public int ClockReads { get; private set; }
        public Dictionary<string, decimal> Positions { get; } = new(StringComparer.Ordinal);
        public List<OrderObservation> ForeignOpenOrders { get; } = [];
        public List<OrderIntent> Submitted { get; } = [];
        public List<OrderIntent> Attempts { get; } = [];
        public List<string> Canceled { get; } = [];
        private readonly Dictionary<string, OrderObservation> orders = new(StringComparer.Ordinal);

        // Return a synthetic account snapshot; the fake never loads credentials or makes an HTTP request.
        public Task<AccountSnapshot> GetAccountAsync(CancellationToken cancellationToken) => Task.FromResult(Account);

        // Keep broker UTC synchronized while independently allowing the regular-hours flag to close.
        public Task<BrokerClock> GetClockAsync(CancellationToken cancellationToken)
        {
            ClockReads++;
            return Task.FromResult(new BrokerClock(clock.UtcNow, IsOpen));
        }

        // Model ordinary weekday New York sessions only for this November/December deterministic fixture.
        public Task<MarketSession?> GetSessionAsync(DateOnly date, CancellationToken cancellationToken)
        {
            MarketSession? session = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? null :
                new MarketSession(date, new DateTimeOffset(date.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero),
                    new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero));
            return Task.FromResult(session);
        }

        // All fixture symbols are active fractionable equities so execution tests isolate their intended gate.
        public Task<AssetSnapshot> GetAssetAsync(string symbol, CancellationToken cancellationToken) =>
            Task.FromResult(new AssetSnapshot(symbol, true, true, "active", "us_equity"));

        // Expose the fake ledger, including deliberate foreign shares, for ownership reconciliation.
        public Task<IReadOnlyList<PositionSnapshot>> GetPositionsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PositionSnapshot>>(Positions.Select(p => new PositionSnapshot(p.Key, p.Value)).ToArray());

        // Only live orders reserve execution until canceled or fully filled.
        public Task<IReadOnlyList<OrderObservation>> GetOpenOrdersAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OrderObservation>>(orders.Values.Where(o => o.Status is "new" or "partially_filled")
                .Concat(ForeignOpenOrders).ToArray());

        // Client-ID lookup survives runner recreation and returns an accepted order after a simulated lost response.
        public Task<OrderObservation?> FindOrderAsync(string clientOrderId, CancellationToken cancellationToken)
        {
            OnFind?.Invoke();
            return Task.FromResult(orders.GetValueOrDefault(clientOrderId));
        }

        // Emulate broker acceptance, cumulative fills, cash accounting and ambiguous failures around a POST.
        public Task<OrderObservation> SubmitOrderAsync(OrderIntent intent, CancellationToken cancellationToken)
        {
            Attempts.Add(intent);
            if (ThrowBeforeNextAcceptance)
            {
                ThrowBeforeNextAcceptance = false;
                throw new TimeoutException("Synthetic connection failure before acceptance.");
            }
            if (orders.ContainsKey(intent.ClientOrderId)) throw new InvalidOperationException("Duplicate client order POST.");
            Submitted.Add(intent);
            var partialSell = intent.Side == "sell" ? NextSellTerminalPartialQuantity : null;
            if (partialSell.HasValue) NextSellTerminalPartialQuantity = null;
            var quantity = intent.Side == "buy" ? PartialBuyQuantity ?? intent.Notional!.Value / 100m : partialSell ?? intent.Quantity!.Value;
            var price = intent.Side == "buy" ? 100m : 101m;
            var status = partialSell.HasValue ? "canceled" : intent.Side == "buy" && PartialBuyQuantity.HasValue ? "partially_filled" : "filled";
            var order = new OrderObservation($"order-{Submitted.Count}", intent.ClientOrderId, intent.Symbol,
                intent.Side, status, quantity, price, intent.Notional, intent.Quantity);
            orders.Add(intent.ClientOrderId, order);
            var signedQuantity = intent.Side == "buy" ? quantity : -quantity;
            Positions[intent.Symbol] = Positions.GetValueOrDefault(intent.Symbol) + signedQuantity;
            if (Positions[intent.Symbol] == 0) Positions.Remove(intent.Symbol);
            var cashMovement = signedQuantity * price;
            Account = Account with { Cash = Account.Cash - cashMovement,
                NonMarginableBuyingPower = Account.NonMarginableBuyingPower - cashMovement,
                BuyingPower = Account.BuyingPower - cashMovement };
            AfterSubmit?.Invoke();
            if (ThrowAfterNextAcceptance)
            {
                ThrowAfterNextAcceptance = false;
                throw new TimeoutException("Synthetic response loss after broker acceptance.");
            }
            return Task.FromResult(order);
        }

        // A cancel preserves cumulative partial fills and becomes visible on the following reconciliation.
        public Task CancelOrderAsync(string orderId, CancellationToken cancellationToken)
        {
            Canceled.Add(orderId);
            var order = orders.Values.Single(o => o.Id == orderId);
            orders[order.ClientOrderId] = order with { Status = "canceled" };
            return Task.CompletedTask;
        }
    }
}
