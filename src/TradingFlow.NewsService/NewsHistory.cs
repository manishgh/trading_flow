using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>What a reader asks the news history for. Without an end new articles are given too; without stocks or providers all are given.</summary>
public sealed record HistoryRequest(DateTimeOffset? FromUtc, DateTimeOffset? UntilUtc = null, string[]? Stocks = null, string[]? Providers = null, string? Cursor = null, int? Limit = null);

/// <summary>One finding of a check. FirstFlaggedAtUtc is the time at which any version of the rules first said the same about this text.</summary>
public sealed record HistoryFlag(string Symbol, BadNewsKind Category, string MatchedText, DateTimeOffset FlaggedAtUtc, DateTimeOffset FirstFlaggedAtUtc, bool Serious = false);

/// <summary>A period without proven news; without an end it goes on.</summary>
public sealed record HistoryHole(DateTimeOffset FromUtc, DateTimeOffset? UntilUtc, string Reason);

/// <summary>How complete one source is for the asked period. UnusableArticles is the largest number of articles without an id, headline or time in one read.</summary>
public sealed record HistoryCoverage(string Provider, bool Complete, DateTimeOffset? CheckedUntilUtc, int UnusableArticles, IReadOnlyList<HistoryHole> Gaps);

/// <summary>
/// One stored fact with its number: an article version, a score, a check or a change of what was read. It never changes; a correction is a new record.
/// Only the fields of its kind are set.
/// </summary>
public sealed record HistoryRecord(long Sequence, string Kind, string Provider)
{
    public string? ArticleId { get; init; }
    public int? Version { get; init; }
    public long? ArticleSequence { get; init; }
    public string? TextSha256 { get; init; }
    public string? Headline { get; init; }
    public string? Summary { get; init; }
    public string? Publisher { get; init; }
    public string? Link { get; init; }
    public string[]? Stocks { get; init; }
    public DateTimeOffset? PublishedAtUtc { get; init; }
    public DateTimeOffset? ProviderUpdatedAtUtc { get; init; }
    public DateTimeOffset? ReceivedAtUtc { get; init; }
    public string? Arrival { get; init; }
    public double? Score { get; init; }
    public string? Scorer { get; init; }
    public DateTimeOffset? ScoredAtUtc { get; init; }
    public string? Rules { get; init; }
    public string? State { get; init; }
    public DateTimeOffset? CheckedAtUtc { get; init; }
    public HistoryFlag[]? Flags { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? UntilUtc { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset? RecordedAtUtc { get; init; }
}

/// <summary>The companies of the stocks in one answer, from the SEC's list of the named day. It is today's list and does not say whose ticker it was earlier.</summary>
public sealed record HistoryCompanies(DateTimeOffset ListReadAtUtc, IReadOnlyDictionary<string, HistoryCompany> Stocks);

/// <summary>One company of the SEC's list.</summary>
public sealed record HistoryCompany(string MainSymbol, long Cik, string Company);

/// <summary>One page of the history. Phase is "snapshot" until everything stored at the first request was given, then "changes".</summary>
public sealed record HistoryAnswer(
    string Contract, DateTimeOffset ServerUtc, string Store, string RequestSha256, long HighWater, string Phase, string NextCursor, bool More,
    IReadOnlyList<HistoryCoverage> Coverage, HistoryCompanies Companies, IReadOnlyList<HistoryRecord> Records);

/// <summary>A request that cannot be answered. Reset means that the bookmark is of no use any longer and the reader has to begin again.</summary>
public sealed class HistoryRefused(int status, string message, bool reset = false) : Exception(message)
{
    public int Status => status;
    public bool Reset => reset;
}

/// <summary>
/// Gives Market Predictor the stored news page by page, with everything that decides when a fact was known. It only reads, and it holds nothing open: the
/// bookmark is with the reader.
/// </summary>
public sealed class NewsHistory(ArticleStore store, NewsCollector collector, SecCompanies companies, TimeProvider clock)
{
    private const string Contract = "news-history.v1";
    private const int MostRecords = 500;
    private const int MostStocks = 3_000;

    /// <summary>One way of writing for all answers of the history.</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // The bookmark: which store and request it belongs to, where the snapshot ends, how far the reader is, and the last record with its time.
    private sealed record Bookmark(string Store, string Request, long HighWater, long After, long? Last, DateTimeOffset? LastAt);

    /// <summary>Answers one page. A record that comes twice is the same; the reader stores by number.</summary>
    public async Task<HistoryAnswer> ReadAsync(HistoryRequest? request, CancellationToken cancellationToken)
    {
        var filter = FilterOf(request);
        if (request!.Limit is < 1 or > MostRecords) throw new HistoryRefused(400, $"Ask for 1 to {MostRecords} records.");
        var name = store.ReadName();
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(filter, Json)));
        var place = request.Cursor is null ? new(name, fingerprint, store.NewestSequence, 0, null, null) : ReadBookmark(request.Cursor, name, fingerprint);
        var isSnapshot = place.After < place.HighWater;
        var page = store.ReadHistory(filter, place.After, isSnapshot ? place.HighWater : null, request.Limit ?? MostRecords,
            [.. collector.Sources.Where(source => filter.Providers?.Contains(source.Name) != false).OrderBy(source => source.Name, StringComparer.Ordinal).Select(source => new NamedPause(source.Name, NewsCollector.LongestPause(source)))],
            clock.GetUtcNow());
        var last = page.Records.LastOrDefault()?.Sequence ?? place.Last;
        var next = place with { After = page.ReadUntil, Last = last, LastAt = last is { } sequence ? store.RecordedAt(sequence) : null };
        return new(Contract, clock.GetUtcNow(), name, fingerprint, place.HighWater, isSnapshot ? "snapshot" : "changes", Write(next), page.HasMore, page.Coverage,
            await ReadCompaniesAsync(page.Records, cancellationToken), page.Records);
    }

    /// <summary>What was checked by hand for each kind of bad news, whether it is on the desk, and how many flags each version of the rules made.</summary>
    public object ReadCategories()
    {
        var flags = store.CountFlags();
        return new
        {
            contract = "news-categories.v1", server_utc = clock.GetUtcNow(), rules = BadNewsRules.Version, shown_from = "90 right flags of at least 100 checked by hand",
            categories = Enum.GetValues<BadNewsKind>().Select(kind => new
            {
                category = kind, serious = kind.IsSerious(), counts_for_trading_days = kind.TradingDays(), shown_on_desk = BadNewsRules.Checked.Contains(kind),
                checks = BadNewsRules.HandChecks[kind], flags = flags.Where(count => count.Kind == kind).Select(count => new { rules = count.Rules, count = count.Count })
            })
        };
    }

    // Brings a request into one form, so that the same question in another order has the same fingerprint. Alpaca writes a share class with a dot, Finviz with a dash.
    private HistoryFilter FilterOf(HistoryRequest? request)
    {
        if (request?.FromUtc is not { } from || request.UntilUtc <= from) throw new HistoryRefused(400, "Give from_utc, and an until_utc after it or none.");
        if (request.Stocks is { Length: 0 or > MostStocks } || request.Stocks?.Any(String.IsNullOrWhiteSpace) == true) throw new HistoryRefused(400, $"Name 1 to {MostStocks} stocks, or leave them out for all.");
        var known = collector.Sources.Select(source => source.Name).ToHashSet(StringComparer.Ordinal);
        if (request.Providers is { Length: 0 } || request.Providers?.Any(provider => !known.Contains(provider)) == true)
            throw new HistoryRefused(400, $"Providers are {String.Join(", ", known.Order(StringComparer.Ordinal))}; leave them out for all.");
        return new(from.ToUniversalTime(), request.UntilUtc?.ToUniversalTime(),
            request.Stocks?.Select(NewsPipe.ToAlpacaName).SelectMany(stock => new[] { stock, stock.Replace('.', '-') }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            request.Providers?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    // Names the companies of a page. Without the list the answer is refused, because a missing company would look like an unknown stock.
    private async Task<HistoryCompanies> ReadCompaniesAsync(IReadOnlyList<HistoryRecord> records, CancellationToken cancellationToken)
    {
        DateTimeOffset readAt;
        try
        {
            readAt = await companies.ReadListTimeAsync(cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new HistoryRefused(503, "The SEC's list of companies could not be read yet. Try again in a minute.");
        }

        var named = records.SelectMany(record => (record.Stocks ?? []).Concat((record.Flags ?? []).Select(flag => flag.Symbol))).Distinct(StringComparer.Ordinal);
        return new(readAt, named.Select(symbol => (symbol, Company: companies.CompanyOf(symbol))).Where(stock => stock.Company is not null)
            .ToDictionary(stock => stock.symbol, stock => new HistoryCompany(companies.MainTickerOf(stock.symbol), stock.Company!.Number, stock.Company.Name), StringComparer.Ordinal));
    }

    // Reads a bookmark and refuses one that belongs to another request, another store, or a store that was set back to an earlier copy.
    private Bookmark ReadBookmark(string cursor, string name, string fingerprint)
    {
        Bookmark place;
        try
        {
            place = JsonSerializer.Deserialize<Bookmark>(Convert.FromBase64String(cursor), Json) ?? throw new JsonException();
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            throw new HistoryRefused(400, "The cursor is not one of this service.", reset: true);
        }

        if (place.Request != fingerprint) throw new HistoryRefused(409, "The cursor belongs to another request. Begin the new request without a cursor.", reset: true);
        if (place.Store != name || place.After > store.NewestSequence || (place.Last is { } last && store.RecordedAt(last) != place.LastAt))
            throw new HistoryRefused(409, "The news file is not the one this cursor was made for. Begin again without a cursor.", reset: true);
        return place;
    }

    // The form a reader keeps.
    private static string Write(Bookmark place) => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(place, Json)));
}
