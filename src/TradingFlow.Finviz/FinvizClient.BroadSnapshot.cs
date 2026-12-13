using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;

namespace TradingFlow.Finviz;

public sealed partial class FinvizClient
{
    /// <summary>
    /// Verified Finviz Elite custom-column query (v=152) pulling all liquid US common stocks (stocks only, Price > $5,
    /// Avg Volume > 300K) with Market Cap, Price, Avg Volume, Rel Volume, ATR, Weekly/Monthly Volatility, SMA20/50/200 %,
    /// 52W High/Low %, and Quarter/Half-Year/Year performance in one single HTTP export.
    /// </summary>
    public const string DefaultBroadLiquidQuery =
        "v=152&f=ind_stocksonly,sh_price_o5,sh_avgvol_o300&c=1,2,3,6,44,45,46,49,50,51,52,53,54,57,58,63,64,65,67";

    /// <summary>
    /// Fetches and archives one broad Finviz Elite custom-column CSV snapshot of liquid US stocks.
    /// Fails closed when the auth token is missing or Finviz returns HTML instead of CSV.
    /// </summary>
    public async Task<FinvizBroadSnapshot> GetBroadLiquidSnapshotAsync(
        string? filterQuery = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("Finviz Elite auth token is not configured (FINVIZ_API_KEY / Finviz:AuthToken).");
        }

        var normalizedQuery = NormalizeScreenerFilterQuery(String.IsNullOrWhiteSpace(filterQuery) ? DefaultBroadLiquidQuery : filterQuery);
        var separator = String.IsNullOrWhiteSpace(normalizedQuery) ? "" : "&";
        var url = $"/export?{normalizedQuery}{separator}auth={Uri.EscapeDataString(_options.AuthToken)}";
        var archived = await GetArchivedTextAsync(
            url,
            "broad_liquid_screener_csv",
            "csv",
            CreateQueryPresetId(normalizedQuery),
            cancellationToken);
        var rows = ParseBroadSnapshotCsv(archived.Text);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(archived.Text)));
        return new FinvizBroadSnapshot(
            rows,
            archived.Receipt.Manifest.ReceivedAtUtc,
            normalizedQuery,
            $"raw-archive:{archived.Receipt.Manifest.ArchiveId}",
            sha256);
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
        {
            return rows;
        }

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

        var header = parser.EndOfData ? Array.Empty<string>() : parser.ReadFields() ?? Array.Empty<string>();
        var tickerIdx = FindHeaderIndexStrict(header, "ticker");
        if (tickerIdx < 0)
        {
            throw new InvalidDataException("Finviz broad snapshot CSV header is missing required 'Ticker' column.");
        }

        var companyIdx = FindHeaderIndexStrict(header, "company");
        var sectorIdx = FindHeaderIndexStrict(header, "sector");
        var capIdx = FindHeaderIndexStrict(header, "marketcap", "marketcapitalization");
        var priceIdx = FindHeaderIndexStrict(header, "price");
        var volIdx = FindHeaderIndexStrict(header, "volume");
        var avgVolIdx = FindHeaderIndexStrict(header, "averagevolume", "avgvolume");
        var relVolIdx = FindHeaderIndexStrict(header, "relativevolume", "relvolume", "relvol", "rvol");
        var atrIdx = FindHeaderIndexStrict(header, "averagetruerange", "atr");
        var volWIdx = FindHeaderIndexStrict(header, "volatilityweek");
        var volMIdx = FindHeaderIndexStrict(header, "volatilitymonth");
        var sma20Idx = FindHeaderIndexStrict(header, "20daysimplemovingaverage", "sma20");
        var sma50Idx = FindHeaderIndexStrict(header, "50daysimplemovingaverage", "sma50");
        var sma200Idx = FindHeaderIndexStrict(header, "200daysimplemovingaverage", "sma200");
        var hi52Idx = FindHeaderIndexStrict(header, "52weekhigh", "high52w");
        var lo52Idx = FindHeaderIndexStrict(header, "52weeklow", "low52w");
        var perfQIdx = FindHeaderIndexStrict(header, "performancequarter", "perfquarter");
        var perfHIdx = FindHeaderIndexStrict(header, "performancehalfyear", "perfhalfy", "perfhalf");
        var perfYIdx = FindHeaderIndexStrict(header, "performanceyear", "perfyear");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (!parser.EndOfData)
        {
            string[]? fields;
            try
            {
                fields = parser.ReadFields();
            }
            catch (MalformedLineException)
            {
                continue;
            }

            if (fields is null || fields.Length <= tickerIdx)
            {
                continue;
            }

            var ticker = fields[tickerIdx].Trim().ToUpperInvariant();
            if (ticker.Length == 0 || !seen.Add(ticker))
            {
                continue;
            }

            string? Text(int idx) => idx >= 0 && idx < fields.Length && !String.IsNullOrWhiteSpace(fields[idx]) && fields[idx].Trim() != "-"
                ? fields[idx].Trim()
                : null;
            decimal? Dec(int idx) => Text(idx) is { } s ? ParseNullableDecimal(s) : null;

            rows.Add(new FinvizBroadSnapshotRow(
                Ticker: ticker,
                Company: Text(companyIdx),
                Sector: Text(sectorIdx),
                MarketCapMillions: ParseMarketCapMillions(Text(capIdx)),
                Price: Dec(priceIdx),
                Volume: ParseRawShareCount(Text(volIdx)),
                AverageVolumeShares: ParseFinvizAverageVolumeShares(Text(avgVolIdx)),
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
                PerfYearPct: Dec(perfYIdx)));
        }

        return rows;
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
