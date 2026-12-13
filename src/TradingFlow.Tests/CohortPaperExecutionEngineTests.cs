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

    [Fact]
    public async Task RunCycle_MacroStress_CancelsOpenStopSellsStockAndParksInSpy()
    {
        var nowUtc = OpenUtc.AddMinutes(20); // 09:50 NY
        var store = new CohortPaperStateStore(tempDir);
        var initialState = new CohortPaperStateDocument();
        initialState.Sleeves["sp500"] = new CohortSleeveState
        {
            Cohort = "sp500",
            Lots = [new CohortHeldLot("CEG", 15, new DateOnly(2026, 12, 10), 200m, 180m, "TFCOH-SP5-20261210-CEG-B0", false)]
        };
        store.Save(initialState);

        var stopUuid = Guid.NewGuid().ToString();
        var broker = new FakeCohortBroker(nowUtc, isOpen: true, AccountId)
        {
            Positions = { new("CEG", 15m, 3000m, 200m, 0m) },
            OpenOrders = { new(stopUuid, "stop-leg-1", "CEG", "sell", "stop", "simple", "held", 15m, 0m, null, null, 180m) },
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

        var opts = MakeOptions(dryRun: false, sleeves: [CohortPaperOptions.DefaultSleeves[0]]);
        var engine = new CohortPaperExecutionEngine(opts, broker, signals, store, new FixedTimeProvider(nowUtc), NullLogger<CohortPaperExecutionEngine>.Instance);

        // Cycle 1: Cancels protective stop and submits collared Day Limit Sell on CEG
        await engine.RunCycleAsync(CancellationToken.None);
        Assert.Contains(stopUuid, broker.CanceledOrderIds);
        var sell = Assert.Single(broker.SubmittedOrders);
        Assert.Equal("sell", sell.Side);
        Assert.Equal("CEG", sell.Symbol);
        Assert.Equal(15, sell.WholeQuantity);
        Assert.Equal(199.50m, sell.LimitPrice); // 200.00 * (1 - 0.0025)

        // Cycle 2: After CEG fills flat, sleeve parks in SPY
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

    private CohortPaperOptions MakeOptions(bool dryRun, IReadOnlyList<CohortSleeveConfig> sleeves) => new(
        Enabled: true, DryRun: dryRun, ExpectedAccountId: AccountId, StateDirectory: tempDir,
        OpeningBufferMinutes: 15, ClosingCutoffMinutes: 15, BuyLimitCollarPct: 0.0020m,
        SellLimitCollarPct: 0.0025m, SpyLimitCollarPct: 0.0010m, MaxChaseGapPct: 0.04m,
        MaxAdverseGapPct: -0.05m, MaxBidAskSpreadPct: 0.015m, QuoteMaxAgeSeconds: 60,
        PollIntervalSeconds: 60, Sleeves: sleeves);

    private static CohortShadowShortlist MakeShortlist(string cohort, IReadOnlyList<CohortShadowCandidate> cands) => new(
        cohort, "2026-12-11", "2026-12-14",
        new DateTimeOffset(2026, 12, 11, 21, 30, 0, TimeSpan.Zero), OpenUtc,
        "prospective_shadow_only", true, false,
        new string('b', 64), new string('a', 64),
        new CohortMacroRegime("2026-12-11", false, cands.Any(c => c.VixBackwardation == true), true, null),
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
        public Dictionary<string, CohortQuoteSnapshot> Quotes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<CohortOrderRequest> SubmittedOrders { get; } = [];
        public List<string> CanceledOrderIds { get; } = [];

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

        public Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct) =>
            Task.FromResult(OpenOrders.FirstOrDefault(o => o.ClientOrderId == clientOrderId));

        public Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct) =>
            Task.FromResult(Quotes.TryGetValue(symbol, out var q) ? q : new CohortQuoteSnapshot(symbol, null, null, null));

        public Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct)
        {
            SubmittedOrders.Add(request);
            return Task.FromResult(new CohortOrderSnapshot(
                Guid.NewGuid().ToString(), request.ClientOrderId, request.Symbol, request.Side,
                "limit", request.AttachedStopLossPrice.HasValue ? "oto" : "simple", "new",
                request.WholeQuantity, 0m, null, request.LimitPrice, request.AttachedStopLossPrice));
        }

        public Task CancelOrderAsync(string brokerOrderId, CancellationToken ct)
        {
            CanceledOrderIds.Add(brokerOrderId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCohortSignalSource : ICohortSignalSource
    {
        public Dictionary<string, CohortShadowShortlist> Shortlists { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CohortMonitorResult> Monitors { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<CohortShadowShortlist> GetLatestShadowAsync(string cohort, int topK, CancellationToken ct) =>
            Task.FromResult(Shortlists.TryGetValue(cohort, out var s) ? s : CohortShadowShortlist.Unavailable(cohort, "unavailable", "missing"));

        public Task<CohortMonitorResult> MonitorAsync(string cohort, IReadOnlyList<CohortMonitorPosition> positions, IReadOnlyList<string> watchlist, CancellationToken ct) =>
            Task.FromResult(Monitors.TryGetValue(cohort, out var m) ? m : new CohortMonitorResult(cohort, "available", null, "2026-12-11", "2026-12-14", CohortMonitorResult.LiveSourceMode, new string('a', 64), new string('b', 64), new CohortMacroRegime("2026-12-11", false, false, true, null), []));
    }
}
