using TradingFlow.Domain.Market;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Tests;

public sealed class CanonicalMarketBarValidatorTests
{
    // Canonical metadata and exact UTC timestamps reuse the original record, including all evidence fields.
    [Fact]
    public void Normalize_CanonicalUtcBar_ReusesRecordAndMetadata()
    {
        var bar = CreateBar("AMD", "1m");

        var normalized = CanonicalMarketBarValidator.Normalize(bar);

        Assert.Same(bar, normalized);
        Assert.Same(bar.Ticker, normalized.Ticker);
        Assert.Same(bar.Timeframe, normalized.Timeframe);
    }

    // Ordinal identity must not mistake equal instants with another offset, whitespace or letter case for canonical input.
    [Theory]
    [InlineData(" amd ", " 1M ", 0)]
    [InlineData("AMD", "1m", 2)]
    [InlineData("AMD", "1m", -5)]
    [InlineData("\u00e9\u0131\U00010428", "\u00c9\u0130\U00010400", 0)]
    [InlineData(null, null, 0)]
    public void Normalize_NoncanonicalBar_MatchesInvariantNormalizationAndPreservesProvenance(
        string? ticker,
        string? timeframe,
        int offsetHours)
    {
        var bar = CreateBar(ticker!, timeframe!) with
        {
            Timestamp = CreateBar("AMD", "1m").Timestamp.ToOffset(TimeSpan.FromHours(offsetHours))
        };
        var expected = bar with
        {
            Ticker = (ticker ?? String.Empty).Trim().ToUpperInvariant(),
            Timeframe = (timeframe ?? String.Empty).Trim().ToLowerInvariant(),
            Timestamp = bar.Timestamp.ToUniversalTime()
        };

        var normalized = CanonicalMarketBarValidator.Normalize(bar);

        Assert.NotSame(bar, normalized);
        Assert.Equal(expected, normalized);
        Assert.Equal(TimeSpan.Zero, normalized.Timestamp.Offset);
        Assert.True(bar.KnownAtUtc!.Value.EqualsExact(normalized.KnownAtUtc!.Value));
        Assert.True(bar.CoverageVerifiedThroughUtc!.Value.EqualsExact(normalized.CoverageVerifiedThroughUtc!.Value));
    }

    // Canonical Unicode still uses the existing invariant conversion rules and can reuse an ordinally identical record.
    [Fact]
    public void Normalize_CanonicalUnicodeBar_ReusesRecord()
    {
        var bar = CreateBar("\u00e9\U00010428".ToUpperInvariant(), "\u00c9\U00010400".ToLowerInvariant());

        Assert.Same(bar, CanonicalMarketBarValidator.Normalize(bar));
    }

    // Preserve the public null argument failure rather than returning an empty candle.
    [Fact]
    public void Normalize_NullBar_ThrowsArgumentNullException()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => CanonicalMarketBarValidator.Normalize(null!));

        Assert.Equal("bar", exception.ParamName);
    }

    // Give every normalization test non-default evidence timestamps with offsets that must remain untouched.
    private static OhlcvBar CreateBar(string ticker, string timeframe)
    {
        var timestamp = new DateTimeOffset(2026, 11, 4, 23, 59, 0, TimeSpan.Zero);
        return new OhlcvBar(ticker, timestamp, timeframe, 10m, 12m, 9m, 11m, 123m,
            "sip", "all", timestamp.AddMinutes(1).ToOffset(TimeSpan.FromHours(2)),
            timestamp.AddDays(1).ToOffset(TimeSpan.FromHours(-5)));
    }
}
