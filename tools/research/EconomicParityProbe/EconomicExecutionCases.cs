using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Risk;
using System.Reflection;

internal static class EconomicExecutionCases
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-06-01T13:30:00Z");
    private static readonly DateOnly Day = new(2026, 6, 1);

    // Inputs begin at execution admission: these deliberately do not claim to satisfy each canonical strategy's setup/news/regime gates.
    internal static EconomicCaseProof Run(string name, StrategyArtifact artifact, string yamlSha256, SavedEconomicProfile profile, int intendedWarmupSessions)
    {
        profile.RequireArtifact(artifact);
        var strategy = artifact.ResolvedStrategy;
        var result = strategy.Timeframe == "5m" ? Intraday(name, artifact, yamlSha256, profile)
            : Swing(name, artifact, yamlSha256, profile);
        var inputs = new { OriginalInputEvidence = result.InputEvidence, IntendedSetupWarmupSessions = intendedWarmupSessions,
            SetupWarmupExecuted = false, Scope = "execution_admission_only_no_setup_warmup_claim" };
        return result with { InputSha256 = TradingFlow.Domain.Research.EvidenceCanonicalJson.ComputeSha256(inputs), InputEvidence = System.Text.Json.JsonSerializer.SerializeToElement(inputs) };
    }

    private static EconomicCaseProof Swing(string name, StrategyArtifact artifact, string yamlSha256, SavedEconomicProfile profile)
    {
        var portfolio = profile.Portfolio;
        var strategy = artifact.ResolvedStrategy;
        var shortSide = strategy.Direction == "short";
        var sign = shortSide ? -1 : 1;
        var sessions = Enumerable.Range(0, 3).ToDictionary(index => Day.AddDays(index), index => MarketSessionSchedule.RegularDay(Day.AddDays(index)));
        var fine = Enumerable.Range(0, 3).SelectMany(day => Enumerable.Range(0, 78).Select(slot =>
        {
            var at = Start.AddDays(day).AddMinutes(slot * 5);
            var price = 100m + sign * (day == 2 ? 2m : day / 4m);
            return new OhlcvBar("SYNTH", at, "5m", price, price + .2m, price - .2m, price, 1_000_000m,
                "sip", "raw", at.AddMinutes(5));
        })).ToArray();
        var daily = Enumerable.Range(0, 3).Select(day => new OhlcvBar("SYNTH", Start.AddDays(day).AddHours(-9.5), "1d",
            fine[day * 78].Open, fine[day * 78].High, fine[day * 78].Low, fine[day * 78].Close, 78_000_000m, "sip", "raw")).ToArray();
        var exit = Start.AddDays(2);
        var candidate = new BacktestCandidateTrade("SYNTH", strategy.StrategyName, strategy.Direction, Start, 100m,
            100m - sign * 2m, 100m + sign * 2m * strategy.ExitRules.TargetRMultiple,
            exit, 100m + sign * 2m, "scheduled_study_exit", 2m, 1_000_000m,
            StrategyId: strategy.StrategyId, CandidateId: "synthetic-" + artifact.Identity.ContentSha256)
        {
            PlanningReferencePrice = 100m,
            ExecutionReplay = new(ExecutionReplayPolicy.DailyRthFiveMinuteV1, daily[0].Timestamp, daily[2].Timestamp,
                exit, fine.Where(bar => bar.Timestamp <= exit).Select(bar => bar.Timestamp).ToArray())
        };
        // Match ordinary swing admission: shared planning starts from the frozen reference price and fixed fees; execution applies strategy slippage.
        var plan = new SharedOrderRiskPlanner().Plan(new("SYNTH", shortSide ? PlannedOrderSide.Short : PlannedOrderSide.Long,
            portfolio.StartingCapital, candidate.PlanningReferencePrice.Value,
            PlannedStopRequest.FromResolvedPrice(PlannedStopKind.Structural, candidate.StopLossPrice),
            new(portfolio.AccountRiskBudgetPct, portfolio.MaxPositionNotionalPct),
            new(0m, portfolio.FixedBuyFee, portfolio.FixedSellFee), portfolio.StartingCapital / portfolio.MaxConcurrentPositions));
        if (!plan.IsAccepted || plan.Order is null) throw new InvalidDataException("Saved portfolio refused the sealed synthetic economic candidate.");
        var bars = fine.Concat(daily).ToArray();
        // The ordinary coordinator is internal in both builds; reflection reaches the exact production adapter without copying its logic.
        var coordinatorType = typeof(BacktestRunner).Assembly.GetType("TradingFlow.Backtesting.ChronologicalBacktestExecutionCoordinator", true)!;
        var constructor = coordinatorType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Single(item => item.GetParameters()[1].ParameterType == typeof(IReadOnlyCollection<OhlcvBar>));
        var arguments = constructor.GetParameters().Select(parameter => parameter.HasDefaultValue ? parameter.DefaultValue : null).ToArray();
        arguments[0] = portfolio; arguments[1] = bars;
        arguments[Array.FindIndex(constructor.GetParameters(), parameter => parameter.Name == "fillSchedules")] = sessions;
        var coordinator = constructor.Invoke(arguments);
        using var coordinatorLifetime = coordinator as IDisposable;
        var planType = coordinatorType.Assembly.GetType("TradingFlow.Backtesting.ChronologicalExecutionPlan", true)!;
        var executionPlan = Activator.CreateInstance(planType, candidate, strategy, plan.Order.Quantity)!;
        object?[] admission = [executionPlan, null];
        if (!(bool)coordinatorType.GetMethod("TrySchedule")!.Invoke(coordinator, admission)!)
            throw new InvalidDataException("Synthetic swing execution admission refused: " + admission[1]);
        coordinatorType.GetMethod("Complete")!.Invoke(coordinator, [null]);
        var failures = (IReadOnlyList<BacktestExecutionFailure>)coordinatorType.GetProperty("Failures")!.GetValue(coordinator)!;
        var trades = (IReadOnlyList<BacktestTrade>)coordinatorType.GetProperty("CompletedTrades")!.GetValue(coordinator)!;
        if (failures.Count != 0) throw new InvalidDataException("Synthetic swing execution has unavailable fills.");
        var cutoff = daily[^1].Timestamp.AddDays(1);
        var snapshot = (BacktestPortfolioState)coordinatorType.GetMethod("Snapshot")!.Invoke(coordinator, [cutoff])!;
        var state = NativeDailySessionLedger.Analyze(portfolio.StartingCapital, snapshot, bars,
            new(daily[0].Timestamp, cutoff, sessions, false));
        profile.RequireFeeBearingFills(state);
        var inputs = new { artifact.Identity, artifact.AdmissionProfile, SourceYamlSha256 = yamlSha256, CostBinding = profile.Evidence, Portfolio = portfolio,
            strategy.Execution, Candidate = candidate, Bars = bars, Sessions = sessions.OrderBy(item => item.Key).ToArray(), Plan = plan };
        return EconomicProof.Create(name, "canonical_config_execution_stage_five_minute_ioc", inputs,
            new { Trades = trades, State = state, Failures = failures, Plan = plan,
                Monthly = EconomicEndToEndCases.Months(portfolio.StartingCapital, state) }, trades, state);
    }

    private static EconomicCaseProof Intraday(string name, StrategyArtifact artifact, string yamlSha256, SavedEconomicProfile profile)
    {
        var portfolio = profile.Portfolio;
        var strategy = artifact.ResolvedStrategy;
        var mode = strategy.EntryRules.OpeningRangeBreakout!.PolicyId == OpeningRangeBreakoutRules.CompletedBreakoutPolicyId
            ? IntradayEntryOrderMode.NextBarMarket : IntradayEntryOrderMode.StopMarket;
        var policy = ExecutionReplayPolicy.ForEntryMode(mode);
        var bars = Enumerable.Range(0, 78).Select(index =>
        {
            var at = Start.AddMinutes(index * 5);
            return new OhlcvBar("SYNTH", at, "5m", index < 3 ? 99.5m : 100.1m, 100.3m,
                index < 3 || mode == IntradayEntryOrderMode.NextBarMarket && index == 3 ? 99m : 99.8m,
                index < 3 ? 99.5m : 100.1m, 1_000_000m, "sip", "all", at.AddMinutes(5));
        }).ToArray();
        var active = Start.AddMinutes(mode == IntradayEntryOrderMode.NextBarMarket ? 20 : 15);
        var deadline = Start.AddMinutes(strategy.EntryRules.OpeningRangeBreakout.ExitAtSessionClose ? 390 : 385);
        var candidate = new BacktestCandidateTrade("SYNTH", strategy.StrategyName, "long", active, 100.1m, 99m, 103.4m,
            deadline, null, "session_deadline", 1.1m, StrategyId: strategy.StrategyId,
            CandidateId: "synthetic-" + artifact.Identity.ContentSha256)
        {
            ExecutionReplay = new(policy, Start, Start, deadline, []),
            IntradayExecution = new(100.1m, .01m, active, deadline, deadline, 100m, 99m,
                active.AddMinutes(-5), active.AddMinutes(-5), "sealed-synthetic-execution-intent")
            {
                EntryOrderMode = mode, BreakoutTriggerPrice = 100.01m, OpeningRangeHigh = 100m, OpeningRangeLow = 99m,
                OpeningRangeOpen = 99m, OpeningRangeClose = 99.5m, OpeningRangeCompletedAtUtc = Start.AddMinutes(15),
                MaxFilledParentTradesPerSession = strategy.EntryRules.OpeningRangeBreakout.MaxFilledParentTradesPerSession
            }
        };
        var sessions = new Dictionary<DateOnly, MarketSessionSchedule> { [Day] = MarketSessionSchedule.RegularDay(Day) };
        var closes = new Dictionary<(string Ticker, DateOnly Session), decimal> { [("SYNTH", Day)] = 100.1m };
        var outcome = IntradayPortfolioExecution.Replay(new(portfolio, [strategy], [candidate], bars, sessions, Start, Start.AddHours(6.5), SessionClosePrices: closes));
        if (outcome.Failures.Count != 0) throw new InvalidDataException("Synthetic intraday execution has unavailable fills.");
        NativeDailySessionLedger.VerifyRecordedState(portfolio.StartingCapital, outcome.PortfolioState,
            new(Start, Start.AddHours(6.5), sessions, true));
        profile.RequireFeeBearingFills(outcome.PortfolioState);
        var inputs = new { artifact.Identity, artifact.AdmissionProfile, SourceYamlSha256 = yamlSha256, CostBinding = profile.Evidence,
            Portfolio = portfolio, strategy.Execution, Policy = policy, Candidate = candidate, Bars = bars, Sessions = sessions.OrderBy(item => item.Key).ToArray(),
            OfficialSessionClose = new { Ticker = "SYNTH", Session = Day, Price = 100.1m } };
        return EconomicProof.Create(name, "canonical_config_execution_stage_intraday_" + mode, inputs,
            new { outcome.Trades, outcome.Failures, outcome.Dispositions, outcome.Events, outcome.FillEvents, State = outcome.PortfolioState,
                Monthly = EconomicEndToEndCases.Months(portfolio.StartingCapital, outcome.PortfolioState) }, outcome.Trades, outcome.PortfolioState);
    }
}
