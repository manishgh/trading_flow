using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Tests;

public sealed class CohortPaperExecutionEngineTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"tf-cohort-paper-{Guid.NewGuid():N}");
    private static readonly string AccountId = "a2f2e069-9dc3-48b9-ada5-6aa25526c38d";
    private readonly EntryAdmissionControl admission = new();
    private readonly FixedLossCheck lossCheck = new();
    // The S&P part as it was while it still got a list, for the rules both parts share.
    private static readonly CohortSleeveConfig BuyingSp500 = CohortPaperOptions.DefaultSleeves[0] with { AllowNewEntries = true };
    private static readonly DateOnly MonDec14 = new(2026, 12, 14);
    private static readonly DateTimeOffset OpenUtc = new(2026, 12, 14, 14, 30, 0, TimeSpan.Zero); // 09:30 NY
    private static readonly DateTimeOffset CloseUtc = new(2026, 12, 14, 21, 0, 0, TimeSpan.Zero); // 16:00 NY

    public void Dispose()
    {
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
    }

    // A filled entry can still identify its active stop even with closed sibling legs in the response.
    [Theory]
    [InlineData("filled")]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("rejected")]
    [InlineData("replaced")]
    public void OpenOrders_KeepsActiveLegAndParentIdentityButOmitsTerminalOrders(string terminalStatus)
    {
        using var response = JsonDocument.Parse($$"""
            [{
              "id": "entry-id", "client_order_id": "entry-client", "symbol": "AAPL", "side": "buy", "status": "filled",
              "legs": [
                { "id": "closed-leg", "symbol": "AAPL", "side": "sell", "status": "{{terminalStatus}}" },
                { "id": "live-stop", "symbol": "AAPL", "side": "sell", "status": "new", "type": "stop", "qty": "10", "stop_price": "98" }
              ]
            }]
            """);

        var stop = Assert.Single(AlpacaCohortPaperBroker.ParseOpenOrders(response.RootElement));

        Assert.Equal("live-stop", stop.OrderId);
        Assert.Equal("entry-id", stop.ParentOrderId);
        Assert.Equal("entry-client", stop.ParentClientOrderId);
        Assert.Equal(10m, stop.RequestedQuantity);
    }

    [Fact]
    public void ClassifyMarketWindow_BlocksBefore0945NyAndAfter1545Ny()
    {
        var session = new CohortMarketSession(MonDec14, OpenUtc, CloseUtc);

        var (wClosed, canClosed) = CohortPaperExecutionEngine.ClassifyMarketWindow(
            new CohortBrokerClock(OpenUtc.AddMinutes(-5), false, OpenUtc, CloseUtc), session, 15, 15);
        Assert.False(canClosed);
        Assert.Equal("closed_monitoring_only", wClosed);

        var (wBuf, canBuf) = CohortPaperExecutionEngine.ClassifyMarketWindow(
            new CohortBrokerClock(OpenUtc.AddMinutes(14), true, OpenUtc, CloseUtc), session, 15, 15);
        Assert.False(canBuf);
        Assert.Equal("opening_settlement_buffer_0930_0945", wBuf);

        var (wExec, canExec) = CohortPaperExecutionEngine.ClassifyMarketWindow(
            new CohortBrokerClock(OpenUtc.AddMinutes(15), true, OpenUtc, CloseUtc), session, 15, 15);
        Assert.True(canExec);
        Assert.Equal("regular_execution_window", wExec);

        var (wCut, canCut) = CohortPaperExecutionEngine.ClassifyMarketWindow(
            new CohortBrokerClock(CloseUtc.AddMinutes(-15), true, OpenUtc, CloseUtc), session, 15, 15);
        Assert.False(canCut);
        Assert.Equal("closing_cutoff", wCut);
    }

    [Fact]
    public async Task RunCycle_At0945Ny_SubmitsWholeShareCollaredOtoLimitBuysAndEnforcesAllGuards()
    {
        var nowUtc = OpenUtc.AddMinutes(16); // 09:46 NY
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Quotes =
            {
                ["MSTR"] = new("MSTR", 199.90m, 200.00m, nowUtc.AddSeconds(-5)), // clean: gap 0%, limit 200.40
                ["GAPUP"] = new("GAPUP", 105.90m, 106.10m, nowUtc.AddSeconds(-5)), // +6% chase -> skip
                ["GAPDN"] = new("GAPDN", 93.90m, 94.10m, nowUtc.AddSeconds(-5)),   // -6% adverse -> skip
                ["CONFLICT"] = new("CONFLICT", 50.00m, 50.10m, nowUtc.AddSeconds(-5))
            },
            Positions = { new("CONFLICT", 10m, 500m, 50m, 0m) }
        };

        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["midcap_liquid"] = MakeShortlist("midcap_liquid",
                [
                    MakeCand("MSTR", "BUY", refClose: 200m, atrPct: 0.03m, dtc: 4.2m),
                    MakeCand("GAPUP", "BUY", refClose: 100m, atrPct: 0.03m, dtc: 3.0m),
                    MakeCand("GAPDN", "BUY", refClose: 100m, atrPct: 0.03m, dtc: 3.0m),
                    MakeCand("HIGH_DTC", "BUY", refClose: 50m, atrPct: 0.03m, dtc: 12.5m, dtcVeto: true),
                    MakeCand("EARN_BIN", "AVOID_OVERNIGHT_BINARY", refClose: 80m, atrPct: 0.03m, dtc: 2.0m, overnightEarn: true),
                    MakeCand("CONFLICT", "BUY", refClose: 50m, atrPct: 0.03m, dtc: 2.0m)
                ])
            }
        };

        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[1]]);
        var store = new CohortPaperStateStore(tempDir);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var status = await engine.RunCycleAsync(CancellationToken.None);

        var submitted = Assert.Single(broker.SubmittedOrders);
        Assert.Equal("MSTR", submitted.Symbol);
        Assert.Equal("buy", submitted.Side);
        Assert.Equal(200.40m, submitted.LimitPrice); // 200.00 * 1.0020
        Assert.Equal(16, submitted.WholeQuantity);   // floor(3333.33 / 200.40) = 16 whole shares
        Assert.NotNull(submitted.AttachedStopLossPrice);
        Assert.True(submitted.AttachedStopLossPrice < submitted.LimitPrice);

        var sleeve = Assert.Single(status.Sleeves);
        Assert.Contains(sleeve.Actions, a => a.Symbol == "GAPUP" && a.Reason.Contains("chase_gap_guard"));
        Assert.Contains(sleeve.Actions, a => a.Symbol == "GAPDN" && a.Reason.Contains("adverse_gap_guard"));
        Assert.Contains(sleeve.Actions, a => a.Symbol == "HIGH_DTC" && a.Reason.Contains("finra_dtc_veto"));
        Assert.Contains(sleeve.Actions, a => a.Symbol == "CONFLICT" && a.Reason.Contains("foreign_open_position_conflict"));

        // Second poll while MSTR buy order is still open/unfilled must preserve lot & never double-submit
        broker.OpenOrders.Add(new("ord-1", submitted.ClientOrderId, "MSTR", "buy", "limit", "oto", "new", 16m, 0m, null, 200.40m, null));
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Single(broker.SubmittedOrders);
        Assert.Single(store.Load().Sleeves["midcap_liquid"].Lots);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunCycle_MacroStress_CancelsOnlyAnOwnedStopBeforeSelling(bool ownedStop)
    {
        var nowUtc = OpenUtc.AddMinutes(20); // 09:50 NY
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        initialState.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500",
            Lots = [new CohortHeldLot("CEG", 15, new DateOnly(2026, 12, 10), 200m, 180m, "TFCOH-SP5-20261210-CEG-B0", false)],
            Orders = [new("TFCOH-SP5-20261210-CEG-B0", "recorded-entry", "CEG", "buy", 15, 200m, 180m, "entry", new(2026, 12, 10), nowUtc)]
        };
        store.Save(initialState);

        var stopUuid = Guid.NewGuid().ToString();
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("CEG", 15m, 3000m, 200m, 0m) },
            OpenOrders =
            {
                new CohortOrderSnapshot(stopUuid, "stop-leg-1", "CEG", "sell", "stop", "oto", "new", 15m, 0m, null, null, 180m)
                {
                    ParentClientOrderId = ownedStop ? "TFCOH-SP5-20261210-CEG-B0" : null,
                    ParentOrderId = ownedStop ? "recorded-entry" : null
                }
            },
            Quotes =
            {
                ["CEG"] = new("CEG", 200.00m, 200.10m, nowUtc.AddSeconds(-4)),
                ["SPY"] = new("SPY", 600.00m, 600.10m, nowUtc.AddSeconds(-4))
            }
        };

        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)])
            },
            Monitors =
            {
                ["sp500"] = new CohortMonitorResult("sp500", "available", null, "2026-12-11", "2026-12-14",
                    CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64),
                    new CohortMacroRegime("2026-12-11", false, true, true, null),
                [
                    new CohortMonitorItem("CEG", "monitored", true, "2026-12-10", "ticker:CEG", "Utilities",
                        200m, 0.025m, 100_000_000m, -0.05m, 0.04m, false, true, 1.5m, false, false, null,
                        null, null, "SELL_MACRO_PANIC", "VIX backwardation panic", [], false)
                ])
            }
        };

        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        // Cycle 1: Cancels protective stop and submits collared Day Limit Sell on CEG
        var firstCycle = await engine.RunCycleAsync(CancellationToken.None);
        if (!ownedStop)
        {
            Assert.Empty(broker.CanceledOrderIds);
            Assert.Empty(broker.SubmittedOrders);
            Assert.Contains("open sell ownership unresolved", Assert.Single(Assert.Single(firstCycle.Sleeves).Actions).Reason);
            return;
        }
        Assert.Contains(stopUuid, broker.CanceledOrderIds);
        var sell = Assert.Single(broker.SubmittedOrders);
        Assert.Equal("sell", sell.Side);
        Assert.Equal("CEG", sell.Symbol);
        Assert.Equal(15, sell.WholeQuantity);
        Assert.Equal(199.50m, sell.LimitPrice); // 200.00 * (1 - 0.0025)

        // Cycle 2: After CEG sell fills flat at the broker, sleeve parks in SPY
        broker.MarkOrderFilled(sell.ClientOrderId, 15m);
        broker.Positions.Clear();
        broker.OpenOrders.Clear();
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal(2, broker.SubmittedOrders.Count);
        var spyBuy = broker.SubmittedOrders[1];
        Assert.Equal("SPY", spyBuy.Symbol);
        Assert.Equal("buy", spyBuy.Side);
        Assert.Null(spyBuy.AttachedStopLossPrice);
        Assert.True(spyBuy.WholeQuantity > 0);
    }

    [Theory]
    [InlineData(false, "2026-12-11", true, "entry_session_blocked")]
    [InlineData(false, "2026-12-15", true, "entry_session_blocked")]
    [InlineData(true, "2026-12-11", true, "entry_session_blocked")]
    [InlineData(true, "2026-12-14", false, "other_model")]
    [InlineData(false, "2026-12-14", false, "other_model")]
    [InlineData(true, "2026-12-14", null, "other_model")]
    public async Task RunCycle_RejectsStockAndDefensiveBuysWithoutCurrentSessionAndApprovedModel(
        bool stress, string intendedSession, bool? approvedModel, string blockedState)
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Quotes =
            {
                ["AAPL"] = new("AAPL", 199.90m, 200.00m, nowUtc),
                ["SPY"] = new("SPY", 600.00m, 600.10m, nowUtc)
            }
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["sp500"] = MakeShortlist("sp500", [MakeCand("AAPL", "BUY", refClose: 200m, vixBack: stress)])
                    with { IntendedEntryDate = intendedSession, BundleManifestSha256 = approvedModel is { } approved ? new string(approved ? 'b' : 'c', 64) : null }
            }
        };
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir),
            admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var result = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(blockedState, Assert.Single(result.Sleeves).State);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.CanceledOrderIds);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task RunCycle_DryRunOrClosedExchangeDoesNotWriteBrokerOrders(bool dryRun, bool isOpen)
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var broker = new FakeCohortBroker(nowUtc, isOpen, AccountId)
        {
            Quotes = { ["AAPL"] = new("AAPL", 199.90m, 200.00m, nowUtc) }
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists = { ["sp500"] = MakeShortlist("sp500", [MakeCand("AAPL", "BUY", refClose: 200m)]) }
        };
        var opts = MakeOptions(dryRun, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir),
            admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var result = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal("planned", Assert.Single(Assert.Single(result.Sleeves).Actions).Status);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.CanceledOrderIds);
    }

    [Theory]
    [InlineData("new", 15, true, true)]
    [InlineData("held", 15, true, false)]
    [InlineData("new", 14, true, false)]
    [InlineData("new", 16, true, false)]
    [InlineData("new", 15, false, false)]
    public async Task RunCycle_StockBuyRequiresExactLiveProtectionForExistingNonDefensiveLots(
        string stopStatus, int stopQuantity, bool linked, bool shouldBuy)
    {
        const string entryId = "TFCOH-MID-20261210-CEG-B0";
        const string brokerEntryId = "recorded-entry";
        var nowUtc = OpenUtc.AddMinutes(20);
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        var entryDate = new DateOnly(2026, 12, 10);
        initialState.Sleeves["midcap_liquid"] = new CohortSleeveState
        {
            Cohort = "midcap_liquid",
            Lots = [new("CEG", 15, entryDate, 200m, 180m, entryId, false)],
            Orders = [new(entryId, brokerEntryId, "CEG", "buy", 15, 200m, 180m, "entry", entryDate, nowUtc)]
        };
        store.Save(initialState);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("CEG", 15m, 3000m, 200m, 0m) },
            OpenOrders =
            {
                new CohortOrderSnapshot(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "CEG", "sell", "stop", "oto",
                    stopStatus, stopQuantity, 0m, null, null, 180m)
                {
                    ParentOrderId = linked ? brokerEntryId : null,
                    ParentClientOrderId = linked ? entryId : null
                }
            },
            Quotes = { ["AAPL"] = new("AAPL", 199.90m, 200.00m, nowUtc) }
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists = { ["sp500"] = MakeShortlist("sp500", [MakeCand("AAPL", "BUY", refClose: 200m)]) }
        };
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store,
            admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var result = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(shouldBuy ? 1 : 0, broker.SubmittedOrders.Count);
        Assert.Equal(shouldBuy ? "active" : "protection_blocked", Assert.Single(result.Sleeves).State);
        Assert.Empty(broker.CanceledOrderIds);
    }

    [Fact]
    public async Task RunCycle_FailsClosedOnAccountMismatch()
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, "wrong-account-id");
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500, CohortPaperOptions.DefaultSleeves[1]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, new FakeCohortSignalSource(), new CohortPaperStateStore(tempDir),
            admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunCycleAsync(CancellationToken.None));
        Assert.Empty(broker.SubmittedOrders);
        Assert.Equal("COHORT_PAPER_CHECK_FAILED", Assert.Single(admission.GetSnapshot().Blocks).Code);
    }

    // The automatic buyer obeys the same block as every other buy, and resumes by itself once the block is gone.
    [Fact]
    public async Task RunCycle_SiteEntryBlock_StopsBuysUntilCleared()
    {
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m));
        admission.Block("account_reconciliation", "RECONCILE_MISMATCH", "one difference", OpenUtc);

        var blocked = await engine.RunCycleAsync(CancellationToken.None);

        var sleeve = Assert.Single(blocked.Sleeves);
        Assert.Equal("entries_blocked", sleeve.State);
        Assert.Contains("RECONCILE_MISMATCH", sleeve.Detail);
        Assert.Empty(broker.SubmittedOrders);

        admission.Clear("account_reconciliation");
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal("MSTR", Assert.Single(broker.SubmittedOrders).Symbol);
    }

    // A reached loss limit stops the buy without recording it; a sale does not ask the limits.
    [Fact]
    public async Task RunCycle_LossLimitReached_StopsBuysButNotSales()
    {
        lossCheck.Refusal = "Daily loss 2.10% reached its 2.00% limit.";
        var (engine, broker, store) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m));

        var status = await engine.RunCycleAsync(CancellationToken.None);

        var buy = Assert.Single(Assert.Single(status.Sleeves).Actions, a => a.Symbol == "MSTR");
        Assert.Equal("blocked", buy.Status);
        Assert.Contains("Daily loss 2.10%", buy.Reason);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Equal("ABNB", Assert.Single(store.Load().Sleeves["midcap_liquid"].Lots).Symbol);

        var (selling, sellBroker, _) = HeldAbnbSetup(OwnAbnbStop(), sellSignal: "SELL_TECHNICAL");
        await selling.RunCycleAsync(CancellationToken.None);
        Assert.Equal(("sell", "ABNB"), (sellBroker.SubmittedOrders.Single().Side, sellBroker.SubmittedOrders.Single().Symbol));
    }

    // Alpaca starts the attached stop only after the whole buy: cancel an old open rest, then protect the bought shares.
    [Theory]
    [InlineData(4, false)]
    [InlineData(6, true)]
    public async Task RunCycle_PartlyFilledBuy_IsEndedAfterFiveMinutesAndGetsAStop(int minutesLater, bool ended)
    {
        var (engine, broker, store) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m), out var clock);
        await engine.RunCycleAsync(CancellationToken.None);
        var buy = Assert.Single(broker.SubmittedOrders);
        var index = broker.OpenOrders.FindIndex(order => order.ClientOrderId == buy.ClientOrderId);
        broker.OpenOrders[index] = broker.OpenOrders[index] with { Status = "partially_filled", FilledQuantity = 3m };
        broker.Positions.Add(new("MSTR", 3m, 600m, 200m, 0m));
        clock.UtcNow = clock.UtcNow.AddMinutes(minutesLater);

        var waiting = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Contains("partially filled", waiting.Summary);
        Assert.Equal(ended ? 1 : 0, broker.CanceledOrderIds.Count);
        Assert.Empty(broker.SubmittedStopOrders);
        if (!ended) return;

        // Alpaca ends the attached stop, which never started, together with the rest of the buy.
        var canceled = broker.OrderHistory.Single(order => order.ClientOrderId == buy.ClientOrderId);
        broker.OrderHistory[broker.OrderHistory.IndexOf(canceled)] = canceled with
        {
            Legs = canceled.Legs.Select(leg => leg with { Status = "canceled" }).ToArray()
        };
        await engine.RunCycleAsync(CancellationToken.None);
        var stop = Assert.Single(broker.SubmittedStopOrders);
        Assert.Equal(("MSTR", 3, buy.AttachedStopLossPrice), (stop.Symbol, stop.WholeQuantity, (decimal?)stop.StopPrice));

        Assert.DoesNotContain("MSTR", (await engine.RunCycleAsync(CancellationToken.None)).Summary);
        Assert.Equal(3, store.Load().Sleeves["midcap_liquid"].Lots.Single(lot => lot.Symbol == "MSTR").Quantity);
        Assert.Single(broker.SubmittedStopOrders);
    }

    // A cancel without an answer leaves only that stock open; the check goes on and asks again at the next one.
    [Fact]
    public async Task RunCycle_CancelOfARestWithoutAnswer_DoesNotEndTheCheck()
    {
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m), out var clock);
        await engine.RunCycleAsync(CancellationToken.None);
        var index = broker.OpenOrders.FindIndex(order => order.ClientOrderId == Assert.Single(broker.SubmittedOrders).ClientOrderId);
        broker.OpenOrders[index] = broker.OpenOrders[index] with { Status = "partially_filled", FilledQuantity = 3m };
        broker.Positions.Add(new("MSTR", 3m, 600m, 200m, 0m));
        clock.UtcNow = clock.UtcNow.AddMinutes(6);
        broker.CancelException = new HttpRequestException("timeout", null, HttpStatusCode.GatewayTimeout);

        Assert.Contains("partially filled", (await engine.RunCycleAsync(CancellationToken.None)).Summary);
        broker.CancelException = null;
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Single(broker.CanceledOrderIds);
    }

    // A sale without an answer that Alpaca still does not know after two minutes never arrived: the stop comes back, once.
    [Fact]
    public async Task RunCycle_SaleThatNeverArrived_GetsItsStopBackAndIsNotSentAgainToday()
    {
        var (engine, broker, _) = HeldAbnbSetup(OwnAbnbStop(), out var clock, sellSignal: "SELL_TECHNICAL");
        broker.NextSellException = new HttpRequestException("timeout", null, HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.RunCycleAsync(CancellationToken.None));

        Assert.Contains("awaiting broker evidence", (await engine.RunCycleAsync(CancellationToken.None)).Summary);
        clock.UtcNow = clock.UtcNow.AddMinutes(3);
        await engine.RunCycleAsync(CancellationToken.None);
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(15, Assert.Single(broker.SubmittedStopOrders).WholeQuantity);
        Assert.DoesNotContain(broker.SubmittedOrders, order => order.Side == "sell");
        Assert.True(admission.GetSnapshot().EntriesAllowed);
    }

    // Shares sold by hand leave the lot only when Alpaca's finished orders explain the whole gap.
    [Theory]
    [InlineData(5, 10, true)]
    [InlineData(4, 10, false)]
    [InlineData(15, 0, true)]
    public async Task RunCycle_SharesSoldByHand_AreTakenOffTheLot(int soldByHand, int held, bool explained)
    {
        var (engine, broker, store) = HeldAbnbSetup(held == 0 ? null : MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", held),
            entryDate: new DateOnly(2026, 12, 14));
        broker.Positions.Clear();
        if (held > 0) broker.Positions.Add(new("ABNB", held, 180m * held, 185.56m, 0m));
        broker.OrderHistory.Add(new CohortOrderSnapshot(Guid.NewGuid().ToString(), "sold-by-hand", "ABNB", "sell", "market", "simple",
            "filled", soldByHand, soldByHand, 180m, null, null));

        var first = await engine.RunCycleAsync(CancellationToken.None);
        await engine.RunCycleAsync(CancellationToken.None);

        var lots = store.Load().Sleeves["midcap_liquid"].Lots.Where(lot => lot.Symbol == "ABNB").ToArray();
        Assert.Equal(explained, admission.GetSnapshot().EntriesAllowed);
        Assert.Equal(!explained, first.Summary.Contains("recorded fills account for 15 shares, broker reports 10"));
        Assert.Equal(explained ? held : 15, lots.Sum(lot => lot.Quantity));
    }

    // The same for a new buy, whose share count comes from its own fills and whose attached stop ended by the sale by hand.
    [Fact]
    public async Task RunCycle_TrackedSharesSoldByHand_AreTakenOffTheLot()
    {
        var (engine, broker, store) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m), out _);
        await engine.RunCycleAsync(CancellationToken.None);
        var buy = Assert.Single(broker.SubmittedOrders);
        broker.OpenOrders.RemoveAll(order => order.ClientOrderId == buy.ClientOrderId);
        var index = broker.OrderHistory.FindIndex(order => order.ClientOrderId == buy.ClientOrderId);
        var bought = broker.OrderHistory[index];
        broker.OrderHistory[index] = bought with
        {
            Status = "filled", FilledQuantity = bought.RequestedQuantity,
            Legs = bought.Legs.Select(leg => leg with { Status = "canceled" }).ToArray()
        };
        broker.OrderHistory.Add(new CohortOrderSnapshot(Guid.NewGuid().ToString(), "sold-by-hand", "MSTR", "sell", "market", "simple",
            "filled", bought.RequestedQuantity, bought.RequestedQuantity, 199m, null, null));

        await engine.RunCycleAsync(CancellationToken.None);
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.DoesNotContain(store.Load().Sleeves["midcap_liquid"].Lots, lot => lot.Symbol == "MSTR");
        Assert.Single(broker.SubmittedOrders);
        Assert.Empty(broker.SubmittedStopOrders);
    }

    // A block that appears after the cycle's own look still stops the order, without recording a purchase.
    [Fact]
    public async Task RunCycle_BlockRaisedDuringTheCycle_SkipsTheBuyWithoutRecordingIt()
    {
        var (engine, broker, store) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m));
        broker.OnQuote = () => admission.Block("alpaca_order_stream", "ORDER_STREAM_DISCONNECTED", "stream lost", OpenUtc);

        var status = await engine.RunCycleAsync(CancellationToken.None);

        var action = Assert.Single(Assert.Single(status.Sleeves).Actions, a => a.Symbol == "MSTR");
        Assert.Equal("blocked", action.Status);
        Assert.Contains("ORDER_STREAM_DISCONNECTED", action.Reason);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Equal("ABNB", Assert.Single(store.Load().Sleeves["midcap_liquid"].Lots).Symbol);
    }

    // A short block must not give the first candidate's slot to a lower-ranked stock.
    [Fact]
    public async Task RunCycle_ShortBlock_DoesNotBuyALowerRankedStockInstead()
    {
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m), secondCandidate: "CEG");
        var quotes = 0;
        broker.OnQuote = () =>
        {
            if (quotes++ == 0) admission.Block("protection", "BROKER_SIDE_PROTECTION_NOT_READY", "being checked", OpenUtc);
            else admission.Clear("protection");
        };

        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Empty(broker.SubmittedOrders);

        admission.Clear("protection");
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal(["MSTR", "CEG"], broker.SubmittedOrders.Select(order => order.Symbol));
    }

    // Buying waits for the first check after a start, and a failed check stops blocking once a later one succeeds.
    [Fact]
    public async Task HoldingsBlock_LastsUntilACheckSucceeds()
    {
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m));
        engine.BlockEntriesUntilHoldingsChecked();
        Assert.Equal("COHORT_PAPER_NOT_CHECKED", Assert.Single(admission.GetSnapshot().Blocks).Code);

        broker.OnPositions = () => throw new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests);
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.RunCycleAsync(CancellationToken.None));
        Assert.Equal("COHORT_PAPER_CHECK_FAILED", Assert.Single(admission.GetSnapshot().Blocks).Code);

        broker.OnPositions = null;
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.True(admission.GetSnapshot().EntriesAllowed);
    }

    // Shares without any stop are reported to the main protection check after two looks, until a stop covers them.
    [Fact]
    public async Task RunCycle_SharesWithoutAStop_AreReportedAfterTwoLooks()
    {
        var (engine, broker, store) = HeldAbnbSetup(stop: null);
        var ledger = new CohortPaperIsolatedSleeveLedger(store, MakeOptions(false, [CohortPaperOptions.DefaultSleeves[1]]));

        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Empty(ledger.GetSymbolsWithoutSleeveStop());
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains("ABNB", ledger.GetSymbolsWithoutSleeveStop());
        Assert.Contains("ABNB", ledger.GetSelfCheckedSymbols());

        broker.OpenOrders.Add(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m));
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Empty(ledger.GetSymbolsWithoutSleeveStop());
        Assert.True(admission.GetSnapshot().EntriesAllowed);
    }

    // A refused buy leaves no phantom stock behind that would block the whole site.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RunCycle_RefusedBuy_LeavesNoLotAndNoBlock(HttpStatusCode refusal)
    {
        var (engine, broker, store) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m));
        broker.NextBuyException = new HttpRequestException("refused", null, refusal);

        await engine.RunCycleAsync(CancellationToken.None);
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal("ABNB", Assert.Single(store.Load().Sleeves["midcap_liquid"].Lots).Symbol);
        Assert.True(admission.GetSnapshot().EntriesAllowed);
    }

    // A stop Alpaca refused, or never answered, is sent again; until then the shares are reported as unprotected.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 0)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    public async Task RunCycle_StopNotPlaced_IsSentAgain(HttpStatusCode answer, int minutesLater)
    {
        var (engine, broker, store) = HeldAbnbSetup(stop: null, clock: out var clock);
        broker.Positions.Clear();
        await engine.RunCycleAsync(CancellationToken.None);
        var entry = Assert.Single(broker.SubmittedOrders);
        broker.MarkOtoEntryFilledWithExpiredDayStop(entry.ClientOrderId, entry.WholeQuantity);
        broker.Positions.Add(new("MSTR", entry.WholeQuantity, entry.WholeQuantity * 200m, 200m, 0m));
        broker.NextStopException = new HttpRequestException("not placed", null, answer);

        await Record.ExceptionAsync(() => engine.RunCycleAsync(CancellationToken.None));
        Assert.Empty(broker.SubmittedStopOrders);
        Assert.False(admission.GetSnapshot().EntriesAllowed);

        clock.UtcNow = clock.UtcNow.AddMinutes(minutesLater);
        await engine.RunCycleAsync(CancellationToken.None);
        var stop = Assert.Single(broker.SubmittedStopOrders);
        Assert.Equal(("MSTR", entry.WholeQuantity), (stop.Symbol, stop.WholeQuantity));
        Assert.Empty(store.SymbolsWithoutStop);

        await engine.RunCycleAsync(CancellationToken.None);
        Assert.True(admission.GetSnapshot().EntriesAllowed);
    }

    // Alpaca writes class shares with a dot and the recorded lots use a dash; the main check must recognise both.
    [Fact]
    public void SelfCheckedSymbols_ContainBothSpellingsOfClassShares()
    {
        var store = new CohortPaperStateStore(tempDir);
        var state = new CohortPaperStateDocument();
        state.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500", Lots = [new("BRK-B", 3, new(2026, 12, 14), 500m, 460m, "entry", false)]
        };
        store.Save(state);

        var symbols = new CohortPaperIsolatedSleeveLedger(store, MakeOptions(false, [BuyingSp500]))
            .GetSelfCheckedSymbols();

        Assert.Contains("BRK-B", symbols);
        Assert.Contains("BRK.B", symbols);
    }

    // A site block concerns new buys only; a sale the monitor asks for still goes out.
    [Fact]
    public async Task RunCycle_SiteEntryBlock_StillSells()
    {
        var entryId = "TFCOH-MID-20261211-ABNB-B0";
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("own-leg", 15m) with
        {
            StopPrice = 167.70m, TimeInForce = "day", ParentOrderId = "abnb-entry", ParentClientOrderId = entryId
        }, sellSignal: "SELL_NEGATIVE_NEWS");
        admission.Block("account_reconciliation", "RECONCILE_MISMATCH", "one difference", OpenUtc);

        await engine.RunCycleAsync(CancellationToken.None);

        var sale = Assert.Single(broker.SubmittedOrders);
        Assert.Equal(("ABNB", "sell"), (sale.Symbol, sale.Side));
    }

    // The main check's lasting stop counts as protection only while it is live and covers exactly the lot.
    [Theory]
    [InlineData("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15, "new", true)]
    [InlineData("BACKSTOP-S-ABNB-20261211-001-aed09a85", 14, "new", false)]
    [InlineData("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15, "held", false)]
    [InlineData("someone-elses-stop", 15, "new", false)]
    public async Task RunCycle_LastingTradingFlowStop_ProtectsAnExistingLot(
        string clientOrderId, int shares, string status, bool accepted)
    {
        var (engine, broker, _) = HeldAbnbSetup(MakeStop(clientOrderId, shares, status));

        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(accepted, admission.GetSnapshot().EntriesAllowed);
        Assert.Equal(accepted ? 1 : 0, broker.SubmittedOrders.Count);
        Assert.Empty(broker.SubmittedStopOrders);
        Assert.Empty(broker.CanceledOrderIds);
    }

    // The main check's stop is not the buyer's to cancel, so a sell signal leaves the lot to that stop.
    [Fact]
    public async Task RunCycle_LastingTradingFlowStop_IsNeverCanceledForASellSignal()
    {
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("BACKSTOP-S-ABNB-20261211-001-aed09a85", 15m),
            sellSignal: "SELL_NEGATIVE_NEWS");

        await engine.RunCycleAsync(CancellationToken.None);

        Assert.DoesNotContain(broker.SubmittedOrders, order => order.Side == "sell");
        Assert.Empty(broker.CanceledOrderIds);
    }

    // A stock sold by hand must not block buying forever; a same-day gap may still be a late broker answer.
    [Theory]
    [InlineData(11, true)]
    [InlineData(14, false)]
    public async Task RunCycle_LotGoneAtBroker_IsDroppedOnlyAfterItsEntrySession(int entryDay, bool dropped)
    {
        var (engine, broker, store) = HeldAbnbSetup(stop: null, entryDate: new DateOnly(2026, 12, entryDay));
        broker.Positions.Clear();

        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(!dropped, store.Load().Sleeves["midcap_liquid"].Lots.Any(lot => lot.Symbol == "ABNB"));
        Assert.Equal(dropped, admission.GetSnapshot().EntriesAllowed);
    }

    // Only running automation takes a stock out of the main check; otherwise the main check keeps covering it.
    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    public void SelfCheckedSymbols_RequireRunningAutomationForThatSleeve(
        bool enabled, bool dryRun, bool sleeveEnabled, bool expected)
    {
        var (_, _, store) = HeldAbnbSetup(stop: null);
        var options = MakeOptions(dryRun, [CohortPaperOptions.DefaultSleeves[1] with { Enabled = sleeveEnabled }]) with
        {
            Enabled = enabled
        };
        var ledger = new CohortPaperIsolatedSleeveLedger(store, options);

        Assert.Equal(expected, ledger.GetSelfCheckedSymbols().Contains("ABNB"));
        Assert.Contains("ABNB", ledger.GetOwnedSymbols());
    }

    [Theory]
    [InlineData("current", true, "other_model")]
    [InlineData("stale", false, "sell_check_unknown")]
    [InlineData("historical", false, "sell_check_unknown")]
    [InlineData("different_manifest", false, "sell_check_unknown")]
    [InlineData("retrospective", false, "entry_session_blocked")]
    // Hold ownership fixed so each case isolates whether the monitor can authorize this exit.
    public async Task RunCycle_BlocksBuyFromAnotherModelAndRequiresCurrentProspectiveExitEvidence(
        string evidence, bool shouldSell, string expectedState)
    {
        var nowUtc = OpenUtc.AddMinutes(20); // 09:50 NY
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        initialState.Sleeves["midcap_liquid"] = new CohortSleeveState
        {
            Cohort = "midcap_liquid",
            Lots = [new CohortHeldLot("BADNEWS", 20, new DateOnly(2026, 12, 10), 100m, 90m, "TFCOH-MID-20261210-BADNEWS-B0", false)],
            Orders = [new("TFCOH-MID-20261210-BADNEWS-B0", "badnews-entry", "BADNEWS", "buy",
                20, 100m, 90m, "entry", new(2026, 12, 10), nowUtc)]
        };
        store.Save(initialState);

        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("BADNEWS", 20m, 2000m, 100m, 0m) },
            OpenOrders =
            {
                new CohortOrderSnapshot("badnews-stop", "badnews-leg", "BADNEWS", "sell", "stop", "oto",
                    "new", 20m, 0m, null, null, 90m)
                {
                    ParentClientOrderId = "TFCOH-MID-20261210-BADNEWS-B0",
                    ParentOrderId = "badnews-entry", TimeInForce = "day"
                }
            },
            Quotes =
            {
                ["BADNEWS"] = new("BADNEWS", 100.00m, 100.10m, nowUtc.AddSeconds(-4)),
                ["MSTR"] = new("MSTR", 199.90m, 200.00m, nowUtc.AddSeconds(-4))
            }
        };

        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["midcap_liquid"] = MakeShortlist("midcap_liquid",
                    [MakeCand("MSTR", "BUY", refClose: 200m, atrPct: 0.03m, dtc: 3.0m)]) with { BundleManifestSha256 = new string('c', 64) }
            },
            Monitors =
            {
                ["midcap_liquid"] = new CohortMonitorResult("midcap_liquid", "available", null, "2026-12-11", "2026-12-14",
                    CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64),
                    new CohortMacroRegime("2026-12-11", false, false, true, null),
                [
                    new CohortMonitorItem("BADNEWS", "monitored", true, "2026-12-10", "ticker:BADNEWS", "Technology",
                        100m, 0.03m, 80_000_000m, -0.05m, 0.04m, false, false, 2.0m, false, false, null,
                        null, null, "SELL_NEGATIVE_NEWS", "Adverse guidance cut", [], false)
                ])
            }
        };

        var shortlist = signals.Shortlists["midcap_liquid"];
        var monitor = signals.Monitors["midcap_liquid"];
        switch (evidence)
        {
            case "stale":
                signals.Monitors["midcap_liquid"] = monitor with { IntendedEntryDate = "2026-12-11" };
                break;
            case "historical":
                signals.Monitors["midcap_liquid"] = monitor with { SourceMode = null };
                break;
            case "different_manifest":
                signals.Monitors["midcap_liquid"] = monitor with { SnapshotManifestSha256 = new string('c', 64) };
                break;
            case "retrospective":
                signals.Shortlists["midcap_liquid"] = shortlist with
                {
                    MacroRegime = shortlist.MacroRegime! with { RetrospectiveReplay = true }
                };
                break;
        }

        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[1]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var status = await engine.RunCycleAsync(CancellationToken.None);

        if (shouldSell)
        {
            var submitted = Assert.Single(broker.SubmittedOrders);
            Assert.Equal("sell", submitted.Side);
            Assert.Equal("BADNEWS", submitted.Symbol);
            Assert.Single(store.Load().Sleeves["midcap_liquid"].Lots);
        }
        else
        {
            Assert.Empty(broker.SubmittedOrders);
        }

        // New BUY must be fail-closed blocked
        var sleeve = Assert.Single(status.Sleeves);
        Assert.Equal(expectedState, sleeve.State);
        Assert.Equal(false, sleeve.IsApprovedModel);
        // The lot's own stop is canceled only to free the shares for the sell.
        Assert.Equal(shouldSell ? ["badnews-stop"] : Array.Empty<string>(), broker.CanceledOrderIds);
    }

    [Fact]
    public async Task RunCycle_SkipsDisabledSleeve()
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Quotes = { ["MSTR"] = new("MSTR", 199.90m, 200.00m, nowUtc.AddSeconds(-4)) }
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["sp500"] = MakeShortlist("sp500", [MakeCand("MSTR", "BUY", refClose: 200m)])
            }
        };

        var disabledSp500 = BuyingSp500 with { Enabled = false };
        var opts = MakeOptions(dryRun: false, sleeves: [disabledSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir), admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var status = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Empty(broker.SubmittedOrders);
        var sleeve = Assert.Single(status.Sleeves);
        Assert.Equal("disabled", sleeve.State);
    }

    // Either sleeve can exit its part of the pooled SPY position without inheriting the other sleeve's shares.
    [Theory]
    [InlineData("sp500", "midcap_liquid")]
    [InlineData("midcap_liquid", "sp500")]
    public async Task RunCycle_DualSleeveDefensiveSpyParkAndReconcileWithoutCollision(string seller, string holder)
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Quotes = { ["SPY"] = new("SPY", 600.00m, 600.00m, nowUtc.AddSeconds(-4)) }
        };

        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)], macro2of3Stress: true),
                ["midcap_liquid"] = MakeShortlist("midcap_liquid", [MakeCand("MSTR", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)], macro2of3Stress: true)
            }
        };

        var store = new CohortPaperStateStore(tempDir);
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500, CohortPaperOptions.DefaultSleeves[1]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        // Cycle 1: Both sleeves independently park into defensive SPY without colliding
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal(2, broker.SubmittedOrders.Count);
        Assert.All(broker.SubmittedOrders, o =>
        {
            Assert.Equal("SPY", o.Symbol);
            Assert.Equal("buy", o.Side);
        });
        var sp5Qty = broker.SubmittedOrders[0].WholeQuantity;
        var midQty = broker.SubmittedOrders[1].WholeQuantity;
        Assert.True(sp5Qty > 0 && midQty > 0);

        // Cycle 2: Both SPY orders fill into a single combined broker position; reconcile keeps both sleeve ledgers intact
        broker.MarkOrderFilled(broker.SubmittedOrders[0].ClientOrderId, sp5Qty);
        broker.MarkOrderFilled(broker.SubmittedOrders[1].ClientOrderId, midQty);
        broker.OpenOrders.Clear();
        broker.Positions.Add(new("SPY", sp5Qty + midQty, (sp5Qty + midQty) * 600m, 600m, 0m));
        await engine.RunCycleAsync(CancellationToken.None);
        var stateAfterReconcile = store.Load();
        Assert.Equal(sp5Qty, Assert.Single(stateAfterReconcile.Sleeves["sp500"].Lots).Quantity);
        Assert.Equal(midQty, Assert.Single(stateAfterReconcile.Sleeves["midcap_liquid"].Lots).Quantity);

        // Cycle 3a: While the holder already has an open SPY sell, the seller preserves it and waits (serialized pooled SPY exits).
        var sellerQuantity = Assert.Single(stateAfterReconcile.Sleeves[seller].Lots).Quantity;
        var holderQuantity = Assert.Single(stateAfterReconcile.Sleeves[holder].Lots).Quantity;
        var holderOrderId = Guid.NewGuid().ToString();
        var holderClientOrderId = CohortPaperStateStore.BuildClientOrderId(holder, MonDec14, "SPY", "sell");
        broker.OpenOrders.Add(new(holderOrderId, holderClientOrderId, "SPY", "sell", "limit", "simple", "new", holderQuantity, 0m, null, 600m, null));
        signals.Shortlists[seller] = MakeShortlist(seller, [MakeCand("AAPL", "BUY", refClose: 200m)], macro2of3Stress: false);
        broker.Quotes["AAPL"] = new("AAPL", 199.90m, 200.00m, nowUtc.AddSeconds(-4));

        var waitingCycle = await engine.RunCycleAsync(CancellationToken.None);
        Assert.DoesNotContain(holderOrderId, broker.CanceledOrderIds);
        Assert.DoesNotContain(broker.SubmittedOrders, o => o.Symbol == "SPY" && o.Side == "sell");
        Assert.Equal("defensive_exit_pending", waitingCycle.Sleeves.Single(s => s.Cohort == seller).State);

        // Cycle 3b: Once no other SPY sell is open, the seller submits its SPY exit and RETAINS its defensive lot until fill confirmation.
        broker.OpenOrders.RemoveAll(o => o.OrderId == holderOrderId);
        await engine.RunCycleAsync(CancellationToken.None);
        var sellerExit = Assert.Single(broker.SubmittedOrders, o => o.Symbol == "SPY" && o.Side == "sell" && o.WholeQuantity == sellerQuantity);
        Assert.Equal(sellerQuantity, Assert.Single(store.Load().Sleeves[seller].Lots).Quantity);

        // Cycle 4: Only after the seller's SPY sell is confirmed filled at the broker is the seller's defensive lot removed.
        broker.MarkOrderFilled(sellerExit.ClientOrderId, sellerQuantity);
        broker.OpenOrders.RemoveAll(o => o.ClientOrderId == sellerExit.ClientOrderId);
        broker.Positions[0] = new("SPY", holderQuantity, holderQuantity * 600m, 600m, 0m);
        await engine.RunCycleAsync(CancellationToken.None);
        var remainingState = store.Load();
        Assert.DoesNotContain(remainingState.Sleeves[seller].Lots, lot => lot.IsDefensiveAsset);
        Assert.Equal(holderQuantity, Assert.Single(remainingState.Sleeves[holder].Lots).Quantity);
    }

    // Verifies that an expired DAY OTO stop on a tracked entry automatically restores a verified GTC stop and unblocks later buys.
    [Fact]
    public async Task RunCycle_ExpiredOtoDayStop_RestoresVerifiedGtcStopAndUnblocksNextCycle()
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Quotes =
            {
                ["MSTR"] = new("MSTR", 199.90m, 200.00m, nowUtc.AddSeconds(-4)),
                ["NVDA"] = new("NVDA", 149.90m, 150.00m, nowUtc.AddSeconds(-4))
            }
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists =
            {
                ["midcap_liquid"] = MakeShortlist("midcap_liquid", [MakeCand("MSTR", "BUY", refClose: 200m, atrPct: 0.03m)])
            }
        };
        var store = new CohortPaperStateStore(tempDir);
        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[1]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        // Cycle 1: Submit day-only OTO entry for MSTR.
        await engine.RunCycleAsync(CancellationToken.None);
        var entry = Assert.Single(broker.SubmittedOrders);
        Assert.NotNull(entry.AttachedStopLossPrice);

        // Next day: Entry filled all shares, but attached DAY OTO stop expired overnight -> Cycle 2 restores a GTC stop.
        broker.MarkOtoEntryFilledWithExpiredDayStop(entry.ClientOrderId, entry.WholeQuantity);
        broker.Positions.Add(new("MSTR", entry.WholeQuantity, entry.WholeQuantity * 200m, 200m, 0m));
        signals.Shortlists["midcap_liquid"] = MakeShortlist("midcap_liquid", [MakeCand("NVDA", "BUY", refClose: 150m, atrPct: 0.03m)]);

        var repairCycle = await engine.RunCycleAsync(CancellationToken.None);
        var restored = Assert.Single(broker.SubmittedStopOrders);
        Assert.Equal("MSTR", restored.Symbol);
        Assert.Equal(entry.WholeQuantity, restored.WholeQuantity);
        Assert.Equal(entry.AttachedStopLossPrice, restored.StopPrice);
        Assert.Equal("protection_blocked", Assert.Single(repairCycle.Sleeves).State);
        Assert.Single(broker.SubmittedOrders); // NVDA blocked while awaiting broker confirmation of restored GTC stop

        // Cycle 3: Restored GTC stop is live and recognized as owned -> NVDA buy now proceeds.
        var activeCycle = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal("active", Assert.Single(activeCycle.Sleeves).State);
        Assert.Contains(broker.SubmittedOrders, o => o.Symbol == "NVDA" && o.Side == "buy");
    }

    // Verifies that when Alpaca rejects an exit (HTTP 422) after stop cancellation, the next cycle restores a verified GTC stop.
    [Fact]
    public async Task RunCycle_RejectedExitAfterStopCancel_RestoresVerifiedGtcStopOnNextCycle()
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        initialState.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500",
            Lots = [new CohortHeldLot("CEG", 15, new DateOnly(2026, 12, 10), 200m, 180m, "TFCOH-SP5-20261210-CEG-B0", false)],
            Orders = [new("TFCOH-SP5-20261210-CEG-B0", "recorded-entry", "CEG", "buy", 15, 200m, 180m, "entry", new(2026, 12, 10), nowUtc)]
        };
        store.Save(initialState);

        var stopUuid = Guid.NewGuid().ToString();
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("CEG", 15m, 3000m, 200m, 0m) },
            OpenOrders =
            {
                new CohortOrderSnapshot(stopUuid, "stop-leg-1", "CEG", "sell", "stop", "oto", "new", 15m, 0m, null, null, 180m)
                {
                    ParentClientOrderId = "TFCOH-SP5-20261210-CEG-B0",
                    ParentOrderId = "recorded-entry",
                    TimeInForce = "day"
                }
            },
            Quotes = { ["CEG"] = new("CEG", 200.00m, 200.10m, nowUtc.AddSeconds(-4)) },
            NextSellException = new HttpRequestException("rejected", null, HttpStatusCode.UnprocessableEntity)
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists = { ["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)]) }
        };
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        // Cycle 1: Cancels owned stop, broker rejects sell with HTTP 422 -> lot remains held and flagged pending.
        var cycle1 = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains(stopUuid, broker.CanceledOrderIds);
        Assert.Equal("pending", Assert.Single(Assert.Single(cycle1.Sleeves).Actions).Status);
        Assert.Single(store.Load().Sleeves["sp500"].Lots);

        // Cycle 2: Reconciliation verifies no broker exit exists and automatically restores a verified GTC protective stop.
        await engine.RunCycleAsync(CancellationToken.None);
        var restoredStop = Assert.Single(broker.SubmittedStopOrders);
        Assert.Equal("CEG", restoredStop.Symbol);
        Assert.Equal(15, restoredStop.WholeQuantity);
        Assert.Equal(180m, restoredStop.StopPrice);
    }

    // A sale refused only for too many requests is tried again the same day, after its stop was put back.
    [Fact]
    public async Task RunCycle_RateLimitedSale_IsTriedAgainThisSession()
    {
        const string entryId = "TFCOH-MID-20261211-ABNB-B0";
        var (engine, broker, _) = HeldAbnbSetup(MakeStop("own-leg", 15m) with
        {
            StopPrice = 167.70m, TimeInForce = "day", ParentOrderId = "abnb-entry", ParentClientOrderId = entryId
        }, sellSignal: "SELL_NEGATIVE_NEWS");
        broker.NextSellException = new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests);

        await engine.RunCycleAsync(CancellationToken.None);
        Assert.DoesNotContain(broker.SubmittedOrders, order => order.Side == "sell");
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Single(broker.SubmittedStopOrders);
        await engine.RunCycleAsync(CancellationToken.None);

        var sale = Assert.Single(broker.SubmittedOrders, order => order.Side == "sell");
        Assert.Equal(("ABNB", 15), (sale.Symbol, sale.WholeQuantity));
    }

    // Verifies that an ambiguous transport failure on exit POST prevents both duplicate sells and blind stop restoration.
    [Fact]
    public async Task RunCycle_AmbiguousExitFailure_BlocksDuplicateSellAndBlindStopRestoration()
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        initialState.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500",
            Lots = [new CohortHeldLot("CEG", 15, new DateOnly(2026, 12, 10), 200m, 180m, "TFCOH-SP5-20261210-CEG-B0", false)],
            Orders = [new("TFCOH-SP5-20261210-CEG-B0", "recorded-entry", "CEG", "buy", 15, 200m, 180m, "entry", new(2026, 12, 10), nowUtc)]
        };
        store.Save(initialState);

        var stopUuid = Guid.NewGuid().ToString();
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("CEG", 15m, 3000m, 200m, 0m) },
            OpenOrders =
            {
                new CohortOrderSnapshot(stopUuid, "stop-leg-1", "CEG", "sell", "stop", "oto", "new", 15m, 0m, null, null, 180m)
                {
                    ParentClientOrderId = "TFCOH-SP5-20261210-CEG-B0",
                    ParentOrderId = "recorded-entry",
                    TimeInForce = "day"
                }
            },
            Quotes = { ["CEG"] = new("CEG", 200.00m, 200.10m, nowUtc.AddSeconds(-4)) },
            NextSellException = new HttpRequestException("timeout", null, HttpStatusCode.ServiceUnavailable)
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists = { ["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)]) }
        };
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => engine.RunCycleAsync(CancellationToken.None));

        // Cycle 2: Broker lookup returns null for the ambiguous exit -> must NOT submit a duplicate sell or blind GTC stop.
        var cycle2 = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.SubmittedStopOrders);
        Assert.Contains("awaiting broker evidence", cycle2.Summary, StringComparison.OrdinalIgnoreCase);
    }

    // Verifies that when stop cancellation stays pending_cancel, no exit sell is submitted until terminal status is proven.
    [Fact]
    public async Task RunCycle_PendingStopCancel_WaitsWithoutSubmittingExitSell()
    {
        var nowUtc = OpenUtc.AddMinutes(20);
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        initialState.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500",
            Lots = [new CohortHeldLot("CEG", 15, new DateOnly(2026, 12, 10), 200m, 180m, "TFCOH-SP5-20261210-CEG-B0", false)],
            Orders = [new("TFCOH-SP5-20261210-CEG-B0", "recorded-entry", "CEG", "buy", 15, 200m, 180m, "entry", new(2026, 12, 10), nowUtc)]
        };
        store.Save(initialState);

        var stopUuid = Guid.NewGuid().ToString();
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("CEG", 15m, 3000m, 200m, 0m) },
            OpenOrders =
            {
                new CohortOrderSnapshot(stopUuid, "stop-leg-1", "CEG", "sell", "stop", "oto", "new", 15m, 0m, null, null, 180m)
                {
                    ParentClientOrderId = "TFCOH-SP5-20261210-CEG-B0",
                    ParentOrderId = "recorded-entry",
                    TimeInForce = "day"
                }
            },
            Quotes = { ["CEG"] = new("CEG", 200.00m, 200.10m, nowUtc.AddSeconds(-4)) },
            KeepCancelPending = true
        };
        var signals = new FakeCohortSignalSource
        {
            Shortlists = { ["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)]) }
        };
        var opts = MakeOptions(dryRun: false, sleeves: [BuyingSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, admission, lossCheck, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        var result = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains(stopUuid, broker.CanceledOrderIds);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Equal("pending", Assert.Single(Assert.Single(result.Sleeves).Actions).Status);
    }

    // Simulate process loss after a cancellation request and replay the broker's final stop fills.
    // No sell may reuse the ten-share request. A missing signal or quote must not delay protection.
    [Theory]
    [InlineData(3, true, true, true)]
    [InlineData(0, false, true, true)]
    [InlineData(0, true, false, true)]
    [InlineData(3, true, true, false)]
    [InlineData(10, true, true, true)]
    public async Task Restart_CanceledStopProtectsOnlyRemainingShares(
        int filled, bool available, bool freshQuote, bool enabled)
    {
        var now = OpenUtc.AddMinutes(20);
        var date = new DateOnly(2026, 12, 14);
        const string entryId = "TFCOH-SP5-20261210-CEG-B0";
        const string stopId = "stop-1";
        var store = new CohortPaperStateStore(tempDir);
        var lot = new CohortHeldLot("CEG", 10, date.AddDays(-4), 200m, 180m, entryId, false) { TrackEntryFills = true };
        var sale = new CohortSubmittedOrderRecord(CohortPaperStateStore.BuildClientOrderId("sp500", date, "CEG", "sell"),
            "", "CEG", "sell", 10, 199m, null, "exit", date, now)
        {
            LotEntryClientOrderId = entryId, HandoffStopBrokerOrderId = stopId, SubmissionAttempted = false
        };
        var state = new CohortPaperStateDocument();
        state.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500", Lots = [lot],
            Orders = [new(entryId, "entry-1", "CEG", "buy", 10, 200m, 180m, "entry", lot.EntryDate, now), sale]
        };
        store.Save(state);
        var leg = new CohortOrderSnapshot(stopId, "leg", "CEG", "sell", "stop", "oto",
            filled == 10 ? "filled" : "canceled", 10m, filled, null, null, 180m)
        {
            ParentClientOrderId = entryId, ParentOrderId = "entry-1", TimeInForce = "day"
        };
        var broker = new FakeCohortBroker(now, true, AccountId);
        broker.OrderHistory.Add(new CohortOrderSnapshot("entry-1", entryId, "CEG", "buy", "limit", "oto",
            "filled", 10m, 10m, 200m, 200m, null) { TimeInForce = "day", Legs = [leg] });
        if (filled < 10)
            broker.Positions.Add(new("CEG", 10 - filled, 200m * (10 - filled), 200m, 0m));
        broker.Quotes["CEG"] = new("CEG", 200m, 200.10m, now.AddSeconds(freshQuote ? -3 : -500));
        var signals = new FakeCohortSignalSource();
        if (available)
            signals.Shortlists["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)]);
        var opts = MakeOptions(false, [BuyingSp500 with { Enabled = enabled }]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir),
            admission, lossCheck, new FixedTimeProvider(now), NullLogger<CohortPaperExecutionEngine>.Instance);
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.DoesNotContain(broker.SubmittedOrders, order => order.Symbol == "CEG");
        Assert.Empty(broker.CanceledOrderIds);
        var saved = store.Load().Sleeves["sp500"];
        if (filled == 10)
            Assert.Empty(saved.Lots);
        else
            Assert.Equal(10 - filled, Assert.Single(saved.Lots).Quantity);
        if (enabled && filled < 10)
        {
            Assert.Equal(10 - filled, Assert.Single(broker.SubmittedStopOrders).WholeQuantity);
            Assert.True(saved.Orders.Single(o => o.ClientOrderId == sale.ClientOrderId).HandoffAbandoned);
        }
        else
            Assert.Empty(broker.SubmittedStopOrders);
    }

    // An unprotected legacy holding is not permission to sell a possibly unrelated position of the same size.
    [Fact]
    public async Task LegacyLot_NoOwnedStopDoesNotSellOrAutomaticallyRestore()
    {
        var now = OpenUtc.AddMinutes(20);
        var store = new CohortPaperStateStore(tempDir);
        var state = new CohortPaperStateDocument();
        state.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500", Lots = [new("CEG", 10, new(2026, 12, 10), 200m, 180m, "old-buy", false)]
        };
        store.Save(state);
        var broker = new FakeCohortBroker(now, true, AccountId)
        {
            Positions = { new("CEG", 10m, 2000m, 200m, 0m) },
            Quotes = { ["CEG"] = new("CEG", 200m, 200.10m, now) }
        };
        var signals = new FakeCohortSignalSource();
        signals.Shortlists["sp500"] = MakeShortlist("sp500", [MakeCand("CEG", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)]);
        var engine = new CohortPaperExecutionEngine(MakeOptions(false, [BuyingSp500]),
            broker, signals, store, admission, lossCheck, new FixedTimeProvider(now), NullLogger<CohortPaperExecutionEngine>.Instance);
        var result = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains("New buys blocked", result.Summary);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.SubmittedStopOrders);
        Assert.Empty(broker.CanceledOrderIds);
        Assert.Single(store.Load().Sleeves["sp500"].Lots);
    }

    // A failed, old, foreign, empty or incomplete answer about a held stock is unknown, never "nothing to sell".
    [Theory]
    [InlineData("failed")]
    [InlineData("other_snapshot")]
    [InlineData("other_day")]
    [InlineData("not_live")]
    [InlineData("stock_missing")]
    [InlineData("not_returned")]
    [InlineData("out_of_universe")]
    [InlineData("unknown_action")]
    [InlineData("no_news_check")]
    [InlineData("no_short_interest")]
    public async Task RunCycle_NoUsableAnswerForAHeldStock_BuysNothingAndKeepsTheStop(string fault)
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = FaultyMonitor(fault);

        var status = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.CanceledOrderIds);
        Assert.Single(store.Load().Sleeves["midcap_liquid"].Lots);
        Assert.Contains("ABNB", Assert.Single(status.Sleeves).Detail);
    }

    // A usable answer with nothing to sell still allows the next buy.
    [Fact]
    public async Task RunCycle_UsableAnswerForTheHeldStock_AllowsTheNextBuy()
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "HOLD"));

        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal("MSTR", Assert.Single(broker.SubmittedOrders).Symbol);
    }

    // A sale that waits for Alpaca to cancel the stop stays prepared while the held stock has no usable answer.
    [Fact]
    public async Task RunCycle_AnswerLostDuringAPreparedSale_KeepsThePreparedSale()
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals);
        broker.KeepCancelPending = true;
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains(store.Load().Sleeves["midcap_liquid"].Orders, order => order is { Side: "sell", SubmissionAttempted: false });

        signals.Monitors["midcap_liquid"] = FaultyMonitor("failed");
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.False(store.Load().Sleeves["midcap_liquid"].Orders.Single(order => order.Side == "sell").HandoffAbandoned);
        Assert.Empty(broker.SubmittedOrders);
    }

    // The record has a line for every new decision, all reasons, the prices of the sale, its fill and a last line that counts everything. A restart repeats nothing.
    [Fact]
    public async Task DecisionLog_HasEveryDecisionOnce_AndALastLineAfterTheClose()
    {
        var clock = new MovableClock { UtcNow = OpenUtc.AddMinutes(18) };
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals, CohortPaperOptions.DefaultSleeves[1] with { AllowNewEntries = false }, clock, NewDecisionLog());
        await engine.RunCycleAsync(CancellationToken.None);
        clock.UtcNow = OpenUtc.AddMinutes(19);
        await engine.RunCycleAsync(CancellationToken.None);
        signals.Monitors["midcap_liquid"] = FaultyMonitor("failed");
        await engine.RunCycleAsync(CancellationToken.None);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS") with { CatalystNewsSignal = new("NEGATIVE_VETO", null, true, true, null, false, []) });
        clock.UtcNow = OpenUtc.AddMinutes(20);
        await engine.RunCycleAsync(CancellationToken.None);
        broker.MarkOrderFilled(Assert.Single(broker.SubmittedOrders).ClientOrderId, 15m);
        broker.Positions.Clear();

        var restarted = new CohortPaperExecutionEngine(MakeOptions(dryRun: false, [CohortPaperOptions.DefaultSleeves[1] with { AllowNewEntries = false }]), broker, signals, store, admission, lossCheck,
            clock, NullLogger<CohortPaperExecutionEngine>.Instance, NewDecisionLog());
        await restarted.RunCycleAsync(CancellationToken.None);
        await restarted.RunCycleAsync(CancellationToken.None);
        clock.UtcNow = CloseUtc.AddMinutes(1);
        await restarted.RunCycleAsync(CancellationToken.None);
        await restarted.RunCycleAsync(CancellationToken.None);

        var lines = ReadDecisionLines().Where(line => line.GetProperty("kind").GetString() != "checks").ToArray();
        Assert.Equal(["hold", "unknown", "sell", "closed", "day_end"], lines.Select(line => line.TryGetProperty("action", out var action) ? action.GetString() : line.GetProperty("kind").GetString()));
        var sale = lines[2];
        Assert.Equal(["SELL_NEGATIVE_NEWS", "negative_news_or_filing", "negative_price_shock"], sale.GetProperty("reasons").EnumerateArray().Select(reason => reason.GetString()));
        Assert.Equal((180.00m, 180.10m, "submitted"), (sale.GetProperty("bid").GetDecimal(), sale.GetProperty("ask").GetDecimal(), sale.GetProperty("sale_status").GetString()));
        Assert.Equal(new string('a', 64), sale.GetProperty("list_sha256").GetString());
        Assert.Equal(("filled", 15m), (lines[3].GetProperty("order").GetProperty("status").GetString(), lines[3].GetProperty("order").GetProperty("filled_quantity").GetDecimal()));
        Assert.Equal((1, 1, 0), (lines[4].GetProperty("positions_expected").GetInt32(), lines[4].GetProperty("positions_written").GetInt32(), lines[4].GetProperty("failed_writes").GetInt32()));
        // The time from the last check to the close is a pause, so this file does not prove that nothing else had to be sold.
        Assert.Equal((int)(CloseUtc - OpenUtc.AddMinutes(20)).TotalSeconds, lines[4].GetProperty("longest_pause_seconds").GetInt32());
        // Four checks before the restart, of which the first was written down, and two after it.
        Assert.Equal(3, lines[4].GetProperty("checks").GetInt32());
        Assert.Equal(4, lines.Take(4).Select(line => line.GetProperty("decision_id").GetString()).Distinct().Count());
        Assert.DoesNotContain(AccountId, File.ReadAllText(DecisionFile), StringComparison.Ordinal);
    }

    // Without held stocks there is still a last line. A record that cannot be written is shown and stops no sale.
    [Fact]
    public async Task DecisionLog_WithoutStocksHasALastLine_AndAFailureStopsNoSale()
    {
        var clock = new MovableClock { UtcNow = CloseUtc.AddMinutes(1) };
        await new CohortPaperExecutionEngine(MakeOptions(dryRun: false, [CohortPaperOptions.DefaultSleeves[1]]), new FakeCohortBroker(clock.UtcNow, isOpen: false, AccountId), new FakeCohortSignalSource(),
            new CohortPaperStateStore(tempDir), admission, lossCheck, clock, NullLogger<CohortPaperExecutionEngine>.Instance, NewDecisionLog()).RunCycleAsync(CancellationToken.None);
        var end = Assert.Single(ReadDecisionLines());
        Assert.Equal((0, (int)(CloseUtc - OpenUtc).TotalSeconds), (end.GetProperty("positions_expected").GetInt32(), end.GetProperty("longest_pause_seconds").GetInt32()));

        File.Delete(DecisionFile);
        Directory.CreateDirectory(DecisionFile);
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals, decisions: NewDecisionLog());
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        var status = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal("sell", Assert.Single(broker.SubmittedOrders).Side);
        Assert.Contains("could not be written", status.DecisionLogProblem);
    }

    // A stock sold on an earlier day is no held stock of this session. A failure to open the file at first stays in the last line.
    [Fact]
    public void DecisionLog_OldSalesAreNotExpected_AndAFirstFailureIsCounted()
    {
        var session = new CohortMarketSession(MonDec14, OpenUtc, CloseUtc);
        IReadOnlyList<CohortSaleDecision> decisions = [new("midcap_liquid", "now", "ABNB", 15, "hold", [], []), new("midcap_liquid", "last-week", "ELF", 5, "closed", [], [])];
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "decisions"), "a file where the folder should be");
        var log = NewDecisionLog();
        log.Record(session, OpenUtc.AddMinutes(1), () => decisions);
        Assert.NotNull(log.Problem);
        File.Delete(Path.Combine(tempDir, "decisions"));
        Directory.CreateDirectory(Path.Combine(tempDir, "decisions"));
        File.WriteAllLines(DecisionFile, ["{\"kind\":\"decision\"}", "{\"no\":1}"]);
        log.Record(session, OpenUtc.AddMinutes(2), () => decisions);
        log.Record(session, OpenUtc.AddMinutes(3), () => throw new KeyNotFoundException("no such part"));
        log.Record(session, CloseUtc, () => decisions);
        var end = ReadDecisionLines()[^1];
        Assert.Equal(("day_end", 1, 1, 4), (end.GetProperty("kind").GetString(), end.GetProperty("positions_expected").GetInt32(), end.GetProperty("positions_written").GetInt32(), end.GetProperty("failed_writes").GetInt32()));
    }

    // Without the market-stress value or the price-shock check nobody knows whether a stock had to be sold, although the buyer keeps it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DecisionLog_MissingInputs_AreUnknownAndNotHold(bool stressMissing)
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals, decisions: NewDecisionLog());
        if (stressMissing) signals.Shortlists["midcap_liquid"] = signals.Shortlists["midcap_liquid"] with { MacroRegime = null };
        else signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "HOLD") with { CatalystNewsSignal = new("NEUTRAL", null, false, null, null, false, []) });
        await engine.RunCycleAsync(CancellationToken.None);
        var line = ReadDecisionLines()[0];
        Assert.Equal(("unknown", 1), (line.GetProperty("action").GetString(), line.GetProperty("missing_inputs").GetArrayLength()));
        Assert.DoesNotContain(broker.SubmittedOrders, order => order.Side == "sell");
    }

    private string DecisionFile => Path.Combine(tempDir, "decisions", "2026-12-14.jsonl");

    private CohortDecisionLog NewDecisionLog() => new(Path.Combine(tempDir, "decisions"), NullLogger<CohortDecisionLog>.Instance);

    // Reads every line of the record of the test's session.
    private System.Text.Json.JsonElement[] ReadDecisionLines() => [.. File.ReadAllLines(DecisionFile).Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)];

    // Alpaca cancels the stop only after the check that asked for it. The next check puts the stop back, the one after it
    // sells the shares once; nothing is bought while the sale is open.
    [Fact]
    public async Task RunCycle_StopCanceledTooLateForTheSale_SellsOnceAtALaterCheck()
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        broker.KeepCancelPending = true;
        await engine.RunCycleAsync(CancellationToken.None);
        broker.KeepCancelPending = false;
        await broker.CancelOrderAsync(Assert.Single(broker.OpenOrders).OrderId, CancellationToken.None);

        signals.Monitors["midcap_liquid"] = FaultyMonitor("failed");
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal(15, Assert.Single(broker.SubmittedStopOrders).WholeQuantity);
        Assert.Empty(broker.SubmittedOrders);

        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        await engine.RunCycleAsync(CancellationToken.None);
        await engine.RunCycleAsync(CancellationToken.None);

        var sale = Assert.Single(broker.SubmittedOrders);
        Assert.Equal(("sell", "ABNB", 15), (sale.Side, sale.Symbol, sale.WholeQuantity));
        Assert.Single(store.Load().Sleeves["midcap_liquid"].Orders, order => order is { Side: "sell", IsProtectiveStop: false, SubmissionAttempted: true });
    }

    // When Alpaca does not answer the cancel request, the stop stays and the same prepared sale goes on at the next check.
    [Fact]
    public async Task RunCycle_CancelRequestFailedDuringASale_SellsAtTheNextCheck()
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        broker.CancelException = new HttpRequestException("timeout", null, HttpStatusCode.GatewayTimeout);
        var failed = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal("pending", Assert.Single(Assert.Single(failed.Sleeves).Actions).Status);
        Assert.Empty(broker.SubmittedOrders);

        broker.CancelException = null;
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(("sell", 15), (Assert.Single(broker.SubmittedOrders).Side, broker.SubmittedOrders[0].WholeQuantity));
        Assert.Single(store.Load().Sleeves["midcap_liquid"].Orders, order => order is { Side: "sell", IsProtectiveStop: false });
    }

    // While a stock should be sold but cannot be, for example without a current price, nothing new is bought.
    [Fact]
    public async Task RunCycle_SaleWithoutACurrentPrice_BuysNothing()
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        broker.Quotes.Remove("ABNB");

        var status = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.CanceledOrderIds);
        Assert.Equal("protection_blocked", Assert.Single(status.Sleeves).State);
    }

    // A sale that could not be sent three times stops taking the stop away. Nothing is bought while the stock should go.
    [Fact]
    public async Task RunCycle_SalePreparedThreeTimesWithoutBeingSent_KeepsTheStopAndBuysNothing()
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS"));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            broker.KeepCancelPending = true;
            await engine.RunCycleAsync(CancellationToken.None);
            broker.KeepCancelPending = false;
            await broker.CancelOrderAsync(Assert.Single(broker.OpenOrders).OrderId, CancellationToken.None);
            await engine.RunCycleAsync(CancellationToken.None);
        }
        var canceled = broker.CanceledOrderIds.Count;

        var status = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(canceled, broker.CanceledOrderIds.Count);
        Assert.Empty(broker.SubmittedOrders);
        var part = Assert.Single(status.Sleeves);
        Assert.Equal((15, 15), (part.SharesNeedingStop, part.SharesWithStop));
        Assert.Contains("sell it yourself", Assert.Single(part.Actions, action => action.Side == "sell").Reason);
        Assert.Contains("ABNB", Assert.Single(status.Problems));
    }

    // A buy that is not filled yet holds no shares, so no stop is missing.
    [Fact]
    public async Task RunCycle_UnfilledBuy_DoesNotCountAsAMissingStop()
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "HOLD"));
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Equal("MSTR", Assert.Single(broker.SubmittedOrders).Symbol);

        var status = await engine.RunCycleAsync(CancellationToken.None);

        var part = Assert.Single(status.Sleeves);
        Assert.Equal((15, 15), (part.SharesNeedingStop, part.SharesWithStop));
        Assert.Empty(status.Problems);
    }

    // One missing value never hides a reason to sell, and a sold stock is not bought back the same day.
    [Fact]
    public async Task RunCycle_SellAnswer_SellsOnceAndDoesNotBuyTheStockBack()
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals);
        signals.Shortlists["midcap_liquid"] = MakeShortlist("midcap_liquid", [MakeCand("ABNB", "BUY", refClose: 180m)]);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_NEGATIVE_NEWS") with { FinraDtcVeto = null });
        await engine.RunCycleAsync(CancellationToken.None);
        var sale = Assert.Single(broker.SubmittedOrders);
        Assert.Equal(("sell", "ABNB", 15), (sale.Side, sale.Symbol, sale.WholeQuantity));

        broker.MarkOrderFilled(sale.ClientOrderId, 15);
        broker.OpenOrders.Clear();
        broker.Positions.Clear();
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Empty(store.Load().Sleeves["midcap_liquid"].Lots);
        Assert.Single(broker.SubmittedOrders);
    }

    // The next usable answer ends the pause by itself.
    [Fact]
    public async Task RunCycle_AnswerComesBack_BuysAgain()
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals);
        signals.Monitors["midcap_liquid"] = FaultyMonitor("failed");
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Empty(broker.SubmittedOrders);

        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "HOLD"));
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal("MSTR", Assert.Single(broker.SubmittedOrders).Symbol);
    }

    // Without held stocks there is nothing to ask, so a silent sell check does not stop the first buy.
    [Fact]
    public async Task RunCycle_NoHeldStocks_AsksNothingAndBuys()
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals);
        store.Save(new CohortPaperStateDocument());
        broker.Positions.Clear();
        broker.OpenOrders.Clear();
        signals.Monitors["midcap_liquid"] = FaultyMonitor("failed");

        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(0, signals.MonitorRequests);
        Assert.Equal("MSTR", Assert.Single(broker.SubmittedOrders).Symbol);
    }

    // The retired S&P part asks for no list, buys neither stocks nor the defensive fund, and still replaces a missing stop.
    [Fact]
    public async Task RunCycle_RetiredPart_OnlyKeepsItsStops()
    {
        var (engine, broker, store) = HeldAbnbWithAnswers(out var signals, CohortPaperOptions.DefaultSleeves[0]);
        broker.OpenOrders.Clear();
        var state = store.Load();
        state.Sleeves["sp500"].Lots[0] = state.Sleeves["sp500"].Lots[0] with { TrackEntryFills = true };
        store.Save(state);
        broker.OrderHistory.Add(new CohortOrderSnapshot("abnb-entry", "TFCOH-MID-20261211-ABNB-B0", "ABNB", "buy", "limit", "oto",
            "filled", 15m, 15m, 185.56m, 185.79m, null) { Legs = [OwnAbnbStop() with { Status = "expired" }] });
        signals.Shortlists["sp500"] = MakeShortlist("sp500", [MakeCand("MSTR", "SELL_MACRO_PANIC", refClose: 200m, vixBack: true)]);

        await engine.RunCycleAsync(CancellationToken.None);
        var status = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Empty(broker.SubmittedOrders);
        Assert.Equal(15, Assert.Single(broker.SubmittedStopOrders).WholeQuantity);
        Assert.Equal(0, signals.ListRequests + signals.MonitorRequests);
        Assert.Single(store.Load().Sleeves["sp500"].Lots);
        var part = Assert.Single(status.Sleeves);
        Assert.Equal(("stops_only", 15, 15), (part.State, part.SharesNeedingStop, part.SharesWithStop));
    }

    // Switching buying off for the part that still gets a list keeps its sales.
    [Fact]
    public async Task RunCycle_BuyingSwitchedOff_StillSells()
    {
        var part = CohortPaperOptions.DefaultSleeves[1] with { AllowNewEntries = false };
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals, part);
        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "HOLD"));
        Assert.Equal("entries_off", Assert.Single((await engine.RunCycleAsync(CancellationToken.None)).Sleeves).State);
        Assert.Empty(broker.SubmittedOrders);

        signals.Monitors["midcap_liquid"] = MonitorOf(HeldItem("ABNB", "SELL_TECHNICAL"));
        await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal(("sell", "ABNB"), (broker.SubmittedOrders.Single().Side, broker.SubmittedOrders.Single().Symbol));
    }

    // A list that does not say whether the market is under stress allows no purchase.
    [Fact]
    public async Task RunCycle_MarketStressMissing_BuysNothing()
    {
        var (engine, broker, _) = HeldAbnbWithAnswers(out var signals);
        var list = signals.Shortlists["midcap_liquid"];
        signals.Shortlists["midcap_liquid"] = list with { MacroRegime = list.MacroRegime! with { Macro2Of3Stress = null } };

        var status = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal("risk_unknown", Assert.Single(status.Sleeves).State);
        Assert.Empty(broker.SubmittedOrders);
    }

    // Only the mid-cap part buys unless a setting says otherwise; an unknown part never does.
    [Theory]
    [InlineData("midcap_liquid", null, true)]
    [InlineData("midcap_liquid", "false", false)]
    [InlineData("sp500", null, false)]
    [InlineData("sp500", "true", true)]
    [InlineData("something_else", null, false)]
    public void Settings_DecideWhichPartMayBuy(string cohort, string? setting, bool allowed)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CohortPaper:Sleeves:0:Cohort"] = cohort,
            ["CohortPaper:Sleeves:0:AllowNewEntries"] = setting
        }).Build();

        var part = Assert.Single(CohortPaperOptions.FromConfiguration(configuration, tempDir).Sleeves);

        Assert.Equal((allowed, true), (part.AllowNewEntries, part.Enabled));
    }

    // Without a setting the package of 14 December counts as approved; a setting replaces it, and an empty one approves nothing.
    [Theory]
    [InlineData(null, CohortPaperOptions.ModelOf14December2026, true)]
    [InlineData(null, "0e1e390790878e6fb994c2e2d04565a8f9799ae122e382a7cd551f36905bf34d", false)]
    [InlineData("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", true)]
    [InlineData("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", CohortPaperOptions.ModelOf14December2026, false)]
    [InlineData("", null, false)]
    [InlineData("", "", false)]
    public void Settings_DecideWhichModelIsApproved(string? setting, string? listModel, bool approved)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CohortPaper:ApprovedModelSha256"] = setting
        }).Build();
        var options = CohortPaperOptions.FromConfiguration(configuration, tempDir);

        Assert.Equal(approved, options.IsApprovedModel(MakeShortlist("midcap_liquid", []) with { BundleManifestSha256 = listModel }));
        Assert.Null(options.IsApprovedModel(CohortShadowShortlist.Unavailable("midcap_liquid", "unavailable", "no answer")));
    }

    // The status line never calls an old or failed check, a missing stop or a missing sell check "checked".
    [Theory]
    [InlineData("regular_execution_window", 1, 15, false, "good")]
    [InlineData("regular_execution_window", 1, 0, false, "bad")]
    [InlineData("regular_execution_window", 1, 15, true, "bad")]
    [InlineData("closed_monitoring_only", 1, 15, true, "good")]
    [InlineData("regular_execution_window", 9, 15, false, "bad")]
    [InlineData("error", 1, 15, false, "bad")]
    public void StatusLine_ShowsWhatTheLastCompleteCheckFound(string window, int minutesOld, int withStop, bool unknown, string tone)
    {
        var part = new CohortSleeveStatus("midcap_liquid", "Mid-caps", 30_000m, 2_700m, "active", "2026-12-11", "2026-12-14", null, false, [], [], "")
        {
            AllowNewEntries = true, LastListReadAtUtc = OpenUtc, SharesNeedingStop = 15, SharesWithStop = withStop,
            UncheckedStocks = unknown ? ["ABNB: no answer"] : []
        };
        var status = new CohortPaperStatus(true, false, OpenUtc, window, AccountId, 0m, [part], "summary") { LastCompletedCheckUtc = OpenUtc };

        var state = AutomaticBuyerState.Describe(MakeOptions(false, []), status, OpenUtc.AddMinutes(minutesOld))!;

        Assert.Equal(tone, state.Tone);
        Assert.Contains($"{withStop} of 15 shares", state.Detail);
        Assert.Contains("list for 2026-12-14 read 14 Dec 09:30 New York (14:30 UTC)", state.Detail);
        Assert.Equal(unknown && window != "closed_monitoring_only", state.Detail.Contains("ABNB: no answer"));
    }

    // A share count that Alpaca does not confirm or a missing list is never called "checked", and a buyer that cannot buy says so.
    [Theory]
    [InlineData("active", "ABNB: recorded fills account for 15 shares, broker reports 10.", "bad", "broker reports 10")]
    [InlineData("signal_unavailable", null, "bad", "no usable list for this session")]
    [InlineData("entry_session_blocked", null, "bad", "no usable list for this session")]
    [InlineData("other_model", null, "bad", "another model than the approved one")]
    [InlineData("entries_blocked", null, "good", "waits for the account check")]
    [InlineData("macro_stress_defensive", null, "good", "buys no stocks while the market is under stress")]
    [InlineData("active", null, "good", "may buy")]
    public void StatusLine_NamesOpenProblemsAndWhyNothingIsBought(string state, string? problem, string tone, string text)
    {
        var part = new CohortSleeveStatus("midcap_liquid", "Mid-caps", 30_000m, 0m, state, "2026-12-11", "2026-12-14", null, false, [], [], "")
        {
            AllowNewEntries = true, LastListReadAtUtc = OpenUtc
        };
        var status = new CohortPaperStatus(true, false, OpenUtc, "regular_execution_window", AccountId, 0m, [part], "summary")
        {
            LastCompletedCheckUtc = OpenUtc, Problems = problem is null ? [] : [problem]
        };

        var line = AutomaticBuyerState.Describe(MakeOptions(false, []), status, OpenUtc.AddMinutes(1))!;

        Assert.Equal(tone, line.Tone);
        Assert.Contains(text, line.Detail);
    }

    // A stock that should go but could not be sold is named, and a trial run says that it sends no orders.
    [Fact]
    public void StatusLine_NamesAnUnsoldStockAndATrialRun()
    {
        var part = new CohortSleeveStatus("midcap_liquid", "Mid-caps", 30_000m, 2_700m, "active", "2026-12-11", "2026-12-14", null, false, [],
            [new("sell", "ABNB", 15, null, null, "SELL_NEGATIVE_NEWS (no current price)", "skipped")], "")
        {
            AllowNewEntries = true, LastListReadAtUtc = OpenUtc, SharesNeedingStop = 15, SharesWithStop = 15
        };
        var status = new CohortPaperStatus(true, true, OpenUtc, "regular_execution_window", AccountId, 0m, [part], "summary") { LastCompletedCheckUtc = OpenUtc };

        var line = AutomaticBuyerState.Describe(MakeOptions(true, []), status, OpenUtc.AddMinutes(1))!;

        Assert.Equal("bad", line.Tone);
        Assert.Contains("ABNB should be sold but is not sold yet: SELL_NEGATIVE_NEWS (no current price)", line.Detail);
        Assert.Contains("Trial run, no order is sent", line.Detail);
    }

    // Before the first complete check nothing is known, and a switched-off buyer shows no line.
    [Fact]
    public void StatusLine_BeforeTheFirstCheckOrSwitchedOff()
    {
        Assert.Equal("bad", AutomaticBuyerState.Describe(MakeOptions(false, []), null, OpenUtc)!.Tone);
        Assert.Null(AutomaticBuyerState.Describe(MakeOptions(false, []) with { Enabled = false }, null, OpenUtc));
    }

    // An answer for the held stock that is unusable in one specific way.
    private static CohortMonitorResult FaultyMonitor(string fault) => fault switch
    {
        "failed" => CohortMonitorResult.Unavailable("midcap_liquid", "unavailable", "Market Predictor did not answer within 5 seconds."),
        "other_snapshot" => MonitorOf(HeldItem("ABNB", "HOLD")) with { SnapshotManifestSha256 = new string('c', 64) },
        "other_day" => MonitorOf(HeldItem("ABNB", "HOLD")) with { IntendedEntryDate = "2026-12-11" },
        "not_live" => MonitorOf(HeldItem("ABNB", "HOLD")) with { SourceMode = "bundle_predictions" },
        "stock_missing" => MonitorOf(),
        "not_returned" => MonitorOf(CohortMonitorItem.Missing("ABNB", true, "not_returned", "Market Predictor did not return this ticker.")),
        "out_of_universe" => MonitorOf(CohortMonitorItem.Missing("ABNB", true, "out_of_universe", "Not in the list.") with { CombinedSignalAction = "UNAVAILABLE" }),
        "unknown_action" => MonitorOf(HeldItem("ABNB", "SOMETHING_NEW")),
        "no_news_check" => MonitorOf(HeldItem("ABNB", "HOLD") with { CatalystNewsSignal = null }),
        "no_short_interest" => MonitorOf(HeldItem("ABNB", "HOLD") with { FinraDtcVeto = null }),
        _ => throw new ArgumentOutOfRangeException(nameof(fault))
    };

    // Market Predictor's answer from the same snapshot as the test's list.
    private static CohortMonitorResult MonitorOf(params CohortMonitorItem[] items) => new("midcap_liquid", "available", null, "2026-12-11", "2026-12-14",
        CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64),
        new CohortMacroRegime("2026-12-11", false, false, true, null), items);

    // One held stock with every risk value present.
    private static CohortMonitorItem HeldItem(string ticker, string action) => new(ticker, "monitored", true, "2026-12-11", $"ticker:{ticker}", "Technology",
        180m, 0.03m, 80_000_000m, -0.05m, 0.04m, false, false, 2.0m, false, false, null,
        null, new CohortCatalystSignal("NEUTRAL", null, false, false, null, false, []), action, "signal", [], false);

    // The same setup with a clock the test can move.
    private (CohortPaperExecutionEngine Engine, FakeCohortBroker Broker, CohortPaperStateStore Store) HeldAbnbSetup(
        CohortOrderSnapshot? stop, out MovableClock clock, string? sellSignal = null) =>
        HeldAbnbSetup(stop, sellSignal, time: clock = new MovableClock { UtcNow = OpenUtc.AddMinutes(20) });

    // The stop attached to the recorded ABNB buy, which the automatic buyer may cancel for a sale.
    private static CohortOrderSnapshot OwnAbnbStop() => MakeStop("own-leg", 15m) with
    {
        OrderClass = "oto", StopPrice = 167.70m, TimeInForce = "day",
        ParentOrderId = "abnb-entry", ParentClientOrderId = "TFCOH-MID-20261211-ABNB-B0"
    };

    // A clock that stands still until a test moves it.
    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    // The same setup with Market Predictor's answers in the test's hand.
    private (CohortPaperExecutionEngine Engine, FakeCohortBroker Broker, CohortPaperStateStore Store) HeldAbnbWithAnswers(
        out FakeCohortSignalSource signals, CohortSleeveConfig? part = null, TimeProvider? time = null, CohortDecisionLog? decisions = null) =>
        HeldAbnbSetup(OwnAbnbStop(), answers: signals = new FakeCohortSignalSource(), part: part, time: time, decisions: decisions);

    // One earlier 15-share ABNB lot with the given open stop, plus a fresh buy signal for MSTR.
    private (CohortPaperExecutionEngine Engine, FakeCohortBroker Broker, CohortPaperStateStore Store) HeldAbnbSetup(
        CohortOrderSnapshot? stop, string? sellSignal = null, DateOnly? entryDate = null, string? secondCandidate = null, TimeProvider? time = null, FakeCohortSignalSource? answers = null,
        CohortSleeveConfig? part = null, CohortDecisionLog? decisions = null)
    {
        part ??= CohortPaperOptions.DefaultSleeves[1];
        var nowUtc = OpenUtc.AddMinutes(20);
        var bought = entryDate ?? new DateOnly(2026, 12, 11);
        const string entryId = "TFCOH-MID-20261211-ABNB-B0";
        var state = new CohortPaperStateDocument();
        state.Sleeves[part.Cohort] = new CohortSleeveState
        {
            Cohort = part.Cohort,
            Lots = [new CohortHeldLot("ABNB", 15, bought, 185.56m, 167.70m, entryId, false)],
            Orders = [new(entryId, "abnb-entry", "ABNB", "buy", 15, 185.79m, 167.70m, "entry", bought, nowUtc)]
        };
        var store = new CohortPaperStateStore(tempDir);
        store.Save(state);
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("ABNB", 15m, 2700m, 185.56m, 0m) },
            Quotes =
            {
                ["ABNB"] = new("ABNB", 180.00m, 180.10m, nowUtc.AddSeconds(-4)),
                ["MSTR"] = new("MSTR", 199.90m, 200.00m, nowUtc.AddSeconds(-4)),
                ["CEG"] = new("CEG", 199.90m, 200.00m, nowUtc.AddSeconds(-4))
            }
        };
        if (stop is not null) broker.OpenOrders.Add(stop);
        var signals = answers ?? new FakeCohortSignalSource();
        signals.Shortlists["midcap_liquid"] = MakeShortlist("midcap_liquid", [.. new[] { "MSTR", secondCandidate }.OfType<string>()
            .Select(symbol => MakeCand(symbol, "BUY", refClose: 200m, atrPct: 0.03m))]);
        if (sellSignal is not null)
        {
            signals.Monitors["midcap_liquid"] = new CohortMonitorResult("midcap_liquid", "available", null, "2026-12-11", "2026-12-14",
                CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64),
                new CohortMacroRegime("2026-12-11", false, false, true, null),
                [new CohortMonitorItem("ABNB", "monitored", true, "2026-12-11", "ticker:ABNB", "Technology",
                    180m, 0.03m, 80_000_000m, -0.05m, 0.04m, false, false, 2.0m, false, false, null,
                    null, null, sellSignal, "signal", [], false)]);
        }
        var engine = new CohortPaperExecutionEngine(MakeOptions(dryRun: false, [part]), broker,
            signals, store, admission, lossCheck, time ?? new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance, decisions);
        return (engine, broker, store);
    }

    // An open ABNB sell stop as Alpaca reports it.
    private static CohortOrderSnapshot MakeStop(string clientOrderId, decimal shares, string status = "new") =>
        new("abnb-stop", clientOrderId, "ABNB", "sell", "stop", "simple", status, shares, 0m, null, null, 171.23m)
        {
            TimeInForce = "gtc"
        };

    private CohortPaperOptions MakeOptions(bool dryRun, IReadOnlyList<CohortSleeveConfig> sleeves) => new(
        Enabled: true, DryRun: dryRun, ExpectedAccountId: AccountId, StateDirectory: tempDir,
        OpeningBufferMinutes: 15, ClosingCutoffMinutes: 15, BuyLimitCollarPct: 0.0020m,
        SellLimitCollarPct: 0.0025m, SpyLimitCollarPct: 0.0010m, MaxChaseGapPct: 0.04m,
        MaxAdverseGapPct: -0.05m, MaxBidAskSpreadPct: 0.015m, QuoteMaxAgeSeconds: 60,
        PollIntervalSeconds: 60, Sleeves: sleeves, ApprovedModelSha256: new string('b', 64));

    private static CohortShadowShortlist MakeShortlist(
        string cohort,
        IReadOnlyList<CohortShadowCandidate> cands,
        bool macro2of3Stress = false) => new(
        cohort, "2026-12-11", "2026-12-14",
        new DateTimeOffset(2026, 12, 11, 21, 30, 0, TimeSpan.Zero), OpenUtc,
        "prospective_shadow_only", true, false,
        new string('b', 64), new string('a', 64),
        new CohortMacroRegime("2026-12-11", macro2of3Stress, cands.Any(c => c.VixBackwardation == true), true, null),
        cands);

    private static CohortShadowCandidate MakeCand(
        string ticker, string action, decimal refClose, decimal atrPct = 0.025m,
        decimal? dtc = null, bool? dtcVeto = null, bool? overnightEarn = null, bool? vixBack = null) => new(
            1, $"ticker:{ticker}", ticker, "Technology", 0.9m, 0.066m, false,
            refClose, atrPct, 100_000_000m, -0.05m, 0.04m, false, vixBack, dtc, dtcVeto, overnightEarn, null,
            null, null, action, false);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeCohortBroker(DateTimeOffset nowUtc, bool isOpen, string accountId) : ICohortPaperBroker
    {
        public List<CohortPositionSnapshot> Positions { get; } = [];
        public List<CohortOrderSnapshot> OpenOrders { get; } = [];
        public List<CohortOrderSnapshot> OrderHistory { get; } = [];
        public Dictionary<string, CohortQuoteSnapshot> Quotes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<CohortOrderRequest> SubmittedOrders { get; } = [];
        public List<CohortStopOrderRequest> SubmittedStopOrders { get; } = [];
        public List<string> CanceledOrderIds { get; } = [];
        public Exception? NextSellException { get; set; }
        public bool KeepCancelPending { get; set; }
        public Action? OnQuote { get; set; }
        public Action? OnPositions { get; set; }
        public Exception? NextBuyException { get; set; }
        public Exception? NextStopException { get; set; }
        private bool rateLimited;

        public Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct) =>
            Task.FromResult(new CohortAccountSnapshot(accountId, "ACTIVE", 200_000m, 200_000m, 250_000m, false, false));

        public Task<CohortBrokerClock> GetClockAsync(CancellationToken ct) =>
            Task.FromResult(new CohortBrokerClock(nowUtc, isOpen, OpenUtc, CloseUtc));

        public Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct) =>
            Task.FromResult<CohortMarketSession?>(new CohortMarketSession(date, OpenUtc, CloseUtc));

        public Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct)
        {
            OnPositions?.Invoke();
            rateLimited = false;
            return Task.FromResult<IReadOnlyList<CohortPositionSnapshot>>(Positions.ToArray());
        }

        public Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>(OpenOrders.ToArray());

        // Returns either an open order or a previously recorded/terminal order by exact client ID.
        // Right after "too many requests" the next lookup is refused as well.
        public Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct)
        {
            if (rateLimited) throw new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests);
            return Task.FromResult(AllKnownOrders().FirstOrDefault(o => o.ClientOrderId == clientOrderId));
        }

        // Throw a prepared failure once; "too many requests" lasts until the next account read.
        private void ThrowIfPrepared(Exception? failure)
        {
            if (failure is null) return;
            rateLimited = failure is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
            throw failure;
        }

        // Returns the finished orders of one stock with their attached orders, as Alpaca's order history does.
        public Task<IReadOnlyList<CohortOrderSnapshot>> GetClosedOrdersAsync(string symbol, DateTimeOffset submittedAfterUtc, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>(OrderHistory.SelectMany(o => o.Legs.Prepend(o))
                .Where(o => o.Symbol == symbol && o.Status is ("filled" or "canceled" or "expired")).ToArray());

        // Returns an open or terminal order (including nested child legs) by exact broker UUID.
        public Task<CohortOrderSnapshot?> FindOrderByIdAsync(string brokerOrderId, CancellationToken ct) =>
            Task.FromResult(AllKnownOrders().SelectMany(o => o.Legs.Prepend(o)).FirstOrDefault(o => o.OrderId == brokerOrderId));

        public Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct)
        {
            OnQuote?.Invoke();
            return Task.FromResult(Quotes.TryGetValue(symbol, out var q) ? q : new CohortQuoteSnapshot(symbol, null, null, null));
        }

        public Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct)
        {
            var failure = request.Side == "buy" ? NextBuyException : NextSellException;
            if (request.Side == "buy") NextBuyException = null;
            else NextSellException = null;
            ThrowIfPrepared(failure);
            SubmittedOrders.Add(request);
            var orderId = Guid.NewGuid().ToString();
            CohortOrderSnapshot[] legs = request.AttachedStopLossPrice is { } stopPrice
                ? [new CohortOrderSnapshot(Guid.NewGuid().ToString(), $"{request.ClientOrderId}-stop", request.Symbol,
                    "sell", "stop", "oto", "held", request.WholeQuantity, 0m, null, null, stopPrice)
                    { ParentOrderId = orderId, ParentClientOrderId = request.ClientOrderId, TimeInForce = "day" }]
                : [];
            var snapshot = new CohortOrderSnapshot(
                orderId, request.ClientOrderId, request.Symbol, request.Side,
                "limit", request.AttachedStopLossPrice.HasValue ? "oto" : "simple", "new",
                request.WholeQuantity, 0m, null, request.LimitPrice, request.AttachedStopLossPrice)
            {
                TimeInForce = "day",
                Legs = legs
            };
            OpenOrders.Add(snapshot);
            OrderHistory.Add(snapshot);
            return Task.FromResult(snapshot);
        }

        // Records a standalone regular-session GTC protective sell stop and adds it to open broker orders.
        public Task<CohortOrderSnapshot> SubmitStopOrderAsync(CohortStopOrderRequest request, CancellationToken ct)
        {
            var failure = NextStopException;
            NextStopException = null;
            ThrowIfPrepared(failure);
            SubmittedStopOrders.Add(request);
            var snapshot = new CohortOrderSnapshot(
                Guid.NewGuid().ToString(), request.ClientOrderId, request.Symbol, "sell",
                "stop", "simple", "new", request.WholeQuantity, 0m, null, null, request.StopPrice)
            {
                TimeInForce = "gtc"
            };
            OpenOrders.Add(snapshot);
            OrderHistory.Add(snapshot);
            return Task.FromResult(snapshot);
        }

        // Transitions an open order to canceled (or pending_cancel when configured) and records its history for lookup.
        public Exception? CancelException { get; set; }

        public Task CancelOrderAsync(string brokerOrderId, CancellationToken ct)
        {
            if (CancelException is not null) throw CancelException;
            CanceledOrderIds.Add(brokerOrderId);
            var openIndex = OpenOrders.FindIndex(o => o.OrderId == brokerOrderId);
            if (openIndex >= 0)
            {
                var updated = OpenOrders[openIndex] with { Status = KeepCancelPending ? "pending_cancel" : "canceled" };
                if (KeepCancelPending)
                    OpenOrders[openIndex] = updated;
                else
                    OpenOrders.RemoveAt(openIndex);
                UpsertHistory(updated);
            }
            return Task.CompletedTask;
        }

        // Marks a submitted order as broker-filled so fill-based lot reconciliation observes the terminal fill.
        public void MarkOrderFilled(string clientOrderId, decimal filledQty)
        {
            var existing = AllKnownOrders().First(o => o.ClientOrderId == clientOrderId);
            var filled = existing with { Status = "filled", FilledQuantity = filledQty };
            OpenOrders.RemoveAll(o => o.ClientOrderId == clientOrderId);
            UpsertHistory(filled);
        }

        // Marks an OTO entry filled while expiring its attached DAY stop leg to test overnight GTC stop restoration.
        public void MarkOtoEntryFilledWithExpiredDayStop(string clientOrderId, decimal filledQty)
        {
            var existing = AllKnownOrders().First(o => o.ClientOrderId == clientOrderId);
            var expiredLegs = existing.Legs.Select(l => l with { Status = "expired" }).ToArray();
            var filled = existing with { Status = "filled", FilledQuantity = filledQty, Legs = expiredLegs };
            OpenOrders.RemoveAll(o => o.ClientOrderId == clientOrderId || o.ParentClientOrderId == clientOrderId);
            UpsertHistory(filled);
        }

        private IEnumerable<CohortOrderSnapshot> AllKnownOrders() => OpenOrders.Concat(OrderHistory);

        private void UpsertHistory(CohortOrderSnapshot order)
        {
            OrderHistory.RemoveAll(o => o.OrderId == order.OrderId);
            OrderHistory.Add(order);
        }
    }

    private sealed class FakeCohortSignalSource : ICohortSignalSource
    {
        public Dictionary<string, CohortShadowShortlist> Shortlists { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CohortMonitorResult> Monitors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ListRequests { get; private set; }
        public int MonitorRequests { get; private set; }

        public Task<CohortShadowShortlist> GetLatestShadowAsync(string cohort, int topK, CancellationToken ct)
        {
            ListRequests++;
            return Task.FromResult(Shortlists.TryGetValue(cohort, out var s) ? s : CohortShadowShortlist.Unavailable(cohort, "unavailable", "missing"));
        }

        // Without an answer set by the test, every asked stock may stay.
        public Task<CohortMonitorResult> MonitorAsync(string cohort, IReadOnlyList<CohortMonitorPosition> positions, IReadOnlyList<string> watchlist, CancellationToken ct)
        {
            MonitorRequests++;
            return Task.FromResult(Monitors.TryGetValue(cohort, out var m) ? m
                : MonitorOf([.. positions.Select(position => HeldItem(position.Ticker, "HOLD"))]) with { Cohort = cohort });
        }
    }
}

// Loss limits that allow every buy until a test sets a refusal.
internal sealed class FixedLossCheck : ICohortEntryLossCheck
{
    public string? Refusal { get; set; }

    // Answer with the refusal the test set, or allow the buy.
    public Task<string?> GetRefusalAsync(DateOnly session, CancellationToken ct) => Task.FromResult(Refusal);
}
