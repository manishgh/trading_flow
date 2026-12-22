using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Services;

/// <summary>
/// The immutable universe admitted to a paper run, including the discovery
/// evidence needed to reproduce why each ticker was present.
/// </summary>
/// <remarks>
/// <see cref="Tickers"/> remains the wishlist and Finviz universe only, as
/// docs/operating-boundaries.md requires for paper lists. The optional Market
/// Predictor properties are an end-of-day audit attached by
/// <see cref="IPaperRunUniverseSnapshotResolver.AttachMarketPredictorEodAsync"/>:
/// they record the shortlist, the union with the Finviz screen, each ticker's
/// discovery provenance and the direction-specific landmine flags. They never
/// add tickers to <see cref="Tickers"/>, remove any, or start an order.
/// </remarks>
public sealed record PaperRunUniverseSnapshot(
    IReadOnlyList<string> Tickers,
    IReadOnlyList<string> SelectedSourceTickers,
    IReadOnlyList<string> ScreenerTickers,
    string Source,
    string? ScreenerQuery,
    DateTimeOffset ResolvedAtUtc)
{
    /// <summary>Distinct tickers from the requested Market Predictor shortlists; empty when the feed was not requested or failed.</summary>
    public IReadOnlyList<string> MarketPredictorTickers { get; init; } = [];

    /// <summary>The deduplicated, sorted union of <see cref="MarketPredictorTickers"/> and <see cref="ScreenerTickers"/>.</summary>
    public IReadOnlyList<string> EodUnionTickers { get; init; } = [];

    /// <summary>Discovery origin of each union ticker: market_predictor, finviz_elite or both.</summary>
    public IReadOnlyDictionary<string, string> DiscoveryProvenance { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Union tickers with a long-side landmine (overnight binary, negative catalyst, DTC above 10 days).</summary>
    public IReadOnlyList<string> VetoedLongTickers { get; init; } = [];

    /// <summary>Union tickers with a short-side landmine (overnight binary, DTC above 15 days).</summary>
    public IReadOnlyList<string> VetoedShortTickers { get; init; } = [];

    /// <summary>Per-ticker landmine evidence, including tickers that could not be checked and why.</summary>
    public IReadOnlyList<PaperRunLandmineAudit> LandmineAudit { get; init; } = [];

    /// <summary>What the Market Predictor feed returned; null when it was not requested.</summary>
    public PaperRunMarketPredictorFeed? MarketPredictorFeed { get; init; }
}

/// <summary>Discovery provenance labels for the end-of-day union.</summary>
public static class PaperRunDiscoveryProvenance
{
    public const string MarketPredictor = "market_predictor";
    public const string FinvizElite = "finviz_elite";
    public const string Both = "both";
}

/// <summary>
/// Landmine evidence for one union ticker. <paramref name="Status"/> is "monitored" only when a verified live
/// snapshot answered; otherwise both veto lists are empty and <paramref name="Detail"/> explains why the ticker
/// was not checked (it is listed, never silently treated as clean).
/// </summary>
public sealed record PaperRunLandmineAudit(
    string Ticker,
    string Provenance,
    string Status,
    string? Cohort,
    string? Action,
    decimal? FinraDaysToCover,
    IReadOnlyList<string> LongVetoes,
    IReadOnlyList<string> ShortVetoes,
    IReadOnlyList<string> MissingFields,
    string Detail);

/// <summary>The shortlist reads and monitor session behind one end-of-day audit.</summary>
/// <param name="Status">"available" when every shortlist and the monitor read succeeded, else "partial" or "unavailable".</param>
public sealed record PaperRunMarketPredictorFeed(
    string Status,
    IReadOnlyList<PaperRunCohortFeed> Cohorts,
    string? MonitorSessionDate,
    string? MonitorSnapshotSha256,
    string? Reason);

/// <summary>One cohort shortlist read: its decision clock, snapshot identity and tickers, or the failure reason.</summary>
public sealed record PaperRunCohortFeed(
    string Cohort,
    string Status,
    string? DecisionDate,
    string? IntendedEntryDate,
    DateTimeOffset? RecordedAtUtc,
    string? SnapshotManifestSha256,
    IReadOnlyList<string> Tickers,
    string? Reason);

/// <summary>
/// Resolves every dynamic paper-run source before the run artifact is written.
/// The live runner therefore receives a frozen symbol list and never changes
/// its universe by re-running a screen after admission.
/// </summary>
public interface IPaperRunUniverseSnapshotResolver
{
    Task<PaperRunUniverseSnapshot> ResolveAsync(
        IEnumerable<string> selectedTickers,
        bool includeSelectedTickers,
        string selectedTickerSource,
        string? screenerInput,
        bool includeScreener,
        Guid? wishlistId,
        string strategyPath,
        CancellationToken cancellationToken);

    /// <summary>
    /// Attaches the Market Predictor end-of-day audit (shortlists, union with the Finviz screen tickers,
    /// provenance and directional landmine flags) to an already resolved snapshot. The snapshot's
    /// <see cref="PaperRunUniverseSnapshot.Tickers"/> are returned unchanged.
    /// </summary>
    Task<PaperRunUniverseSnapshot> AttachMarketPredictorEodAsync(
        PaperRunUniverseSnapshot snapshot,
        IReadOnlyList<string> cohorts,
        int topK,
        CancellationToken cancellationToken);
}

public sealed class PaperRunUniverseSnapshotResolver(
    IScreenerSnapshotSource screener,
    SimpleYamlReader yamlReader,
    TimeProvider timeProvider,
    MarketPredictorHttpClient? marketPredictor = null,
    MarketPredictorGuardrailService? guardrails = null) : IPaperRunUniverseSnapshotResolver
{
    public async Task<PaperRunUniverseSnapshot> ResolveAsync(
        IEnumerable<string> selectedTickers,
        bool includeSelectedTickers,
        string selectedTickerSource,
        string? screenerInput,
        bool includeScreener,
        Guid? wishlistId,
        string strategyPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selectedTickers);
        if (String.IsNullOrWhiteSpace(strategyPath))
        {
            throw new InvalidOperationException("Select a strategy before resolving the run universe.");
        }

        var selected = includeSelectedTickers
            ? Normalize(selectedTickers)
            : [];
        IReadOnlyList<string> screened = [];
        string? normalizedQuery = null;
        DateTimeOffset? screenedAtUtc = null;

        if (includeScreener)
        {
            if (String.IsNullOrWhiteSpace(screenerInput))
            {
                throw new InvalidOperationException("Choose a saved screen or paste a Finviz query for a screener universe.");
            }

            var strategy = yamlReader.ReadStrategy(strategyPath);
            if (!strategy.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Strategy '{strategy.StrategyName}' is not a swing strategy. " +
                    "Paper runs require a daily setup timeframe; sub-daily bars may only confirm or time swing entries.");
            }

            var result = await screener.PreviewAsync(
                screenerInput,
                ScreenerScope.Swing,
                wishlistId,
                cancellationToken);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(result.Error ?? "Finviz screener resolution failed.");
            }
            if (result.Notice is { } outdated)
            {
                throw new InvalidOperationException(outdated);
            }

            screened = Normalize(result.Symbols);
            normalizedQuery = result.NormalizedQuery;
            screenedAtUtc = result.SyncedAtUtc;
        }

        var tickers = selected
            .Concat(screened)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(ticker => ticker, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tickers.Length == 0)
        {
            throw new InvalidOperationException("The selected wishlist and Finviz screen resolved to no active tickers.");
        }

        var source = includeScreener
            ? includeSelectedTickers && selected.Count > 0
                ? $"{selectedTickerSource}+finviz"
                : "finviz"
            : selectedTickerSource;

        return new PaperRunUniverseSnapshot(
            tickers,
            selected,
            screened,
            source,
            normalizedQuery,
            screenedAtUtc ?? timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Reads each requested cohort's latest verified shortlist, unions it with the snapshot's Finviz screen
    /// tickers, tags provenance, then monitors the union (batched by the client, at most 100 symbols per call)
    /// and records long and short landmine flags. Failures are recorded with their reason, never as clean.
    /// </summary>
    public async Task<PaperRunUniverseSnapshot> AttachMarketPredictorEodAsync(
        PaperRunUniverseSnapshot snapshot,
        IReadOnlyList<string> cohorts,
        int topK,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(cohorts);
        if (marketPredictor is null || guardrails is null || !marketPredictor.IsConfigured)
        {
            return snapshot with
            {
                MarketPredictorFeed = new PaperRunMarketPredictorFeed("unavailable", [], null, null,
                    "Market Predictor endpoint is not configured, so no end-of-day shortlist or landmine audit was attached.")
            };
        }

        var feeds = await ReadShortlistsAsync(cohorts, topK, cancellationToken);
        var predictorTickers = Normalize(feeds.SelectMany(feed => feed.Tickers));
        var provenance = BuildProvenance(predictorTickers, snapshot.ScreenerTickers);
        var union = provenance.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var view = union.Length == 0
            ? GuardrailView.NotConfigured
            : await guardrails.ResolveAsync(union, [], cohorts, cancellationToken, includeFallbackCohorts: false);
        var audit = union.Select(ticker => ToAudit(ticker, provenance[ticker], view.ByTicker.GetValueOrDefault(ticker))).ToArray();

        return snapshot with
        {
            MarketPredictorTickers = predictorTickers,
            EodUnionTickers = union,
            DiscoveryProvenance = provenance,
            VetoedLongTickers = audit.Where(item => item.LongVetoes.Count > 0).Select(item => item.Ticker).ToArray(),
            VetoedShortTickers = audit.Where(item => item.ShortVetoes.Count > 0).Select(item => item.Ticker).ToArray(),
            LandmineAudit = audit,
            MarketPredictorFeed = new PaperRunMarketPredictorFeed(FeedStatus(feeds, view, union.Length), feeds, view.SessionDate,
                view.SnapshotManifestSha256, view.Error ?? FirstShortlistFailure(feeds))
        };
    }

    /// <summary>Reads each distinct known cohort's shortlist and keeps its clock, snapshot identity and tickers or failure reason.</summary>
    private async Task<IReadOnlyList<PaperRunCohortFeed>> ReadShortlistsAsync(
        IReadOnlyList<string> cohorts, int topK, CancellationToken cancellationToken)
    {
        var feeds = new List<PaperRunCohortFeed>();
        foreach (var cohort in cohorts.Distinct(StringComparer.Ordinal))
        {
            var shortlist = await marketPredictor!.GetLatestShadowAsync(cohort, topK, cancellationToken);
            feeds.Add(shortlist.IsAvailable
                ? new PaperRunCohortFeed(cohort, "available", shortlist.DecisionDate, shortlist.IntendedEntryDate,
                    shortlist.RecordedAtUtc, shortlist.SnapshotManifestSha256,
                    shortlist.Candidates!.Select(candidate => candidate.Ticker).ToArray(), null)
                : new PaperRunCohortFeed(cohort, shortlist.AvailabilityStatus, null, null, null, null, [], shortlist.AvailabilityReason));
        }
        return feeds;
    }

    /// <summary>Tags each union ticker with where it was discovered: Market Predictor, the Finviz Elite screen, or both.</summary>
    internal static IReadOnlyDictionary<string, string> BuildProvenance(
        IReadOnlyCollection<string> marketPredictorTickers, IReadOnlyCollection<string> screenerTickers)
    {
        var predictor = new HashSet<string>(marketPredictorTickers, StringComparer.OrdinalIgnoreCase);
        var screened = new HashSet<string>(Normalize(screenerTickers), StringComparer.OrdinalIgnoreCase);
        return predictor.Union(screened, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                ticker => ticker,
                ticker => predictor.Contains(ticker) && screened.Contains(ticker) ? PaperRunDiscoveryProvenance.Both
                    : predictor.Contains(ticker) ? PaperRunDiscoveryProvenance.MarketPredictor
                    : PaperRunDiscoveryProvenance.FinvizElite,
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Copies one ticker's guardrail evidence into the audit; a ticker without an answer is listed as unchecked.</summary>
    private static PaperRunLandmineAudit ToAudit(string ticker, string provenance, TickerGuardrail? guardrail) =>
        guardrail is null
            ? new PaperRunLandmineAudit(ticker, provenance, "unavailable", null, null, null, [], [], [],
                "Market Predictor returned no guardrail answer for this ticker; landmines were not checked.")
            : new PaperRunLandmineAudit(ticker, provenance, guardrail.Status, guardrail.Cohort, guardrail.Action,
                guardrail.FinraDaysToCover, guardrail.LongVetoes, guardrail.ShortVetoes, guardrail.MissingFields, guardrail.Detail);

    /// <summary>"available" only when every shortlist and the live monitor read succeeded; "unavailable" when nothing did.</summary>
    private static string FeedStatus(IReadOnlyList<PaperRunCohortFeed> feeds, GuardrailView view, int unionCount)
    {
        var shortlistsOk = feeds.Count > 0 && feeds.All(feed => feed.Status == "available");
        var monitorOk = view.Error is null && (unionCount == 0 || view.SnapshotManifestSha256 is not null);
        if (shortlistsOk && monitorOk) return "available";
        return feeds.Any(feed => feed.Status == "available") || (monitorOk && view.ByTicker.Count > 0) ? "partial" : "unavailable";
    }

    /// <summary>The first failed cohort read as 'cohort: reason', or null when every shortlist was read.</summary>
    private static string? FirstShortlistFailure(IReadOnlyList<PaperRunCohortFeed> feeds) =>
        feeds.FirstOrDefault(feed => feed.Status != "available") is { } failed ? $"{failed.Cohort}: {failed.Reason}" : null;

    private static IReadOnlyList<string> Normalize(IEnumerable<string> tickers) => tickers
        .Where(ticker => !String.IsNullOrWhiteSpace(ticker))
        .Select(ticker => ticker.Trim().ToUpperInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(ticker => ticker, StringComparer.OrdinalIgnoreCase)
        .ToArray();
}
