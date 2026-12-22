using System.Text.Json;
using TradingFlow.Application.Candidates;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Discovery;
using TradingFlow.Domain.Strategies;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Services;

/// <summary>
/// Adapts operational wishlist and Finviz reads to the application-owned
/// point-in-time universe workflow. It does not persist or admit candidates.
/// </summary>
public sealed class UniverseSourceResolver(
    IWishlistRepository wishlists,
    IScreenerSnapshotSource screener,
    TimeProvider timeProvider,
    ResearchScreenSources? researchScreens = null) : IUniverseSourceResolver
{
    private static readonly TimeSpan SourceLifetime = TimeSpan.FromSeconds(DiscoveryRuntimeConfig.DefaultSourceExpirySeconds);

    /// <summary>Reads the same operator source for either research horizon without changing its membership.</summary>
    public async Task<UniverseSourceCapture> ResolveAsync(
        UniverseSourceSelectionRequest source,
        string horizon,
        CancellationToken cancellationToken = default)
    {
        if (horizon.ToLowerInvariant() is not ("swing" or "day"))
        {
            throw new InvalidOperationException("Only day and swing universe resolution is supported.");
        }

        return source.SourceKind.Trim().ToLowerInvariant() switch
        {
            DiscoverySourceKinds.Wishlist => await ResolveWishlistAsync(source, cancellationToken),
            DiscoverySourceKinds.Finviz => await ResolveFinvizAsync(source, cancellationToken),
            DiscoverySourceKinds.ResearchScreen => ResolveResearchScreen(source),
            _ => throw new InvalidOperationException(
                $"Universe source '{source.SourceKind}' is not supported by the operator preview API.")
        };
    }

    /// <summary>Uses the paper mode to select the Finviz evidence contract and resolves the selected group ID once.</summary>
    public Task<UniverseSourceCapture> ResolvePaperAsync(
        UniverseSourceSelectionRequest source, string membershipMode, CancellationToken cancellationToken = default) =>
        source.SourceKind.Trim().ToLowerInvariant() switch
        {
            DiscoverySourceKinds.Wishlist => ResolveWishlistAsync(source, cancellationToken),
            DiscoverySourceKinds.Finviz => ResolveFinvizAsync(source, cancellationToken,
                requireBoundedMembership: membershipMode == PaperMembershipModes.RefreshSelectedSources),
            _ => throw new InvalidOperationException("Paper stock sources must be an editable stock group or a Finviz screen.")
        };

    /// <summary>Resolves the selected editable group only, allowing an empty current group to supply an observation.</summary>
    private async Task<UniverseSourceCapture> ResolveWishlistAsync(
        UniverseSourceSelectionRequest source,
        CancellationToken cancellationToken)
    {
        var id = source.WishlistId ??
                 (Guid.TryParse(source.SourceKey, out var parsed) ? parsed : Guid.Empty);
        if (id == Guid.Empty)
        {
            throw new InvalidOperationException("Wishlist source requires a wishlist ID.");
        }
        if (Guid.TryParse(source.SourceKey, out var keyId) && keyId != id)
            throw new InvalidOperationException("The selected stock group ID does not match its source key.");
        if (await wishlists.IsPreparationRevisionAsync(id, cancellationToken))
            throw new InvalidOperationException("Preparation revisions require their original validated handoff; they cannot be refreshed as ordinary wishlist sources.");
        var wishlist = await wishlists.GetByIdAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"Wishlist {id:D} was not found.");
        var observed = timeProvider.GetUtcNow().ToUniversalTime();
        var symbols = wishlist.Items
            .Where(item => item.Active)
            .Select(item => new DiscoverySymbolObservation(
                item.Ticker.Trim().ToUpperInvariant(),
                JsonSerializer.Serialize(new { wishlistId = id, wishlist.UpdatedAtUtc })))
            .ToArray();
        return new UniverseSourceCapture(
            DiscoverySourceKinds.Wishlist,
            id.ToString("D"),
            observed,
            observed + SourceLifetime,
            symbols,
            ProviderTimestampUtc: wishlist.UpdatedAtUtc.ToUniversalTime(),
            ProviderReference: $"wishlist:{id:D}");
    }

    /// <summary>
    /// Reads a published research screen after re-checking every fingerprint, and returns every stock its membership list
    /// (ranked list, or eligible.csv for a screen without a ranking) selects on any session; the plan narrows this to the
    /// stocks selected inside its window. Records the manifest and membership-list SHA-256 as the provider reference.
    /// Only reads files.
    /// </summary>
    private UniverseSourceCapture ResolveResearchScreen(UniverseSourceSelectionRequest source)
    {
        var screens = researchScreens ?? throw new InvalidOperationException("Research screens are not available in this host.");
        var screen = screens.ReadForPreview(source.SourceKey);
        var observed = timeProvider.GetUtcNow().ToUniversalTime();
        var symbols = screen.PoolSymbols(screen.Manifest.From, screen.Manifest.To)
            .Select(symbol => new DiscoverySymbolObservation(symbol, JsonSerializer.Serialize(new { researchScreen = screen.Name }))).ToArray();
        return new UniverseSourceCapture(DiscoverySourceKinds.ResearchScreen, screen.Name, observed, observed + SourceLifetime, symbols,
            ProviderReference: ResearchScreenSources.ProviderReference(screen));
    }

    /// <summary>Archives current screen membership and returns the exact query sent, without retaining the mutable alias.</summary>
    private async Task<UniverseSourceCapture> ResolveFinvizAsync(
        UniverseSourceSelectionRequest source,
        CancellationToken cancellationToken,
        bool requireBoundedMembership = false)
    {
        var query = String.IsNullOrWhiteSpace(source.Query) ? source.SourceKey : source.Query;
        if (String.IsNullOrWhiteSpace(query))
        {
            throw new InvalidOperationException("Finviz source requires a saved-view key or query.");
        }
        var result = requireBoundedMembership
            ? await screener.ReadMembershipAsync(query, resolveSavedScreen: true, cancellationToken)
            : await screener.PreviewAsync(query, ScreenerScope.Swing, source.WishlistId, cancellationToken);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(result.Error ?? "Finviz swing screen failed.");
        }
        if (result.Notice is { } outdated)
            throw new InvalidOperationException(outdated);
        // The nightly list stays in force until the next one is saved, so it is observed now and dated by its delivery time.
        var observed = timeProvider.GetUtcNow().ToUniversalTime();
        var symbols = result.SymbolDetails.Count > 0
            ? result.SymbolDetails.Select(item => new DiscoverySymbolObservation(
                item.Symbol,
                JsonSerializer.Serialize(new { vendorReportedRvol = item.VendorReportedRvol }))).ToArray()
            : result.Symbols.Select(symbol => new DiscoverySymbolObservation(symbol)).ToArray();
        if (!requireBoundedMembership && symbols.Length == 0)
            throw new InvalidOperationException("Finviz returned no stocks with verifiable membership.");
        return new UniverseSourceCapture(
            DiscoverySourceKinds.Finviz,
            result.NormalizedQuery,
            observed,
            observed + SourceLifetime,
            symbols,
            ProviderTimestampUtc: result.ProviderTimestampUtc?.ToUniversalTime(),
            ProviderReference: result.RawReference);
    }
}

public sealed class StrategyIdentityResolver(ConfigCatalogService catalog) : IStrategyIdentityResolver
{
    /// <summary>Requires an exact research catalog identity without opening the daily-only operational path.</summary>
    public async Task RequireBacktestStrategyAsync(StrategyReference strategy, CancellationToken cancellationToken = default)
    {
        var options = await catalog.GetStrategiesAsync(StrategySelectionMode.Backtest, cancellationToken);
        if (!options.Any(item => item.Identity.StrategyId == strategy.StrategyId &&
            item.Identity.SemanticVersion == strategy.SemanticVersion &&
            item.Identity.ContentSha256.Equals(strategy.ContentSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Strategy '{strategy.StrategyId}@{strategy.SemanticVersion}' is not authorized with the supplied content hash.");
    }

    /// <summary>Checks the unchanged daily-primary operational selection and authorization restrictions.</summary>
    public async Task RequireSwingStrategyAsync(
        StrategyReference strategy,
        string mode,
        CancellationToken cancellationToken = default)
    {
        var selectionMode = mode.Trim().ToLowerInvariant() switch
        {
            "backtest" => StrategySelectionMode.Backtest,
            "paper_experiment" => StrategySelectionMode.RunPaperExperiment,
            "paper_shadow" => StrategySelectionMode.RunPaperShadow,
            "live" => StrategySelectionMode.RunLive,
            "diagnostic_replay" => StrategySelectionMode.DiagnosticReplay,
            _ => throw new InvalidOperationException($"Candidate mode '{mode}' is invalid.")
        };
        var option = (await catalog.GetStrategiesAsync(selectionMode, cancellationToken))
            .SingleOrDefault(item =>
                item.Identity.StrategyId.Equals(strategy.StrategyId, StringComparison.Ordinal) &&
                item.Identity.SemanticVersion.Equals(strategy.SemanticVersion, StringComparison.Ordinal) &&
                item.Identity.ContentSha256.Equals(strategy.ContentSha256, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Strategy '{strategy.StrategyId}@{strategy.SemanticVersion}' is not authorized with the supplied content hash.");
        if (!option.Definition.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only daily-primary swing strategy artifacts are supported.");
        }
    }
}
