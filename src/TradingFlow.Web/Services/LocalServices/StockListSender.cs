using System.Collections.Concurrent;
using System.Diagnostics;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>One local service that follows this site's stock lists. Off by default, so a test or a second copy of the site can never change what is collected.</summary>
/// <param name="Funds">Funds the service follows at any time, whatever lists exist; none when null.</param>
public sealed record StockListTarget(string Service, bool IsOn, IReadOnlyCollection<string>? Funds = null);

/// <summary>
/// Keeps a local service, for candles or for news, following the right stocks: every list on the desk's short list without anyone opening it, and other
/// stock groups or saved Finviz screens from their first opening on. Each list follows its source: a screen's new nightly stocks replace the old ones, and a deleted group or screen is removed. Held
/// stocks are a list of their own, so a bought stock is followed until it is sold, whatever happens to the other lists.
/// It reads lists and positions only; it changes no group and sends no order.
/// </summary>
public sealed class StockListSender(
    DeskSources sources, IDeskAccountReader account, IStockListClient client, StockListTarget target,
    ILogger<StockListSender> logger) : BackgroundService
{
    /// <summary>The list with the stocks of all open positions.</summary>
    public const string Held = "held";

    /// <summary>The list with the sector funds, whose news is shown beside a stock's own.</summary>
    public const string SectorFunds = "sector-funds";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    // Every account read asks Alpaca twice and is archived, so positions are read less often than lists.
    private static readonly TimeSpan HeldInterval = TimeSpan.FromMinutes(5);
    private long? heldRead;
    private readonly ConcurrentDictionary<string, bool> opened = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> sent = new(StringComparer.Ordinal);
    // Lists whose incompleteness was logged, so it is logged once.
    private readonly HashSet<string> incomplete = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim wake = new(0, 1);
    private string? lastProblem;

    /// <summary>Notes that a person opened this desk source. It returns at once, so a page never waits for the service.</summary>
    public void Opened(string key)
    {
        if (!target.IsOn || !IsCollected(key) || !opened.TryAdd(key, true)) return;
        if (wake.CurrentCount == 0) try { wake.Release(); } catch (SemaphoreFullException) { }
    }

    // Entries of the short list, groups, all groups together and saved Finviz screens; not the single Market Predictor or earnings lists.
    private static bool IsCollected(string key) => key == "all" || key.StartsWith(DeskSources.GroupKeyPrefix, StringComparison.Ordinal) || key.StartsWith("wishlist:", StringComparison.Ordinal) || key.StartsWith("saved:", StringComparison.Ordinal);

    /// <summary>Brings the lists up to date every minute, and at once when a source is opened for the first time.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!target.IsOn) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Report(await UpdateAsync(stoppingToken), null);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                // The service may have started anew, so everything is sent again next time.
                sent.Clear();
                Report("It cannot be reached.", error);
            }

            await wake.WaitAsync(CheckInterval, stoppingToken);
        }
    }

    /// <summary>
    /// Compares every given list with its source. Held stocks go first, so a bought stock never falls out in between. While the positions
    /// cannot be read, stocks are only added, because one of those that would go may have been bought. Returns why something could not be
    /// done, for example because there are too many stocks; the other lists are still brought up to date.
    /// </summary>
    internal async Task<string?> UpdateAsync(CancellationToken cancellationToken)
    {
        var given = await client.ReadListsAsync(cancellationToken);
        foreach (var lost in sent.Keys.Except(given.Keys, StringComparer.Ordinal).ToArray()) sent.Remove(lost);
        var isHeldKnown = await UpdateHeldAsync(isRecentEnough: true, cancellationToken);
        if (target.Funds is { Count: > 0 } funds) await SendAsync(SectorFunds, funds, cancellationToken);
        var catalog = await sources.CatalogAsync(cancellationToken);
        var existing = catalog.Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        string? problem = null;
        foreach (var name in given.Keys.Where(IsCollected).Union(opened.Keys, StringComparer.Ordinal)
            .Union(catalog.Where(source => source.IsOnShortList).Select(source => source.Key), StringComparer.Ordinal).ToArray())
            try
            {
                isHeldKnown &= existing.Contains(name) ? await UpdateListAsync(name, given.GetValueOrDefault(name, []), cancellationToken) : await RemoveAsync(name, cancellationToken);
            }
            catch (HttpRequestException refused) when (refused.StatusCode is not null)
            {
                problem = $"{name}: {refused.Message}";
            }

        return isHeldKnown ? problem : "The positions cannot be read, so no stock is taken off the lists.";
    }

    // Sends the stocks of all open positions and says whether they are known. When the account cannot be read the last list stays.
    private async Task<bool> UpdateHeldAsync(bool isRecentEnough, CancellationToken cancellationToken)
    {
        if (isRecentEnough && sent.ContainsKey(Held) && heldRead is { } read && Stopwatch.GetElapsedTime(read) < HeldInterval) return true;
        var positions = await account.ReadAsync(cancellationToken);
        heldRead = null;
        if (!positions.Available) return false;
        await SendAsync(Held, positions.Holdings.Where(holding => holding.Quantity != 0).Select(holding => holding.Symbol), cancellationToken);
        heldRead = Stopwatch.GetTimestamp();
        return true;
    }

    // Sends a source's present stocks. Positions are read again before a list changes, so a stock bought a moment ago is not lost; when they
    // cannot be read the old stocks stay too, and false is returned. A list that could not be read completely only adds stocks.
    private async Task<bool> UpdateListAsync(string name, string[] before, CancellationToken cancellationToken)
    {
        var selection = await sources.ResolveAsync(name, cancellationToken);
        if (selection.Error is not null || selection.AllSymbols.Count != selection.TotalCount)
        {
            var known = selection.AllSymbols.Union(before, StringComparer.Ordinal).ToArray();
            if (known.Length > 0) await SendAsync(name, known, cancellationToken);
            if (incomplete.Add(name)) logger.LogWarning("The {Service} service gets new stocks of {List} but keeps the old ones, because the list is incomplete: {Reason}", target.Service, name, selection.Error);
            return true;
        }

        incomplete.Remove(name);
        if (IsSent(name, selection.AllSymbols)) return true;
        var isHeldKnown = before.Length == 0 || await UpdateHeldAsync(isRecentEnough: false, cancellationToken);
        await SendAsync(name, isHeldKnown ? selection.AllSymbols : selection.AllSymbols.Union(before, StringComparer.Ordinal), cancellationToken);
        return isHeldKnown;
    }

    // Whether the service already has exactly these stocks for the list.
    private bool IsSent(string name, IEnumerable<string> stocks) => sent.TryGetValue(name, out var last) && last == ContentOf(stocks);

    // The stocks in a fixed order, to compare two lists.
    private static string ContentOf(IEnumerable<string> stocks) => String.Join(',', stocks.Order(StringComparer.Ordinal));

    // Sends a list only when it differs from what was sent last.
    private async Task SendAsync(string name, IEnumerable<string> stocks, CancellationToken cancellationToken)
    {
        var symbols = stocks.ToArray();
        if (IsSent(name, symbols)) return;
        await client.SaveListAsync(name, symbols, cancellationToken);
        sent[name] = ContentOf(symbols);
        logger.LogInformation("The {Service} service follows {Count} stocks for {List}.", target.Service, symbols.Length, name);
    }

    // Ends the collection for a deleted group or screen, unless the positions cannot be read; then it returns false.
    private async Task<bool> RemoveAsync(string name, CancellationToken cancellationToken)
    {
        if (!await UpdateHeldAsync(isRecentEnough: false, cancellationToken)) return false;
        await client.RemoveListAsync(name, cancellationToken);
        sent.Remove(name);
        opened.TryRemove(name, out _);
        logger.LogInformation("The {Service} service no longer follows {List}, because it was deleted.", target.Service, name);
        return true;
    }

    // Logs a problem once, not every minute.
    private void Report(string? problem, Exception? error)
    {
        if (problem is not null && problem != lastProblem) logger.LogWarning(error, "The stock lists of the {Service} service could not be updated: {Problem}", target.Service, problem);
        lastProblem = problem;
    }
}
