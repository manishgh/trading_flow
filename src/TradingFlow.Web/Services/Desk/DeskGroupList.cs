using System.Text.Json;

namespace TradingFlow.Web.Services.Desk;

/// <summary>A saved Finviz screen by its name, and the word that marks its stocks in the list.</summary>
public sealed record DeskGroupScreen
{
    public required string Name { get; init; }

    public required string Tag { get; init; }

    /// <summary>The strategy whose rules are checked on this list every night, as "id@version" of the strategy catalogue, or null for none.</summary>
    public string? Strategy { get; init; }

    /// <summary>
    /// The strategy that is checked on the entry's fixed stocks or funds instead of <see cref="Strategy"/>, for example one without a rule about the stock market for a gold fund.
    /// Null when the same strategy checks both.
    /// </summary>
    public string? SymbolsStrategy { get; init; }
}

/// <summary>One entry of the desk's short group list, made of lists that are saved already. It is a view only: it decides no paper or backtest universe.</summary>
public sealed record DeskGroup
{
    /// <summary>Its name in links and in the collecting services; it stays the same when the shown name changes.</summary>
    public required string Key { get; init; }

    public required string Name { get; init; }

    public string Description { get; init; } = "";

    /// <summary>The saved Finviz screens whose nightly lists belong to the entry.</summary>
    public IReadOnlyList<DeskGroupScreen> Screens { get; init; } = [];

    /// <summary>Stocks or funds that always belong to the entry. The strategies of its <see cref="Screens"/> are checked on them together with the evening lists, or <see cref="DeskGroupScreen.SymbolsStrategy"/> when it is set; a night without its list checks them neither.</summary>
    public IReadOnlyList<string> Symbols { get; init; } = [];

    /// <summary>The "signals only" strategy whose rules are checked on <see cref="Symbols"/> during the trading day, as "id@version", or null for none.</summary>
    public string? Strategy { get; init; }

    /// <summary>Whether the desk shows the last earnings and the newest good news beside the rules of the entry's strategies. It changes no signal.</summary>
    public bool ShowsCatalyst { get; init; }

    /// <summary>Whether the entry holds Market Predictor's mid-cap list and S&amp;P 500 picks.</summary>
    public bool MarketPredictor { get; init; }

    /// <summary>Whether the entry holds the operator's groups and all other entries except Market Predictor's.</summary>
    public bool CombinesOthers { get; init; }

    /// <summary>Why no strategy can be checked on this entry, or null when one can.</summary>
    public string? NoStrategyCheck { get; init; }
}

/// <summary>The entries of configs/desk-groups.json. The operator's own stock groups are shown with them and are not in the file.</summary>
public sealed record DeskGroupList(IReadOnlyList<DeskGroup> Groups)
{
    public const string RelativePath = "configs/desk-groups.json";

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    /// <summary>Reads the file. A damaged file, a double key or an entry without any stocks stops the start with the reason.</summary>
    public static DeskGroupList Load(string path)
    {
        var list = JsonSerializer.Deserialize<DeskGroupList>(File.ReadAllText(path), Format) ?? throw new InvalidDataException($"{path} is empty.");
        if (list.Groups is null || list.Groups.Select(group => group.Key).Distinct(StringComparer.Ordinal).Count() != list.Groups.Count)
            throw new InvalidDataException($"{path} needs a list of groups, each with its own key.");
        var empty = list.Groups.FirstOrDefault(group => group is { MarketPredictor: false, CombinesOthers: false, Screens.Count: 0, Symbols.Count: 0 });
        if (list.Groups.FirstOrDefault(group => group is { Strategy: not null, Symbols.Count: 0 }) is { } without)
            throw new InvalidDataException($"The group {without.Key} in {path} names a same-day strategy but no stocks.");
        if (list.Groups.FirstOrDefault(group => group.Screens.Any(screen => screen.SymbolsStrategy is not null && (screen.Strategy is null || group.Symbols.Count == 0))) is { } unused)
            throw new InvalidDataException($"The group {unused.Key} in {path} names a strategy for its fixed stocks, but has no such stocks or no strategy for the list.");
        // One strategy checks either whole lists or fixed stocks only; otherwise it would be unclear which stocks it is meant for.
        var forLists = list.Groups.SelectMany(group => group.Screens).Select(screen => screen.Strategy).ToHashSet(StringComparer.Ordinal);
        if (list.Groups.SelectMany(group => group.Screens).FirstOrDefault(screen => screen.SymbolsStrategy is { } fixedOnly && forLists.Contains(fixedOnly)) is { } both)
            throw new InvalidDataException($"{path} names the strategy {both.SymbolsStrategy} for lists and for fixed stocks only.");
        // Each same-day strategy is checked once for one group; a second group's stocks would never be looked at.
        if (list.Groups.Where(group => group.Strategy is not null).GroupBy(group => group.Strategy).FirstOrDefault(groups => groups.Count() > 1) is { } twice)
            throw new InvalidDataException($"{path} names the same-day strategy {twice.Key} in more than one group.");
        return empty is null ? list : throw new InvalidDataException($"The group {empty.Key} in {path} has no stocks.");
    }
}
