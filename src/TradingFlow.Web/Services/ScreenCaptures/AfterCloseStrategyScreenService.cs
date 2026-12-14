using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;

namespace TradingFlow.Web.Services.ScreenCaptures;

/// <summary>
/// Orchestrates the after-close two-stage strategy-specific screening pipeline:
/// (1) resolves source (last completed close) and target (next trading session) strictly from the exchange calendar,
///     refusing intraday captures while regular trading is open or invalid/premature explicit targets without poisoning SQLite,
/// (2) fetches ONE archived Finviz Elite v=152 broad liquid snapshot and computes causal T-1 market breadth,
/// (3) applies each strategy profile's strictly-looser Finviz pre-filter and verifies candidates on completed raw
///     Alpaca SIP daily bars anchored to SourceSessionDate with freshness &amp; comparable 3-window RS validation, and
/// (4) seals per-strategy candidate lists, profile hashes, completion time, and partial/failure states in SQLite.
/// </summary>
public sealed class AfterCloseStrategyScreenService(
    ProjectPaths paths,
    FinvizClient finvizClient,
    PaperRuntimeFactory runtimeFactory,
    IAfterCloseScreenStore store,
    IPreparationCalendar calendar,
    TimeProvider clock,
    ILogger<AfterCloseStrategyScreenService> logger) : IDisposable
{
    public const string DefaultCatalogRelativePath = "configs/paper/strategy-screening-profiles.json";
    private readonly SemaphoreSlim runLock = new(1, 1);

    // Optional test seams (null in production) allowing deterministic offline tests of refusal/failure/freshness paths.
    internal Func<string, CancellationToken, Task<FinvizBroadSnapshot>>? FinvizFetcherOverride { get; init; }
    internal Func<IReadOnlyList<string>, DateOnly, DateTimeOffset, CancellationToken, Task<Dictionary<string, IReadOnlyList<OhlcvBar>>>>? AlpacaFetcherOverride { get; init; }

    /// <summary>Loads the latest sealed after-close snapshot for operator inspection on /Paper.</summary>
    public Task<SealedAfterCloseScreen?> GetLatestAsync(CancellationToken cancellationToken = default) =>
        store.LoadLatestAsync(cancellationToken);

    /// <summary>Loads the sealed after-close snapshot targeting a specific New York trading session.</summary>
    public Task<SealedAfterCloseScreen?> GetForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default) =>
        store.LoadForSessionAsync(targetSessionDate, cancellationToken);

    /// <summary>
    /// Executes one after-close Finviz + raw Alpaca strategy-specific screen pass and seals the outcome in SQLite.
    /// Pre-fetch refusals (intraday open session, unavailable calendar, invalid target) return Status="refused" without
    /// overwriting SQLite; provider failures never shadow an already-usable snapshot for the same target session.
    /// </summary>
    public async Task<SealedAfterCloseScreen> RunAfterCloseAsync(
        DateOnly? explicitTargetSessionDate = null,
        CancellationToken cancellationToken = default)
    {
        await runLock.WaitAsync(cancellationToken);
        try
        {
            var startedAtUtc = clock.GetUtcNow();
            var runId = Guid.NewGuid();
            DateOnly sourceSession;
            DateOnly targetSession;

            try
            {
                (sourceSession, targetSession) = await ResolveSessionBoundsAsync(startedAtUtc, explicitTargetSessionDate, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var fallbackTarget = explicitTargetSessionDate
                    ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startedAtUtc, VixRegime.NewYorkTimeZone).DateTime);
                logger.LogWarning(ex, "After-close strategy screen refused before provider fetch for target session {TargetSession}.", fallbackTarget);
                // Do not persist pre-fetch refusals so they can never shadow an existing sealed snapshot in SQLite.
                return new SealedAfterCloseScreen(
                    runId, fallbackTarget, startedAtUtc, "refused", ex.Message,
                    null, null, 0, null, Array.Empty<ProfileScreenOutcome>(),
                    SourceSessionDate: null, CompletedAtUtc: clock.GetUtcNow());
            }

            return await ExecuteAndSealCaptureAsync(runId, sourceSession, targetSession, startedAtUtc, cancellationToken);
        }
        finally
        {
            runLock.Release();
        }
    }

    // Executes Finviz fetch, raw Alpaca bar verification, freshness checks, and atomic SQLite publication without
    // letting a transient retry failure overwrite an already-usable sealed snapshot for targetSession.
    private async Task<SealedAfterCloseScreen> ExecuteAndSealCaptureAsync(
        Guid runId,
        DateOnly sourceSession,
        DateOnly targetSession,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        var catalogPath = paths.ResolveRepositoryPath(DefaultCatalogRelativePath);
        try
        {
            var catalog = StrategyScreeningCatalog.Load(catalogPath);
            var (finvizSnapshot, candidates, breadth) = await FetchAndValidateFinvizAsync(catalog, targetSession, cancellationToken);

            var preFilteredByProfile = new Dictionary<string, IReadOnlyList<RankedScreenCandidate>>(StringComparer.OrdinalIgnoreCase);
            var unionTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in catalog.Profiles)
            {
                var pre = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(candidates, catalog.BreadthBase, profile.FinvizPreFilter);
                preFilteredByProfile[profile.ProfileId] = pre;
                foreach (var item in pre) unionTickers.Add(item.Ticker);
            }

            var alpacaBarsByTicker = await FetchAndValidateAlpacaBarsAsync(
                unionTickers.OrderBy(t => t, StringComparer.Ordinal).ToArray(),
                sourceSession,
                startedAtUtc,
                cancellationToken);

            var outcomes = EvaluateProfiles(catalog, candidates, preFilteredByProfile, alpacaBarsByTicker, sourceSession);
            var (runStatus, runFailureReason) = ComputeRunStatus(outcomes);
            var completedAtUtc = clock.GetUtcNow();

            var sealedRun = new SealedAfterCloseScreen(
                runId,
                targetSession,
                startedAtUtc,
                runStatus,
                runFailureReason,
                finvizSnapshot.RawReference,
                finvizSnapshot.PayloadSha256,
                finvizSnapshot.Rows.Count,
                breadth,
                outcomes,
                SourceSessionDate: sourceSession,
                CompletedAtUtc: completedAtUtc);

            await SaveWithoutShadowingUsableAsync(sealedRun, cancellationToken);
            logger.LogInformation(
                "Sealed after-close strategy screen {RunId} (status={Status}, source={SourceSession}, target={TargetSession}): FinvizRows={Rows}, UnionTickers={Union}, Breadth={BreadthPct}% ({Above50}/{Liquid}), Profiles={Profiles}.",
                runId, runStatus, sourceSession, targetSession, finvizSnapshot.Rows.Count, unionTickers.Count,
                breadth.PctAboveSma50, breadth.AboveSma50Count, breadth.LiquidCount,
                String.Join(", ", outcomes.Select(o => $"{o.ProfileId}:{o.Status}:{o.FinvizPreFilterCount}->{o.AlpacaVerifiedCount}")));
            return sealedRun;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "After-close strategy screen failed for source={SourceSession}, target={TargetSession}.", sourceSession, targetSession);
            var failedRun = new SealedAfterCloseScreen(
                runId, targetSession, startedAtUtc, "failed", ex.Message,
                null, null, 0, null, Array.Empty<ProfileScreenOutcome>(),
                SourceSessionDate: sourceSession, CompletedAtUtc: clock.GetUtcNow());
            await SaveWithoutShadowingUsableAsync(failedRun, cancellationToken);
            return failedRun;
        }
    }

    // Fetches and validates the single Finviz broad liquid snapshot, rejecting empty or zero-liquid exports.
    private async Task<(FinvizBroadSnapshot Snapshot, BroadSnapshotCandidate[] Candidates, MarketBreadthObservation Breadth)>
        FetchAndValidateFinvizAsync(StrategyScreeningCatalog catalog, DateOnly targetSession, CancellationToken cancellationToken)
    {
        var snapshot = FinvizFetcherOverride is not null
            ? await FinvizFetcherOverride(catalog.BroadFinvizQuery, cancellationToken)
            : await finvizClient.GetBroadLiquidSnapshotAsync(catalog.BroadFinvizQuery, cancellationToken);

        if (snapshot.Rows.Count == 0)
        {
            throw new InvalidOperationException("Finviz broad liquid snapshot returned zero rows; withholding all profiles.");
        }

        var candidates = snapshot.Rows.Select(r => new BroadSnapshotCandidate(
            r.Ticker, r.MarketCapMillions, r.Price, r.AverageDollarVolume, r.VolatilityWeekPct,
            r.Sma50Pct, r.Sma200Pct, r.High52WPct, r.Low52WPct, r.RsProxyScore)).ToArray();

        var breadth = AfterCloseScreenEvaluator.ComputeBroadMarketBreadth(candidates, targetSession, catalog.BreadthBase);
        if (breadth.LiquidCount == 0)
        {
            throw new InvalidOperationException("Finviz broad liquid snapshot contained zero liquid stocks matching breadth base rules; export appears malformed or incomplete.");
        }

        return (snapshot, candidates, breadth);
    }

    // Fetches completed raw Alpaca SIP daily bars anchored to sourceSession and verifies that bars actually settled
    // through sourceSession so stale T-2 bars can never be sealed as sourceSession.
    private async Task<Dictionary<string, IReadOnlyList<OhlcvBar>>> FetchAndValidateAlpacaBarsAsync(
        IReadOnlyList<string> unionTickers,
        DateOnly sourceSession,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (unionTickers.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);
        }

        var barsByTicker = AlpacaFetcherOverride is not null
            ? await AlpacaFetcherOverride(unionTickers, sourceSession, nowUtc, cancellationToken)
            : await FetchCompletedPriorDailyBarsAsync(unionTickers, sourceSession, nowUtc, cancellationToken);

        if (barsByTicker.Count == 0)
        {
            throw new InvalidOperationException(
                $"Alpaca SIP raw daily bars returned zero symbols for all {unionTickers.Count} pre-filtered candidates through {sourceSession:yyyy-MM-dd}; withholding all profiles.");
        }

        DateOnly? latestBarDate = null;
        foreach (var series in barsByTicker.Values)
        {
            if (series.Count == 0) continue;
            var d = ToNewYorkDate(series[^1].Timestamp);
            if (latestBarDate is null || d > latestBarDate.Value) latestBarDate = d;
        }

        if (latestBarDate is null || latestBarDate.Value < sourceSession)
        {
            throw new InvalidOperationException(
                $"Alpaca SIP daily bars have not settled for {sourceSession:yyyy-MM-dd} yet (latest bar date returned: {latestBarDate?.ToString("yyyy-MM-dd") ?? "none"}); withholding all profiles.");
        }

        return barsByTicker;
    }

    // Evaluates each profile against completed raw Alpaca bars, verifying per-profile settled-bar coverage and using
    // comparable 3-window RS math against Finviz's broad 3-window RS percentile floor.
    private static List<ProfileScreenOutcome> EvaluateProfiles(
        StrategyScreeningCatalog catalog,
        BroadSnapshotCandidate[] candidates,
        IReadOnlyDictionary<string, IReadOnlyList<RankedScreenCandidate>> preFilteredByProfile,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> alpacaBarsByTicker,
        DateOnly sourceSession)
    {
        var outcomes = new List<ProfileScreenOutcome>(catalog.Profiles.Count);
        foreach (var profile in catalog.Profiles)
        {
            var pre = preFilteredByProfile[profile.ProfileId];
            var profileHash = profile.ComputeProfileHash();

            // Guard against partial Alpaca outages misclassifying missing bars as a verified-empty screen.
            if (pre.Count > 0 && !HasAnySettledBarForSession(pre, alpacaBarsByTicker, sourceSession))
            {
                outcomes.Add(new ProfileScreenOutcome(
                    profile.ProfileId,
                    profile.Strategies,
                    pre.Count,
                    0,
                    Array.Empty<RankedScreenCandidate>(),
                    Status: "failed",
                    FailureReason: $"Alpaca SIP returned no settled daily bars on {sourceSession:yyyy-MM-dd} for any of the {pre.Count} pre-filtered candidate(s) in this profile.",
                    ProfileHash: profileHash));
                continue;
            }

            if (profile.AlpacaScreen.RankBy == ResearchScreenLiquidityTier.MinerviniRs &&
                profile.AlpacaScreen.MinBroadPercentile is { } minPct)
            {
                var rsFloor = AfterCloseScreenEvaluator.ComputeBroadRsFloor(candidates, catalog.BreadthBase, minPct);
                if (rsFloor is null)
                {
                    outcomes.Add(new ProfileScreenOutcome(
                        profile.ProfileId,
                        profile.Strategies,
                        pre.Count,
                        0,
                        Array.Empty<RankedScreenCandidate>(),
                        Status: "failed",
                        FailureReason: "Broad-market 3-window RS baseline was empty; profile withheld.",
                        ProfileHash: profileHash));
                    continue;
                }

                var verified = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
                    profile.AlpacaScreen,
                    pre.Select(p => p.Ticker).ToArray(),
                    alpacaBarsByTicker,
                    rsFloor.Value,
                    useThreeWindowRsBaseline: true);

                outcomes.Add(new ProfileScreenOutcome(
                    profile.ProfileId,
                    profile.Strategies,
                    pre.Count,
                    verified.Count,
                    verified,
                    Status: "succeeded",
                    FailureReason: null,
                    ProfileHash: profileHash));
            }
            else
            {
                var verified = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
                    profile.AlpacaScreen,
                    pre.Select(p => p.Ticker).ToArray(),
                    alpacaBarsByTicker);

                outcomes.Add(new ProfileScreenOutcome(
                    profile.ProfileId,
                    profile.Strategies,
                    pre.Count,
                    verified.Count,
                    verified,
                    Status: "succeeded",
                    FailureReason: null,
                    ProfileHash: profileHash));
            }
        }

        return outcomes;
    }

    // Checks that at least one pre-filtered ticker in a profile has a settled daily bar on sourceSession.
    private static bool HasAnySettledBarForSession(
        IReadOnlyList<RankedScreenCandidate> preFiltered,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> alpacaBarsByTicker,
        DateOnly sourceSession)
    {
        foreach (var candidate in preFiltered)
        {
            if (alpacaBarsByTicker.TryGetValue(candidate.Ticker, out var bars) &&
                bars.Count > 0 &&
                ToNewYorkDate(bars[^1].Timestamp) == sourceSession)
            {
                return true;
            }
        }
        return false;
    }

    // Derives top-level run status ("succeeded", "partial", or "failed") from per-profile verification outcomes.
    private static (string Status, string? FailureReason) ComputeRunStatus(IReadOnlyList<ProfileScreenOutcome> outcomes)
    {
        var failed = outcomes.Where(o => !o.IsUsable).ToArray();
        if (failed.Length == 0)
        {
            return ("succeeded", null);
        }

        var failedIds = String.Join(", ", failed.Select(f => f.ProfileId));
        if (failed.Length == outcomes.Count)
        {
            return ("failed", $"All screening profiles failed verification: {failedIds}.");
        }

        return ("partial", $"Withheld failed profile(s): {failedIds}.");
    }

    // Persists the snapshot unless a failed or degraded partial attempt would shadow/downgrade an already-usable
    // or complete post-close snapshot for the same target session.
    private async Task SaveWithoutShadowingUsableAsync(SealedAfterCloseScreen snapshot, CancellationToken cancellationToken)
    {
        var existing = await store.LoadForSessionAsync(snapshot.TargetSessionDate, cancellationToken);
        if (existing is { IsUsable: true })
        {
            var wouldShadowWithFailure = !snapshot.IsUsable;
            var wouldDowngradeComplete = snapshot.SourceSessionDate is { } src &&
                existing.IsPostCloseFor(src, snapshot.TargetSessionDate) &&
                !snapshot.IsPostCloseFor(src, snapshot.TargetSessionDate);
            if (wouldShadowWithFailure || wouldDowngradeComplete)
            {
                logger.LogWarning(
                    "Preserving existing snapshot {ExistingRunId} (status={ExistingStatus}) for target session {TargetSession} rather than shadowing/downgrading with {NewRunId} (status={NewStatus}).",
                    existing.RunId, existing.Status, snapshot.TargetSessionDate, snapshot.RunId, snapshot.Status);
                return;
            }
        }

        await store.SaveAsync(snapshot, cancellationToken);
    }

    // Resolves the last completed trading session (SourceSessionDate) and immediate next trading session (TargetSessionDate)
    // strictly from the authoritative exchange calendar. Refuses open-session intraday captures (to prevent mixing live
    // intraday Finviz quotes with prior-close Alpaca bars), calendar outages, non-trading days, and premature/historical targets.
    internal async Task<(DateOnly SourceSessionDate, DateOnly TargetSessionDate)> ResolveSessionBoundsAsync(
        DateTimeOffset nowUtc,
        DateOnly? explicitTargetSessionDate,
        CancellationToken cancellationToken)
    {
        var nyToday = ToNewYorkDate(nowUtc);
        PreparationCalendar cal;
        try
        {
            cal = await calendar.LoadAsync(nyToday.AddDays(-10), nyToday.AddDays(14), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Exchange calendar is unavailable for {nyToday:yyyy-MM-dd}; refusing to guess trading sessions ({ex.Message}).", ex);
        }

        var todaySession = cal.Sessions.FirstOrDefault(s => s.Date == nyToday);
        if (todaySession is { TradingDay: true } && nowUtc >= todaySession.OpenUtc && nowUtc < todaySession.CloseUtc)
        {
            throw new InvalidOperationException(
                $"Regular market session {nyToday:yyyy-MM-dd} is currently open (closes at {todaySession.CloseUtc:HH:mm} UTC); refusing after-close capture until market close so intraday Finviz data cannot contaminate prior-close screening.");
        }

        var latestClosed = cal.Sessions
            .Where(s => s.TradingDay && s.CloseUtc <= nowUtc)
            .OrderByDescending(s => s.Date)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Exchange calendar returned no completed trading session on or before {nyToday:yyyy-MM-dd}.");

        var nextAfterLatestClosed = cal.Sessions
            .Where(s => s.TradingDay && s.Date > latestClosed.Date)
            .OrderBy(s => s.Date)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Exchange calendar returned no trading session after {latestClosed.Date:yyyy-MM-dd}.");

        if (explicitTargetSessionDate is { } requested)
        {
            var requestedSession = cal.Sessions.FirstOrDefault(s => s.Date == requested && s.TradingDay);
            if (requestedSession is null)
            {
                throw new InvalidOperationException(
                    $"Requested target session {requested:yyyy-MM-dd} is not a scheduled trading day in the exchange calendar.");
            }

            if (requested != nextAfterLatestClosed.Date)
            {
                var detail = requested > nextAfterLatestClosed.Date
                    ? "before the prior trading session closes"
                    : "for a historical/already-passed session using live Finviz data";
                throw new InvalidOperationException(
                    $"Cannot capture screen for {requested:yyyy-MM-dd} {detail} (latest completed session is {latestClosed.Date:yyyy-MM-dd}, only eligible target is {nextAfterLatestClosed.Date:yyyy-MM-dd}).");
            }
        }

        return (latestClosed.Date, nextAfterLatestClosed.Date);
    }

    // Fetches 400 calendar days (~270 sessions) of raw as-traded daily SIP bars anchored to sourceSessionDate
    // and keeps strictly completed bars (barDate <= sourceSessionDate).
    private async Task<Dictionary<string, IReadOnlyList<OhlcvBar>>> FetchCompletedPriorDailyBarsAsync(
        IReadOnlyList<string> unionTickers,
        DateOnly sourceSessionDate,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);
        if (unionTickers.Count == 0) return result;

        var provider = runtimeFactory.CreateAlpacaSipProvider();
        var startUtc = new DateTimeOffset(sourceSessionDate.AddDays(-400).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var grouped = new Dictionary<string, List<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);

        const int batchSize = 100;
        for (var offset = 0; offset < unionTickers.Count; offset += batchSize)
        {
            var batch = unionTickers.Skip(offset).Take(batchSize).ToArray();
            await foreach (var bar in provider.GetBarsAsync(batch, ["1d"], startUtc, nowUtc, cancellationToken))
            {
                var barDate = ToNewYorkDate(bar.Timestamp);
                if (barDate > sourceSessionDate) continue;
                if (!grouped.TryGetValue(bar.Ticker, out var list))
                {
                    list = new List<OhlcvBar>(280);
                    grouped[bar.Ticker] = list;
                }
                list.Add(bar);
            }
        }

        foreach (var (ticker, list) in grouped)
        {
            result[ticker] = list.OrderBy(b => b.Timestamp).ToArray();
        }

        return result;
    }

    private static DateOnly ToNewYorkDate(DateTimeOffset utcTimestamp) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcTimestamp, VixRegime.NewYorkTimeZone).DateTime);

    /// <summary>Releases the run serialization gate owned by this service.</summary>
    public void Dispose() => runLock.Dispose();
}

/// <summary>
/// Dedicated background scheduler that runs <see cref="AfterCloseStrategyScreenService"/> once each trading day
/// at 15 minutes after regular market close (16:15 NY on regular sessions, 13:15 NY on early-close sessions).
/// Only skips when all profiles succeeded post-close for (SourceSession=today, TargetSession=nextSession), and applies
/// a 10-minute cooldown after failed attempts so provider outages never cause 1-minute retry storms.
/// </summary>
public sealed class AfterCloseStrategyScreenHostedService(
    AfterCloseStrategyScreenService screenService,
    IAfterCloseScreenStore store,
    IPreparationCalendar calendar,
    FinvizScreenCaptureOptions options,
    TimeProvider clock,
    ILogger<AfterCloseStrategyScreenHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan FailureRetryCooldown = TimeSpan.FromMinutes(10);
    private DateTimeOffset? lastFailedAttemptUtc;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                await TryRunIfDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "After-close strategy screen scheduler pass failed.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Fires once per trading day at CloseUtc + 15m; retries partial/failed runs after FailureRetryCooldown.
    internal async Task<bool> TryRunIfDueAsync(CancellationToken cancellationToken)
    {
        var nowUtc = clock.GetUtcNow();
        var nyToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, VixRegime.NewYorkTimeZone).DateTime);
        var cal = await calendar.LoadAsync(nyToday, nyToday.AddDays(14), cancellationToken);
        var today = cal.Sessions.FirstOrDefault(s => s.Date == nyToday);
        if (today is not { TradingDay: true } || nowUtc < today.CloseUtc.AddMinutes(15))
        {
            return false;
        }

        var nextSession = cal.Sessions
            .Where(s => s.Date > nyToday && s.TradingDay)
            .OrderBy(s => s.Date)
            .FirstOrDefault();
        if (nextSession is null) return false;

        var existing = await store.LoadForSessionAsync(nextSession.Date, cancellationToken);
        if (existing is not null && existing.IsPostCloseFor(today.Date, nextSession.Date))
        {
            lastFailedAttemptUtc = null;
            return false;
        }

        if (lastFailedAttemptUtc is { } lastFail && nowUtc - lastFail < FailureRetryCooldown)
        {
            return false;
        }

        var outcome = await screenService.RunAfterCloseAsync(nextSession.Date, cancellationToken);
        lastFailedAttemptUtc = outcome.IsPostCloseFor(today.Date, nextSession.Date) ? null : nowUtc;
        return true;
    }
}
