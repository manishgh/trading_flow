using System.Text.RegularExpressions;

namespace TradingFlow.NewsService;

/// <summary>What a rule that is still being checked found: the company, the kind of news and the sentence that says so.</summary>
public sealed record RuleFinding(string Symbol, string Kind, string Sentence);

/// <summary>
/// Reads the text of an article sentence by sentence with the rules for bad and good news. The findings are collected for a check by hand and are not shown.
/// </summary>
public static partial class ArticleTextRules
{
    public const string Version = "article-text-1";
    // A long release; what follows is mostly tables and legal remarks.
    private const int MostSentences = 60;
    private const int LongestSentence = 600;

    /// <summary>The sentences of a text, without fragments and tables.</summary>
    public static IEnumerable<string> Sentences(string text) => SentenceEnd().Split(text).Select(sentence => sentence.Trim()).Where(sentence => sentence.Length is >= 25 and <= LongestSentence).Take(MostSentences);

    /// <summary>Each kind of news once for each company, with the first sentence that reports it.</summary>
    public static IReadOnlyList<RuleFinding> Find(string text, IReadOnlyCollection<string> symbols, CompanyNames names) => Sentences(text).SelectMany(sentence =>
    {
        var said = symbols.Count == 1 ? NameSpeaker(sentence, symbols.First()) : sentence;
        return BadNewsRules.Find(said, symbols, names).Select(finding => new RuleFinding(finding.Symbol, finding.Kind.ToString(), sentence))
            .Concat(GoodNewsRules.Find(said, symbols, names).Select(finding => new RuleFinding(finding.Symbol, finding.Kind.ToString(), sentence)));
    }).DistinctBy(finding => (finding.Symbol, finding.Kind)).ToArray();

    // In an article about one stock "the company", "we" and "our" mean that company. The rules know a name in brackets and "its".
    private static string NameSpeaker(string sentence, string symbol) => Our().Replace(Speaker().Replace(sentence, $"({symbol}) "), "its");

    // Not after "Inc." and similar short forms.
    [GeneratedRegex(@"(?<!\b(?:Inc|Corp|Co|Ltd|No|Dr|Mr|Ms|St|vs|U\.S|U\.K)\.)(?<=[.!?][""”’)]?)\s+(?=[""“(]?[A-Z0-9$])")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^(?:the company|we|it)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Speaker();

    [GeneratedRegex(@"\bour\b", RegexOptions.IgnoreCase)]
    private static partial Regex Our();
}
