using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Finviz;

public sealed partial class FinvizClient
{
    /// <summary>
    /// Verified Finviz Elite custom-column query (v=152) pulling all liquid US common stocks (stocks only, Price > $5,
    /// Avg Volume > 300K) with Market Cap, Price, Avg Volume, Rel Volume, ATR, Weekly/Monthly Volatility, SMA20/50/200 %,
    /// 52W High/Low %, Quarter/Half-Year/Year performance, Industry and the current fundamentals (EPS growth this year,
    /// EPS and Sales growth quarter over quarter, Institutional Ownership, Return on Equity) in one single HTTP export.
    /// Column IDs were checked against a live export on 21 December 2026 (4 Industry, 17 EPS Growth This Year,
    /// 22 EPS Q/Q, 23 Sales Q/Q, 28 Institutional Ownership, 33 Return on Equity). The fundamentals are today's values
    /// and must never be used as historical evidence.
    /// </summary>
    public const string DefaultBroadLiquidQuery =
        "v=152&f=ind_stocksonly,sh_price_o5,sh_avgvol_o300&c=1,2,3,4,6,17,22,23,28,33,44,45,46,49,50,51,52,53,54,57,58,63,64,65,67";

    /// <summary>
    /// Fetches and archives one broad Finviz Elite custom-column CSV snapshot of liquid US stocks.
    /// Fails closed when the auth token is missing or Finviz returns HTML instead of CSV.
    /// </summary>
    public Task<FinvizBroadSnapshot> GetBroadLiquidSnapshotAsync(
        string? filterQuery = null,
        CancellationToken cancellationToken = default) =>
        GetBroadLiquidSnapshotAsync(filterQuery, TimeProvider.System, DateTimeOffset.MaxValue, cancellationToken);

    // Archive exact bytes and request/receipt clocks, rejecting truncated or paginated exports before using any members.
    public async Task<FinvizBroadSnapshot> GetBroadLiquidSnapshotAsync(
        string? filterQuery, TimeProvider clock, DateTimeOffset targetOpenUtc, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("Finviz Elite auth token is not configured (FINVIZ_API_KEY / Finviz:AuthToken).");
        }

        var normalizedQuery = NormalizeBroadLiquidQuery(filterQuery);
        var deadline = clock.GetUtcNow().AddSeconds(30);
        if (deadline > targetOpenUtc) deadline = targetOpenUtc;
        var budget = deadline - clock.GetUtcNow();
        if (budget <= TimeSpan.Zero)
            throw new InvalidOperationException("The capture window closed before the Finviz request started.");
        using var timeout = new CancellationTokenSource(budget, clock);
        using var requestToken = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var uri = ScheduledRequestUri(normalizedQuery);
        var url = $"{uri.PathAndQuery}&auth={Uri.EscapeDataString(_options.AuthToken)}";
        var (response, dispatchedAt, failure) = await TrySendCsvExportAsync(url, uri, deadline, clock, requestToken.Token);
        cancellationToken.ThrowIfCancellationRequested();
        if (response is null || dispatchedAt is not { } requestedAt)
            throw new InvalidOperationException(failure ?? "Finviz broad snapshot did not provide an HTTP response.");

        using (response)
        {
            var body = await ReadScheduledBodyAsync(response.Content, requestToken.Token);
            var receivedAt = clock.GetUtcNow().ToUniversalTime();
            var contentType = response.Content.Headers.ContentType?.ToString();
            var receipt = await _rawArchiveWriter.ArchiveAsync(new RawArchiveRequest(
                "finviz", "broad_liquid_screener_csv", receivedAt, "csv", contentType,
                PresetId: CreateQueryPresetId(normalizedQuery),
                Http: new RawArchiveHttpMetadata(uri, (int)response.StatusCode, CollectResponseHeaders(response)),
                Attributes: new Dictionary<string, string>
                {
                    ["requestedAtUtc"] = requestedAt.ToString("O", CultureInfo.InvariantCulture),
                    ["bodyDisposition"] = body.Disposition
                }), body.Bytes, CancellationToken.None);
            var reference = $"raw-archive:{receipt.Manifest.ArchiveId}";
            cancellationToken.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK || body.Disposition != "complete" ||
                response.Content.Headers.ContentRange is not null ||
                contentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true ||
                receivedAt >= deadline)
                throw new InvalidDataException($"Finviz broad export is unusable (HTTP {(int)response.StatusCode}, body {body.Disposition}, received {receivedAt:O}; {reference}).");

            var bytes = await ReadVerifiedPayloadAsync(receipt, requestToken.Token)
                ?? throw new InvalidDataException($"Finviz broad export bytes do not match {reference}.");
            try
            {
                var rows = ParseBroadSnapshotCsv(ScheduledCsvEncoding(contentType).GetString(bytes));
                CheckBroadExportCoverage(response, rows.Count);
                return new FinvizBroadSnapshot(rows, receivedAt, normalizedQuery, reference, receipt.Manifest.Sha256, requestedAt);
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                throw new InvalidDataException($"{ex.Message} HTTP 200; {reference}.", ex);
            }
        }
    }

    // Permit only a custom stock-export selection and columns, excluding sort, page, count and saved-list parameters.
    public static string NormalizeBroadLiquidQuery(string? query)
    {
        var normalized = NormalizeScreenerFilterQuery(String.IsNullOrWhiteSpace(query) ? DefaultBroadLiquidQuery : query);
        var values = System.Web.HttpUtility.ParseQueryString(normalized);
        if (values.Count != 3 || values.AllKeys.Any(key => key is not ("v" or "f" or "c")) ||
            values["v"] != "152" || values.GetValues("f") is not [{ } filters] ||
            !filters.Split(',').Contains("ind_stocksonly", StringComparer.Ordinal) ||
            values.GetValues("c") is not [{ Length: > 0 }])
            throw new InvalidDataException("Finviz broad snapshot requires one unpaginated v=152 stock export with an explicit column selection.");
        return normalized;
    }

    // Verifies any announced provider row total and rejects continuation indicators before publishing a full export.
    private static void CheckBroadExportCoverage(HttpResponseMessage response, int rows)
    {
        if (response.Headers.TryGetValues("Link", out var links) && links.Any(link =>
                link.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase) ||
                link.Contains("rel=next", StringComparison.OrdinalIgnoreCase)) ||
            response.Headers.TryGetValues("X-Next-Page", out var nextPages) && nextPages.Any(page => !String.IsNullOrWhiteSpace(page)))
            throw new InvalidDataException("Finviz broad export has a continuation page.");
        if (response.Headers.TryGetValues("X-Total-Count", out var counts) &&
            (counts.ToArray() is not [var declared] || !Int32.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var total) || total != rows))
            throw new InvalidDataException($"Finviz declared a different result count than the {rows} rows in the broad export.");
    }

    /// <summary>
    /// Parses a Finviz Elite v=152 custom-column CSV export into strongly typed <see cref="FinvizBroadSnapshotRow"/> records.
    /// Note: Finviz exports the "Average Volume" column in thousands of shares (e.g. 42565.00 = 42,565,000 shares); this parser
    /// normalizes AverageVolumeShares to raw shares and MarketCapMillions to USD millions. Rejects HTML error payloads.
    /// </summary>
    public static IReadOnlyList<FinvizBroadSnapshotRow> ParseBroadSnapshotCsv(string csvContent)
    {
        var rows = new List<FinvizBroadSnapshotRow>();
        if (String.IsNullOrWhiteSpace(csvContent))
            throw new InvalidDataException("Finviz broad snapshot CSV had no header or rows.");

        csvContent = csvContent.TrimStart('\uFEFF');
        if (csvContent.TrimStart().StartsWith("<", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Finviz API returned HTML instead of CSV. Check Elite Auth Token or query syntax.");
        }

        using var reader = new StringReader(csvContent);
        using var parser = new TextFieldParser(reader)
        {
            TextFieldType = FieldType.Delimited,
            Delimiters = [","],
            HasFieldsEnclosedInQuotes = true
        };

        var header = (ReadBroadFields(parser) ?? []).Select(NormalizeHeader).ToArray();
        if (header.Any(String.IsNullOrEmpty) || header.Distinct(StringComparer.Ordinal).Count() != header.Length)
            throw new InvalidDataException("Finviz broad snapshot CSV header has a blank or duplicate column.");

        var tickerIdx = RequiredColumn("ticker");
        var companyIdx = RequiredColumn("company");
        var sectorIdx = RequiredColumn("sector");
        var capIdx = RequiredColumn("marketcap", "marketcapitalization");
        var priceIdx = RequiredColumn("price");
        var volIdx = RequiredColumn("volume");
        var avgVolIdx = RequiredColumn("averagevolume", "avgvolume");
        var relVolIdx = RequiredColumn("relativevolume", "relvolume", "relvol", "rvol");
        var atrIdx = RequiredColumn("averagetruerange", "atr");
        var volWIdx = RequiredColumn("volatilityweek");
        var volMIdx = RequiredColumn("volatilitymonth");
        var sma20Idx = RequiredColumn("20daysimplemovingaverage", "sma20");
        var sma50Idx = RequiredColumn("50daysimplemovingaverage", "sma50");
        var sma200Idx = RequiredColumn("200daysimplemovingaverage", "sma200");
        var hi52Idx = RequiredColumn("52weekhigh", "high52w");
        var lo52Idx = RequiredColumn("52weeklow", "low52w");
        var perfQIdx = RequiredColumn("performancequarter", "perfquarter");
        var perfHIdx = RequiredColumn("performancehalfyear", "perfhalfy", "perfhalf");
        var perfYIdx = RequiredColumn("performanceyear", "perfyear");
        var industryIdx = RequiredColumn("industry");
        var epsThisYearIdx = RequiredColumn("epsgrowththisyear", "epsthisy");
        var epsQoQIdx = RequiredColumn("epsgrowthquarteroverquarter", "epsqq");
        var salesQoQIdx = RequiredColumn("salesgrowthquarteroverquarter", "salesqq");
        var instOwnIdx = RequiredColumn("institutionalownership", "instown");
        var roeIdx = RequiredColumn("returnonequity", "roe");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rowNumberIdx = Array.IndexOf(header, "no");
        while (ReadBroadFields(parser) is { } fields)
        {
            if (fields.Length != header.Length || !IsExportTicker(fields[tickerIdx]))
                throw new InvalidDataException($"Finviz broad snapshot CSV row {rows.Count + 1} has invalid width or ticker.");
            if (rowNumberIdx >= 0 && (!Int32.TryParse(fields[rowNumberIdx], out var rowNumber) || rowNumber != rows.Count + 1))
                throw new InvalidDataException($"Finviz broad snapshot CSV numbering is not contiguous at row {rows.Count + 1}.");

            var ticker = fields[tickerIdx].Trim().ToUpperInvariant();
            if (!seen.Add(ticker))
                throw new InvalidDataException($"Finviz broad snapshot CSV has duplicate ticker '{ticker}'.");

            // Finviz represents missing data as a blank or dash, neither of which may be treated as zero.
            string? Text(int index) => fields[index].Trim() is { Length: > 0 } value && value != "-" ? value : null;

            // A present but malformed numeric value invalidates the response rather than silently dropping the security.
            decimal? Number(int index, Func<string?, decimal?> parse) => Text(index) is { } value
                ? parse(value) ?? throw new InvalidDataException($"Finviz broad snapshot CSV has invalid {header[index]} for {ticker}.")
                : null;

            // Most export columns use standard decimal or percentage notation.
            decimal? Dec(int index) => Number(index, value => ParseNullableDecimal(value!));

            rows.Add(new FinvizBroadSnapshotRow(
                Ticker: ticker,
                Company: Text(companyIdx),
                Sector: Text(sectorIdx),
                MarketCapMillions: Number(capIdx, ParseMarketCapMillions),
                Price: Dec(priceIdx),
                Volume: Number(volIdx, ParseRawShareCount),
                AverageVolumeShares: Number(avgVolIdx, ParseFinvizAverageVolumeShares),
                RelativeVolume: Dec(relVolIdx),
                Atr: Dec(atrIdx),
                VolatilityWeekPct: Dec(volWIdx),
                VolatilityMonthPct: Dec(volMIdx),
                Sma20Pct: Dec(sma20Idx),
                Sma50Pct: Dec(sma50Idx),
                Sma200Pct: Dec(sma200Idx),
                High52WPct: Dec(hi52Idx),
                Low52WPct: Dec(lo52Idx),
                PerfQuarterPct: Dec(perfQIdx),
                PerfHalfYearPct: Dec(perfHIdx),
                PerfYearPct: Dec(perfYIdx),
                Industry: Text(industryIdx),
                EpsThisYearPct: Dec(epsThisYearIdx),
                EpsQoQPct: Dec(epsQoQIdx),
                SalesQoQPct: Dec(salesQoQIdx),
                InstitutionalOwnershipPct: Dec(instOwnIdx),
                RoePct: Dec(roeIdx)));
        }

        return rows;

        // Aliases must identify exactly one field, including when a provider sends two aliases in the same header.
        int RequiredColumn(params string[] aliases)
        {
            var indices = Enumerable.Range(0, header.Length).Where(index => aliases.Contains(header[index])).ToArray();
            return indices is [var index] ? index
                : throw new InvalidDataException($"Finviz broad snapshot CSV requires exactly one {aliases[0]} column.");
        }
    }

    // Retains malformed quoting as a structural export error, including for the header itself.
    private static string[]? ReadBroadFields(TextFieldParser parser)
    {
        try { return parser.ReadFields(); }
        catch (MalformedLineException exception)
        {
            throw new InvalidDataException($"Finviz broad snapshot CSV has malformed quoting at line {parser.ErrorLineNumber}.", exception);
        }
    }

    // Finviz CSV exports Average Volume in thousands (bare numeric like "42565.00" = 42,565,000 shares), while
    // suffixed display strings (K/M/B) represent direct magnitudes. Normalize both cleanly to raw shares.
    private static decimal? ParseFinvizAverageVolumeShares(string? value)
    {
        if (String.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var last = Char.ToUpperInvariant(text[^1]);
        if (Char.IsLetter(last))
        {
            var factor = last switch { 'K' => 1_000m, 'M' => 1_000_000m, 'B' => 1_000_000_000m, _ => 0m };
            if (factor == 0m) return null;
            var num = ParseNullableDecimal(text[..^1]);
            return num is >= 0m ? num.Value * factor : null;
        }

        var bare = ParseNullableDecimal(text);
        return bare is >= 0m ? bare.Value * 1_000m : null;
    }

    // Parses Finviz raw Volume values (bare integer shares or K/M/B suffixed strings).
    private static decimal? ParseRawShareCount(string? value)
    {
        if (String.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().Replace(",", string.Empty, StringComparison.Ordinal);
        var last = Char.ToUpperInvariant(text[^1]);
        if (Char.IsLetter(last))
        {
            var factor = last switch { 'K' => 1_000m, 'M' => 1_000_000m, 'B' => 1_000_000_000m, _ => 0m };
            if (factor == 0m) return null;
            var num = ParseNullableDecimal(text[..^1]);
            return num is >= 0m ? num.Value * factor : null;
        }

        return Decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0m
            ? parsed
            : null;
    }
}
