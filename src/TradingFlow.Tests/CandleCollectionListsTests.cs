using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Data.Wishlists;
using TradingFlow.Domain.Wishlists;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.LocalServices;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Tests;

/// <summary>Which stocks the site asks the candle service to collect, and when it stops.</summary>
public sealed class CandleCollectionListsTests
{
    [Fact]
    public async Task ListsFollowTheirSource_AndABoughtStockStaysUntilItIsSold()
    {
        await using var db = new CandidateWorkflowTestDatabase();
        await db.InitializeAsync();
        var groups = new SqliteWishlistRepository(db);
        var group = await groups.SaveAsync(new Wishlist { Name = "volatile", Items = [new() { Ticker = "TSLA", Active = true }] }, default);
        var presets = new ScreenerPresetService(db, TimeProvider.System);
        var screen = "saved:" + (await presets.SaveAsync("Breakouts", ScreenerScope.Swing, "cap_mega", default)).Id;
        var finviz = new Mock<IScreenerSnapshotSource>();
        var account = new Mock<IDeskAccountReader>();
        var service = new Service();

        await UpdateAsync(["AAPL", "NVDA"], ["AAPL"], opened: true);
        Assert.Equal(["AAPL", "NVDA"], service.Lists[screen]);
        Assert.Equal(["TSLA"], service.Lists["wishlist:" + group.Id]);
        Assert.Equal(["AAPL"], service.Lists["held"]);

        // The next night's list has other stocks. AAPL was bought, so it is still collected; NVDA is not.
        await UpdateAsync(["META"], ["AAPL"]);
        Assert.Equal(["AAPL", "META", "TSLA"], service.All);

        // Neither an unreadable account nor an unreadable Finviz list changes anything.
        await UpdateAsync(null, null);
        Assert.Equal(["AAPL", "META", "TSLA"], service.All);

        // META may have been bought while the account could not be read, so the new list only adds stocks until it can.
        await UpdateAsync(["AMD"], null);
        Assert.Equal(["AAPL", "AMD", "META", "TSLA"], service.All);
        await UpdateAsync(["AMD"], ["AAPL", "META"]);
        Assert.Equal(["AMD"], service.Lists[screen]);
        Assert.Equal(["AAPL", "META"], service.Lists["held"]);

        await groups.DeleteAsync(group.Id, default);
        await UpdateAsync(["META"], []);
        Assert.Equal(["META"], service.All);
        Assert.Equal([screen, "held"], service.Lists.Keys.Order(StringComparer.Ordinal).Reverse());

        // Runs one check with these Finviz stocks and positions; null means that they cannot be read.
        async Task UpdateAsync(string[]? stocks, string[]? positions, bool opened = false)
        {
            finviz.Setup(source => source.PreviewAsync(It.IsAny<string>(), ScreenerScope.Swing, null, It.IsAny<CancellationToken>())).ReturnsAsync(stocks is null
                ? ScreenerSyncResult.Failed(ScreenerScope.Swing, "Breakouts", "f=cap_mega", "unreadable")
                : new ScreenerSyncResult(ScreenerScope.Swing, "Breakouts", "f=cap_mega", stocks, [], DateTimeOffset.UtcNow, null, null) { AllSymbols = stocks, TotalCount = stocks.Length });
            account.Setup(reader => reader.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new DeskAccount(positions is not null, "", DateTimeOffset.UtcNow,
                (positions ?? []).Select(symbol => new DeskHolding(symbol, 1, null, null, null, null)).ToArray()));
            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var collection = new StockListSender(new DeskSources(db, groups, presets, finviz.Object, cache), account.Object, service, new("candle", IsOn: true), NullLogger<StockListSender>.Instance);
            if (opened)
            {
                collection.Opened(screen);
                collection.Opened("wishlist:" + group.Id);
                collection.Opened("earnings:today");
            }

            Assert.Equal(positions is null, await collection.UpdateAsync(default) is not null);
        }
    }

    [Fact]
    public async Task WithoutTheSetting_NothingIsAskedOrSent()
    {
        var service = new Mock<IStockListClient>(MockBehavior.Strict);
        using var collection = new StockListSender(null!, Mock.Of<IDeskAccountReader>(MockBehavior.Strict), service.Object, new("candle", IsOn: false), NullLogger<StockListSender>.Instance);
        collection.Opened("all");
        await collection.StartAsync(default);
        await collection.ExecuteTask!;
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ARefusedList_DoesNotStopTheOthers()
    {
        await using var db = new CandidateWorkflowTestDatabase();
        await db.InitializeAsync();
        var groups = new SqliteWishlistRepository(db);
        var big = await groups.SaveAsync(new Wishlist { Name = "big", Items = [new() { Ticker = "TSLA", Active = true }] }, default);
        var small = await groups.SaveAsync(new Wishlist { Name = "small", Items = [new() { Ticker = "AMD", Active = true }] }, default);
        var account = new Mock<IDeskAccountReader>();
        account.Setup(reader => reader.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new DeskAccount(true, "", DateTimeOffset.UtcNow, []));
        var service = new Service { Refuses = "wishlist:" + big.Id };
        service.Lists["wishlist:" + Guid.NewGuid()] = ["GONE"];
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var collection = new StockListSender(new DeskSources(db, groups, new ScreenerPresetService(db, TimeProvider.System), Mock.Of<IScreenerSnapshotSource>(), cache),
            account.Object, service, new("candle", IsOn: true), NullLogger<StockListSender>.Instance);
        collection.Opened("wishlist:" + big.Id);
        collection.Opened("wishlist:" + small.Id);
        Assert.Contains("too many", await collection.UpdateAsync(default));
        Assert.Equal(["AMD"], service.All);
    }

    /// <summary>Keeps the lists as the candle service does.</summary>
    private sealed class Service : IStockListClient
    {
        public Dictionary<string, string[]> Lists { get; } = [];

        public string? Refuses { get; init; }

        public IEnumerable<string> All => Lists.Values.SelectMany(list => list).Distinct().Order(StringComparer.Ordinal);

        public Task<IReadOnlyDictionary<string, string[]>> ReadListsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>(Lists));

        public Task SaveListAsync(string name, IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
        {
            if (name == Refuses) throw new HttpRequestException("too many stocks", null, System.Net.HttpStatusCode.Conflict);
            Lists[name] = [.. symbols];
            return Task.CompletedTask;
        }

        public Task RemoveListAsync(string name, CancellationToken cancellationToken)
        {
            Lists.Remove(name);
            return Task.CompletedTask;
        }
    }
}
