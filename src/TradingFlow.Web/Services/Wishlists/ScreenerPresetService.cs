using Microsoft.EntityFrameworkCore;
using TradingFlow.Data.Context;
using TradingFlow.Domain.Wishlists;

namespace TradingFlow.Web.Services.Wishlists;

/// <summary>
/// Named Finviz screens the operator keeps.
///
/// Finviz Elite exposes exactly one screener call - hand it filters, get a CSV
/// back. There is no endpoint that lists the screens you saved in the Finviz
/// browser UI, so the list of named screens has to live here. That is what this
/// is: the local catalogue, not a mirror of anything remote.
///
/// Every preset is a swing-universe screen.
/// </summary>
public sealed class ScreenerPresetService
{
    private readonly IDbContextFactory<TradingFlowDbContext> dbFactory;
    private readonly TimeProvider timeProvider;

    public ScreenerPresetService(
        IDbContextFactory<TradingFlowDbContext> dbFactory,
        TimeProvider timeProvider)
    {
        this.dbFactory = dbFactory;
        this.timeProvider = timeProvider;
    }

    /// <summary>Every saved preset, newest first, optionally narrowed to one horizon.</summary>
    public async Task<IReadOnlyList<ScreenerPreset>> ListAsync(
        ScreenerScope? scope,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.ScreenerPresets.AsNoTracking();
        if (scope is { } wanted)
        {
            var category = wanted.ToString();
            query = query.Where(preset => preset.Category == category);
        }

        return await query
            .OrderBy(preset => preset.Category)
            .ThenBy(preset => preset.Name)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Creates or updates a preset by name within its horizon.
    /// </summary>
    /// <remarks>
    /// Saving is idempotent on (name, horizon): re-saving the same name replaces
    /// the query rather than accumulating near-duplicates the operator then has
    /// to tell apart. Editing the query clears the verification, because a
    /// verification describes the query that was scored, not the name.
    /// </remarks>
    public async Task<ScreenerPreset> SaveAsync(
        string name,
        ScreenerScope scope,
        string filterQuery,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(filterQuery);

        var trimmedName = name.Trim();
        var category = scope.ToString();
        var normalizedQuery = NormalizeQuery(filterQuery);
        var now = timeProvider.GetUtcNow();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.ScreenerPresets
            .FirstOrDefaultAsync(
                preset => preset.Name == trimmedName && preset.Category == category,
                cancellationToken);

        if (existing is null)
        {
            existing = new ScreenerPreset
            {
                Id = Guid.NewGuid(),
                Name = trimmedName,
                Category = category,
                FilterQuery = normalizedQuery,
                IsVerified = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.ScreenerPresets.Add(existing);
        }
        else
        {
            if (!String.Equals(existing.FilterQuery, normalizedQuery, StringComparison.Ordinal))
            {
                // The score belonged to the old query. Keeping it would let a
                // rewritten screen inherit a verification it never earned.
                existing.IsVerified = false;
                existing.AverageMlScore = null;
            }
            existing.FilterQuery = normalizedQuery;
            existing.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return existing;
    }

    /// <summary>
    /// Adds the screens from the repository file that are not saved yet and returns the added names. A name already in use
    /// is left as the operator has it, and a screen that was read on an earlier night and then deleted is not added again.
    /// </summary>
    public async Task<IReadOnlyList<string>> AddStrategyScreensAsync(string path, CancellationToken cancellationToken)
    {
        var screens = System.Text.Json.JsonSerializer.Deserialize<StrategyScreen[]>(
            await File.ReadAllTextAsync(path, cancellationToken), System.Text.Json.JsonSerializerOptions.Web) ?? [];
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var saved = await db.ScreenerPresets.Select(preset => preset.Name).ToListAsync(cancellationToken);
        var ids = screens.Select(screen => screen.Id).ToArray();
        var alreadyUsed = await db.FinvizCaptureSlots.Where(slot => ids.Contains(slot.PresetId))
            .Select(slot => slot.PresetId).Distinct().ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var added = screens.Where(screen => !saved.Contains(screen.Name) && !alreadyUsed.Contains(screen.Id)).ToArray();
        db.ScreenerPresets.AddRange(added.Select(screen => new ScreenerPreset
        {
            Id = screen.Id, Name = screen.Name, Category = ScreenerScope.Swing.ToString(),
            FilterQuery = NormalizeQuery(screen.Filters), CreatedAtUtc = now, UpdatedAtUtc = now
        }));
        await db.SaveChangesAsync(cancellationToken);
        return added.Select(screen => screen.Name).ToArray();
    }

    // One entry of configs/paper/strategy-finviz-screens.json; the fixed ID recognises a screen that was deleted on purpose.
    private sealed record StrategyScreen(Guid Id, string Name, string Filters);

    public async Task DeleteAsync(Guid presetId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var preset = await db.ScreenerPresets.FindAsync([presetId], cancellationToken);
        if (preset is null)
        {
            return;
        }

        db.ScreenerPresets.Remove(preset);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Reduces the three shapes an operator has to hand - a Finviz Elite URL, a
    /// bare <c>f=</c> string, or the filter list itself - to the filter list.
    /// </summary>
    /// <remarks>
    /// The same normalisation the desk applies when reading an ad-hoc query, so a
    /// screen saved from a pasted URL and the same screen typed by hand produce
    /// one preset rather than two.
    /// </remarks>
    internal static string NormalizeQuery(string input)
    {
        var trimmed = input.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var query = SelectingParameters(uri.Query);
            return String.IsNullOrWhiteSpace(query) ? trimmed : query;
        }

        return trimmed.StartsWith("f=", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains('&')
            ? trimmed[2..]
            : trimmed;
    }

    /// <summary>
    /// The parameters that decide which stocks a Finviz screen returns - filters
    /// (<c>f</c>) and signal (<c>s</c>) - from a URL query string. A filters-only
    /// screen reduces to the bare filter list, the stored form a hand-typed screen
    /// also takes, so the two save as one preset. The Finviz client sends a bare
    /// list as <c>f=</c>.
    /// </summary>
    internal static string SelectingParameters(string urlQuery)
    {
        var parameters = System.Web.HttpUtility.ParseQueryString(urlQuery);
        var filter = parameters["f"]?.Trim();
        var signal = parameters["s"]?.Trim();
        if (String.IsNullOrWhiteSpace(signal))
        {
            return filter ?? String.Empty;
        }

        return String.IsNullOrWhiteSpace(filter) ? $"s={signal}" : $"f={filter}&s={signal}";
    }
}
