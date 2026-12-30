using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Cli;
using TradingFlow.Data.Catalysts;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Tests;

/// <summary>
/// Focused verification tests for Checkpoint 1 deliverables:
/// 2.1 (cash_reserve_pct), 1C (max_new_entries_per_session), 2.3 (BacktestArtifactIntegrity exact fill rounding),
/// 2.5 (catalyst filter diagnostics + fail-closed guard), 2.2 (collect-sip-quiet-intervals CLI), and Bug-S1 (symmetric short news veto).
/// </summary>
public sealed class Checkpoint1SystemGapsTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 1, 5, 14, 30, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // 2.1 & 1C — YAML Parsing, Bounds Validation, and Hash Preservation
    // -------------------------------------------------------------------------

    [Fact]
    public void PortfolioConfig_DefaultValuesOmittedFromJson_PreservingCanonicalHashes()
    {
        var portfolio = new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true);
        var json = JsonSerializer.Serialize(portfolio);

        Assert.DoesNotContain("CashReservePct", json, StringComparison.Ordinal);
        Assert.DoesNotContain("MaxNewEntriesPerSession", json, StringComparison.Ordinal);

        var configured = portfolio with { CashReservePct = 15m, MaxNewEntriesPerSession = 2 };
        var configuredJson = JsonSerializer.Serialize(configured);
        Assert.Contains("\"CashReservePct\":15", configuredJson, StringComparison.Ordinal);
        Assert.Contains("\"MaxNewEntriesPerSession\":2", configuredJson, StringComparison.Ordinal);
    }

    [Fact]
    public void SimpleYamlReader_ParsesAndValidatesCashReserveAndMaxNewEntriesPerSession()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var validPath = Path.Combine(tempDir, "valid.yaml");
            File.WriteAllText(validPath, BuildRunYaml(extraPortfolioLines: "  cash_reserve_pct: 12.5\n  max_new_entries_per_session: 3"));
            var reader = new SimpleYamlReader();
            var parsed = reader.ReadBacktestRun(validPath);

            Assert.Equal(12.5m, parsed.Portfolio.CashReservePct);
            Assert.Equal(3, parsed.Portfolio.MaxNewEntriesPerSession);

            var badReserveLow = Path.Combine(tempDir, "bad-reserve-low.yaml");
            File.WriteAllText(badReserveLow, BuildRunYaml(extraPortfolioLines: "  cash_reserve_pct: -1"));
            Assert.Throws<InvalidOperationException>(() => reader.ReadBacktestRun(badReserveLow));

            var badReserveHigh = Path.Combine(tempDir, "bad-reserve-high.yaml");
            File.WriteAllText(badReserveHigh, BuildRunYaml(extraPortfolioLines: "  cash_reserve_pct: 96"));
            Assert.Throws<InvalidOperationException>(() => reader.ReadBacktestRun(badReserveHigh));

            var badCap = Path.Combine(tempDir, "bad-cap.yaml");
            File.WriteAllText(badCap, BuildRunYaml(extraPortfolioLines: "  max_new_entries_per_session: 0"));
            Assert.Throws<InvalidOperationException>(() => reader.ReadBacktestRun(badCap));

            var conflictingGrossAndReserve = Path.Combine(tempDir, "bad-gross-reserve.yaml");
            File.WriteAllText(conflictingGrossAndReserve, BuildRunYaml(extraPortfolioLines: "  max_gross_exposure_pct: 200\n  cash_reserve_pct: 10"));
            var conflictEx = Assert.Throws<InvalidOperationException>(() => reader.ReadBacktestRun(conflictingGrossAndReserve));
            Assert.Contains("max_gross_exposure_pct", conflictEx.Message, StringComparison.Ordinal);

            var directConflict = new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true,
                MaxGrossExposurePct: 200m, CashReservePct: 5m);
            Assert.Throws<InvalidOperationException>(() => directConflict.ValidateControls());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2.1 — CashReservePct Backtest Admission Capacity
    // -------------------------------------------------------------------------

    // With both settings off the capacity stays the usual one; a sale at the same open frees its slot and marked value, a stop
    // inside the bar does not; marked equity adds the gains of held positions at their last close.
    [Fact]
    public void AdmissionCapacity_IsUnchangedWhenOffAndCountsSwapsAndMarksWhenOn()
    {
        var open = new DateTimeOffset(2026, 8, 3, 4, 0, 0, TimeSpan.Zero);
        ActiveBacktestExecution Held(string ticker, DateTimeOffset? exit, string? reason) =>
            new(ticker, "s", "s", open.AddDays(-30), 100, 10_000m) { PlannedExitTimestamp = exit, PlannedExitReason = reason, LastClose = 110m };
        var held = new[] { Held("A", null, null), Held("B", open, "max_hold"), Held("C", open, "stop_loss") };
        var off = new PortfolioConfig(100_000m, 1m, 32.5m, 3, 0m, 0m, 1, true);

        Assert.Equal(new AdmissionCapacity(3, 100_000m / 3, 70_000m, 100_000m),
            BacktestRunner.MeasureAdmissionCapacity(off, 100_000m, held, open));
        var on = off with { SameOpenExitsReleaseCapacity = true, SizeFromMarkedEquity = true };
        // B is released, C is not. Marked equity adds 3 x 100 x (110 - 100). The 2.5% that three slots of 32.5% leave unused
        // (2,575 of 103,000) stays in cash: 70,000 + 11,000 - 2,575.
        Assert.Equal(new AdmissionCapacity(2, 103_000m / 3, 78_425m, 103_000m),
            BacktestRunner.MeasureAdmissionCapacity(on, 100_000m, held, open));
    }

    // A Monday morning expects Friday as the last finished session; a day missing in the calendar is an error and no holiday.
    [Fact]
    public void ExpectedSessions_SkipTheWeekendAndRefuseAMissingCalendarDay()
    {
        var calendar = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var day = new DateOnly(2026, 5, 1); day <= new DateOnly(2026, 6, 8); day = day.AddDays(1))
            calendar[day] = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? MarketSessionSchedule.Closed(day) : MarketSessionSchedule.RegularDay(day);
        var monday = DateTimeOffset.Parse("2026-06-08T04:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(new DateOnly(2026, 6, 5), TradingFlow.Engine.Strategies.ExchangeSessionCalendar.ExpectedCompletedSessions(calendar, monday, 21)[^1]);
        calendar.Remove(new DateOnly(2026, 6, 7));
        Assert.Throws<InvalidDataException>(() => TradingFlow.Engine.Strategies.ExchangeSessionCalendar.ExpectedCompletedSessions(calendar, monday, 21));
    }

    [Fact]
    public void MeasureAdmissionCapacity_EnforcesCashReservePct_AndMaxWithSwapReserve()
    {
        var open = BaseUtc;
        var basePortfolio = new PortfolioConfig(100_000m, 1m, 25m, 4, 0m, 0m, 1, true, CashReservePct: 20m);
        var held = new[]
        {
            new ActiveBacktestExecution("AAPL", "Test Strategy", "strat-1", open.AddDays(-1), 750, 75_000m)
            {
                PlannedExitTimestamp = open.AddDays(3),
                PlannedExitReason = "max_hold",
                LastClose = 100m
            }
        };

        var capacity = BacktestRunner.MeasureAdmissionCapacity(basePortfolio, 100_000m, held, open);
        // 100_000 - 75_000 reserved - 20_000 cash reserve = 5_000 available
        Assert.Equal(5_000m, capacity.AvailableValue);

        // When reserve exceeds remaining unreserved cash, available clamps to 0.
        var fullReserved = new[]
        {
            new ActiveBacktestExecution("AAPL", "Test Strategy", "strat-1", open.AddDays(-1), 850, 85_000m)
            {
                PlannedExitTimestamp = open.AddDays(3),
                PlannedExitReason = "max_hold",
                LastClose = 100m
            }
        };
        var exhausted = BacktestRunner.MeasureAdmissionCapacity(basePortfolio, 100_000m, fullReserved, open);
        Assert.Equal(0m, exhausted.AvailableValue);

        // With SameOpenExitsReleaseCapacity=true (3 x 32.5% -> 2.5% swap reserve), CashReservePct=10% takes precedence via Math.Max.
        var swapPortfolio = new PortfolioConfig(
            100_000m, 1m, 32.5m, 3, 0m, 0m, 1, true,
            SameOpenExitsReleaseCapacity: true,
            CashReservePct: 10m);
        var swapCapacity = BacktestRunner.MeasureAdmissionCapacity(swapPortfolio, 100_000m, [], open);
        Assert.Equal(90_000m, swapCapacity.AvailableValue);
    }

    // -------------------------------------------------------------------------
    // 1C — MaxNewEntriesPerSession in BacktestRunner (NY Session Date)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task BacktestRunner_MaxNewEntriesPerSession_CapsDailyAdmissionsPerNewYorkSession()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildThreeTickerMultiDayBars();
            var strategy = CreateSimpleDailyLongStrategy("cap_test_strat", "Cap Test Strategy");
            var run = CreateDailyBacktestConfig(tempDir, ["AAA", "BBB", "CCC"], bars.Min(b => b.Timestamp), bars.Max(b => b.Timestamp)) with
            {
                Portfolio = new PortfolioConfig(
                    100_000m, 2m, 25m, 10, 0m, 0m, 1, true,
                    MaxNewEntriesPerSession: 1)
            };

            var runner = new BacktestRunner(
                new SimpleYamlReader(),
                CreateEmptyCatalog(tempDir),
                marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
            var resultPath = Path.Combine(tempDir, "results", "cap-result.json");
            var result = await runner.RunAsync(run, [strategy], DateTimeOffset.UtcNow, resultPath, CancellationToken.None);

            Assert.NotNull(result.UnifiedPortfolio);
            // At most 1 new entry admitted per NY session date across all 3 tickers.
            var entriesBySession = result.UnifiedPortfolio!.CompletedTrades
                .GroupBy(t => TradingLimitDay.At(t.EntryTimestamp))
                .ToDictionary(g => g.Key, g => g.Count());
            Assert.NotEmpty(entriesBySession);
            Assert.All(entriesBySession.Values, count => Assert.True(count <= 1, $"Expected <= 1 entry per session, got {count}."));
            Assert.NotNull(result.UnifiedPortfolio.AdmissionRejectionCounts);
            Assert.True(
                result.UnifiedPortfolio.AdmissionRejectionCounts!.TryGetValue("portfolio_max_new_entries_per_session_reached", out var capRejects) &&
                capRejects > 0,
                "Expected excess same-session candidates to be rejected with portfolio_max_new_entries_per_session_reached.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2.1 & 1C — LiveRunner CashReservePct and MaxNewEntriesPerSession Enforcement
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LiveRunner_CashReservePct_RejectsEntryWhenBuyingPowerMinusReserveInsufficient()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true, CashReservePct: 60m),
                buyingPower: 55_000m,
                equity: 100_000m,
                existingOpenOrders: []);

            Assert.Equal(0, submittedCount);
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("cash_reserve_headroom_insufficient", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_CashReservePct_FailsClosedWhenOpenMarketBuyOrderLacksUsablePrice()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var pollTime = new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero);
            var unpriceableExternalOrder = new ActiveBrokerOrder(
                OrderId: "ext-mkt-buy-1",
                Ticker: "UNPRICED",
                Side: "buy",
                Status: "new",
                OrderType: "market",
                LimitPrice: null,
                StopPrice: null,
                Qty: 500m,
                CreatedAt: pollTime.AddMinutes(-5),
                ClientOrderId: "external-manual-order-1",
                FilledQuantity: 0m,
                FilledAveragePrice: null,
                UpdatedAt: pollTime.AddMinutes(-5));

            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true, CashReservePct: 5m),
                buyingPower: 200_000m,
                equity: 100_000m,
                existingOpenOrders: [unpriceableExternalOrder],
                fixedUtcNow: pollTime);

            Assert.Equal(0, submittedCount);
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("cash_reserve_pending_order_price_unavailable", StringComparison.Ordinal) &&
                a.RejectionReason.Contains("UNPRICED", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_MaxNewEntriesPerSession_BlocksEntryWhenSessionQuotaReached()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var pollTime = new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero);
            var existingTodayOrder = new ActiveBrokerOrder(
                OrderId: "existing-today-1",
                Ticker: "MSFT",
                Side: "buy",
                Status: "new",
                OrderType: "market",
                LimitPrice: null,
                StopPrice: null,
                Qty: 10m,
                CreatedAt: pollTime.AddMinutes(-20),
                ClientOrderId: "tf-existing-1",
                FilledQuantity: 0m,
                FilledAveragePrice: null,
                UpdatedAt: pollTime.AddMinutes(-20));

            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true, MaxNewEntriesPerSession: 1),
                buyingPower: 100_000m,
                equity: 100_000m,
                existingOpenOrders: [existingTodayOrder],
                fixedUtcNow: pollTime);

            Assert.Equal(0, submittedCount);
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("max_new_entries_per_session_reached", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_CashReservePct_On2xRegTMargin_RejectsWhenUninvestedEquityBelowReserve()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // 2x Reg-T margin: Equity=100k, LongMarketValue=96k -> uninvestedEquity=4k, BuyingPower=104k, CashReserve=5k -> headroom=-1k -> REJECTED!
            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true, CashReservePct: 5m),
                buyingPower: 104_000m,
                equity: 100_000m,
                existingOpenOrders: [],
                longMarketValue: 96_000m);

            Assert.Equal(0, submittedCount);
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("cash_reserve_headroom_insufficient", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_CashReservePct_ConcurrentMultiTickerWorkers_NeverOvershootsReserve()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Equity=100k, BuyingPower=100k, CashReservePct=60% -> total headroom=40k.
            // 3 tickers run concurrently with WorkerCount=3 and MaxPositionNotionalPct=25% (25k each = 75k if uncoordinated).
            // Atomic in-flight notional reservation must cap total submitted notional <= 40k (never breaching 60k reserve).
            var submittedOrders = new List<EntryOrderSubmission>();
            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 5m, 25m, 5, 0m, 0m, 1, true, CashReservePct: 60m),
                buyingPower: 100_000m,
                equity: 100_000m,
                existingOpenOrders: [],
                tickers: ["AAA", "BBB", "CCC"],
                workerCount: 3,
                onSubmitted: submission => { lock (submittedOrders) submittedOrders.Add(submission); });

            var totalSubmittedNotional = submittedOrders.Sum(s => s.Order.ShareQuantity * s.Order.LimitPrice);
            Assert.True(submittedCount >= 1 && submittedCount <= 2, $"Expected 1-2 entries within 40k headroom, got {submittedCount}.");
            Assert.True(totalSubmittedNotional <= 40_000m, $"Total submitted notional {totalSubmittedNotional:F2} breached 40,000 headroom.");
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("cash_reserve_headroom_insufficient", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_CashReservePct_DoesNotMislabelRiskBudgetRejectionAsCashReserve()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Equity=100k, CashReservePct=5% -> headroom=95k (plenty for 1 share @ ~$120),
            // but AccountRiskBudgetPct=0.001% ($1 risk budget vs ~$6 stop distance -> 0 shares by risk budget).
            // Must NOT falsely report cash_reserve_headroom_insufficient!
            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 0.001m, 100m, 5, 0m, 0m, 1, true, CashReservePct: 5m),
                buyingPower: 100_000m,
                equity: 100_000m,
                existingOpenOrders: []);

            Assert.Equal(0, submittedCount);
            Assert.DoesNotContain(audits, a =>
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("cash_reserve_headroom_insufficient", StringComparison.Ordinal));
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.Contains("do not permit one share", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LiveSessionEntryQuota_ConfirmSubmittedAfterNyMidnightRollover_DoesNotRegressOrWipeNextDay()
    {
        var quota = new LiveRunner.LiveSessionEntryQuota();
        var day1 = new DateOnly(2026, 2, 10);
        var day2 = new DateOnly(2026, 2, 11);

        Assert.True(quota.TryReserve(day1, "day1-intent-1", maxAllowed: 2, out _));

        // Midnight rolls over to Day 2 and Day 2 records an entry.
        quota.SyncBrokerEntries(day2, ["day2-broker-order-1"]);
        Assert.True(quota.TryReserve(day2, "day2-intent-2", maxAllowed: 2, out _));
        Assert.Equal(day2, quota.TrackedDate);
        Assert.Equal(2, quota.CurrentEntryCount);

        // Late Day 1 confirmation arrives after Day 2 has already started: must be ignored without regressing trackedDate or clearing Day 2.
        quota.ConfirmSubmitted(day1, "day1-intent-1", "day1-broker-order-1");
        Assert.Equal(day2, quota.TrackedDate);
        Assert.Equal(2, quota.CurrentEntryCount);

        // Backwards SyncBrokerEntries and TryReserve on Day 1 must also be ignored/rejected without altering Day 2.
        quota.SyncBrokerEntries(day1, ["stale-day1-order"]);
        Assert.Equal(day2, quota.TrackedDate);
        Assert.Equal(2, quota.CurrentEntryCount);
        Assert.False(quota.TryReserve(day1, "late-day1-intent", maxAllowed: 5, out _));
        Assert.Equal(day2, quota.TrackedDate);
        Assert.Equal(2, quota.CurrentEntryCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveRunner_FillHistoryUnavailableOrIncomplete_FailsClosedOnSessionEntryQuota(bool throwOnFillHistory)
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var pollTime = new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero);
            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true, MaxNewEntriesPerSession: 2),
                buyingPower: 100_000m,
                equity: 100_000m,
                existingOpenOrders: [],
                fixedUtcNow: pollTime,
                fillHistoryHandler: (_, sessionDate) =>
                {
                    if (throwOnFillHistory)
                    {
                        throw new HttpRequestException("Alpaca activities endpoint 503");
                    }

                    return Task.FromResult(new BrokerFillHistorySnapshot(
                        "paper-1", sessionDate, pollTime.AddSeconds(-1), pollTime,
                        TradingLimitDay.StartUtc(sessionDate), pollTime,
                        Complete: false, Activities: [], PageCount: 1, RawArchiveIds: []));
                });

            Assert.Equal(0, submittedCount);
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("session_entry_quota_fill_history_unavailable", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_BuyToCloseOrderAndFill_DoNotConsumeSessionEntryQuota()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var pollTime = new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero);
            var buyToCloseOpenOrder = new ActiveBrokerOrder(
                OrderId: "close-order-1",
                Ticker: "MSFT",
                Side: "buy",
                Status: "new",
                OrderType: "market",
                LimitPrice: null,
                StopPrice: null,
                Qty: 10m,
                CreatedAt: pollTime.AddMinutes(-15),
                ClientOrderId: "tf-close-1",
                FilledQuantity: 0m,
                FilledAveragePrice: null,
                UpdatedAt: pollTime.AddMinutes(-15),
                PositionIntent: "buy_to_close");

            var buyToCloseFill = new BrokerFillActivity(
                ActivityId: "act-1",
                BrokerOrderId: "close-fill-1",
                Symbol: "NVDA",
                Side: "buy",
                Quantity: 10m,
                CumulativeQuantity: 10m,
                FilledAtUtc: pollTime.AddMinutes(-10),
                PositionIntent: "buy_to_close");

            var (_, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true, MaxNewEntriesPerSession: 1),
                buyingPower: 100_000m,
                equity: 100_000m,
                existingOpenOrders: [buyToCloseOpenOrder],
                fixedUtcNow: pollTime,
                fillHistoryHandler: (_, sessionDate) => Task.FromResult(new BrokerFillHistorySnapshot(
                    "paper-1", sessionDate, pollTime.AddSeconds(-1), pollTime,
                    TradingLimitDay.StartUtc(sessionDate), pollTime,
                    Complete: true, Activities: [buyToCloseFill], PageCount: 1, RawArchiveIds: [])));

            // Neither the buy_to_close open order nor the buy_to_close fill consumed the 1-entry quota, so AAPL entry succeeds.
            Assert.Equal(1, submittedCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LiveRunner_AllLoadedLiveCatalystsMissingDecisionAvailableAt_FailsClosedForCatalystStrategy()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var pollTime = new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero);
            var baseStrategy = CreateSimpleDailyLongStrategy("live_news_veto", "Live News Veto") with
            {
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };
            var newsStrategy = baseStrategy with
            {
                EntryRules = baseStrategy.EntryRules with { VetoFreshNewsHours = 24m }
            };
            var unstampedCatalysts = new[]
            {
                new CatalystEvent("AAPL", pollTime.AddHours(-3), CatalystType.NewsReport, "Unstamped live article", 0.5m,
                    ReceivedAt: pollTime.AddHours(-2), DecisionAvailableAt: null,
                    ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt")
            };

            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                portfolio: new PortfolioConfig(100_000m, 1m, 20m, 5, 0m, 0m, 1, true),
                buyingPower: 100_000m,
                equity: 100_000m,
                existingOpenOrders: [],
                fixedUtcNow: pollTime,
                strategyOverride: newsStrategy,
                catalystProvider: new StubBacktestCatalystProvider(unstampedCatalysts),
                enableNews: true);

            Assert.Equal(0, submittedCount);
            Assert.Contains(audits, a =>
                a.Decision == "Rejected" &&
                a.RejectionReason is not null &&
                a.RejectionReason.StartsWith("catalyst_provenance_unavailable", StringComparison.Ordinal) &&
                a.RejectionReason.Contains("MissingDecisionAvailableAt: 1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2.3 — BacktestArtifactIntegrity Exact Unrounded Fill Arithmetic Regression
    // -------------------------------------------------------------------------

    [Fact]
    public async Task VerifyManifestAsync_FractionalSecFinraFees_ReconcilesExactUnroundedFillArithmetic()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Exact double-rounding trap:
            // Entry fill: 1 share @ 10.00000m (fee 0.00003m)
            // Exit fill:  1 share @ 11.00014m (fee 0.00003m)
            // Exact gross = 1.00014m -> Round(4) = 1.0001m
            // Exact fees  = 0.00006m -> Round(4) = 0.0001m
            // Exact net   = 1.00014m - 0.00006m = 1.00008m -> Round(4) = 1.0001m
            // (Old buggy double-rounded check expected 1.0001m - 0.0001m = 1.0000m and failed by 0.0001!)
            var manifestPath = await WriteFractionalFeeManifestAsync(tempDir, reportedNetProfit: 1.0001m);
            var verified = await BacktestArtifactIntegrity.VerifyManifestAsync(manifestPath);
            Assert.True(verified.PublicationComplete);

            // Tampering NetProfit by even 0.0001 must still fail verification.
            var tamperedDir = Path.Combine(tempDir, "tampered");
            Directory.CreateDirectory(tamperedDir);
            var tamperedManifest = await WriteFractionalFeeManifestAsync(tamperedDir, reportedNetProfit: 1.0000m);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                BacktestArtifactIntegrity.VerifyManifestAsync(tamperedManifest));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BacktestRunner_WithSecAndFinraFractionalFees_PassesBacktestResearchPublicationVerifyAsync()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildThreeTickerMultiDayBars();
            var strategy = CreateSimpleDailyLongStrategy("sec_fee_strat", "Sec Fee Strat") with
            {
                Execution = new ExecutionRules("1d", 7m, new ExecutionConfirmationRules(false, 6, "none", "none", "none", null, null))
            };
            var run = CreateDailyBacktestConfig(tempDir, ["AAA", "BBB"], bars.Min(b => b.Timestamp), bars.Max(b => b.Timestamp)) with
            {
                Portfolio = new PortfolioConfig(
                    100_000m, 2m, 25m, 5, 0m, 0m, 1, true,
                    SecFeeRate: 0.0000278m,
                    FinraTafPerShare: 0.000166m,
                    FinraTafCap: 8.30m)
            };

            var runner = new BacktestRunner(
                new SimpleYamlReader(),
                CreateEmptyCatalog(tempDir),
                marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
            var resultPath = Path.Combine(tempDir, "results", "sec-fee-result.json");
            var result = await runner.RunAsync(run, [strategy], DateTimeOffset.UtcNow, resultPath, CancellationToken.None);

            Assert.True(result.EconomicResultsComplete);
            Assert.NotNull(result.UnifiedPortfolio);
            Assert.NotEmpty(result.UnifiedPortfolio!.CompletedTrades);
            Assert.All(result.UnifiedPortfolio.CompletedTrades, t => Assert.True(t.Fees > 0m));

            var publication = await BacktestResearchPublication.VerifyAsync(
                result.ResultPath, CancellationToken.None, result.ArtifactManifestPath);
            Assert.False(String.IsNullOrWhiteSpace(publication.ManifestSha256));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OrderCompletedTradesForPublication_SortsByExitTimestampWithDeterministicTieBreakers()
    {
        var day1 = new DateTimeOffset(2026, 5, 2, 4, 0, 0, TimeSpan.Zero);
        var day2 = new DateTimeOffset(2026, 5, 3, 4, 0, 0, TimeSpan.Zero);
        var day5Utc = new DateTimeOffset(2026, 5, 6, 4, 0, 0, TimeSpan.Zero);
        var day5Edt = new DateTimeOffset(2026, 5, 6, 0, 0, 0, TimeSpan.FromHours(-4)); // identical instant to day5Utc
        var day10 = new DateTimeOffset(2026, 5, 11, 4, 0, 0, TimeSpan.Zero);

        var trades = new[]
        {
            new BacktestTrade("CIEN", "StratA", "long", day1, day10, 10, 100m, 110m, 95m, 120m, "max_hold_bars", 100m, 0m, 100m, CandidateId: "c-cien"),
            new BacktestTrade("APA", "StratA", "long", day2, day5Utc, 10, 30m, 29m, 29m, 35m, "stop_loss", -10m, 0m, -10m, CandidateId: "c-apa-later-entry"),
            new BacktestTrade("APA", "StratB", "long", day1, day5Edt, 10, 30m, 29m, 29m, 35m, "stop_loss", -10m, 0m, -10m, CandidateId: "c-apa-stratB"),
            new BacktestTrade("APA", "StratA", "long", day1, day5Utc, 10, 30m, 20m, 20m, 35m, "stop_loss", -1000m, 0m, -1000m, CandidateId: "c-apa-2"),
            new BacktestTrade("APA", "StratA", "long", day1, day5Edt, 10, 30m, 40m, 20m, 40m, "take_profit", 1000m, 0m, 1000m, CandidateId: "c-apa-1"),
            new BacktestTrade("FIVE", "StratA", "long", day1, day5Utc, 10, 50m, 48m, 48m, 60m, "stop_loss", -20m, 0m, -20m, CandidateId: "c-five")
        };

        var ordered = BacktestRunner.OrderCompletedTradesForPublication(trades);

        Assert.Equal(
            ["c-apa-1", "c-apa-2", "c-apa-stratB", "c-five", "c-apa-later-entry", "c-cien"],
            ordered.Select(t => t.CandidateId).ToArray());

        // Equal-exit-timestamp drawdown must be invariant to caller input order and match published trade sequence:
        // c-apa-1 (+1000 -> 11,000 HWM), then c-apa-2 (-1000 -> 10,000 => 9.0909% DD), not 10.0000% from reversed order.
        var equalExitPair = new[] { trades[3], trades[4] }; // input has c-apa-2 (-1000) before c-apa-1 (+1000)
        var reversedPair = new[] { trades[4], trades[3] };
        var ddFromUnsorted = Decimal.Round(BacktestRunner.CalculateMaxDrawdown(10_000m, equalExitPair), 4);
        var ddFromOrdered = Decimal.Round(BacktestRunner.CalculateMaxDrawdown(10_000m, reversedPair), 4);
        Assert.Equal(9.0909m, ddFromUnsorted);
        Assert.Equal(ddFromOrdered, ddFromUnsorted);
    }

    [Fact]
    public async Task BacktestRunner_OverlappingTradesExitingOutOfEntryOrder_WritesExitOrderedArtifactAndPassesVerification()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Construct bars for AAA and BBB where both enter on the same day, BBB stops out on the next session,
            // and AAA holds until max_hold_bars (4 sessions later) so EntryTimestamp/Ticker order diverges from ExitTimestamp order.
            var startDate = new DateOnly(2025, 11, 10);
            var tradingDays = new List<DateOnly>();
            for (var d = startDate; tradingDays.Count < 35; d = d.AddDays(1))
            {
                if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                tradingDays.Add(d);
            }

            var bars = new List<OhlcvBar>();
            for (var i = 0; i < tradingDays.Count; i++)
            {
                var openTime = new DateTimeOffset(tradingDays[i].ToDateTime(new TimeOnly(9, 30)), TimeSpan.FromHours(-5)).ToUniversalTime();
                // AAA trends gently upward and holds to max_hold_bars.
                var aaaOpen = 50m + i * 0.25m;
                var aaaClose = aaaOpen + 0.15m;
                bars.Add(new OhlcvBar("AAA", openTime, "1d", aaaOpen, aaaClose + 0.2m, aaaOpen - 0.15m, aaaClose, 1_000_000m,
                    DataFeed: "sip", AdjustmentPolicy: "all"));

                // BBB rises steadily so it enters alongside AAA, then flashes an intraday low wick that hits its stop_loss
                // before AAA reaches max_hold_bars (4 sessions later).
                var bbbOpen = 60m + i * 0.25m;
                var bbbClose = bbbOpen + 0.15m;
                var bbbLow = (i >= 18 && i % 2 == 1) ? bbbOpen - 15m : bbbOpen - 0.15m;
                bars.Add(new OhlcvBar("BBB", openTime, "1d", bbbOpen, bbbClose + 0.2m, bbbLow, bbbClose, 1_000_000m,
                    DataFeed: "sip", AdjustmentPolicy: "all"));
            }

            var strategy = CreateSimpleDailyLongStrategy("exit_order_strat", "Exit Order Strat") with
            {
                ExitRules = CreateSimpleDailyLongStrategy("exit_order_strat", "Exit Order Strat").ExitRules with
                {
                    StopAtrMultiple = 1.5m,
                    TargetRMultiple = 10.0m,
                    MaxHoldBars = 4
                }
            };
            var run = CreateDailyBacktestConfig(tempDir, ["AAA", "BBB"], bars.Min(b => b.Timestamp), bars.Max(b => b.Timestamp));

            var runner = new BacktestRunner(
                new SimpleYamlReader(),
                CreateEmptyCatalog(tempDir),
                marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
            var resultPath = Path.Combine(tempDir, "results", "exit-order-result.json");
            var result = await runner.RunAsync(run, [strategy], DateTimeOffset.UtcNow, resultPath, CancellationToken.None);

            Assert.True(result.EconomicResultsComplete);
            Assert.NotNull(result.UnifiedPortfolio);
            var trades = result.UnifiedPortfolio!.CompletedTrades;
            Assert.Contains(trades, t => t.Ticker == "AAA");
            Assert.Contains(trades, t => t.Ticker == "BBB");

            // Confirm the scenario actually produced overlapping trades whose Entry/Ticker order differs from ExitTimestamp order.
            var hasOutOfExitOrderInEntrySort = false;
            for (var i = 1; i < trades.Count; i++)
            {
                if (trades[i].ExitTimestamp < trades[i - 1].ExitTimestamp)
                {
                    hasOutOfExitOrderInEntrySort = true;
                    break;
                }
            }
            Assert.True(hasOutOfExitOrderInEntrySort, "Expected overlapping trades with out-of-order exit timestamps when sorted by entry.");

            // Published unified_completed_trades artifact must be monotonically ordered by ExitTimestamp.
            var publishedTradesPath = Path.ChangeExtension(result.ResultPath, ".unified-completed-trades.json");
            var publishedTrades = JsonSerializer.Deserialize<BacktestTrade[]>(await File.ReadAllTextAsync(publishedTradesPath))!;
            Assert.Equal(trades.Count, publishedTrades.Length);
            for (var i = 1; i < publishedTrades.Length; i++)
            {
                Assert.True(publishedTrades[i].ExitTimestamp >= publishedTrades[i - 1].ExitTimestamp);
            }

            // Full manifest + semantic + native state verification must now succeed cleanly.
            var publication = await BacktestResearchPublication.VerifyAsync(
                result.ResultPath, CancellationToken.None, result.ArtifactManifestPath);
            Assert.False(String.IsNullOrWhiteSpace(publication.ManifestSha256));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2.5 — Dropped Catalysts Diagnostics & Fail-Closed Guard
    // -------------------------------------------------------------------------

    [Fact]
    public void SummarizeCatalystFiltering_ClassifiesEveryDropReasonAccurately()
    {
        var published = BaseUtc;
        var events = new[]
        {
            // Usable
            new CatalystEvent("AAA", published, CatalystType.NewsReport, "Usable", 0.5m,
                ReceivedAt: published.AddMinutes(1), DecisionAvailableAt: published.AddMinutes(2),
                ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt"),
            // Missing ReceivedAt
            new CatalystEvent("AAA", published, CatalystType.NewsReport, "NoReceived", 0.5m,
                ReceivedAt: null, DecisionAvailableAt: published.AddMinutes(2),
                ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt"),
            // Missing DecisionAvailableAt
            new CatalystEvent("AAA", published, CatalystType.NewsReport, "NoDecision", 0.5m,
                ReceivedAt: published.AddMinutes(1), DecisionAvailableAt: null,
                ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt"),
            // Missing ClassificationVersion
            new CatalystEvent("AAA", published, CatalystType.NewsReport, "NoClass", 0.5m,
                ReceivedAt: published.AddMinutes(1), DecisionAvailableAt: published.AddMinutes(2),
                ClassificationVersion: "", AvailabilityEvidence: "observed_receipt"),
            // Missing AvailabilityEvidence
            new CatalystEvent("AAA", published, CatalystType.NewsReport, "NoEvidence", 0.5m,
                ReceivedAt: published.AddMinutes(1), DecisionAvailableAt: published.AddMinutes(2),
                ClassificationVersion: "v1", AvailabilityEvidence: null, DecisionAvailabilityEvidence: null),
            // DecisionAvailableAt before ReceivedAt
            new CatalystEvent("AAA", published, CatalystType.NewsReport, "DecisionBeforeReceived", 0.5m,
                ReceivedAt: published.AddMinutes(5), DecisionAvailableAt: published.AddMinutes(2),
                ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt")
        };

        var summary = StrategyDecisionRequestAssembler.SummarizeCatalystFiltering(events);
        Assert.Equal(6, summary.TotalLoaded);
        Assert.Equal(1, summary.UsableCount);
        Assert.Equal(1, summary.DroppedMissingReceivedAt);
        Assert.Equal(1, summary.DroppedMissingDecisionAvailableAt);
        Assert.Equal(1, summary.DroppedMissingClassificationVersion);
        Assert.Equal(1, summary.DroppedMissingAvailabilityEvidence);
        Assert.Equal(1, summary.DroppedDecisionBeforeReceived);
    }

    [Fact]
    public async Task BacktestRunner_AllLoadedCatalystsMissingDecisionAvailableAt_FailsClosedForCatalystStrategy()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildThreeTickerMultiDayBars().Where(b => b.Ticker == "AAA").ToArray();
            var baseStrategy = CreateSimpleDailyLongStrategy("news_veto_strat", "News Veto Strat");
            var newsStrategy = baseStrategy with
            {
                EntryRules = baseStrategy.EntryRules with { VetoFreshNewsHours = 24m }
            };
            var run = CreateDailyBacktestConfig(tempDir, ["AAA"], bars.Min(b => b.Timestamp), bars.Max(b => b.Timestamp)) with
            {
                CachePolicy = "cache_only",
                News = new NewsConfig(true, "alpaca", 60, -0.5m)
            };

            // Seed a verified local catalyst cache where all loaded articles are missing DecisionAvailableAt.
            var droppedCatalysts = new[]
            {
                new CatalystEvent("AAA", bars[^3].Timestamp.AddHours(-2), CatalystType.NewsReport, "Unstamped article", 0.4m,
                    ReceivedAt: bars[^3].Timestamp.AddHours(-1), DecisionAvailableAt: null,
                    ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt")
            };

            var warnings = new List<string>();
            var runner = await CreateBacktestRunnerWithSeededNewsAsync(tempDir, run, bars, droppedCatalysts, warnings);
            var resultPath = Path.Combine(tempDir, "results", "dropped-news.json");

            var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunAsync(run, [newsStrategy], DateTimeOffset.UtcNow, resultPath, CancellationToken.None));

            Assert.Contains("missing DecisionAvailableAt: 1", ex.Message, StringComparison.Ordinal);
            Assert.Contains("0 were usable", ex.Message, StringComparison.Ordinal);
            Assert.NotEmpty(warnings);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("max_catalyst_confirmation_bars")]
    [InlineData("anchored_vwap_catalyst")]
    public async Task BacktestRunner_AllLoadedCatalystsDropped_FailsClosedOnNonCoreNewsRules(string ruleKind)
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildThreeTickerMultiDayBars().Where(b => b.Ticker == "AAA").ToArray();
            var baseStrategy = CreateSimpleDailyLongStrategy("news_unified_" + ruleKind, "News Unified " + ruleKind);
            var newsStrategy = ruleKind switch
            {
                "max_catalyst_confirmation_bars" => baseStrategy with
                {
                    EntryRules = baseStrategy.EntryRules with { MaxCatalystConfirmationBars = 3 }
                },
                "anchored_vwap_catalyst" => baseStrategy with
                {
                    EntryRules = baseStrategy.EntryRules with { AnchoredVwapMode = "catalyst" }
                },
                _ => throw new ArgumentOutOfRangeException(nameof(ruleKind))
            };
            var run = CreateDailyBacktestConfig(tempDir, ["AAA"], bars.Min(b => b.Timestamp), bars.Max(b => b.Timestamp)) with
            {
                CachePolicy = "cache_only",
                News = new NewsConfig(true, "alpaca", 60, -0.5m)
            };

            var droppedCatalysts = new[]
            {
                new CatalystEvent("AAA", bars[^3].Timestamp.AddHours(-2), CatalystType.NewsReport, "Unstamped article", 0.4m,
                    ReceivedAt: bars[^3].Timestamp.AddHours(-1), DecisionAvailableAt: null,
                    ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt")
            };

            var warnings = new List<string>();
            var runner = await CreateBacktestRunnerWithSeededNewsAsync(tempDir, run, bars, droppedCatalysts, warnings);
            var resultPath = Path.Combine(tempDir, "results", $"dropped-{ruleKind}.json");

            var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunAsync(run, [newsStrategy], DateTimeOffset.UtcNow, resultPath, CancellationToken.None));
            Assert.Contains("0 were usable", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BacktestRunner_MixedUsableAndDroppedCatalysts_PublishesCatalystDiagnosticsAndLogsWarning()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var bars = BuildThreeTickerMultiDayBars().Where(b => b.Ticker == "AAA").ToArray();
            var baseStrategy = CreateSimpleDailyLongStrategy("news_mixed_strat", "News Mixed Strat");
            var newsStrategy = baseStrategy with
            {
                EntryRules = baseStrategy.EntryRules with { VetoFreshNewsHours = 24m }
            };
            var run = CreateDailyBacktestConfig(tempDir, ["AAA"], bars.Min(b => b.Timestamp), bars.Max(b => b.Timestamp)) with
            {
                CachePolicy = "cache_only",
                News = new NewsConfig(true, "alpaca", 60, -0.5m)
            };

            var mixedCatalysts = new[]
            {
                new CatalystEvent("AAA", bars[^3].Timestamp.AddHours(-2), CatalystType.NewsReport, "Valid article", 0.5m,
                    ReceivedAt: bars[^3].Timestamp.AddHours(-1), DecisionAvailableAt: bars[^3].Timestamp.AddMinutes(-30),
                    ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt"),
                new CatalystEvent("AAA", bars[^2].Timestamp.AddHours(-2), CatalystType.NewsReport, "Missing DecisionAvailableAt", 0.5m,
                    ReceivedAt: bars[^2].Timestamp.AddHours(-1), DecisionAvailableAt: null,
                    ClassificationVersion: "v1", AvailabilityEvidence: "observed_receipt")
            };

            var warnings = new List<string>();
            var runner = await CreateBacktestRunnerWithSeededNewsAsync(tempDir, run, bars, mixedCatalysts, warnings);
            var resultPath = Path.Combine(tempDir, "results", "mixed-news.json");
            var result = await runner.RunAsync(run, [newsStrategy], DateTimeOffset.UtcNow, resultPath, CancellationToken.None);

            Assert.NotNull(result.CatalystDiagnostics);
            Assert.Equal(2, result.CatalystDiagnostics!.TotalLoaded);
            Assert.Equal(1, result.CatalystDiagnostics.UsableCount);
            Assert.Equal(1, result.CatalystDiagnostics.DroppedMissingDecisionAvailableAt);
            Assert.Contains(warnings, w => w.Contains("Dropped 1 of 2", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2.2 — CLI collect-sip-quiet-intervals Command (Strict No-Inference Rule)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CollectSipQuietIntervalsCommand_SealsArchivesAndPreservesNoInferenceRule()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var rawRoot = Path.Combine(tempDir, "raw");
            var quietIntervalsPath = Path.Combine(tempDir, "sample-quiet-intervals.json");
            // Post-2025-11-03 timestamps (AlpacaSipIntervalTradePrintSource ShareSizeArchiveStart contract).
            var gap1 = new DateTimeOffset(2026, 1, 5, 15, 0, 0, TimeSpan.Zero); // CTA odd-lot "I" only -> confirmedQuiet
            var gap2 = new DateTimeOffset(2026, 1, 5, 15, 5, 0, TimeSpan.Zero); // Regular price-setting sale " " -> hadPriceSettingTrades
            var gap3 = new DateTimeOffset(2026, 1, 5, 16, 0, 0, TimeSpan.Zero); // Zero trades -> unresolved (no inference!)

            var payload = new
            {
                runName = "sample-run",
                conditionTable = SipNonPriceSettingConditions.Version,
                stocks = new Dictionary<string, object>
                {
                    ["AAPL"] = new
                    {
                        confirmedQuietIntervalsUtc = Array.Empty<DateTimeOffset>(),
                        unresolvedGapsUtc = new[]
                        {
                            new { startUtc = gap1, reason = "local_trade_archive_missing" },
                            new { startUtc = gap2, reason = "local_trade_archive_missing" },
                            new { startUtc = gap3, reason = "local_trade_archive_missing" }
                        },
                        tradeArchives = Array.Empty<string>()
                    }
                }
            };
            await File.WriteAllTextAsync(quietIntervalsPath, JsonSerializer.Serialize(payload));

            using var stubHandler = new StubSipTradesHttpMessageHandler(requestUri =>
            {
                var query = requestUri.Query;
                if (query.Contains("15%3A00%3A00Z", StringComparison.OrdinalIgnoreCase) ||
                    query.Contains("15:00:00Z", StringComparison.OrdinalIgnoreCase))
                {
                    return """{"trades":{"AAPL":[{"t":"2026-01-05T15:01:00Z","x":"Q","p":200.5,"s":5,"c":[" ","I"],"i":1,"z":"A"},{"t":"2026-01-05T15:06:00Z","x":"Q","p":200.6,"s":100,"c":[" "],"i":2,"z":"A"}]},"next_page_token":null}""";
                }

                return """{"trades":{"AAPL":[]},"next_page_token":null}""";
            });
            using var httpClient = new HttpClient(stubHandler);
            using var writer = new StringWriter();

            var exitCode = await CollectSipQuietIntervalsCommand.RunAsync(
                ["--quiet-intervals", quietIntervalsPath, "--raw-root", rawRoot, "--feed", "sip"],
                writer,
                CancellationToken.None,
                sourceFactory: archiveRoot => new AlpacaSipIntervalTradePrintSource(httpClient, archiveRoot));

            Assert.Equal(0, exitCode);
            using var json = JsonDocument.Parse(writer.ToString());
            Assert.Equal(3, json.RootElement.GetProperty("totalGaps").GetInt32());
            Assert.Equal(1, json.RootElement.GetProperty("confirmedQuiet").GetInt32());
            Assert.Equal(1, json.RootElement.GetProperty("hadPriceSettingTrades").GetInt32());
            Assert.Equal(1, json.RootElement.GetProperty("unresolved").GetInt32());

            // Verify real sealed manifests were created and can be read offline by OpenReadOnly.
            var archiveRootDir = Path.Combine(rawRoot, "sip-interval-trades");
            var run1Manifest = Path.Combine(archiveRootDir, "AAPL", "20260105T1500-20260105T1510", "manifest.json");
            var run2Manifest = Path.Combine(archiveRootDir, "AAPL", "20260105T1600-20260105T1605", "manifest.json");
            Assert.True(File.Exists(run1Manifest), $"Expected sealed manifest at {run1Manifest}.");
            Assert.True(File.Exists(run2Manifest), $"Expected sealed manifest at {run2Manifest}.");

            var readOnlySource = AlpacaSipIntervalTradePrintSource.OpenReadOnly(archiveRootDir);
            var replayResolution = await IntradayQuietIntervals.ResolveAsync(
                "AAPL", [gap1, gap2, gap3], TimeZoneInfo.FindSystemTimeZoneById("America/New_York"),
                readOnlySource, 10, CancellationToken.None);
            Assert.Equal(new HashSet<DateTimeOffset> { gap1 }, replayResolution.QuietIntervals);
            Assert.Equal("price_setting_trade_in_interval", replayResolution.UnresolvedReasons[gap2]);
            Assert.Equal("no_trade_records_in_interval", replayResolution.UnresolvedReasons[gap3]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CollectSipQuietIntervalsCommand_NegativeValidationAndCaseInsensitiveMerging()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var validPath = Path.Combine(tempDir, "valid.json");
            await File.WriteAllTextAsync(validPath, """{"stocks":{"aapl":{"unresolvedGapsUtc":[{"startUtc":"2026-01-05T15:00:00Z","reason":"local_trade_archive_missing"}]},"AAPL":{"unresolvedGapsUtc":[{"startUtc":"2026-01-05T15:05:00Z","reason":"local_trade_archive_missing"}]}}}""");
            var rawRoot = Path.Combine(tempDir, "raw");
            var configPath = Path.Combine(tempDir, "run.yaml");
            await File.WriteAllTextAsync(configPath, BuildRunYaml(""));

            // Empty --raw-root and empty --config rejected.
            await Assert.ThrowsAsync<ArgumentException>(() =>
                CollectSipQuietIntervalsCommand.RunAsync(["--quiet-intervals", validPath, "--raw-root", ""], TextWriter.Null, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                CollectSipQuietIntervalsCommand.RunAsync(["--quiet-intervals", validPath, "--config", "   "], TextWriter.Null, CancellationToken.None));

            // Passing both --raw-root and --config rejected.
            await Assert.ThrowsAsync<ArgumentException>(() =>
                CollectSipQuietIntervalsCommand.RunAsync(["--quiet-intervals", validPath, "--raw-root", rawRoot, "--config", configPath], TextWriter.Null, CancellationToken.None));

            // Malformed JSON shapes throw InvalidDataException.
            var badJsonPath = Path.Combine(tempDir, "bad-json.json");
            await File.WriteAllTextAsync(badJsonPath, "{not-valid-json");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                CollectSipQuietIntervalsCommand.RunAsync(["--quiet-intervals", badJsonPath, "--raw-root", rawRoot], TextWriter.Null, CancellationToken.None,
                    sourceFactory: archiveRoot => AlpacaSipIntervalTradePrintSource.OpenReadOnly(archiveRoot)));

            var badStockShapePath = Path.Combine(tempDir, "bad-stock-shape.json");
            await File.WriteAllTextAsync(badStockShapePath, """{"stocks":{"AAPL":123}}""");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                CollectSipQuietIntervalsCommand.RunAsync(["--quiet-intervals", badStockShapePath, "--raw-root", rawRoot], TextWriter.Null, CancellationToken.None,
                    sourceFactory: archiveRoot => AlpacaSipIntervalTradePrintSource.OpenReadOnly(archiveRoot)));

            var badGapsShapePath = Path.Combine(tempDir, "bad-gaps-shape.json");
            await File.WriteAllTextAsync(badGapsShapePath, """{"stocks":{"AAPL":{"unresolvedGapsUtc":"not-an-array"}}}""");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                CollectSipQuietIntervalsCommand.RunAsync(["--quiet-intervals", badGapsShapePath, "--raw-root", rawRoot], TextWriter.Null, CancellationToken.None,
                    sourceFactory: archiveRoot => AlpacaSipIntervalTradePrintSource.OpenReadOnly(archiveRoot)));

            // Case-insensitive keys "aapl" and "AAPL" merge into one stock with 2 gaps.
            using var stubHandler = new StubSipTradesHttpMessageHandler(_ =>
                """{"trades":{"AAPL":[{"t":"2026-01-05T15:01:00Z","x":"Q","p":200.5,"s":5,"c":["I"],"i":1,"z":"A"},{"t":"2026-01-05T15:06:00Z","x":"Q","p":200.5,"s":5,"c":["I"],"i":2,"z":"A"}]},"next_page_token":null}""");
            using var httpClient = new HttpClient(stubHandler);
            using var writer = new StringWriter();
            var exitCode = await CollectSipQuietIntervalsCommand.RunAsync(
                ["--quiet-intervals", validPath, "--raw-root", rawRoot, "--feed", "sip"],
                writer,
                CancellationToken.None,
                sourceFactory: archiveRoot => new AlpacaSipIntervalTradePrintSource(httpClient, archiveRoot));
            Assert.Equal(0, exitCode);
            using var summary = JsonDocument.Parse(writer.ToString());
            Assert.Equal(2, summary.RootElement.GetProperty("totalGaps").GetInt32());
            Assert.Equal(2, summary.RootElement.GetProperty("confirmedQuiet").GetInt32());
            Assert.Equal(1, summary.RootElement.GetProperty("stocks").GetArrayLength());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DailyRthFiveMinuteV1_Missing5mBar_EmitsQuietIntervalsAndCompletesAfterSealedSipCollection()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var (bars, evalStart, evalEnd, terminalSourceUtc, missingGapUtc) = BuildDailyAndFiveMinuteBarsWithSingleGap();
            var strategy = CreateSimpleDailyLongStrategy("fine_5m_quiet_strat", "Fine 5m Quiet Strat") with
            {
                ExitRules = CreateSimpleDailyLongStrategy("fine_5m_quiet_strat", "Fine 5m Quiet Strat").ExitRules with
                {
                    MaxHoldBars = 2
                }
            };
            var profile = StrategyAdmissionProfiles.DeterministicV1 with
            {
                ExecutionTimingPolicy = "completed-bar-precommitted-terminal-open-v4"
            };
            var contentHash = EvidenceCanonicalJson.ComputeSha256(
                new CanonicalStrategyDocument(strategy.StrategyId, "1.0.0", strategy, profile));
            var runtimeStrategy = new AuthorizedRuntimeStrategy(
                new StrategyArtifactIdentity(strategy.StrategyId, "1.0.0", contentHash),
                StrategySelectionMode.Backtest,
                strategy,
                profile);

            var run = CreateDailyBacktestConfig(tempDir, ["AAA"], evalStart.AddDays(-32), evalEnd) with
            {
                RunName = "cp1-fine5m-quiet",
                CachePolicy = "cache_only",
                Intervals = ["1d", "5m"],
                TimeWindow = new TimeWindowConfig("fixed", 30, evalStart, evalEnd, WarmupLookbackDays: 60),
                Engine = new EngineConfig("tpl", 1, 64, 5, 60, true,
                    PrecommittedLiquidationSourceUtc: terminalSourceUtc,
                    ExecutionReplayPolicyId: ExecutionReplayPolicy.DailyRthFiveMinuteV1)
            };

            // (a) Offline cache_only run WITHOUT sealed SIP archive: fails closed with required_execution_slice_missing AND writes evidence/{runName}-quiet-intervals.json.
            var runner1 = new BacktestRunner(
                new SimpleYamlReader(),
                CreateEmptyCatalog(tempDir),
                marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
            var result1 = await runner1.RunResolvedAsync(
                run, [runtimeStrategy], DateTimeOffset.UtcNow, Path.Combine(tempDir, "results", "run1.json"), CancellationToken.None);

            Assert.False(result1.EconomicResultsComplete);
            Assert.NotNull(result1.UnifiedPortfolio?.ExecutionFailures);
            Assert.Contains(result1.UnifiedPortfolio!.ExecutionFailures!, f =>
                f.Reason.Contains("required_execution_slice_missing", StringComparison.Ordinal) &&
                f.Reason.Contains(missingGapUtc.ToString("O"), StringComparison.Ordinal));

            var quietIntervalsFile = Path.Combine(run.ResultsRoot, "evidence", $"{run.RunName}-quiet-intervals.json");
            Assert.True(File.Exists(quietIntervalsFile), $"Expected quiet-intervals evidence file at {quietIntervalsFile}.");

            // (b) Feed that exact evidence file into CollectSipQuietIntervalsCommand with a CTA odd-lot "I" non-price-setting trade print -> seals raw/sip-interval-trades/.../manifest.json.
            var oddLotTradeTime = missingGapUtc.AddMinutes(1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            using var oddLotHandler = new StubSipTradesHttpMessageHandler(_ =>
                $$"""{"trades":{"AAA":[{"t":"{{oddLotTradeTime}}","x":"Q","p":65.1,"s":5,"c":["I"],"i":101,"z":"A"}]},"next_page_token":null}""");
            using var httpClient = new HttpClient(oddLotHandler);
            using var cliOutput = new StringWriter();
            var exitCode = await CollectSipQuietIntervalsCommand.RunAsync(
                ["--quiet-intervals", quietIntervalsFile, "--raw-root", run.RawRoot, "--feed", "sip"],
                cliOutput,
                CancellationToken.None,
                sourceFactory: archiveRoot => new AlpacaSipIntervalTradePrintSource(httpClient, archiveRoot));

            Assert.Equal(0, exitCode);
            using var cliJson = JsonDocument.Parse(cliOutput.ToString());
            Assert.Equal(1, cliJson.RootElement.GetProperty("confirmedQuiet").GetInt32());
            Assert.Equal(0, cliJson.RootElement.GetProperty("unresolved").GetInt32());

            // (c) Re-run DailyRthFiveMinuteV1 offline in cache_only mode: sealed archive proves the gap quiet -> completes with EconomicResultsComplete=true and 0 failures!
            var runner2 = new BacktestRunner(
                new SimpleYamlReader(),
                CreateEmptyCatalog(tempDir),
                marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
            var result2 = await runner2.RunResolvedAsync(
                run, [runtimeStrategy], DateTimeOffset.UtcNow, Path.Combine(tempDir, "results", "run2.json"), CancellationToken.None);

            Assert.True(result2.EconomicResultsComplete);
            Assert.Empty(result2.UnifiedPortfolio!.ExecutionFailures!);
            Assert.NotEmpty(result2.UnifiedPortfolio.CompletedTrades);

            // (d) Negative no-inference check: a sealed archive with ZERO trade records must STILL fail closed!
            var emptyArchiveRawRoot = Path.Combine(tempDir, "raw-empty-trades");
            using var emptyTradesHandler = new StubSipTradesHttpMessageHandler(_ => """{"trades":{"AAA":[]},"next_page_token":null}""");
            using var emptyHttpClient = new HttpClient(emptyTradesHandler);
            await CollectSipQuietIntervalsCommand.RunAsync(
                ["--quiet-intervals", quietIntervalsFile, "--raw-root", emptyArchiveRawRoot, "--feed", "sip"],
                TextWriter.Null,
                CancellationToken.None,
                sourceFactory: archiveRoot => new AlpacaSipIntervalTradePrintSource(emptyHttpClient, archiveRoot));

            var runner3 = new BacktestRunner(
                new SimpleYamlReader(),
                CreateEmptyCatalog(tempDir),
                marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
            var result3 = await runner3.RunResolvedAsync(
                run with { RawRoot = emptyArchiveRawRoot, RunName = "cp1-fine5m-zero-trades" },
                [runtimeStrategy], DateTimeOffset.UtcNow, Path.Combine(tempDir, "results", "run3.json"), CancellationToken.None);

            Assert.False(result3.EconomicResultsComplete);
            Assert.Contains(result3.UnifiedPortfolio!.ExecutionFailures!, f =>
                f.Reason.Contains("required_execution_slice_missing", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Bug-S1 — Symmetric Short News/Catalyst Veto in BasicStrategyEvaluator
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("momentum")]
    [InlineData("bollinger_squeeze_breakdown")]
    public void BasicStrategyEvaluator_ShortNewsAndCatalystVetoes_ApplyAcrossAllShortSetups(string shortSetupType)
    {
        var evaluator = new BasicStrategyEvaluator();
        var baseShortStrategy = CreateShortStrategy(shortSetupType);
        var signalTime = new DateTimeOffset(2026, 2, 10, 21, 0, 0, TimeSpan.Zero);
        var stalePositiveCatalyst = new CatalystEvent(
            "TEST", signalTime.AddHours(-96), CatalystType.NewsReport, "Old upbeat guidance", 0.65m);
        var negativeCatalyst = new CatalystEvent(
            "TEST", signalTime.AddHours(-12), CatalystType.NewsReport, "Earnings miss", -0.55m);

        var baseSignal = CreatePassingShortSignal(signalTime, catalyst: null, catalystAgeHours: null);
        Assert.Null(evaluator.GetShortEntryRejection(baseShortStrategy, baseSignal, 1.5m));

        // VetoFreshNewsHours rejects fresh catalyst regardless of sentiment.
        var freshVetoStrategy = baseShortStrategy with
        {
            EntryRules = baseShortStrategy.EntryRules with { VetoFreshNewsHours = 24m }
        };
        var freshNegSignal = CreatePassingShortSignal(signalTime, negativeCatalyst, catalystAgeHours: 12m);
        var freshRejection = evaluator.GetShortEntryRejection(freshVetoStrategy, freshNegSignal, 1.5m);
        Assert.NotNull(freshRejection);
        Assert.StartsWith("fresh_news_veto", freshRejection, StringComparison.Ordinal);

        // Outside fresh window passes.
        var staleSignal = CreatePassingShortSignal(signalTime, stalePositiveCatalyst, catalystAgeHours: 96m);
        Assert.Null(evaluator.GetShortEntryRejection(freshVetoStrategy, staleSignal, 1.5m));
    }

    // -------------------------------------------------------------------------
    // Test Helpers
    // -------------------------------------------------------------------------

    // Creates an isolated temporary folder for a single test run.
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "tf-cp1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    // Builds minimal valid backtest YAML with optional extra lines inside the portfolio section.
    private static string BuildRunYaml(string extraPortfolioLines) =>
        $"""
        run_name: cp1-yaml-test
        mode: backtest
        engine:
          pipeline: tpl
          worker_count: 1
          bounded_capacity: 64
          indicator_warmup_bars: 5
          fail_fast: true
        time_window:
          type: rolling
          lookback_days: 30
        tickers:
          - AAA
        market_data:
          provider: csv
          download_timeframes:
            - 1d
          derive_from: 1d
          raw_root: data/raw
          normalized_root: data/normalized
          results_root: data/results
          cache_policy: use_cache
        validation:
          out_of_sample:
            enabled: false
            percent: 20
          walk_forward:
            enabled: false
            window_days: 30
            step_days: 10
          benchmark:
            enabled: false
            ticker: SPY
          data_quality:
            enabled: false
            max_duplicate_bars: 0
            max_invalid_ohlc_bars: 0
            max_zero_volume_pct: 5
          bias_risk:
            universe_source: static
            price_adjustment_policy: raw
        portfolio:
          starting_capital: 100000
          account_risk_budget_pct: 1
          max_position_notional_pct: 20
          max_concurrent_positions: 5
          fixed_buy_fee: 0
          fixed_sell_fee: 0
          max_open_trades_per_ticker: 1
          prevent_overlapping_ticker_positions: true
        {extraPortfolioLines}
        execution:
          router: simulated
          broker: none
          dry_run: true
          allow_live_orders: false
          order_type: market
        strategies:
          - strategy.yaml
        """;

    // Creates a minimal StrategyArtifactCatalog backed by a temporary empty catalog file.
    private static StrategyArtifactCatalog CreateEmptyCatalog(string tempDir)
    {
        var catalogPath = Path.Combine(tempDir, "strategy-catalog.json");
        File.WriteAllText(catalogPath, """{"schemaVersion":2,"admissionProfiles":[],"strategies":[]}""");
        return new StrategyArtifactCatalog(tempDir, catalogPath, new SimpleYamlReader());
    }

    // Creates a simple daily momentum long strategy suitable for deterministic multi-day admission tests.
    private static StrategyDefinition CreateSimpleDailyLongStrategy(string id, string name) =>
        new(
            StrategyId: id,
            StrategyName: name,
            Source: "test",
            Version: 1,
            Timeframe: "1d",
            Direction: "long",
            EntryRules: new EntryRules(
                SetupType: "momentum",
                MinVolumeSpike: 0m,
                MinEntryRsi: 0m,
                MaxEntryRsi: 100m,
                TrendFilter: "none",
                MacdFilter: "none",
                RequirePriceAboveBollingerMiddle: false,
                RequireMacdHistogramPositive: false,
                RequirePriceAboveVwap: false,
                RequirePriceAboveEma20: false,
                RequirePriceAboveEma50: false,
                RequireEma20AboveEma50: false,
                MaxVwapExtensionAtr: null,
                RecentHighLookbackBars: 5,
                VolatilityContractionLookbackBars: 5,
                VolumeConfirmationMode: "none"),
            Confluence: new ConfluenceRules(false, "1d", 20, "none"),
            ExitRules: new ExitRules(
                StopAtrMultiple: 2.0m,
                TargetRMultiple: 2.0m,
                MaxHoldHours: 48m,
                EnableAtrTrailingStop: false,
                TrailingStopAtrMultiple: 2m,
                TrailingActivationR: 1m,
                ExitOnCloseBelowEma20: false,
                ExitOnCloseBelowVwap: false,
                ExitOnMacdHistogramNegative: false,
                MinHoldBarsBeforeTechnicalExit: 1,
                ExitOnLogPriceFade: false,
                ExitLogPriceLookbackBars: 6,
                ExitLogVolumeLookbackBars: 6,
                MaxExitLogPriceSlope: -0.0001m,
                MinExitLogVolumeSlope: 0.003m,
                RequireRisingVolumeForLogFadeExit: false,
                RequireBelowVwapForLogFadeExit: false,
                EnableConfirmedVwapExit: false,
                ConfirmedVwapExitBars: 2,
                ConfirmedVwapExitAtrBuffer: 0m,
                DisableConfirmedVwapExitAfterR: null,
                ExitOnSma10NearSma20: false,
                Sma10NearSma20Pct: 0.25m,
                ExitOnSma10CrossBelowSma20: false,
                ExitShortOnSma10CrossAboveSma20: false,
                ExitOnEma10CrossBelowEma20: false,
                MaxHoldBars: 1),
            Execution: new ExecutionRules("1d", 0m, new ExecutionConfirmationRules(false, 6, "none", "none", "none", null, null)),
            Session: new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: false));

    // Builds 35 daily bars across 3 tickers with upward movement and Alpaca sip/all provenance so all 3 generate signals on multiple NY sessions.
    private static OhlcvBar[] BuildThreeTickerMultiDayBars()
    {
        var bars = new List<OhlcvBar>();
        var startDate = new DateOnly(2025, 11, 10);
        var tradingDays = new List<DateOnly>();
        for (var d = startDate; tradingDays.Count < 35; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            tradingDays.Add(d);
        }

        foreach (var (ticker, basePrice) in new[] { ("AAA", 50m), ("BBB", 60m), ("CCC", 70m) })
        {
            for (var i = 0; i < tradingDays.Count; i++)
            {
                var openTime = new DateTimeOffset(tradingDays[i].ToDateTime(new TimeOnly(9, 30)), TimeSpan.FromHours(-5)).ToUniversalTime();
                var open = basePrice + i * 0.63m;
                var close = open + 0.51m;
                bars.Add(new OhlcvBar(ticker, openTime, "1d", open, close + 0.4m, open - 0.3m, close, 1_000_000m,
                    DataFeed: "sip", AdjustmentPolicy: "all"));
            }
        }

        return bars.ToArray();
    }

    // Builds a fixed-window daily backtest configuration pointing at isolated temporary directories.
    private static BacktestRunConfig CreateDailyBacktestConfig(
        string tempDir,
        IReadOnlyList<string> tickers,
        DateTimeOffset dataStart,
        DateTimeOffset dataEnd)
    {
        var evalStart = dataStart.AddDays(32);
        return new BacktestRunConfig(
            RunName: "cp1-backtest",
            Mode: "backtest",
            Engine: new EngineConfig("tpl", 1, 64, 5, 60, true),
            TimeWindow: new TimeWindowConfig("fixed", 30, evalStart, dataEnd.AddDays(1), WarmupLookbackDays: 60),
            Tickers: tickers,
            Provider: "alpaca",
            Intervals: ["1d"],
            RawRoot: Path.Combine(tempDir, "raw"),
            NormalizedRoot: Path.Combine(tempDir, "normalized"),
            ResultsRoot: Path.Combine(tempDir, "results"),
            CachePolicy: "use_cache",
            DerivedTimeframes: new DerivedTimeframeConfig("1d"),
            Validation: new ValidationConfig(
                new OutOfSampleConfig(false, 20m),
                new WalkForwardConfig(false, 30, 10),
                new BenchmarkConfig(false, "SPY"),
                new DataQualityConfig(false, 0, 0, 5m),
                new BiasRiskConfig("static", null, "all")),
            Providers: new ProviderConfig(new AlpacaProviderConfig("sip")),
            Portfolio: new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
            SignalSource: new SignalSourceConfig("internal_candles", false, "", 300, 0),
            Execution: new ExecutionConfig("simulated", "none", true, false, "market", "day", "market"),
            News: new NewsConfig(false, "none", 60, -0.5m),
            Screener: new ScreenerConfig(false, "finviz", []),
            Artifacts: new ArtifactRetentionConfig("full"),
            Strategies: [],
            Universe: new UniverseConfig(UniverseConfig.ResolvedSnapshotMode, [], 0m, 0m, 20, null, null));
    }

    // Seeds a verified local catalyst cache covering the run's full window and returns a BacktestRunner with warning capture.
    private static async Task<BacktestRunner> CreateBacktestRunnerWithSeededNewsAsync(
        string tempDir,
        BacktestRunConfig run,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<CatalystEvent> catalysts,
        List<string> warnings)
    {
        var loggerMock = new Mock<ILogger<BacktestRunner>>();
        loggerMock.Setup(x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback((LogLevel _, EventId _, object state, Exception? _, Delegate _) => warnings.Add(state.ToString() ?? ""));

        var windowSegment = $"{run.TimeWindow.Start:yyyyMMdd}-{run.TimeWindow.End:yyyyMMdd}";
        var cacheSegment = Path.Combine(run.NormalizedRoot, windowSegment);
        var archiveWriter = new FileSystemRawArchiveWriter(new RawArchiveOptions(run.RawRoot));
        var seeder = new CachedCatalystProvider(
            new StubBacktestCatalystProvider(catalysts),
            cacheSegment,
            "use_cache",
            archiveWriter,
            run.RawRoot);
        var coverStart = run.TimeWindow.Start!.Value.AddDays(-Math.Max(run.TimeWindow.WarmupLookbackDays, 30) - 10);
        var coverEnd = run.TimeWindow.End!.Value.AddDays(2);
        foreach (var ticker in run.Tickers)
        {
            await seeder.GetCatalystsAsync(ticker, coverStart, coverEnd, CancellationToken.None);
        }

        return new BacktestRunner(
            new SimpleYamlReader(),
            CreateEmptyCatalog(tempDir),
            logger: loggerMock.Object,
            marketDataProviderFactory: _ => new InMemoryMarketDataProvider(bars));
    }

    // Writes a self-consistent published artifact set with fractional SEC/FINRA fees reproducing the 0.0001 rounding case.
    private static async Task<string> WriteFractionalFeeManifestAsync(string root, decimal reportedNetProfit)
    {
        var definitions = new (string Kind, string FileName, string Content)[]
        {
            ("backtest_result", "result.json",
                JsonSerializer.Serialize(new
                {
                    RunName = "test",
                    StartingCapital = 10000m,
                    EndingCapital = 10000m + reportedNetProfit,
                    NetProfit = reportedNetProfit,
                    TotalReturnPct = Decimal.Round(reportedNetProfit / 10000m * 100m, 4),
                    MaxDrawdownPct = 0m,
                    WinningTradeCount = 1,
                    LosingTradeCount = 0,
                    CompletedTrades = Array.Empty<object>(),
                    Winner = new { StrategyId = "test" },
                    EconomicResultsComplete = true,
                    StrategyResults = Array.Empty<object>(),
                    UnifiedPortfolio = new
                    {
                        StartingCapital = 10000m,
                        EndingCapital = 10000m + reportedNetProfit,
                        NetProfit = reportedNetProfit,
                        TotalReturnPct = Decimal.Round(reportedNetProfit / 10000m * 100m, 4),
                        MaxDrawdownPct = 0m,
                        AcceptedTradeCount = 1,
                        WinningTradeCount = 1,
                        LosingTradeCount = 0,
                        CompletedTrades = Array.Empty<object>(),
                        ExecutionFailures = Array.Empty<object>(),
                        EconomicResultsComplete = true
                    }
                })),
            ("candidate_decisions", "decisions.json",
                """[{"Candidate":{"CandidateId":"candidate-1"},"Transitions":[]}]"""),
            ("candidate_hypotheses", "hypotheses.json",
                """[{"EvidenceScope":"candidate_hypothesis","ReferenceId":"candidate-1"}]"""),
            ("unified_portfolio_execution", "portfolio.json",
                JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        EvidenceScope = "portfolio_execution",
                        ReferenceId = "candidate-1",
                        EvidenceJson = JsonSerializer.Serialize(new
                        {
                            LastFillQuantity = 1,
                            FillPrice = 10.00000m,
                            Fees = 0.00003m,
                            IsRiskReducing = false
                        })
                    },
                    new
                    {
                        EvidenceScope = "portfolio_execution",
                        ReferenceId = "candidate-1",
                        EvidenceJson = JsonSerializer.Serialize(new
                        {
                            LastFillQuantity = 1,
                            FillPrice = 11.00014m,
                            Fees = 0.00003m,
                            IsRiskReducing = true
                        })
                    }
                })),
            ("unified_completed_trades", "trades.json",
                JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        CandidateId = "candidate-1",
                        Direction = "long",
                        ShareQuantity = 1,
                        EntryPrice = 10.000000m,
                        ExitPrice = 11.000140m,
                        ExitTimestamp = DateTimeOffset.Parse("2026-06-01T14:00:00Z"),
                        GrossProfit = 1.0001m,
                        Fees = 0.0001m,
                        NetProfit = reportedNetProfit
                    }
                }))
        };

        var references = new List<BacktestArtifactReference>();
        foreach (var (kind, fileName, content) in definitions)
        {
            var path = Path.Combine(root, fileName);
            await AtomicFileArtifactWriter.Instance.WriteTextExclusiveAsync(path, content);
            references.Add(await BacktestArtifactIntegrity.CreateReferenceAsync(
                root, kind, path, kind == "backtest_result" ? 1 : JsonDocument.Parse(content).RootElement.GetArrayLength()));
        }

        var manifestPath = Path.Combine(root, "result.manifest.json");
        var manifest = new BacktestArtifactManifest(
            1,
            Guid.NewGuid().ToString("D"),
            "test",
            DateTimeOffset.UtcNow,
            true,
            new BacktestArtifactCoverage(1, 1, 0, []),
            references);
        await AtomicFileArtifactWriter.Instance.WriteStreamExclusiveAsync(
            manifestPath,
            (stream, token) => JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: token));
        return manifestPath;
    }

    // Builds 25 daily NY-midnight bars (Jan 2026, post-2025-11-03 SIP contract) plus complete 5m RTH bars for the evaluation sessions
    // except for one omitted mid-session 5m slice (10:00 NY on the entry day) so DailyRthFiveMinuteV1 hits an exact quiet-interval gap.
    private static (OhlcvBar[] Bars, DateTimeOffset EvalStart, DateTimeOffset EvalEnd, DateTimeOffset TerminalSourceUtc, DateTimeOffset MissingGapUtc)
        BuildDailyAndFiveMinuteBarsWithSingleGap()
    {
        var nyZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var startDate = new DateOnly(2025, 12, 1);
        var tradingDays = new List<DateOnly>();
        for (var d = startDate; tradingDays.Count < 30; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            tradingDays.Add(d);
        }

        var bars = new List<OhlcvBar>();
        var evalStartDay = tradingDays[24];
        var entryDay = tradingDays[25];
        var terminalDay = tradingDays[29];
        var evalStart = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(evalStartDay.ToDateTime(TimeOnly.MinValue), nyZone), TimeSpan.Zero);
        var evalEnd = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(terminalDay.AddDays(1).ToDateTime(TimeOnly.MinValue), nyZone), TimeSpan.Zero);
        var terminalSourceUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(terminalDay.ToDateTime(TimeOnly.MinValue), nyZone), TimeSpan.Zero);
        var missingGapUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(entryDay.ToDateTime(new TimeOnly(10, 0)), nyZone), TimeSpan.Zero);

        for (var i = 0; i < tradingDays.Count; i++)
        {
            var day = tradingDays[i];
            var dailyStart = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), nyZone), TimeSpan.Zero);
            var open = 50m + i * 0.5m;
            var close = open + 0.4m;
            bars.Add(new OhlcvBar("AAA", dailyStart, "1d", open, close + 0.3m, open - 0.2m, close, 1_000_000m,
                DataFeed: "sip", AdjustmentPolicy: "raw"));

            if (i >= 24)
            {
                var sessionOpen = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(9, 30)), nyZone), TimeSpan.Zero);
                var sessionClose = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(16, 0)), nyZone), TimeSpan.Zero);
                for (var t = sessionOpen; t < sessionClose; t = t.AddMinutes(5))
                {
                    if (t == missingGapUtc)
                    {
                        continue;
                    }

                    bars.Add(new OhlcvBar("AAA", t, "5m", open, close + 0.1m, open - 0.1m, close, 50_000m,
                        DataFeed: "sip", AdjustmentPolicy: "raw"));
                }
            }
        }

        return (bars.ToArray(), evalStart, evalEnd, terminalSourceUtc, missingGapUtc);
    }

    // Executes one LiveRunner poll with a triggering long setup to verify live cash reserve, session entry caps, and catalyst guards.
    private static async Task<(List<DecisionAuditRecord> Audits, int SubmittedCount)> RunSingleLivePollAsync(
        string tempDir,
        PortfolioConfig portfolio,
        decimal buyingPower,
        decimal equity,
        IReadOnlyList<ActiveBrokerOrder> existingOpenOrders,
        DateTimeOffset? fixedUtcNow = null,
        decimal longMarketValue = 0m,
        decimal shortMarketValue = 0m,
        IReadOnlyList<string>? tickers = null,
        int workerCount = 1,
        StrategyDefinition? strategyOverride = null,
        ICatalystProvider? catalystProvider = null,
        bool enableNews = false,
        Func<string, DateOnly, Task<BrokerFillHistorySnapshot>>? fillHistoryHandler = null,
        Action<EntryOrderSubmission>? onSubmitted = null)
    {
        var now = fixedUtcNow ?? new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero);
        var activeTickers = tickers ?? ["AAPL"];
        var bars = new List<OhlcvBar>();
        var dayCursor = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-60);
        var liveTradingDays = new List<DateOnly>();
        for (var d = dayCursor; d < DateOnly.FromDateTime(now.UtcDateTime); d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            liveTradingDays.Add(d);
        }
        foreach (var symbol in activeTickers)
        {
            for (var i = 0; i < liveTradingDays.Count; i++)
            {
                var ts = new DateTimeOffset(liveTradingDays[i].ToDateTime(new TimeOnly(9, 30)), TimeSpan.FromHours(-5)).ToUniversalTime();
                var open = 100m + i * 0.5m;
                bars.Add(new OhlcvBar(symbol, ts, "1d", open, open + 2m, open - 1m, open + 1.5m, 1_000_000m,
                    DataFeed: "sip", AdjustmentPolicy: "all"));
            }
        }

        var provider = new Mock<IMarketDataProvider>(MockBehavior.Strict);
        provider.Setup(x => x.GetBarsAsync(
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<string> requestedTickers, IReadOnlyCollection<string> _, DateTimeOffset _, DateTimeOffset _, CancellationToken token) =>
            {
                var set = requestedTickers.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return YieldBarsAsync(bars.Where(b => set.Contains(b.Ticker)).ToArray(), token);
            });

        var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
        broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existingOpenOrders);
        broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        broker.As<IBrokerAccountProvider>()
            .Setup(x => x.GetAccountSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BrokerAccountSnapshot(
                "paper-1", "ACTIVE", false, false, false, true,
                BuyingPower: buyingPower,
                RegulationTBuyingPower: buyingPower,
                Equity: equity,
                LongMarketValue: longMarketValue,
                ShortMarketValue: shortMarketValue,
                RequestedAtUtc: now.AddSeconds(-1),
                ObservedAtUtc: now));
        if (fillHistoryHandler is not null)
        {
            broker.As<IBrokerFillHistoryProvider>()
                .Setup(x => x.GetFillHistoryAsync(It.IsAny<string>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
                .Returns((string accountId, DateOnly sessionDate, CancellationToken _) => fillHistoryHandler(accountId, sessionDate));
        }

        var submittedCount = 0;
        var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
        submissions.Setup(x => x.SubmitEntryOrderAsync(
                It.IsAny<EntryOrderSubmission>(), It.IsAny<IBrokerClient>(), It.IsAny<CancellationToken>()))
            .Callback<EntryOrderSubmission, IBrokerClient, CancellationToken>((submission, _, _) =>
            {
                Interlocked.Increment(ref submittedCount);
                onSubmitted?.Invoke(submission);
            })
            .ReturnsAsync(new OrderSubmissionResult(
                "broker-order-1", "cl-1", Guid.NewGuid(), DateTimeOffset.UtcNow, true));

        var audits = new List<DecisionAuditRecord>();
        var auditRepo = new Mock<IDecisionAuditRepository>();
        auditRepo.Setup(x => x.SaveAuditAsync(It.IsAny<DecisionAuditRecord>(), It.IsAny<CancellationToken>()))
            .Callback<DecisionAuditRecord, CancellationToken>((record, _) => { lock (audits) audits.Add(record); })
            .Returns(Task.CompletedTask);

        var strategy = strategyOverride ?? (CreateSimpleDailyLongStrategy("live_cp1", "Live CP1") with
        {
            Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
        });
        var profile = StrategyAdmissionProfiles.DeterministicV1;
        var contentHash = EvidenceCanonicalJson.ComputeSha256(
            new CanonicalStrategyDocument(strategy.StrategyId, "1.0.0", strategy, profile));
        var runtimeStrategy = new AuthorizedRuntimeStrategy(
            new StrategyArtifactIdentity(strategy.StrategyId, "1.0.0", contentHash),
            StrategySelectionMode.RunPaperExperiment,
            strategy,
            profile);
        var run = CreateDailyBacktestConfig(tempDir, activeTickers, now.AddDays(-20), now) with
        {
            RunName = "live-cp1",
            Mode = "paper",
            Engine = new EngineConfig("tpl", workerCount, 64, 5, 60, true),
            TimeWindow = new TimeWindowConfig("rolling", 20, null, null, WarmupLookbackDays: 20),
            Execution = new ExecutionConfig("simulated", "alpaca", DryRun: false, AllowLiveOrders: true, "market", "day", "market", AllowExtendedHoursTrading: true),
            News = enableNews ? new NewsConfig(true, "alpaca", 60, -0.5m) : new NewsConfig(false, "none", 60, -0.5m),
            Portfolio = portfolio
        };

        var runner = new LiveRunner(
            provider.Object,
            catalystProvider: catalystProvider,
            brokerClient: broker.Object,
            lockService: null,
            orderIntents: null,
            orderEvents: null,
            positionLedger: null,
            auditRepo: auditRepo.Object,
            logger: Mock.Of<ILogger<LiveRunner>>(),
            orderSubmissionService: submissions.Object,
            executionRunContext: new ExecutionRunContext(Guid.NewGuid(), "cfg", "v1", "paper", now, Guid.NewGuid(), Guid.NewGuid()),
            candidateRepository: new SimpleInMemoryCandidateRepository(),
            timeProvider: new FixedTimeProvider(now),
            iterationInterval: TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var progress = new Progress<string>(message =>
        {
            if (message.StartsWith("Iteration finished.", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });

        try
        {
            await runner.RunAsync(run, [runtimeStrategy], cts.Token, progress);
        }
        catch (OperationCanceledException)
        {
        }

        return (audits, submittedCount);
    }

    // Builds a short strategy definition configured for the specified daily short setup type.
    private static StrategyDefinition CreateShortStrategy(string shortSetupType) =>
        new(
            StrategyId: "short_" + shortSetupType,
            StrategyName: "Short " + shortSetupType,
            Source: "test",
            Version: 1,
            Timeframe: "1d",
            Direction: "short",
            EntryRules: new EntryRules(
                SetupType: "momentum",
                MinVolumeSpike: 0m,
                MinEntryRsi: 0m,
                MaxEntryRsi: 100m,
                TrendFilter: "none",
                MacdFilter: "none",
                RequirePriceAboveBollingerMiddle: false,
                RequireMacdHistogramPositive: false,
                RequirePriceAboveVwap: false,
                RequirePriceAboveEma20: false,
                RequirePriceAboveEma50: false,
                RequireEma20AboveEma50: false,
                MaxVwapExtensionAtr: null,
                RecentHighLookbackBars: 20,
                VolatilityContractionLookbackBars: 10,
                EnableShort: true,
                ShortSetupType: shortSetupType,
                MaxBollingerWidthPercentile: shortSetupType == "bollinger_squeeze_breakdown" ? 0.20m : null),
            Confluence: new ConfluenceRules(false, "1d", 20, "none"),
            ExitRules: new ExitRules(
                2m, 2m, 72m, false, 2m, 1m, false, false, false, 1,
                false, 6, 6, -0.0001m, 0.003m, false, false, false, 2, 0m, null,
                false, 0.25m, false, false, false),
            Execution: new ExecutionRules("1d", 0m, new ExecutionConfirmationRules(false, 6, "none", "none", "none", null, null)),
            Session: new SessionRules("America/New_York", 0, 0, 0));

    // Builds a TradeSignal whose technical flags satisfy all four tested daily short setup types.
    private static TradeSignal CreatePassingShortSignal(DateTimeOffset timestamp, CatalystEvent? catalyst, decimal? catalystAgeHours) =>
        new(
            Ticker: "TEST",
            Timestamp: timestamp,
            Timeframe: "1d",
            CurrentPrice: 95m,
            CurrentVolume: 2_000_000m,
            CurrentRsi: 55m,
            CurrentAtr: 2m,
            IsAboveVwap: false,
            IsVwapPullback: false,
            IsVwapReclaim: false,
            IsVwapRejection: false,
            IsEma20Pullback: false,
            IsRecentHighBreakout: false,
            IsRecentLowBreakdown: true,
            IsVolatilityContraction: false,
            IsPriceAboveEma20: false,
            IsPriceAboveEma50: false,
            IsEma20AboveEma50: false,
            VwapExtensionAtr: null,
            IsAboveBollingerMiddle: false,
            IsMacdHistogramPositive: false,
            IsMacdNotBearish: false,
            Catalyst: catalyst,
            CatalystAgeHours: catalystAgeHours,
            PriorBollingerWidthPercentile: 0.10m);

    // Yields in-memory OHLCV bars as an async sequence for strict market-data provider mocks.
    private static async IAsyncEnumerable<OhlcvBar> YieldBarsAsync(
        IReadOnlyList<OhlcvBar> bars,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var bar in bars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return bar;
            await Task.Yield();
        }
    }

    // Minimal in-memory IMarketDataProvider + weekday IMarketSessionScheduleProvider for fast deterministic BacktestRunner tests.
    private sealed class InMemoryMarketDataProvider(IReadOnlyList<OhlcvBar> bars) : IMarketDataProvider, IMarketSessionScheduleProvider
    {
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var tickerSet = tickers.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tfSet = timeframes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var bar in bars.Where(b =>
                         tickerSet.Contains(b.Ticker) &&
                         tfSet.Contains(b.Timeframe) &&
                         b.Timestamp >= startUtc &&
                         b.Timestamp <= endUtc))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return bar;
                await Task.Yield();
            }
        }

        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDateInclusive, DateOnly endDateInclusive, CancellationToken cancellationToken)
        {
            var result = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var d = startDateInclusive; d <= endDateInclusive; d = d.AddDays(1))
            {
                result[d] = d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? MarketSessionSchedule.Closed(d)
                    : MarketSessionSchedule.RegularDay(d);
            }
            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(result);
        }
    }

    // Stub catalyst provider used to seed verified CachedCatalystProvider archives in tests.
    private sealed class StubBacktestCatalystProvider(IReadOnlyList<CatalystEvent> events) : ICatalystProvider
    {
        public string ProviderName => "alpaca";

        public Task<IReadOnlyList<CatalystEvent>> GetCatalystsAsync(
            string ticker, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CatalystEvent>>(
                events.Where(e => e.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    // Routes SIP trade-print HTTP requests to a delegate returning deterministic Alpaca JSON pages.
    private sealed class StubSipTradesHttpMessageHandler(Func<Uri, string> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseFactory(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }

    // Fixed UTC TimeProvider for deterministic LiveRunner tests.
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    // Lightweight in-memory ICandidateRepository for LiveRunner single-poll tests.
    private sealed class SimpleInMemoryCandidateRepository : ICandidateRepository
    {
        private readonly object sync = new();
        private readonly Dictionary<Guid, CandidateRecord> candidates = [];
        private readonly Dictionary<Guid, List<CandidateTransitionRecord>> transitions = [];

        public Task<CandidateRecord> UpsertDiscoveryAsync(
            ProductionRun run,
            CandidateRecord candidate,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                if (!candidates.TryGetValue(candidate.CandidateId, out var existing))
                {
                    candidates[candidate.CandidateId] = candidate;
                    return Task.FromResult(candidate);
                }

                existing.RevalidatedAtUtc = candidate.RevalidatedAtUtc;
                existing.ExpiresAtUtc = candidate.ExpiresAtUtc;
                return Task.FromResult(existing);
            }
        }

        public Task<CandidateRecord> ApplyDecisionAsync(
            ProductionRun run,
            Guid candidateId,
            int expectedVersion,
            string semanticDecisionSha256,
            DateTimeOffset expiresAtUtc,
            IReadOnlyList<CandidateTransitionAppendRequest> appended,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                var candidate = candidates[candidateId];
                if (!transitions.TryGetValue(candidateId, out var history))
                {
                    history = [];
                    transitions[candidateId] = history;
                }

                foreach (var transition in appended)
                {
                    StrategyCandidateStateMachine.RequireTransition(candidate.State, transition.NewState);
                    candidate.Version++;
                    history.Add(new CandidateTransitionRecord
                    {
                        CandidateId = candidateId,
                        Sequence = candidate.Version,
                        PreviousState = candidate.State,
                        NewState = transition.NewState,
                        OccurredAtUtc = transition.OccurredAtUtc,
                        ReasonCode = transition.ReasonCode,
                        Source = transition.Source,
                        SemanticDecisionSha256 = semanticDecisionSha256,
                        EvidenceJson = transition.EvidenceJson,
                        RunId = run.RunId,
                        ConfigHash = run.ConfigHash,
                        CodeVersion = run.CodeVersion
                    });
                    candidate.State = transition.NewState;
                }

                candidate.SemanticDecisionSha256 = semanticDecisionSha256;
                candidate.ExpiresAtUtc = expiresAtUtc;
                candidate.RevalidatedAtUtc = appended[^1].OccurredAtUtc;
                return Task.FromResult(candidate);
            }
        }

        public Task<CandidateRecord?> GetAsync(Guid candidateId, CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                return Task.FromResult(candidates.GetValueOrDefault(candidateId));
            }
        }

        public Task<IReadOnlyList<CandidateTransitionRecord>> GetTransitionsAsync(Guid candidateId, CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                return Task.FromResult<IReadOnlyList<CandidateTransitionRecord>>(
                    transitions.GetValueOrDefault(candidateId)?.ToArray() ?? []);
            }
        }
    }
}
