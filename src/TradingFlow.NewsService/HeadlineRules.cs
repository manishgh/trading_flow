using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>
/// What the rules for good and for bad news share: the words of guidance and results, what is not an event, and which company a headline speaks about.
/// A change here changes stored results of both, so it needs new versions of their rules.
/// </summary>
internal static class HeadlineRules
{
    // Only a guard: a headline is matched within microseconds.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    // Where a rule expects the company: at the start of its sentence part, at the group "who", or right before the group "role".
    internal sealed record Rule<T>(T Kind, Regex Pattern, Regex? Except) where T : struct, Enum;

    // What a company can guide for. A bare "forecast" may be an analyst's or a market's, so it needs one of these words before it.
    internal const string OwnWord = @"(?:(?:its|the|prior|previous|fy\s?\d{0,4}|fiscal|20\d\d|full.year|year|annual|q[1-4]|(?:first|second|third|fourth).(?:quarter|half)|quarter(?:ly)?|half.year|h[12]|sales|revenue|profit|earnings|eps|" +
        @"adj(?:usted)?\.?|ebitda|growth|top.?line|bottom.?line|local|currency|(?:high(?:er)?|upper|top)\s+end\s+of|financial|core|organic|comparable|same.store|total|global|residential|operating|diluted|per.share|a?ffo|comp|unit|store|normalized|bookings|demand|gross|their|gaap|net|income|margin|free|cash|flow|production|delivery|and|&)\s+)";
    internal const string Own = @"(?:" + OwnWord + @"{0,7}(?:guidance|outlook|guide)|" + OwnWord + @"{1,7}forecasts?)\b";
    internal const string QuarterName = @"(?:q[1-4]|(?:first|second|third|fourth).quarter|quarterly)";
    internal const string Estimate = @"(?:estimates?|expectations?|forecasts?|views?|consensus|target)";
    internal const string Quarter = @"(?:(?:the|its|analysts?'?|street|wall|q[1-4]|(?:first|second|third|fourth).quarter|quarterly|fiscal|adjusted|adj\.?|core|diluted|normalized|gaap|non.gaap|20\d\d|fy\s?\d*|consensus)\s+){0,5}";
    internal const string Boss = @"(?:ceo|cfo|chief executive(?: officer)?|chief financial officer|finance chief(?! operating))";
    // Analysts' firms: a headline that starts with one speaks about another company.
    internal const string Broker = @"(?:bofa|bank of america|goldman|jp ?morgan|jefferies|morgan stanley|ubs|citi(?:group)?|barclays|wells fargo|bernstein|deutsche bank|keybanc|stifel|raymond james|evercore|piper sandler|rbc|hsbc|mizuho|td cowen|oppenheimer|truist|baird|needham|benchmark|wedbush|william blair|bmo|scotiabank|nomura|macquarie|analysts?)";

    // Asked, imagined or advertised, and therefore not an event.
    private static readonly Regex NotAnEvent = Pattern(@"\?|\b(?:could|might|may(?!\s+\d)|would|should|if|unless|whether|speculat\w*|rumou?rs?|preview|what to expect|not? longer|(?<!fda )(?:denies|denied)|never)\b" +
        @"|\b(?:llp|law (?:firms?|offices?)|class action|(?:shareholder|securities|investor) investigations?|comments? on|shareholder (?:alert|rights)|investor (?:alert|notice|rights)|investors? (?:who|with|are)|on behalf of|pomerantz|levi & korsinsky|rosen|bragar|faruqi|kaplan fox|bronstein|schall|glancy|halper)\b");

    // A leading remark is not the subject, and a part after one of these words has its own subject.
    private static readonly Regex LeadingRemark = Pattern(@"^\s*(?:(?:correction|update|updated|breaking|exclusive|brief|watch|just in|report)\s*[:\-]\s*|reported\s[^,;]{3,30},\s+|why (?:is|are|did|has)\s+|shares of\s+)+");
    private static readonly Regex PartStart = Pattern(@"\b(?:as|after|following|amid|because|while)\s+|[:;]\s+|\s[-–]\s+|^citing\s[^,;]{2,60},\s+");
    // What a company is, before its name: "Gold Miner Newmont", "Coach Parent Tapestry".
    private static readonly Regex Description = Pattern(@"\G(?:[\w'’.&-]+\s+){0,3}(?:miner|maker|parent|giant|owner|operator|retailer|chain|producer)\s+");
    // One to three capitalised words, none of which can be a subject other than a company.
    private static readonly Regex OtherName = new(@"^(?:(?!(?:The|Its?|Company|Firm|Co|Management|CEO|CFO|Retailer|Chain|Maker|Giant|Airline|Bank|Drug\w*|Trial|Study|Q[1-4]|Revenue|Sales|Earnings|Profit|Results?|Net|Adj\w*|Weak\w*|Strong|High\w*|Low\w*|Soft\w*|Slow\w*|" +
        @"First|Second|Third|Fourth|Quarter\w*|Full|Annual|Reports?|Posts?|FDA|Demand|Costs?|Tariffs?|Also|Further|Again|Deeply|Sharply|And|Disappointing|Steep|Massive|Dismal|Unexpected|Major|Another|Mixed|Poor|Downbeat|Gloomy|Worse\w*|Wider\w*|Deep|Sudden|Fresh|Repeated|Significant|Sharp|Severe|Huge|Grim|Shock\w*|Bleak|Rare|Double|Fiscal|Quarterly|Core|Large|Small|Slight|Narrow|Two|Three|Straight|Board|New|Latest|Surprise|Big)\b)[A-Z][\w'’.&-]*\s+){1,3}$", RegexOptions.CultureInvariant, Limit);
    private static readonly Regex NoNameBeforeRole = Pattern(@"(?:^|[;:,\-&]\s*|\b(?:of|as|after|its|the|a|and|to|on|ousts?|fires?|dismisses|digest|next|surprise|sudden|current|with|by|following|amid|over|from|when|announces?|announced|reports?|says?|names?|interim|deputy|co|longtime|long-time|founder|founding|president|chairman|chair|director|new|veteran|exits?|departure)\s+)$");
    // "CEO of" before a company's name.
    private static readonly Regex BossOf = Pattern(@"\G" + Boss + @"\b(?:,[^;]{0,60})?\s+of\s+");
    private static readonly Regex TickerInBrackets = new(@"\((?:(?:NASDAQ|NYSE|AMEX|NYSE American)\s*:\s*)?(?<ticker>[A-Z]{1,5}(?:[.\-][A-Z])?)\)", RegexOptions.CultureInvariant, Limit);

    /// <summary>What the rules of one kind of news find in a headline, at most once for each company and kind.</summary>
    /// <param name="isOwnResult">The kinds a company reports about itself, where another name right before the words rules out the headline's first company.</param>
    internal static IReadOnlyList<(string Symbol, T Kind, string MatchedText)> Find<T>(IEnumerable<Rule<T>> rules, string headline, IReadOnlyCollection<string> symbols, CompanyNames names, Func<T, bool> isOwnResult) where T : struct, Enum
    {
        var text = WithoutAccents(EconomicNewsRuleClassifier.NormalizeText(headline));
        if (text.Length == 0 || NotAnEvent.IsMatch(text)) return [];
        var findings = new List<(string Symbol, T Kind, string MatchedText)>();
        foreach (var rule in rules)
        {
            if (rule.Pattern.Match(text) is not { Success: true } match || rule.Except?.IsMatch(text) == true) continue;
            if (FindCompany(isOwnResult(rule.Kind), text, match, symbols, names) is { } symbol && !findings.Exists(finding => finding.Kind.Equals(rule.Kind) && finding.Symbol == symbol))
                findings.Add((symbol, rule.Kind, match.Value));
        }

        return findings;
    }

    // The place the rule names comes first. Otherwise the company that starts the sentence part, then the one that starts the headline.
    private static string? FindCompany(bool isOwnResult, string text, Match match, IReadOnlyCollection<string> symbols, CompanyNames names)
    {
        if (match.Groups["role"] is { Success: true } role)
        {
            if (names.FindBefore(text, role.Index, symbols) is { } before) return before;
            // "Startup CEO" and "One Medical CEO" are other companies' chiefs, so only a chief without a name before may belong to the headline's company.
            if (!NoNameBeforeRole.IsMatch(text[..role.Index])) return null;
            if (BossOf.Match(text, role.Index) is { Success: true } of) return names.FindAt(text, of.Index + of.Length, symbols);
        }

        // "Stifel downgrades Casey's" starts with the wrong company, so a named place must decide. Only "X falls as its boss steps down as CEO" may go on.
        // An FDA decision may name only the drug; then the provider's single stock is the company.
        if (match.Groups["who"] is { Success: true } who && !match.Groups["role"].Success)
            return names.FindAt(text, who.Index, symbols) ?? (match.Groups["drug"].Success && symbols.Count == 1 ? names.MainTickerOf(symbols.First()) : null);
        foreach (var part in PartStart.Matches(text[..match.Index]).Reverse())
        {
            var from = part.Index + part.Length;
            if (names.FindAt(text, from, symbols) is { } inPart) return inPart;
            // "Nike falls after Lululemon cuts outlook": another name right before the action, even one that is not known, is not the headline's first company.
            if (isOwnResult && OtherName.IsMatch(text[from..match.Index])) return null;
        }

        return FindAtStart(text, symbols, names);
    }

    /// <summary>The company a headline starts with and so speaks about, or null when that is unclear, a question or an advertisement.</summary>
    public static string? FindCompanyAtStart(string headline, IReadOnlyCollection<string> symbols, CompanyNames names)
    {
        var text = WithoutAccents(EconomicNewsRuleClassifier.NormalizeText(headline));
        return text.Length == 0 || NotAnEvent.IsMatch(text) ? null : FindAtStart(text, symbols, names);
    }

    // The company at the start, after a remark such as "Update:" or a description such as "Gold Miner", or in brackets.
    private static string? FindAtStart(string text, IReadOnlyCollection<string> symbols, CompanyNames names)
    {
        var start = LeadingRemark.Match(text).Length;
        if (names.FindAt(text, start, symbols) is { } atStart) return atStart;
        if (Description.Match(text, start) is { Success: true } said && names.FindAt(text, start + said.Length, symbols) is { } described) return described;
        return TickerInBrackets.Match(text) is { Success: true } bracket && names.MainTickerOf(bracket.Groups["ticker"].Value) is var ticker && symbols.Contains(ticker) ? ticker : null;
    }

    // "Estée Lauder" as the SEC writes it.
    private static string WithoutAccents(string text) => text.All(Char.IsAscii) ? text
        : String.Concat(text.Normalize(NormalizationForm.FormD).Where(letter => CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark));

    // Builds one rule from its words and the words that rule it out.
    internal static Rule<T> Of<T>(T kind, string pattern, string? except = null) where T : struct, Enum => new(kind, Pattern(pattern), except is null ? null : Pattern(except));

    // Prepares an expression that ignores upper and lower case.
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
}
