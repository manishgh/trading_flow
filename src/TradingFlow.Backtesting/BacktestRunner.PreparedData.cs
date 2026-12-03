using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Domain.Research;

namespace TradingFlow.Backtesting;

public sealed partial class BacktestRunner
{
    /// <summary>Preserves already authorized runtime identities while a replacement borrows its verified immutable market handle.</summary>
    public Task<BacktestResult> RunVerifiedPreparedReplayAsync(BacktestRunConfig run, AuthorizedRuntimeStrategy[] strategies,
        DateTimeOffset startedAt, string resultPath, PreparedMarketDataRequestReference reference,
        CancellationToken token, IProgress<BacktestProgress>? progress = null)
    {
        if (preparedData is null || strategies.Length == 0 || strategies.Any(strategy => strategy.SelectionMode != StrategySelectionMode.Backtest))
            throw new InvalidDataException("Prepared replay requires a verified market handle and authorized backtest strategies.");
        foreach (var strategy in strategies)
            strategyArtifacts.RequireEnabledIfKnown(strategy.Definition);
        return RunValidatedAsync(run, strategies, startedAt, resultPath, token, progress, reference);
    }

    /// <summary>Recovery uses its admitted cutoff before workspace creation; a changed request cannot supply a replacement clock.</summary>
    private static async Task<BacktestRunConfig> ResolveAdmittedRollingEndAsync(BacktestRunConfig run,
        PreparedMarketDataRequestReference? reference, CancellationToken token)
    {
        if (reference is null || !run.TimeWindow.Type.Equals("rolling", StringComparison.OrdinalIgnoreCase) || run.TimeWindow.End is not null)
            return run;
        var request = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, token);
        return run with { TimeWindow = run.TimeWindow with { End = request.EvaluationCutoffUtc } };
    }

    /// <summary>Verifies and leases real source evidence before retrospective evaluation; ordinary frozen unit/replay sources retain their path.</summary>
    private async Task EnsurePreparedDataAsync(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies,
        CancellationToken token, IProgress<BacktestProgress>? progress)
    {
        var retrospective = RetrospectiveWishlistExecution.Current;
        if (retrospective is not null && preparedDataReference is null)
            throw new InvalidDataException("Retrospective wishlist simulation cannot use an injected provider or CSV fallback without its admitted prepared-data request.");
        if (preparedData is not null)
        {
            retrospective?.RecordVerifiedPreparation(preparedData);
            return;
        }
        if (preparedDataReference is null && marketDataProviderFactory is not null) return;
        // Local CSVs retain their existing file-declared diagnostic path; they have no archived provider coverage claim.
        if (preparedDataReference is null && run.Provider.Equals("csv", StringComparison.OrdinalIgnoreCase)) return;
        if (_transientArtifactRoot is null)
            throw new InvalidOperationException("Provider preparation requires an owned execution workspace.");
        var service = new PreparedMarketDataService(_dataProviders, marketDataProviderFactory, preparedDataBindingStore);
        if (preparedDataReference is not null)
            preparedData = await service.PrepareAsync(preparedDataReference, progress, token);
        else
        {
            var logical = CandidateIdentityConfiguration(run);
            var cutoff = logical.TimeWindow.End ?? DateTimeOffset.UtcNow;
            var request = new PreparedMarketDataRequest(1, preparedComparisonId
                ?? throw new InvalidOperationException("Preparation needs a stable execution identity."), cutoff,
                [new(logical.RunName, logical with { Strategies = [] }, strategies.ToArray())]);
            preparedData = await service.PrepareAsync(request, progress, token);
        }
        ownsPreparedData = true;
        retrospective?.RecordVerifiedPreparation(preparedData);
        progress?.Report(new BacktestProgress("candles_ready", "The comparison's fixed candles and calendars are ready.",
            null, 0, 0, PreparedMarketData: preparedData.Summary));
    }

    /// <summary>Stamps both returned and persisted results with the verified retrospective membership and source-snapshot facts.</summary>
    private static BacktestResult AttachRetrospectiveProvenance(BacktestResult result, BacktestRunConfig run)
    {
        if (RetrospectiveWishlistExecution.Current is { } retrospective)
            result = result with { RetrospectiveWishlist = retrospective.RequireResult(result.PreparedMarketData) };
        if (run.Universe?.RetrospectiveSubset is not { } subset) return result;
        _ = subset.ReadSymbols();
        var screen = run.Universe.RankedMembership ?? throw new InvalidDataException("Retrospective subset lost its original screen.");
        var prepared = result.PreparedMarketData ?? throw new InvalidDataException("Retrospective subset requires verified prepared market data.");
        return result with
        {
            RetrospectiveSubset = new(subset.OriginalPlanSha256!, subset.SymbolsSha256, subset.SourceSha256,
                subset.ObservedAtUtc, subset.SelectionRule, screen.ManifestSha256, prepared.SnapshotSha256,
                "Diagnostic only. The later-observed cohort intersects the original dated screen; historical market capitalization and contemporaneous cohort membership are unproved."),
            UniversePromotion = new(false, (result.UniversePromotion?.Failures ?? []).Append("retrospective_subset_not_promotion_eligible").ToArray())
        };
    }

    /// <summary>Releases only leases created by this execution; nested workspaces share the parent's immutable selection.</summary>
    internal void ReleasePreparedData()
    {
        if (!ownsPreparedData) return;
        preparedData?.Dispose();
        preparedData = null;
        ownsPreparedData = false;
    }
}
