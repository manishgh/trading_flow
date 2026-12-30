using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.Signals;
using TradingFlow.Domain.Signals;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.Desk;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Tests;

/// <summary>Messages to the phone and since when a position is open. No test reaches a real service.</summary>
public sealed class PhoneMessageTests : IDisposable
{
    // Wednesday 23 December 2026, 10:00 in New York.
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
    private readonly string folder = Directory.CreateTempSubdirectory("phone-tests-").FullName;
    private readonly SqliteStrategySignalStore store;
    private readonly List<(HttpMethod Method, string Address, string Body)> sent = [];
    private readonly Mock<TimeProvider> clock = new();
    private HttpStatusCode answer = HttpStatusCode.OK;
    private DateTimeOffset now = Now;
    private bool hasStocks = true;

    public PhoneMessageTests()
    {
        store = new(Path.Combine(folder, "record.db"));
        clock.Setup(time => time.GetUtcNow()).Returns(() => now);
    }

    public void Dispose()
    {
        store.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task AMessage_NamesNoStock_AndAWaitingOneCanBeMovedAndTakenBack()
    {
        var phone = Phone("secret-topic");
        await phone.SendAlertsAsync(1, default);
        await phone.SendAlertsAsync(3, default);
        await phone.WarnUnlessRepeatedAsync(TimeSpan.FromMinutes(15), default);
        await phone.CancelWarningAsync(default);
        Assert.Equal(["1 serious alert, open the desk.", "3 serious alerts, open the desk."], sent.Take(2).Select(message => Read(message.Body, "message")));
        Assert.Equal(("secret-topic", "not-watched", "15m"), (Read(sent[2].Body, "topic"), Read(sent[2].Body, "sequence_id"), Read(sent[2].Body, "delay")));
        Assert.Equal((HttpMethod.Delete, "https://phone.test/secret-topic/not-watched"), (sent[3].Method, sent[3].Address));
    }

    [Fact]
    public async Task ARefusedMessage_IsAnErrorWithoutTheTopic()
    {
        answer = HttpStatusCode.TooManyRequests;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Phone("secret-topic").SendAlertsAsync(1, default));
        Assert.Contains("429", error.Message);
        Assert.DoesNotContain("secret-topic", error.ToString());
    }

    [Fact]
    public async Task GivenBackGains_AreSentOnce_AndTheWarningMovesOnWhileStocksAreHeld()
    {
        await SaveTurnAsync("SF|long|giveback|102.00", Now.AddMinutes(-5));
        // News that is too old for the phone; the desk shows it.
        await SaveTurnAsync("KBH|long|news|50.00", Now.AddDays(-6));
        using var worker = Worker("topic");
        await worker.CheckOnceAsync(default);
        Assert.Equal(["1 serious alert, open the desk.", "Your stocks are not watched: the site, the computer or one of its services stopped."], sent.Select(message => Read(message.Body, "message")));
        sent.Clear();
        now = Now.AddMinutes(4);
        await worker.CheckOnceAsync(default);
        Assert.Empty(sent);
        now = Now.AddMinutes(5);
        await worker.CheckOnceAsync(default);
        Assert.Equal("not-watched", Read(Assert.Single(sent).Body, "sequence_id"));
        // After the close it waits once for a quarter of an hour after the next opening, 17 hours and 30 minutes later.
        now = Now.AddHours(6);
        await worker.CheckOnceAsync(default);
        await worker.CheckOnceAsync(default);
        Assert.Equal(2, sent.Count);
        Assert.Equal("1065m", Read(sent[1].Body, "delay"));
        // Nothing is held any more.
        hasStocks = false;
        await worker.CheckOnceAsync(default);
        await worker.CheckOnceAsync(default);
        Assert.Equal(HttpMethod.Delete, sent[^1].Method);
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    public async Task ARefusedAlert_IsTriedAgain_AndWithoutATopicNothingIsSent()
    {
        await SaveTurnAsync("SF|long|giveback|102.00", Now);
        using var worker = Worker("topic");
        answer = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<HttpRequestException>(() => worker.CheckOnceAsync(default));
        answer = HttpStatusCode.OK;
        sent.Clear();
        await worker.CheckOnceAsync(default);
        Assert.Contains("1 serious alert", sent[0].Body);
        sent.Clear();
        using var off = Worker(" ");
        await off.CheckOnceAsync(default);
        Assert.Empty(sent);
    }

    [Fact]
    public void ThePositionStart_IsTheExecutionThatOpenedIt()
    {
        PositionStartReader.Search search = new([Holding("AAA", 15), Holding("BBB", -4), Holding("CCC", 1)]);
        Assert.Equal("5", search.Add(Fills(("1", "AAA", "sell", 5, 9), ("2", "ZZZ", "buy", 1, 8), ("3", "AAA", "buy", 10, 7), ("4", "BBB", "sell_short", 6, 6), ("5", "AAA", "buy", 10, 5))));
        Assert.Equal((Now.AddDays(5), Now.AddDays(6), null), (search.StartOf("AAA"), search.StartOf("BBB"), search.StartOf("CCC")));
        Assert.False(search.IsDone);
        // An older purchase of a finished position does not count any more.
        search.Add(Fills(("6", "AAA", "buy", 3, 2), ("7", "CCC", "buy", 1, 1)));
        Assert.Equal((Now.AddDays(5), Now.AddDays(1)), (search.StartOf("AAA"), search.StartOf("CCC")));
        Assert.True(search.IsDone);
    }

    [Fact]
    public async Task AStockSoldAndBoughtAgain_GetsItsNewStart()
    {
        var day = 1;
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new FillsHandler(() => Fills(($"{day}", "AAA", "buy", 5, day)).GetRawText())));
        using var starts = new PositionStartReader(new(new ConfigurationBuilder().Build(), _ => "fixture"), clients.Object, new FileSystemRawArchiveWriter(new RawArchiveOptions(folder)), TimeProvider.System, NullLogger<PositionStartReader>.Instance);
        Assert.Equal(Now.AddDays(1), (await starts.ReadAsync([Holding("AAA", 5)], default))["AAA"]);
        day = 2;
        // While it is held nothing is read again.
        Assert.Equal(Now.AddDays(1), (await starts.ReadAsync([Holding("AAA", 5)], default))["AAA"]);
        Assert.Empty(await starts.ReadAsync([], default));
        Assert.Equal(Now.AddDays(2), (await starts.ReadAsync([Holding("AAA", 5)], default))["AAA"]);
    }

    /// <summary>Answers every request with executions.</summary>
    private sealed class FillsHandler(Func<string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body()), RequestMessage = request });
    }

    private static DeskHolding Holding(string symbol, decimal quantity) => new(symbol, quantity, 100m, null, null, null);

    // Executions in the form of Alpaca's answer.
    private static JsonElement Fills(params (string Id, string Symbol, string Side, int Quantity, int Day)[] fills) => JsonSerializer.SerializeToElement(fills.Select(fill =>
        new { id = fill.Id, symbol = fill.Symbol, side = fill.Side, qty = fill.Quantity.ToString(), transaction_time = Now.AddDays(fill.Day) }));

    private static string? Read(string body, string name) => JsonDocument.Parse(body).RootElement.GetProperty(name).GetString();

    private Task SaveTurnAsync(string id, DateTimeOffset seen) => id.Split('|') is var parts
        ? store.SaveTurnsAsync([new HeldTurn(id, parts[0], true, parts[2], parts[3], Decimal.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture), seen, "text")], [], Now, default) : Task.CompletedTask;

    private PhoneMessages Phone(string topic)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Handler(this)));
        return new(clients.Object, new(topic, "https://phone.test/"));
    }

    // A worker whose watch reports every saved sign as serious, on a trading day from 9:30 to 16:00.
    private HeldStockWorker Worker(string topic)
    {
        var watch = new Mock<IHeldStockWatch>();
        watch.Setup(source => source.ReadAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) => new HeldStockAlerts(
            (await store.ReadOpenTurnsAsync(token)).Select(turn => new HeldStockAlert(turn.Id, turn.Symbol, true, "Gains given back", turn.Text, "", turn.SeenAtUtc, turn.Rule != "news")).ToArray(), null, true, hasStocks));
        var calendar = new Mock<IPreparationCalendar>();
        calendar.Setup(source => source.LoadAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PreparationCalendar(Now, "test", [new(new(2026, 12, 23), true, Now.AddMinutes(-30), Now.AddHours(6)), new(new(2026, 12, 24), true, Now.AddHours(23.5), Now.AddHours(27))]));
        return new(watch.Object, Phone(topic), store, calendar.Object, clock.Object, NullLogger<HeldStockWorker>.Instance);
    }

    private sealed class Handler(PhoneMessageTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test.sent.Add((request.Method, request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new(test.answer);
        }
    }
}
