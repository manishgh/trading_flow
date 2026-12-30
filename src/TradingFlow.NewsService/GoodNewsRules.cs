using TradingFlow.Domain.News;
using static TradingFlow.NewsService.HeadlineRules;

namespace TradingFlow.NewsService;

/// <summary>
/// Recognises good news in one headline, as <see cref="BadNewsRules"/> does bad news: clear wording and the name of the company concerned, otherwise nothing.
/// A change of the rules needs a new <see cref="Version"/>.
/// </summary>
public static class GoodNewsRules
{
    public const string Version = "good-news-1";

    /// <summary>The kinds that may be shown. Each needs at least 90 right findings of 100 checked by hand; none was checked yet.</summary>
    public static readonly IReadOnlySet<GoodNewsKind> Checked = new HashSet<GoodNewsKind>();

    private const string Sum = @"\$\s?\d[\d.,]*\s?(?:m|mm|mln|million|b|bn|bln|billion)\b";
    private const string FinalTrial = @"(?:phase\s?(?:3|iii)[ab]?|late.stage|pivotal|registrational)";
    private const string Goal = @"(?:(?:main|primary|co.primary|dual|key|all|both)\s+(?:\w+\s+){0,2}(?:goals?|endpoints?))";
    // Failures and doubts that turn a success into something else.
    private const string Setback = @"\b(?:fail\w*|miss(?:es|ed)?|did not|does not|halts?|terminat\w*|discontinu\w*|delay\w*|reject\w*)\b";

    private static readonly Rule<GoodNewsKind>[] Rules =
    [
        // The bought company is the one that matters; articles are often filed under the buyer only, and then it is found by its full name or not at all.
        Of(GoodNewsKind.TakeoverOffer, @"\b(?:agrees?|agreed|set|deal|is)\s+to\s+(?:be|go)\s+(?:acquired|bought(?: out)?|taken private|private|purchased)\b|\b(?:to|will) be (?:acquired|bought(?: out)?|taken private) (?:by|for|in)\b" +
            @"|\b(?:receives?|received|gets|confirms|reviews?|reviewing|rejects?|rejected)\b[^;,]{0,50}\b(?:takeover|buyout|acquisition|take.private|going.private|unsolicited)\b[^;,]{0,25}\b(?:offer|bid|proposal)\b",
            @"\b(?:unit|division|subsidiary|segment|stake|assets?|portfolio|plant|property|business)\b[^;]{0,30}\bto be\b|\bterminat\w*|\bwithdraw\w*|\bcalls? off\b"),
        Of(GoodNewsKind.TakeoverOffer, @"\b(?:to|will|agrees to|offers to|bids to)\s+(?:acquire|buy|take over|purchase)\s+(?!\d|stake|rest|remaining|assets?)(?<who>)[^;]{2,60}?\s+(?:for|in)\s+(?:an?\s+)?(?:(?:all.cash|cash|all.stock|stock)\s+)?(?:deal|transaction|about|roughly|nearly|\$)",
            @"\b(?:unit|division|subsidiary|segment|stake|assets?|portfolio|plants?|propert\w+|business|shares|stores|from)\b|\bterminat\w*|\b(?:reasons?|stocks?|time|analysts?|investors?|best|rating|price target)\b"),
        Of(GoodNewsKind.GuidanceRaise, @"\b(?:raises|raised|raising|lifts|lifted|lifting|boosts|boosted|boosting|hikes|hiked|increases|increased|increasing|ups)\s+(?:\w+\s+(?:and|&)\s+)?" + Own + @"|\b(?:guidance|outlook)\s+(?:is\s+|was\s+)?(?:raised|lifted|boosted|raise|hike|increase)\b",
            @"\b(?:cuts?|lowers?|lowered|trims?|slash\w*|narrows?|withdraw\w*)\b|\bprice target|\bprices? in\b|\banalysts?\b|\bcredit outlook|\b(?:capex|spending|expenses?|dividends?|costs?|capital expenditures?)\b|\b(?:outlook|forecasts?) for (?!(?:fy|fiscal|20\d\d|the|full|q[1-4]|first|second|third|fourth|year|this|next))|\b(?:moody\W?s|fitch|s&p)\b|\b" + Broker + @"\b[^;]{0,20}\b(?:says|raises|lifts|boosts|hikes|ups)\b"),
        Of(GoodNewsKind.DrugApproval, @"\bfda(?: has)?\s+(?:approves|approved|clears|grants (?:full |accelerated |traditional )?approval (?:to|for|of))\s+(?<who>)(?<drug>)" +
            @"|\b(?:receives?|received|wins?|won|gets?|secures?|gains?|earns|announces|granted)\s+(?:\w+\s+){0,2}(?:(?:fda|ema|mhra)\s+(?:\w+\s+){0,2}approval|(?:\w+\s+){0,2}marketing authori[sz]ation)\b",
            @"\b(?:priority review|designation|fast track|orphan|breakthrough|ind\b|investigational|submi\w+|seek\w*|expect\w*|await\w*|ahead of|before|pending|accept\w*|generic|biosimilar|510\(?k\)?|trial|study|meeting|label|tentative|emergency)\b|" + Setback),
        Of(GoodNewsKind.TrialSuccess, @"\b" + FinalTrial + @"\b[^;]{0,120}\b(?:meets|met|achieves|achieved|hits|reaches|reached)\s+(?:its |the |both |all )*" + Goal + @"|\b(?:meets|met|achieves|achieved|hits|reaches|reached)\s+(?:its |the |both |all )*" + Goal + @"[^;]{0,80}\b" + FinalTrial + @"\b" +
            @"|\bpositive\s+(?:\w+.?\w*\s+){0,2}(?:results|data|readout)\b[^;]{0,50}\b" + FinalTrial + @"\b", Setback + @"|\bphase\s?(?:1|2|i|ii)[ab]?\b(?!\s?/)|\b(?:enrol\w*|initiat\w*|start\w*|begin\w*|plan\w*)\b"),
        Of(GoodNewsKind.EarningsBeat, @"\beps\s+(?:of\s+)?[^\sa-z]\S*\s+(?:beats|tops)\b|\b(?:earnings|eps|profit|net income)\b(?:(?!\b(?:revenue|sales|miss\w*|guidance|outlook|forecasts?|despite|but)\b)[^.;,]){0,25}\b(?:beats?|tops?|topped|exceeds?|exceeded|surpass(?:es|ed)?)\s+" + Quarter + Estimate +
            @"|\b(?:beats|tops|topped|exceeds|exceeded|surpass(?:es|ed))\s+(?:the\s+)?" + QuarterName + @"\s+(?:(?:eps|earnings|profit)\s+)?(?:and\s+(?:revenue|sales)\s+)?" + Estimate + @"\b|\b(?:better|higher|stronger).than.expected\s+" + Quarter + @"(?:eps|earnings|profit)\b(?!\s+(?:forecasts?|outlook|guidance))",
            @"\bwhisper\b|\bmiss(?:es|ed)?\b|\b(?:cuts?|lowers?|falls?|drops?|slides?|sinks?|plunges?|tumbles?)\b|\bset to\b|\blikely\b|\bstreak\b|\bhistory\b"),
        Of(GoodNewsKind.Upgrade, @"\bupgrades?\s+(?!on\b|to\b|after\b|by\b|from\b|for\b|as\b|its\b|stock\b|shares\b)(?<who>)[^;]{2,40}?\s+(?:to|at|stock|shares|rating|on)\b|\bupgraded\s+(?:to\s+['""]?(?:buy|strong|overweight|outperform|hold|neutral|equal|market|sector|in.?line)|by\s+" + Broker + @"|at\s+" + Broker + @")\b|\bstock upgraded\b",
            @"\bcredit\b|\bdebt\b|\bmoody\W?s\b|\bs&p\b|\bfitch\b|\bsectors?\b(?!.(?:out|under)?.?(?:perform|weight))|\bdowngrad\w*|\b(?:software|network|system|fleet|plant|facility|platform)\b"),
        Of(GoodNewsKind.ContractWon, @"\b(?:wins?|won|awarded|secures?|secured|lands?|landed|receives?|received)\b[^;]{0,40}" + Sum + @"[^;]{0,50}\b(?:contracts?|orders?|awards?)\b|\b(?:wins?|won|awarded|secures?|secured|lands?|landed)\b[^;]{0,50}\b(?:contracts?|orders?)\b[^;]{0,40}" + Sum,
            @"\b(?:los(?:es|t)|protest\w*|terminat\w*|cancel\w*|court|judge|jury|lawsuit|settle\w*|loan|credit|offering|notes?)\b"),
        Of(GoodNewsKind.ShareBuyback, @"\b(?:announces?|announced|authori[sz]es|authori[sz]ed|approves?|approved|unveils?|launch(?:es|ed)?|plans|boosts|increases|expands|adds)\b[^;]{0,60}\b(?:(?:share|stock)\s+(?:repurchase|buy.?back)|buy.?back)\b",
            // Many companies report every day which of their own shares they bought; that is no new decision.
            @"\b(?:transactions?|daily|weekly|monthly|interim|total voting|progress|status|updates?|complet\w+|pursuant|executed|notices?|tranche|report|suspend\w*|paus\w*|halts?|convertible|notes|tax)\b")
    ];

    /// <summary>All good news in a headline, at most one finding for each company and kind.</summary>
    public static IReadOnlyList<(string Symbol, GoodNewsKind Kind, string MatchedText)> Find(string headline, IReadOnlyCollection<string> symbols, CompanyNames names) =>
        HeadlineRules.Find(Rules, headline, symbols, names, kind => kind is GoodNewsKind.GuidanceRaise or GoodNewsKind.EarningsBeat);
}
