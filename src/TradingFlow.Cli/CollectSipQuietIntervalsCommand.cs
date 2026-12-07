using System.Globalization;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Cli;

/// <summary>
/// Collects and seals Alpaca SIP trade-print archives for unresolved five-minute gaps listed in a run's
/// <c>*-quiet-intervals.json</c> artifact. Reuses <see cref="AlpacaSipIntervalTradePrintSource"/> and
/// <see cref="IntradayQuietIntervals.ResolveAsync"/> directly so archive layout, SHA-256 manifests, and the strict
/// no-inference rule stay identical to online backtest resolution.
/// </summary>
public static class CollectSipQuietIntervalsCommand
{
    public const string Name = "collect-sip-quiet-intervals";
    private const string PriceSettingTradeReason = "price_setting_trade_in_interval";
    private static readonly TimeZoneInfo NewYorkZone = ResolveNewYorkTimezone();

    /// <summary>
    /// Usage: collect-sip-quiet-intervals --quiet-intervals &lt;path&gt; [--raw-root &lt;path&gt;] [--config &lt;yaml&gt;] [--feed sip].
    /// Writes a JSON summary to <paramref name="output"/> and returns 0 on completion.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        CancellationToken cancellationToken,
        Func<string, IIntervalTradePrintSource>? sourceFactory = null)
    {
        var options = ParseOptions(args);
        var quietIntervalsPath = Path.GetFullPath(RequireOption(options, "--quiet-intervals"));
        if (!File.Exists(quietIntervalsPath))
        {
            throw new FileNotFoundException($"Quiet-intervals file was not found: {quietIntervalsPath}", quietIntervalsPath);
        }

        var feed = options.GetValueOrDefault("--feed", "sip").Trim().ToLowerInvariant();
        if (!feed.Equals("sip", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Unsupported feed '{feed}'. SIP quiet-interval collection requires --feed sip.");
        }

        var rawRoot = ResolveRawRoot(options, quietIntervalsPath);
        var archiveRoot = Path.Combine(rawRoot, "sip-interval-trades");

        using var ownedHttpClient = sourceFactory is null ? CreateAuthenticatedAlpacaHttpClient() : null;
        var source = sourceFactory is not null
            ? sourceFactory(archiveRoot)
            : new AlpacaSipIntervalTradePrintSource(ownedHttpClient!, archiveRoot);

        var summary = await ExecuteAsync(quietIntervalsPath, archiveRoot, feed, source, cancellationToken);
        output.WriteLine(JsonSerializer.Serialize(
            summary,
            new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }));
        return 0;
    }

    /// <summary>
    /// Reads unresolved five-minute gaps per stock from <paramref name="quietIntervalsPath"/>, fetches and seals each
    /// consecutive gap run through <paramref name="source"/>, and returns exact outcome counts without inventing candles.
    /// </summary>
    internal static async Task<SipQuietIntervalCollectionSummary> ExecuteAsync(
        string quietIntervalsPath,
        string archiveRoot,
        string feed,
        IIntervalTradePrintSource source,
        CancellationToken cancellationToken)
    {
        var gapsByStock = await ReadUnresolvedGapsAsync(quietIntervalsPath, cancellationToken);
        var totalGaps = 0;
        var confirmedQuiet = 0;
        var hadPriceSettingTrades = 0;
        var unresolved = 0;
        var stockSummaries = new List<SipQuietIntervalStockSummary>(gapsByStock.Count);

        foreach (var (symbol, gaps) in gapsByStock.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalGaps += gaps.Length;
            if (gaps.Length == 0)
            {
                continue;
            }

            var resolution = await IntradayQuietIntervals.ResolveAsync(
                symbol,
                gaps,
                NewYorkZone,
                source,
                maximumGaps: gaps.Length,
                cancellationToken);
            var stockQuiet = resolution.QuietIntervals.Count;
            var stockPriceSetting = resolution.UnresolvedGaps.Count(gap =>
                resolution.UnresolvedReasons.TryGetValue(gap, out var reason) &&
                reason.Equals(PriceSettingTradeReason, StringComparison.Ordinal));
            var stockUnresolved = resolution.UnresolvedGaps.Count - stockPriceSetting;

            confirmedQuiet += stockQuiet;
            hadPriceSettingTrades += stockPriceSetting;
            unresolved += stockUnresolved;
            stockSummaries.Add(new SipQuietIntervalStockSummary(
                symbol,
                gaps.Length,
                stockQuiet,
                stockPriceSetting,
                stockUnresolved,
                resolution.EvidenceIds));
        }

        return new SipQuietIntervalCollectionSummary(
            quietIntervalsPath,
            archiveRoot,
            feed,
            totalGaps,
            confirmedQuiet,
            hadPriceSettingTrades,
            unresolved,
            stockSummaries);
    }

    // Reads stocks[symbol].unresolvedGapsUtc[].startUtc from the quiet-intervals JSON emitted by BacktestRunner,
    // merging case-insensitive stock keys and failing with InvalidDataException on malformed JSON shapes.
    private static async Task<Dictionary<string, DateTimeOffset[]>> ReadUnresolvedGapsAsync(
        string quietIntervalsPath,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(quietIntervalsPath);
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Quiet-intervals JSON is malformed: {ex.Message}", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("stocks", out var stocksElement) ||
                stocksElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Quiet-intervals JSON must be a JSON object containing a 'stocks' object.");
            }

            var merged = new Dictionary<string, SortedSet<DateTimeOffset>>(StringComparer.OrdinalIgnoreCase);
            foreach (var stockProperty in stocksElement.EnumerateObject())
            {
                var symbol = stockProperty.Name.Trim().ToUpperInvariant();
                if (String.IsNullOrWhiteSpace(symbol))
                {
                    continue;
                }

                if (stockProperty.Value.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException(
                        $"Quiet-intervals JSON stock entry for '{symbol}' must be a JSON object.");
                }

                if (!merged.TryGetValue(symbol, out var gaps))
                {
                    gaps = [];
                    merged[symbol] = gaps;
                }

                if (stockProperty.Value.TryGetProperty("unresolvedGapsUtc", out var gapsElement))
                {
                    if (gapsElement.ValueKind != JsonValueKind.Array)
                    {
                        throw new InvalidDataException(
                            $"Quiet-intervals JSON 'unresolvedGapsUtc' for symbol '{symbol}' must be a JSON array.");
                    }

                    foreach (var gapItem in gapsElement.EnumerateArray())
                    {
                        if (gapItem.ValueKind != JsonValueKind.Object ||
                            !gapItem.TryGetProperty("startUtc", out var startElement) ||
                            startElement.ValueKind != JsonValueKind.String ||
                            !DateTimeOffset.TryParse(
                                startElement.GetString(),
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.RoundtripKind,
                                out var startUtc))
                        {
                            throw new InvalidDataException(
                                $"Quiet-intervals JSON contains an invalid unresolvedGapsUtc entry for symbol '{symbol}'.");
                        }

                        gaps.Add(startUtc.ToUniversalTime());
                    }
                }
            }

            return merged.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        }
    }

    // Resolves the raw archive root from --raw-root, optional --config YAML, or sibling raw/ next to a results/evidence file.
    // Rejects empty explicit values and conflicting --raw-root + --config combinations.
    private static string ResolveRawRoot(IReadOnlyDictionary<string, string> options, string quietIntervalsPath)
    {
        var hasRawRoot = options.TryGetValue("--raw-root", out var explicitRawRoot);
        var hasConfig = options.TryGetValue("--config", out var configPath);
        if (hasRawRoot && hasConfig)
        {
            throw new ArgumentException("Specify either --raw-root or --config, not both.");
        }

        if (hasRawRoot)
        {
            if (String.IsNullOrWhiteSpace(explicitRawRoot))
            {
                throw new ArgumentException("Option --raw-root cannot be empty.");
            }

            return Path.GetFullPath(explicitRawRoot);
        }

        if (hasConfig)
        {
            if (String.IsNullOrWhiteSpace(configPath))
            {
                throw new ArgumentException("Option --config cannot be empty.");
            }

            var runConfig = new SimpleYamlReader().ReadBacktestRun(Path.GetFullPath(configPath));
            return Path.GetFullPath(runConfig.RawRoot);
        }

        var evidenceDir = Path.GetDirectoryName(quietIntervalsPath);
        if (evidenceDir is not null &&
            Path.GetFileName(evidenceDir).Equals("evidence", StringComparison.OrdinalIgnoreCase))
        {
            var resultsDir = Path.GetDirectoryName(evidenceDir);
            var backtestRoot = resultsDir is null ? null : Path.GetDirectoryName(resultsDir);
            if (backtestRoot is not null)
            {
                var inferredRawRoot = Path.Combine(backtestRoot, "raw");
                if (Directory.Exists(inferredRawRoot))
                {
                    return Path.GetFullPath(inferredRawRoot);
                }
            }
        }

        throw new ArgumentException(
            "Unable to infer raw archive root from --quiet-intervals path. Pass --raw-root <path> (or --config <backtest-config.yaml>).");
    }

    // Builds an authenticated Alpaca market-data HttpClient using standalone CLI environment credentials.
    private static HttpClient CreateAuthenticatedAlpacaHttpClient()
    {
        var keyId = Environment.GetEnvironmentVariable("ALPACA_KEY_ID") ?? String.Empty;
        var secretKey = Environment.GetEnvironmentVariable("ALPACA_SECRET_KEY") ?? String.Empty;
        if (String.IsNullOrWhiteSpace(keyId) || String.IsNullOrWhiteSpace(secretKey))
        {
            throw new InvalidOperationException(
                "Alpaca credentials are not configured. Set ALPACA_KEY_ID and ALPACA_SECRET_KEY before collecting SIP quiet intervals.");
        }

        var client = new HttpClient();
        client.DefaultRequestHeaders.Add("APCA-API-KEY-ID", keyId);
        client.DefaultRequestHeaders.Add("APCA-API-SECRET-KEY", secretKey);
        return client;
    }

    // Parses unique --flag <value> CLI pairs and rejects unknown or duplicated options.
    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length ||
                args[i] is not ("--quiet-intervals" or "--raw-root" or "--config" or "--feed") ||
                !parsed.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException(
                    "Usage: collect-sip-quiet-intervals --quiet-intervals <path> [--raw-root <path>] [--config <yaml>] [--feed sip]");
            }
        }

        return parsed;
    }

    // Returns a required non-empty CLI option or throws a clear ArgumentException.
    private static string RequireOption(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !String.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"Missing required option {name}.");

    // Resolves the New York exchange timezone across Windows and Linux TZ databases.
    private static TimeZoneInfo ResolveNewYorkTimezone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }
}

/// <summary>Structured CLI summary emitted by <see cref="CollectSipQuietIntervalsCommand"/>.</summary>
public sealed record SipQuietIntervalCollectionSummary(
    string QuietIntervalsPath,
    string ArchiveRoot,
    string Feed,
    int TotalGaps,
    int ConfirmedQuiet,
    int HadPriceSettingTrades,
    int Unresolved,
    IReadOnlyList<SipQuietIntervalStockSummary> Stocks);

/// <summary>Per-stock gap resolution counts and sealed trade-archive evidence IDs.</summary>
public sealed record SipQuietIntervalStockSummary(
    string Ticker,
    int TotalGaps,
    int ConfirmedQuiet,
    int HadPriceSettingTrades,
    int Unresolved,
    IReadOnlyList<string> TradeArchives);
