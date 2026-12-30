using TradingFlow.Domain.Earnings;
using TradingFlow.Earnings;

namespace TradingFlow.Web.Services;

/// <summary>
/// Writes results carried by a structured headline straight onto the calendar event, for example "Airbnb Q2 EPS $1.37 Beats $1.25 Estimate".
/// The provider calendar does not publish after-close actuals on the evening of the release, so without this an after-close reporter shows no
/// EPS until the provider backfills it. The shared extractor accepts only explicit actual-versus-estimate headlines, so guidance and previews
/// cannot look like a reported result.
/// </summary>
public sealed class HeadlineEarnings(IEarningsRepository earnings, ILogger<HeadlineEarnings> logger)
{
    /// <summary>Applies the headline's result when it has one and a calendar event of that time accepts it.</summary>
    public async Task ApplyAsync(string ticker, DateTimeOffset publishedAt, string headline, CancellationToken cancellationToken)
    {
        if (!EarningsNewsResultExtractor.TryExtract(headline, out var result) || !result.HasResult) return;
        var applied = await earnings.TryApplyNewsResultAsync(ticker, publishedAt, result, cancellationToken);
        if (applied)
            logger.LogInformation("Applied headline earnings result for {Ticker}: EPS={Eps} vs {EpsEstimate}, Revenue={Revenue}M. Headline={Headline}",
                ticker, result.EpsActual, result.EpsEstimate, result.RevenueActualMillions, headline);
        else
            logger.LogDebug("Parsed a headline result for {Ticker} but no calendar event accepted it. Headline={Headline}", ticker, headline);
    }
}
