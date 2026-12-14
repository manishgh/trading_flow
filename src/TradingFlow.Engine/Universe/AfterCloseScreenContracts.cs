namespace TradingFlow.Engine.Universe;

/// <summary>One profile's outcome inside a sealed after-close strategy screen snapshot.</summary>
public sealed record ProfileScreenOutcome(
    string ProfileId,
    IReadOnlyList<string> Strategies,
    int FinvizPreFilterCount,
    int AlpacaVerifiedCount,
    IReadOnlyList<RankedScreenCandidate> VerifiedMembers,
    string Status = "succeeded",
    string? FailureReason = null,
    string? ProfileHash = null)
{
    /// <summary>True when this profile completed verification without input or baseline failures.</summary>
    public bool IsUsable => Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when all inputs were valid and verified, and zero stocks qualified for this profile.</summary>
    public bool IsVerifiedEmpty => IsUsable && AlpacaVerifiedCount == 0;
}

/// <summary>
/// Durable after-close strategy screen snapshot targeting one upcoming New York trading session.
/// Stores source/target sessions, completion clock, broad-market T-1 breadth, and per-strategy Alpaca-verified
/// candidate lists so LiveRunner enforces exact per-strategy membership isolation and fail-closed gating.
/// </summary>
public sealed record SealedAfterCloseScreen(
    Guid RunId,
    DateOnly TargetSessionDate,
    DateTimeOffset CapturedAtUtc,
    string Status,
    string? FailureReason,
    string? FinvizArchiveRef,
    string? FinvizPayloadSha256,
    int FinvizTotalRows,
    MarketBreadthObservation? Breadth,
    IReadOnlyList<ProfileScreenOutcome> Profiles,
    DateOnly? SourceSessionDate = null,
    DateTimeOffset? CompletedAtUtc = null)
{
    /// <summary>True when at least one profile can be evaluated (full "succeeded" or "partial" snapshot).</summary>
    public bool IsUsable =>
        Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) ||
        Status.Equals("partial", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True only when all profiles succeeded after <paramref name="sourceSessionDate"/> closed and target
    /// <paramref name="targetSessionDate"/>, so premature, partial, or failed captures never suppress a fresh post-close run.
    /// </summary>
    public bool IsPostCloseFor(DateOnly sourceSessionDate, DateOnly targetSessionDate) =>
        Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) &&
        Profiles.Count > 0 &&
        Profiles.All(p => p.IsUsable) &&
        SourceSessionDate == sourceSessionDate &&
        TargetSessionDate == targetSessionDate;

    /// <summary>Finds the profile outcome bound to <paramref name="strategyId"/> (or exact <c>strategyId@version</c>).</summary>
    public bool TryGetProfileForStrategy(
        string strategyId,
        string? semanticVersion,
        out ProfileScreenOutcome? profile)
    {
        profile = StrategyScreeningCatalog.MatchByStrategy(
            Profiles, p => p.Strategies, strategyId, semanticVersion);
        return profile is not null;
    }

    /// <summary>
    /// Resolves the exact verified symbol set for <paramref name="strategyId"/> (or exact <c>strategyId@version</c>).
    /// Returns false when the snapshot failed, no profile is bound, or the bound profile failed verification.
    /// </summary>
    public bool TryGetEligibleTickersForStrategy(
        string strategyId,
        string? semanticVersion,
        out IReadOnlySet<string> tickers)
    {
        tickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsUsable) return false;
        if (!TryGetProfileForStrategy(strategyId, semanticVersion, out var match) || match is not { IsUsable: true })
        {
            return false;
        }

        tickers = match.VerifiedMembers.Select(m => m.Ticker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>Returns the deduplicated sorted union of all Alpaca-verified tickers across usable profiles only.</summary>
    public IReadOnlyList<string> AllVerifiedTickers() =>
        Profiles.Where(p => p.IsUsable)
            .SelectMany(p => p.VerifiedMembers.Select(m => m.Ticker))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();
}

/// <summary>Read/write repository contract for durable after-close Finviz + Alpaca strategy screen snapshots.</summary>
public interface IAfterCloseScreenStore
{
    Task SaveAsync(SealedAfterCloseScreen snapshot, CancellationToken cancellationToken = default);
    Task<SealedAfterCloseScreen?> LoadForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default);
    Task<SealedAfterCloseScreen?> LoadLatestAsync(CancellationToken cancellationToken = default);
}
