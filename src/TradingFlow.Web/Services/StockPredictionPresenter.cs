using System.Globalization;

namespace TradingFlow.Web.Services;

/// <summary>A small label for a stock row. Tone is "good", "warn" or "muted"; Detail is the tooltip.</summary>
public sealed record PredictionBadge(string Label, string Tone, string Detail);

/// <summary>One prediction in the selected-stock panel: what it says, from when, and how far to trust it.</summary>
public sealed record PredictionLine(string Title, string Headline, string Detail, string Trust);

/// <summary>
/// The earnings page's block. ReportDate (New York) is the report the numbers are for; the page compares it with
/// the date on its card. It is null when the nightly data has no date for the next report.
/// </summary>
public sealed record EarningsPredictionText(string Status, string? ReportDate, string? ReportDateLabel, string Summary, string Detail);

public sealed record StockPredictionView(
    string Ticker, IReadOnlyList<PredictionBadge> Badges, IReadOnlyList<PredictionLine> Lines, EarningsPredictionText Earnings);

/// <summary>
/// Turns Market Predictor's numbers into the words the pages show. It decides nothing. Wording describes what the
/// research model does, never what the reader should do, and Market Predictor's internal codes are never shown.
/// </summary>
public static class StockPredictionPresenter
{
    private const string DisplayOnly = "Display only, not an order signal.";
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    /// <summary>Builds the badges, panel lines and earnings block of one stock.</summary>
    public static StockPredictionView Present(DatedStockPrediction stock, IReadOnlyDictionary<string, string> trust)
    {
        var (prediction, nightly, outlook) = stock;
        var midcap = Line("Mid-cap model", prediction.Midcap!, nightly, trust["midcap"], MidcapHeadline, _ => null);
        var sp500 = Line("S&P 500 momentum", prediction.Sp500!, nightly, trust["sp500"], Sp500Headline, block => Sp500Detail(block, prediction.Ticker));
        var earnings = Line("Next earnings move", prediction.Earnings!, outlook, trust["earnings"], EarningsHeadline,
            block => Capital(String.Join(" · ", EarningsHistory(block))) + ". Moves are measured against SPY.");
        var general = Line("General outlook", prediction.General!, outlook, trust["general"], GeneralHeadline, GeneralDetail);

        // The general model gets no badge: in tests it barely beat chance. Earnings gets one only once the report date is known.
        var badges = new List<PredictionBadge>();
        if (prediction.Midcap is { Status: "predicted" } rank)
            badges.Add(Badge($"Mid-cap {rank.Rank}/{rank.StocksRanked}", rank.Action == "BUY" ? "good" : "muted", nightly, midcap));
        if (prediction.Sp500 is { Status: "predicted" } momentum)
            badges.Add(Badge(momentum.Rank is null ? "S&P weak" : $"S&P {momentum.Rank}/{momentum.CompaniesRanked}",
                momentum.Picked == true ? "good" : momentum.Rule == "sell" ? "warn" : "muted", nightly, sp500));
        if (prediction.Earnings is { Status: "predicted", ReportDate: { } date } move)
            badges.Add(Badge($"Earnings {Day(date)} ±{Percent(move.ExpectedMovePct)}", "muted", outlook, earnings));
        return new StockPredictionView(prediction.Ticker, badges, [midcap, sp500, earnings, general], EarningsText(prediction.Earnings!, outlook, trust["earnings"]));
    }

    /// <summary>Writes one panel line, or the reason why this model says nothing about the stock.</summary>
    private static PredictionLine Line<T>(string title, T block, PredictionSource source, string trust, Func<T, string> headline, Func<T, string?> detail)
        where T : IPredictionBlock => block.Status switch
        {
            "predicted" => new(title, headline(block), String.Join(" ", new[] { detail(block), Capital(Dated(source)) + "." }.Where(part => part is not null)), trust),
            "not_covered" => new(title, "Not covered", block.Reason!, String.Empty),
            _ => new(title, "Unavailable", block.Reason!, String.Empty)
        };

    /// <summary>Makes a row label. One from an older night carries its date and loses its color, so it cannot pass for current.</summary>
    private static PredictionBadge Badge(string label, string tone, PredictionSource source, PredictionLine line)
    {
        var current = source.IsLatestSession == true;
        return new(current ? label : $"{label} (from {Day(source.DecisionDate!.Value)})", current ? tone : "muted",
            $"{line.Title}: {line.Headline}. {line.Detail} {line.Trust} {DisplayOnly}");
    }

    /// <summary>The rank counts every scored stock; the model itself skips those that are ruled out.</summary>
    private static string MidcapHeadline(MidcapPrediction block) => $"Rank {block.Rank} of {block.StocksRanked} · " + block.Action switch
    {
        "BUY" => "among the model's picks",
        "HOLD" => "not among the model's picks, but strong enough to be kept",
        "SELL_TECHNICAL" => "too weak for the model",
        "SELL_NEGATIVE_NEWS" or "VETO_NEGATIVE_CATALYST" => "ruled out by the model: bad news",
        "VETO_HIGH_DTC" => "ruled out by the model: too many shares sold short",
        "HOLD_MISSING_FINRA_DTC" => "ruled out by the model: short-interest data is missing",
        "AVOID_OVERNIGHT_BINARY" => "ruled out by the model: earnings report due",
        "PARK_SPY_STRESS" or "SELL_MACRO_PANIC" => "the model picks no mid-caps while the market is stressed",
        _ => "no plain description for the model's decision"
    };

    /// <summary>States the momentum rank; a company below the model's floor has none.</summary>
    private static string Sp500Headline(Sp500Prediction block) =>
        block.Rank is null ? "Too weak to be ranked" : $"Rank {block.Rank} of {block.CompaniesRanked}" + (block.Picked == true ? " · among the model's picks" : "");

    /// <summary>Says when the company was scored through its other share class (GOOGL through GOOG).</summary>
    private static string? Sp500Detail(Sp500Prediction block, string ticker) =>
        block.ScoredTicker is { } scored && scored != ticker ? $"Scored through the company's {scored} shares." : null;

    /// <summary>States the expected size of the move and the report it belongs to.</summary>
    private static string EarningsHeadline(EarningsMovePrediction block) =>
        $"±{Percent(block.ExpectedMovePct)}" + (block.ReportDate is { } date ? $" on the report of {Day(date)}" : " on its next report, date not known yet");

    /// <summary>The likely range and the past moves. A past figure that is missing is left out, never shown as zero.</summary>
    private static List<string> EarningsHistory(EarningsMovePrediction block)
    {
        var parts = new List<string> { $"likely range {Percent(block.MoveLowPct)} to {Percent(block.MoveHighPct)}" };
        if (block.UsualMovePct is not null) parts.Add($"average past move {Percent(block.UsualMovePct)}");
        var past = (block.LastReports ?? []).Where(report => report?.MoveAgainstSpyPct is not null).Select(report => Signed(report.MoveAgainstSpyPct)).ToArray();
        if (past.Length > 0) parts.Add($"last reports {String.Join(", ", past)}");
        return parts;
    }

    /// <summary>States the range the general model expects.</summary>
    private static string GeneralHeadline(GeneralPrediction block) =>
        $"{Signed(block.RangeLowPct)} to {Signed(block.RangeHighPct)} against SPY over 21 trading days";

    /// <summary>The general model's rank and chance, each only when known.</summary>
    private static string? GeneralDetail(GeneralPrediction block)
    {
        var parts = new List<string>();
        if (block.RankPct is not null) parts.Add($"ranked above {block.RankPct.Value.ToString("0", Text)}% of stocks");
        if (block.BeatSpySharePct is not null) parts.Add($"chance of beating SPY {block.BeatSpySharePct.Value.ToString("0", Text)}%");
        return parts.Count == 0 ? null : Capital(String.Join(" · ", parts)) + ".";
    }

    /// <summary>Writes the earnings page's single line and its tooltip.</summary>
    private static EarningsPredictionText EarningsText(EarningsMovePrediction block, PredictionSource source, string trust) => block.Status switch
    {
        "predicted" => new("predicted", block.ReportDate?.ToString("yyyy-MM-dd", Text), block.ReportDate is { } date ? Day(date) : null,
            String.Join(" · ", [$"Expected move ±{Percent(block.ExpectedMovePct)}", .. EarningsHistory(block), "up or down: coin toss", Dated(source)]),
            $"Price move against SPY on the session that reacts to the report. {trust} {DisplayOnly}"),
        "not_covered" => new("not_covered", null, null, "Expected move: not covered", block.Reason!),
        _ => new("unavailable", null, null, "Expected move: unavailable", block.Reason!)
    };

    /// <summary>Names the night the numbers come from, and says when a newer session has closed since.</summary>
    private static string Dated(PredictionSource source) =>
        $"data from {Day(source.DecisionDate!.Value)}" + (source.IsLatestSession == true ? "" : ", not yet updated for the latest session");

    private static string Capital(string sentence) => Char.ToUpperInvariant(sentence[0]) + sentence[1..];

    private static string Day(DateOnly date) => date.ToString("d MMM", Text);

    private static string Percent(decimal? value) => value!.Value.ToString("0.0", Text) + "%";

    private static string Signed(decimal? value) => value!.Value.ToString("+0.0;−0.0;0.0", Text) + "%";
}
