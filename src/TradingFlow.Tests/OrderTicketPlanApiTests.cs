using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Contracts.V1;
using TradingFlow.Web.Services;
namespace TradingFlow.Tests;
public sealed class OrderTicketPlanApiTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAPL,MSFT")]
    [InlineData("<script>")]
    public async Task InvalidSymbol_RejectsBeforeProviderRead(string? symbol)
    {
        var planner = new OrderTicketPlanService(null!, null!, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => planner.PlanAsync(new("1.0", symbol!, null), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => planner.GuardrailAsync(symbol, default));
    }
    [Fact]
    public async Task IncompleteIdentity_RejectsBeforeProviderRead()
    {
        var planner = new OrderTicketPlanService(null!, null!, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => planner.PlanAsync(new("1.0", "AAPL", new("id", "1.0.0", null!)), default));
    }
    [Fact]
    public async Task GuardrailAsync_ReturnsNotConfiguredWhenDisabled_AndKeepsLandmineWarningWhenQuoteReadFails()
    {
        var unconfigured = new OrderTicketPlanService(null!, null!, null!, null!);
        Assert.Equal("not_configured", (await unconfigured.GuardrailAsync(" aapl ", default)).Status);

        var fake = new FakeMarketPredictor();
        fake.Cohorts["sp500"] = new() { ["AAPL"] = new(Action: "AVOID_OVERNIGHT_BINARY", OvernightBinary: true, EarningsDate: "2026-12-10") };
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new FailingQuoteHandler()));
        var creds = new AlpacaCredentialProvider(new ConfigurationBuilder().AddInMemoryCollection([
            new KeyValuePair<string, string?>("Alpaca:KeyId", "fixture"),
            new KeyValuePair<string, string?>("Alpaca:SecretKey", "fixture")
        ]).Build(), _ => null);
        var quotes = new AlpacaQuoteService(creds, httpFactory.Object, NullLogger<AlpacaQuoteService>.Instance);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var guardrails = new MarketPredictorGuardrailService(fake.CreateClient(), cache, NullLogger<MarketPredictorGuardrailService>.Instance);
        var planner = new OrderTicketPlanService(null!, quotes, null!, null!, guardrails, NullLogger<OrderTicketPlanService>.Instance);

        var warning = await planner.GuardrailAsync("AAPL", default);
        Assert.Equal("warning", warning.Status);
        Assert.Contains(warning.Warnings, text => text.StartsWith("AVOID_OVERNIGHT_BINARY:", StringComparison.Ordinal));
    }

    private sealed class FailingQuoteHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Alpaca SIP temporarily unreachable.");
    }
}
