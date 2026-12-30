using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.Wishlists;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.ScreenCaptures;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Tests;

public sealed class NightlyPriceLoaderTests
{
    private static readonly DateOnly Session = new(2026, 12, 22);

    // Every stock group, every saved Finviz list and the fixed stocks of the desk's short list are loaded once, a screen without a list is skipped, and nothing is
    // requested between the close and the nightly read.
    [Theory]
    [InlineData(21, 10, false)]
    [InlineData(21, 31, true)]
    [InlineData(15, 0, true)]
    public async Task LoadsEveryListedStockExceptWhileTonightsListIsPending(int hourUtc, int minute, bool loads)
    {
        await using var db = new CandidateWorkflowTestDatabase();
        await db.InitializeAsync();
        var groups = new SqliteWishlistRepository(db);
        await groups.SaveAsync(new Wishlist { Name = "Core", Items = [new() { Ticker = "AAPL", Active = true }, new() { Ticker = "OLD", Active = false }] }, default);
        var presets = new ScreenerPresetService(db, TimeProvider.System);
        await presets.SaveAsync("Saved", ScreenerScope.Swing, "cap_mega", default);
        await presets.SaveAsync("New", ScreenerScope.Swing, "cap_large", default);
        var screens = new Mock<IScreenerSnapshotSource>(MockBehavior.Strict);
        screens.Setup(x => x.PreviewAsync("cap_mega", ScreenerScope.Swing, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScreenerSyncResult(ScreenerScope.Swing, "Saved", "f=cap_mega", ["AAPL", "NVDA"], [], DateTimeOffset.UtcNow, null, null)
                { AllSymbols = ["AAPL", "NVDA"], TotalCount = 2 });
        screens.Setup(x => x.PreviewAsync("cap_large", ScreenerScope.Swing, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ScreenerSyncResult.Failed(ScreenerScope.Swing, "New", "f=cap_large", "not saved yet"));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var requested = new List<string>();
        var daily = new Mock<IDailyObservationService>(MockBehavior.Strict);
        daily.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string symbol, CancellationToken _) => requested.Add(symbol)).ReturnsAsync(new DailyObservationResult("loading", ""));
        daily.Setup(x => x.Summarize(It.IsAny<IReadOnlyCollection<string>>()))
            .Returns((IReadOnlyCollection<string> all) => new DailyPriceReadiness(0, all.Count, []));
        var clock = new FixedClock(new DateTimeOffset(Session, new TimeOnly(hourUtc, minute), TimeSpan.Zero));
        using var loader = new NightlyPriceLoader(new DeskSources(db, groups, presets, screens.Object, cache, shortList: new([new DeskGroup { Key = "fixed", Name = "Fixed", Description = "Fixed stocks", Symbols = ["QQQ"] }])), daily.Object,
            new DailyObservationOptions(), Calendar(), clock, NullLogger<NightlyPriceLoader>.Instance);

        await loader.RunOnceAsync(default);

        Assert.Equal(loads ? ["AAPL", "NVDA", "QQQ"] : [], requested.Order());
    }

    // One regular New York session, 9:30 to 16:00.
    private static IPreparationCalendar Calendar()
    {
        var calendar = new Mock<IPreparationCalendar>();
        calendar.Setup(x => x.LoadAsync(Session, Session, It.IsAny<CancellationToken>())).ReturnsAsync(new PreparationCalendar(DateTimeOffset.UnixEpoch, "fixture",
            [new PreparationSession(Session, true, PreparationCalendarAdapter.Utc(Session, new TimeOnly(9, 30)), PreparationCalendarAdapter.Utc(Session, new TimeOnly(16, 0)))]));
        return calendar.Object;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        // The loader reads this instant only.
        public override DateTimeOffset GetUtcNow() => now;
    }
}
