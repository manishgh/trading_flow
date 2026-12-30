using System.Text.RegularExpressions;

namespace TradingFlow.CandleService;

/// <summary>The one way this service writes the name of a stock: Alpaca's, with a dot for share classes (BRK.B).</summary>
public static partial class StockName
{
    /// <summary>Turns a program's name for a stock into the stored one, or refuses what cannot be a stock.</summary>
    public static string Read(string? name) => name is not null && ToStored(name) is var stored && IsStock(stored)
        ? stored : throw new RequestRefused(400, $"'{name}' is not the name of a stock.");

    /// <summary>Whether a stored name can be a stock.</summary>
    public static bool IsStock(string stored) => Form().IsMatch(stored);

    /// <summary>Upper case, and a dot where Finviz writes a dash.</summary>
    public static string ToStored(string name) => name.Trim().ToUpperInvariant().Replace('-', '.');

    [GeneratedRegex(@"\A[A-Z][A-Z0-9]{0,7}(\.[A-Z0-9]{1,4})?\z")]
    private static partial Regex Form();
}
