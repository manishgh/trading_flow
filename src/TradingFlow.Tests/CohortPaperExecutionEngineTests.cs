using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.CohortPaper;

namespace TradingFlow.Tests;

public sealed class CohortPaperExecutionEngineTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"tf-cohort-paper-{Guid.NewGuid():N}");
    private static readonly string AccountId = "a2f2e069-9dc3-48b9-ada5-6aa25526c38d";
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
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
                    new CohortMacroRegime("2026-12-11", false, true, true, null, true),
                [
                    new CohortMonitorItem("CEG", "monitored", true, "2026-12-10", "ticker:CEG", "Utilities",
                        200m, 0.025m, 100_000_000m, -0.05m, 0.04m, false, true, 1.5m, false, false, null,
                        null, null, "SELL_MACRO_PANIC", "VIX backwardation panic", [], false)
                ])
            }
        };

        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
    [InlineData(true, "2026-12-14", false, "parity_blocked")]
    [InlineData(true, "2026-12-14", null, "parity_blocked")]
    public async Task RunCycle_RejectsStockAndDefensiveBuysWithoutCurrentSessionAndParity(
        bool stress, string intendedSession, bool? parity, string blockedState)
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
                ["sp500"] = MakeShortlist("sp500", [MakeCand("AAPL", "BUY", refClose: 200m, vixBack: stress)], parity)
                    with { IntendedEntryDate = intendedSession }
            }
        };
        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir),
            new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir),
            new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store,
            new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun: false, sleeves: CohortPaperOptions.DefaultSleeves);
        var engine = new CohortPaperExecutionEngine(opts, broker, new FakeCohortSignalSource(), new CohortPaperStateStore(tempDir),
            new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunCycleAsync(CancellationToken.None));
        Assert.Empty(broker.SubmittedOrders);
    }

    [Theory]
    [InlineData("current", true, "parity_blocked")]
    [InlineData("stale", false, "parity_blocked")]
    [InlineData("historical", false, "parity_blocked")]
    [InlineData("different_manifest", false, "parity_blocked")]
    [InlineData("retrospective", false, "entry_session_blocked")]
    // Hold ownership fixed so each case isolates whether the monitor can authorize this exit.
    public async Task RunCycle_BlocksBuyWithoutParityAndRequiresCurrentProspectiveExitEvidence(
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
                    [MakeCand("MSTR", "BUY", refClose: 200m, atrPct: 0.03m, dtc: 3.0m)],
                    bundleScorerParity: false)
            },
            Monitors =
            {
                ["midcap_liquid"] = new CohortMonitorResult("midcap_liquid", "available", null, "2026-12-11", "2026-12-14",
                    CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64),
                    new CohortMacroRegime("2026-12-11", false, false, true, null, false),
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
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        Assert.Equal(false, sleeve.BundleScorerParity);
        Assert.Empty(broker.CanceledOrderIds);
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

        var disabledSp500 = CohortPaperOptions.DefaultSleeves[0] with { Enabled = false };
        var opts = MakeOptions(dryRun: false, sleeves: [disabledSp500]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir), new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun: false, sleeves: CohortPaperOptions.DefaultSleeves);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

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
        var opts = MakeOptions(false, [CohortPaperOptions.DefaultSleeves[0] with { Enabled = enabled }]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, new CohortPaperStateStore(tempDir),
            new FixedTimeProvider(now), NullLogger<CohortPaperExecutionEngine>.Instance);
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
        var engine = new CohortPaperExecutionEngine(MakeOptions(false, [CohortPaperOptions.DefaultSleeves[0]]),
            broker, signals, store, new FixedTimeProvider(now), NullLogger<CohortPaperExecutionEngine>.Instance);
        var result = await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains("New buys blocked", result.Summary);
        Assert.Empty(broker.SubmittedOrders);
        Assert.Empty(broker.SubmittedStopOrders);
        Assert.Empty(broker.CanceledOrderIds);
        Assert.Single(store.Load().Sleeves["sp500"].Lots);
    }

    private CohortPaperOptions MakeOptions(bool dryRun, IReadOnlyList<CohortSleeveConfig> sleeves) => new(
        Enabled: true, DryRun: dryRun, ExpectedAccountId: AccountId, StateDirectory: tempDir,
        OpeningBufferMinutes: 15, ClosingCutoffMinutes: 15, BuyLimitCollarPct: 0.0020m,
        SellLimitCollarPct: 0.0025m, SpyLimitCollarPct: 0.0010m, MaxChaseGapPct: 0.04m,
        MaxAdverseGapPct: -0.05m, MaxBidAskSpreadPct: 0.015m, QuoteMaxAgeSeconds: 60,
        PollIntervalSeconds: 60, Sleeves: sleeves);

    private static CohortShadowShortlist MakeShortlist(
        string cohort,
        IReadOnlyList<CohortShadowCandidate> cands,
        bool? bundleScorerParity = true,
        bool macro2of3Stress = false) => new(
        cohort, "2026-12-11", "2026-12-14",
        new DateTimeOffset(2026, 12, 11, 21, 30, 0, TimeSpan.Zero), OpenUtc,
        "prospective_shadow_only", true, false,
        new string('b', 64), new string('a', 64),
        new CohortMacroRegime("2026-12-11", macro2of3Stress, cands.Any(c => c.VixBackwardation == true), true, null, bundleScorerParity),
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

        public Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct) =>
            Task.FromResult(new CohortAccountSnapshot(accountId, "ACTIVE", 200_000m, 200_000m, 250_000m, false, false));

        public Task<CohortBrokerClock> GetClockAsync(CancellationToken ct) =>
            Task.FromResult(new CohortBrokerClock(nowUtc, isOpen, OpenUtc, CloseUtc));

        public Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct) =>
            Task.FromResult<CohortMarketSession?>(new CohortMarketSession(date, OpenUtc, CloseUtc));

        public Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortPositionSnapshot>>(Positions.ToArray());

        public Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CohortOrderSnapshot>>(OpenOrders.ToArray());

        // Returns either an open order or a previously recorded/terminal order by exact client ID.
        public Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct) =>
            Task.FromResult(AllKnownOrders().FirstOrDefault(o => o.ClientOrderId == clientOrderId));

        // Returns an open or terminal order (including nested child legs) by exact broker UUID.
        public Task<CohortOrderSnapshot?> FindOrderByIdAsync(string brokerOrderId, CancellationToken ct) =>
            Task.FromResult(AllKnownOrders().SelectMany(o => o.Legs.Prepend(o)).FirstOrDefault(o => o.OrderId == brokerOrderId));

        public Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct) =>
            Task.FromResult(Quotes.TryGetValue(symbol, out var q) ? q : new CohortQuoteSnapshot(symbol, null, null, null));

        public Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct)
        {
            if (request.Side == "sell" && NextSellException is { } ex)
            {
                NextSellException = null;
                throw ex;
            }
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
        public Task CancelOrderAsync(string brokerOrderId, CancellationToken ct)
        {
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

        public Task<CohortShadowShortlist> GetLatestShadowAsync(string cohort, int topK, CancellationToken ct) =>
            Task.FromResult(Shortlists.TryGetValue(cohort, out var s) ? s : CohortShadowShortlist.Unavailable(cohort, "unavailable", "missing"));

        public Task<CohortMonitorResult> MonitorAsync(string cohort, IReadOnlyList<CohortMonitorPosition> positions, IReadOnlyList<string> watchlist, CancellationToken ct) =>
            Task.FromResult(Monitors.TryGetValue(cohort, out var m) ? m : new CohortMonitorResult(cohort, "available", null, "2026-12-11", "2026-12-14", CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64), new CohortMacroRegime("2026-12-11", false, false, true, null, true), []));
    }
}
