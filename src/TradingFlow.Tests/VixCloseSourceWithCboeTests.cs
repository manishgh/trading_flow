using System.Net;
using TradingFlow.Data.Reference;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Regime;

namespace TradingFlow.Tests;

/// <summary>The VIX closes of FRED completed by Cboe's file: which source counts, and what happens when one of them is late, wrong or not reachable.</summary>
public sealed class VixCloseSourceWithCboeTests
{
    private const string CboeFile = "DATE,OPEN,HIGH,LOW,CLOSE\r\n12/24/2026,14.9,15.1,14.7,14.820000\r\n12/28/2026,15.1,16.0,15.0,15.430000\r\n12/29/2026,15.5,16.0,15.4,15.554000\r\n";
    // Tuesday's market was open on 29 December; on Wednesday at 05:00 in New York its close is needed.
    private static readonly DateTimeOffset Morning = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A day FRED does not have yet comes from Cboe, rounded to cents; FRED's own days stay as they are.</summary>
    [Fact]
    public async Task ALateDay_ComesFromCboe()
    {
        using var test = new Setup(Morning, () => Closes((new(2026, 12, 24), 14.82m), (new(2026, 12, 28), 15.43m)));

        var closes = await test.Source.LoadLatestAsync(default);

        Assert.True(closes.TryGetClose(new(2026, 12, 29), out var late) && late == 15.55m);
        Assert.Equal(3, closes.Count);
        await test.Source.LoadLatestAsync(default);
        Assert.Equal(1, test.Requests);
    }

    /// <summary>Cboe is not asked while FRED has the last finished weekday, also over a weekend.</summary>
    [Theory]
    [InlineData("2026-12-30T10:00:00Z", "2026-12-29")]
    [InlineData("2026-12-28T10:00:00Z", "2026-12-25")]
    [InlineData("2026-12-30T03:00:00Z", "2026-12-28")]
    public async Task FredAlone_IsEnough_WhenItHasTheLastDay(string now, string last)
    {
        using var test = new Setup(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), () => Closes((DateOnly.Parse(last, System.Globalization.CultureInfo.InvariantCulture), 15m)));

        await test.Source.LoadLatestAsync(default);

        Assert.Equal(0, test.Requests);
    }

    /// <summary>The row of a day that is still running is not a close.</summary>
    [Fact]
    public async Task TodaysRow_IsNotUsed()
    {
        using var test = new Setup(new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero), () => Closes((new(2026, 12, 24), 14.82m)));

        Assert.Equal(new DateOnly(2026, 12, 28), (await test.Source.LoadLatestAsync(default)).LastDate);
    }

    /// <summary>When Cboe's file does not agree with FRED about FRED's last day, none of it is used.</summary>
    [Fact]
    public async Task ADifferentValue_KeepsCboeOut()
    {
        using var test = new Setup(Morning, () => Closes((new(2026, 12, 28), 18m)));

        Assert.Equal(new DateOnly(2026, 12, 28), (await test.Source.LoadLatestAsync(default)).LastDate);
    }

    /// <summary>Cboe replaces FRED when FRED cannot be read, with only the days that were asked for; when both fail, FRED's error reaches the caller.</summary>
    [Fact]
    public async Task FredNotReadable_UsesCboe_AndBothNotReadable_Throws()
    {
        using var test = new Setup(Morning, () => throw new HttpRequestException("FRED is down."));
        var closes = await test.Source.LoadSinceAsync(new(2026, 12, 28), default);
        Assert.Equal((2, new DateOnly(2026, 12, 29)), (closes.Count, closes.LastDate!.Value));

        using var both = new Setup(Morning, () => throw new HttpRequestException("FRED is down."), HttpStatusCode.Forbidden);
        Assert.Equal("FRED is down.", (await Assert.ThrowsAsync<InvalidOperationException>(() => both.Source.LoadLatestAsync(default))).InnerException!.Message);
    }

    /// <summary>A FRED that never answers is given up after its time limit and not waited for again for each stock; the caller's own cancellation goes through.</summary>
    [Fact]
    public async Task FredHangs_CboeAnswers_AndFredIsNotWaitedForAgain()
    {
        using var test = new Setup(Morning, () => Closes((new(2026, 12, 28), 15.43m)), fredHangs: true);

        Assert.Equal(new DateOnly(2026, 12, 29), (await test.Source.LoadLatestAsync(default)).LastDate);
        await test.Source.LoadLatestAsync(default);
        Assert.Equal(1, test.FredReads);
        test.Clock.Now += VixCloseSourceWithCboe.AskAgainAfter;
        await test.Source.LoadLatestAsync(default);
        Assert.Equal(2, test.FredReads);

        using var stopped = new CancellationTokenSource();
        test.Clock.Now += VixCloseSourceWithCboe.AskAgainAfter;
        var waiting = test.Source.LoadLatestAsync(stopped.Token);
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    /// <summary>A holiday that only FRED lists does not keep Cboe's next close out.</summary>
    [Fact]
    public async Task AHolidayOnlyFredHas_DoesNotKeepCboeOut()
    {
        using var test = new Setup(Morning, () => Closes((new(2026, 12, 24), 14.82m), (new(2026, 12, 25), 14.9m)));

        Assert.Equal(new DateOnly(2026, 12, 29), (await test.Source.LoadLatestAsync(default)).LastDate);
    }

    /// <summary>A failed request to Cboe leaves FRED's closes, is not repeated for each stock, and is tried again after five minutes.</summary>
    [Fact]
    public async Task CboeNotReadable_KeepsFred_AndIsAskedAgainLater()
    {
        using var test = new Setup(Morning, () => Closes((new(2026, 12, 28), 15.43m)), HttpStatusCode.Forbidden);

        Assert.Equal(1, (await test.Source.LoadLatestAsync(default)).Count);
        await test.Source.LoadLatestAsync(default);
        Assert.Equal(1, test.Requests);
        test.Clock.Now += VixCloseSourceWithCboe.AskAgainAfter;
        await test.Source.LoadLatestAsync(default);
        Assert.Equal(2, test.Requests);
    }

    /// <summary>A file that is not Cboe's or has a damaged row is refused as a whole.</summary>
    [Theory]
    [InlineData("<html>redirect</html>")]
    [InlineData("DATE,OPEN,HIGH,LOW,CLOSE\n12/28/2026,1,1,1\n")]
    [InlineData("DATE,OPEN,HIGH,LOW,CLOSE\n12/28/2026,1,1,1,0\n")]
    [InlineData("DATE,OPEN,HIGH,LOW,CLOSE\n12/28/2026,1,1,1,15\n12/28/2026,1,1,1,15\n")]
    public void ADamagedFile_IsRefused(string text) => Assert.Throws<InvalidDataException>(() => VixCloseSeries.ParseCboeCsv(text));

    // Builds a series from days and closes.
    private static VixCloseSeries Closes(params (DateOnly Day, decimal Close)[] days) => VixCloseSeries.From(days.Select(day => KeyValuePair.Create(day.Day, day.Close)));

    // The source with a FRED reader and a Cboe answer that the test decides.
    private sealed class Setup : HttpMessageHandler, IVixCloseSource
    {
        private readonly Func<VixCloseSeries> fred;
        private readonly HttpStatusCode status;
        private readonly bool fredHangs;

        // Connects both made-up sources to the real class.
        public Setup(DateTimeOffset now, Func<VixCloseSeries> fred, HttpStatusCode status = HttpStatusCode.OK, bool fredHangs = false)
        {
            (this.fred, this.status, this.fredHangs, Clock) = (fred, status, fredHangs, new ManualClock { Now = now });
            Source = new(this, () => new HttpClient(this, disposeHandler: false), Clock, fredLimit: TimeSpan.FromMilliseconds(200));
        }

        public ManualClock Clock { get; }
        public VixCloseSourceWithCboe Source { get; }
        public int Requests { get; private set; }
        public int FredReads { get; private set; }

        // FRED's answer, or none until the reader gives up.
        public async Task<VixCloseSeries> LoadLatestAsync(CancellationToken cancellationToken)
        {
            FredReads++;
            if (fredHangs) await Task.Delay(Timeout.Infinite, cancellationToken);
            return fred();
        }

        // Cboe's answer.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(VixCloseSourceWithCboe.CboeUrl, request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(CboeFile) });
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
