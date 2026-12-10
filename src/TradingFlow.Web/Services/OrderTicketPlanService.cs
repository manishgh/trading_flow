using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Web.Services;

/// <summary>Shared web/mobile projection of exact strategy prices, without broker writes.</summary>
public sealed class OrderTicketPlanService(ConfigCatalogService catalog, AlpacaQuoteService quotes,
    OperationalStatusService status, DeskTicketPlanService planner, MarketPredictorGuardrailService? guardrails = null,
    ILogger<OrderTicketPlanService>? logger = null)
{
    /// <summary>
    /// Advisory Market Predictor gap and landmine check for a long ticket on one symbol, using the same SIP
    /// quote source as the price plan. Quote failures degrade only the gap check so active landmine vetoes
    /// remain visible; DeskTicketPlanService remains the sole limit/stop/1R calculator.
    /// </summary>
    public async Task<TicketGuardrailWarning> GuardrailAsync(string? symbol, CancellationToken ct)
    {
        if (String.IsNullOrWhiteSpace(symbol) || DeskStreamTickers.Parse(symbol).Count != 1 || symbol.Contains(','))
            throw new InvalidOperationException("One equity symbol is required.");
        var normalized = symbol.Trim().ToUpperInvariant();
        if (guardrails is null || !guardrails.IsConfigured)
            return TicketGuardrailWarning.NotConfigured(normalized);
        AlpacaLatestQuote? quote = null;
        if (quotes is not null)
        {
            try
            {
                quote = (await quotes.GetLatestQuotesAsync([normalized], "sip", ct, allowStreamed: false)).GetValueOrDefault(normalized);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Latest SIP quote read failed for {Symbol} ticket guardrail; evaluating landmines without live midpoint.", normalized);
            }
        }
        return await guardrails.EvaluateTicketAsync(normalized, quote?.MidPrice, quote?.Timestamp, ct);
    }

    public async Task<OrderTicketPlanResponse> PlanAsync(OrderTicketPlanRequest request, CancellationToken ct)
    {
        if (request.ContractVersion != ContractVersions.VersionOne ||
            String.IsNullOrWhiteSpace(request.Symbol) ||
            DeskStreamTickers.Parse(request.Symbol).Count != 1 ||
            request.Symbol.Contains(','))
            throw new InvalidOperationException("A supported contract and one equity symbol are required.");
        var symbol = request.Symbol.Trim().ToUpperInvariant();
        StrategyDefinition? definition = null;
        if (request.Strategy is { } identity)
        {
            if (String.IsNullOrWhiteSpace(identity.StrategyId) || String.IsNullOrWhiteSpace(identity.SemanticVersion) ||
                identity.ContentSha256 is null || identity.ContentSha256.Length != 64 || !identity.ContentSha256.All(Uri.IsHexDigit))
                throw new InvalidOperationException("An exact strategy ID, version and SHA-256 are required.");
            var options = new List<TradingFlow.Web.Models.StrategyOption>();
            foreach (var mode in new[] { StrategySelectionMode.Backtest, StrategySelectionMode.RunPaperExperiment, StrategySelectionMode.RunPaperShadow })
                options.AddRange(await catalog.GetStrategiesAsync(mode, ct));
            definition = options.FirstOrDefault(x => x.Identity.StrategyId == identity.StrategyId &&
                x.Identity.SemanticVersion == identity.SemanticVersion &&
                x.Identity.ContentSha256.Equals(identity.ContentSha256, StringComparison.OrdinalIgnoreCase))?.Definition
                ?? throw new InvalidOperationException("The exact strategy is no longer available. Select it again.");
        }
        var quote = (await quotes.GetLatestQuotesAsync([symbol], "sip", ct, allowStreamed: false)).GetValueOrDefault(symbol);
        var profile = catalog.DefaultPaperConfig();
        var operational = await status.GetAsync("sip", [quote?.Timestamp], ct);
        // A short entry sells, so its plan is priced at the bid; a long entry buys at the ask.
        var entryQuote = definition is not null && DeskTicketPlan.IsShort(definition) ? quote?.BidPrice : quote?.AskPrice;
        var plan = await planner.PlanAsync(definition, symbol, entryQuote, quote?.MidPrice,
            request.LimitPrice, profile?.Config.Engine.IndicatorWarmupBars ?? 0,
            DeskTicketPlanService.RiskBudget(operational.Equity, profile?.Config.Portfolio.AccountRiskBudgetPct), ct);
        return new(ContractVersions.VersionOne, symbol, request.Strategy, plan.Limit, plan.Stop,
            plan.Target, plan.StopNote, plan.TargetNote, plan.RiskBudget, plan.Direction);
    }
}
