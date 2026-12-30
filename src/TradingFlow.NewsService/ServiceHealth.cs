namespace TradingFlow.NewsService;

/// <summary>A period without proven news for one source.</summary>
public sealed record NewsGap(string Source, DateTimeOffset FromUtc, DateTimeOffset UntilUtc, string Reason);

/// <summary>What the service is doing, what it holds and what is missing from the last seven days.</summary>
public sealed record ServiceHealth(
    string Status,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<SourceStatus> Sources,
    IReadOnlyList<ProviderTotals> Stored,
    IReadOnlyList<CoveredPeriod> Covered,
    IReadOnlyList<NewsGap> Gaps,
    ListedStockState? ListedStocks,
    bool IsLiveConnected,
    string? ScoringProblem,
    int WaitingForScore,
    string? BadNewsProblem,
    OlderNewsState? OlderNews,
    long MemoryMegabytes)
{
    private static readonly TimeSpan Period = TimeSpan.FromDays(7);
    private const int MostCounted = 1000;

    /// <summary>Reads the current state. While the news file cannot be read, only the sources' states are shown.</summary>
    public static ServiceHealth Read(NewsCollector collector, ArticleStore store, DateTimeOffset nowUtc,
        ListedStockNews? listed = null, AlpacaLiveNews? live = null, ArticleScorer? scorer = null, BadNewsFlagger? flagger = null, OlderNews? older = null)
    {
        var state = new ServiceHealth("the news file is not available", nowUtc, collector.Statuses, [], [], [], null, live?.IsConnected == true, scorer?.Problem, 0, flagger?.Problem, older?.State, Environment.WorkingSet / (1024 * 1024));
        if (!collector.StoreReady) return state;
        try
        {
            var covered = store.ListCoverage(nowUtc - Period);
            return state with
            {
                Status = state.Sources.All(source => source.State == "ok") ? "ok" : "attention",
                Stored = store.ListTotals(),
                Covered = covered,
                ListedStocks = listed?.Read(),
                WaitingForScore = store.ListUnscored(nowUtc - ArticleScorer.Period, null, MostCounted).Count,
                Gaps = [.. FindGaps(covered), .. FindOpenGaps(collector, covered, nowUtc)]
            };
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return state;
        }
    }

    /// <summary>Every hole between two covered periods of the same source.</summary>
    internal static IReadOnlyList<NewsGap> FindGaps(IReadOnlyList<CoveredPeriod> covered) => covered.Zip(covered.Skip(1))
        .Where(pair => pair.First.Source == pair.Second.Source)
        .Select(pair => new NewsGap(pair.First.Source, pair.First.UntilUtc, pair.Second.FromUtc, pair.Second.GapReason ?? "Unknown"))
        .ToArray();

    // A source without a complete read for too long is missing news right now, before any later read records the hole.
    private static IEnumerable<NewsGap> FindOpenGaps(NewsCollector collector, IReadOnlyList<CoveredPeriod> covered, DateTimeOffset nowUtc) =>
        from source in collector.Sources
        let last = covered.LastOrDefault(period => period.Source == source.Name)
        where last is not null && nowUtc - last.UntilUtc > NewsCollector.LongestPause(source)
        select new NewsGap(source.Name, last.UntilUtc, nowUtc,
            collector.Statuses.Single(status => status.Source == source.Name).Problem ?? "Still being read.");
}
