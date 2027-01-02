using TradingFlow.Alpaca;
using TradingFlow.Domain.Wishlists;

namespace TradingFlow.Web.Services.Desk;

/// <summary>A saved Finviz screen on which a strategy's rules are checked every night; <paramref name="Strategy"/> is its "id@version". <paramref name="Symbols"/> are the entry's fixed stocks or funds, which are checked too, or alone when <paramref name="IsForSymbolsOnly"/>. <paramref name="ShowsCatalyst"/> is <see cref="DeskGroup.ShowsCatalyst"/>.</summary>
public sealed record StrategyScreen(DeskSource? Screen, string Name, string GroupName, string Strategy, IReadOnlyList<string> Symbols, bool ShowsCatalyst, bool IsForSymbolsOnly = false);

/// <summary>The entries of the short group list and their stocks.</summary>
public sealed partial class DeskSources
{
    /// <summary>Key prefix of the short list's entries from configs/desk-groups.json.</summary>
    public const string GroupKeyPrefix = "group:";

    private IReadOnlyList<DeskGroup> ShortGroups => shortList?.Groups.Where(group => !group.MarketPredictor || marketPredictor is { IsConfigured: true }).ToArray() ?? [];

    /// <summary>Puts the short list first: Market Predictor, the operator's groups, then the strategy lists. Without a short list the catalogue stays as it is.</summary>
    private IReadOnlyList<DeskSource> WithShortList(IReadOnlyList<DeskSource> catalog)
    {
        if (ShortGroups.Count == 0) return catalog;
        var own = catalog.Where(source => source.Key.StartsWith("wishlist:", StringComparison.Ordinal)).Select(source => source with { IsOnShortList = true }).ToArray();
        var entries = ShortGroups.ToLookup(group => group.MarketPredictor, group => new DeskSource(GroupKeyPrefix + group.Key, group.Name,
            group.MarketPredictor ? "Market Predictor" : "Strategy lists", group.Description) { IsOnShortList = true, NoStrategyCheck = group.NoStrategyCheck });
        return [.. entries[true], .. own, .. entries[false], .. catalog.Where(source => !source.Key.StartsWith("wishlist:", StringComparison.Ordinal))];
    }

    /// <summary>All stocks of the short list, without duplicates; a part that cannot be read is left out.</summary>
    public async Task<IReadOnlyList<string>> ShortListStocksAsync(CancellationToken ct)
    {
        var stocks = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var source in (await CatalogAsync(ct)).Where(source => source.IsOnShortList))
            stocks.UnionWith((await ResolveAsync(source.Key, ct)).AllSymbols);
        return stocks.ToArray();
    }

    /// <summary>The saved Finviz screens an entry's strategy checks read their stocks from.</summary>
    public async Task<IReadOnlyList<DeskSource>> ScreensOfGroupAsync(string key, CancellationToken ct)
    {
        var group = ShortGroups.Single(group => GroupKeyPrefix + group.Key == key);
        return FindScreens(group, await CatalogAsync(ct)).Found.Select(screen => screen.Source).ToArray();
    }

    /// <summary>The Finviz screens for which the settings name a strategy. One that is no longer saved under its name comes without its list.</summary>
    public async Task<IReadOnlyList<StrategyScreen>> StrategyScreensAsync(CancellationToken ct)
    {
        var saved = (await CatalogAsync(ct)).Where(source => source.Key.StartsWith("saved:", StringComparison.Ordinal)).ToLookup(source => source.Name, StringComparer.OrdinalIgnoreCase);
        return ShortGroups.SelectMany(group => group.Screens.Where(screen => screen.Strategy is not null)
            .SelectMany(screen => ChecksOf(group, screen, saved[screen.Name].FirstOrDefault()))).ToArray();
    }

    // One check for the list and the fixed stocks together, or one for each when the settings name a second strategy for the fixed stocks.
    private static IEnumerable<StrategyScreen> ChecksOf(DeskGroup group, DeskGroupScreen screen, DeskSource? saved)
    {
        yield return new(saved, screen.Name, group.Name, screen.Strategy!, screen.SymbolsStrategy is null ? group.Symbols : [], group.ShowsCatalyst);
        if (screen.SymbolsStrategy is { } other) yield return new(saved, screen.Name, group.Name, other, group.Symbols, group.ShowsCatalyst, IsForSymbolsOnly: true);
    }

    /// <summary>The entries whose fixed stocks are checked with a same-day strategy.</summary>
    public IReadOnlyList<DeskGroup> IntradayGroups => ShortGroups.Where(group => group.Strategy is not null).ToArray();

    /// <summary>Joins the lists of one entry. A part that cannot be read is named as the error; the stocks of the other parts are still shown.</summary>
    private async Task<DeskSelection> ResolveGroupAsync(DeskSource source, Known known, int page, string search, CancellationToken ct)
    {
        var group = ShortGroups.Single(group => GroupKeyPrefix + group.Key == source.Key);
        var (screens, lost) = FindScreens(group, known.Catalog);
        var parts = new List<DeskSelection>();
        if (group.MarketPredictor)
        {
            var midcaps = await PartAsync(known.Catalog.Single(other => other.Key == MarketPredictorKeyPrefix + MarketPredictorCohorts.MidcapLiquid));
            parts.Add(WithTag(midcaps, "Mid-cap"));
            // The mid-cap list's own text says which day it was decided on.
            source = source with { Description = $"{source.Description} {midcaps.Source.Description}" };
            parts.Add(await ResolveSp500PicksAsync(source, known.Followed, ct));
        }

        foreach (var (screen, tag) in screens) parts.Add(WithTag(await PartAsync(screen), tag));
        parts.Add(Window(source, group.Symbols.Select(symbol => Member(symbol, known.Followed)).ToArray(), group.Symbols.Count, null, null, 0, ""));
        if (group.CombinesOthers)
            foreach (var other in known.Catalog.Where(other => other.IsOnShortList && !IsMarketPredictor(other) && other.Key != source.Key))
                parts.Add(await PartAsync(other));
        return Join(source, parts, lost, page, search);

        Task<DeskSelection> PartAsync(DeskSource part) => ResolveKnownAsync(part, known, 0, "", ct);
    }

    // Combined entries leave themselves and Market Predictor's entry out.
    private bool IsMarketPredictor(DeskSource source) => ShortGroups.Any(group => group.MarketPredictor && GroupKeyPrefix + group.Key == source.Key);

    // The entry's screens in the catalogue, and a sentence for each that was deleted or renamed.
    private static (IReadOnlyList<(DeskSource Source, string Tag)> Found, IReadOnlyList<string> Lost) FindScreens(DeskGroup group, IReadOnlyList<DeskSource> catalog)
    {
        var saved = catalog.Where(source => source.Key.StartsWith("saved:", StringComparison.Ordinal)).ToLookup(source => source.Name, StringComparer.OrdinalIgnoreCase);
        return (group.Screens.SelectMany(screen => saved[screen.Name].Take(1).Select(source => (source, screen.Tag))).ToArray(),
            group.Screens.Where(screen => !saved[screen.Name].Any()).Select(screen => $"The saved Finviz screen \"{screen.Name}\" no longer exists.").ToArray());
    }

    // Market Predictor's S&P 500 picks among the stocks of all saved lists and groups; it has no list of its own to ask for.
    private async Task<DeskSelection> ResolveSp500PicksAsync(DeskSource source, IReadOnlyList<DeskMembership> followed, CancellationToken ct)
    {
        // Market Predictor writes share classes in its own way, so its answers are matched to the stocks as they were asked.
        var saved = await ReadSavedScreensAsync(ct);
        var asked = saved.Symbols.Union(followed.Select(member => member.Symbol), StringComparer.Ordinal)
            .GroupBy(MarketPredictorHttpClient.PredictionTicker, StringComparer.Ordinal).ToDictionary(same => same.Key, same => same.First(), StringComparer.Ordinal);
        var answer = await marketPredictor!.GetStockPredictionsAsync(asked.Values, ct);
        var picks = answer.Stocks.Where(stock => stock.Value.Prediction.Sp500 is { Status: "predicted", Picked: true }).OrderBy(stock => stock.Value.Prediction.Sp500!.Rank)
            .Select(stock => Member(asked[stock.Key], followed) with { Name = $"S&P 500 pick · #{stock.Value.Prediction.Sp500!.Rank}", Tags = ["S&P 500"] }).ToArray();
        return Window(source, picks, picks.Length, null, MissingPicks(saved, answer), 0, "");
    }

    // Why some S&P 500 picks may be missing, or null when all stocks were asked and answered.
    private static string? MissingPicks(SavedScreenStocks saved, StockPredictionResult answer)
    {
        var reason = answer.Status != "available" ? answer.Reason
            : answer.Stocks.Values.Select(stock => stock.Prediction.Sp500).FirstOrDefault(prediction => prediction is { Status: "unavailable" })?.Reason
              ?? (saved.MissingScreens.Count > 0 ? $"these saved lists could not be read: {String.Join(", ", saved.MissingScreens)}." : null);
        return reason is null ? null : $"Market Predictor's S&P 500 picks may be incomplete: {reason}";
    }

    // Marks every stock with the list it comes from.
    private static DeskSelection WithTag(DeskSelection part, string tag) => part with { AllMembers = part.AllMembers.Select(member => member with { Tags = [tag] }).ToArray() };

    /// <summary>One spelling per stock: Finviz writes BRK-B, Alpaca and the operator's groups BRK.B.</summary>
    public static string SameStock(string symbol) => AlpacaSymbolMapper.ToProviderSymbol(symbol);

    /// <summary>The stock with the operator's groups that hold it.</summary>
    public static DeskMembership Member(string symbol, IReadOnlyList<DeskMembership> followed) =>
        followed.FirstOrDefault(member => SameStock(member.Symbol) == SameStock(symbol)) ?? new DeskMembership(symbol, null, []);

    // One entry from several lists. A stock on two lists keeps both names and marks; an incomplete list makes the entry incomplete, so collecting drops no stock.
    private static DeskSelection Join(DeskSource source, IReadOnlyList<DeskSelection> parts, IReadOnlyList<string> lost, int page, string search)
    {
        var members = parts.SelectMany(part => part.AllMembers).GroupBy(member => SameStock(member.Symbol), StringComparer.Ordinal)
            .Select(same => same.First() with
            {
                Wishlists = same.SelectMany(member => member.Wishlists).DistinctBy(list => list.Id).ToArray(),
                Name = String.Join(" · ", same.Select(member => member.Name).Where(name => !String.IsNullOrWhiteSpace(name)).Distinct()),
                Tags = same.SelectMany(member => member.Tags).Distinct().ToArray()
            }).ToArray();
        var errors = parts.Select(part => part.Error ?? (part.AllMembers.Count == part.TotalCount ? null : $"{part.Source.Name} is incomplete.")).Concat(lost);
        return Window(source, members, members.Length, parts.Min(part => part.ScreenedAtUtc), Sentence(errors), page, search) with
        {
            ListNotice = Sentence(parts.Select(part => part.ListNotice))
        };
    }

    // The different texts one after the other, or null when there is none.
    private static string? Sentence(IEnumerable<string?> texts) => String.Join(" ", texts.Where(text => text is not null).Distinct()) is { Length: > 0 } text ? text : null;
}
