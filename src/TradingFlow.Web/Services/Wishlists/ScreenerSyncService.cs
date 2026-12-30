using System.Web;
using Microsoft.EntityFrameworkCore;
using TradingFlow.Data.Context;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Finviz;
using TradingFlow.Web.Services.ScreenCaptures;

namespace TradingFlow.Web.Services.Wishlists;

/// <summary>
/// Horizon a screener result belongs to. TradingFlow supports swing discovery.
/// </summary>
public enum ScreenerScope
{
    Swing
}

/// <summary>
/// What a screener query would return, without changing anything.
/// </summary>
/// <param name="Scope">Swing.</param>
/// <param name="Name">Operator-facing name: the saved screener, or the query itself.</param>
/// <param name="NormalizedQuery">The filters the list was saved with.</param>
/// <param name="Symbols">Every symbol the screen returned.</param>
/// <param name="NotInWishlist">Symbols not already active in the compared wishlist.</param>
/// <param name="SyncedAtUtc">When Finviz delivered the list.</param>
/// <param name="SessionKey">Reserved for provider diagnostics; null for swing.</param>
/// <param name="Error">Why the read failed, or null when it succeeded.</param>
public sealed record ScreenerSyncResult(
    ScreenerScope Scope,
    string Name,
    string NormalizedQuery,
    IReadOnlyList<string> Symbols,
    IReadOnlyList<string> NotInWishlist,
    DateTimeOffset SyncedAtUtc,
    string? SessionKey,
    string? Error)
{
    public bool Succeeded => Error is null;
    public int TotalCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> AllSymbols { get; init; } = [];

    /// <summary>The list's rows as Finviz saved them, for example with each stock's sector and industry.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<FinvizScreenerRow> Rows { get; init; } = [];

    /// <summary>
    /// Provider values retained for discovery display and audit only. Strategy
    /// admission must calculate RVOL from Alpaca market evidence.
    /// </summary>
    public IReadOnlyList<ScreenerSymbolResult> SymbolDetails { get; init; } = [];
    public DateTimeOffset? ProviderTimestampUtc { get; init; }

    public string? RawReference { get; init; }

    /// <summary>Text safe to show beside the list: why it is not the newest one, or why none has been saved yet.</summary>
    public string? Notice { get; init; }

    public static ScreenerSyncResult Failed(ScreenerScope scope, string name, string query, string error) =>
        new(scope, name, query, [], [], DateTimeOffset.UtcNow, null, error);
}

public sealed record ScreenerSymbolResult(
    string Symbol,
    decimal? VendorReportedRvol,
    string? Company = null,
    string? Sector = null,
    decimal? MarketCapMillions = null);

/// <summary>
/// Point-in-time screener read used when resolving an immutable run universe.
/// </summary>
public interface IScreenerSnapshotSource
{
    Task<ScreenerSyncResult> PreviewAsync(
        string input,
        ScreenerScope scope,
        Guid? wishlistId,
        CancellationToken cancellationToken);

    /// <summary>Reads strictly validated membership, optionally resolving a saved screen at review time only.</summary>
    Task<ScreenerSyncResult> ReadMembershipAsync(
        string input, bool resolveSavedScreen, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Strict Finviz membership capture is unavailable.");
}

/// <summary>
/// Says which stocks a Finviz screen contains, from the list saved after the last close. It never contacts Finviz:
/// the nightly job reads every saved screen once and this class reads those files.
///
/// Four input shapes are accepted and normalised to one query: a catalogued Finviz signal (<c>signal:code</c>), a full
/// Finviz Elite URL, the name of a saved screener preset, or a bare query string. A query that belongs to no saved
/// screen has no nightly list, so it is refused with an explanation instead of being fetched.
/// </summary>
public sealed class ScreenerSyncService(IDbContextFactory<TradingFlowDbContext> dbFactory, IWishlistRepository wishlists,
    SavedFinvizListReader savedLists, ILogger<ScreenerSyncService> logger) : IScreenerSnapshotSource
{
    private const int MembershipLimit = 250;
    private const string NeverSaved = "No Finviz list has been saved for these filters. Lists are saved once a night, " +
        "30 minutes after the US market closes (normally 10:30 PM), for your saved screens only. Stock groups shows each screen's last attempt.";

    /// <summary>
    /// Reads the saved list and compares it with <paramref name="wishlistId"/>.
    /// Adds nothing: the caller decides whether to import.
    /// </summary>
    public async Task<ScreenerSyncResult> PreviewAsync(
        string input,
        ScreenerScope scope,
        Guid? wishlistId,
        CancellationToken cancellationToken)
    {
        if (String.IsNullOrWhiteSpace(input))
        {
            return ScreenerSyncResult.Failed(scope, "No screen", String.Empty, "Paste a Finviz URL, a saved screener name, or a query string.");
        }

        var (name, query) = await NormalizeAsync(input, scope, cancellationToken);
        if (String.IsNullOrWhiteSpace(query))
        {
            return ScreenerSyncResult.Failed(scope, name, String.Empty, "No screener filter could be read from that input.");
        }

        SavedFinvizList? list;
        try
        {
            list = await savedLists.ReadAsync(query, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The saved Finviz list could not be read for {Query}.", query);
            return ScreenerSyncResult.Failed(scope, name, query, "The saved Finviz list could not be read; the site log has the details.");
        }
        if (list is null)
            return ScreenerSyncResult.Failed(scope, name, query, NeverSaved) with { Notice = NeverSaved };

        var details = Describe(list);
        var symbols = details.Take(MembershipLimit).Select(row => row.Symbol).ToArray();
        var existing = await ActiveSymbolsAsync(wishlistId, cancellationToken);
        return new ScreenerSyncResult(scope, name, FinvizClient.CanonicalizeScheduledSelection(query), symbols,
            symbols.Where(symbol => !existing.Contains(symbol)).ToArray(), list.ReceivedAtUtc, null, null)
        {
            AllSymbols = details.Select(row => row.Symbol).ToArray(),
            Rows = list.Rows,
            TotalCount = details.Length,
            SymbolDetails = details.Take(MembershipLimit).ToArray(),
            ProviderTimestampUtc = list.ReceivedAtUtc,
            RawReference = list.ArchiveReference,
            Notice = list.OutdatedReason
        };
    }

    /// <summary>
    /// Supplies the stocks a paper run may trade. A missing, empty or outdated list throws, so a failed night grants no
    /// new entries. The saved screen's name is resolved only at review time.
    /// </summary>
    public async Task<ScreenerSyncResult> ReadMembershipAsync(
        string input, bool resolveSavedScreen, CancellationToken cancellationToken)
    {
        var scope = ScreenerScope.Swing;
        var (name, selection) = resolveSavedScreen
            ? await NormalizeAsync(input, scope, cancellationToken, forMembership: true)
            : (input, input);
        var query = FinvizClient.CanonicalizeScheduledSelection(selection);
        if (String.IsNullOrWhiteSpace(query))
            throw new InvalidOperationException("Choose a saved Finviz screen or a filter list.");

        var list = await savedLists.ReadAsync(query, cancellationToken) ?? throw new InvalidOperationException(NeverSaved);
        if (list.OutdatedReason is { } outdated)
            throw new InvalidOperationException(outdated);
        if (list.Rows.Count == 0)
            throw new InvalidDataException($"The Finviz list saved for {list.SessionDate:d MMM yyyy} contains no stocks.");
        var details = Describe(list).Take(MembershipLimit).ToArray();
        return new(scope, name, query, details.Select(row => row.Symbol).ToArray(), [], list.ReceivedAtUtc, null, null)
        {
            TotalCount = list.Rows.Count,
            SymbolDetails = details,
            ProviderTimestampUtc = list.ReceivedAtUtc,
            RawReference = list.ArchiveReference
        };
    }

    // Order the saved rows by symbol; the file check has already rejected blank and duplicate symbols.
    private static ScreenerSymbolResult[] Describe(SavedFinvizList list) => list.Rows
        .OrderBy(row => row.Ticker, StringComparer.Ordinal)
        .Select(row => new ScreenerSymbolResult(row.Ticker, row.RelativeVolume, row.Company, row.Sector, row.MarketCapMillions))
        .ToArray();

    // Read the stock group the caller compares against; no group means nothing is already followed.
    private async Task<HashSet<string>> ActiveSymbolsAsync(Guid? wishlistId, CancellationToken cancellationToken)
    {
        var wishlist = wishlistId is { } id ? await wishlists.GetByIdAsync(id, cancellationToken) : null;
        return (wishlist?.Items ?? []).Where(item => item.Active).Select(item => item.Ticker.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the four accepted input shapes to one Finviz filter query.
    /// </summary>
    private async Task<(string Name, string Query)> NormalizeAsync(
        string input,
        ScreenerScope scope,
        CancellationToken cancellationToken,
        bool forMembership = false)
    {
        var trimmed = input.Trim();

        // 0. A built-in Finviz signal from the desk catalogue (signal:code). Only
        //    catalogued codes resolve; an unknown one falls through as a query.
        if (FinvizSignalCatalog.TryResolveInput(trimmed, out var signal))
        {
            return ($"Finviz · {signal.Label}", signal.Query);
        }

        // 1. A full Finviz URL: the filters (f=) and the signal (s=) both decide
        //    which stocks the screen returns, so both are kept. View, order and
        //    auth are not ours to forward.
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var selecting = forMembership
                ? FinvizClient.CanonicalizeScheduledSelection(uri.Query)
                : ScreenerPresetService.SelectingParameters(uri.Query);
            return (String.IsNullOrWhiteSpace(selecting) ? trimmed : $"Finviz screen {selecting}", selecting);
        }

        // 2. A saved swing screener preset, matched by name.
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var category = scope.ToString();
        var preset = await db.ScreenerPresets
            .FirstOrDefaultAsync(
                candidate => candidate.Name == trimmed && candidate.Category == category,
                cancellationToken)
            ?? await db.ScreenerPresets.FirstOrDefaultAsync(candidate => candidate.Name == trimmed, cancellationToken);
        if (preset is not null)
        {
            return (preset.Name, preset.FilterQuery);
        }

        // 3. Membership must preserve every selecting parameter. An unresolved name is not a bare filter list.
        if (forMembership)
        {
            if (!trimmed.Contains('=') && (!trimmed.Contains('_') || trimmed.Any(Char.IsWhiteSpace)))
                return (trimmed, String.Empty);
            return ($"Query {trimmed}", trimmed);
        }
        var query = trimmed.StartsWith("f=", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        return ($"Query {query}", query);
    }
}
