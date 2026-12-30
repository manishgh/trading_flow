using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>One recognised piece of bad news: whom it concerns, what it is and the words that say so.</summary>
public sealed record BadNewsFinding(string Symbol, BadNewsKind Kind, string MatchedText);

/// <summary>How many flags of one kind were read by hand and how many were right, and by which versions of the rules they were made.</summary>
public sealed record HandCheck(string Rules, int Read, int Right);

/// <summary>
/// Recognises bad news in one headline. Every rule needs clear wording and the name of the company concerned; anything uncertain, asked as a
/// question or written by a law firm looking for clients stays unflagged. So a flag is usually right, but unusual wording is missed.
/// A change of the rules needs a new <see cref="Version"/>, because stored flags name the rules that made them.
/// </summary>
public static class BadNewsRules
{
    public const string Version = "bad-news-5";

    /// <summary>
    /// The kinds that may be shown. Each needs at least 90 right flags of 100 checked by hand, on headlines the rules were not written with.
    /// Downgrades: 300 of 300. Earnings misses: 126 of 131. Share sales: 165 of 172. Guidance cuts: 139 of 150, of which
    /// 62 of 69 with the newest rules and 77 of 81 with older ones. The other kinds had fewer than
    /// 100 examples; they are stored but not shown. The checks used December 2026, 2023 and July to October 2026, each before it was used to improve the
    /// rules. Every flag that a later correction changed was read.
    /// </summary>
    public static readonly IReadOnlySet<BadNewsKind> Checked = new HashSet<BadNewsKind> { BadNewsKind.Downgrade, BadNewsKind.EarningsMiss, BadNewsKind.GuidanceCut, BadNewsKind.ShareSale };

    /// <summary>
    /// The hand checks behind <see cref="Checked"/>, from docs/news-service-design.md: the last period with the rules frozen as "bad-news-4", and the two periods
    /// before it together. "bad-news-5" holds the corrections made after that last check; its own flags were not drawn again.
    /// </summary>
    public static readonly IReadOnlyDictionary<BadNewsKind, HandCheck[]> HandChecks = new Dictionary<BadNewsKind, HandCheck[]>
    {
        [BadNewsKind.Downgrade] = HandChecked(200, 200, 100, 100), [BadNewsKind.EarningsMiss] = HandChecked(116, 113, 15, 13), [BadNewsKind.GuidanceCut] = HandChecked(81, 77, 69, 62),
        [BadNewsKind.ShareSale] = HandChecked(72, 68, 100, 97), [BadNewsKind.ExecutiveLeaves] = HandChecked(28, 19, 85, 79), [BadNewsKind.RegulatorAgainst] = HandChecked(25, 23, 28, 25),
        [BadNewsKind.FailedTrial] = HandChecked(13, 10, 23, 19), [BadNewsKind.AccountingTrouble] = HandChecked(16, 15, 21, 20), [BadNewsKind.ContractLost] = HandChecked(2, 2, 3, 3)
    };

    // The earlier checks and the last one of a kind.
    private static HandCheck[] HandChecked(int earlierRead, int earlierRight, int lastRead, int lastRight) =>
        [new("before bad-news-4", earlierRead, earlierRight), new("bad-news-4", lastRead, lastRight)];

    // Only a guard: a headline is matched within microseconds.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    // Where a rule expects the company: at the start of its sentence part, at the group "who", or right before the group "role".
    private sealed record Rule(BadNewsKind Kind, Regex Pattern, Regex? Except);

    // What a company can guide for. A bare "forecast" may be an analyst's or a market's, so it needs one of these words before it.
    private const string OwnWord = @"(?:(?:its|the|prior|previous|fy\s?\d{0,4}|fiscal|20\d\d|full.year|year|annual|q[1-4]|(?:first|second|third|fourth).(?:quarter|half)|quarter(?:ly)?|half.year|h[12]|sales|revenue|profit|earnings|eps|" +
        @"adj(?:usted)?\.?|ebitda|growth|top.?line|bottom.?line|local|currency|(?:high(?:er)?|upper|top)\s+end\s+of|financial|core|organic|comparable|same.store|total|global|residential|operating|diluted|per.share|a?ffo|comp|unit|store|normalized|bookings|demand|gross|their|gaap|net|income|margin|free|cash|flow|production|delivery|and|&)\s+)";
    private const string Own = @"(?:" + OwnWord + @"{0,7}(?:guidance|outlook|guide)|" + OwnWord + @"{1,7}forecasts?)\b";
    // Only companies give "guidance", so any subject may stand before it, but not costs, and no other action such as "cuts jobs, reaffirms guidance".
    private const string AnyGuidance = @"(?:(?!\b(?:costs?|capex|capital|expen\w*|tax|spending|debt|loss(?:es)?|dividends?|jobs|workforce|but|while|lifts?|boosts?|hikes?|confirms?|leaves?|backs?|holds?|narrow\w*|ups|improves?|tops?|increases?|exceeds?|stores|headcount|inventory|rates?|reaffirm\w*|affirm\w*|maintain\w*|reiterat\w*|keeps?|issues?|provid\w*|gives?|sets?|updates?|beats?|says|after|following|despite|as|on)\b)[^;:,]){1,60}\bguidance\b";
    // What a forecast is about, before a new number: "lowers FY26 EPS to $5".
    private const string NewNumber = @"(?:fy\s?\d{0,4}|fiscal|20\d\d|full.year|annual|q[1-4])\s+" + OwnWord + @"{0,6}(?<=\b(?:eps|sales|revenue|profit|earnings|income|ebitda|flow|margin|share)\s)(?:(?:view|range)\s+)?(?:to|from)\s+\W{0,3}\d";
    private const string QuarterName = @"(?:q[1-4]|(?:first|second|third|fourth).quarter|quarterly)";
    private const string Estimate = @"(?:estimates?|expectations?|forecasts?|views?|consensus|target)";
    private const string Quarter = @"(?:(?:the|its|analysts?'?|street|wall|q[1-4]|(?:first|second|third|fourth).quarter|quarterly|fiscal|adjusted|adj\.?|core|diluted|normalized|gaap|non.gaap|20\d\d|fy\s?\d*|consensus)\s+){0,5}";
    private const string Boss = @"(?:ceo|cfo|chief executive(?: officer)?|chief financial officer|finance chief(?! operating))";
    // A downgraded industry, but not a rating that is called "sector perform".
    private const string WholeSector = @"\bsectors?\b(?!.(?:out|under)?.?(?:perform|weight))";
    private const string Agency = @"(?:fda|ftc|doj|sec|cma|eu|european commission|justice department|food and drug administration|(?:[a-z]+ )?(?:regulators?|watchdog))";
    private const string Trial = @"(?:trials?|stud(?:y|ies))";
    // Analysts' firms: a headline that starts with one speaks about another company.
    private const string Broker = @"(?:bofa|bank of america|goldman|jp ?morgan|jefferies|morgan stanley|ubs|citi(?:group)?|barclays|wells fargo|bernstein|deutsche bank|keybanc|stifel|raymond james|evercore|piper sandler|rbc|hsbc|mizuho|td cowen|oppenheimer|truist|baird|needham|benchmark|wedbush|william blair|bmo|scotiabank|nomura|macquarie|analysts?)";

    // The next words may miss something, but not as the end of "revenue misses" or "the outlook falls short of".
    private const string NotSales = @"|(?<!\b(?:revenues?|sales|deliver\w*|shipments?|guid\w+|outlook|forecasts?|sees|expects?|projects?)\b(?:(?!\bbut\b)[^;,]){0,25})";

    private static readonly Rule[] Rules =
    [
        Of(BadNewsKind.GuidanceCut, @"\b(?:lowers|lowered|lowering|cuts?|cutting|slash(?:es|ed)|trims?|trimmed|trimming|slashing|reduces?|reduced|reducing|withdraws?|withdrew|withdrawn|suspends?|suspended|pulls?)\s+(?:" + Own + "|" + NewNumber + "|" + AnyGuidance + @")" +
            @"|\b(?:guidance|outlook|(?:profit|sales|revenue|earnings|annual|year)\s+forecast)\s+(?:is\s+|was\s+)?(?:cut|cuts|lowered|withdrawn|slashed|reduced|withdrawal|reduction)\b|\bprofit warning\b|\bdown from (?:its |the )?(?:prior|previous) (?:guidance|outlook)\b",
            @"\brais(?:es|ed|ing)\b|price target|prices? in\b|\banalysts?\b|\b(?:outlook|forecasts?) for (?!(?:fy|fiscal|20\d\d|the|full|q[1-4]|first|second|third|fourth|year|this|next))|\bcredit outlook|\b(?:by|at) (?:moody\W?s|fitch|s&p)\b|\bto (?:negative|stable)\b|\b" + Broker + @"\b[^;]{0,20}\bsays\b|\b" + Broker + @"\b[^;]{0,20}\b(?:cuts?|lowers|trims|slashes)\b"),
        Of(BadNewsKind.EarningsMiss, @"\beps\s+(?:of\s+)?[^\sa-z]\S*\s+(?:misses|missed)\b" +
            @"|\b(?:earnings|eps|profit|net income)\b(?:(?!\b(?:revenue|sales|beats?|guidance|outlook|forecasts?|tops?|despite|but)\b)[^.;,]){0,25}\b(?:miss|misses|missed|trails?|trailed|(?<!\b(?:guid\w+|sees|expects?|projects?|anticipat\w+|forecast\w*)\b[^;,]{0,60})(?:falls? short of|fell short of|below))\s+" + Quarter + Estimate +
            NotSales + @"\b(?:miss(?:es|ed)?|missing|falls? short of|fell short of)\s+(?:badly\s+)?(?:on\s+)?(?:(?:revenues?|sales)\s+and\s+)?" + Quarter + @"(?:eps|earnings|profit)\b|\b(?:earnings|eps|profit)\s+(?:miss\b|and\s+(?:revenues?|sales)\s+miss(?:es|ed)?\b)" +
            NotSales + @"\b(?:misses|missed|falls? short of|fell short of)\s+(?:the\s+)?" + QuarterName + @"\s+" + Quarter + Estimate + @"\b" +
            @"|\b" + QuarterName + @"\s+(?:20\d\d\s+)?(?:financial\s+)?results?\s+(?:miss|missed|missing|fall short of|fell short of|trail|trailed|below)\s+" + Quarter + Estimate + @"\b" +
            @"|\b(?:worse|weaker|lower).than.expected\s+" + Quarter + @"(?:eps|earnings|profit)\b(?!\s+(?:forecasts?|outlook|guidance))|\b(?:wider|bigger|larger).than.expected\s+" + Quarter + @"(?:net\s+)?loss\b",
            @"\bwhisper\b|\b(?:avoid|fear|risk|likely) |\bset to\b|(?<!than.)\bexpected |\b(?:earnings|eps|profit) beats?\b[^;]{0,20}\bdespite\b|\bforecast(?:s|ed)?\s+(?:q[1-4]|fy|profit|earnings)|\bguidance miss|\bdowngrades\b|\bmiss on free cash flow\b"),
        Of(BadNewsKind.ShareSale, @"\b(?:announces?|announced|prices?|priced|pricing|launch(?:es|ed)?|commences?|commenced|proposes?|proposed|plans|upsizes?|upsized|enters?|entered into|unveils?|seeks|files(?=\s+\$)|begins|began|rais(?:es|ed|ing)|files (?:a )?(?:prospectus supplement )?for)\b[^;]{0,80}?" +
            @"\b(?:(?:public|direct|equity|stock|share|shares|underwritten)\s+offerings?|offering of[^;]{0,50}\b(?:common|ordinary|shares|stock|pre-funded)|at.the.market\s+(?:equity|stock|offering|program|sales)|atm\s+(?:equity|offering|program))\b" +
            @"|\bto\s+(?:sell|issue)\s+(?:up\s+to\s+)?\$?\d[\d.,]*\s?\w*\s+(?:worth\s+)?(?:of\s+|in\s+)?(?:new\s+)?(?:common\s+|ordinary\s+)?(?:stock|shares)\b" +
            @"|\bon\s+(?:fresh\s+)?\$[\d.,]+\s?\w+\s+(?:at.the.market\s+)?(?:stock|share|equity)\s+offering\b" +
            @"|\b(?:drops?|falls?|plunges?|sinks?|slides?|tumbles?)\b[^;]{0,45}\b(?:share|stock|public|equity)\s+offering\b",
            @"\bprice target|\bpredicts?\b|\bpreference\b|\bsays it was\b|\boffering of (?:[a-z]+ ){1,2}stock\b(?<!\b(?:its|common|new|class|ordinary|of|the|company|additional|pre-funded) stock)|\b(?:notes?|bonds?|debentures?|debt|preferred|(?<!american )depositary(?! shares and\b)|initial|ipo|senior|convertible|secondary|resale|terminat\w*|paus\w*|moratorium|clos(?:es|ed|ing)|complet\w*|repurchase|buyback|tender|exchange offer|tokens?|participat\w*|listing|conversion|(?:selling|existing|principal) (?:stock|share)holders?|existing shares|consultant|units|fund|insider\w*|stake|founder|c[a-z]o|director|chairman|officer|affiliate|shareholders?|files notice|withdraw\w*)\b"),
        Of(BadNewsKind.AccountingTrouble, @"\b(?:restates?|restatements?)\b|\bnon-reliance\b|\baccounting (?:fraud|probe|irregularit\w+|errors?|investigation|scandal|review|issues?)\b|\b(?:probes?|investigations?|inquiry) (?:in)?(?:to )?(?:its |the )?(?:accounting|books)\b" +
            @"|\bdelay(?:s|ed|ing)?\b[^;]{0,30}\b(?:10-?k|10-?q|20-?f|annual report|quarterly report|quarterly (?:sec )?filing|financial (?:report|filings?)|financial statements)\b|\bdelayed\b[^;]{0,20}\bfiling\b|\blate\s+(?:(?:financial|quarterly|annual|report|form|10-?[kq])\s+){0,3}filings?\b|\bmaterial weakness(?:es)?\b|\bauditor (?:resigns|quits)\b",
            @"\bamended and restated\b|\bamendment and restatement\b|\bremediat\w*|\bregains?\b|\bapproval\b|\bextension\b|\bdismiss\w*|\bclears?\b|\bfile[sd]?\b[^;]{0,12}\bdelayed\b|\bcompletes?\b|\brestates?\b[^;]{0,25}\b(?:forecast|guidance|outlook|view|commitment)\b"),
        Of(BadNewsKind.RegulatorAgainst, @"\bfda(?: has)?\s+(?:rejects|rejected|declines to approve|declined to approve|refuses to (?:file|approve)|refused to (?:file|approve)|denies|places (?:a )?(?:full |partial )?clinical hold on)\s+(?:approval (?:of|for)\s+)?(?<who>)(?:(?<!\bdenies\s+)(?<drug>))?" +
            @"|\b" + Agency + @"(?:\s+and\s[^;]{2,40}?)?\s+(?:fines|fined|sues?|sued|charges|charged|blocks|blocked|bans|banned|orders|files?\s+(?:an?\s+)?(?:\w+\s+){0,2}(?:suit|lawsuit|case|complaint|charges)\s+against)\s+(?<who>)" +
            @"|\bregulators\s+(?:fine|sue|charge|block|ban|order)\s+(?<who>)|\bcomplete response letter (?:to|for|regarding)\s+(?<who>)(?<drug>)|\badvisory (?:committee|panel) votes against\s+(?<who>)(?<drug>)",
            @"\bsues? to\b|\bconsumer watchdog\b|\bformer\b|\bex-|\bexecutives?\b|\bemployee|\borders\b[^;]{0,40}\bto (?:provide|submit|disclose|share|hand)\b"),
        Of(BadNewsKind.RegulatorAgainst, @"\bcomplete response letter\b|\breceives? (?:an? )?(?:second )?crl\b|\bfda (?:rejection|rejects|declines|denies|refuses)\b|\bclinical hold\b|\bdrug rejection\b|\bfined\b|\bhit with\b[^;]{0,40}\bfine\b|\bimposes\b[^;]{0,30}\bfine\b",
            @"\blift(?:s|ed)?\b|\bremov\w+|\bresolv\w+|\bresubmi\w+|\baddress\w*|\brefined\b|\bprice target|\bpath\b|\bmeeting\b|\bpit stop\b|\bgrand prix\b|\bformula (?:1|one)\b"),
        Of(BadNewsKind.FailedTrial, @"\b(?:" + Trial + @"|drug|thinner|pill|combo|therapy|treatment|candidate|mab|vaccine|phase\s?\S+)\b[^;]{0,150}\b(?:fails|failed|misses|missed|did not meet|does not meet|disappoints|falls short)\b(?!\s+(?:prior|other))" +
            @"|\b(?:fails|failed)\s+(?:in|to (?:meet|achieve)|phase|late.stage|mid.?stage)\b[^;]{0,60}\b(?:" + Trial + @"|endpoints?|goal)\b|\b(?:miss(?:es|ed)?|fails|failed|(?:did|does) not meet|fail(?:s|ed) to meet)\s+(?:its |the |both |all )?(?:main |primary |co.primary |dual |key |(?:\w+ )?(?:study |trial ))*(?:goals?|endpoints?)\b" +
            @"|\b(?:trial|study|phase\s?\S+) (?:failures?|flop)\b|(?<!\b(?:heart|kidney|liver|renal|respiratory|treatment)\s)\bfailures? (?:in|for|of)\b[^;]{0,60}\b" + Trial + @"\b|\b(?:discontinues?|discontinuation of|termination of|halts?|terminates?|stops?|ends|scraps)\b[^;]{0,60}\b(?:" + Trial + @"|phase\s?[123][ab]?|clinical (?:program|development))\b",
            @"\bdrill\w*|\bexploration\b|\bmerger\b|\bcited\b|\brivals?\b|\b(?:gains?|rises?|jumps?|rally|rallies|climbs?|surges?|soars?)\b[^;]{0,12}\b(?:following|after|as|on)\b|\b(?:judge|court|jury|lawsuits?|talc)\b|\bpositive\b|\bsuccess\w*|\bearly for efficacy\b|\btreatment.failure|\bpatients? (?:who|with)\b|\bestimates?\b|\bearnings\b|\beps\b|\bends? (?:of|enrol)|\benrol\w*|\b(?:certain|some) trial sites\b"),
        Of(BadNewsKind.ExecutiveLeaves, @"(?<role>\b" + Boss + @")\b[^;,]{0,35}?\b(?:resigns|resigned|resignation|steps down|stepped down|departs|departed|departure|ousted|ouster|fired|exits?|quits|dies|died|dismissed|terminated|removed|leaves|leaving|departing|stepping down|(?:to|will) (?:step down|depart|leave))\b" +
            @"|\b(?:resigns|resigned|resignation|departs|steps down|stepped down|stepping down|step down|depart|departing|ousted|fired|quits|exits)\s+(?:as|from)\s+(?<who>)[^;]{0,60}?(?<role>\b" + Boss + @")\b" +
            @"|\b(?:names|named|appoints|appointed)\s+(?!interim\b[^;]{0,60}\bas\b)[^;]{0,60}\binterim\b[^;,]{0,30}\b" + Boss + @"\b" +
            @"|\b" + Boss + @"\b[^;]{0,30}\bon (?:paid )?administrative leave\b|\b(?:ousts|fires|dismisses|terminates|removes|departure of|resignation of|death of|passing of)\b[^;,]{0,30}?(?<role>\b" + Boss + @")\b",
            @"\bformer\b|\bex-|\bretir\w*|\bpermanent\b|\bwas named interim\b|\bin (?:[a-z]+ )?20\d\d\b|\balleged (?:intention|plans?)\b|\bend of\b|\byear.end\b|\bsuccession\b|\bjoins?\b|\bbecomes?\b|\bnasdaq (?:dives|drops|falls)|\bmight\b|\bsignals?\b|\bpotential\b|\bceo\b[^;]{0,40}\bappointed interim\b[^;]{0,25}\bof\b|\binterim " + Boss + @" (?:exits|departs|leaves)|\bdivision\b|\bunit\b|\bdoor open\b|\b(?:americas?|europe|asia|emea|india|uk|china|japan|regional|brand)\s+" + Boss + @"\b|\b" + Boss + @" of [^;]{2,30}\b(?:americas?|europe|asia|emea|india|uk|china|japan)\b"),
        Of(BadNewsKind.Downgrade, @"\bdowngrades?\s+(?!on\b|to\b|after\b|by\b|from\b|for\b|as\b|stock\b|shares\b)(?<who>)|\bcuts\s+(?<who>)[^;,]{2,40}?\s+to\s+['""]?(?:sell|hold|neutral|under\w+|reduce|equal.?weight|market.perform|sector.perform|in.?line)\b|\bcuts\s+(?<who>)[^;,]{2,30}?\s+rating\b|\banalyst(?: rating)? downgrades? for\s+(?<who>)",
            @"\bcredit\b|\bdebt\b|\bmoody\W?s\b|\bs&p\b|\bfitch\b|" + WholeSector + @"|\brating downgrade\)|\bupgrades?\b"),
        Of(BadNewsKind.Downgrade, @"\bdowngraded\s+(?:to|by|at|from|on)\b|\bstock downgraded\b|\b(?:shares?|stock)\b[^;]{0,50}\b(?:gets|following|after|on|by|as)\b[^;]{0,40}\bdowngrade(?:s (?:the )?(?:stock|shares))?\b|\b(?:receives?|faces) (?:an )?analyst downgrades?\b",
            @"\bcredit\b|\bdebt\b|\bmoody\W?s\b|\bs&p\b|\bfitch\b|" + WholeSector + @"|\brating downgrade\)|\bupgrades?\b"),
        Of(BadNewsKind.Downgrade, @"\bdowngrad(?:es|ing)\s+(?:the\s+)?(?:stock|shares)\b|\bdouble downgrade\b",
            @"^" + Broker + @"\b|\bcredit\b|\bdebt\b|\bmoody\W?s\b|\bs&p\b|\bfitch\b|" + WholeSector + @"|\bupgrades?\b"),
        Of(BadNewsKind.ContractLost, @"\b(?:loses|lost)\b[^;,]{0,50}\b(?:contract|customer|client)\b|\breceives?\b[^;,]{0,30}\btermination\b[^;,]{0,40}\bcontract\b|\b(?:contract|order)s?\s+(?:is |was |are |were )?(?:terminated|cancell?ed|cancellation|termination)\b" +
            @"|\breceive[sd]?\b[^;]{0,25}\b(?:termination notice|notice\b[^;]{0,40}\bterminat\w+)|\btermination of\b[^;]{0,30}\b(?:collaboration|distribution|supply|license)\b[^;]{0,12}\bagreement with\b",
            @"\bmerger\b|\barrangement\b|\bacquisition\b|\boffering\b|\bsales agreement\b|\brating\b|\blease\b|\bcredit\b|\bwarrants?\b|\boption\b|\bplacement\b|\bunion\b|\bemployment\b|\bwins?\b|\bafter winning\b|\bnasdaq\b|\bnyse\b"),
        Of(BadNewsKind.ContractLost, @"\b(?:cancels|terminates|scraps|ends)\b[^;,]{0,45}\b(?:contract|order|supply agreement|deal)\s+with\s+(?<who>)",
            @"\bmerger\b|\bacquisition\b|\bunion\b|\bwins?\b")
    ];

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
    private static readonly Regex TickerInBrackets = new(@"\((?:(?:NASDAQ|NYSE|AMEX|NYSE American)\s*:\s*)?(?<ticker>[A-Z]{1,5}(?:[.\-][A-Z])?)\)", RegexOptions.CultureInvariant, Limit);

    /// <summary>All bad news in a headline, at most one finding for each company and kind.</summary>
    public static IReadOnlyList<BadNewsFinding> Find(string headline, IReadOnlyCollection<string> symbols, CompanyNames names)
    {
        var text = WithoutAccents(EconomicNewsRuleClassifier.NormalizeText(headline));
        if (text.Length == 0 || NotAnEvent.IsMatch(text)) return [];
        var findings = new List<BadNewsFinding>();
        foreach (var rule in Rules)
        {
            if (rule.Pattern.Match(text) is not { Success: true } match || rule.Except?.IsMatch(text) == true) continue;
            if (FindCompany(rule.Kind, text, match, symbols, names) is { } symbol && !findings.Exists(finding => finding.Kind == rule.Kind && finding.Symbol == symbol))
                findings.Add(new(symbol, rule.Kind, match.Value));
        }

        return findings;
    }

    // The place the rule names comes first. Otherwise the company that starts the sentence part, then the one that starts the headline.
    private static string? FindCompany(BadNewsKind kind, string text, Match match, IReadOnlyCollection<string> symbols, CompanyNames names)
    {
        if (match.Groups["role"] is { Success: true } role)
        {
            if (names.FindBefore(text, role.Index, symbols) is { } before) return before;
            // "Startup CEO" and "One Medical CEO" are other companies' chiefs, so only a chief without a name before may belong to the headline's company.
            if (!NoNameBeforeRole.IsMatch(text[..role.Index])) return null;
            if (Pattern(@"\G" + Boss + @"\b(?:,[^;]{0,60})?\s+of\s+").Match(text, role.Index) is { Success: true } of) return names.FindAt(text, of.Index + of.Length, symbols);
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
            if ((kind is BadNewsKind.GuidanceCut or BadNewsKind.EarningsMiss) && OtherName.IsMatch(text[from..match.Index])) return null;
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
    private static Rule Of(BadNewsKind kind, string pattern, string? except = null) => new(kind, Pattern(pattern), except is null ? null : Pattern(except));

    // Prepares an expression that ignores upper and lower case.
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
}
