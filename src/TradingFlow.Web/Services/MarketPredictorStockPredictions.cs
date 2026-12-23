using System.Text.Json.Serialization;

namespace TradingFlow.Web.Services;

/// <summary>
/// Market Predictor's four display-only predictions for one stock, as saved by its nightly job.
/// Each block is "predicted", "not_covered" or "unavailable"; the last two carry a reason and no numbers.
/// Nothing here is an order signal, and no order, ticket or paper-trading code may read it.
/// </summary>
public sealed record StockPrediction(
    [property: JsonPropertyName("ticker")] string Ticker,
    [property: JsonPropertyName("midcap")] MidcapPrediction? Midcap,
    [property: JsonPropertyName("sp500")] Sp500Prediction? Sp500,
    [property: JsonPropertyName("earnings")] EarningsMovePrediction? Earnings,
    [property: JsonPropertyName("general")] GeneralPrediction? General);

/// <summary>What every prediction block states about itself.</summary>
public interface IPredictionBlock
{
    string? Status { get; }
    string? Reason { get; }

    /// <summary>True when every number the pages show for a predicted block is present.</summary>
    bool IsComplete { get; }
}

/// <summary>Rank among the liquid mid-caps scored that night; the live research model buys the best 15.</summary>
public sealed record MidcapPrediction(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("rank")] int? Rank = null,
    [property: JsonPropertyName("stocks_ranked")] int? StocksRanked = null,
    [property: JsonPropertyName("action")] string? Action = null) : IPredictionBlock
{
    [JsonIgnore] public bool IsComplete => Rank is not null && StocksRanked is not null && Action is not null;
}

/// <summary>One-year momentum rank among S&amp;P 500 companies. Rank is null when the company is too weak to be ranked.</summary>
public sealed record Sp500Prediction(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("rank")] int? Rank = null,
    [property: JsonPropertyName("companies_ranked")] int? CompaniesRanked = null,
    [property: JsonPropertyName("rule")] string? Rule = null,
    [property: JsonPropertyName("explanation")] string? Explanation = null,
    [property: JsonPropertyName("picked")] bool? Picked = null,
    [property: JsonPropertyName("scored_ticker")] string? ScoredTicker = null) : IPredictionBlock
{
    [JsonIgnore] public bool IsComplete => CompaniesRanked is not null && Rule is not null && Picked is not null && (Rank is not null || Rule == "sell");
}

/// <summary>Size, in percent against SPY, of the price move on the session that reacts to the next earnings report.</summary>
public sealed record EarningsMovePrediction(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("report_date")] DateOnly? ReportDate = null,
    [property: JsonPropertyName("expected_move_pct")] decimal? ExpectedMovePct = null,
    [property: JsonPropertyName("move_low_pct")] decimal? MoveLowPct = null,
    [property: JsonPropertyName("move_high_pct")] decimal? MoveHighPct = null,
    [property: JsonPropertyName("usual_move_pct")] decimal? UsualMovePct = null,
    [property: JsonPropertyName("last_reports")] IReadOnlyList<PastEarningsReaction>? LastReports = null) : IPredictionBlock
{
    [JsonIgnore] public bool IsComplete => ExpectedMovePct is not null && MoveLowPct is not null && MoveHighPct is not null;
}

/// <summary>The price move against SPY after one earlier report.</summary>
public sealed record PastEarningsReaction(
    [property: JsonPropertyName("session")] DateOnly? Session,
    [property: JsonPropertyName("move_against_spy_pct")] decimal? MoveAgainstSpyPct);

/// <summary>Likely range of the return against SPY over the next 21 sessions.</summary>
public sealed record GeneralPrediction(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("range_low_pct")] decimal? RangeLowPct = null,
    [property: JsonPropertyName("range_high_pct")] decimal? RangeHighPct = null,
    [property: JsonPropertyName("rank_pct")] decimal? RankPct = null,
    [property: JsonPropertyName("beat_spy_share_pct")] decimal? BeatSpySharePct = null) : IPredictionBlock
{
    [JsonIgnore] public bool IsComplete => RangeLowPct is not null && RangeHighPct is not null;
}

/// <summary>The nightly file a prediction came from. IsLatestSession is false once a newer session has closed.</summary>
public sealed record PredictionSource(
    [property: JsonPropertyName("decision_date")] DateOnly? DecisionDate,
    [property: JsonPropertyName("is_latest_session")] bool? IsLatestSession);

/// <summary>One stock's predictions together with the nightly files they were read from.</summary>
public sealed record DatedStockPrediction(StockPrediction Prediction, PredictionSource MidcapAndSp500, PredictionSource EarningsAndGeneral);

/// <summary>
/// Answer for a list of stocks. Status is "available", or the word for the failure with its Reason; after a failure
/// Stocks still holds those read successfully within the last five minutes.
/// Trust holds Market Predictor's own sentence per model on how far to believe it.
/// </summary>
public sealed record StockPredictionResult(
    string Status,
    string? Reason,
    IReadOnlyDictionary<string, DatedStockPrediction> Stocks,
    IReadOnlyDictionary<string, string> Trust);

internal sealed record StockPredictionsRequestWire([property: JsonPropertyName("tickers")] IReadOnlyList<string> Tickers);

internal sealed record StockPredictionSourcesWire(
    [property: JsonPropertyName("midcap_and_sp500")] PredictionSource? MidcapAndSp500,
    [property: JsonPropertyName("earnings_and_general")] PredictionSource? EarningsAndGeneral);

internal sealed record StockPredictionsResponseWire(
    [property: JsonPropertyName("research_only")] bool? ResearchOnly,
    [property: JsonPropertyName("actionable")] bool? Actionable,
    [property: JsonPropertyName("sources")] StockPredictionSourcesWire? Sources,
    [property: JsonPropertyName("predictions")] IReadOnlyList<StockPrediction>? Predictions);

internal sealed record PredictionModelWire(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("trust")] string? Trust);

internal sealed record PredictionModelsResponseWire(
    [property: JsonPropertyName("research_only")] bool? ResearchOnly,
    [property: JsonPropertyName("actionable")] bool? Actionable,
    [property: JsonPropertyName("models")] IReadOnlyList<PredictionModelWire>? Models);

[JsonSerializable(typeof(StockPredictionsRequestWire))]
[JsonSerializable(typeof(StockPredictionsResponseWire))]
[JsonSerializable(typeof(PredictionModelsResponseWire))]
internal sealed partial class StockPredictionJsonContext : JsonSerializerContext;
