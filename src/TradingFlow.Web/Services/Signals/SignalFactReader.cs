using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Signals;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>Adds to new signals what was known besides the rules: price, important news and Market Predictor's rank. A fact that cannot be read stays empty.</summary>
public sealed class SignalFactReader(AlpacaQuoteService quotes, MorningReader morning, TimeProvider clock, ILogger<SignalFactReader> logger, MarketPredictorHttpClient? predictor = null)
{
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    /// <summary>Writes one record per signal. The same signal always gets the same id, so a repeated check adds nothing.</summary>
    public async Task<IReadOnlyList<StrategySignal>> DescribeAsync(IReadOnlyList<ListedStockCheck> signals, CancellationToken cancellationToken)
    {
        if (signals.Count == 0) return [];
        var symbols = signals.Select(item => item.Check.Symbol).Distinct(StringComparer.Ordinal).ToArray();
        var prices = await TryAsync("prices", () => quotes.GetNewestQuotesAsync(symbols, cancellationToken), cancellationToken);
        var news = await morning.TryReadAsync(symbols, cancellationToken);
        var predictions = predictor is { IsConfigured: true } ? await TryAsync("predictions", () => predictor.GetStockPredictionsAsync(symbols, cancellationToken), cancellationToken) : null;
        return signals.Select(item =>
        {
            var (check, identity) = (item.Check, item.Strategy.Strategy.Identity);
            var prediction = predictions?.Stocks.GetValueOrDefault(MarketPredictorHttpClient.PredictionTicker(check.Symbol))?.Prediction;
            var (rank, list) = prediction switch
            {
                { Midcap: { Status: "predicted", Rank: { } midcap } } => (midcap, "Mid-cap"),
                { Sp500: { Status: "predicted", Rank: { } large } } => (large, "S&P 500"),
                _ => ((int?)null, (string?)null)
            };
            var headline = news.Stocks.GetValueOrDefault(check.Symbol)?.News;
            return new StrategySignal(StrategyDecisionRequestAssembler.CreateDeterministicId(new { kind = "strategy_signal", identity, check.Symbol, check.DecidedAtUtc }), identity.StrategyId, identity.SemanticVersion,
                identity.ContentSha256, check.Symbol, item.ListName, check.Day!.Value, check.DecidedAtUtc!.Value, clock.GetUtcNow(), check.Direction, prices?.GetValueOrDefault(check.Symbol)?.MidPrice,
                check.Entry!.Value, check.Stop!.Value, check.Target, check.SpyClose, rank, list, headline is null ? null : JsonSerializer.Serialize(headline, Format),
                JsonSerializer.Serialize(check.Rules, Format), check.DecisionSha256 ?? "");
        }).ToArray();
    }

    // A missing extra fact must not lose the signal.
    private async Task<T?> TryAsync<T>(string what, Func<Task<T>> read, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "The {What} of new signals could not be read; they are saved without them.", what);
            return null;
        }
    }
}
