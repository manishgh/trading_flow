using TradingFlow.Application.Preparation;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;

namespace TradingFlow.Web.Services.ScreenCaptures;

/// <summary>
/// Orchestrates the after-close two-stage strategy-specific screening pipeline:
/// (1) fetches ONE archived Finviz Elite v=152 broad liquid US stock snapshot, computes causal T-1 market breadth,
/// (2) applies each strategy profile's strictly-looser Finviz pre-filter,
/// (3) fetches 260+ daily Alpaca SIP bars for the union of pre-filtered candidates and runs exact shared
/// <see cref="DailyScreen.Evaluate"/> + 4-quarter Minervini RS verification, and
/// (4) seals the resulting per-strategy candidate lists and breadth observation in SQLite for next-day paper runs.
/// </summary>
public sealed class AfterCloseStrategyScreenService(
    ProjectPaths paths,
    FinvizClient finvizClient,
    PaperRuntimeFactory runtimeFactory,
    IAfterCloseScreenStore store,
    IPreparationCalendar calendar,
    TimeProvider clock,
    ILogger<AfterCloseStrategyScreenService> logger)
{
    public const string DefaultCatalogRelativePath = "configs/paper/strategy-screening-profiles.json";
    private readonly SemaphoreSlim runLock = new(1, 1);

    /// <summary>Loads the latest sealed after-close snapshot for operator inspection on /Paper.</summary>
    public Task<SealedAfterCloseScreen?> GetLatestAsync(CancellationToken cancellationToken = default) =>
        store.LoadLatestAsync(cancellationToken);

    /// <summary>Loads the sealed after-close snapshot targeting a specific New York trading session.</summary>
    public Task<SealedAfterCloseScreen?> GetForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default) =>
        store.LoadForSessionAsync(targetSessionDate, cancellationToken);

    /// <summary>
    /// Executes one full after-close Finviz + Alpaca strategy-specific screen pass and seals the outcome in SQLite.
    /// Fails closed on missing credentials, Finviz errors, or Alpaca bar failures by recording an explicit failed run
    /// rather than reusing stale prior-day candidates.
    /// </summary>
    public async Task<SealedAfterCloseScreen> RunAfterCloseAsync(
        DateOnly? explicitTargetSessionDate = null,
        CancellationToken cancellationToken = default)
    {
        await runLock.WaitAsync(cancellationToken);
        try
        {
            var nowUtc = clock.GetUtcNow();
            var (targetSession, latestCompletedBarDate) = explicitTargetSessionDate is { } explicitDate
                ? (explicitDate, explicitDate.AddDays(-1))
                : await ResolveSessionBoundsAsync(nowUtc, cancellationToken);
            var runId = Guid.NewGuid();
            var catalogPath = paths.ResolveRepositoryPath(DefaultCatalogRelativePath);

            try
            {
                var catalog = StrategyScreeningCatalog.Load(catalogPath);
                var finvizSnapshot = await finvizClient.GetBroadLiquidSnapshotAsync(catalog.BroadFinvizQuery, cancellationToken);
                if (finvizSnapshot.Rows.Count == 0)
                {
                    throw new InvalidOperationException("Finviz broad liquid snapshot returned zero rows.");
                }

                var candidates = finvizSnapshot.Rows.Select(r => new BroadSnapshotCandidate(
                    r.Ticker, r.MarketCapMillions, r.Price, r.AverageDollarVolume, r.VolatilityWeekPct,
                    r.Sma50Pct, r.Sma200Pct, r.High52WPct, r.Low52WPct, r.RsProxyScore)).ToArray();

                var breadth = AfterCloseScreenEvaluator.ComputeBroadMarketBreadth(candidates, targetSession, catalog.BreadthBase);
                var preFilteredByProfile = new Dictionary<string, IReadOnlyList<RankedScreenCandidate>>(StringComparer.OrdinalIgnoreCase);
                var unionTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var profile in catalog.Profiles)
                {
                    var pre = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(candidates, catalog.BreadthBase, profile.FinvizPreFilter);
                    preFilteredByProfile[profile.ProfileId] = pre;
                    foreach (var item in pre) unionTickers.Add(item.Ticker);
                }

                var alpacaBarsByTicker = await FetchCompletedPriorDailyBarsAsync(
                    unionTickers.OrderBy(t => t, StringComparer.Ordinal).ToArray(),
                    latestCompletedBarDate,
                    nowUtc,
                    cancellationToken);

                var broadRsProxyScores = candidates
                    .Where(c => c.Price >= catalog.BreadthBase.MinPrice &&
                                c.AverageDollarVolume >= catalog.BreadthBase.MinAverageDollarVolume &&
                                c.RsProxyScore is not null)
                    .Select(c => c.RsProxyScore!.Value)
                    .OrderBy(v => v)
                    .ToArray();

                var outcomes = new List<ProfileScreenOutcome>(catalog.Profiles.Count);
                foreach (var profile in catalog.Profiles)
                {
                    var pre = preFilteredByProfile[profile.ProfileId];
                    IReadOnlyList<RankedScreenCandidate> verified;
                    if (profile.AlpacaScreen.RankBy == ResearchScreenLiquidityTier.MinerviniRs &&
                        profile.AlpacaScreen.MinBroadPercentile is { } minPct)
                    {
                        // Fail closed when broad-market RS baseline is required but empty.
                        if (broadRsProxyScores.Length == 0)
                        {
                            verified = Array.Empty<RankedScreenCandidate>();
                        }
                        else
                        {
                            var idx = Math.Clamp((int)Math.Floor((double)(minPct / 100m) * (broadRsProxyScores.Length - 1)), 0, broadRsProxyScores.Length - 1);
                            verified = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
                                profile.AlpacaScreen,
                                pre.Select(p => p.Ticker).ToArray(),
                                alpacaBarsByTicker,
                                broadRsProxyScores[idx]);
                        }
                    }
                    else
                    {
                        verified = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
                            profile.AlpacaScreen,
                            pre.Select(p => p.Ticker).ToArray(),
                            alpacaBarsByTicker);
                    }

                    outcomes.Add(new ProfileScreenOutcome(
                        profile.ProfileId,
                        profile.Strategies,
                        pre.Count,
                        verified.Count,
                        verified));
                }

                var sealedRun = new SealedAfterCloseScreen(
                    runId,
                    targetSession,
                    nowUtc,
                    "succeeded",
                    null,
                    finvizSnapshot.RawReference,
                    finvizSnapshot.PayloadSha256,
                    finvizSnapshot.Rows.Count,
                    breadth,
                    outcomes);

                await store.SaveAsync(sealedRun, cancellationToken);
                logger.LogInformation(
                    "Sealed after-close strategy screen {RunId} for session {TargetSession}: FinvizRows={Rows}, UnionTickers={Union}, Breadth={BreadthPct}% ({Above50}/{Liquid}), Profiles={Profiles}.",
                    runId, targetSession, finvizSnapshot.Rows.Count, unionTickers.Count,
                    breadth.PctAboveSma50, breadth.AboveSma50Count, breadth.LiquidCount,
                    String.Join(", ", outcomes.Select(o => $"{o.ProfileId}:{o.FinvizPreFilterCount}->{o.AlpacaVerifiedCount}")));
                return sealedRun;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "After-close strategy screen failed for target session {TargetSession}.", targetSession);
                var failedRun = new SealedAfterCloseScreen(
                    runId, targetSession, nowUtc, "failed", ex.Message,
                    null, null, 0, null, Array.Empty<ProfileScreenOutcome>());
                await store.SaveAsync(failedRun, cancellationToken);
                return failedRun;
            }
        }
        finally
        {
            runLock.Release();
        }
    }

    // Resolves the upcoming NY trading session D and the latest completed daily bar date strictly closed at nowUtc
    // so running manually during intraday hours never leaks an incomplete same-day daily bar.
    private async Task<(DateOnly TargetSession, DateOnly LatestCompletedBarDate)> ResolveSessionBoundsAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var nyNow = TimeZoneInfo.ConvertTime(nowUtc, VixRegime.NewYorkTimeZone);
        var nyToday = DateOnly.FromDateTime(nyNow.DateTime);
        try
        {
            var cal = await calendar.LoadAsync(nyToday.AddDays(-7), nyToday.AddDays(10), cancellationToken);
            var todaySession = cal.Sessions.FirstOrDefault(s => s.Date == nyToday);
            var latestClosed = cal.Sessions
                .Where(s => s.TradingDay && s.CloseUtc <= nowUtc)
                .OrderByDescending(s => s.Date)
                .FirstOrDefault()?.Date ?? nyToday.AddDays(-1);

            if (todaySession is { TradingDay: true } && nowUtc < todaySession.OpenUtc)
            {
                return (nyToday, latestClosed);
            }

            var next = cal.Sessions
                .Where(s => s.Date > nyToday && s.TradingDay)
                .OrderBy(s => s.Date)
                .FirstOrDefault();
            if (next is not null)
            {
                return (next.Date, latestClosed);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not load exchange calendar for after-close target date; falling back to weekday clock.");
        }

        var marketClosedToday = nyToday.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || nyNow.TimeOfDay >= new TimeSpan(16, 0, 0);
        var latestCompletedFallback = marketClosedToday ? nyToday : nyToday.AddDays(-1);
        var targetFallback = nyNow.TimeOfDay < new TimeSpan(9, 30, 0) && nyToday.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            ? nyToday
            : nyToday.AddDays(1);
        while (targetFallback.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            targetFallback = targetFallback.AddDays(1);
        }
        return (targetFallback, latestCompletedFallback);
    }

    // Fetches 400 calendar days (~270 sessions) of daily SIP bars from Alpaca and keeps strictly completed bars (barDate <= latestCompletedBarDate).
    private async Task<Dictionary<string, IReadOnlyList<OhlcvBar>>> FetchCompletedPriorDailyBarsAsync(
        IReadOnlyList<string> unionTickers,
        DateOnly latestCompletedBarDate,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);
        if (unionTickers.Count == 0) return result;

        var provider = runtimeFactory.CreateAlpacaSipProvider();
        try
        {
            var startUtc = nowUtc.AddDays(-400);
            var endUtc = nowUtc;
            var grouped = new Dictionary<string, List<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);

            const int batchSize = 100;
            for (var offset = 0; offset < unionTickers.Count; offset += batchSize)
            {
                var batch = unionTickers.Skip(offset).Take(batchSize).ToArray();
                await foreach (var bar in provider.GetBarsAsync(batch, ["1d"], startUtc, endUtc, cancellationToken))
                {
                    var barDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, VixRegime.NewYorkTimeZone).DateTime);
                    if (barDate > latestCompletedBarDate) continue;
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
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }
}

/// <summary>
/// Dedicated background scheduler that runs <see cref="AfterCloseStrategyScreenService"/> once each trading day
/// at 15 minutes after regular market close (16:15 NY on regular sessions, 13:15 NY on early-close sessions).
/// Decoupled from FinvizScreenCaptureScheduler's 2-minute preset-capture lease so Alpaca multi-bar fetches never race it.
/// </summary>
public sealed class AfterCloseStrategyScreenHostedService(
    AfterCloseStrategyScreenService screenService,
    IAfterCloseScreenStore store,
    IPreparationCalendar calendar,
    FinvizScreenCaptureOptions options,
    TimeProvider clock,
    ILogger<AfterCloseStrategyScreenHostedService> logger) : BackgroundService
{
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

    // Fires once per trading day at CloseUtc + 15m; idempotent via AfterCloseScreenRuns target-session check.
    internal async Task TryRunIfDueAsync(CancellationToken cancellationToken)
    {
        var nowUtc = clock.GetUtcNow();
        var nyToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, VixRegime.NewYorkTimeZone).DateTime);
        var cal = await calendar.LoadAsync(nyToday, nyToday.AddDays(10), cancellationToken);
        var today = cal.Sessions.FirstOrDefault(s => s.Date == nyToday);
        if (today is not { TradingDay: true } || nowUtc < today.CloseUtc.AddMinutes(15))
        {
            return;
        }

        var nextSession = cal.Sessions
            .Where(s => s.Date > nyToday && s.TradingDay)
            .OrderBy(s => s.Date)
            .FirstOrDefault();
        if (nextSession is null) return;

        var existing = await store.LoadForSessionAsync(nextSession.Date, cancellationToken);
        if (existing is { IsUsable: true })
        {
            return;
        }

        await screenService.RunAfterCloseAsync(nextSession.Date, cancellationToken);
    }
}
