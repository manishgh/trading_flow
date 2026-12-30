using TradingFlow.Engine.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class MobileAutomationServiceEntryGateTests
{
    [Fact]
    public void SessionCoordinator_RejectsConcurrentOwnershipOfTheSameTicker()
    {
        var coordinator = new MobileAutomationSessionCoordinator();
        var firstSession = Guid.NewGuid();
        var firstCancellation = coordinator.Reserve(firstSession, "rgti");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            coordinator.Reserve(Guid.NewGuid(), "RGTI"));

        Assert.Contains("already exists for RGTI", exception.Message, StringComparison.Ordinal);
        Assert.False(firstCancellation.IsCancellationRequested);
        Assert.True(coordinator.IsReserved(firstSession));
        coordinator.Release(firstSession);
    }

    [Fact]
    public void SessionCoordinator_CancelsImmediatelyAndAllowsOwnershipAfterRelease()
    {
        var coordinator = new MobileAutomationSessionCoordinator();
        var firstSession = Guid.NewGuid();
        var firstCancellation = coordinator.Reserve(firstSession, "POET");

        Assert.True(coordinator.TryCancel(firstSession));
        Assert.True(firstCancellation.IsCancellationRequested);

        coordinator.Release(firstSession);
        Assert.False(coordinator.IsReserved(firstSession));
        Assert.False(coordinator.TryCancel(firstSession));

        var replacementSession = Guid.NewGuid();
        coordinator.Reserve(replacementSession, "POET");
        Assert.True(coordinator.IsReserved(replacementSession));
        coordinator.Release(replacementSession);
    }

    [Fact]
    public async Task SessionCoordinator_AllowsOnlyOneParallelReservationPerTicker()
    {
        var coordinator = new MobileAutomationSessionCoordinator();
        var attempts = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
            {
                var sessionId = Guid.NewGuid();
                try
                {
                    coordinator.Reserve(sessionId, "MXL");
                    return sessionId;
                }
                catch (InvalidOperationException)
                {
                    return Guid.Empty;
                }
            }))
            .ToArray();

        var winners = (await Task.WhenAll(attempts)).Where(x => x != Guid.Empty).ToArray();

        var winner = Assert.Single(winners);
        Assert.True(coordinator.IsReserved(winner));
        coordinator.Release(winner);
    }

    [Fact]
    public async Task SessionState_SupportsConcurrentMutationAndSnapshotsWithoutRegressingAudit()
    {
        var session = new MobileAutomationService.MutableAutomationSession(
            Guid.NewGuid(),
            "mobile-session",
            "paper.yaml",
            "strategy.yaml",
            "RGTI",
            "notification",
            "com.stockpulse",
            "RGTI alert",
            "RGTI is moving",
            DateTimeOffset.UtcNow);

        var writer = Task.Run(() =>
        {
            for (var index = 0; index < 1_000; index++)
            {
                session.Update(current =>
                {
                    current.Status = "running";
                    current.LastObservedPrice = index;
                    current.Report("monitoring", $"event-{index}");
                });
            }
        });
        var reader = Task.Run(() =>
        {
            for (var index = 0; index < 1_000; index++)
            {
                var snapshot = session.ToSnapshot();
                Assert.InRange(snapshot.Events.Count, 0, 80);
            }
        });

        await Task.WhenAll(writer, reader);

        var final = session.ToSnapshot();
        Assert.Equal("running", final.Status);
        Assert.Equal(999m, final.LastObservedPrice);
        Assert.Equal(80, final.Events.Count);
        Assert.EndsWith("event-999", final.Events[^1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "validate_strategy")]
    [InlineData("", "validate_strategy")]
    [InlineData("validate_strategy", "validate_strategy")]
    [InlineData("operator_direct", "operator_direct")]
    public void NormalizeEntryMode_AcceptsOnlyExplicitModes(string? value, string expected)
    {
        Assert.Equal(expected, MobileAutomationService.NormalizeEntryMode(value));
    }

    [Theory]
    [InlineData("immediate_paper")]
    [InlineData("bypass")]
    [InlineData("strategy")]
    public void NormalizeEntryMode_RejectsLegacyOrAmbiguousModes(string value)
    {
        Assert.Throws<InvalidOperationException>(() =>
            MobileAutomationService.NormalizeEntryMode(value));
    }

    // Default strategies use the existing mobile gate. An opt-in requires the hosted paper calendar unless an operator owns the entry.
    [Theory]
    [InlineData(null, false, false)]
    [InlineData("validate_strategy", false, false)]
    [InlineData(null, true, true)]
    [InlineData("validate_strategy", true, true)]
    [InlineData("strategy_gated", true, true)]
    [InlineData("operator_direct", true, false)]
    public void MobileEntryWindowGate_RefusesOptedInStrategyExecutionOutsideHostedPaperRun(
        string? requestedMode, bool optedIn, bool refuses)
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "TradingFlow.Tests", "Fixtures",
            "Strategies", "daily-trailing-swing.fixture.yaml");
        var strategy = new SimpleYamlReader().ReadStrategy(path);
        Assert.Null(strategy.Execution.EntryWindow);
        if (optedIn)
        {
            strategy = strategy with
            {
                Execution = strategy.Execution with { EntryWindow = new(EntryWindowRules.NextRegularOpen, 1, 300) }
            };
        }
        // The protection preparation has an internal strategy-gated entry path as well as the public mobile modes.
        var mode = requestedMode == "strategy_gated" ? requestedMode : MobileAutomationService.NormalizeEntryMode(requestedMode);
        var error = Record.Exception(() => MobileAutomationService.RequireSupportedEntryWindow(strategy, mode));
        if (refuses)
        {
            Assert.Contains("does not support next-open entry windows", Assert.IsType<InvalidOperationException>(error).Message,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(error);
        }
    }

    /// <summary>A phone order of a strategy with an earnings rule gets the next date in trading days, over a holiday, and is refused when the dates cannot be read.</summary>
    [Fact]
    public async Task MobileEntryPreparation_ReadsTheNextEarningsDate_AndRefusesWithoutDates()
    {
        var strategy = new SimpleYamlReader().ReadStrategy(Path.Combine(FindRepositoryRoot(), "configs", "backtest", "strategies", "minervini-vcp.bt-v1-2.yaml"));
        var bar = new DateTimeOffset(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
        var now = new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        var dates = new EarningsDates([new("AAPL", new(2026, 12, 28), EarningsReleaseWindow.AfterMarketClose, now.AddDays(-3)), new("AAPL", new(2026, 12, 24), EarningsReleaseWindow.AfterMarketClose, now.AddDays(1))]);

        var context = await MobileAutomationService.ReadEarningsAsync(strategy, "AAPL", bar, now, dates, new Calendar(), NullLogger.Instance, default);
        Assert.Equal((2, new DateOnly(2026, 12, 28), false), (context!.UpcomingEarningsDaysAway, context.UpcomingEarningsReportDate, context.ScheduleUnavailable));
        Assert.Null((await MobileAutomationService.ReadEarningsAsync(strategy, "MSFT", bar, now, dates, new Calendar(), NullLogger.Instance, default))!.UpcomingEarningsDaysAway);
        Assert.True((await MobileAutomationService.ReadEarningsAsync(strategy, "AAPL", bar, now, null, new Calendar(), NullLogger.Instance, default))!.ScheduleUnavailable);
        Assert.True((await MobileAutomationService.ReadEarningsAsync(strategy, "AAPL", bar, now, dates, null, NullLogger.Instance, default))!.ScheduleUnavailable);
        Assert.True((await MobileAutomationService.ReadEarningsAsync(strategy, "AAPL", bar, now, new EarningsDates(null), new Calendar(), NullLogger.Instance, default))!.ScheduleUnavailable);
        Assert.Null(await MobileAutomationService.ReadEarningsAsync(strategy with { EntryRules = strategy.EntryRules with { ExcludeDaysBeforeEarnings = null }, ExitRules = strategy.ExitRules with { ExitBeforeEarningsClose = false } },
            "AAPL", bar, now, dates, new Calendar(), NullLogger.Instance, default));
    }

    // Known dates, or a calendar that fails when there are none.
    private sealed class EarningsDates(EarningsScheduleEntry[]? entries) : IEarningsScheduleLookup, IPollEarningsSchedulePrefetcher
    {
        public EarningsScheduleCoverage? Coverage => null;

        public IReadOnlyList<EarningsScheduleEntry> GetKnownUpcomingEarnings(string ticker, DateTimeOffset asOfUtc, DateOnly fromExchangeDate, DateOnly toExchangeDate) =>
            throw new InvalidOperationException("The dates must be read for all stocks at once.");

        public Task<IEarningsScheduleLookup> PrefetchAsync(IReadOnlyCollection<string> tickers, DateOnly fromExchangeDate, DateOnly toExchangeDate, CancellationToken cancellationToken) =>
            entries is null ? throw new IOException("locked") : Task.FromResult<IEarningsScheduleLookup>(TradingFlow.Data.Earnings.InMemoryEarningsScheduleLookup.Create(entries, computeCoverage: false));
    }

    // Weekdays are open, 25 December is closed.
    private sealed class Calendar : IMarketSessionScheduleProvider
    {
        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(DateOnly from, DateOnly until, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(Enumerable.Range(0, until.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToDictionary(day => day,
                day => day == new DateOnly(2026, 12, 25) || day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? MarketSessionSchedule.Closed(day) : MarketSessionSchedule.RegularDay(day)));
    }

    [Fact]
    public void MobileEntryPreparation_HasNoSyntheticStrategyOrSilentFallback()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "TradingFlow.Web",
            "Services",
            "MobileAutomationService.EntryPreparation.cs"));

        Assert.DoesNotContain("CanFallbackToStockPulseImmediateEntry", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PrepareImmediateEntryExecution", source, StringComparison.Ordinal);
        Assert.DoesNotContain("new TradeSignal(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("StrategyDecisionBrain", source, StringComparison.Ordinal);
        Assert.Contains("StrategyDecisionRequestAssembler.Create(", source, StringComparison.Ordinal);
        Assert.Contains("candidateDecisions.EvaluateAsync(", source, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "TradingFlow.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate TradingFlow repository root.");
    }
}
