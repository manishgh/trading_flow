using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.News;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.LocalServices;
using TradingFlow.Web.Services.Signals;

namespace TradingFlow.Tests;

/// <summary>The catalyst beside a signal: the last earnings and the newest good news, in words, and honest about what could not be read.</summary>
public sealed class CatalystTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 4, 15, 0, 0, TimeSpan.Zero);
    private readonly string pipe = $"catalyst-tests-{Guid.NewGuid():N}";

    [Fact]
    public async Task TheLastResult_AndTheNewestNewsOfEachKind_AreNamed()
    {
        GoodNewsStory Story(GoodNewsKind kind, string headline, int daysAgo, string? link = null) => new("BRK.B", kind, kind.IsSerious(), headline, "Newswire", Now.AddDays(-daysAgo), Now, new(2027, 1, 4), link);
        await using var service = await StartAsync(new([Story(GoodNewsKind.Upgrade, "Broker upgrades it", 3), Story(GoodNewsKind.Upgrade, "Other broker upgrades it", 9), Story(GoodNewsKind.GuidanceRaise, "It raises its outlook", 20, "https://example.com/a?b=1"),
            Story(GoodNewsKind.ContractWon, "It wins a contract", 40, "javascript:alert(1)"), Story(GoodNewsKind.ShareBuyback, "It buys shares", 50)], [GoodNewsKind.Upgrade], null));
        var asked = new List<string>();
        var view = await ReadAsync([Report(-60, 1m, 1.16m), Report(-20, 2m, 2.5m), Report(5, 3m, 9m)], asked: asked);

        Assert.Equal(["BRK.B", "BRK-B"], asked);
        // A report that is still to come is not the last result.
        Assert.Equal(("EPS beat · 20 d", "earnings per share 2.50, expected 2.00 (+25%); sales -3.1% against the estimate; price +8.2% in one day"), (view.Lines[0].Title, view.Lines[0].Text));
        Assert.Equal(["Analyst upgrade · 3 d", "Outlook raised · 20 d", "Large contract won · 40 d"], view.Lines.Skip(1).Select(line => line.Title));
        Assert.Equal([null, "https://example.com/a?b=1", null], view.Lines.Skip(1).Select(line => line.Link));
        // Only a kind whose rules were not checked by hand carries the warning.
        Assert.Contains("not checked by hand", view.Lines[1].Detail);
        Assert.Equal("Newswire", view.Lines[2].Detail);
        Assert.Equal(600, view.RefreshSeconds);
    }

    [Fact]
    public async Task AReportWithoutASavedResult_IsNotHiddenBehindTheOneBefore()
    {
        var newest = Report(-1, 3m, null);
        var line = (await ReadAsync([Report(-90, 2m, 2.5m), newest])).Lines[0];
        Assert.Equal("Newest earnings result not saved yet · 24 h", line.Title);
        Assert.StartsWith("the one before: EPS beat · 90 d, earnings per share 2.50", line.Text);
        // A date that was only estimated says nothing.
        newest.IsScheduleEstimate = true;
        Assert.Equal("EPS beat · 90 d", (await ReadAsync([Report(-90, 2m, 2.5m), newest])).Lines[0].Title);
        // The reported figure is compared with the estimate for it, never with the one without special items.
        (newest.ReportedEpsEstimate, newest.ReportedEpsActual, newest.ReportedEpsSurprisePercent) = (3.5m, 3.2m, -8.571m);
        line = (await ReadAsync([newest])).Lines[0];
        Assert.Equal(("EPS miss · 24 h", "earnings per share with special items 3.20, expected 3.50 (-8.6%)"), (line.Title, line.Text.Split(';')[0]));
    }

    [Fact]
    public async Task NothingFound_AndNotRead_AreDifferentAnswers()
    {
        await using (await StartAsync(new([], Enum.GetValues<GoodNewsKind>(), null)))
            Assert.Equal(["No earnings result", "No good news found"], (await ReadAsync([])).Lines.Select(line => line.Title));

        // The service is stopped now, and the earnings cannot be read either.
        var silent = await ReadAsync(null);
        Assert.Equal(["Earnings not checked", "News check incomplete"], silent.Lines.Select(line => line.Title));
        Assert.Contains("does not answer", silent.Lines[1].Detail);
        // An incomplete answer is asked for again after a minute, whichever part is missing.
        Assert.Equal(60, silent.RefreshSeconds);
        Assert.Equal(60, (await ReadAsync([])).RefreshSeconds);
        Assert.Contains("switched off", (await ReadAsync([], isOn: false)).Lines[1].Detail);
    }

    [Fact]
    public void OnlyMinerviniAndOneil_ShowTheCatalyst()
    {
        var groups = DeskGroupList.Load(Path.Combine(TestRepository.FindRoot(), DeskGroupList.RelativePath)).Groups;
        Assert.Equal(["minervini", "oneil"], groups.Where(group => group.ShowsCatalyst).Select(group => group.Key));
    }

    // Asks for one stock; null reports stand for a database that fails.
    private async Task<CatalystView> ReadAsync(EarningsCalendarEvent[]? reports, bool isOn = true, List<string>? asked = null)
    {
        var earnings = new Mock<IEarningsRepository>();
        var read = earnings.Setup(store => store.GetCalendarAsync(new(2026, 9, 26), new(2027, 1, 4), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()));
        if (reports is null) read.ThrowsAsync(new InvalidOperationException("locked"));
        else read.Callback((DateOnly _, DateOnly _, IReadOnlyCollection<string>? tickers, CancellationToken _) => asked?.AddRange(tickers!)).ReturnsAsync(reports);
        var clock = new FixedClock();
        using var news = new BadNewsReader(pipe, pipe, isOn, clock, NullLogger<BadNewsReader>.Instance);
        return await new CatalystReader(earnings.Object, news, clock, NullLogger<CatalystReader>.Instance).ReadAsync("BRK.B", default);
    }

    private static EarningsCalendarEvent Report(int inDays, decimal expected, decimal? actual) => new()
    {
        Ticker = "BRK-B", Provider = "finviz", ScheduledAtUtc = Now.AddDays(inDays), ReportDateExchange = DateOnly.FromDateTime(Now.AddDays(inDays).Date), EpsEstimate = expected, EpsActual = actual,
        EpsSurprisePercent = actual is { } value ? (value / expected - 1m) * 100m : null, RevenueSurprisePercent = -3.14m, OneDayPriceReactionPercent = 8.2m
    };

    // A news service that gives one answer, and only when it is asked for every kind.
    private async Task<WebApplication> StartAsync(GoodNewsAnswer answer)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenNamedPipe(pipe));
        var app = builder.Build();
        app.MapGet("/v1/good-news", (string symbols, bool everyKind) => everyKind && symbols == "BRK.B" ? Results.Json(answer) : Results.BadRequest());
        await app.StartAsync();
        return app;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
