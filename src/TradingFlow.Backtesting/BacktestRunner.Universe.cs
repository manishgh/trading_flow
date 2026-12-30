using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

// Point-in-time universe helpers for BacktestRunner. Split into a partial file so the runner's
// orchestration stays readable; behavior is identical to when these lived inline. The as-of and
// per-day screening logic itself lives in the Engine (HistoricalScreenerUniverseProvider).
public sealed partial class BacktestRunner
{
    /// <summary>Rejects missing or incompatible dated technical screens before market preparation.</summary>
    internal static void RequireTechnicalScreen(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies) =>
        RequireScreenForTechnicalStrategies(run, strategies.Where(strategy => strategy.RequiresHistoricalScreen()).ToArray());

    /// <summary>Preserves the catalog family even when the authorized YAML exposes a different identifier.</summary>
    internal static void RequireTechnicalScreen(BacktestRunConfig run, IReadOnlyCollection<AuthorizedRuntimeStrategy> strategies) =>
        RequireScreenForTechnicalStrategies(run, strategies.Where(item => item.Definition.RequiresHistoricalScreen(item.Identity))
            .Select(item => item.Definition).ToArray());

    /// <summary>Uses a run's authorized identities after loading its strategies and when rechecking its evidence.</summary>
    private bool RequiresTechnicalScreen(StrategyDefinition strategy) => strategy.RequiresHistoricalScreen(
        _validatedRuntimeStrategies.GetValueOrDefault(strategy.StrategyId)?.Identity);

    /// <summary>Revalidates the dated rules for the subset already identified as technical.</summary>
    private static void RequireScreenForTechnicalStrategies(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> technical)
    {
        if (technical.Count == 0) return;
        var (_, start, end) = ResolveWindow(run.TimeWindow);
        HistoricalScreenAdmission.RequireFrozenScreen(run, technical, start, end);
    }

    // Reject a live membership request before resolving warmup or reading a provider in a local-only run.
    private void RequireLocalUniverseResolved(BacktestRunConfig run, PreparedMarketDataRequestReference? reference = null)
    {
        if (run.Universe is { IsHistoricalScreener: true, UsesFinvizScreen: true } &&
            UseLocalReplayInputs(run, reference))
            throw new InvalidDataException("A local-only backtest requires a captured universe; it cannot fetch Finviz membership.");
    }

    /// <summary>
    /// The failed stock work items that withhold a daily run's economics. A research-screen run (whole market) does not stop
    /// when a stock's data is unavailable for a named reason (<see cref="TradingFlow.Engine.Pipeline.MarketDataUnavailable"/>:
    /// missing or unusable bars, insufficient history): those items are skipped, published and counted. An engine error or a
    /// timeout still stops it. Every other run keeps the existing rule that any failed item withholds the results.
    /// </summary>
    internal static IReadOnlyList<StrategyTickerBacktestBatch> StoppingBatches(BacktestRunConfig run, IReadOnlyList<StrategyTickerBacktestBatch> batches) =>
        batches.Where(batch => !batch.Succeeded && !(run.Universe?.RankedMembership is not null &&
            TradingFlow.Engine.Pipeline.MarketDataUnavailable.IsNamedReason(batch.ErrorMessage))).ToArray();

    /// <summary>
    /// Publishes the run's data gaps beside the results: each skipped stock work item (stock, strategy, reason) with the
    /// skipped stocks counted against the pool and flagged above 5%, each holding closed at its last real close because
    /// its bars never resumed or a split took effect, with the counts. Writes nothing when none of these occurred.
    /// </summary>
    private async Task PublishDataGapsAsync(BacktestRunConfig run, IReadOnlyList<StrategyTickerBacktestBatch> batches,
        IReadOnlyList<StrategyTickerBacktestBatch> stopping, IReadOnlyList<BacktestTrade> portfolioTrades,
        CancellationToken cancellationToken)
    {
        var skipped = batches.Where(batch => !batch.Succeeded && !stopping.Contains(batch)).ToArray();
        var closed = portfolioTrades.Where(trade => trade.ExitReason is ChronologicalBacktestExecutionCoordinator.DataEndedExitReason
            or ChronologicalBacktestExecutionCoordinator.SplitExitReason).ToArray();
        if (skipped.Length == 0 && closed.Length == 0) return;
        var pool = run.Tickers.Count;
        var skippedStocks = skipped.Select(batch => batch.Ticker).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var skippedPct = pool == 0 ? 0m : Decimal.Round(skippedStocks * 100m / pool, 4);
        var payload = new
        {
            runName = run.RunName, poolStocks = pool, skippedStocks, skippedStocksPct = skippedPct,
            skippedAboveFivePercent = skippedPct > 5m, skippedStockWorkItems = skipped.Length,
            dataEndedLastCloseExits = closed.Count(trade => trade.ExitReason == ChronologicalBacktestExecutionCoordinator.DataEndedExitReason),
            splitExitsBeforeExDate = closed.Count(trade => trade.ExitReason == ChronologicalBacktestExecutionCoordinator.SplitExitReason),
            items = skipped.OrderBy(batch => batch.Ticker, StringComparer.Ordinal)
                .Select(batch => new { ticker = batch.Ticker, strategyId = batch.StrategyId, reason = batch.ErrorMessage }).ToArray(),
            forcedExits = closed.Select(trade => new { ticker = trade.Ticker, strategyId = trade.StrategyId, reason = trade.ExitReason,
                candidateId = trade.CandidateId, lastCloseUtc = trade.ExitTimestamp, exitPrice = trade.ExitPrice }).ToArray()
        };
        await _artifactWriter.WriteTextAsync(Path.Combine(run.ResultsRoot, "evidence", $"{run.RunName}-data-gaps.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            }), cancellationToken);
    }

    private static string ResolveDailyTimeframe(BacktestRunConfig run)
    {
        return run.Intervals.FirstOrDefault(interval =>
            interval.Equals("1d", StringComparison.OrdinalIgnoreCase) ||
            interval.Equals("1day", StringComparison.OrdinalIgnoreCase) ||
            interval.Equals("1D", StringComparison.Ordinal)) ?? "1d";
    }

    // Broad candidate pool from a Finviz Elite screener export. Intended for structural/liquidity
    // screens (price, volume, market cap, sector) so the pool is not hand-picked. Note: Finviz
    // returns a current screen with no as-of, so for historical backtests this carries delisting
    // survivorship at the candidate level; the no-lookahead screen still governs selection.
    private async Task<IReadOnlyList<string>> ResolveFinvizCandidatePoolAsync(
        UniverseConfig universe,
        CancellationToken cancellationToken)
    {
        if (String.IsNullOrWhiteSpace(universe.CandidateScreenerQuery))
        {
            throw new InvalidOperationException(
                "universe.candidate_source=finviz requires universe.candidate_screener_query (a Finviz screener URL or filter string).");
        }

        using var httpClient = new HttpClient();
        using var client = new TradingFlow.Finviz.FinvizClient(
            httpClient,
            TradingFlow.Finviz.FinvizOptions.CreateDefault() with
            {
                AuthToken = Environment.GetEnvironmentVariable("FINVIZ_API_KEY") ?? String.Empty
            },
            RequireRawArchiveWriter());

        var tickers = await client.GetScreenerTickersAsync(universe.CandidateScreenerQuery, cancellationToken);
        if (tickers.Count == 0)
        {
            throw new InvalidOperationException(
                "Finviz screener returned zero candidates. Check universe.candidate_screener_query and FINVIZ_API_KEY.");
        }

        return tickers;
    }

    /// <summary>
    /// For a saved plan's fixed stock list with daily eligibility rules: decides, for every session in the window, which
    /// stocks qualified using only completed earlier sessions. The stock
    /// list itself is unchanged; trades on a day a stock did not qualify are refused as universe_membership_missing.
    /// Publishes each stock's eligible days with the run results so every refusal can be checked.
    /// </summary>
    private async Task<(UniverseMembership Membership, DateOnly? FirstSession)> ResolveDailyEligibilityAsync(BacktestRunConfig run, UniverseConfig universe,
        bool technical, CancellationToken cancellationToken, IProgress<BacktestProgress>? progress)
    {
        var (_, evaluationStart, windowEnd) = ResolveWindow(run.TimeWindow);
        universe.DailyEligibility!.RequireKnownBeforeEntry();
        if (universe.DailyRanking is not null)
            throw new InvalidOperationException(TradingFlow.Domain.Market.DailyRankingRules.KnownAfterDailyEntryMessage);
        progress?.Report(BacktestProgress.StageOnly("resolving_universe",
            $"Checking each stock's daily eligibility from earlier sessions, {evaluationStart:yyyy-MM-dd} to {windowEnd:yyyy-MM-dd}."));
        var provider = CreateProvider(run);
        if (technical) HistoricalScreenAdmission.RequireRawSip(provider);
        var screener = new TradingFlow.Engine.Universe.HistoricalScreenerUniverseProvider(provider);
        var membership = await screener.ResolveMembershipAsync(new UniverseRequest(run.Tickers,
            universe with { Candidates = [] }, evaluationStart, ResolveDailyTimeframe(run), windowEnd), cancellationToken);
        var eligibleDays = run.Tickers.ToDictionary(ticker => ticker, ticker => membership.EligibleDays(ticker)
            .Select(day => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray(), StringComparer.OrdinalIgnoreCase);
        var payload = new { runName = run.RunName, rule = universe.DailyEligibility, eligibleDays };
        await _artifactWriter.WriteTextAsync(Path.Combine(run.ResultsRoot, "universe", $"{run.RunName}-daily-eligibility.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                // Price basis is published as prior_close / session_open, the same spelling as the run settings.
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
            }), cancellationToken);
        var (firstSession, _) = ReportMembership("Daily eligibility", eligibleDays.Values, progress);
        return (membership, firstSession);
    }

    /// <summary>
    /// For a research-screen plan: reads each session's members from the screen's published eligible list instead of
    /// recomputing them, after re-checking the manifest SHA-256 frozen in the run settings and every output fingerprint. Publishes
    /// each stock's member days with the manifest and membership-list fingerprints.
    /// </summary>
    private async Task<(UniverseMembership Membership, string Name, string ManifestSha256, DateOnly? FirstSession, int QualifiedCount)> ResolveRankedMembershipAsync(
        BacktestRunConfig run, RankedMembershipReference ranked,
        IReadOnlyList<StrategyDefinition> strategies, bool technical, CancellationToken cancellationToken, IProgress<BacktestProgress>? progress)
    {
        var screen = TradingFlow.Engine.Universe.PublishedResearchScreen.Read(Path.GetDirectoryName(Path.GetFullPath(ranked.ManifestPath))!,
            ranked.ManifestSha256, verifyHistoricalMembership: technical);
        RequireMembershipKnownBeforeEntry(screen);
        RequireSplitLookbackCoversStrategies(screen, strategies.Where(strategy =>
            ExecutionRules.IsAsTradedResearchTiming(ResolveRuntimeStrategy(strategy).AdmissionProfile.ExecutionTimingPolicy)));
        var (_, evaluationStart, windowEnd) = ResolveWindow(run.TimeWindow);
        var membership = screen.ToMembership(NewYorkDate(evaluationStart), NewYorkDate(windowEnd.AddTicks(-1)));
        if (technical)
        {
            var approvedTickers = run.Tickers.ToHashSet(StringComparer.OrdinalIgnoreCase);
            membership = membership.RestrictTo(approvedTickers);
        }
        if (run.Universe?.RetrospectiveSubset is { } subset)
        {
            var selected = subset.ReadSymbols().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (run.Tickers.Any(ticker => !selected.Contains(ticker)))
                throw new InvalidDataException("A retrospective run contains a ticker outside its hash-bound cohort.");
            membership = membership.RestrictTo(selected);
            await _artifactWriter.WriteTextAsync(Path.Combine(run.ResultsRoot, "universe", $"{run.RunName}-retrospective-subset.json"),
                JsonSerializer.Serialize(new { diagnosticOnly = true, historicalCapitalizationUnproved = true,
                    originalScreenManifestSha256 = screen.ManifestSha256, originalRankedListSha256 = screen.RankedListSha256,
                    subset, effectiveTickers = run.Tickers }, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        }
        var eligibleDays = run.Tickers.ToDictionary(ticker => ticker, ticker => membership.EligibleDays(ticker)
            .Select(day => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray(), StringComparer.OrdinalIgnoreCase);
        var vixSnapshot = screen.Manifest.Outputs.ContainsKey(TradingFlow.Engine.Universe.ResearchScreenManifest.FredVixFileName)
            ? TradingFlow.Engine.Universe.PublishedResearchScreen.ReadFrozenVix(screen.Folder, screen.ManifestSha256)
            : null;
        object payload = vixSnapshot is null
            ? new
            {
                runName = run.RunName, researchScreen = screen.Name, manifestSha256 = screen.ManifestSha256, rankedListSha256 = screen.RankedListSha256,
                rules = new { screen.Manifest.ScreenRules, screen.Manifest.RankingRules }, issuerIdentityBasis = screen.Manifest.IssuerIdentityBasis,
                exclusionsFile = "ranked-daily-exclusions.csv (in the research screen, identified by the manifest SHA-256)",
                eligibleDays
            }
            : new
            {
                runName = run.RunName, researchScreen = screen.Name, manifestSha256 = screen.ManifestSha256, rankedListSha256 = screen.RankedListSha256,
                rules = new { screen.Manifest.ScreenRules, screen.Manifest.RankingRules }, issuerIdentityBasis = screen.Manifest.IssuerIdentityBasis,
                exclusionsFile = "ranked-daily-exclusions.csv (in the research screen, identified by the manifest SHA-256)",
                eligibleDays,
                frozenVix = new
                {
                    fileName = TradingFlow.Engine.Universe.ResearchScreenManifest.FredVixFileName,
                    sha256 = vixSnapshot.FileSha256,
                    receiptSha256 = vixSnapshot.ReceiptSha256,
                    publishedCloses = vixSnapshot.Closes.Count,
                    firstDate = vixSnapshot.Closes.FirstDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    lastDate = vixSnapshot.Closes.LastDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    protectedCutoffDate = vixSnapshot.ProtectedCutoffDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                }
            };
        await _artifactWriter.WriteTextAsync(Path.Combine(run.ResultsRoot, "universe", $"{run.RunName}-daily-eligibility.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        var (firstSession, qualifiedCount) = ReportMembership($"Research screen {screen.Name}", eligibleDays.Values, progress);
        return (membership, screen.Name, screen.ManifestSha256, firstSession, qualifiedCount);
    }

    /// <summary>Reports the first qualifying New York session and distinguishes an empty selection from unavailable evidence.</summary>
    private static (DateOnly? FirstSession, int QualifiedCount) ReportMembership(string name, IReadOnlyCollection<string[]> eligibleDays,
        IProgress<BacktestProgress>? progress)
    {
        var first = eligibleDays.Where(days => days.Length > 0).Select(days => days[0]).Min(StringComparer.Ordinal);
        var count = eligibleDays.Count(days => days.Length > 0);
        var detail = first is null ? "No selected stocks qualified in this window." : $"First member session {first} New York.";
        progress?.Report(BacktestProgress.StageOnly("resolved_universe",
            $"{name}: {count} of {eligibleDays.Count} selected stocks qualified. {detail}"));
        return (first is null ? null : DateOnly.ParseExact(first, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), count);
    }

    /// <summary>
    /// A ranked list is known only at 09:35 New York, after a daily entry at the open. An eligible list is known before the
    /// open, unless its price rule reads the session's own open, which a daily strategy filling at that open cannot wait for.
    /// </summary>
    private static void RequireMembershipKnownBeforeEntry(TradingFlow.Engine.Universe.PublishedResearchScreen screen)
    {
        if (screen.IsRanked)
            throw new InvalidOperationException(TradingFlow.Domain.Market.DailyRankingRules.KnownAfterDailyEntryMessage);
        if (screen.Manifest.ScreenRules.PriceBasis == "session_open")
            throw new InvalidOperationException($"Research screen '{screen.Name}' compares each session's own open, which a daily strategy filling at " +
                "that open cannot know; publish the screen with --price-basis prior_close.");
    }

    /// <summary>
    /// Split ex-dates a research-screen daily run closes holdings before: read from the frozen corporate-actions dataset
    /// (providers.evidence_catalog.corporate_actions_dataset) when any strategy reads as-traded prices. A run that is not a
    /// research screen, or whose strategies read split-adjusted prices, needs none. Refuses an as-traded research-screen run
    /// whose provider cannot list splits, because a split during a hold would otherwise be booked as a price move.
    /// </summary>
    internal async Task<IReadOnlySet<(string Symbol, DateOnly ExDate)>> ResearchScreenSplitExDatesAsync(BacktestRunConfig run,
        IReadOnlyList<StrategyDefinition> strategies, CancellationToken cancellationToken)
    {
        if (run.Universe?.RankedMembership is null || !strategies.Any(strategy =>
                ExecutionRules.IsAsTradedResearchTiming(ResolveRuntimeStrategy(strategy).AdmissionProfile.ExecutionTimingPolicy)))
            return new HashSet<(string, DateOnly)>();
        // Prefer an explicitly injected split provider (matching LoadListingExchangesAsync); normal prepared/cache-only
        // runs leave marketDataProviderFactory null and still open OpenFrozenCatalog(run) offline with zero network.
        var injected = marketDataProviderFactory?.Invoke(run);
        try
        {
            var splits = injected as IShareSplitProvider ?? OpenFrozenCatalog(run);
            if (splits is null)
                throw new InvalidOperationException("An as-traded research-screen run needs a provider that lists splits " +
                    "(providers.evidence_catalog with corporate_actions_dataset).");
            return (await splits.LoadShareSplitsAsync(cancellationToken))
                .SelectMany(pair => pair.Value.Select(split => (pair.Key.ToUpperInvariant(), split.ExDate))).ToHashSet();
        }
        finally
        {
            (injected as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// An as-traded strategy reads unadjusted prices, so an eligible-list screen must have left out every stock-day whose
    /// look-back holds a split for at least as many sessions as the strategy's longest indicator reads; otherwise its SMA200
    /// would mix two share bases.
    /// </summary>
    internal static void RequireSplitLookbackCoversStrategies(TradingFlow.Engine.Universe.PublishedResearchScreen screen,
        IEnumerable<StrategyDefinition> asTradedStrategies)
    {
        foreach (var strategy in asTradedStrategies)
        {
            var required = LongestIndicatorLookback(strategy);
            if ((screen.Manifest.SplitRule?.LookbackSessions ?? 0) < required)
                throw new InvalidOperationException($"Research screen '{screen.Name}' left out split stock-days for a look-back of " +
                    $"{screen.Manifest.SplitRule?.LookbackSessions?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no"} sessions; " +
                    $"{strategy.StrategyName} reads {required} sessions of as-traded prices. Publish the screen with --exclude-split-lookback {required}.");
        }
    }

    /// <summary>
    /// The longest number of daily sessions a strategy's entry indicators read: SMA200, SMA50 (plus rising or pullback
    /// look-back), EMA21 pullback look-back, Bollinger squeeze/stretch look-back, 20-session opening-range volume
    /// baseline, VCP base, O'Neil base search plus prior uptrend (196 by default), the 50-day floor exit's average and
    /// prior 50-session volume (51), confluence EMA, technical factor completed bars (for example 210 for the ETF trend
    /// average), 100 when the stop and targets of a next-day order stand on Wilder's ATR, which forgets a false range of a split only slowly, or 20.
    /// </summary>
    internal static int LongestIndicatorLookback(StrategyDefinition strategy) => new[]
    {
        strategy.EntryRules.MinPriceVs52WeekLowPct is not null || strategy.EntryRules.MaxPriceVs52WeekHighPct is not null ? 252 : 0,
        strategy.EntryRules.Sma200RisingLookbackBars > 0 ? 200 + strategy.EntryRules.Sma200RisingLookbackBars : 0,
        strategy.EntryRules.RequirePriceAboveSma200 || strategy.EntryRules.RequirePriceAboveSma200Daily ? 200 : 0,
        strategy.EntryRules.RequirePriceAboveSma50 ||
            strategy.EntryRules.RequirePullbackLowAboveSma50 ||
            strategy.EntryRules.RequireSma20AboveSma50 ||
            strategy.EntryRules.Sma50RisingLookbackBars > 0 ||
            strategy.EntryRules.RequirePriceBelowSma50ForShort ||
            strategy.EntryRules.Sma50FallingLookbackBars > 0
            ? 50 + Math.Max(
                Math.Max(Math.Max(0, strategy.EntryRules.Sma50RisingLookbackBars), Math.Max(0, strategy.EntryRules.Sma50FallingLookbackBars)),
                Math.Max(0, strategy.EntryRules.PullbackLookbackBars))
            : 0,
        strategy.EntryRules.PullbackLookbackBars > 0 ? 21 + strategy.EntryRules.PullbackLookbackBars : 0,
        strategy.EntryRules.BollingerSqueezeLookbackBars > 0 ? strategy.EntryRules.BollingerSqueezeLookbackBars + 20 : 0,
        strategy.EntryRules.EnableLowerBollingerStretch ? 20 + Math.Max(0, strategy.EntryRules.ReversionStretchLookbackBars) : 0,
        strategy.EntryRules.OpeningRangeMinutes > 0 ? 21 : 0,
        strategy.EntryRules.VcpContraction is { } vcp ? Math.Max(vcp.BaseLookbackBars, 50) + 1 : 0,
        strategy.EntryRules.OneilBase is { } oneil ? oneil.RequiredHistoryBars : 0,
        strategy.ExitRules.ExitOnCloseBelowSma50 ? 51 : 0,
        strategy.Confluence.Enabled ? strategy.Confluence.EmaPeriod : 0,
        strategy.Execution.NextDayStopOrder is not null ? 100 : 0,
        20
    }.Max();

    /// <summary>The New York calendar date of an instant.</summary>
    private static DateOnly NewYorkDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).DateTime);

    private async Task PersistUniverseSnapshotAsync(
        BacktestRunConfig run,
        UniverseResolution resolution,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(run.ResultsRoot, "universe");
        var path = Path.Combine(directory, $"{resolution.AsOfDate:yyyyMMdd}-{run.RunName}.json");
        var payload = new
        {
            runName = run.RunName,
            asOfDate = resolution.AsOfDate.ToString("yyyy-MM-dd"),
            source = resolution.Source,
            rule = run.Universe,
            selected = resolution.Selected,
            rejections = resolution.Rejections
        };
        await _artifactWriter.WriteTextAsync(
            path,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken);
    }

    /// <summary>
    /// The universe and regime evidence of one decision: the stock's membership on the session the decision trades in (see
    /// EligibilitySession) and the strategy's regime calendar at the decision time (static universe / no regime gate when absent).
    /// </summary>
    private (StrategyEligibilityEvidence Universe, StrategyEligibilityEvidence Regime) EligibilityEvidence(string ticker,
        StrategyDefinition strategy, DateTimeOffset decisionTime, UniverseMembership? universeMembership, RegimeCalendar? regimeCalendar)
    {
        var eligibilityDay = EligibilitySession(decisionTime);
        var universeEligible = universeMembership is null || universeMembership.IsMember(ticker, eligibilityDay);
        // Per stock: the benchmark, optional Nasdaq home-market, and optional VIX sizing evaluated once; the reason names the part that failed.
        var regimeDecision = regimeCalendar is null
            ? RegimeEntryDecision.Allowed
            : regimeCalendar.EntryDecisionFor(decisionTime, ticker);
        var regimeRejection = regimeDecision.Rejection;
        var regimeEligible = regimeRejection is null;
        var universe = new StrategyEligibilityEvidence(universeEligible,
            universeMembership is null ? "static_run_universe" : "historical_universe_membership",
            $"{ticker}:{eligibilityDay:yyyy-MM-dd}", decisionTime,
            System.Text.Json.JsonSerializer.Serialize(new { Ticker = ticker, eligibilityDay, universeEligible }));
        var regimeEvidenceJson = regimeCalendar is { UsesVix: true }
            ? System.Text.Json.JsonSerializer.Serialize(new { strategy.StrategyId, eligibilityDay, regimeEligible, regimeRejection, vix = regimeDecision.Vix, riskScale = regimeDecision.RiskScale })
            : System.Text.Json.JsonSerializer.Serialize(new { strategy.StrategyId, eligibilityDay, regimeEligible, regimeRejection });
        var regime = new StrategyEligibilityEvidence(regimeEligible,
            regimeCalendar is null ? "strategy_has_no_regime_gate" : "historical_regime_calendar",
            $"{strategy.StrategyId}:{eligibilityDay:yyyy-MM-dd}", decisionTime,
            regimeEvidenceJson);
        return (universe, regime);
    }

    /// <summary>
    /// Refuses, before any data work, settings a run would otherwise ignore: the same-open swap and marked-equity settings
    /// are applied only by the default daily replay's admission.
    /// </summary>
    private static void RequireSwapSettingsSupported(BacktestRunConfig run)
    {
        if ((run.Portfolio.SameOpenExitsReleaseCapacity || run.Portfolio.SizeFromMarkedEquity) && run.Engine.ExecutionReplayPolicyId is not null)
            throw new InvalidOperationException(
                "portfolio.same_open_exits_release_capacity and portfolio.size_from_marked_equity apply only to the default daily replay.");
    }

    /// <summary>
    /// The session whose list membership governs a decision: the New York date of the decision time, moved to the calendar's
    /// next trading session when that date is a weekend or holiday. A daily bar's decision time is the following midnight, so
    /// a Friday close is judged on Monday's list (the session it fills in), not on a Saturday the list never contains. Without
    /// an exchange calendar, or for a date the calendar does not cover, the date itself is used.
    /// </summary>
    private DateOnly EligibilitySession(DateTimeOffset decisionTime)
    {
        var day = ExchangeSessionCalendar.SessionDate(decisionTime);
        return candidateSessionSchedules is { } calendar && calendar.TryGetValue(day, out var schedule) && !schedule.IsTradingDay
            ? ExchangeSessionCalendar.NextTradingSession(calendar, day)
            : day;
    }
}
