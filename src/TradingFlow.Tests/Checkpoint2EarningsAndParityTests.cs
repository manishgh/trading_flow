using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Data.Context;
using TradingFlow.Data.Earnings;
using TradingFlow.Domain.Audit;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Execution;
using TradingFlow.Domain.Locking;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Earnings;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Models;
using TradingFlow.Web.Services;
using Xunit;

namespace TradingFlow.Tests;

/// <summary>
/// Focused verification suite for Checkpoint 2 deliverables:
/// 1A (pre-earnings entry blackout, exit-before-earnings close, read-only lookups, and backtest diagnostics),
/// 1B (shared PortfolioCandidateRanker and LiveRunner two-phase ranked admission parity), and
/// 1D (bidirectional live broker trailing stops and DailyRthFiveMinuteV1 causal stepped trailing stops).
/// </summary>
public sealed class Checkpoint2EarningsAndParityTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // -------------------------------------------------------------------------
    // 1A — Earnings Proximity, Lookups, Evaluator, YAML, Live & Backtest
    // -------------------------------------------------------------------------

    [Fact]
    public void EarningsProximityCalculator_ExitBeforeEarningsClose_HonorsBmoAmcAndUnknown_ForNextOpenAndImmediate()
    {
        // Earnings on Thursday 2026-05-07; Mon=4, Tue=5, Wed=6, Thu=7 (all trading days).
        var reportDate = new DateOnly(2026, 5, 7);
        var asOf = new DateTimeOffset(2026, 5, 4, 20, 0, 0, TimeSpan.Zero);
        var seenBefore = asOf.AddDays(-10);

        foreach (var window in new[] { EarningsReleaseWindow.BeforeMarketOpen, EarningsReleaseWindow.Unknown })
        {
            var events = new[] { new EarningsScheduleEntry("NVDA", reportDate, window, seenBefore) };

            var dMinus3 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 4), asOf, events);
            var dMinus2 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 5), asOf, events);
            var dMinus1 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 6), asOf, events);
            var d0 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 7), asOf, events);

            Assert.Equal(3, dMinus3!.TradingSessionsAway);
            Assert.Equal(2, dMinus2!.TradingSessionsAway);
            Assert.Equal(1, dMinus1!.TradingSessionsAway);
            Assert.Equal(0, d0!.TradingSessionsAway);

            // Daily next-open execution: must trigger on D-2 close (<= 2) to fill at D-1 open and be flat before D BMO/Unknown.
            Assert.False(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, dMinus3, fillAtNextOpen: true));
            Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, dMinus2, fillAtNextOpen: true));
            Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, dMinus1, fillAtNextOpen: true));
            Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, d0, fillAtNextOpen: true));

            // Intraday/live immediate execution: triggers on D-1 (<= 1) before close.
            Assert.False(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, dMinus2, fillAtNextOpen: false));
            Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, dMinus1, fillAtNextOpen: false));
            Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, d0, fillAtNextOpen: false));
        }

        // AMC on session D: overnight gap is D close -> D+1 open.
        var amcEvents = new[] { new EarningsScheduleEntry("NVDA", reportDate, EarningsReleaseWindow.AfterMarketClose, seenBefore) };
        var amcMinus2 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 5), asOf, amcEvents);
        var amcMinus1 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 6), asOf, amcEvents);
        var amcDay0 = EarningsProximityCalculator.FindNearestKnownUpcoming(new DateOnly(2026, 5, 7), asOf, amcEvents);

        // Daily next-open: trigger on D-1 close (<= 1) to fill at D open, flat before D AMC.
        Assert.False(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, amcMinus2, fillAtNextOpen: true));
        Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, amcMinus1, fillAtNextOpen: true));
        Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, amcDay0, fillAtNextOpen: true));

        // Live immediate exit: trigger on D (== 0) before close.
        Assert.False(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, amcMinus1, fillAtNextOpen: false));
        Assert.True(EarningsProximityCalculator.ShouldExitBeforeEarningsClose(true, amcDay0, fillAtNextOpen: false));

        // Holiday-aware schedule counting: Thu 2026-07-02 -> Mon 2026-07-06 with Fri 2026-07-03 closed = 1 trading session away.
        var holidaySchedules = new Dictionary<DateOnly, MarketSessionSchedule>
        {
            [new(2026, 7, 2)] = MarketSessionSchedule.RegularDay(new(2026, 7, 2)),
            [new(2026, 7, 3)] = MarketSessionSchedule.Closed(new(2026, 7, 3)),
            [new(2026, 7, 4)] = MarketSessionSchedule.Closed(new(2026, 7, 4)),
            [new(2026, 7, 5)] = MarketSessionSchedule.Closed(new(2026, 7, 5)),
            [new(2026, 7, 6)] = MarketSessionSchedule.RegularDay(new(2026, 7, 6))
        };
        Assert.Equal(1, EarningsProximityCalculator.CountTradingSessionsBetween(
            new DateOnly(2026, 7, 2), new DateOnly(2026, 7, 6), holidaySchedules));
    }

    [Fact]
    public void EarningsProximityCalculator_StrictlyEnforcesFirstSeenAtUtc_NoLookAhead()
    {
        var decisionDate = new DateOnly(2026, 5, 5);
        var reportDate = new DateOnly(2026, 5, 6);
        var asOfUtc = new DateTimeOffset(2026, 5, 5, 20, 0, 0, TimeSpan.Zero);

        var futureDiscovered = new[]
        {
            new EarningsScheduleEntry("AAPL", reportDate, EarningsReleaseWindow.BeforeMarketOpen, asOfUtc.AddMinutes(1))
        };
        Assert.Null(EarningsProximityCalculator.FindNearestKnownUpcoming(decisionDate, asOfUtc, futureDiscovered));

        var knownOnTime = new[]
        {
            new EarningsScheduleEntry("AAPL", reportDate, EarningsReleaseWindow.BeforeMarketOpen, asOfUtc)
        };
        var proximity = EarningsProximityCalculator.FindNearestKnownUpcoming(decisionDate, asOfUtc, knownOnTime);
        Assert.NotNull(proximity);
        Assert.Equal(1, proximity!.TradingSessionsAway);
        Assert.True(EarningsProximityCalculator.IsEntryBlocked(2, proximity));
        Assert.False(EarningsProximityCalculator.IsEntryBlocked(0, proximity));
    }

    [Fact]
    public void BasicStrategyEvaluator_EnforcesPreEarningsBlackout_SymmetricallyForLongAndShort()
    {
        var evaluator = new BasicStrategyEvaluator();
        var longStrategy = CreateSimpleDailyLongStrategy("long_earn", "Long Earnings") with
        {
            EntryRules = CreateSimpleDailyLongStrategy("long_earn", "Long Earnings").EntryRules with
            {
                ExcludeDaysBeforeEarnings = 2
            }
        };
        var shortStrategy = CreateSimpleDailyShortStrategy("short_earn", "Short Earnings") with
        {
            EntryRules = CreateSimpleDailyShortStrategy("short_earn", "Short Earnings").EntryRules with
            {
                ExcludeDaysBeforeEarnings = 2
            }
        };

        var blockedSignal = CreateBaseSignal("AAPL", 100m, rsi14: 55m) with
        {
            UpcomingEarningsDaysAway = 2,
            UpcomingEarningsReportDate = new DateOnly(2026, 5, 7),
            UpcomingEarningsReleaseWindow = EarningsReleaseWindow.BeforeMarketOpen
        };
        var longBlocked = evaluator.GetLongEntryRejection(longStrategy, blockedSignal, 1.5m);
        var shortBlocked = evaluator.GetShortEntryRejection(shortStrategy, blockedSignal, 1.5m);
        Assert.Equal(
            "upcoming_earnings_blackout (ReportDate: 2026-05-07, ReleaseWindow: BeforeMarketOpen, TradingSessionsAway: 2, ExcludeWithin: 2)",
            longBlocked);
        Assert.Equal(longBlocked, shortBlocked);

        var clearSignal = blockedSignal with { UpcomingEarningsDaysAway = 3 };
        Assert.Null(evaluator.GetLongEntryRejection(longStrategy, clearSignal, 1.5m));
        Assert.Null(evaluator.GetShortEntryRejection(shortStrategy, clearSignal, 1.5m));

        var unavailableSignal = CreateBaseSignal("AAPL", 100m, rsi14: 55m) with { EarningsScheduleUnavailable = true };
        Assert.Equal("earnings_schedule_unavailable", evaluator.GetLongEntryRejection(longStrategy, unavailableSignal, 1.5m));
        Assert.Equal("earnings_schedule_unavailable", evaluator.GetShortEntryRejection(shortStrategy, unavailableSignal, 1.5m));

        // Even when only ExitBeforeEarningsClose is configured, an unavailable schedule fails closed on new entries.
        var exitOnlyEarningsStrategy = CreateSimpleDailyLongStrategy("long_exit_earn", "Long Exit Earnings") with
        {
            ExitRules = CreateSimpleDailyLongStrategy("long_exit_earn", "Long Exit Earnings").ExitRules with
            {
                ExitBeforeEarningsClose = true
            }
        };
        Assert.Equal("earnings_schedule_unavailable", evaluator.GetLongEntryRejection(exitOnlyEarningsStrategy, unavailableSignal, 1.5m));
    }

    [Fact]
    public void FileEarningsScheduleLookup_SupportsReadOnlySqliteAndJson_EnforcesFirstSeenAtUtc_AndNeverCreatesDb()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Missing path throws FileNotFoundException and never creates a file.
            var missingDb = Path.Combine(tempDir, "does-not-exist.db");
            Assert.Throws<FileNotFoundException>(() => FileEarningsScheduleLookup.Load(missingDb));
            Assert.False(File.Exists(missingDb));

            // 1. Read-only SQLite database with EarningsCalendarEvents table.
            var sqlitePath = Path.Combine(tempDir, "earnings.db");
            using (var conn = new SqliteConnection($"Data Source={sqlitePath};Mode=ReadWriteCreate;Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE EarningsCalendarEvents (
                        Id TEXT PRIMARY KEY,
                        Ticker TEXT NOT NULL,
                        ReportDateExchange TEXT NOT NULL,
                        ReleaseWindow TEXT NOT NULL,
                        FirstSeenAtUtc TEXT NOT NULL
                    );
                    INSERT INTO EarningsCalendarEvents VALUES
                        ('e1', 'AAPL', '2026-05-07', 'BeforeMarketOpen', '2026-04-20T12:00:00Z'),
                        ('e2', 'AAPL', '2026-05-08', 'AfterMarketClose', '2026-05-06T22:00:00Z'),
                        ('e3', 'MSFT', '2026-05-12', 'AfterMarketClose', '2026-04-25T12:00:00Z');
                    """;
                cmd.ExecuteNonQuery();
            }

            var sqliteLookup = FileEarningsScheduleLookup.Load(sqlitePath);
            Assert.NotNull(sqliteLookup.Coverage);
            Assert.Equal(new DateOnly(2026, 5, 7), sqliteLookup.Coverage!.MinReportDateExchange);
            Assert.Equal(new DateOnly(2026, 5, 12), sqliteLookup.Coverage.MaxReportDateExchange);
            Assert.Equal(3, sqliteLookup.Coverage.EventCount);

            // As of 2026-05-05 20:00Z, only e1 is known (e2 FirstSeenAtUtc is 2026-05-06T22:00:00Z).
            var knownAtMay5 = sqliteLookup.GetKnownUpcomingEarnings(
                "aapl",
                new DateTimeOffset(2026, 5, 5, 20, 0, 0, TimeSpan.Zero),
                new DateOnly(2026, 5, 5),
                new DateOnly(2026, 5, 15));
            var singleKnown = Assert.Single(knownAtMay5);
            Assert.Equal(new DateOnly(2026, 5, 7), singleKnown.ReportDateExchange);
            Assert.Equal(EarningsReleaseWindow.BeforeMarketOpen, singleKnown.ReleaseWindow);

            // 2. JSON array schedule file (including shorthand "AMC" / "BMO").
            var jsonPath = Path.Combine(tempDir, "earnings.json");
            File.WriteAllText(jsonPath, """
                [
                  { "ticker": "NVDA", "reportDateExchange": "2026-05-20", "releaseWindow": "AMC", "firstSeenAtUtc": "2026-05-01T00:00:00Z" },
                  { "ticker": "NVDA", "reportDateExchange": "2026-05-21", "releaseWindow": "BMO", "firstSeenAtUtc": "2026-05-19T18:00:00Z" }
                ]
                """);
            var jsonLookup = FileEarningsScheduleLookup.Load(jsonPath);
            Assert.Equal(new DateOnly(2026, 5, 20), jsonLookup.Coverage!.MinReportDateExchange);
            Assert.Equal(new DateOnly(2026, 5, 21), jsonLookup.Coverage.MaxReportDateExchange);
            var nvdaAtMay18 = jsonLookup.GetKnownUpcomingEarnings(
                "NVDA",
                new DateTimeOffset(2026, 5, 18, 20, 0, 0, TimeSpan.Zero),
                new DateOnly(2026, 5, 18),
                new DateOnly(2026, 5, 25));
            Assert.Equal(EarningsReleaseWindow.AfterMarketClose, Assert.Single(nvdaAtMay18).ReleaseWindow);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void RepositoryEarningsScheduleLookup_StrictlyEnforcesFirstSeenAtUtc()
    {
        var asOfUtc = new DateTimeOffset(2026, 5, 5, 20, 0, 0, TimeSpan.Zero);
        var repo = new Mock<IEarningsRepository>(MockBehavior.Strict);
        repo.Setup(x => x.GetCalendarAsync(
                new DateOnly(2026, 5, 5),
                new DateOnly(2026, 5, 15),
                It.IsAny<IReadOnlyCollection<string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new EarningsCalendarEvent
                {
                    Id = "known",
                    Ticker = "AAPL",
                    ReportDateExchange = new DateOnly(2026, 5, 7),
                    ReleaseWindow = EarningsReleaseWindow.BeforeMarketOpen,
                    FirstSeenAtUtc = asOfUtc.AddDays(-5)
                },
                new EarningsCalendarEvent
                {
                    Id = "future",
                    Ticker = "AAPL",
                    ReportDateExchange = new DateOnly(2026, 5, 6),
                    ReleaseWindow = EarningsReleaseWindow.AfterMarketClose,
                    FirstSeenAtUtc = asOfUtc.AddMinutes(5)
                }
            ]);

        var lookup = new RepositoryEarningsScheduleLookup(repo.Object);
        Assert.Null(lookup.Coverage);
        var results = lookup.GetKnownUpcomingEarnings("AAPL", asOfUtc, new DateOnly(2026, 5, 5), new DateOnly(2026, 5, 15));
        var match = Assert.Single(results);
        Assert.Equal(new DateOnly(2026, 5, 7), match.ReportDateExchange);
    }

    [Fact]
    public void YamlAndSerialization_RoundTripEarningsFields_AndPreserveLegacyHashesWhenUnset()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var reader = new SimpleYamlReader();
            var baseline = CreateSimpleDailyLongStrategy("legacy_v1", "Legacy V1");
            var baselineJson = EvidenceCanonicalJson.SerializeToUtf8Bytes(baseline);
            var baselineJsonText = System.Text.Encoding.UTF8.GetString(baselineJson);
            Assert.DoesNotContain("ExcludeDaysBeforeEarnings", baselineJsonText, StringComparison.Ordinal);
            Assert.DoesNotContain("ExitBeforeEarningsClose", baselineJsonText, StringComparison.Ordinal);

            var baselineYaml = RunConfigWriter.SerializeStrategyYaml(baseline);
            Assert.DoesNotContain("exclude_days_before_earnings", baselineYaml, StringComparison.Ordinal);
            Assert.DoesNotContain("exit_before_earnings_close", baselineYaml, StringComparison.Ordinal);

            var baselinePath = Path.Combine(tempDir, "legacy.yaml");
            File.WriteAllText(baselinePath, baselineYaml);
            var roundTrippedBaseline = reader.ReadStrategy(baselinePath);
            Assert.Equal(
                EvidenceCanonicalJson.ComputeSha256(baseline),
                EvidenceCanonicalJson.ComputeSha256(roundTrippedBaseline));

            // Strategy with both earnings rules set round-trips cleanly.
            var withEarnings = baseline with
            {
                EntryRules = baseline.EntryRules with { ExcludeDaysBeforeEarnings = 3 },
                ExitRules = baseline.ExitRules with { ExitBeforeEarningsClose = true }
            };
            var earningsYaml = RunConfigWriter.SerializeStrategyYaml(withEarnings);
            Assert.Contains("exclude_days_before_earnings: 3", earningsYaml, StringComparison.Ordinal);
            Assert.Contains("exit_before_earnings_close: true", earningsYaml, StringComparison.Ordinal);
            var earningsPath = Path.Combine(tempDir, "earnings-strategy.yaml");
            File.WriteAllText(earningsPath, earningsYaml);
            var parsedEarnings = reader.ReadStrategy(earningsPath);
            Assert.Equal(3, parsedEarnings.EntryRules.ExcludeDaysBeforeEarnings);
            Assert.True(parsedEarnings.ExitRules.ExitBeforeEarningsClose);

            // Negative exclude_days_before_earnings is rejected cleanly.
            var invalidPath = Path.Combine(tempDir, "invalid-earnings.yaml");
            File.WriteAllText(invalidPath, earningsYaml.Replace("exclude_days_before_earnings: 3", "exclude_days_before_earnings: -1"));
            Assert.Throws<InvalidOperationException>(() => reader.ReadStrategy(invalidPath));

            // NewsConfig without EarningsCalendarPath omits property in JSON; run YAML with earnings_calendar_path parses cleanly.
            var defaultNewsJson = System.Text.Encoding.UTF8.GetString(
                EvidenceCanonicalJson.SerializeToUtf8Bytes(new NewsConfig(false, "none", 60, -0.5m)));
            Assert.DoesNotContain("EarningsCalendarPath", defaultNewsJson, StringComparison.Ordinal);

            var calendarFile = Path.Combine(tempDir, "cal.json");
            File.WriteAllText(calendarFile, "[]");
            var runYamlPath = Path.Combine(tempDir, "run.yaml");
            File.WriteAllText(runYamlPath, BuildMinimalBacktestRunYaml(tempDir, "earnings-strategy.yaml", calendarFile));
            var parsedRun = reader.ReadBacktestRun(runYamlPath);
            Assert.Equal(Path.GetFullPath(calendarFile), parsedRun.News.EarningsCalendarPath);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task LiveRunner_FailsClosedWithEarningsScheduleUnavailable_WhenLookupMissingOrThrows()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var strategy = CreateSimpleDailyLongStrategy("live_earn_fc", "Live Earnings FailClosed") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("live_earn_fc", "Live Earnings FailClosed").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = 2
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            // Case 1: lookup is null.
            var (auditsMissing, submittedMissing) = await RunSingleLivePollAsync(
                tempDir,
                ["AAPL"],
                strategy,
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
                earningsScheduleLookup: null);
            Assert.Equal(0, submittedMissing);
            Assert.Contains(auditsMissing, a => a.Decision == "Rejected" && a.RejectionReason == "earnings_schedule_unavailable");

            // Case 2: lookup throws.
            var throwingLookup = new Mock<IEarningsScheduleLookup>(MockBehavior.Strict);
            throwingLookup.Setup(x => x.GetKnownUpcomingEarnings(
                    It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
                .Throws(new InvalidOperationException("sqlite locked"));
            var (auditsThrowing, submittedThrowing) = await RunSingleLivePollAsync(
                tempDir,
                ["AAPL"],
                strategy,
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
                earningsScheduleLookup: throwingLookup.Object);
            Assert.Equal(0, submittedThrowing);
            Assert.Contains(auditsThrowing, a => a.Decision == "Rejected" && a.RejectionReason == "earnings_schedule_unavailable");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task LiveRunner_SubmitsPreEarningsExit_ForOpenPositionBeforeBmoEarnings()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Poll at Wednesday 2026-05-06 15:00 NY (19:00Z); BMO earnings on Thursday 2026-05-07 (1 session away).
            var nowUtc = new DateTimeOffset(2026, 5, 6, 19, 0, 0, TimeSpan.Zero);
            var bars = BuildTrendingDailyBars("NVDA", new DateOnly(2026, 4, 1), 26, startPrice: 100m, step: 0.5m);
            var strategy = CreateSimpleDailyLongStrategy("live_pre_earn_exit", "Live Pre-Earnings Exit") with
            {
                ExitRules = CreateSimpleDailyLongStrategy("live_pre_earn_exit", "Live Pre-Earnings Exit").ExitRules with
                {
                    ExitBeforeEarningsClose = true,
                    MaxHoldHours = 2400m
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            var runId = Guid.NewGuid();
            var entryClientOrderId = "tf-entry-pre-earn-1";
            var positionGenerationEventId = 42L;
            var entryTime = bars[18].Timestamp;

            var provider = new Mock<IMarketDataProvider>(MockBehavior.Strict);
            provider.Setup(x => x.GetBarsAsync(
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<CancellationToken>()))
                .Returns((IReadOnlyCollection<string> _, IReadOnlyCollection<string> _, DateTimeOffset _, DateTimeOffset _, CancellationToken ct) =>
                    YieldBars(bars, ct));

            var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
            broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<ActiveBrokerOrder>());
            broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new BrokerPosition("NVDA", "long", 50m, 108m, 112m, 200m)]);

            var ledger = new Mock<IPositionLedgerRepository>(MockBehavior.Strict);
            ledger.Setup(x => x.ListCurrentForRunAsync(runId, It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new RunOwnedPositionLedgerSnapshot(
                        new PositionLedgerSnapshot(
                            "acct-1", "NVDA", 50m, strategy.StrategyId, entryTime, entryTime,
                            positionGenerationEventId, positionGenerationEventId, entryClientOrderId, entryClientOrderId, 108m, "buy"),
                        runId)
                ]);

            var intents = new Mock<IOrderIntentRepository>(MockBehavior.Strict);
            intents.Setup(x => x.GetByClientOrderIdAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderIntentRecord
                {
                    IntentId = Guid.NewGuid(),
                    ClientOrderId = entryClientOrderId,
                    RunId = runId,
                    AccountId = "acct-1",
                    StrategyId = strategy.StrategyId,
                    Symbol = "NVDA",
                    Side = "buy",
                    Kind = OrderIntentKind.StrategyEntry,
                    LimitPrice = 108m,
                    StopPrice = 95m,
                    CreatedAtUtc = entryTime,
                    RequestJson = "{\"takeProfitPrice\":250}"
                });

            var orderEvents = new Mock<IOrderEventRepository>(MockBehavior.Strict);
            orderEvents.Setup(x => x.GetCurrentAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderStateSnapshot(
                    runId, entryClientOrderId, "broker-entry-1", OrderState.Filled, entryTime, entryTime, 50m, 108m, 1));

            PositionExitSubmission? capturedExit = null;
            var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
            submissions.Setup(x => x.SubmitPositionExitAsync(
                    It.IsAny<PositionExitSubmission>(), broker.Object, It.IsAny<CancellationToken>()))
                .Callback<PositionExitSubmission, IBrokerClient, CancellationToken>((sub, _, _) => capturedExit = sub)
                .ReturnsAsync(new OrderSubmissionResult("broker-exit-1", "cl-exit-1", Guid.NewGuid(), nowUtc, true));

            var earningsLookup = FileEarningsScheduleLookup.FromEntries(
            [
                new EarningsScheduleEntry("NVDA", new DateOnly(2026, 5, 7), EarningsReleaseWindow.BeforeMarketOpen, nowUtc.AddDays(-7))
            ]);

            var runner = new LiveRunner(
                provider.Object,
                catalystProvider: null,
                brokerClient: broker.Object,
                lockService: null,
                orderIntents: intents.Object,
                orderEvents: orderEvents.Object,
                positionLedger: ledger.Object,
                auditRepo: null,
                logger: Mock.Of<ILogger<LiveRunner>>(),
                orderSubmissionService: submissions.Object,
                executionRunContext: new ExecutionRunContext(runId, "cfg", "v1", "paper", nowUtc, Guid.NewGuid(), Guid.NewGuid()),
                candidateRepository: new SimpleInMemoryCandidateRepository(),
                timeProvider: new FixedTimeProvider(nowUtc),
                iterationInterval: TimeSpan.FromMilliseconds(50),
                earningsScheduleLookup: earningsLookup);

            var runtimeStrategy = AuthorizeStrategy(strategy, StrategySelectionMode.RunPaperExperiment);
            var run = CreateLiveRunConfig(tempDir, ["NVDA"], new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true));
            await RunOneLiveIterationAsync(runner, run, [runtimeStrategy]);

            Assert.NotNull(capturedExit);
            Assert.Equal("NVDA", capturedExit!.Symbol);
            Assert.Equal(TechnicalExecutionEngine.PreEarningsExitReason, capturedExit.Reason);
            Assert.Equal(50m, capturedExit.Quantity);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_EnforcesEarningsBlackoutAndExit_WithHonestCoverageDiagnostics()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // 30 trading sessions starting 2026-04-01; window covers sessions 20..29.
            var dailyBars = BuildTrendingDailyBars("AAPL", new DateOnly(2026, 4, 1), 32, startPrice: 100m, step: 0.5m);
            var schedules = BuildDailySchedules(dailyBars);
            var evalStart = dailyBars[18].Timestamp;
            var evalEnd = dailyBars[^1].Timestamp.AddDays(1);

            // Place BMO earnings on dailyBars[24] (known well before evalStart) and cover ONLY [dailyBars[20]..dailyBars[25]]
            // so earlier/later bars honestly record SignalsWithoutScheduleCoverage > 0 while covered bars test both blackout & exit!
            var minCovDate = ExchangeSessionCalendar.SessionDate(dailyBars[20].Timestamp);
            var reportDate = ExchangeSessionCalendar.SessionDate(dailyBars[24].Timestamp);
            var maxCovDate = ExchangeSessionCalendar.SessionDate(dailyBars[25].Timestamp);
            var calendarPath = Path.Combine(tempDir, "backtest-earnings.json");
            File.WriteAllText(calendarPath, JsonSerializer.Serialize(new[]
            {
                new
                {
                    Ticker = "AAPL",
                    ReportDateExchange = reportDate.ToString("yyyy-MM-dd"),
                    ReleaseWindow = "BeforeMarketOpen",
                    FirstSeenAtUtc = dailyBars[0].Timestamp.ToString("O")
                },
                new
                {
                    Ticker = "OTHER",
                    ReportDateExchange = minCovDate.ToString("yyyy-MM-dd"),
                    ReleaseWindow = "AfterMarketClose",
                    FirstSeenAtUtc = dailyBars[0].Timestamp.ToString("O")
                },
                new
                {
                    Ticker = "OTHER",
                    ReportDateExchange = maxCovDate.ToString("yyyy-MM-dd"),
                    ReleaseWindow = "AfterMarketClose",
                    FirstSeenAtUtc = dailyBars[0].Timestamp.ToString("O")
                }
            }));

            var strategy = CreateSimpleDailyLongStrategy("bt_earn", "Backtest Earnings") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("bt_earn", "Backtest Earnings").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = 1
                },
                ExitRules = CreateSimpleDailyLongStrategy("bt_earn", "Backtest Earnings").ExitRules with
                {
                    ExitBeforeEarningsClose = true,
                    TargetRMultiple = 20m,
                    MaxHoldHours = 2400m
                }
            };

            var run = CreateDailyBacktestRunConfig(tempDir, ["AAPL"], evalStart, evalEnd, calendarPath);
            var provider = new StaticScheduleMarketDataProvider(dailyBars, schedules);
            var runner = CreateBacktestRunner(tempDir, provider);
            var result = await runner.RunAsync(
                run,
                [strategy],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "bt-earnings.json"),
                CancellationToken.None);

            Assert.NotNull(result.EarningsScheduleDiagnostics);
            var diag = result.EarningsScheduleDiagnostics!;
            Assert.Equal(minCovDate, diag.CoverageStartDate);
            Assert.Equal(maxCovDate, diag.CoverageEndDate);
            Assert.True(diag.SignalsEvaluatedWithCoverage > 0, "Expected signals inside coverage window.");
            Assert.True(diag.SignalsWithoutScheduleCoverage > 0, "Expected signals outside coverage window to be reported honestly.");
            Assert.True(diag.EntriesBlockedByEarnings > 0, "Expected entries within ExcludeDaysBeforeEarnings to be blocked.");
            Assert.True(diag.ExitsTriggeredBeforeEarnings > 0, "Expected open trade before BMO earnings to trigger pre_earnings_exit.");
            var expectedPreEarningsExitDate = ExchangeSessionCalendar.SessionDate(dailyBars[23].Timestamp);
            var preEarningsTrade = Assert.Single(result.CompletedTrades, t => t.ExitReason == TechnicalExecutionEngine.PreEarningsExitReason);
            var entryFill = Assert.Single(result.PortfolioState!.Fills, f => f.CandidateId == preEarningsTrade.CandidateId && f.IsEntry);
            var exitFill = Assert.Single(result.PortfolioState!.Fills, f => f.CandidateId == preEarningsTrade.CandidateId && !f.IsEntry);
            Assert.True(
                entryFill.SourceSessionDate < expectedPreEarningsExitDate,
                $"Expected entry strictly before pre-earnings exit session {expectedPreEarningsExitDate}, got {entryFill.SourceSessionDate}.");
            Assert.Equal(expectedPreEarningsExitDate, exitFill.SourceSessionDate);
            Assert.DoesNotContain(
                result.CompletedTrades,
                t =>
                {
                    var en = result.PortfolioState!.Fills.First(f => f.CandidateId == t.CandidateId && f.IsEntry).SourceSessionDate;
                    var ex = result.PortfolioState!.Fills.Last(f => f.CandidateId == t.CandidateId && !f.IsEntry).SourceSessionDate;
                    return en < reportDate && ex >= reportDate;
                });

            // Artifact manifest integrity must verify cleanly on the earnings-configured backtest.
            Assert.False(String.IsNullOrWhiteSpace(result.ArtifactManifestPath));
            var verifiedManifest = await BacktestArtifactIntegrity.VerifyManifestAsync(result.ArtifactManifestPath!);
            Assert.True(verifiedManifest.PublicationComplete);
            Assert.Equal(0, verifiedManifest.Coverage.ExecutionFailureCount);

            // Verify a control strategy without earnings rules keeps EarningsScheduleDiagnostics == null.
            var controlStrategy = CreateSimpleDailyLongStrategy("bt_no_earn", "Backtest No Earnings");
            var controlRun = CreateDailyBacktestRunConfig(tempDir, ["AAPL"], evalStart, evalEnd, earningsCalendarPath: null);
            var controlResult = await runner.RunAsync(
                controlRun,
                [controlStrategy],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "bt-control.json"),
                CancellationToken.None);
            Assert.Null(controlResult.EarningsScheduleDiagnostics);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // 1B — Shared PortfolioCandidateRanker & LiveRunner Two-Phase Ranked Admission
    // -------------------------------------------------------------------------

    [Fact]
    public void PortfolioCandidateRanker_SupportsAllModes_FallbackSemantics_AndValidation()
    {
        var baseStrategy = CreateSimpleDailyLongStrategy("rank", "Rank");
        var signal = CreateBaseSignal("AAPL", 100m, rsi14: 68m) with
        {
            CurrentRsi2 = 12m,
            PriceVs52WeekHighPct = -2.5m,
            RelativeVolume = 3.4m
        };
        var missingSignal = CreateBaseSignal("MSFT", 100m, rsi14: 42m) with
        {
            CurrentRsi2 = null,
            PriceVs52WeekHighPct = null,
            RelativeVolume = null
        };

        Assert.Equal(0m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "none"), signal));
        Assert.Equal(88m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "rsi2_ascending"), signal));
        Assert.Equal(0m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "rsi2_ascending"), missingSignal));
        Assert.Equal(12m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "rsi2_descending"), signal));
        Assert.Equal(0m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "rsi2_descending"), missingSignal));

        // close_vs_52w_high_descending: 0% > -2.5% > -15% > missing (decimal.MinValue).
        var nearHigh = signal with { PriceVs52WeekHighPct = -1m };
        var farFromHigh = signal with { PriceVs52WeekHighPct = -15m };
        var mode52w = WithRankMode(baseStrategy, "CLOSE_VS_52W_HIGH_DESCENDING");
        Assert.True(
            PortfolioCandidateRanker.ResolveSelectionScore(mode52w, nearHigh) >
            PortfolioCandidateRanker.ResolveSelectionScore(mode52w, farFromHigh));
        Assert.Equal(Decimal.MinValue, PortfolioCandidateRanker.ResolveSelectionScore(mode52w, missingSignal));

        // relative_volume_descending: higher RVOL wins; missing gets decimal.MinValue.
        var modeRvol = WithRankMode(baseStrategy, "relative_volume_descending");
        Assert.Equal(3.4m, PortfolioCandidateRanker.ResolveSelectionScore(modeRvol, signal));
        Assert.Equal(Decimal.MinValue, PortfolioCandidateRanker.ResolveSelectionScore(modeRvol, missingSignal));

        // rsi14_descending and rsi14_ascending.
        Assert.Equal(68m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "rsi14_descending"), signal));
        Assert.Equal(32m, PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "rsi14_ascending"), signal));

        // Unknown mode rejected cleanly.
        Assert.False(PortfolioCandidateRanker.IsSupported("magic_rank"));
        Assert.Throws<InvalidOperationException>(() => PortfolioCandidateRanker.Validate("magic_rank"));
        Assert.Throws<NotSupportedException>(() => PortfolioCandidateRanker.ResolveSelectionScore(WithRankMode(baseStrategy, "magic_rank"), signal));
    }

    [Fact]
    public async Task LiveRunner_TwoPhaseRankedAdmission_AdmitsHighestRankedTicker_UnderSessionEntryCap()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Three tickers trigger on the same poll (workerCount = 4):
            // AAA has lowest RSI(14), MMM has medium RSI(14), ZZZ has highest RSI(14).
            // Under rsi14_descending and MaxNewEntriesPerSession = 1, ZZZ MUST be admitted deterministically!
            var strategy = CreateSimpleDailyLongStrategy("live_rank_cap", "Live Rank Cap") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("live_rank_cap", "Live Rank Cap").EntryRules with
                {
                    PortfolioRankMode = PortfolioCandidateRanker.Rsi14Descending
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            var barsByTicker = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                // Gentle oscillation -> lower RSI(14) (~55).
                ["AAA"] = BuildOscillatingDailyBars("AAA", new DateOnly(2026, 4, 1), 25, startPrice: 100m, upStep: 0.6m, downStep: 0.4m),
                // Moderate uptrend -> medium RSI(14) (~75).
                ["MMM"] = BuildOscillatingDailyBars("MMM", new DateOnly(2026, 4, 1), 25, startPrice: 100m, upStep: 1.0m, downStep: 0.2m),
                // Pure monotonic rally -> highest RSI(14) (~100).
                ["ZZZ"] = BuildTrendingDailyBars("ZZZ", new DateOnly(2026, 4, 1), 25, startPrice: 100m, step: 1.5m)
            };

            var submittedTickers = new List<string>();
            var (audits, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                ["AAA", "MMM", "ZZZ"],
                strategy,
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true, MaxNewEntriesPerSession: 1),
                customBarsByTicker: barsByTicker,
                workerCount: 4,
                onSubmitted: sub => { lock (submittedTickers) submittedTickers.Add(sub.Order.Ticker); });

            Assert.Equal(1, submittedCount);
            Assert.Equal(["ZZZ"], submittedTickers);
            Assert.Contains(audits, a => a.Ticker == "AAA" && a.RejectionReason?.StartsWith("max_new_entries_per_session_reached", StringComparison.Ordinal) == true);
            Assert.Contains(audits, a => a.Ticker == "MMM" && a.RejectionReason?.StartsWith("max_new_entries_per_session_reached", StringComparison.Ordinal) == true);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task LiveRunner_TwoPhaseRankedAdmission_AdmitsHighestRankedTicker_UnderTightCashReserve()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // CashReservePct = 80% on $100k equity leaves $20k headroom; MaxPositionNotionalPct = 15% ($15k per trade)
            // fits ONLY 1 full trade before cash reserve blocks the next two!
            // ZZZ has highest RSI(14), so ZZZ must be admitted ahead of AAA and MMM.
            var strategy = CreateSimpleDailyLongStrategy("live_rank_cash", "Live Rank Cash") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("live_rank_cash", "Live Rank Cash").EntryRules with
                {
                    PortfolioRankMode = PortfolioCandidateRanker.Rsi14Descending
                },
                ExitRules = CreateSimpleDailyLongStrategy("live_rank_cash", "Live Rank Cash").ExitRules with
                {
                    StopAtrMultiple = 1.0m
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            var barsByTicker = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                ["AAA"] = BuildOscillatingDailyBars("AAA", new DateOnly(2026, 4, 1), 25, startPrice: 100m, upStep: 0.6m, downStep: 0.4m),
                ["MMM"] = BuildOscillatingDailyBars("MMM", new DateOnly(2026, 4, 1), 25, startPrice: 100m, upStep: 1.0m, downStep: 0.2m),
                ["ZZZ"] = BuildTrendingDailyBars("ZZZ", new DateOnly(2026, 4, 1), 25, startPrice: 100m, step: 1.5m)
            };

            var submittedTickers = new List<string>();
            var (_, submittedCount) = await RunSingleLivePollAsync(
                tempDir,
                ["AAA", "MMM", "ZZZ"],
                strategy,
                new PortfolioConfig(100_000m, 5m, 25m, 5, 0m, 0m, 1, true, CashReservePct: 80m),
                customBarsByTicker: barsByTicker,
                workerCount: 4,
                onSubmitted: sub => { lock (submittedTickers) submittedTickers.Add(sub.Order.Ticker); });

            Assert.Equal(1, submittedCount);
            Assert.Equal(["ZZZ"], submittedTickers);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // 1D — Short Live Broker Trailing Stop & DailyRthFiveMinuteV1 Stepped Stops
    // -------------------------------------------------------------------------

    // The shared replacement command can only raise sell stops, so a short position's buy stop could never be
    // lowered at the broker. Paper must refuse the strategy at start-up, before any broker or order work.
    [Fact]
    public async Task LiveRunner_RefusesShortAtrTrailingStop_BeforeAnyBrokerWork()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Falling 5-minute bars after a short entry at 100 with initial buy-stop at 105 (stopDistance = 5).
            // Price drops to ~86 (> 2.5R profit, ATR ~ 1.0), so trailing stop lowers well below 105 (e.g. ~88)!
            var start = new DateTimeOffset(2026, 7, 20, 13, 30, 0, TimeSpan.Zero);
            var bars5m = new List<OhlcvBar>();
            for (var i = 0; i < 40; i++)
            {
                var close = 104m - (i * 0.45m);
                bars5m.Add(new OhlcvBar("SHRT", start.AddMinutes(i * 5), "5m", close + 0.2m, close + 0.4m, close - 0.3m, close, 100_000m));
            }
            var dailyBars = BuildTrendingDailyBars("SHRT", new DateOnly(2026, 6, 1), 25, startPrice: 110m, step: -0.2m);
            var allBars = dailyBars.Concat(bars5m).ToArray();
            var nowUtc = bars5m[^1].Timestamp.AddMinutes(5);
            var entryTime = bars5m[10].Timestamp;

            var strategy = CreateSimpleDailyShortStrategy("live_short_trail", "Live Short Trail") with
            {
                ExitRules = CreateSimpleDailyShortStrategy("live_short_trail", "Live Short Trail").ExitRules with
                {
                    EnableAtrTrailingStop = true,
                    TrailingStopAtrMultiple = 2.0m,
                    TrailingActivationR = 1.0m,
                    TargetRMultiple = 20m,
                    MaxHoldHours = 2400m
                },
                Execution = new ExecutionRules("5m", 0m),
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            var runId = Guid.NewGuid();
            var entryClientOrderId = "tf-short-entry-1";
            var stopOwnerClientOrderId = "tf-short-stop-owner-1";
            var positionGenerationEventId = 77L;

            var provider = new Mock<IMarketDataProvider>(MockBehavior.Strict);
            provider.Setup(x => x.GetBarsAsync(
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<DateTimeOffset>(),
                    It.IsAny<CancellationToken>()))
                .Returns((IReadOnlyCollection<string> _, IReadOnlyCollection<string> _, DateTimeOffset _, DateTimeOffset _, CancellationToken ct) =>
                    YieldBars(allBars, ct));

            var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
            broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new ActiveBrokerOrder(
                        OrderId: "short-stop-leg-1",
                        Ticker: "SHRT",
                        Side: "buy",
                        Status: "new",
                        OrderType: "stop",
                        LimitPrice: null,
                        StopPrice: 105m,
                        Qty: 100m,
                        CreatedAt: entryTime,
                        ClientOrderId: stopOwnerClientOrderId,
                        FilledQuantity: 0m,
                        FilledAveragePrice: null,
                        UpdatedAt: nowUtc)
                ]);
            broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new BrokerPosition("SHRT", "short", -100m, 100m, 86m, 1400m)]);

            var ledger = new Mock<IPositionLedgerRepository>(MockBehavior.Strict);
            ledger.Setup(x => x.ListCurrentForRunAsync(runId, It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new RunOwnedPositionLedgerSnapshot(
                        new PositionLedgerSnapshot(
                            "acct-1", "SHRT", -100m, strategy.StrategyId, entryTime, entryTime,
                            positionGenerationEventId, positionGenerationEventId, entryClientOrderId, entryClientOrderId, 100m, "sell"),
                        runId)
                ]);

            var intents = new Mock<IOrderIntentRepository>(MockBehavior.Strict);
            intents.Setup(x => x.GetByClientOrderIdAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderIntentRecord
                {
                    IntentId = Guid.NewGuid(),
                    ClientOrderId = entryClientOrderId,
                    RunId = runId,
                    AccountId = "acct-1",
                    StrategyId = strategy.StrategyId,
                    Symbol = "SHRT",
                    Side = "sell",
                    Kind = OrderIntentKind.StrategyEntry,
                    LimitPrice = 100m,
                    StopPrice = 105m,
                    CreatedAtUtc = entryTime,
                    RequestJson = "{\"takeProfitPrice\":50}"
                });
            intents.Setup(x => x.GetByClientOrderIdAsync(stopOwnerClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderIntentRecord
                {
                    IntentId = Guid.NewGuid(),
                    ClientOrderId = stopOwnerClientOrderId,
                    RunId = runId,
                    AccountId = "acct-1",
                    StrategyId = strategy.StrategyId,
                    Symbol = "SHRT",
                    Side = "buy",
                    Kind = OrderIntentKind.ProtectiveStop,
                    PositionGenerationEventId = positionGenerationEventId,
                    StopPrice = 105m,
                    CreatedAtUtc = entryTime
                });

            var orderEvents = new Mock<IOrderEventRepository>(MockBehavior.Strict);
            orderEvents.Setup(x => x.GetCurrentAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderStateSnapshot(
                    runId, entryClientOrderId, "broker-short-1", OrderState.Filled, entryTime, entryTime, 100m, 100m, 1));

            ProtectiveStopReplacementSubmission? capturedReplace = null;
            var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
            submissions.Setup(x => x.ReplaceProtectiveStopAsync(
                    It.IsAny<ProtectiveStopReplacementSubmission>(), broker.Object, It.IsAny<CancellationToken>()))
                .Callback<ProtectiveStopReplacementSubmission, IBrokerClient, CancellationToken>((rep, _, _) => capturedReplace = rep)
                .ReturnsAsync((ProtectiveStopReplacementSubmission rep, IBrokerClient _, CancellationToken _) =>
                    new ActiveBrokerOrder(
                        rep.BrokerOrderId, rep.Symbol, "buy", "new", "stop", null, rep.StopPrice, 100m,
                        entryTime, rep.OwnerClientOrderId, 0m, null, nowUtc));

            var runner = new LiveRunner(
                provider.Object,
                catalystProvider: null,
                brokerClient: broker.Object,
                lockService: null,
                orderIntents: intents.Object,
                orderEvents: orderEvents.Object,
                positionLedger: ledger.Object,
                auditRepo: null,
                logger: Mock.Of<ILogger<LiveRunner>>(),
                orderSubmissionService: submissions.Object,
                executionRunContext: new ExecutionRunContext(runId, "cfg", "v1", "paper", nowUtc, Guid.NewGuid(), Guid.NewGuid()),
                candidateRepository: new SimpleInMemoryCandidateRepository(),
                timeProvider: new FixedTimeProvider(nowUtc),
                iterationInterval: TimeSpan.FromMilliseconds(50));

            var runtimeStrategy = AuthorizeStrategy(strategy, StrategySelectionMode.RunPaperExperiment);
            var run = CreateLiveRunConfig(tempDir, ["SHRT"], new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true)) with
            {
                Intervals = ["1d", "5m"]
            };
            var refusal = await Assert.ThrowsAsync<NotSupportedException>(() => RunOneLiveIterationAsync(runner, run, [runtimeStrategy]));

            Assert.Contains("short strategy", refusal.Message, StringComparison.Ordinal);
            Assert.Null(capturedReplace);
            submissions.VerifyNoOtherCalls();
            broker.VerifyNoOtherCalls();
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_DailyRthFiveMinuteV1_ExecutesCausalSteppedTrailingStop_AndPassesArtifactIntegrity()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Build 24 trading days starting 2026-04-01:
            // - Days 0..19: warmup flat/mild bars around 100 (ATR ~ 2).
            // - Day 20 (signal day): closes at 100, triggers entry for Day 21 open.
            // - Day 21 (entry day): opens at 100 (initial stop = 100 - 1*ATR ~= 98), rallies smoothly to High=110, Close=109!
            //   Because Day 21 High=110 (> +4R profit), at Day 21 close stepped trailing stop moves to ~110 - 1*ATR ~= 106.5 (> 98)!
            // - Day 22 (next session): 5m bars open at 108, then 09:35 NY bar dips to Low=103 (below stepped stop ~106.5,
            //   but well ABOVE initial stop ~98!) -> MUST fill stepped trailing stop with ExitReason == "trailing_stop"!
            // - Day 23: terminal open liquidation session.
            var dates = GenerateWeekdays(new DateOnly(2026, 4, 1), 24);
            var dailyBars = new List<OhlcvBar>();
            var fineBars = new List<OhlcvBar>();
            var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();

            for (var i = 0; i < dates.Count; i++)
            {
                var date = dates[i];
                schedules[date] = MarketSessionSchedule.RegularDay(date);
                var dailyTs = MidnightNewYorkUtc(date);

                decimal o, h, l, c;
                if (i <= 20)
                {
                    o = 99.5m; h = 101m; l = 99m; c = 100m;
                }
                else if (i == 21)
                {
                    // Entry day: surges from 100 open to 110 high (never touches initial stop ~98 or target ~140).
                    o = 100m; h = 110m; l = 99.8m; c = 109m;
                }
                else if (i == 22)
                {
                    // Next day: opens 108, dips to 103 (crosses stepped trailing stop ~106.5 while staying far above initial ~98!).
                    o = 108m; h = 108.5m; l = 103m; c = 104m;
                }
                else
                {
                    o = 104m; h = 105m; l = 103.5m; c = 104.5m;
                }

                dailyBars.Add(new OhlcvBar("TRL", dailyTs, "1d", o, h, l, c, 2_000_000m, "sip", "raw"));

                // Generate complete regular-session 5m bars for the active window (days 20..23).
                if (i >= 20)
                {
                    var openUtc = NewYorkTimeUtc(date, new TimeOnly(9, 30));
                    for (var slice = 0; slice < 78; slice++)
                    {
                        var ts = openUtc.AddMinutes(slice * 5);
                        decimal so = c, sh = c + 0.1m, sl = c - 0.1m, sc = c;
                        if (i == 21)
                        {
                            // Smooth intraday climb from 100 to 110 then 109.
                            so = slice == 0 ? 100m : 100m + Math.Min(10m, slice * 0.14m);
                            sc = slice == 77 ? 109m : Math.Min(110m, so + 0.14m);
                            sh = Math.Max(so, sc);
                            sl = Math.Min(so, sc);
                        }
                        else if (i == 22)
                        {
                            if (slice == 0)
                            {
                                so = 108m; sh = 108.5m; sl = 107.8m; sc = 108m;
                            }
                            else if (slice == 1)
                            {
                                // Triggers stepped trailing stop (~106.5), stays well above initial stop (~98).
                                so = 108m; sh = 108m; sl = 103m; sc = 104m;
                            }
                            else
                            {
                                so = 104m; sh = 104.5m; sl = 103.5m; sc = 104m;
                            }
                        }
                        else if (i == 23 && slice == 0)
                        {
                            so = 104m; sh = 104.5m; sl = 103.5m; sc = 104m;
                        }

                        fineBars.Add(new OhlcvBar("TRL", ts, "5m", so, sh, sl, sc, 100_000m, "sip", "raw"));
                    }
                }
            }

            // Fill weekends between dates into schedules as closed so RequiredSlices has full calendar coverage.
            for (var d = dates[0]; d <= dates[^1]; d = d.AddDays(1))
            {
                schedules.TryAdd(d, MarketSessionSchedule.Closed(d));
            }

            var strategy = CreateSimpleDailyLongStrategy("fine_trail", "Fine Stepped Trail") with
            {
                ExitRules = CreateSimpleDailyLongStrategy("fine_trail", "Fine Stepped Trail").ExitRules with
                {
                    StopAtrMultiple = 1.0m,
                    TargetRMultiple = 20m,
                    MaxHoldHours = 2400m,
                    EnableAtrTrailingStop = true,
                    TrailingStopAtrMultiple = 1.0m,
                    TrailingActivationR = 1.0m
                },
                Execution = new ExecutionRules("1d", 0m)
            };

            var evalStart = dailyBars[21].Timestamp;
            var terminalSource = dailyBars[23].Timestamp;
            var evalEnd = dailyBars[23].Timestamp.AddDays(1);
            var profile = StrategyAdmissionProfiles.DeterministicV1 with
            {
                ExecutionTimingPolicy = "completed-bar-precommitted-terminal-open-v4"
            };
            var runtimeStrategy = AuthorizeStrategy(strategy, StrategySelectionMode.Backtest, profile);

            var run = CreateDailyBacktestRunConfig(tempDir, ["TRL"], evalStart, evalEnd, earningsCalendarPath: null) with
            {
                Intervals = ["1d", "5m"],
                Validation = new ValidationConfig(
                    new OutOfSampleConfig(false, 20m),
                    new WalkForwardConfig(false, 30, 10),
                    new BenchmarkConfig(false, "SPY"),
                    new DataQualityConfig(false, 0, 0, 100m),
                    new BiasRiskConfig("static", null, "raw")),
                Engine = new EngineConfig(
                    "tpl", 1, 64, 15, 60, true,
                    PrecommittedLiquidationSourceUtc: terminalSource,
                    ExecutionReplayPolicyId: ExecutionReplayPolicy.DailyRthFiveMinuteV1)
            };

            var provider = new StaticScheduleMarketDataProvider(dailyBars.Concat(fineBars).ToArray(), schedules);
            var runner = CreateBacktestRunner(tempDir, provider);
            var resultPath = Path.Combine(tempDir, "results", "fine-stepped-trailing.json");
            var result = await runner.RunResolvedAsync(
                run,
                [runtimeStrategy],
                DateTimeOffset.UtcNow,
                resultPath,
                CancellationToken.None);

            Assert.True(result.EconomicResultsComplete);
            Assert.NotNull(result.UnifiedPortfolio);
            var trade = Assert.Single(result.UnifiedPortfolio!.CompletedTrades);
            Assert.Equal("trailing_stop", trade.ExitReason);
            Assert.True(trade.ExitPrice > trade.StopLossPrice, $"Expected stepped trailing exit price ({trade.ExitPrice}) > initial stop ({trade.StopLossPrice}).");
            Assert.Equal(dates[22], ExchangeSessionCalendar.SessionDate(trade.ExitTimestamp));

            // Full artifact integrity verification must pass cleanly on the published manifest.
            Assert.False(String.IsNullOrWhiteSpace(result.ArtifactManifestPath));
            var verifiedManifest = await BacktestArtifactIntegrity.VerifyManifestAsync(result.ArtifactManifestPath!);
            Assert.True(verifiedManifest.PublicationComplete);
            Assert.Equal(0, verifiedManifest.Coverage.ExecutionFailureCount);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_DailyRthSipPortfolioV1_StillRefusesEnableAtrTrailingStop()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var dates = GenerateWeekdays(new DateOnly(2026, 4, 1), 24);
            var dailyBars = dates.Select(d => new OhlcvBar("TRL", MidnightNewYorkUtc(d), "1d", 100m, 101m, 99m, 100m, 1_000_000m, "sip", "raw")).ToArray();
            var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var d = dates[0]; d <= dates[^1]; d = d.AddDays(1))
            {
                schedules[d] = dates.Contains(d) ? MarketSessionSchedule.RegularDay(d) : MarketSessionSchedule.Closed(d);
            }

            var strategy = CreateSimpleDailyLongStrategy("sip_trail_refuse", "SIP Trail Refuse") with
            {
                ExitRules = CreateSimpleDailyLongStrategy("sip_trail_refuse", "SIP Trail Refuse").ExitRules with
                {
                    EnableAtrTrailingStop = true
                }
            };
            var profile = StrategyAdmissionProfiles.DeterministicV1 with
            {
                ExecutionTimingPolicy = "completed-bar-precommitted-terminal-open-v4"
            };
            var runtimeStrategy = AuthorizeStrategy(strategy, StrategySelectionMode.Backtest, profile);
            var run = CreateDailyBacktestRunConfig(tempDir, ["TRL"], dailyBars[20].Timestamp, dailyBars[23].Timestamp.AddDays(1), null) with
            {
                Engine = new EngineConfig(
                    "tpl", 1, 64, 15, 60, true,
                    PrecommittedLiquidationSourceUtc: dailyBars[23].Timestamp,
                    ExecutionReplayPolicyId: ExecutionReplayPolicy.DailyRthSipPortfolioV1)
            };

            var reader = new SimpleYamlReader();
            var catalogPath = Path.Combine(tempDir, "strategy-catalog.json");
            File.WriteAllText(catalogPath, """{"schemaVersion":2,"admissionProfiles":[],"strategies":[]}""");
            var catalog = new StrategyArtifactCatalog(tempDir, catalogPath, reader);
            var dummyBinding = new EventPortfolioReplayBinding((_, _) =>
                Task.FromResult(new EventPortfolioReplayOutcome([], [], [], [], null, [])));
            var runner = new BacktestRunner(
                reader,
                catalog,
                marketDataProviderFactory: _ => new StaticScheduleMarketDataProvider(dailyBars, schedules),
                eventPortfolioReplay: dummyBinding);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunResolvedAsync(
                run,
                [runtimeStrategy],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "sip-refuse.json"),
                CancellationToken.None));

            Assert.Contains("Unsupported daily/five-minute execution-policy combination", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // Review Rigor Expansion — P1-1..P1-6, Distributed Locks & Ranking Parity
    // -------------------------------------------------------------------------

    [Fact]
    public async Task BacktestAndLive_AlignEarningsDecisionClock_SuppressPostCloseFirstSeen_AndBlockOvernightGapEntries()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // 1. Exact Backtest-vs-Live session-date and asOfUtc alignment on completed daily bar Tue 2026-05-05.
            var dailyStrategy = CreateSimpleDailyLongStrategy("align_earn", "Align Earnings") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("align_earn", "Align Earnings").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = 2
                }
            };
            var tueDate = new DateOnly(2026, 5, 5);
            var thuReportDate = new DateOnly(2026, 5, 7);
            var tueBarTimestamp = MidnightNewYorkUtc(tueDate);
            var schedules = new Dictionary<DateOnly, MarketSessionSchedule>
            {
                [new(2026, 5, 4)] = MarketSessionSchedule.RegularDay(new(2026, 5, 4)),
                [tueDate] = MarketSessionSchedule.RegularDay(tueDate),
                [new(2026, 5, 6)] = MarketSessionSchedule.RegularDay(new(2026, 5, 6)),
                [thuReportDate] = MarketSessionSchedule.RegularDay(thuReportDate)
            };

            // Backtest passes decisionTime = bar.Timestamp + 1d (Wed 00:00 NY); clock must cap at Tue 16:00 NY regular close.
            var btClock = EarningsProximityCalculator.ResolveEntryDecisionClock(
                dailyStrategy, tueBarTimestamp, tueBarTimestamp.AddDays(1), schedules, isLive: false);
            var liveAfterCloseClock = EarningsProximityCalculator.ResolveEntryDecisionClock(
                dailyStrategy, tueBarTimestamp, NewYorkTimeUtc(tueDate, new TimeOnly(16, 15)), schedules, isLive: true);
            var liveNextMorningClock = EarningsProximityCalculator.ResolveEntryDecisionClock(
                dailyStrategy, tueBarTimestamp, NewYorkTimeUtc(new DateOnly(2026, 5, 6), new TimeOnly(9, 30)), schedules, isLive: true);

            Assert.Equal(tueDate, btClock.DecisionDateExchange);
            Assert.Equal(NewYorkTimeUtc(tueDate, new TimeOnly(16, 0)), btClock.AsOfUtc);
            Assert.Equal(tueDate, liveAfterCloseClock.DecisionDateExchange);
            Assert.Equal(tueDate, liveNextMorningClock.DecisionDateExchange);

            var events = new[] { new EarningsScheduleEntry("AAPL", thuReportDate, EarningsReleaseWindow.BeforeMarketOpen, NewYorkTimeUtc(new DateOnly(2026, 4, 20), new TimeOnly(12, 0))) };
            var btProx = EarningsProximityCalculator.FindNearestKnownUpcoming(btClock.DecisionDateExchange, btClock.AsOfUtc, events, schedules);
            var liveEveningProx = EarningsProximityCalculator.FindNearestKnownUpcoming(liveAfterCloseClock.DecisionDateExchange, liveAfterCloseClock.AsOfUtc, events, schedules);
            var liveMorningProx = EarningsProximityCalculator.FindNearestKnownUpcoming(liveNextMorningClock.DecisionDateExchange, liveNextMorningClock.AsOfUtc, events, schedules);
            Assert.Equal(2, btProx!.TradingSessionsAway);
            Assert.Equal(btProx.TradingSessionsAway, liveEveningProx!.TradingSessionsAway);
            Assert.Equal(btProx.TradingSessionsAway, liveMorningProx!.TradingSessionsAway);

            // 2. Through BacktestRunner: FirstSeenAtUtc = bar D 17:00 NY (after D 16:00 close, before D+1 00:00 midnight)
            // MUST NOT be visible on bar D (no midnight look-ahead), so entry on D+1 open proceeds when discovered after close!
            var dailyBars = BuildTrendingDailyBars("AAPL", new DateOnly(2026, 4, 1), 28, startPrice: 100m, step: 0.5m);
            var fullSchedules = BuildDailySchedules(dailyBars);
            var signalBarDate = ExchangeSessionCalendar.SessionDate(dailyBars[20].Timestamp);
            var reportDate = ExchangeSessionCalendar.SessionDate(dailyBars[22].Timestamp); // 2 trading sessions after bar[20]
            var evalStart = dailyBars[21].Timestamp; // dailyBars[20] becomes available at dailyBars[21].Timestamp
            var evalEnd = dailyBars[22].Timestamp.AddDays(1);

            var postClosePath = Path.Combine(tempDir, "post-close-firstseen.json");
            File.WriteAllText(postClosePath, JsonSerializer.Serialize(new[]
            {
                new
                {
                    Ticker = "AAPL",
                    ReportDateExchange = reportDate.ToString("yyyy-MM-dd"),
                    ReleaseWindow = "BeforeMarketOpen",
                    // Discovered 1 hour AFTER bar[20] regular close (17:00 NY), still 7 hours BEFORE midnight D+1!
                    FirstSeenAtUtc = NewYorkTimeUtc(signalBarDate, new TimeOnly(17, 0)).ToString("O")
                }
            }));

            var excludeOnlyStrategy = CreateSimpleDailyLongStrategy("bt_firstseen", "Backtest FirstSeen") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("bt_firstseen", "Backtest FirstSeen").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = 3
                }
            };
            var provider = new StaticScheduleMarketDataProvider(dailyBars, fullSchedules);
            var runner = CreateBacktestRunner(tempDir, provider);
            var postCloseResult = await runner.RunAsync(
                CreateDailyBacktestRunConfig(tempDir, ["AAPL"], evalStart, evalEnd, postClosePath),
                [excludeOnlyStrategy],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "post-close.json"),
                CancellationToken.None);

            // Bar[20] signal was NOT blocked by the 17:00 NY post-close row -> order admitted at bar[21] open!
            Assert.NotNull(postCloseResult.PortfolioState);
            Assert.Contains(
                postCloseResult.PortfolioState!.AdmittedOrders,
                o => ExchangeSessionCalendar.SessionDate(o.EntryTimestampUtc) == ExchangeSessionCalendar.SessionDate(dailyBars[21].Timestamp));

            // 3. P1-2: ExitBeforeEarningsClose == true with ExcludeDaysBeforeEarnings == null MUST block unavoidable
            // overnight gap entries (D-2 close before D BMO -> D-1 open entry would be trapped across D BMO!).
            var evaluator = new BasicStrategyEvaluator();
            var exitBeforeCloseOnly = CreateSimpleDailyLongStrategy("bt_exit_blocks_entry", "Exit Blocks Entry") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("bt_exit_blocks_entry", "Exit Blocks Entry").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = null
                },
                ExitRules = CreateSimpleDailyLongStrategy("bt_exit_blocks_entry", "Exit Blocks Entry").ExitRules with
                {
                    ExitBeforeEarningsClose = true,
                    TargetRMultiple = 20m,
                    MaxHoldHours = 2400m
                }
            };
            var bmoTwoAwaySignal = CreateBaseSignal("AAPL", 100m, rsi14: 55m) with
            {
                UpcomingEarningsDaysAway = 2,
                UpcomingEarningsReportDate = reportDate,
                UpcomingEarningsReleaseWindow = EarningsReleaseWindow.BeforeMarketOpen
            };
            var bmoBlockReason = evaluator.GetLongEntryRejection(exitBeforeCloseOnly, bmoTwoAwaySignal, 1.5m);
            Assert.NotNull(bmoBlockReason);
            Assert.StartsWith("upcoming_earnings_blackout", bmoBlockReason, StringComparison.Ordinal);
            Assert.Contains("ExitBeforeEarningsCloseWithin: 2", bmoBlockReason, StringComparison.Ordinal);

            var amcOneAwaySignal = bmoTwoAwaySignal with
            {
                UpcomingEarningsDaysAway = 1,
                UpcomingEarningsReleaseWindow = EarningsReleaseWindow.AfterMarketClose
            };
            Assert.StartsWith("upcoming_earnings_blackout", evaluator.GetLongEntryRejection(exitBeforeCloseOnly, amcOneAwaySignal, 1.5m), StringComparison.Ordinal);
            Assert.Null(evaluator.GetLongEntryRejection(exitBeforeCloseOnly, amcOneAwaySignal with { UpcomingEarningsDaysAway = 2 }, 1.5m));

            // Through BacktestRunner: when known before bar[20] close, NO trade can enter on bar[21] (D-1) into bar[22] BMO!
            var knownBeforeClosePath = Path.Combine(tempDir, "known-before-close.json");
            File.WriteAllText(knownBeforeClosePath, JsonSerializer.Serialize(new[]
            {
                new
                {
                    Ticker = "AAPL",
                    ReportDateExchange = reportDate.ToString("yyyy-MM-dd"),
                    ReleaseWindow = "BeforeMarketOpen",
                    FirstSeenAtUtc = dailyBars[0].Timestamp.ToString("O")
                }
            }));
            var blockedGapResult = await runner.RunAsync(
                CreateDailyBacktestRunConfig(tempDir, ["AAPL"], evalStart, evalEnd, knownBeforeClosePath),
                [exitBeforeCloseOnly],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "exit-blocks-entry.json"),
                CancellationToken.None);

            Assert.Empty(blockedGapResult.CompletedTrades);
            Assert.NotNull(blockedGapResult.EarningsScheduleDiagnostics);
            Assert.True(blockedGapResult.EarningsScheduleDiagnostics!.EntriesBlockedByEarnings > 0);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task LiveRunner_AwaitsExchangeCalendar_AndFiresPreEarningsExitBeforeHolidayWeekend_EvenInExitOnlyMode()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Thu 2026-07-02 15:00 NY (19:00Z); Fri 2026-07-03 is a market holiday (Closed); Mon 2026-07-06 is BMO earnings!
            // Without holiday calendar, weekday count Thu -> Mon is 2 (does NOT exit immediately);
            // WITH authoritative holiday calendar, trading-session distance is 1 -> MUST fire pre_earnings_exit!
            var holidayDate = new DateOnly(2026, 7, 3);
            var reportDate = new DateOnly(2026, 7, 6);
            var nowUtc = NewYorkTimeUtc(new DateOnly(2026, 7, 2), new TimeOnly(15, 0));

            var bars = BuildTrendingDailyBars("NVDA", new DateOnly(2026, 5, 20), 30, startPrice: 100m, step: 0.5m)
                .Where(b => ExchangeSessionCalendar.SessionDate(b.Timestamp) <= new DateOnly(2026, 7, 1))
                .ToList();
            var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var d = new DateOnly(2026, 5, 1); d <= new DateOnly(2026, 8, 10); d = d.AddDays(1))
            {
                schedules[d] = d == holidayDate || d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? MarketSessionSchedule.Closed(d)
                    : MarketSessionSchedule.RegularDay(d);
            }

            var strategy = CreateSimpleDailyLongStrategy("live_holiday_exit", "Live Holiday Pre-Earnings Exit") with
            {
                ExitRules = CreateSimpleDailyLongStrategy("live_holiday_exit", "Live Holiday Pre-Earnings Exit").ExitRules with
                {
                    ExitBeforeEarningsClose = true,
                    MaxHoldHours = 2400m
                },
                // Non-continuous equity session requiring authoritative exchange calendar.
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: false)
            };

            var runId = Guid.NewGuid();
            var entryClientOrderId = "tf-holiday-entry-1";
            var entryTime = bars[15].Timestamp;

            var calendarLoaded = false;
            var provider = new CallbackScheduleMarketDataProvider(bars, schedules, () => calendarLoaded = true);
            var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
            broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<ActiveBrokerOrder>());
            broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new BrokerPosition("NVDA", "long", 25m, 108m, 114m, 150m)]);

            var ledger = new Mock<IPositionLedgerRepository>(MockBehavior.Strict);
            ledger.Setup(x => x.ListCurrentForRunAsync(runId, It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new RunOwnedPositionLedgerSnapshot(
                        new PositionLedgerSnapshot(
                            "acct-1", "NVDA", 25m, strategy.StrategyId, entryTime, entryTime,
                            99L, 99L, entryClientOrderId, entryClientOrderId, 108m, "buy"),
                        runId)
                ]);

            var intents = new Mock<IOrderIntentRepository>(MockBehavior.Strict);
            intents.Setup(x => x.GetByClientOrderIdAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderIntentRecord
                {
                    IntentId = Guid.NewGuid(),
                    ClientOrderId = entryClientOrderId,
                    RunId = runId,
                    AccountId = "acct-1",
                    StrategyId = strategy.StrategyId,
                    Symbol = "NVDA",
                    Side = "buy",
                    Kind = OrderIntentKind.StrategyEntry,
                    LimitPrice = 108m,
                    StopPrice = 95m,
                    CreatedAtUtc = entryTime,
                    RequestJson = "{\"takeProfitPrice\":250}"
                });

            var orderEvents = new Mock<IOrderEventRepository>(MockBehavior.Strict);
            orderEvents.Setup(x => x.GetCurrentAsync(entryClientOrderId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new OrderStateSnapshot(
                    runId, entryClientOrderId, "broker-entry-holiday", OrderState.Filled, entryTime, entryTime, 25m, 108m, 1));

            PositionExitSubmission? capturedExit = null;
            var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
            submissions.Setup(x => x.SubmitPositionExitAsync(
                    It.IsAny<PositionExitSubmission>(), broker.Object, It.IsAny<CancellationToken>()))
                .Callback<PositionExitSubmission, IBrokerClient, CancellationToken>((sub, _, _) => capturedExit = sub)
                .ReturnsAsync(new OrderSubmissionResult("broker-exit-hol", "cl-exit-hol", Guid.NewGuid(), nowUtc, true));

            var earningsLookup = FileEarningsScheduleLookup.FromEntries(
            [
                new EarningsScheduleEntry("NVDA", reportDate, EarningsReleaseWindow.BeforeMarketOpen, nowUtc.AddDays(-10))
            ]);

            var runner = new LiveRunner(
                provider,
                catalystProvider: null,
                brokerClient: broker.Object,
                lockService: null,
                orderIntents: intents.Object,
                orderEvents: orderEvents.Object,
                positionLedger: ledger.Object,
                auditRepo: null,
                logger: Mock.Of<ILogger<LiveRunner>>(),
                orderSubmissionService: submissions.Object,
                executionRunContext: new ExecutionRunContext(runId, "cfg", "v1", "paper", nowUtc, Guid.NewGuid(), Guid.NewGuid()),
                candidateRepository: new SimpleInMemoryCandidateRepository(),
                timeProvider: new FixedTimeProvider(nowUtc),
                iterationInterval: TimeSpan.FromMilliseconds(50),
                exitOnly: true,
                earningsScheduleLookup: earningsLookup);

            var runtimeStrategy = AuthorizeStrategy(strategy, StrategySelectionMode.RunPaperExperiment);
            var run = CreateLiveRunConfig(tempDir, ["NVDA"], new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true));
            await RunOneLiveIterationAsync(runner, run, [runtimeStrategy]);

            Assert.True(calendarLoaded, "Expected LiveRunner to explicitly await the authoritative exchange calendar before exit checks.");
            Assert.NotNull(capturedExit);
            Assert.Equal("NVDA", capturedExit!.Symbol);
            Assert.Equal(TechnicalExecutionEngine.PreEarningsExitReason, capturedExit.Reason);
            Assert.Equal(25m, capturedExit.Quantity);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task BacktestRunner_RejectsEarningsRules_InDecisionHourAndIntradayOrbReplay()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var dailyBars = BuildTrendingDailyBars("AAPL", new DateOnly(2026, 4, 1), 25, startPrice: 100m, step: 0.5m);
            var schedules = BuildDailySchedules(dailyBars);
            var provider = new StaticScheduleMarketDataProvider(dailyBars, schedules);
            var runner = CreateBacktestRunner(tempDir, provider);

            // 1. Decision-hour timing (completed-bar-decision-hour-v1) must reject earnings rules explicitly.
            var decisionHourStrategy = CreateSimpleDailyLongStrategy("dh_earn", "Decision Hour Earnings") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("dh_earn", "Decision Hour Earnings").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = 2
                }
            };
            var decisionHourProfile = StrategyAdmissionProfiles.DeterministicV1 with
            {
                ExecutionTimingPolicy = ExecutionRules.DecisionHourAsTradedTimingPolicy
            };
            var decisionHourRuntime = AuthorizeStrategy(decisionHourStrategy, StrategySelectionMode.Backtest, decisionHourProfile);
            var dhRun = CreateDailyBacktestRunConfig(tempDir, ["AAPL"], dailyBars[18].Timestamp, dailyBars[^1].Timestamp.AddDays(1), null);
            var dhEx = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunResolvedAsync(
                dhRun,
                [decisionHourRuntime],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "dh-reject.json"),
                CancellationToken.None));
            Assert.Contains("exclude_days_before_earnings", dhEx.Message, StringComparison.OrdinalIgnoreCase);

            // 2. Intraday ORB replay must reject earnings rules explicitly.
            var orbStrategy = CreateSimpleDailyLongStrategy("orb_earn", "ORB Earnings") with
            {
                Timeframe = "5m",
                Execution = new ExecutionRules("5m", 0m),
                EntryRules = CreateSimpleDailyLongStrategy("orb_earn", "ORB Earnings").EntryRules with
                {
                    OpeningRangeBreakout = new OpeningRangeBreakoutRules(
                        OpeningRangeBreakoutRules.CompletedBreakoutPolicyId,
                        MaxFilledParentTradesPerSession: 1)
                },
                ExitRules = CreateSimpleDailyLongStrategy("orb_earn", "ORB Earnings").ExitRules with
                {
                    ExitBeforeEarningsClose = true
                }
            };
            var orbRun = CreateDailyBacktestRunConfig(tempDir, ["AAPL"], dailyBars[18].Timestamp, dailyBars[^1].Timestamp.AddDays(1), null) with
            {
                Intervals = ["5m"],
                Engine = new EngineConfig(
                    "tpl", 1, 64, 5, 60, true,
                    ExecutionReplayPolicyId: ExecutionReplayPolicy.IntradayRthFiveMinuteNextBarMarketV1)
            };
            var orbEx = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(
                orbRun,
                [orbStrategy],
                DateTimeOffset.UtcNow,
                Path.Combine(tempDir, "results", "orb-reject.json"),
                CancellationToken.None));
            Assert.Contains("exit_before_earnings_close", orbEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task LiveRunner_PrefetchesEarningsOncePerPoll_AndSqliteRepositoryFiltersTickersInSql()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // 1. LiveRunner with RepositoryEarningsScheduleLookup over 3 tickers performs exactly 1 async GetCalendarAsync call!
            var callCount = 0;
            IReadOnlyCollection<string>? capturedTickers = null;
            CancellationToken capturedToken = default;
            var repo = new Mock<IEarningsRepository>(MockBehavior.Strict);
            repo.Setup(x => x.GetCalendarAsync(
                    It.IsAny<DateOnly>(),
                    It.IsAny<DateOnly>(),
                    It.IsAny<IReadOnlyCollection<string>?>(),
                    It.IsAny<CancellationToken>()))
                .Callback<DateOnly, DateOnly, IReadOnlyCollection<string>?, CancellationToken>((_, _, tickers, token) =>
                {
                    Interlocked.Increment(ref callCount);
                    capturedTickers = tickers;
                    capturedToken = token;
                })
                .ReturnsAsync(Array.Empty<EarningsCalendarEvent>());

            var strategy = CreateSimpleDailyLongStrategy("live_prefetch", "Live Prefetch") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("live_prefetch", "Live Prefetch").EntryRules with
                {
                    ExcludeDaysBeforeEarnings = 2
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            var lookup = new RepositoryEarningsScheduleLookup(repo.Object);
            var (_, submitted) = await RunSingleLivePollAsync(
                tempDir,
                ["AAA", "BBB", "CCC"],
                strategy,
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
                earningsScheduleLookup: lookup,
                workerCount: 3);

            Assert.Equal(3, submitted);
            Assert.Equal(1, callCount);
            Assert.NotNull(capturedTickers);
            Assert.Equal(3, capturedTickers!.Count);
            Assert.True(capturedToken.CanBeCanceled, "Expected real cancellable poll token to flow into async prefetch.");

            // Prefetch exception must fail closed cleanly with earnings_schedule_unavailable.
            var failingRepo = new Mock<IEarningsRepository>(MockBehavior.Strict);
            failingRepo.Setup(x => x.GetCalendarAsync(
                    It.IsAny<DateOnly>(),
                    It.IsAny<DateOnly>(),
                    It.IsAny<IReadOnlyCollection<string>?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("sqlite busy"));
            var (failAudits, failSubmitted) = await RunSingleLivePollAsync(
                tempDir,
                ["AAA", "BBB"],
                strategy,
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
                earningsScheduleLookup: new RepositoryEarningsScheduleLookup(failingRepo.Object),
                workerCount: 2);
            Assert.Equal(0, failSubmitted);
            Assert.Equal(2, failAudits.Count(a => a.Decision == "Rejected" && a.RejectionReason == "earnings_schedule_unavailable"));

            // 2. SqliteEarningsRepository.GetCalendarAsync pushes ticker filtering into SQL IN(...) cleanly.
            await using var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var dbOptions = new DbContextOptionsBuilder<TradingFlowDbContext>().UseSqlite(connection).Options;
            await using (var db = new TradingFlowDbContext(dbOptions))
            {
                await db.Database.EnsureCreatedAsync();
            }

            var sqliteRepo = new SqliteEarningsRepository(new InlineDbContextFactory(dbOptions));
            var baseSeen = new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero);
            var reportDate = new DateOnly(2026, 5, 10);
            await sqliteRepo.ReplaceProviderWindowAsync(
                "finviz",
                reportDate,
                reportDate,
                [
                    new EarningsCalendarEvent { Id = "id-aapl", Provider = "finviz", Ticker = "AAPL", ReportDateExchange = reportDate, ScheduledAtUtc = baseSeen.AddDays(30), ReleaseWindow = EarningsReleaseWindow.BeforeMarketOpen, FirstSeenAtUtc = baseSeen, LastSeenAtUtc = baseSeen, ProviderReceivedAtUtc = baseSeen },
                    new EarningsCalendarEvent { Id = "id-msft", Provider = "finviz", Ticker = "MSFT", ReportDateExchange = reportDate, ScheduledAtUtc = baseSeen.AddDays(30), ReleaseWindow = EarningsReleaseWindow.AfterMarketClose, FirstSeenAtUtc = baseSeen, LastSeenAtUtc = baseSeen, ProviderReceivedAtUtc = baseSeen },
                    new EarningsCalendarEvent { Id = "id-nvda", Provider = "finviz", Ticker = "NVDA", ReportDateExchange = reportDate, ScheduledAtUtc = baseSeen.AddDays(30), ReleaseWindow = EarningsReleaseWindow.BeforeMarketOpen, FirstSeenAtUtc = baseSeen, LastSeenAtUtc = baseSeen, ProviderReceivedAtUtc = baseSeen }
                ],
                CancellationToken.None);

            var filtered = await sqliteRepo.GetCalendarAsync(reportDate, reportDate, ["aapl", "nvda"], CancellationToken.None);
            Assert.Equal(["AAPL", "NVDA"], filtered.Select(e => e.Ticker).OrderBy(t => t, StringComparer.Ordinal).ToArray());
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task LiveRunner_DistributedLocks_RetainsAcrossPhases_DeduplicatesMultiStrategyRelease_EnforcesIntraPollCap_AndReleasesOnFailure()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // Case 1: Two strategies BOTH qualify on "AAA" in the same poll with MaxOpenTradesPerTicker = 1.
            // Lock must remain held through Phase 2, ONLY 1 entry submits (second skipped by intra-poll cap),
            // and ReleaseLockAsync("AAA") is called EXACTLY ONCE after Phase 2!
            var strategyLow = CreateSimpleDailyLongStrategy("strat_low", "Strat Low") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("strat_low", "Strat Low").EntryRules with
                {
                    PortfolioRankMode = PortfolioCandidateRanker.None
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };
            var strategyHigh = CreateSimpleDailyLongStrategy("strat_high", "Strat High") with
            {
                EntryRules = CreateSimpleDailyLongStrategy("strat_high", "Strat High").EntryRules with
                {
                    PortfolioRankMode = PortfolioCandidateRanker.Rsi14Descending
                },
                Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
            };

            var acquired = new List<string>();
            var released = new List<string>();
            var lockHeldDuringSubmission = false;
            var lockService = new Mock<ITickerLockService>(MockBehavior.Strict);
            lockService.Setup(x => x.TryAcquireLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, TimeSpan, CancellationToken>((ticker, _, _, _) => { lock (acquired) acquired.Add(ticker); })
                .ReturnsAsync(true);
            lockService.Setup(x => x.ReleaseLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, CancellationToken>((ticker, _, _) => { lock (released) released.Add(ticker); })
                .Returns(Task.CompletedTask);

            var submittedStrategies = new List<string>();
            var (audits, submittedCount) = await RunSingleLivePollMultiStrategyAsync(
                tempDir,
                ["AAA"],
                [strategyLow, strategyHigh],
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, MaxOpenTradesPerTicker: 1, PreventOverlappingTickerPositions: true),
                lockService: lockService.Object,
                onSubmitted: sub =>
                {
                    lock (released)
                    {
                        lockHeldDuringSubmission = !released.Contains(sub.Order.Ticker);
                    }
                    lock (submittedStrategies) submittedStrategies.Add(sub.StrategyId);
                });

            Assert.Equal(["AAA"], acquired);
            Assert.True(lockHeldDuringSubmission, "Expected ticker distributed lock to remain held during Phase 2 submission.");
            Assert.Equal(["AAA"], released);
            Assert.Equal(1, submittedCount);
            Assert.Equal(["strat_high"], submittedStrategies);
            Assert.Contains(audits, a =>
                a.StrategyName == "Strat Low" &&
                a.RejectionReason?.StartsWith("max_open_trades_per_ticker_reached", StringComparison.Ordinal) == true);

            // Case 2: Phase 2 throws an unexpected exception (e.g. account snapshot fails) -> retained locks MUST still release!
            var failReleased = new List<string>();
            var failLock = new Mock<ITickerLockService>(MockBehavior.Strict);
            failLock.Setup(x => x.TryAcquireLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            failLock.Setup(x => x.ReleaseLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, CancellationToken>((ticker, _, _) => { lock (failReleased) failReleased.Add(ticker); })
                .Returns(Task.CompletedTask);

            await RunSingleLivePollMultiStrategyAsync(
                tempDir,
                ["AAA", "BBB"],
                [strategyHigh],
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
                lockService: failLock.Object,
                throwInPhase2AccountLookup: true);

            Assert.Equal(["AAA", "BBB"], failReleased.OrderBy(t => t, StringComparer.Ordinal).ToArray());

            // Case 3: Phase 2 submission cancels via OperationCanceledException -> retained locks MUST still release!
            var cancelReleased = new List<string>();
            var cancelLock = new Mock<ITickerLockService>(MockBehavior.Strict);
            cancelLock.Setup(x => x.TryAcquireLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            cancelLock.Setup(x => x.ReleaseLockAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, string, CancellationToken>((ticker, _, _) => { lock (cancelReleased) cancelReleased.Add(ticker); })
                .Returns(Task.CompletedTask);

            await RunSingleLivePollMultiStrategyAsync(
                tempDir,
                ["AAA"],
                [strategyHigh],
                new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
                lockService: cancelLock.Object,
                cancelDuringSubmission: true);

            Assert.Equal(["AAA"], cancelReleased);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task StrategySubscriptionPlan_And_BacktestLiveParity_ComputeRequiredIndicators_AndRankIdentically()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            // 1. Verify StrategySubscriptionPlan computes required indicators for every PortfolioRankMode even with default 0..100 gates.
            var baseDaily = CreateSimpleDailyLongStrategy("plan_rank", "Plan Rank");
            var rsi14DescFlags = StrategySubscriptionPlan.ResolveFeatureSet(WithRankMode(baseDaily, PortfolioCandidateRanker.Rsi14Descending)).Flags;
            var rsi14AscFlags = StrategySubscriptionPlan.ResolveFeatureSet(WithRankMode(baseDaily, PortfolioCandidateRanker.Rsi14Ascending)).Flags;
            var rsi2AscFlags = StrategySubscriptionPlan.ResolveFeatureSet(WithRankMode(baseDaily, PortfolioCandidateRanker.Rsi2Ascending)).Flags;
            var rsi2DescFlags = StrategySubscriptionPlan.ResolveFeatureSet(WithRankMode(baseDaily, PortfolioCandidateRanker.Rsi2Descending)).Flags;
            Assert.True(rsi14DescFlags.HasFlag(IndicatorFeatureFlags.Rsi14));
            Assert.True(rsi14AscFlags.HasFlag(IndicatorFeatureFlags.Rsi14));
            Assert.True(rsi2AscFlags.HasFlag(IndicatorFeatureFlags.Rsi2));
            Assert.True(rsi2DescFlags.HasFlag(IndicatorFeatureFlags.Rsi2));

            var intradayRvolStrategy = baseDaily with
            {
                Timeframe = "15m",
                Execution = new ExecutionRules("15m", 0m),
                EntryRules = baseDaily.EntryRules with { PortfolioRankMode = PortfolioCandidateRanker.RelativeVolumeDescending }
            };
            Assert.True(StrategySubscriptionPlan.ResolveFeatureSet(intradayRvolStrategy).Flags.HasFlag(IndicatorFeatureFlags.FiveMinuteRvol));
            Assert.True(StrategySubscriptionPlan.ResolveFeatureFlagsForTimeframe(intradayRvolStrategy, "15m").HasFlag(IndicatorFeatureFlags.FiveMinuteRvol));

            var high52wFeatures = StrategySubscriptionPlan.ResolveFeatureSet(WithRankMode(baseDaily, PortfolioCandidateRanker.CloseVs52WeekHighDescending));
            Assert.True(high52wFeatures.RequiredLookbackBars >= 252);

            // 2. Backtest-vs-Live ranking parity across rsi14_descending (default 0..100 RSI bounds),
            // relative_volume_descending, and close_vs_52w_high_descending!
            // Build 262 daily sessions: bars[0..258] = completed history through signal bar (259 bars),
            // bar[259] = next-open entry fill bar, bar[260] = barsHeld=1 MaxHoldBars trigger bar, bar[261] = next-open exit fill bar.
            var count = 262;
            var signalIndex = 258;
            var entryIndex = 259;
            var exitIndex = 261;
            var startDate = new DateOnly(2025, 3, 3);
            var dates = GenerateWeekdays(startDate, count);
            var schedules = new Dictionary<DateOnly, MarketSessionSchedule>();
            for (var d = dates[0]; d <= dates[^1]; d = d.AddDays(1))
            {
                schedules[d] = dates.Contains(d) ? MarketSessionSchedule.RegularDay(d) : MarketSessionSchedule.Closed(d);
            }

            // AAA: oscillating -> lowest RSI14, normal RVOL (~1x), far below 52w high (earlier peak at 180, ends ~110)
            // MMM: moderate trend -> medium RSI14, HUGE final-bar volume spike (RVOL ~ 6x!), moderate 52w high distance
            // ZZZ: pure monotonic uptrend -> highest RSI14 (~100), normal RVOL (~1x), right AT 52w high (~0%)
            var aaaBars = new List<OhlcvBar>(count);
            var mmmBars = new List<OhlcvBar>(count);
            var zzzBars = new List<OhlcvBar>(count);
            decimal aaaPrice = 100m, mmmPrice = 100m, zzzPrice = 100m;
            for (var i = 0; i < count; i++)
            {
                var ts = MidnightNewYorkUtc(dates[i]);
                // AAA: early spike to 180 around bar 50, then mild oscillation near 110.
                aaaPrice = i < 50 ? 100m + (i * 1.6m) : (i == 50 ? 110m : aaaPrice + (i % 2 == 0 ? 0.5m : -0.4m));
                aaaBars.Add(new OhlcvBar("AAA", ts, "1d", aaaPrice - 0.3m, aaaPrice + 0.8m, aaaPrice - 0.8m, aaaPrice, 1_000_000m, "sip", "all", CoverageVerifiedThroughUtc: ts.AddDays(1)));

                // MMM: early spike to 140 around bar 50, then steady climb, with massive 6x volume spike on signal bar.
                mmmPrice = i < 50 ? 100m + (i * 0.8m) : (i == 50 ? 115m : mmmPrice + (i % 2 == 0 ? 0.8m : -0.2m));
                var mmmVol = i >= signalIndex ? 6_000_000m : 1_000_000m;
                mmmBars.Add(new OhlcvBar("MMM", ts, "1d", mmmPrice - 0.3m, mmmPrice + 0.8m, mmmPrice - 0.8m, mmmPrice, mmmVol, "sip", "all", CoverageVerifiedThroughUtc: ts.AddDays(1)));

                // ZZZ: monotonic rally -> highest RSI14 and right at 52w high (0% below high).
                zzzPrice = 100m + (i * 0.4m);
                zzzBars.Add(new OhlcvBar("ZZZ", ts, "1d", zzzPrice - 0.2m, zzzPrice + 0.4m, zzzPrice - 0.4m, zzzPrice, 1_000_000m, "sip", "all", CoverageVerifiedThroughUtc: ts.AddDays(1)));
            }

            var allBars = aaaBars.Concat(mmmBars).Concat(zzzBars).ToArray();
            var liveBarsMap = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                // Live sees completed history through dates[signalIndex] (the exact same signal bar Backtest evaluates!).
                ["AAA"] = aaaBars.Take(signalIndex + 1).ToArray(),
                ["MMM"] = mmmBars.Take(signalIndex + 1).ToArray(),
                ["ZZZ"] = zzzBars.Take(signalIndex + 1).ToArray()
            };

            var signalEvalStart = aaaBars[entryIndex].Timestamp; // bar[signalIndex] completes here and fills at bar[entryIndex] open
            var signalEvalEnd = aaaBars[exitIndex].Timestamp.AddDays(1); // bar[exitIndex] open closes MaxHoldBars=1
            var btProvider = new StaticScheduleMarketDataProvider(allBars, schedules);
            var btRunner = CreateBacktestRunner(tempDir, btProvider);

            var testCases = new[]
            {
                (Mode: PortfolioCandidateRanker.Rsi14Descending, ExpectedWinner: "ZZZ"),
                (Mode: PortfolioCandidateRanker.RelativeVolumeDescending, ExpectedWinner: "MMM"),
                (Mode: PortfolioCandidateRanker.CloseVs52WeekHighDescending, ExpectedWinner: "ZZZ")
            };

            foreach (var (mode, expectedWinner) in testCases)
            {
                var parityStrategy = CreateSimpleDailyLongStrategy($"parity_{mode}", $"Parity {mode}") with
                {
                    EntryRules = CreateSimpleDailyLongStrategy($"parity_{mode}", $"Parity {mode}").EntryRules with
                    {
                        MinEntryRsi = 0m,
                        MaxEntryRsi = 100m,
                        PortfolioRankMode = mode
                    },
                    ExitRules = CreateSimpleDailyLongStrategy($"parity_{mode}", $"Parity {mode}").ExitRules with
                    {
                        MaxHoldBars = 1
                    },
                    Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: false)
                };

                // Backtest with MaxConcurrentPositions = 1 admits ONLY the top-ranked ticker on signal bar[signalIndex]!
                var btRun = CreateDailyBacktestRunConfig(tempDir, ["AAA", "MMM", "ZZZ"], signalEvalStart, signalEvalEnd, null) with
                {
                    TimeWindow = new TimeWindowConfig("fixed", 260, signalEvalStart, signalEvalEnd, WarmupLookbackDays: 420),
                    Engine = new EngineConfig("tpl", 1, 64, 252, 60, true),
                    Portfolio = new PortfolioConfig(100_000m, 2m, 25m, MaxConcurrentPositions: 1, 0m, 0m, 1, true)
                };
                var btResult = await btRunner.RunAsync(
                    btRun,
                    [parityStrategy],
                    DateTimeOffset.UtcNow,
                    Path.Combine(tempDir, "results", $"parity-{mode}.json"),
                    CancellationToken.None);
                Assert.NotEmpty(btResult.CompletedTrades);
                var btFirstAdmitted = btResult.CompletedTrades.OrderBy(t => t.EntryTimestamp).First();
                Assert.Equal(expectedWinner, btFirstAdmitted.Ticker);

                // Live with MaxNewEntriesPerSession = 1 on the exact same completed signal bar admits the EXACT SAME ticker!
                var liveParityStrategy = parityStrategy with
                {
                    Session = new SessionRules("America/New_York", 0, 0, 0, IsContinuousMarket: true)
                };
                var liveSubmitted = new List<string>();
                var (_, liveCount) = await RunSingleLivePollAsync(
                    tempDir,
                    ["AAA", "MMM", "ZZZ"],
                    liveParityStrategy,
                    new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true, MaxNewEntriesPerSession: 1),
                    customBarsByTicker: liveBarsMap,
                    workerCount: 3,
                    onSubmitted: sub => { lock (liveSubmitted) liveSubmitted.Add(sub.Order.Ticker); },
                    warmupLookbackDays: 420,
                    indicatorWarmupBars: 252,
                    schedules: schedules);
                Assert.Equal(1, liveCount);
                Assert.Equal(expectedWinner, Assert.Single(liveSubmitted));
                Assert.Equal(btFirstAdmitted.Ticker, liveSubmitted[0]);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static StrategyDefinition WithRankMode(StrategyDefinition strategy, string mode) =>
        strategy with { EntryRules = strategy.EntryRules with { PortfolioRankMode = mode } };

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
                RecentHighLookbackBars: 20,
                VolatilityContractionLookbackBars: 10,
                VolumeConfirmationMode: "none"),
            Confluence: new ConfluenceRules(false, "1d", 20, "none"),
            ExitRules: new ExitRules(
                StopAtrMultiple: 2m,
                TargetRMultiple: 4m,
                MaxHoldHours: 720m,
                EnableAtrTrailingStop: false,
                TrailingStopAtrMultiple: 2m,
                TrailingActivationR: 1m,
                ExitOnCloseBelowEma20: false,
                ExitOnCloseBelowVwap: false,
                ExitOnMacdHistogramNegative: false,
                MinHoldBarsBeforeTechnicalExit: 1),
            Execution: new ExecutionRules("1d", 0m, new ExecutionConfirmationRules(false, 6, "none", "none", "none", null, null)),
            Session: new SessionRules("America/New_York", 0, 0, 0));

    private static StrategyDefinition CreateSimpleDailyShortStrategy(string id, string name) =>
        CreateSimpleDailyLongStrategy(id, name) with
        {
            Direction = "short",
            EntryRules = CreateSimpleDailyLongStrategy(id, name).EntryRules with
            {
                EnableShort = true,
                ShortSetupType = "momentum"
            }
        };

    private static TradeSignal CreateBaseSignal(string ticker, decimal price, decimal rsi14) =>
        new(
            Ticker: ticker,
            Timestamp: new DateTimeOffset(2026, 5, 5, 4, 0, 0, TimeSpan.Zero),
            Timeframe: "1d",
            CurrentPrice: price,
            CurrentVolume: 2_000_000m,
            CurrentRsi: rsi14,
            CurrentAtr: 2m,
            IsAboveVwap: true,
            IsVwapPullback: false,
            IsVwapReclaim: false,
            IsVwapRejection: false,
            IsEma20Pullback: false,
            IsRecentHighBreakout: true,
            IsRecentLowBreakdown: true,
            IsVolatilityContraction: false,
            IsPriceAboveEma20: true,
            IsPriceAboveEma50: true,
            IsEma20AboveEma50: true,
            VwapExtensionAtr: 0.5m,
            IsAboveBollingerMiddle: true,
            IsMacdHistogramPositive: true,
            IsMacdNotBearish: true);

    private static AuthorizedRuntimeStrategy AuthorizeStrategy(
        StrategyDefinition strategy,
        StrategySelectionMode selectionMode,
        StrategyAdmissionProfile? profile = null)
    {
        var effectiveProfile = profile ?? StrategyAdmissionProfiles.DeterministicV1;
        var hash = EvidenceCanonicalJson.ComputeSha256(
            new CanonicalStrategyDocument(strategy.StrategyId, "1.0.0", strategy, effectiveProfile));
        return new AuthorizedRuntimeStrategy(
            new StrategyArtifactIdentity(strategy.StrategyId, "1.0.0", hash),
            selectionMode,
            strategy,
            effectiveProfile);
    }

    private static BacktestRunner CreateBacktestRunner(string tempDir, IMarketDataProvider provider)
    {
        var reader = new SimpleYamlReader();
        var catalogPath = Path.Combine(tempDir, "strategy-catalog.json");
        if (!File.Exists(catalogPath))
        {
            File.WriteAllText(catalogPath, """{"schemaVersion":2,"admissionProfiles":[],"strategies":[]}""");
        }
        var catalog = new StrategyArtifactCatalog(tempDir, catalogPath, reader);
        return new BacktestRunner(reader, catalog, marketDataProviderFactory: _ => provider);
    }

    private static BacktestRunConfig CreateDailyBacktestRunConfig(
        string tempDir,
        IReadOnlyList<string> tickers,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        string? earningsCalendarPath) =>
        new(
            RunName: "cp2-backtest",
            Mode: "backtest",
            Engine: new EngineConfig("tpl", 1, 64, 15, 60, true),
            TimeWindow: new TimeWindowConfig("fixed", 20, startUtc, endUtc, WarmupLookbackDays: 40),
            Tickers: tickers,
            Provider: "alpaca",
            Intervals: ["1d"],
            RawRoot: Path.Combine(tempDir, "raw"),
            NormalizedRoot: Path.Combine(tempDir, "normalized"),
            ResultsRoot: Path.Combine(tempDir, "results"),
            CachePolicy: "prefer_cache",
            DerivedTimeframes: new DerivedTimeframeConfig("none"),
            Validation: new ValidationConfig(
                new OutOfSampleConfig(false, 20m),
                new WalkForwardConfig(false, 30, 10),
                new BenchmarkConfig(false, "SPY"),
                new DataQualityConfig(false, 0, 0, 100m),
                new BiasRiskConfig("static", null, "all")),
            Providers: new ProviderConfig(new AlpacaProviderConfig("sip")),
            Portfolio: new PortfolioConfig(100_000m, 2m, 25m, 5, 0m, 0m, 1, true),
            SignalSource: new SignalSourceConfig("internal_candles", false, String.Empty, 300, 0),
            Execution: new ExecutionConfig("simulated", "none", true, false, "market", "day", "market"),
            News: new NewsConfig(false, "none", 60, -0.5m, EarningsCalendarPath: earningsCalendarPath),
            Screener: new ScreenerConfig(false, "finviz", Array.Empty<string>()),
            Artifacts: new ArtifactRetentionConfig("full"),
            Strategies: Array.Empty<string>(),
            Universe: new UniverseConfig(UniverseConfig.ResolvedSnapshotMode, [], 0m, 0m, 20, null, null));

    private static BacktestRunConfig CreateLiveRunConfig(
        string tempDir,
        IReadOnlyList<string> tickers,
        PortfolioConfig portfolio,
        int workerCount = 2,
        int warmupLookbackDays = 20,
        int indicatorWarmupBars = 5) =>
        new(
            RunName: "live-cp2",
            Mode: "paper",
            Engine: new EngineConfig("tpl", workerCount, 64, indicatorWarmupBars, 60, true),
            TimeWindow: new TimeWindowConfig("rolling", warmupLookbackDays, null, null, WarmupLookbackDays: warmupLookbackDays),
            Tickers: tickers,
            Provider: "alpaca",
            Intervals: ["1d"],
            RawRoot: Path.Combine(tempDir, "raw"),
            NormalizedRoot: Path.Combine(tempDir, "normalized"),
            ResultsRoot: Path.Combine(tempDir, "results"),
            CachePolicy: "prefer_cache",
            DerivedTimeframes: new DerivedTimeframeConfig("none"),
            Validation: new ValidationConfig(
                new OutOfSampleConfig(false, 20m),
                new WalkForwardConfig(false, 30, 10),
                new BenchmarkConfig(false, "SPY"),
                new DataQualityConfig(false, 0, 0, 100m),
                new BiasRiskConfig("static", null, "all")),
            Providers: new ProviderConfig(new AlpacaProviderConfig("sip")),
            Portfolio: portfolio,
            SignalSource: new SignalSourceConfig("internal_candles", false, String.Empty, 300, 0),
            Execution: new ExecutionConfig("simulated", "alpaca", DryRun: false, AllowLiveOrders: true, "market", "day", "market", AllowExtendedHoursTrading: true),
            News: new NewsConfig(false, "none", 60, -0.5m),
            Screener: new ScreenerConfig(false, "finviz", Array.Empty<string>()),
            Artifacts: new ArtifactRetentionConfig("full"),
            Strategies: Array.Empty<string>(),
            Universe: new UniverseConfig(UniverseConfig.ResolvedSnapshotMode, [], 0m, 0m, 20, null, null));

    private static async Task<(List<DecisionAuditRecord> Audits, int SubmittedCount)> RunSingleLivePollAsync(
        string tempDir,
        IReadOnlyList<string> tickers,
        StrategyDefinition strategy,
        PortfolioConfig portfolio,
        IEarningsScheduleLookup? earningsScheduleLookup = null,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>>? customBarsByTicker = null,
        int workerCount = 2,
        Action<EntryOrderSubmission>? onSubmitted = null,
        int warmupLookbackDays = 20,
        int indicatorWarmupBars = 5,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null) =>
        await RunSingleLivePollMultiStrategyAsync(
            tempDir,
            tickers,
            [strategy],
            portfolio,
            earningsScheduleLookup: earningsScheduleLookup,
            customBarsByTicker: customBarsByTicker,
            workerCount: workerCount,
            onSubmitted: onSubmitted,
            warmupLookbackDays: warmupLookbackDays,
            indicatorWarmupBars: indicatorWarmupBars,
            schedules: schedules);

    private static async Task<(List<DecisionAuditRecord> Audits, int SubmittedCount)> RunSingleLivePollMultiStrategyAsync(
        string tempDir,
        IReadOnlyList<string> tickers,
        IReadOnlyList<StrategyDefinition> strategies,
        PortfolioConfig portfolio,
        IEarningsScheduleLookup? earningsScheduleLookup = null,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>>? customBarsByTicker = null,
        int workerCount = 2,
        Action<EntryOrderSubmission>? onSubmitted = null,
        ITickerLockService? lockService = null,
        bool throwInPhase2AccountLookup = false,
        bool cancelDuringSubmission = false,
        int warmupLookbackDays = 20,
        int indicatorWarmupBars = 5,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null)
    {
        var barsMap = customBarsByTicker ?? tickers.ToDictionary(
            t => t,
            t => (IReadOnlyList<OhlcvBar>)BuildTrendingDailyBars(t, new DateOnly(2026, 4, 1), 25, startPrice: 100m, step: 0.5m),
            StringComparer.OrdinalIgnoreCase);
        var latestBarEnd = barsMap.Values.SelectMany(x => x).Max(b => b.Timestamp).AddDays(1);
        var now = latestBarEnd.AddHours(2);

        var provider = new Mock<IMarketDataProvider>(MockBehavior.Strict);
        provider.Setup(x => x.GetBarsAsync(
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<string> requestedTickers, IReadOnlyCollection<string> _, DateTimeOffset _, DateTimeOffset _, CancellationToken ct) =>
            {
                var matching = requestedTickers
                    .Where(t => barsMap.ContainsKey(t))
                    .SelectMany(t => barsMap[t])
                    .ToArray();
                return YieldBars(matching, ct);
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var broker = new Mock<IBrokerClient>(MockBehavior.Strict);
        broker.Setup(x => x.GetOpenOrdersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ActiveBrokerOrder>());
        broker.Setup(x => x.GetOpenPositionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<BrokerPosition>());
        if (throwInPhase2AccountLookup)
        {
            broker.As<IBrokerAccountProvider>()
                .Setup(x => x.GetAccountSnapshotAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("account snapshot boom"));
        }
        else
        {
            broker.As<IBrokerAccountProvider>()
                .Setup(x => x.GetAccountSnapshotAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BrokerAccountSnapshot(
                    "acct-cp2", "ACTIVE", false, false, false, true,
                    BuyingPower: portfolio.StartingCapital,
                    RegulationTBuyingPower: portfolio.StartingCapital,
                    Equity: portfolio.StartingCapital,
                    LongMarketValue: 0m,
                    ShortMarketValue: 0m,
                    RequestedAtUtc: now.AddSeconds(-1),
                    ObservedAtUtc: now));
        }

        var submittedCount = 0;
        var submissions = new Mock<IOrderSubmissionService>(MockBehavior.Strict);
        submissions.Setup(x => x.SubmitEntryOrderAsync(
                It.IsAny<EntryOrderSubmission>(), It.IsAny<IBrokerClient>(), It.IsAny<CancellationToken>()))
            .Returns((EntryOrderSubmission submission, IBrokerClient _, CancellationToken _) =>
            {
                if (cancelDuringSubmission)
                {
                    cts.Cancel();
                    return Task.FromCanceled<OrderSubmissionResult>(cts.Token);
                }

                Interlocked.Increment(ref submittedCount);
                onSubmitted?.Invoke(submission);
                return Task.FromResult(new OrderSubmissionResult(
                    $"broker-{Guid.NewGuid():N}", $"cl-{Guid.NewGuid():N}", Guid.NewGuid(), now, true));
            });

        var audits = new List<DecisionAuditRecord>();
        var auditRepo = new Mock<IDecisionAuditRepository>();
        auditRepo.Setup(x => x.SaveAuditAsync(It.IsAny<DecisionAuditRecord>(), It.IsAny<CancellationToken>()))
            .Callback<DecisionAuditRecord, CancellationToken>((record, _) => { lock (audits) audits.Add(record); })
            .Returns(Task.CompletedTask);

        var runtimeStrategies = strategies
            .Select(strategy => AuthorizeStrategy(strategy, StrategySelectionMode.RunPaperExperiment))
            .ToArray();
        var run = CreateLiveRunConfig(tempDir, tickers, portfolio, workerCount, warmupLookbackDays, indicatorWarmupBars);
        IMarketDataProvider marketDataProvider = schedules is not null
            ? new StaticScheduleMarketDataProvider(barsMap.Values.SelectMany(x => x).ToArray(), schedules)
            : provider.Object;
        var runner = new LiveRunner(
            marketDataProvider,
            catalystProvider: null,
            brokerClient: broker.Object,
            lockService: lockService,
            orderIntents: null,
            orderEvents: null,
            positionLedger: null,
            auditRepo: auditRepo.Object,
            logger: Mock.Of<ILogger<LiveRunner>>(),
            orderSubmissionService: submissions.Object,
            executionRunContext: new ExecutionRunContext(Guid.NewGuid(), "cfg", "v1", "paper", now, Guid.NewGuid(), Guid.NewGuid()),
            candidateRepository: new SimpleInMemoryCandidateRepository(),
            timeProvider: new FixedTimeProvider(now),
            iterationInterval: TimeSpan.FromMilliseconds(50),
            earningsScheduleLookup: earningsScheduleLookup);

        var progress = new Progress<string>(message =>
        {
            if (message.StartsWith("Iteration finished.", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });
        try
        {
            await runner.RunAsync(run, runtimeStrategies, cts.Token, progress);
        }
        catch (OperationCanceledException)
        {
        }

        return (audits, submittedCount);
    }

    private static async Task RunOneLiveIterationAsync(
        LiveRunner runner,
        BacktestRunConfig run,
        AuthorizedRuntimeStrategy[] strategies)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var progress = new Progress<string>(message =>
        {
            if (message.StartsWith("Iteration finished.", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });
        try
        {
            await runner.RunAsync(run, strategies, cts.Token, progress);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static List<OhlcvBar> BuildTrendingDailyBars(string ticker, DateOnly startDate, int count, decimal startPrice, decimal step)
    {
        var dates = GenerateWeekdays(startDate, count);
        var bars = new List<OhlcvBar>(count);
        for (var i = 0; i < count; i++)
        {
            var close = startPrice + (i * step);
            bars.Add(new OhlcvBar(
                ticker,
                MidnightNewYorkUtc(dates[i]),
                "1d",
                close - 0.3m,
                close + 0.8m,
                close - 0.8m,
                close,
                2_000_000m,
                "sip",
                "all"));
        }
        return bars;
    }

    private static List<OhlcvBar> BuildOscillatingDailyBars(
        string ticker, DateOnly startDate, int count, decimal startPrice, decimal upStep, decimal downStep)
    {
        var dates = GenerateWeekdays(startDate, count);
        var bars = new List<OhlcvBar>(count);
        var price = startPrice;
        for (var i = 0; i < count; i++)
        {
            price += i % 2 == 0 ? upStep : -downStep;
            bars.Add(new OhlcvBar(
                ticker,
                MidnightNewYorkUtc(dates[i]),
                "1d",
                price - 0.3m,
                price + 0.8m,
                price - 0.8m,
                price,
                2_000_000m,
                "sip",
                "all"));
        }
        return bars;
    }

    private static List<DateOnly> GenerateWeekdays(DateOnly startDate, int count)
    {
        var dates = new List<DateOnly>(count);
        for (var d = startDate; dates.Count < count; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                dates.Add(d);
            }
        }
        return dates;
    }

    private static Dictionary<DateOnly, MarketSessionSchedule> BuildDailySchedules(IReadOnlyList<OhlcvBar> dailyBars)
    {
        var tradingDates = dailyBars.Select(b => ExchangeSessionCalendar.SessionDate(b.Timestamp)).ToHashSet();
        var min = tradingDates.Min();
        var max = tradingDates.Max();
        var result = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var d = min; d <= max; d = d.AddDays(1))
        {
            result[d] = tradingDates.Contains(d)
                ? MarketSessionSchedule.RegularDay(d)
                : MarketSessionSchedule.Closed(d);
        }
        return result;
    }

    private static DateTimeOffset MidnightNewYorkUtc(DateOnly date) => NewYorkTimeUtc(date, TimeOnly.MinValue);

    private static DateTimeOffset NewYorkTimeUtc(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, NewYork.GetUtcOffset(local)).ToUniversalTime();
    }

    private static async IAsyncEnumerable<OhlcvBar> YieldBars(
        IReadOnlyList<OhlcvBar> bars,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var bar in bars)
        {
            ct.ThrowIfCancellationRequested();
            yield return bar;
        }
        await Task.CompletedTask;
    }

    private static string BuildMinimalBacktestRunYaml(string rootDir, string strategyRelativePath, string earningsCalendarPath)
    {
        var raw = Path.Combine(rootDir, "raw").Replace('\\', '/');
        var norm = Path.Combine(rootDir, "norm").Replace('\\', '/');
        var res = Path.Combine(rootDir, "res").Replace('\\', '/');
        var cal = earningsCalendarPath.Replace('\\', '/');
        return $"""
            run_name: test-earnings-run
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
              - AAPL
            market_data:
              provider: alpaca
              download_timeframes:
                - 1d
              derive_from: none
              raw_root: {raw}
              normalized_root: {norm}
              results_root: {res}
              cache_policy: prefer_cache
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
                max_zero_volume_pct: 100
              bias_risk:
                universe_source: static
                price_adjustment_policy: split
            portfolio:
              starting_capital: 100000
              account_risk_budget_pct: 2
              max_position_notional_pct: 25
              max_concurrent_positions: 5
              fixed_buy_fee: 0
              fixed_sell_fee: 0
              prevent_overlapping_ticker_positions: true
            execution:
              router: simulated
              broker: none
              dry_run: true
              allow_live_orders: false
              order_type: market
            news:
              enabled: false
              earnings_calendar_path: {cal}
            strategies:
              - {strategyRelativePath}
            """;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tf-cp2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class InlineDbContextFactory(DbContextOptions<TradingFlowDbContext> options)
        : IDbContextFactory<TradingFlowDbContext>
    {
        public TradingFlowDbContext CreateDbContext() => new(options);
    }

    private sealed class CallbackScheduleMarketDataProvider(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules,
        Action onSchedulesLoaded)
        : IMarketDataProvider, IMarketSessionScheduleProvider
    {
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> intervals,
            DateTimeOffset start,
            DateTimeOffset end,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var tickerSet = new HashSet<string>(tickers, StringComparer.OrdinalIgnoreCase);
            var intervalSet = new HashSet<string>(intervals, StringComparer.OrdinalIgnoreCase);
            foreach (var bar in bars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tickerSet.Contains(bar.Ticker) &&
                    intervalSet.Contains(bar.Timeframe) &&
                    bar.Timestamp >= start &&
                    bar.Timestamp <= end)
                {
                    yield return bar;
                }
            }
            await Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDate,
            DateOnly endDate,
            CancellationToken cancellationToken)
        {
            onSchedulesLoaded();
            var filtered = schedules
                .Where(pair => pair.Key >= startDate && pair.Key <= endDate)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(filtered);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StaticScheduleMarketDataProvider(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules)
        : IMarketDataProvider, IMarketSessionScheduleProvider
    {
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> intervals,
            DateTimeOffset start,
            DateTimeOffset end,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var tickerSet = new HashSet<string>(tickers, StringComparer.OrdinalIgnoreCase);
            var intervalSet = new HashSet<string>(intervals, StringComparer.OrdinalIgnoreCase);
            foreach (var bar in bars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tickerSet.Contains(bar.Ticker) &&
                    intervalSet.Contains(bar.Timeframe) &&
                    bar.Timestamp >= start &&
                    bar.Timestamp <= end)
                {
                    yield return bar;
                }
            }
            await Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDate,
            DateOnly endDate,
            CancellationToken cancellationToken)
        {
            var filtered = schedules
                .Where(pair => pair.Key >= startDate && pair.Key <= endDate)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(filtered);
        }
    }

    private sealed class SimpleInMemoryCandidateRepository : ICandidateRepository
    {
        private readonly Dictionary<Guid, CandidateRecord> candidates = new();
        private readonly Dictionary<Guid, List<CandidateTransitionRecord>> transitions = new();
        private readonly object gate = new();

        public Task<CandidateRecord> UpsertDiscoveryAsync(
            ProductionRun run, CandidateRecord candidate, CancellationToken cancellationToken = default)
        {
            lock (gate)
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
            lock (gate)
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
            lock (gate) return Task.FromResult(candidates.GetValueOrDefault(candidateId));
        }

        public Task<IReadOnlyList<CandidateTransitionRecord>> GetTransitionsAsync(Guid candidateId, CancellationToken cancellationToken = default)
        {
            lock (gate) return Task.FromResult<IReadOnlyList<CandidateTransitionRecord>>(transitions.GetValueOrDefault(candidateId)?.ToArray() ?? []);
        }
    }
}
