using TradingFlow.Alpaca;

namespace TradingFlow.Tests;

/// <summary>Which part of a press-release page on Finviz counts as its text.</summary>
public sealed class ArticleTextFetcherTests
{
    private const string Advertisement = "<p>Our premium service offers you real-time quotes, advanced visualizations, technical studies, and much more.</p>";
    private const string Page = """<html><head><meta name="description" content="Stock screener for investors and traders, financial visualizations."></head><body><p>New Feature: Charts</p>""";
    private const string Facts = "Example Corp. (Nasdaq: EXM) today lowered its full-year outlook because of weaker demand &amp; higher costs.";

    [Fact]
    public void ThePressRelease_IsReadWithoutTheSlogan_AndWithoutItsStandardEnd()
    {
        var text = ArticleTextFetcher.ExtractPressRelease($"{Page}<p><b>{Facts}</b></p><p>About Example Corp.</p><p>Example Corp. is a leading maker of examples that raises expectations everywhere.</p>{Advertisement}</body></html>");
        Assert.Equal(Facts.Replace("&amp;", "&", StringComparison.Ordinal), text);
    }

    [Theory]
    [InlineData("About U.S. Example Holdings, Inc.")]
    [InlineData("Forward-Looking Statements")]
    [InlineData("This press release contains \"forward-looking statements\" within the meaning of the law, and actual results may differ.")]
    public void StandardTextAndLegalRemarks_EndTheRelease(string remark) =>
        Assert.DoesNotContain("could fail", ArticleTextFetcher.ExtractPressRelease($"{Page}<p>{Facts}</p><p>{remark}</p><p>The study could fail, and the company could lose its largest customer at any time.</p></body></html>"));

    [Fact]
    public void APageWithoutARelease_HasNoText() => Assert.Null(ArticleTextFetcher.ExtractPressRelease($"{Page}{Advertisement}</body></html>"));
}
