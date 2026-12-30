using System.Globalization;
using TradingFlow.Alpaca;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.ScreenCaptures;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;

namespace TradingFlow.Web.Services.ScreenCaptures;

/// <summary>Collects and seals one calendar-bound Finviz and raw SIP screen for the next trading session.</summary>
public sealed partial class AfterCloseStrategyScreenService(
    ProjectPaths paths,
    FinvizClient finvizClient,
    PaperRuntimeFactory runtimeFactory,
    IAfterCloseScreenStore store,
    IPreparationCalendar calendar,
    TimeProvider clock,
    ILogger<AfterCloseStrategyScreenService> logger,
    FinvizScreenCaptureOptions options,
    AlpacaCredentialProvider credentials,
    StrategyArtifactCatalog artifacts) : IAfterCloseScreenVerifier, IDisposable
{
    public const string DefaultCatalogRelativePath = "configs/paper/strategy-screening-profiles.json";
    private const int AlpacaHistoryCalendarDays = 400;
    private static readonly TimeSpan PostCloseDelay = FinvizPlannedSlot.DelayAfterClose;
    private static readonly TimeSpan FailureRetryCooldown = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim runLock = new(1, 1);
    private (DateOnly Target, DateTimeOffset CompletedAt)? lastRetryableAttempt;

    // Test seams exercise the same publication, credential, clock and verification paths without network calls.
    internal Func<string, CancellationToken, Task<FinvizBroadSnapshot>>? FinvizFetcherOverride { get; init; }
    internal Func<IReadOnlyList<string>, DateOnly, DateTimeOffset, CancellationToken, Task<AlpacaScreenInput>>? AlpacaFetcherOverride { get; init; }

    /// <summary>Loads the latest sealed attempt for inspection, including unverified older rows.</summary>
    public Task<SealedAfterCloseScreen?> GetLatestAsync(CancellationToken cancellationToken = default) =>
        store.LoadLatestAsync(cancellationToken);

    /// <summary>Manual and scheduled requests use the same permission gate, exchange clock and in-host capture lock.</summary>
    public async Task<SealedAfterCloseScreen> RunAfterCloseAsync(DateOnly? explicitTargetSessionDate = null, CancellationToken cancellationToken = default) =>
        (await RunCaptureAsync(explicitTargetSessionDate, cancellationToken)).Screen;

    // Rechecks the start clock, current catalog and stored result inside the capture lock before issuing provider requests.
    private async Task<CaptureResult> RunCaptureAsync(
        DateOnly? explicitTargetSessionDate, CancellationToken cancellationToken)
    {
        await runLock.WaitAsync(cancellationToken);
        try
        {
            var startedAt = clock.GetUtcNow().ToUniversalTime();
            var runId = Guid.NewGuid();
            SessionBounds bounds;
            StrategyScreeningCatalog catalog;
            try
            {
                EnsureCapturePermissions();
                bounds = await ResolveCaptureWindowAsync(startedAt, explicitTargetSessionDate, cancellationToken);
                catalog = LoadCatalog().Active;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var target = explicitTargetSessionDate ?? ToNewYorkDate(startedAt);
                return new CaptureResult(new SealedAfterCloseScreen(runId, target, startedAt, "refused", exception.Message,
                    null, null, 0, null, [], CompletedAtUtc: clock.GetUtcNow().ToUniversalTime()), false);
            }

            SealedAfterCloseScreen? previous;
            try
            {
                previous = await store.LoadForSessionAsync(bounds.Target.Date, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                return StorageRefusal(runId, bounds, startedAt, "read", exception);
            }
            var review = CheckCurrentScreen(previous, bounds, catalog, startedAt);
            if (previous is not null && review.RefusalReason is null && CanReuseAttempt(previous, catalog, review.ProfileRefusals))
                return new CaptureResult(previous, false);
            if (RetryAfter(previous, bounds, catalog, startedAt) is { } retryAt)
                return new CaptureResult(new SealedAfterCloseScreen(runId, bounds.Target.Date, startedAt, "refused",
                    $"The previous capture failed to verify all required evidence. Retry after {retryAt:O} if the target session is still closed.",
                    null, null, 0, null, [], bounds.Source.Date), false);

            return await CaptureAndSaveAsync(runId, bounds, startedAt, catalog, review, cancellationToken);
        }
        finally
        {
            runLock.Release();
        }
    }

    // Checks both persisted and in-host transient failures, including non-reusable retries that preserved the prior screen,
    // without blocking immediate recapture when stored evidence is damaged.
    private DateTimeOffset? RetryAfter(SealedAfterCloseScreen? previous, SessionBounds bounds, StrategyScreeningCatalog catalog, DateTimeOffset now)
    {
        if (lastRetryableAttempt is { } last && last.Target == bounds.Target.Date &&
            last.CompletedAt <= now && now - last.CompletedAt < FailureRetryCooldown)
            return last.CompletedAt + FailureRetryCooldown;
        if (previous is not null && previous.SourceSessionDate == bounds.Source.Date &&
            (IsRetryable(previous) ||
             (previous.GetEvidenceRejection() is null && previous.Profiles.Any(profile => !profile.IsUsable) && !CanReuseAttempt(previous, catalog, null))) &&
            previous.CompletedAtUtc is { } completed && completed <= now && now - completed < FailureRetryCooldown)
            return completed + FailureRetryCooldown;
        return null;
    }

    // Captures provider evidence and preserves prior verified profiles when the retry cannot reproduce them.
    private async Task<CaptureResult> CaptureAndSaveAsync(Guid runId, SessionBounds bounds, DateTimeOffset startedAt,
        StrategyScreeningCatalog catalog, VerifiedAfterCloseScreen review, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(bounds.Target.OpenUtc - startedAt, clock);
        using var captureToken = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var snapshot = await CaptureAsync(runId, bounds, startedAt, catalog, captureToken.Token, cancellationToken);
        var previous = review.RefusalReason is null ? review.Screen : null;
        var lostProfiles = WouldLoseProfiles(previous, review.ProfileRefusals, snapshot);
        if (lostProfiles || IsRetryable(snapshot) || !CanReuseAttempt(snapshot, catalog, null))
            lastRetryableAttempt = (bounds.Target.Date, clock.GetUtcNow());

        if (lostProfiles)
        {
            logger.LogWarning("Kept after-close screen {ExistingRunId} for {Session} because attempt {AttemptId} lost a previously verified profile.",
                previous?.RunId, bounds.Target.Date, snapshot.RunId);
        }
        else
        {
            try { await store.SaveAsync(snapshot, cancellationToken); }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                lastRetryableAttempt = (bounds.Target.Date, clock.GetUtcNow());
                return StorageRefusal(runId, bounds, startedAt, "save", exception) with { PerformedCapture = true };
            }
        }
        return new CaptureResult(snapshot, true);
    }

    // Returns a readable refusal when SQLite cannot be accessed instead of repeating provider work or returning a page error.
    private CaptureResult StorageRefusal(Guid runId, SessionBounds bounds, DateTimeOffset startedAt, string operation, Exception exception)
    {
        logger.LogWarning(exception, "Could not {Operation} after-close screen {RunId} for {Session}.", operation, runId, bounds.Target.Date);
        return new CaptureResult(new SealedAfterCloseScreen(runId, bounds.Target.Date, startedAt, "refused",
            $"Could not {operation} the stored after-close screen for {bounds.Target.Date:yyyy-MM-dd}. {exception.Message}",
            null, null, 0, null, [], bounds.Source.Date), false);
    }

    // Provider failures and profiles missing recoverable inputs use the same cooling period for both entry points.
    private static bool IsRetryable(SealedAfterCloseScreen snapshot) =>
        snapshot.Status == "failed" && snapshot.Evidence is null || snapshot.Profiles.Any(profile => profile.RetryableFailure);

    // Polls through the same capture lock and retry cooldown used by the manual Paper action.
    internal async Task<bool> TryRunScheduledAsync(CancellationToken cancellationToken) =>
        (await RunCaptureAsync(null, cancellationToken)).PerformedCapture;

    // Collects one Finviz response, fetches the union once and seals even failed profile outcomes against the same source session.
    private async Task<SealedAfterCloseScreen> CaptureAsync(
        Guid runId, SessionBounds bounds, DateTimeOffset startedAt, StrategyScreeningCatalog catalog,
        CancellationToken captureToken, CancellationToken callerToken)
    {
        FinvizBroadSnapshot? finviz = null;
        try
        {
            var query = FinvizClient.NormalizeBroadLiquidQuery(catalog.BroadFinvizQuery);
            finviz = FinvizFetcherOverride is { } fetchFinviz
                ? await fetchFinviz(query, captureToken)
                : await finvizClient.GetBroadLiquidSnapshotAsync(query, clock, bounds.Target.OpenUtc, captureToken);
            var candidates = ValidateFinviz(finviz, query, startedAt);
            var breadth = ComputeBreadth(candidates, bounds.Target.Date, catalog.BreadthBase);
            var inputs = PrepareProfiles(catalog, candidates);
            var tickers = inputs.SelectMany(profile => profile.Candidates).Select(item => item.Ticker)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var market = await LoadAlpacaInputsAsync(tickers, bounds.Source, startedAt, captureToken);
            var profiles = inputs.Select(input => EvaluateProfile(input, market)).ToArray();
            var completedAt = clock.GetUtcNow().ToUniversalTime();
            if (completedAt >= bounds.Target.OpenUtc || captureToken.IsCancellationRequested)
                throw new InvalidOperationException($"Capture did not complete before {bounds.Target.Date:yyyy-MM-dd} opened at {bounds.Target.OpenUtc:O}.");
            var evidence = new AfterCloseScreenEvidence(bounds.Source.CloseUtc.ToUniversalTime(), bounds.Target.OpenUtc.ToUniversalTime(),
                finviz.RequestedAtUtc!.Value.ToUniversalTime(), finviz.ReceivedAtUtc.ToUniversalTime(),
                EvidenceCanonicalJson.ComputeSha256(query), "alpaca_historical_bars_v2", "sip", "raw", market.Pages);
            var failures = profiles.Where(profile => !profile.IsUsable).Select(profile => profile.ProfileId).ToArray();
            var reason = failures.Length == 0 ? null : $"Required evidence was unavailable for {String.Join(", ", failures)}.";
            var status = ScreenStatus(profiles);
            var snapshot = new SealedAfterCloseScreen(runId, bounds.Target.Date, startedAt, status, reason,
                finviz.RawReference, finviz.PayloadSha256, finviz.Rows.Count, breadth, profiles,
                bounds.Source.Date, completedAt, evidence);
            snapshot = snapshot with { EvidenceHash = snapshot.ComputeEvidenceHash() };
            if (snapshot.GetEvidenceRejection() is { } rejection)
                throw new InvalidDataException(rejection);
            logger.LogInformation("After-close capture {RunId} {Status} for {SourceSession} through {TargetSession}: {FinvizRows} Finviz rows, {AlpacaSymbols} SIP symbols, {AlpacaPages} archived SIP pages.",
                runId, status, bounds.Source.Date, bounds.Target.Date, finviz.Rows.Count, tickers.Length, market.Pages.Count);
            return snapshot;
        }
        catch (Exception exception) when (!callerToken.IsCancellationRequested)
        {
            var reason = captureToken.IsCancellationRequested
                ? $"The capture did not finish before the next exchange open at {bounds.Target.OpenUtc:O}."
                : exception.Message;
            logger.LogWarning(exception, "After-close capture {RunId} failed for source {SourceSession} and target {TargetSession}.",
                runId, bounds.Source.Date, bounds.Target.Date);
            return new SealedAfterCloseScreen(runId, bounds.Target.Date, startedAt, "failed", reason,
                finviz?.RawReference, finviz?.PayloadSha256, finviz?.Rows.Count ?? 0, null, [],
                bounds.Source.Date, clock.GetUtcNow().ToUniversalTime());
        }
    }

    // Checks host-level permissions before any calendar or market-data request, including requests from the Paper button and API.
    private void EnsureCapturePermissions()
    {
        if (!options.Enabled) throw new InvalidOperationException(options.DisabledReason);
        if (!credentials.IsConfigured) throw new InvalidOperationException("Alpaca SIP credentials are missing.");
        if (!finvizClient.IsConfigured) throw new InvalidOperationException("Finviz Elite export credential is missing.");
    }

    // A structural Finviz failure applies to every profile because all depend on the same broad export.
    private static BroadSnapshotCandidate[] ValidateFinviz(FinvizBroadSnapshot snapshot, string query, DateTimeOffset startedAt)
    {
        if (snapshot.RequestedAtUtc is not { } requested || requested < startedAt || snapshot.ReceivedAtUtc < requested ||
            snapshot.NormalizedQuery != query || !SealedAfterCloseScreen.IsSha256(snapshot.PayloadSha256) ||
            !snapshot.RawReference.StartsWith("raw-archive:", StringComparison.Ordinal))
            throw new InvalidDataException("Finviz export request, receipt or archive fingerprint does not match this capture.");
        if (snapshot.Rows.Count == 0)
            throw new InvalidDataException("Finviz returned a header-only broad export without verified market coverage.");

        return snapshot.Rows.Select(row => new BroadSnapshotCandidate(row.Ticker, row.MarketCapMillions,
            row.Price, row.AverageDollarVolume, row.VolatilityWeekPct, row.Sma50Pct, row.Sma200Pct,
            row.High52WPct, row.Low52WPct, row.RsProxyScore, row.Industry, row.EpsThisYearPct, row.EpsQoQPct,
            row.SalesQoQPct, row.InstitutionalOwnershipPct, row.RoePct)).ToArray();
    }

    // Publish breadth only if every liquid observation has the fields its denominator and classifications require.
    private static MarketBreadthObservation? ComputeBreadth(
        BroadSnapshotCandidate[] rows, DateOnly target, BreadthBaseConfig rules)
    {
        var breadth = AfterCloseScreenEvaluator.ComputeBroadMarketBreadth(rows, target, rules);
        if (breadth.LiquidCount == 0)
            throw new InvalidDataException("Finviz broad snapshot contained zero liquid stocks meeting the breadth base thresholds.");
        return rows.Any(row => row.Price is null || row.AverageDollarVolume is null ||
            row.Price >= rules.MinPrice && row.AverageDollarVolume >= rules.MinAverageDollarVolume &&
            (row.Sma50Pct is null || row.Sma200Pct is null || row.High52WPct is null || row.Low52WPct is null))
            ? null : breadth;
    }

    // Resolves approved identity bindings independently so one unmapped or unverifiable profile cannot supply members.
    private ProfileInput[] PrepareProfiles(StrategyScreeningCatalog catalog, BroadSnapshotCandidate[] candidates)
    {
        var available = artifacts.GetSnapshot().ExecutableArtifacts.ToLookup(
            item => $"{item.Identity.StrategyId}@{item.Identity.SemanticVersion}", StringComparer.Ordinal);
        return catalog.Profiles.Select(profile =>
        {
            var binding = ResolveBindings(profile, available);
            var unknown = candidates.Where(row => HasRequiredFinvizValueMissing(row, profile.FinvizPreFilter)).ToArray();
            var issue = binding.Rejection ?? GetFinvizProfileRejection(profile, unknown);
            var shortlist = issue is null
                ? AfterCloseScreenEvaluator.ApplyFinvizPreFilter(unknown.Length == 0 ? candidates : candidates.Except(unknown).ToArray(), catalog.BreadthBase, profile.FinvizPreFilter)
                : [];
            // A display-only watchlist leaves out and names a few stocks that Finviz has no value for; many of them still fail it.
            if (issue is null && unknown.Length > MaxLeftOut(shortlist.Count)) (issue, shortlist) = (DescribeMissingValue(unknown[0]), []);
            var retryable = issue is not null && binding.Rejection is null && !profile.IsWatchlist &&
                profile.FinvizPreFilter.MinRsProxyPercentile is null && profile.AlpacaScreen.MinBroadPercentile is null;
            return new ProfileInput(profile, binding.Identities, shortlist, issue, retryable, issue is null ? unknown.Select(row => $"Finviz has no complete values for {row.Ticker}.").ToArray() : []);
        }).ToArray();
    }

    // Resolves each configured strategy to exactly one unchanged, enabled canonical application artifact.
    private (StrategyArtifactIdentity[] Identities, string? Rejection) ResolveBindings(
        StrategyScreeningProfile profile, ILookup<string, StrategyArtifact> available)
    {
        var identities = new List<StrategyArtifactIdentity>(profile.Strategies.Count);
        foreach (var binding in profile.Strategies)
        {
            if (available[binding].Take(2).ToArray() is not [var artifact])
                return ([], $"Strategy binding {binding} is missing or ambiguous in the immutable strategy catalog.");
            if (artifacts.GetDisabledReason(artifact) is { } disabled) return ([], disabled);
            identities.Add(artifact.Identity);
        }
        return (identities.ToArray(), null);
    }

    // Matching formula coefficients alone cannot establish equivalence across Finviz performance periods and raw SIP sessions.
    private static string? GetFinvizProfileRejection(StrategyScreeningProfile profile, BroadSnapshotCandidate[] unknown)
    {
        if (profile.FinvizPreFilter.MinRsProxyPercentile is not null || profile.AlpacaScreen.MinBroadPercentile is not null)
            return "The exact relative-strength reference population is unverified. Finviz quarter, half-year and year returns do not establish the same raw SIP session windows, price adjustment or population as the strategy.";
        return unknown.Length == 0 || profile.IsWatchlist ? null : DescribeMissingValue(unknown[0]);
    }

    private static string DescribeMissingValue(BroadSnapshotCandidate row) =>
        $"Finviz is missing a required pre-filter field for {row.Ticker}; this profile's selection coverage is unverified.";

    // A missing value matters only if available Finviz values have not already ruled out this stock. Blank fundamentals
    // and industries are deliberately absent here: they drop that one stock in the pre-filter instead of the profile.
    private static bool HasRequiredFinvizValueMissing(BroadSnapshotCandidate row, FinvizPreFilterRules rules)
    {
        if (row.Price < rules.MinPrice || rules.MinMarketCapMillions is { } cap && row.MarketCapMillions < cap ||
            rules.MinAverageDollarVolume is { } adv && row.AverageDollarVolume < adv ||
            rules.RequireAboveSma200 && row.Sma200Pct <= 0m || rules.RequireAboveSma50 && row.Sma50Pct <= 0m ||
            rules.RequireBelowSma50 && row.Sma50Pct >= 0m ||
            rules.MaxDistanceBelow52WHighPct is { } distance && row.High52WPct < -distance ||
            rules.MaxWeeklyVolatilityPct is { } maxVol && row.VolatilityWeekPct > maxVol)
            return false;
        return row.Price is null || row.AverageDollarVolume is null ||
            rules.MinMarketCapMillions is not null && row.MarketCapMillions is null ||
            rules.RequireAboveSma200 && row.Sma200Pct is null ||
            (rules.RequireAboveSma50 || rules.RequireBelowSma50) && row.Sma50Pct is null ||
            rules.MaxDistanceBelow52WHighPct is not null && row.High52WPct is null ||
            rules.MaxWeeklyVolatilityPct is not null && row.VolatilityWeekPct is null;
    }

    // A watchlist leaves out this many stocks with incomplete Finviz values or daily prices (5%, at least one) before the whole list fails.
    private static int MaxLeftOut(int candidates) => Math.Max(1, candidates / 20);

    // Withholds a strategy profile if any shortlisted stock has missing/invalid SIP data; a display-only watchlist leaves out
    // and names that stock instead. Excludes individual recent IPOs/relistings with clean contiguous bars through sourceSession,
    // and withholds the profile if no shortlisted stock remains.
    private ProfileScreenOutcome EvaluateProfile(ProfileInput input, AlpacaScreenInput market)
    {
        var profile = input.Profile;
        var profileHash = profile.ComputeProfileHash();
        var required = profile.AlpacaScreen.ToDailyScreenRules().PriorSessionsNeeded;
        var issue = input.Rejection;
        var eligibleTickers = new List<string>(input.Candidates.Count);
        var excludedShortHistory = new List<string>();
        var leftOut = new List<string>(input.LeftOut);
        string? firstShortHistoryIssue = null;
        foreach (var candidate in input.Candidates)
        {
            if (issue is not null) break;
            var problem = market.Rejections.GetValueOrDefault(candidate.Ticker);
            if (!market.Bars.TryGetValue(candidate.Ticker, out var bars))
                problem ??= $"Alpaca SIP returned no raw daily bars for {candidate.Ticker}; this is missing evidence, not proof of short listing history.";
            if (problem is not null || bars is null)
            {
                if (profile.IsWatchlist && leftOut.Count < MaxLeftOut(input.Candidates.Count))
                    leftOut.Add(problem!);
                else
                    issue = leftOut.Count == 0 ? problem
                        : $"More than {leftOut.Count} of {input.Candidates.Count} stocks have incomplete values at Finviz or daily prices at Alpaca. {String.Join(" ", leftOut.Take(3))}";
            }
            else if (bars.Count < required)
            {
                firstShortHistoryIssue ??= $"Alpaca SIP raw daily bars for {candidate.Ticker} cover {bars.Count} consecutive New York sessions through {ToNewYorkDate(bars[^1].Timestamp):yyyy-MM-dd}; this profile requires {required}. The capture has no listing-date evidence to account for the missing earlier sessions.";
                excludedShortHistory.Add($"{candidate.Ticker}({bars.Count})");
            }
            else
                eligibleTickers.Add(candidate.Ticker);
        }
        if (issue is null && input.Candidates.Count > 0 && eligibleTickers.Count == 0)
            issue = firstShortHistoryIssue ?? leftOut.FirstOrDefault();
        if (issue is not null)
            return new ProfileScreenOutcome(profile.ProfileId, profile.Strategies, input.Candidates.Count, 0,
                [], "failed", issue, profileHash, input.Identities,
                RetryableFailure: !profile.IsWatchlist && (input.Rejection is null || input.RetryableFailure));

        if (excludedShortHistory.Count > 0)
            logger.LogInformation("After-close profile {ProfileId} excluded {ExcludedCount} of {ShortlistCount} shortlisted symbols with fewer than {RequiredSessions} raw SIP sessions: {ExcludedSymbols}",
                profile.ProfileId, excludedShortHistory.Count, input.Candidates.Count, required, String.Join(", ", excludedShortHistory.Take(15)));

        var verified = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(profile.AlpacaScreen, eligibleTickers, market.Bars);
        return new ProfileScreenOutcome(profile.ProfileId, profile.Strategies, input.Candidates.Count, verified.Count,
            verified, ProfileHash: profileHash, StrategyIdentities: input.Identities,
            MembershipHash: ProfileScreenOutcome.ComputeMembershipHash(verified),
            LeftOut: leftOut.Count == 0 ? null : String.Join(" ", leftOut));
    }

    // Keeps a successful same-catalog strategy profile visible if a later transient retry cannot reproduce it.
    // Display-only watchlists are ignored so one cannot block saving a recovered strategy universe.
    private static bool WouldLoseProfiles(SealedAfterCloseScreen? previous, IReadOnlyDictionary<string, string>? previousRefusals,
        SealedAfterCloseScreen replacement) =>
        previous is { IsUsable: true } && previous.Profiles.Any(profile => profile.IsUsable && !profile.IsWatchlist &&
            previousRefusals?.ContainsKey(profile.ProfileId) != true &&
            replacement.Profiles.All(candidate => candidate.ProfileId != profile.ProfileId || !candidate.IsUsable));

    // Reuses a settled result that covers every current profile with its rule hash, including profiles conclusively withheld because no exact rank was
    // proved and failed display-only watchlists, which are never retried on their own.
    private static bool CanReuseAttempt(SealedAfterCloseScreen previous, StrategyScreeningCatalog catalog,
        IReadOnlyDictionary<string, string>? refusals) =>
        catalog.Profiles.All(current => previous.Profiles.Any(profile => profile.ProfileId == current.ProfileId &&
            current.ComputeProfileHash() == profile.ProfileHash && !profile.RetryableFailure &&
            (profile.IsUsable ? refusals?.ContainsKey(profile.ProfileId) != true
                : current.IsWatchlist ||
                  current.FinvizPreFilter.MinRsProxyPercentile is not null || current.AlpacaScreen.MinBroadPercentile is not null)));

    // Strategy profiles alone decide whether the screen succeeded, partly succeeded or failed (see StatusProfiles).
    private static string ScreenStatus(IReadOnlyList<ProfileScreenOutcome> profiles)
    {
        var decisive = SealedAfterCloseScreen.StatusProfilesOf(profiles);
        var failed = decisive.Count(profile => !profile.IsUsable);
        return failed == 0 ? "succeeded" : failed == decisive.Count ? "failed" : "partial";
    }

    // Captures provider-backed pagination and validates the observed suffix against the exchange calendar.
    private async Task<AlpacaScreenInput> LoadAlpacaInputsAsync(IReadOnlyList<string> tickers, PreparationSession sourceSession,
        DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        if (tickers.Count == 0)
            return new AlpacaScreenInput(new Dictionary<string, IReadOnlyList<OhlcvBar>>(), [],
                new Dictionary<string, string>());
        var source = sourceSession.Date;
        var start = source.AddDays(-AlpacaHistoryCalendarDays);
        var calendarRange = await LoadCalendarAsync(start, source, cancellationToken);
        var expected = calendarRange.Sessions.Where(session => session.TradingDay).OrderBy(session => session.Date).ToArray();
        if (AlpacaFetcherOverride is { } fetch)
        {
            var capture = await fetch(tickers, source, asOf, cancellationToken);
            return ValidateAlpacaSeries(capture.Bars.Values.SelectMany(series => series), capture.Pages, expected, source);
        }
        if (runtimeFactory.CreateAlpacaSipProvider() is not AlpacaMarketDataProvider provider ||
            provider.MarketDataProvenance is not { ProviderIdentity: "alpaca_historical_bars_v2", DataFeed: "sip", AdjustmentPolicy: "raw" })
            throw new InvalidOperationException("After-close screening requires the Alpaca historical SIP provider with raw, as-traded prices.");

        var captured = await provider.CaptureHistoricalBarsBatchAsync(tickers, "1d",
            PreparationCalendarAdapter.Utc(start, TimeOnly.MinValue), sourceSession.CloseUtc,
            (long)tickers.Count * expected.Length, cancellationToken);
        if (!captured.Evidence.PaginationCompleted || captured.Evidence.Responses.Count == 0)
            throw new InvalidDataException("Alpaca did not finish the raw SIP daily-bar pages.");
        var pages = captured.Evidence.Responses.Select(page => DescribeAlpacaPage(page.Manifest)).ToArray();
        return ValidateAlpacaSeries(captured.Bars, pages, expected, source);
    }

    // Retains each page's dispatch and receipt clocks with its archived response identity and status.
    private static AfterCloseProviderPage DescribeAlpacaPage(RawArchiveManifest manifest)
    {
        if (!manifest.Attributes.TryGetValue("requestedAtUtc", out var request) ||
            !DateTimeOffset.TryParseExact(request, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var requestedAt) ||
            manifest.Http?.StatusCode is not { } http)
            throw new InvalidDataException("An archived Alpaca SIP daily-bar page omitted its dispatch clock or HTTP status.");
        return new AfterCloseProviderPage($"raw-archive:{manifest.ArchiveId}", manifest.Sha256,
            requestedAt.ToUniversalTime(), manifest.ReceivedAtUtc.ToUniversalTime(), http);
    }

    // Gives each profile only complete series and attaches explicit refusal reasons for invalid symbols.
    private static AlpacaScreenInput ValidateAlpacaSeries(IEnumerable<OhlcvBar> input,
        IReadOnlyList<AfterCloseProviderPage> pages, PreparationSession[] expected, DateOnly source)
    {
        var bars = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.Ordinal);
        var rejections = new Dictionary<string, string>(StringComparer.Ordinal);
        var dates = expected.Select(session => session.Date).ToArray();
        foreach (var series in input.GroupBy(bar => bar.Ticker, StringComparer.Ordinal))
        {
            var sorted = series.OrderBy(bar => bar.Timestamp).ToArray();
            if (GetAlpacaSeriesRejection(series.Key, sorted, dates, source) is { } issue)
                rejections[series.Key] = issue;
            else
                bars[series.Key] = sorted;
        }

        return new AlpacaScreenInput(bars, pages, rejections);
    }

    // Verifies continuity through the source close; a short prefix remains unproved until profile evaluation.
    private static string? GetAlpacaSeriesRejection(string ticker, OhlcvBar[] bars, DateOnly[] expected, DateOnly source)
    {
        var dates = bars.Select(bar => ToNewYorkDate(bar.Timestamp)).ToArray();
        if (dates.Length == 0 || dates[^1] != source)
            return $"Alpaca SIP raw daily bars for {ticker} do not include the {source:yyyy-MM-dd} New York close (last observed {dates.LastOrDefault():yyyy-MM-dd}).";
        if (bars.Any(bar => bar is not { Timeframe: "1d", DataFeed: "sip", AdjustmentPolicy: "raw" } ||
                            bar.Low <= 0m || bar.High < Math.Max(bar.Open, bar.Close) ||
                            bar.Low > Math.Min(bar.Open, bar.Close) || bar.Volume < 0m))
            return $"Alpaca returned invalid or non-raw SIP daily prices for {ticker}.";
        if (dates.Length > expected.Length || !dates.SequenceEqual(expected.TakeLast(dates.Length)))
            return $"Alpaca SIP raw daily bars for {ticker} have a missing, duplicate, or unexpected exchange date through {source:yyyy-MM-dd}.";
        return null;
    }

    /// <summary>Releases the capture lock owned by this service.</summary>
    public void Dispose() => runLock.Dispose();

    internal sealed record AlpacaScreenInput(
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> Bars,
        IReadOnlyList<AfterCloseProviderPage> Pages,
        IReadOnlyDictionary<string, string> Rejections);

    private sealed record ProfileInput(StrategyScreeningProfile Profile, StrategyArtifactIdentity[] Identities,
        IReadOnlyList<RankedScreenCandidate> Candidates, string? Rejection, bool RetryableFailure, IReadOnlyList<string> LeftOut);

    private sealed record CaptureResult(SealedAfterCloseScreen Screen, bool PerformedCapture);
}

/// <summary>Polls the same permission and capture-window logic as the manual route.</summary>
public sealed class AfterCloseStrategyScreenHostedService(
    AfterCloseStrategyScreenService screenService,
    FinvizScreenCaptureOptions options,
    TimeProvider clock,
    ILogger<AfterCloseStrategyScreenHostedService> logger) : BackgroundService
{
    // Retry while the target exchange session has not opened, with the service serializing competing manual work.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try { await TryRunIfDueAsync(stoppingToken); }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "After-close strategy screen scheduler pass failed.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Delegates to the shared capture path so early closes and holiday retries use the same clock as the button.
    internal Task<bool> TryRunIfDueAsync(CancellationToken cancellationToken) =>
        screenService.TryRunScheduledAsync(cancellationToken);
}
