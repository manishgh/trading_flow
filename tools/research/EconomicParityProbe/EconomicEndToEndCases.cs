using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services;

internal static class EconomicEndToEndCases
{
    internal static async Task<IReadOnlyList<EconomicCaseProof>> RunAsync(Assembly tests, SavedEconomicProfiles saved, string configurationRoot, string catalogPath)
    {
        var output = new List<EconomicCaseProof> { await SwingAsync(tests, saved.Swing) };
        foreach (var version in new[] { "v3", "v4", "v5" }) output.Add(await IntradayAsync(tests, saved.Intraday(version), version, configurationRoot, catalogPath));
        return output;
    }

    private static async Task<EconomicCaseProof> SwingAsync(Assembly tests, SavedEconomicProfile binding)
    {
        var saved = binding.Portfolio;
        var type = tests.GetType("TradingFlow.Tests.BacktestMatrixFixture", true)!;
        var create = type.GetMethod("CreateAsync", BindingFlags.Public | BindingFlags.Static)!;
        var parameters = Defaults(create.GetParameters());
        parameters[0] = 1; parameters[1] = 1;
        var task = (Task)create.Invoke(null, parameters)!;
        await task;
        var fixture = task.GetType().GetProperty("Result")!.GetValue(task)!;
        await using var owned = (IAsyncDisposable)fixture;
        var root = (string)type.GetProperty("Root")!.GetValue(fixture)!;
        var profilePath = Path.Combine(root, "configs", "backtest", "matrix.yaml");
        var profile = await File.ReadAllTextAsync(profilePath);
        foreach (var item in new[] { ("fixed_buy_fee", saved.FixedBuyFee), ("fixed_sell_fee", saved.FixedSellFee),
                     ("max_bar_participation_pct", saved.MaxBarParticipationPct), ("sec_fee_rate", saved.SecFeeRate),
                     ("finra_taf_per_share", saved.FinraTafPerShare), ("finra_taf_cap", saved.FinraTafCap) })
            profile = Regex.Replace(profile, @"(?m)^(\s*)" + item.Item1 + @":[^\r\n]*", match =>
                match.Groups[1].Value + item.Item1 + ": " + item.Item2.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await File.WriteAllTextAsync(profilePath, profile);
        var request = (StartBacktestRequest)type.GetProperty("Request")!.GetValue(fixture)!;
        request = request with { StartingCapital = saved.StartingCapital, AccountRiskBudgetPct = saved.AccountRiskBudgetPct,
            MaxPositionNotionalPct = saved.MaxPositionNotionalPct, MaxConcurrentPositions = saved.MaxConcurrentPositions,
            IdempotencyKey = "pinned-economic-swing", RunName = "pinned-economic-swing" };
        var plans = (BacktestPlanService)type.GetProperty("Plans")!.GetValue(fixture)!;
        var plan = await plans.SaveAsync(new(request, 1));
        var started = await plans.StartAsync(plan.PlanId, new("1.0", "pinned-economic-swing-start"));
        var jobs = (IDurableJobRepository)type.GetProperty("Jobs")!.GetValue(fixture)!;
        var jobId = started.Jobs.Single().JobId;
        var stored = await jobs.GetJobAsync(jobId, default) ?? throw new InvalidDataException("Saved-plan admission did not retain its immutable job config.");
        var admittedConfigHash = HashFile(stored.ConfigPath);
        // Use the existing fixture's ordinary runner entry with a short owned result path; durable dispatch has independent launcher/claim tests.
        var directTask = (Task)type.GetMethod("RunDirectAsync")!.Invoke(fixture, [jobId])!;
        await directTask;
        var tuple = directTask.GetType().GetProperty("Result")!.GetValue(directTask)!;
        var result = (BacktestResult)tuple.GetType().GetField("Item1")!.GetValue(tuple)!;
        var actualMonthly = tuple.GetType().GetField("Item2")!.GetValue(tuple)!;
        var afterConfigHash = HashFile(stored.ConfigPath);
        if (admittedConfigHash != afterConfigHash) throw new InvalidDataException("The ordinary runner changed its admitted config bytes.");
        var run = new SimpleYamlReader().ReadBacktestRun(stored.ConfigPath);
        binding.RequireMoneySettings(run.Portfolio);
        binding.RequireFeeBearingFills(result.PortfolioState ?? throw new InvalidDataException("Saved-plan fixture has no economic fill ledger."));
        var provider = (IMarketDataProvider)type.GetField("provider", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(fixture)!;
        var source = await FreezeSourceAsync(provider, run);
        var strategies = run.Strategies.Select(path => new SimpleYamlReader().ReadStrategy(path)).ToArray();
        var inputs = new { Source = source, CostBinding = binding.Evidence, run.Portfolio, run.TimeWindow, Strategies = strategies,
            Note = "Representative registered synthetic momentum strategy retains its own frozen zero-slippage setting; the13 canonical execution cases use their exact5/10bps." };
        var monthlyResults = actualMonthly.GetType().GetProperty("Results")!.GetValue(actualMonthly);
        return ResultProof("endtoend.synthetic-swing-saved-plan", inputs, result, monthlyResults) with
        {
            AdmissionEvidence = JsonSerializer.SerializeToElement(new { Flow = "saved_plan_admission_same_config_ordinary_runner_short_owned_result",
                DurableDispatchCoveredHere = false, ConfigBeforeSha256 = admittedConfigHash, ConfigAfterSha256 = afterConfigHash,
                ConfigPath = stored.ConfigPath, ResultPath = result.ResultPath, MonthlyReport = actualMonthly })
        };
    }

    private static async Task<EconomicCaseProof> IntradayAsync(Assembly tests, SavedEconomicProfile binding, string version, string configurationRoot, string catalogPath)
    {
        var saved = binding.Portfolio;
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(configurationRoot, catalogPath, reader);
        var path = Path.Combine(configurationRoot, "configs", "backtest", "strategies", "opening-range-breakout.bt-" + version + ".yaml");
        var artifact = catalog.RequireEnabled(catalog.RequireSourcePath(path));
        binding.RequireArtifact(artifact);
        var strategy = artifact.ResolvedStrategy;
        var root = Path.Combine(Path.GetTempPath(), "tf-prior-economic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // Retain this synthetic execution workspace just like the normal runner; no operator inputs or files are removed.
        var start = DateTimeOffset.Parse("2026-10-01T13:30:00Z");
        var end = DateTimeOffset.Parse("2026-10-01T20:00:00Z");
        var profile = reader.ReadBacktestRun(Path.Combine(configurationRoot, "configs", "backtest", binding.ConfigurationKey));
        var resolved = BacktestExecutionProfileResolver.Resolve(profile, [strategy]);
        var run = resolved with
        {
            RunName = "synthetic-prior-economic-orb-" + version, Provider = "synthetic-intraday", CachePolicy = "bypass",
            TimeWindow = new("fixed", 1, start, end, 1), Tickers = ["ABC"], Strategies = [path], Portfolio = saved,
            RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
            News = profile.News with { Enabled = false }, Validation = profile.Validation with
            { Benchmark = new(false, "SPY"), OutOfSample = profile.Validation.OutOfSample with { Enabled = false }, WalkForward = profile.Validation.WalkForward with { Enabled = false } },
            Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode,
                ResolvedSource = "sealed_synthetic_fixture", SelectedSourceTickers = ["ABC"], ResolvedAtUtc = start },
            Engine = resolved.Engine with { MaxRetainedReplayBars = 10000, MaxRetainedCandidates = 10000, TickerTimeoutSeconds = 60 },
            Artifacts = new("full")
        };
        var providerType = tests.GetType("TradingFlow.Tests.IntradayBacktestIntegrationTests+SyntheticIntradayProvider", true)!;
        var constructor = providerType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Single();
        var values = Defaults(constructor.GetParameters()); values[0] = run.RawRoot; values[1] = false;
        var provider = (IMarketDataProvider)constructor.Invoke(values);
        var calendar = await ((IMarketSessionScheduleProvider)provider).LoadMarketSessionSchedulesAsync(new(2026, 8, 1), new(2026, 10, 1), default);
        run = BacktestSessionContextResolver.IncludeCompletedSessions(run, start, calendar, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), 20);
        var source = await FreezeSourceAsync(provider, run);
        var logicalRoot = Path.Combine(configurationRoot, ".tmp", "pinned-economic-logical", version);
        var logical = run with { RawRoot = Path.Combine(logicalRoot, "raw"), NormalizedRoot = Path.Combine(logicalRoot, "normalized"), ResultsRoot = Path.Combine(logicalRoot, "results") };
        var result = await new BacktestRunner(reader, catalog, marketDataProviderFactory: _ => provider, logicalReplayConfiguration: logical)
            .RunAsync(run, [strategy], start, Path.Combine(run.ResultsRoot, "result.json"), default);
        binding.RequireMoneySettings(run.Portfolio);
        binding.RequireFeeBearingFills(result.PortfolioState ?? throw new InvalidDataException("ORB fixture has no economic fill ledger."));
        var inputs = new { artifact.Identity, artifact.AdmissionProfile, CostBinding = binding.Evidence, Source = source,
            IntendedSetupWarmupSessions = 20, run.Portfolio, run.TimeWindow, strategy.Execution,
            run.Engine.ExecutionReplayPolicyId, StrategySourceSha256 = HashFile(path) };
        return ResultProof("endtoend.canonical-orb-" + version, inputs, result);
    }

    private static object?[] Defaults(ParameterInfo[] parameters) => parameters.Select(parameter => parameter.HasDefaultValue
        ? parameter.DefaultValue : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null).ToArray();

    private static async Task<object> FreezeSourceAsync(IMarketDataProvider provider, BacktestRunConfig run)
    {
        var start = run.TimeWindow.Start!.Value.AddDays(-run.TimeWindow.WarmupLookbackDays);
        var end = run.TimeWindow.End!.Value;
        // This proof is deliberately a small sealed cohort; freeze every actual provider row instead of sampling or inventing a historical receipt.
        var rows = new List<TradingFlow.Domain.Market.OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync(run.Tickers, run.Intervals, start, end, default)) rows.Add(bar);
        var schedules = await ((IMarketSessionScheduleProvider)provider).LoadMarketSessionSchedulesAsync(
            DateOnly.FromDateTime(start.UtcDateTime), DateOnly.FromDateTime(end.UtcDateTime), default);
        return new { StartUtc = start, EndUtc = end, Rows = rows.OrderBy(bar => bar.Ticker, StringComparer.Ordinal)
            .ThenBy(bar => bar.Timeframe, StringComparer.Ordinal).ThenBy(bar => bar.Timestamp).ToArray(), Calendar = schedules.OrderBy(item => item.Key).ToArray() };
    }

    private static EconomicCaseProof ResultProof(string name, object inputs, BacktestResult result, object? publishedMonthly = null)
    {
        if (!result.EconomicResultsComplete || result.PortfolioState is null) throw new InvalidDataException(name + " lacks complete economic state.");
        var ids = result.CompletedTrades.OrderBy(trade => trade.Ticker, StringComparer.Ordinal).ThenBy(trade => trade.EntryTimestamp)
            .Select((trade, index) => (trade.CandidateId, Canonical: "fixture-candidate-" + index)).ToDictionary(item => item.CandidateId, item => item.Canonical);
        var economic = JsonSerializer.SerializeToNode(new { result.StartingCapital, result.EndingCapital, result.NetProfit,
            result.CandidateTradeCount, result.AcceptedTradeCount, result.RejectedTradeCount, result.WinningTradeCount,
            result.LosingTradeCount, result.CompletedTrades, State = result.PortfolioState, Monthly = Months(result.StartingCapital, result.PortfolioState),
            PublishedMonthly = publishedMonthly })!;
        NormalizeIds(economic, ids);
        return EconomicProof.Create(name, "normal_end_to_end_synthetic_runner", inputs, JsonSerializer.SerializeToElement(economic), result.CompletedTrades, result.PortfolioState);
    }

    // Workspace-derived identifiers are labels, not economics. Replace only known candidate identities and their order-ID string occurrences.
    private static void NormalizeIds(JsonNode node, IReadOnlyDictionary<string, string> ids)
    {
        if (node is JsonObject obj)
            foreach (var entry in obj.ToArray())
            {
                if (entry.Value is JsonValue value && value.TryGetValue<string>(out var text))
                { foreach (var id in ids) text = text.Replace(id.Key, id.Value, StringComparison.Ordinal); obj[entry.Key] = text; }
                else if (entry.Value is not null) NormalizeIds(entry.Value, ids);
            }
        else if (node is JsonArray array) foreach (var child in array) if (child is not null) NormalizeIds(child, ids);
    }

    // Independent per-book source-session monthly cash/equity evidence; no pooled or accumulated-period return headline is created.
    internal static object Months(decimal capital, BacktestPortfolioState state)
    {
        var opening = capital;
        var openingFees = 0m;
        var openingRealized = 0m;
        var result = new List<object>();
        foreach (var group in state.Sessions.GroupBy(session => session.SessionDate.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var last = group.OrderBy(session => session.SessionDate).Last();
            result.Add(new { Month = group.Key, PartialSyntheticMonth = true, OpeningEquity = opening, ClosingEquity = last.Equity, ClosingCash = last.Cash,
                Fees = last.Fees - openingFees, RealizedNetProfit = last.RealizedNetProfit - openingRealized,
                Percent = last.Equity is { } equity && opening != 0 ? (equity - opening) / opening * 100m : (decimal?)null });
            if (last.Equity is { } closing) opening = closing;
            openingFees = last.Fees;
            openingRealized = last.RealizedNetProfit;
        }
        return result;
    }

    private static string HashFile(string path) { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
}
