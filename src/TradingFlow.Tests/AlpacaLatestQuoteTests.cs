using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Tests;

public class AlpacaLatestQuoteTests
{
    [Fact]
    public void DisplayPrice_UsesBidAskMidpoint()
    {
        var quote = new AlpacaLatestQuote("RGTI", 23.20m, 23.26m, 100, 200, DateTimeOffset.UtcNow);

        Assert.Equal(23.23m, quote.MidPrice);
        Assert.Equal("23.23", quote.DisplayPrice);
        Assert.Equal("Buy 23.26", quote.BuyCaption);
        Assert.Equal("Sell 23.20", quote.SellCaption);
    }

    // The limit is 1% of the middle; one missing side is no better than two far apart, and no quote at all is just unknown.
    [Theory]
    [InlineData(99.5, 100.5, false)]
    [InlineData(99.4, 100.5, true)]
    [InlineData(134.69, 169.01, true)]
    [InlineData(169.01, 134.69, true)]
    [InlineData(100.0, null, true)]
    [InlineData(null, 100.0, true)]
    [InlineData(null, null, false)]
    public void AQuoteIsWide_WhenItsSidesAreMoreThanOnePercentApart(double? bid, double? ask, bool isWide)
    {
        var quote = new AlpacaLatestQuote("CROX", (decimal?)bid, (decimal?)ask, 1, 1, DateTimeOffset.UnixEpoch);
        var trade = new AlpacaLastTrade(141m, DateTimeOffset.UnixEpoch.AddHours(-9));
        Assert.Equal(isWide, quote.IsWide);
        Assert.Equal(isWide ? new DeskPrice(141m, trade.TradedAtUtc, true) : new DeskPrice(quote.MidPrice, quote.Timestamp), DeskPrice.Of(quote, trade));
        Assert.Equal(isWide ? null : quote.MidPrice, DeskPrice.Of(quote, null).Price);
    }

    [Fact]
    public void Format_KeepsSubDollarPricesReadable()
    {
        Assert.Equal("0.1234", AlpacaLatestQuote.Format(0.1234m));
        Assert.Equal("--", AlpacaLatestQuote.Format(null));
    }
}
