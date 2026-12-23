using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace TradingFlow.Web.Services;

/// <summary>
/// Display-only predictions per stock (<c>/v1/research/predictions</c>). Answers are kept in memory for five
/// minutes, because the source changes once a night. A failure is remembered for 30 seconds, so pages that ask
/// every few seconds do not wait for a stopped service each time.
/// </summary>
public sealed partial class MarketPredictorHttpClient
{
    internal static readonly string[] PredictionModels = ["midcap", "sp500", "earnings", "general"];

    /// <summary>
    /// Market Predictor accepts 60 requests a minute for all callers together. The display pages may use half,
    /// so they can never use up the requests that the cohort reads need.
    /// </summary>
    internal const int PredictionRequestsPerMinute = 30;
    private const int MaximumKeptPredictions = 10_000;
    private static readonly TimeSpan PredictionLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PredictionFailureLifetime = TimeSpan.FromSeconds(30);
    private static readonly ResearchFailure IncompletePrediction = new("unavailable", "Market Predictor's answer for this stock was incomplete.");

    private sealed record KeptPrediction(DatedStockPrediction Stock, DateTimeOffset ReadAt);
    private sealed record KeptTrust(IReadOnlyDictionary<string, string> Text, DateTimeOffset ReadAt);
    private sealed record KeptFailure(ResearchFailure Failure, DateTimeOffset SeenAt);

    private readonly ConcurrentDictionary<string, KeptPrediction> keptPredictions = new(StringComparer.Ordinal);
    // One caller at a time asks Market Predictor, so pages opened together share one answer. Only that caller writes the fields below.
    private readonly SemaphoreSlim predictionGate = new(1, 1);
    private readonly Queue<DateTimeOffset> predictionRequests = new();
    private volatile KeptTrust? keptTrust;
    private KeptFailure? keptPredictionFailure;

    /// <summary>Market Predictor's spelling of a symbol: upper case, share classes with a dash (BRK-B).</summary>
    public static string PredictionTicker(string? symbol) => (symbol ?? String.Empty).Trim().ToUpperInvariant().Replace('.', '-');

    /// <summary>
    /// Reads the four predictions for any number of stocks, at most 100 per request. Symbols that are not valid US
    /// tickers are left out of the answer. After a failure the answer names it and keeps the stocks already read.
    /// </summary>
    /// <returns>Stocks keyed by <see cref="PredictionTicker"/>, with the status of the read.</returns>
    public async Task<StockPredictionResult> GetStockPredictionsAsync(IEnumerable<string> symbols, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        var none = new Dictionary<string, string>();
        if (!options.IsConfigured)
            return new("not_configured", NotConfiguredReason, new Dictionary<string, DatedStockPrediction>(), none);
        var tickers = symbols.Select(PredictionTicker).Where(IsCohortTicker).Distinct(StringComparer.Ordinal).ToArray();

        // A page whose stocks are all kept is answered at once, also during a failure or another caller's slow read.
        if (FreshTrust() is { } keptText && KeptStocks(tickers) is var complete && complete.Count == tickers.Length)
            return new("available", null, complete, keptText);
        await predictionGate.WaitAsync(cancellationToken);
        try
        {
            // Taken once, so a stock whose five minutes end during a slow read does not drop out of this answer.
            var stocks = KeptStocks(tickers);
            var failure = RecentFailure() ?? await ReadTrustAsync(cancellationToken);
            foreach (var batch in tickers.Where(ticker => !stocks.ContainsKey(ticker)).Chunk(MaximumTickersPerRequest))
            {
                if (failure is not null) break;
                failure = await ReadPredictionBatchAsync(batch, cancellationToken);
                if (failure is null) foreach (var ticker in batch) stocks[ticker] = keptPredictions[ticker].Stock;
            }
            // Stocks are shown only together with the sentences on how far to trust them.
            return keptTrust?.Text is { } trust
                ? new(failure?.Status ?? "available", failure?.Reason, stocks, trust)
                : new(failure?.Status ?? "available", failure?.Reason, new Dictionary<string, DatedStockPrediction>(), none);
        }
        finally
        {
            predictionGate.Release();
        }
    }

    /// <summary>The saved answers that are less than five minutes old, by ticker.</summary>
    private Dictionary<string, DatedStockPrediction> KeptStocks(IEnumerable<string> tickers)
    {
        var (now, stocks) = (timeProvider.GetUtcNow(), new Dictionary<string, DatedStockPrediction>(StringComparer.Ordinal));
        foreach (var ticker in tickers)
            if (keptPredictions.TryGetValue(ticker, out var kept) && now - kept.ReadAt < PredictionLifetime) stocks[ticker] = kept.Stock;
        return stocks;
    }

    /// <summary>The saved sentences on how far to trust each model, while they are less than five minutes old.</summary>
    private IReadOnlyDictionary<string, string>? FreshTrust() =>
        keptTrust is { } kept && timeProvider.GetUtcNow() - kept.ReadAt < PredictionLifetime ? kept.Text : null;

    /// <summary>The last failure while it is less than 30 seconds old.</summary>
    private ResearchFailure? RecentFailure() =>
        keptPredictionFailure is { } kept && timeProvider.GetUtcNow() - kept.SeenAt < PredictionFailureLifetime ? kept.Failure : null;

    /// <summary>Remembers a failure from the moment it happened, so a slow timeout does not shorten the pause.</summary>
    private ResearchFailure RememberFailure(ResearchFailure failure)
    {
        keptPredictionFailure = new KeptFailure(failure, timeProvider.GetUtcNow());
        return failure;
    }

    /// <summary>Counts a request against this minute's share; false when the share is used up.</summary>
    private bool TakePredictionRequest()
    {
        var now = timeProvider.GetUtcNow();
        while (predictionRequests.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromMinutes(1)) predictionRequests.Dequeue();
        if (predictionRequests.Count >= PredictionRequestsPerMinute) return false;
        predictionRequests.Enqueue(now);
        return true;
    }

    /// <summary>Reads the sentence per model on how far to trust it, unless it is still kept. Returns the failure, if any.</summary>
    private async Task<ResearchFailure?> ReadTrustAsync(CancellationToken cancellationToken)
    {
        if (FreshTrust() is not null) return null;
        if (!TakePredictionRequest()) return RememberFailure(TooManyRequests);
        var (payload, failure) = await SendResearchAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "v1/research/predictions/models"),
            StockPredictionJsonContext.Default.PredictionModelsResponseWire, "prediction models", cancellationToken);
        if (failure is { } failed) return RememberFailure(failed);
        if (payload!.ResearchOnly is not true || payload.Actionable is not false)
            return RememberFailure(Incompatible("The prediction models did not declare research_only=true and actionable=false."));
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var model in payload.Models ?? [])
            if (model?.Model is { } name && !String.IsNullOrWhiteSpace(model.Trust)) text[name] = model.Trust;
        if (!PredictionModels.All(text.ContainsKey))
            return RememberFailure(Incompatible("Market Predictor did not say how far each prediction can be trusted."));
        keptTrust = new KeptTrust(text, timeProvider.GetUtcNow());
        return null;
    }

    /// <summary>
    /// Reads and keeps one batch. The batch counts only when it is research-only and holds exactly the stocks asked
    /// for; within it, a block with a missing number becomes "unavailable" for that stock alone. Returns the failure, if any.
    /// </summary>
    private async Task<ResearchFailure?> ReadPredictionBatchAsync(string[] tickers, CancellationToken cancellationToken)
    {
        if (!TakePredictionRequest()) return RememberFailure(TooManyRequests);
        var (payload, failure) = await SendResearchAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "v1/research/predictions")
            {
                Content = JsonContent.Create(new StockPredictionsRequestWire(tickers), StockPredictionJsonContext.Default.StockPredictionsRequestWire)
            },
            StockPredictionJsonContext.Default.StockPredictionsResponseWire, $"stock predictions ({tickers.Length} symbols)", cancellationToken);
        if (failure is { } failed) return RememberFailure(failed);
        if (PredictionProblem(payload!, tickers) is { } problem) return RememberFailure(Incompatible(problem));

        var now = timeProvider.GetUtcNow();
        var (nightly, outlook) = (payload!.Sources!.MidcapAndSp500!, payload.Sources.EarningsAndGeneral!);
        if (keptPredictions.Count > MaximumKeptPredictions) keptPredictions.Clear();
        foreach (var stock in payload.Predictions!)
            keptPredictions[stock.Ticker] = new KeptPrediction(new DatedStockPrediction(WithoutIncompleteBlocks(stock, nightly, outlook), nightly, outlook), now);
        return null;
    }

    /// <summary>Returns why a whole answer cannot be used, or null.</summary>
    private static string? PredictionProblem(StockPredictionsResponseWire payload, string[] tickers)
    {
        if (payload.ResearchOnly is not true || payload.Actionable is not false)
            return "The predictions did not declare research_only=true and actionable=false.";
        if (payload.Sources is not { MidcapAndSp500: not null, EarningsAndGeneral: not null })
            return "The predictions did not say which night they come from.";
        if (payload.Predictions is not { } stocks || stocks.Any(stock => stock is null) ||
            !stocks.Select(stock => stock.Ticker).Order(StringComparer.Ordinal).SequenceEqual(tickers.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            return "The predictions are not for exactly the stocks that were asked for.";
        return null;
    }

    /// <summary>Replaces every block that lacks a number, a date or a reason, so a page never shows a half answer.</summary>
    private StockPrediction WithoutIncompleteBlocks(StockPrediction stock, PredictionSource nightly, PredictionSource outlook)
    {
        // Keeps a usable block and otherwise names the stock in the log and uses the replacement.
        T Checked<T>(T? block, PredictionSource source, T replacement) where T : class, IPredictionBlock
        {
            var usable = block?.Status switch
            {
                "predicted" => block.IsComplete && source.DecisionDate is not null,
                "not_covered" or "unavailable" => !String.IsNullOrWhiteSpace(block.Reason),
                _ => false
            };
            if (usable) return block!;
            logger.LogWarning("Market Predictor's {Block} for {Ticker} was incomplete.", typeof(T).Name, stock.Ticker);
            return replacement;
        }
        var (status, reason) = (IncompletePrediction.Status, IncompletePrediction.Reason);
        return stock with
        {
            Midcap = Checked(stock.Midcap, nightly, new(status, reason)),
            Sp500 = Checked(stock.Sp500, nightly, new(status, reason)),
            Earnings = Checked(stock.Earnings, outlook, new(status, reason)),
            General = Checked(stock.General, outlook, new(status, reason))
        };
    }

    private static ResearchFailure TooManyRequests =>
        new("unavailable", $"The pages already asked Market Predictor {PredictionRequestsPerMinute} times this minute.");

    /// <summary>Logs and returns an answer that breaks the agreed form.</summary>
    private ResearchFailure Incompatible(string problem)
    {
        logger.LogWarning("Market Predictor stock predictions were incompatible: {Problem}", problem);
        return new ResearchFailure("incompatible", problem);
    }
}
