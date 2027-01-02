using System.Globalization;
using TradingFlow.Domain.News;

namespace TradingFlow.Web.Services;

/// <summary>The price of a held stock when its bad news could first be acted on, and now. A price that is not known is null.</summary>
public sealed record PriceSinceNews(decimal? AtNews, decimal? Now);

/// <summary>What the desk shows about one stock: labels for its row and lines for the panel.</summary>
public sealed record StockBadNewsView(string Ticker, IReadOnlyList<PredictionBadge> Badges, IReadOnlyList<PredictionLine> Lines);

/// <summary>Puts bad news into plain words and says what a sale rule would do. It decides nothing, and nothing is ever sold because of it.</summary>
public static class BadNewsPresenter
{
    private const string NothingSold = "This flag sends no order.";
    // The automatic buyer follows Market Predictor's nightly news rule, which is older than this flag and does not know it.
    private const string NightlyRule = "The automatic buyer's nightly rule is separate and can still sell on bad news, also on a downgrade alone.";
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    /// <summary>Builds the view of one stock. Prices are needed only for serious news of a held stock.</summary>
    public static StockBadNewsView Present(string ticker, bool isHeld, BadNewsAnswer answer, IReadOnlyDictionary<BadNewsStory, PriceSinceNews> prices, DateTimeOffset now)
    {
        var stories = answer.Stories.Where(story => story.Symbol == ticker).ToArray();
        var badges = stories.GroupBy(story => story.Kind).Select(kind => kind.First()).OrderByDescending(story => story.IsSerious)
            .Select(story => new PredictionBadge($"{NameOf(story.Kind)} · {Age(now - story.PublishedAtUtc)}", story.IsSerious ? "bad" : "warn", $"{story.Headline} ({DetailOf(story)}) {NothingSold}")).ToList();
        var lines = stories.Select(story => new PredictionLine(NameOf(story.Kind), story.Headline, DetailOf(story),
            isHeld ? $"{SaleRule(story, prices.GetValueOrDefault(story))} {NothingSold} {NightlyRule}" : "")).ToList();
        if (!isHeld) return new(ticker, badges, lines);

        if (answer.Problem is { } problem)
        {
            badges.Add(new("Bad news check incomplete", "warn", problem));
            lines.Insert(0, new("The check is incomplete", "", problem, ""));
        }
        else if (stories.Length == 0)
        {
            var shown = Enum.GetValues<BadNewsKind>().Except(answer.NotShown).ToArray();
            lines.Add(new($"None of these found: {NamesOf(shown, ", ")}", "", $"Looked back {String.Join(", ", shown.Select(kind => $"{kind.TradingDays()} trading days for {NameOf(kind).ToLowerInvariant()}"))}. Unusual wording is missed, so this is no proof that there is none.", ""));
        }

        if (answer.MissingNews is { } missing) lines.Add(new("Some news is missing", "", missing, ""));
        if (answer.NotShown.Count > 0)
            lines.Add(new("Not checked here", "", $"{NamesOf(answer.NotShown, ", ")}. Read the news for these yourself: recognising them has not been proven accurate enough to show.", ""));
        return new(ticker, badges, lines);
    }

    /// <summary>The alert about one story of a bought stock.</summary>
    /// <param name="sentence">The article's worst sentence, when one is known.</param>
    public static LocalServices.HeldStockAlert Alert(BadNewsStory story, DateTimeOffset now, string? sentence = null) => new(String.Create(Text, $"{story.Symbol}|{story.Kind}|{story.PublishedAtUtc.UtcDateTime:yyyyMMddHHmmss}"), story.Symbol, story.IsSerious,
        $"{NameOf(story.Kind)} · {Age(now - story.PublishedAtUtc)}", story.Headline, $"{(sentence is null ? "" : $"From the article: {sentence} ")}{DetailOf(story)}. {NothingSold}", story.IsLive ? story.FlaggedAtUtc : story.PublishedAtUtc);

    /// <summary>The alert about good news of a stock that is sold short.</summary>
    public static LocalServices.HeldStockAlert Alert(GoodNewsStory story, DateTimeOffset now) => new(String.Create(Text, $"{story.Symbol}|{story.Kind}|{story.PublishedAtUtc.UtcDateTime:yyyyMMddHHmmss}"), story.Symbol, story.IsSerious,
        $"{NameOf(story.Kind)}, you are short · {Age(now - story.PublishedAtUtc)}", story.Headline,
        $"{(story.IsSerious ? "Serious" : "Minor")} · {story.Source ?? "unknown source"} · received {UiDisplayFormatter.FormatAuditInstant(story.ReceivedAtUtc)}. {NothingSold}", story.ReceivedAtUtc);

    // Several kinds in one sentence.
    private static string NamesOf(IEnumerable<BadNewsKind> kinds, string separator) => String.Join(separator, kinds.Select(kind => NameOf(kind).ToLowerInvariant()));

    // What the planned rule, serious news and a lower price than when it was known, would do now. How large the fall must be is not decided yet.
    private static string SaleRule(BadNewsStory story, PriceSinceNews? price) => (story, price) switch
    {
        ({ IsSerious: false }, _) => "The planned sale rule would ignore it, because this kind is minor.",
        ({ IsLive: false }, _) => "This news was recognised later than it came out, so a sale rule cannot be judged.",
        (_, { AtNews: { } then, Now: { } now }) => String.Create(Text, $"The price is {now:0.00}; it was {then:0.00} when trading was first possible after the news. If any fall counted, a sale rule would {(now < then ? "sell now" : "not sell now")}."),
        (_, { AtNews: null, Now: not null }) => "There is no finished candle of regular trading since the news yet, so a sale rule would wait.",
        _ => "The price since the news is not known, so a sale rule cannot be judged."
    };

    // How the news is rated, where it comes from, when it arrived and how long it counts.
    private static string DetailOf(BadNewsStory story) => (story.IsSerious ? "Serious" : "Minor") + $" · {story.Source ?? "unknown source"} · received " +
        UiDisplayFormatter.FormatAuditInstant(story.ReceivedAtUtc) + (story.Headlines > 1 ? $" · {story.Headlines} headlines" : "") +
        $" · counts until about {story.CountsUntil.ToString("d MMM", Text)}";

    // How long ago, in the largest fitting unit.
    internal static string Age(TimeSpan age) => age.TotalMinutes < 60 ? $"{Math.Max(0, (int)age.TotalMinutes)} min" : age.TotalHours < 48 ? $"{(int)age.TotalHours} h" : $"{(int)age.TotalDays} d";

    /// <summary>The words shown for a kind of good news.</summary>
    internal static string NameOf(GoodNewsKind kind) => kind switch
    {
        GoodNewsKind.TakeoverOffer => "Takeover offer",
        GoodNewsKind.GuidanceRaise => "Outlook raised",
        GoodNewsKind.DrugApproval => "Medicine approved",
        GoodNewsKind.TrialSuccess => "Late trial succeeded",
        GoodNewsKind.EarningsBeat => "Earnings beat",
        GoodNewsKind.Upgrade => "Analyst upgrade",
        GoodNewsKind.ContractWon => "Large contract won",
        _ => "Share buyback"
    };

    /// <summary>The words shown for a kind of bad news.</summary>
    internal static string NameOf(BadNewsKind kind) => kind switch
    {
        BadNewsKind.GuidanceCut => "Guidance cut",
        BadNewsKind.EarningsMiss => "Earnings miss",
        BadNewsKind.ShareSale => "Share sale",
        BadNewsKind.AccountingTrouble => "Accounting trouble",
        BadNewsKind.RegulatorAgainst => "Regulator against it",
        BadNewsKind.FailedTrial => "Failed drug trial",
        BadNewsKind.ExecutiveLeaves => "Chief leaves",
        BadNewsKind.Downgrade => "Downgrade",
        BadNewsKind.ContractLost => "Contract lost",
        _ => kind.ToString()
    };
}
