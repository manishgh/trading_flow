using System.Text.Json;

namespace TradingFlow.Web.Services.Desk;

/// <summary>A fund that stands for a sector or an industry, with a short name for the desk.</summary>
public sealed record SectorFund(string Symbol, string Name);

/// <summary>
/// Which fund stands for which Finviz sector, from configs/desk-sector-funds.json. An industry with a fund of its own, such as chips, goes
/// before its sector. It is shown beside a stock for comparison only.
/// </summary>
public sealed record SectorFundList(IReadOnlyDictionary<string, SectorFund> Industries, IReadOnlyDictionary<string, SectorFund> Sectors)
{
    public const string RelativePath = "configs/desk-sector-funds.json";

    /// <summary>All funds, each once.</summary>
    public IReadOnlyCollection<string> Symbols => Industries.Values.Concat(Sectors.Values).Select(fund => fund.Symbol).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The fund of a stock, or null when its sector is not known.</summary>
    public SectorFund? Find(string? sector, string? industry) =>
        Industries.GetValueOrDefault(industry ?? "") ?? Sectors.GetValueOrDefault(sector ?? "");

    /// <summary>Reads the file; a damaged one stops the start with the reason.</summary>
    public static SectorFundList Load(string path) =>
        JsonSerializer.Deserialize<SectorFundList>(File.ReadAllText(path), JsonSerializerOptions.Web) is { Industries: not null, Sectors.Count: > 0 } list
            ? list : throw new InvalidDataException($"{path} needs funds for industries and sectors.");
}
