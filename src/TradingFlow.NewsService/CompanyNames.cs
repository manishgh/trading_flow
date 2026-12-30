using System.Text.RegularExpressions;

namespace TradingFlow.NewsService;

/// <summary>
/// Finds which listed company a headline speaks about. News providers often name the wrong one, for example the analyst's firm instead of the
/// rated company. A provider's stock is therefore only a hint: it settles short or shared names, but the name must be in the text.
/// </summary>
public sealed partial class CompanyNames
{
    // Words that belong to the legal form. A headline usually leaves them out.
    private static readonly HashSet<string> LegalWords = new(StringComparer.Ordinal)
    {
        "inc", "incorporated", "corp", "corporation", "co", "company", "companies", "cos", "ltd", "limited", "plc", "sa", "ag", "nv", "lp", "llc", "llp",
        "holding", "holdings", "group", "trust", "the", "class", "a", "de", "new", "md", "adr", "ads", "se", "ab", "asa", "spa", "bv", "pbc", "common", "stock", "and"
    };

    // First words shared by many companies; alone they identify none, not even with the provider's hint.
    private static readonly HashSet<string> SharedFirstWords = new(StringComparer.Ordinal)
    {
        "american", "first", "general", "global", "united", "national", "international", "new", "north", "south", "southern", "northern", "western", "eastern", "pacific",
        "atlantic", "central", "standard", "advanced", "applied", "digital", "bank", "capital", "energy", "health", "royal", "great", "home", "life", "power", "real",
        "golden", "green", "blue", "black", "white", "silver", "gold", "sun", "star", "smart", "data", "business", "company", "community", "liberty", "universal", "world"
    };

    // Names used in headlines that differ from the registered name.
    private static readonly (string Name, string Ticker)[] Aliases =
    [
        ("google", "GOOGL"), ("facebook", "META"), ("jpmorgan", "JPM"), ("jp morgan", "JPM"), ("j p morgan", "JPM"), ("ge", "GE"), ("gm", "GM"), ("ibm", "IBM"), ("ups", "UPS"),
        ("j and j", "JNJ"), ("amd", "AMD"), ("tsmc", "TSM"), ("p and g", "PG"), ("disney", "DIS"), ("coca cola", "KO"), ("lilly", "LLY"), ("merck", "MRK"), ("bofa", "BAC"),
        ("exxon", "XOM"), ("exxon mobil", "XOM"), ("jb hunt", "JBHT"), ("j b hunt", "JBHT"), ("t rowe price", "TROW"), ("charles schwab", "SCHW"), ("pacbio", "PACB"), ("siriusxm", "SIRI"), ("instacart", "CART"), ("laboratory corp", "LH"), ("vf", "VFC"),
        ("intl flavors and fragrances", "IFF"), ("janssen", "JNJ"), ("bristol myers", "BMY"), ("bms", "BMY")
    ];

    // In analysts' headlines these are the airline group IAG and the drug maker UCB in Europe, not the US stocks with the same ticker.
    private static readonly HashSet<string> SharedTickers = new(StringComparer.Ordinal) { "IAG", "UCB" };

    private sealed record Entry(string Ticker, string[] Words);

    private readonly Dictionary<string, List<Entry>> byFirstWord = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry[]> byTicker;
    private readonly IReadOnlyDictionary<string, string> mainTickers;

    /// <summary>Prepares the names, each company with its main ticker. <paramref name="mainTickers"/> gives that ticker for every share class, for example GOOGL for GOOG.</summary>
    public CompanyNames(IEnumerable<ListedCompany> companies, IReadOnlyDictionary<string, string>? mainTickers = null)
    {
        this.mainTickers = mainTickers ?? new Dictionary<string, string>();
        var entries = companies.SelectMany(company => Written(NameWords(company.Name)).Select(words => new Entry(company.Ticker, words)))
            .Concat(Aliases.Select(alias => new Entry(alias.Ticker, alias.Name.Split(' ')))).Where(entry => entry.Words.Length > 0).ToArray();
        foreach (var entry in entries)
        {
            if (!byFirstWord.TryGetValue(entry.Words[0], out var same)) byFirstWord[entry.Words[0]] = same = [];
            same.Add(entry);
        }

        byTicker = entries.GroupBy(entry => entry.Ticker, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>The main ticker of a share class; an unknown one stays as it is.</summary>
    public string MainTickerOf(string symbol) => mainTickers.GetValueOrDefault(symbol) ?? symbol;

    /// <summary>
    /// The company whose name starts at a position of the text, or null when there is none or it could be several. <paramref name="hints"/> are the
    /// provider's stocks: with one of them a shortened name is enough, such as "Summit" for Summit Therapeutics.
    /// </summary>
    public string? FindAt(string text, int position, IReadOnlyCollection<string> hints)
    {
        var words = Words(text, position).Take(10).ToArray();
        if (words.Length == 0) return null;
        if (words[0] == "the") words = words[1..];
        var hinted = hints.Where(hint => byTicker.TryGetValue(hint, out var names) && names.Any(name => IsShortened(name.Words, words)
                && (hints.Count == 1 || EndsAfterName(words, SameWords(name.Words, words))))
            || IsTicker(hint, text, position, words)).ToArray();
        var full = LongestNames(words);
        // "Beta Bionics" is a company of its own, even when the provider names the stock of Beta Technologies.
        var isLonger = full.Length > 0 && full[0].Words.Length > hinted.SelectMany(hint => byTicker.GetValueOrDefault(hint) ?? []).Select(name => SameWords(name.Words, words)).DefaultIfEmpty().Max();
        if (full.Length > 0 && (full.Any(entry => hints.Contains(entry.Ticker)) || isLonger))
        {
            var tickers = full.Select(entry => entry.Ticker).Distinct(StringComparer.Ordinal).ToArray();
            // With one provider's stock the name is enough. With several, "Nvidia rival AMD" must not be Nvidia.
            var hint = tickers.FirstOrDefault(hints.Contains);
            return hint is not null && hints.Count == 1 ? hint : (hint is not null || tickers.Length == 1) && EndsAfterName(words, full[0].Words.Length) ? hint ?? tickers[0] : null;
        }

        return hinted.Length == 1 ? hinted[0] : null;
    }

    /// <summary>The company whose name ends right before a position, such as "Nvidia" in "Jensen Huang resigns as Nvidia CEO".</summary>
    public string? FindBefore(string text, int position, IReadOnlyCollection<string> hints)
    {
        var starts = WordPattern().Matches(text[..position]).Select(match => match.Index).TakeLast(6).ToArray();
        foreach (var start in starts)
        {
            // "Tri Star CEO" is not Star Holdings: a name that goes on to the left is another company's.
            var previous = Words(text[..start], 0).LastOrDefault();
            var words = Words(text[..position], start).ToArray();
            var isWhole = LongestNames(words) is [var name, ..] && words.Skip(name.Words.Length).All(LegalWords.Contains);
            var isHinted = hints.Any(hint => byTicker.TryGetValue(hint, out var names) && names.Any(entry => words.Length <= entry.Words.Length && IsShortened(entry.Words, words)));
            var isStart = previous is null || StatementWordPattern().IsMatch(previous) || BeforeNamePattern().IsMatch(previous);
            if ((isHinted || (isWhole && isStart)) && FindAt(text[..position], start, hints) is { } ticker) return ticker;
        }

        return null;
    }

    // Every company whose whole name stands at the start; the longest name wins, so "York Space Systems" is not "York".
    private Entry[] LongestNames(string[] words)
    {
        // "After Q2 Earnings" is a quarter, not the company Q2 Holdings.
        if (words.Length == 0 || (words[0] is "q2" or "q2's" && words.ElementAtOrDefault(1) != "holdings")) return [];
        var matching = Spellings(words[0]).SelectMany(first => byFirstWord.GetValueOrDefault(first) ?? [])
            .Where(entry => entry.Words.Length <= words.Length && entry.Words.Zip(words).All(pair => IsSame(pair.First, pair.Second))).ToArray();
        var longest = matching.Select(entry => entry.Words.Length).DefaultIfEmpty().Max();
        return matching.Where(entry => entry.Words.Length == longest).ToArray();
    }

    // "Carter's" can be Carters, whose name ends in s, or a company called Carter.
    private static string[] Spellings(string word) => word.EndsWith("'s", StringComparison.Ordinal) ? [word[..^2], word[..^2] + "s"] : [word];

    // Compares one word of a name with one of a text, whose ending 's may not belong to the name.
    private static bool IsSame(string nameWord, string textWord) => Spellings(textWord).Contains(nameWord);

    // Whether the text starts with a recognisable part of the name: two words of it, or one that few companies share.
    private static bool IsShortened(string[] name, string[] words)
    {
        var same = SameWords(name, words);
        return same >= 2 || same == name.Length || (same == 1 && name[0].Length >= 3 && !SharedFirstWords.Contains(name[0]));
    }

    // How many words the text and the name share from the start.
    private static int SameWords(string[] name, string[] words) => name.Zip(words).TakeWhile(pair => IsSame(pair.First, pair.Second)).Count();

    // Without the provider's hint, or with several, the name must be followed by a word that starts the statement, after its legal form ("N.V." is read as two letters). Otherwise "Block Communications" would be Block.
    private static bool EndsAfterName(string[] words, int length) =>
        words.Skip(length).SkipWhile(word => (word is [>= 'a' and <= 'z'] || LegalWords.Contains(word)) && !StatementWordPattern().IsMatch(word)).FirstOrDefault() is not { } next || StatementWordPattern().IsMatch(next);

    // The SEC writes "HORTON D R", a headline "D.R. Horton" or "DR Horton".
    private static string[][] Written(string[] name) => name is [var family, { Length: 1 } first, { Length: 1 } second, .. var rest]
        ? [name, [first, second, family, .. rest], [first + second, family, .. rest]] : [name];

    // The words of a registered name without its legal form.
    private static string[] NameWords(string name)
    {
        var words = Words(DottedFormPattern().Replace(StateSuffixPattern().Replace(name, ""), "$1$2").Replace("'", ""), 0).ToList();
        if (words is ["the", _, ..]) words.RemoveAt(0);
        while (words.Count > 1 && LegalWords.Contains(words[^1])) words.RemoveAt(words.Count - 1);
        return words.ToArray();
    }

    // Lower-case words; an ending 's stays, because it can belong to the name, and "&" is "and".
    private static IEnumerable<string> Words(string text, int position) => WordPattern().Matches(text, position).Select(match =>
    {
        var word = match.Value.ToLowerInvariant().Replace('’', '\'');
        return word is "&" or "+" ? "and" : word.EndsWith("'s", StringComparison.Ordinal) ? word : word.Replace("'", "");
    });

    // Whether the text starts with the ticker itself, as in "SMMT Stock Plunges". "ASM International" is a company of its own, not the stock ASM.
    private bool IsTicker(string hint, string text, int position, string[] words) =>
        !SharedTickers.Contains(hint) && String.Equals(hint, MainTickerOf(WordPattern().Match(text, position).Value), StringComparison.Ordinal) && (words.Length == 1 || StatementWordPattern().IsMatch(words[1]));

    [GeneratedRegex(@"[A-Za-z0-9]+(?:['’][A-Za-z]+)*|[&+]", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    [GeneratedRegex("^(?:despite|when|while|since|because|of|that|the|former|new|if|how|report)$", RegexOptions.CultureInvariant)]
    private static partial Regex BeforeNamePattern();

    // The SEC adds the state, such as "/DE/", to some names.
    [GeneratedRegex(@"\s*[/\\][A-Z ]{2,}[/\\]?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex StateSuffixPattern();

    // A legal form with dots at the end, such as "Stellantis N.V.".
    [GeneratedRegex(@"(?<=\s)([A-Za-z])\.([A-Za-z])\.?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex DottedFormPattern();

    [GeneratedRegex(@"^(?:q[1-4]|fy\d*|20\d\d|first|second|third|fourth|quarterly|full|adj|gaap|eps|stocks?|shares?|ceo|cfo|chief|reports?|reported|posts?|posted|announces?|announced|misses|missed|beats?|" +
        @"cuts?|lowers?|lowered|slashes|slashed|trims?|withdraws?|suspends?|reduces?|prices|priced|launches|commences|proposes|files|enters|plans|receives?|received|gets|to|from|is|was|has|says|said|sees|" +
        @"falls?|fell|drops?|dropped|slides?|plunges?|tumbles?|sinks?|slumps?|crashes|slips?|loses|lost|faces|faced|discloses|restates|delays?|delayed|discontinues|halts|terminates|ends|fails|names|appoints|" +
        @"downgraded|cut|rises?|jumps?|gains?|on|after|as|amid|following|by|with|in|for|over|and|but|earnings|results|profit|revenue|sales|guidance|drug|trial|over|nasdaq|nyse|due|at|holds|delivers)$", RegexOptions.CultureInvariant)]
    private static partial Regex StatementWordPattern();
}
