namespace TradingFlow.Engine.Universe;

/// <summary>One profile's outcome inside a sealed after-close strategy screen snapshot.</summary>
public sealed record ProfileScreenOutcome(
    string ProfileId,
    IReadOnlyList<string> Strategies,
    int FinvizPreFilterCount,
    int AlpacaVerifiedCount,
    IReadOnlyList<RankedScreenCandidate> VerifiedMembers);

/// <summary>
/// Durable after-close strategy screen snapshot targeting one upcoming New York trading session.
/// Stores broad-market T-1 breadth plus per-strategy Alpaca-verified candidate lists so LiveRunner
/// enforces exact per-strategy membership isolation and fail-closed market-breadth gating.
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
    IReadOnlyList<ProfileScreenOutcome> Profiles)
{
    public bool IsUsable => Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the exact verified symbol set for <paramref name="strategyId"/> (or exact <c>strategyId@version</c>).
    /// Returns false when the snapshot failed or no profile is bound to that strategy.
    /// </summary>
    public bool TryGetEligibleTickersForStrategy(
        string strategyId,
        string? semanticVersion,
        out IReadOnlySet<string> tickers)
    {
        tickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsUsable) return false;
        var exact = String.IsNullOrWhiteSpace(semanticVersion) ? null : $"{strategyId}@{semanticVersion}";
        var match = (exact is not null
                ? Profiles.FirstOrDefault(p => p.Strategies.Any(s => s.Equals(exact, StringComparison.OrdinalIgnoreCase)))
                : null)
            ?? Profiles.FirstOrDefault(p => p.Strategies.Any(s => s.Equals(strategyId, StringComparison.OrdinalIgnoreCase)));
        if (match is null) return false;
        tickers = match.VerifiedMembers.Select(m => m.Ticker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    /// <summary>Returns the deduplicated sorted union of all Alpaca-verified tickers across every profile in this snapshot.</summary>
    public IReadOnlyList<string> AllVerifiedTickers() =>
        Profiles.SelectMany(p => p.VerifiedMembers.Select(m => m.Ticker))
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
