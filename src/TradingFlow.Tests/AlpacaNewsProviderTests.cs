using System.Net;
using System.Text;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Tests;

public sealed class AlpacaNewsProviderTests : IDisposable
{
    private readonly string archiveRoot = Path.Combine(
        Path.GetTempPath(),
        "trading-flow-alpaca-news-archive-tests",
        Guid.NewGuid().ToString("N"));

    private IRawArchiveWriter CreateArchiveWriter() =>
        new FileSystemRawArchiveWriter(new RawArchiveOptions(archiveRoot));

    /// <summary>A successful empty query is different from a failed or malformed query; neither yields fabricated news.</summary>
    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"news\":[]}", true)]
    [InlineData(HttpStatusCode.Unauthorized, "{}", false)]
    [InlineData(HttpStatusCode.OK, "{}", false)]
    public async Task CurrentEvidence_DistinguishesCompleteEmptyFromUncollectedNews(HttpStatusCode status, string payload, bool complete)
    {
        using var http = new HttpClient(new QueueHttpMessageHandler(new HttpResponseMessage(status) { Content = JsonContent(payload) }));
        var provider = new AlpacaNewsProvider(http,
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "fixture", SecretKey = "fixture" },
            CreateArchiveWriter());
        var end = DateTimeOffset.UtcNow;
        var result = await provider.GetCatalystEvidenceAsync("AAPL", end.AddHours(-4), end, CancellationToken.None);
        Assert.Equal(complete, result.Complete);
        Assert.Empty(result.Events);
        Assert.Equal(end, result.WindowEndUtc);
        Assert.Equal(complete ? 1 : 0, result.PagesRead);
        if (status == HttpStatusCode.Unauthorized) Assert.Contains("401", result.Detail);
    }

    /// <summary>A skipped or repaired provider row cannot establish a completely assessed news window.</summary>
    [Theory]
    [InlineData("missing-id")]
    [InlineData("blank-id")]
    [InlineData("missing-publication")]
    [InlineData("invalid-publication")]
    [InlineData("publication-without-offset")]
    [InlineData("missing-headline")]
    [InlineData("invalid-revision")]
    public async Task MalformedNewsRow_IsExplicitlyIncompleteAndNeverGetsSyntheticIdentityOrTime(string defect)
    {
        var article = new Dictionary<string, object?> { ["id"] = "fixture-invalid-" + defect,
            ["headline"] = "Fixture provider headline", ["created_at"] = "2026-06-09T14:00:00Z" };
        switch (defect)
        {
            case "missing-id": article.Remove("id"); break;
            case "blank-id": article["id"] = " "; break;
            case "missing-publication": article.Remove("created_at"); break;
            case "invalid-publication": article["created_at"] = "not-a-timestamp"; break;
            case "publication-without-offset": article["created_at"] = "2026-06-09T14:00:00"; break;
            case "missing-headline": article.Remove("headline"); break;
            case "invalid-revision": article["updated_at"] = "not-a-timestamp"; break;
        }
        var payload = JsonSerializer.Serialize(new { news = new[] { article } });
        using var http = new HttpClient(new QueueHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) }));
        var provider = new AlpacaNewsProvider(http,
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "fixture", SecretKey = "fixture" },
            CreateArchiveWriter());
        var end = DateTimeOffset.UtcNow;
        var result = await provider.GetCatalystEvidenceAsync("AAPL", end.AddHours(-4), end, default);
        Assert.False(result.Complete);
        Assert.Contains("malformed", result.Detail);
        Assert.Empty(result.Events);
        // Existing event-list callers receive a soft empty list, not a fatal parsing failure or a fabricated article.
        Assert.Empty(await provider.GetCatalystsAsync("AAPL", end.AddHours(-4), end, default));
    }

    [Fact]
    public async Task GetCatalystsAsync_FollowsPaginationAndMapsArticleMetadata()
    {
        var handler = new QueueHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent("""
                {
                  "news": [
                    {
                      "id": 101,
                      "headline": "MU raises guidance on strong AI memory demand",
                      "summary": "Management cited stronger datacenter orders.",
                      "source": "benzinga",
                      "url": "https://example.test/mu",
                      "created_at": "2026-06-09T13:30:00Z",
                      "updated_at": "2026-06-09T13:35:00Z",
                      "symbols": ["MU"]
                    }
                  ],
                  "next_page_token": "page-2"
                }
                """)
            },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent("""
                {
                  "news": [
                    {
                      "id": "article-2",
                      "headline": "MU pulls back after early spike",
                      "created_at": "2026-06-09T14:30:00Z",
                      "symbols": ["MU", "NVDA"]
                    }
                  ]
                }
                """)
            });

        var analyzer = new DeterministicSentimentAnalyzer();
        var provider = new AlpacaNewsProvider(
            new HttpClient(handler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(),
            sentimentAnalyzer: analyzer);

        var beforeFetch = DateTimeOffset.UtcNow;
        var catalysts = await provider.GetCatalystsAsync(
            "MU",
            DateTimeOffset.Parse("2026-06-09T13:00:00Z"),
            DateTimeOffset.Parse("2026-06-09T15:00:00Z"),
            CancellationToken.None);
        var afterFetch = DateTimeOffset.UtcNow;

        Assert.Equal(2, catalysts.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("page_token=page-2", handler.Requests[1].RequestUri!.Query);
        Assert.Equal("101", catalysts[0].ExternalId);
        Assert.Equal("benzinga", catalysts[0].Source);
        Assert.Equal("https://example.test/mu", catalysts[0].Url);
        Assert.Equal("Management cited stronger datacenter orders.", catalysts[0].Summary);
        Assert.NotNull(catalysts[0].ReceivedAt);
        Assert.InRange(catalysts[0].ReceivedAt!.Value, beforeFetch.AddSeconds(-1), afterFetch.AddSeconds(1));
        Assert.NotNull(catalysts[0].DecisionAvailableAt);
        Assert.True(catalysts[0].DecisionAvailableAt >= catalysts[0].ReceivedAt);
        Assert.Equal(CatalystAvailabilityEvidence.ObservedReceiptTime, catalysts[0].AvailabilityEvidence);
        Assert.Equal(
            CatalystAvailabilityEvidence.NewsAndAssessmentObservedTime,
            catalysts[0].DecisionAvailabilityEvidence);
        Assert.Equal("test", catalysts[0].ClassificationVersion);
        Assert.Equal(2, analyzer.CallCount);
    }

    /// <summary>The whole article is asked for, and the scorer gets all of its text without HTML, as far as FinBERT accepts it.</summary>
    [Fact]
    public async Task TheArticleText_IsRequested_AndScoredWithoutHtml()
    {
        var (content, query) = await ScoredContentAsync("full-text", "<p>It cut its forecast.</p><ul><li>Weak orders &amp; costs</li></ul>" + String.Concat(Enumerable.Repeat("<p>More.</p>", 9)) + "<p>The chief leaves.</p>");
        Assert.Contains("include_content=true", query);
        Assert.Equal("It cut its forecast. Weak orders & costs" + String.Concat(Enumerable.Repeat(" More.", 9)) + " The chief leaves.", content);
        Assert.Equal(NewsSentimentAnalyzer.MaximumTextLength - 4 - "ACME reports".Length, (await ScoredContentAsync("long-text", new string('x', 20_000))).Content!.Length);
        Assert.Null((await ScoredContentAsync("no-text", "")).Content);
        Assert.Null((await ScoredContentAsync("null-text", null)).Content);
        Assert.Null((await ScoredContentAsync("only-tags", "<p> </p>")).Content);
    }

    // Lets the provider read one article and returns the text its scorer received, with the request's query.
    private async Task<(string? Content, string Query)> ScoredContentAsync(string id, string? content)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new { news = new[] { new { id, headline = "ACME reports", content, created_at = "2026-06-09T13:30:00Z", symbols = new[] { "ACME" } } } });
        var handler = new QueueHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) });
        var analyzer = new DeterministicSentimentAnalyzer();
        var provider = new AlpacaNewsProvider(new HttpClient(handler), AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(), sentimentAnalyzer: analyzer);
        Assert.Single(await provider.GetCatalystsAsync("ACME", DateTimeOffset.Parse("2026-06-09T13:00:00Z"), DateTimeOffset.Parse("2026-06-09T15:00:00Z"), CancellationToken.None));
        return (analyzer.LastArticle!.Content, Assert.Single(handler.Requests).RequestUri!.Query);
    }

    [Fact]
    public async Task GetCatalystsAsync_UsesCachedSentimentForRepeatedArticle()
    {
        var payload = """
        {
          "news": [
            {
              "id": "cache-me",
              "headline": "POET wins new optical contract",
              "created_at": "2026-06-09T13:30:00Z",
              "symbols": ["POET"]
            }
          ]
        }
        """;
        var handler = new QueueHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) });

        var analyzer = new DeterministicSentimentAnalyzer();
        var provider = new AlpacaNewsProvider(
            new HttpClient(handler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(),
            sentimentAnalyzer: analyzer);

        await provider.GetCatalystsAsync("POET", DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow, CancellationToken.None);
        await provider.GetCatalystsAsync("POET", DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(1, analyzer.CallCount);
    }

    [Fact]
    public async Task GetCatalystsAsync_ReusesCachedSentimentWithoutReusingCachedTicker()
    {
        var payload = """
        {
          "news": [
            {
              "id": "shared-article",
              "headline": "Quantum stocks rise on sector catalyst",
              "created_at": "2026-06-09T13:30:00Z",
              "symbols": ["POET", "RGTI"]
            }
          ]
        }
        """;
        var handler = new QueueHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) });

        var analyzer = new DeterministicSentimentAnalyzer();
        var provider = new AlpacaNewsProvider(
            new HttpClient(handler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(),
            sentimentAnalyzer: analyzer);

        var poet = await provider.GetCatalystsAsync("POET", DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow, CancellationToken.None);
        var rgti = await provider.GetCatalystsAsync("RGTI", DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal("POET", Assert.Single(poet).Ticker);
        Assert.Equal("RGTI", Assert.Single(rgti).Ticker);
        Assert.Equal(1, analyzer.CallCount);
    }

    [Fact]
    public async Task GetCatalystsAsync_ArchivesExactPayloadBeforeParsing()
    {
        var payload = """
        {
          "news": [
            {
              "id": "archive-me",
              "headline": "RGTI announces a new quantum system",
              "created_at": "2026-06-09T13:30:00Z",
              "symbols": ["RGTI"]
            }
          ]
        }
        """;
        var expectedBytes = Encoding.UTF8.GetBytes(payload);
        var handler = new QueueHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(payload) });
        var provider = new AlpacaNewsProvider(
            new HttpClient(handler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(),
            sentimentAnalyzer: new DeterministicSentimentAnalyzer());

        var catalysts = await provider.GetCatalystsAsync(
            "RGTI",
            DateTimeOffset.Parse("2026-06-09T13:00:00Z"),
            DateTimeOffset.Parse("2026-06-09T14:00:00Z"),
            CancellationToken.None);

        Assert.Single(catalysts);
        var payloadPath = Assert.Single(
            Directory.EnumerateFiles(archiveRoot, "*.json", SearchOption.AllDirectories),
            path => !path.EndsWith(".manifest.json", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(payloadPath));
        var manifest = JsonSerializer.Deserialize<RawArchiveManifest>(
            await File.ReadAllTextAsync(payloadPath + ".manifest.json"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(manifest);
        Assert.Equal("alpaca", manifest.Source);
        Assert.Equal("news-rest-page", manifest.ArtifactType);
        Assert.Equal(200, manifest.Http!.StatusCode);
        Assert.Equal("RGTI", manifest.CorrelationId);
        Assert.Equal(manifest.ReceivedAtUtc, Assert.Single(catalysts).ReceivedAt);
        Assert.DoesNotContain("key", await File.ReadAllTextAsync(payloadPath + ".manifest.json"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", await File.ReadAllTextAsync(payloadPath + ".manifest.json"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetCatalystsAsync_ArchivesRateLimitResponseBeforeRetrying()
    {
        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = JsonContent("""{"message":"rate limited"}""")
        };
        var handler = new QueueHttpMessageHandler(
            rateLimited,
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent("""{"news":[]}""") });
        var provider = new AlpacaNewsProvider(
            new HttpClient(handler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(),
            sentimentAnalyzer: new DeterministicSentimentAnalyzer());

        var catalysts = await provider.GetCatalystsAsync(
            "POET",
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Empty(catalysts);
        Assert.Equal(2, handler.Requests.Count);
        var manifests = Directory.EnumerateFiles(archiveRoot, "*.manifest.json", SearchOption.AllDirectories)
            .Select(path => JsonSerializer.Deserialize<RawArchiveManifest>(
                File.ReadAllText(path),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .OrderBy(manifest => manifest.ReceivedAtUtc)
            .ToArray();
        Assert.Equal([429, 200], manifests.Select(manifest => manifest.Http!.StatusCode).ToArray());
    }

    [Fact]
    public async Task GetCatalystsAsync_DoesNotParseWhenArchiveCommitFails()
    {
        var provider = new AlpacaNewsProvider(
            new HttpClient(new QueueHttpMessageHandler(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent("<invalid-json>") })),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            new FailingRawArchiveWriter(),
            sentimentAnalyzer: new DeterministicSentimentAnalyzer());

        var exception = await Assert.ThrowsAsync<IOException>(() => provider.GetCatalystsAsync(
            "MU",
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow,
            CancellationToken.None));

        Assert.Equal("simulated archive failure", exception.Message);
    }

    [Fact]
    public async Task GetCatalystsAsync_QueuesAutomaticWorkerBurstWithoutDroppingTickers()
    {
        const int tickerCount = 40;
        var handler = new DelayedEmptyNewsHandler(TimeSpan.FromMilliseconds(500));
        var provider = new AlpacaNewsProvider(
            new HttpClient(handler),
            AlpacaOptions.Create(TradingFlow.Engine.Configuration.ProductionProfile.Paper) with { KeyId = "key", SecretKey = "secret" },
            CreateArchiveWriter(),
            sentimentAnalyzer: new DeterministicSentimentAnalyzer());
        var windowEnd = DateTimeOffset.Parse("2026-06-09T15:00:00Z");

        var requests = Enumerable.Range(1, tickerCount)
            .Select(index => provider.GetCatalystsAsync(
                $"T{index:00}",
                windowEnd.AddHours(-1),
                windowEnd,
                CancellationToken.None))
            .ToArray();

        var results = await Task.WhenAll(requests);

        Assert.Equal(tickerCount, results.Length);
        Assert.All(results, Assert.Empty);
        Assert.Equal(tickerCount, handler.RequestCount);
        Assert.InRange(handler.MaxConcurrentRequests, 1, 3);
    }

    private static StringContent JsonContent(string json)
    {
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private sealed class DeterministicSentimentAnalyzer : ISentimentAnalyzer
    {
        public int CallCount { get; private set; }

        public NewsArticle? LastArticle { get; private set; }

        public string AnalyzerName => "test";

        public Task<SentimentResult> AnalyzeAsync(NewsArticle article, CancellationToken cancellationToken)
        {
            CallCount++;
            LastArticle = article;
            var score = article.Headline.Contains("pulls back", StringComparison.OrdinalIgnoreCase) ? -0.7m : 0.8m;
            return Task.FromResult(new SentimentResult(score, score < 0 ? "negative" : "positive", AnalyzerName, 0.9m));
        }
    }

    private sealed class QueueHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public QueueHttpMessageHandler(params HttpResponseMessage[] responses)
        {
            _responses = new Queue<HttpResponseMessage>(responses);
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_responses.Count == 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class DelayedEmptyNewsHandler(TimeSpan delay) : HttpMessageHandler
    {
        private int activeRequests;
        private int maxConcurrentRequests;
        private int requestCount;

        public int MaxConcurrentRequests => Volatile.Read(ref maxConcurrentRequests);
        public int RequestCount => Volatile.Read(ref requestCount);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            var active = Interlocked.Increment(ref activeRequests);
            UpdateMaximum(active);
            try
            {
                await Task.Delay(delay, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent("""{"news":[]}""")
                };
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
            }
        }

        private void UpdateMaximum(int candidate)
        {
            var observed = Volatile.Read(ref maxConcurrentRequests);
            while (candidate > observed)
            {
                var previous = Interlocked.CompareExchange(ref maxConcurrentRequests, candidate, observed);
                if (previous == observed)
                {
                    return;
                }

                observed = previous;
            }
        }
    }

    private sealed class FailingRawArchiveWriter : IRawArchiveWriter
    {
        public Task<RawArchiveReceipt> ArchiveAsync(
            RawArchiveRequest request,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) =>
            Task.FromException<RawArchiveReceipt>(new IOException("simulated archive failure"));

        public Task<RawArchiveRetentionResult> EnforceRetentionAsync(
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(archiveRoot))
        {
            Directory.Delete(archiveRoot, recursive: true);
        }
    }
}
