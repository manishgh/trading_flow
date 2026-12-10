using System.Globalization;

namespace TradingFlow.Cli;

/// <summary>
/// Shared CLI option-parsing helpers for space-separated (<c>--name value</c>) and equals (<c>--name=value</c>) arguments.
/// </summary>
internal static class CliArgumentParser
{
    /// <summary>Returns the required string argument value or throws <see cref="ArgumentException"/> when absent.</summary>
    public static string RequireString(string[] args, string name) =>
        ParseString(args, name)
        ?? throw new ArgumentException($"Required option {name} was not provided.");

    /// <summary>Returns the optional string argument value matching <paramref name="name"/>, or null when omitted.</summary>
    public static string? ParseString(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(name.Length + 1)..];
            }
        }

        return null;
    }

    /// <summary>Parses an optional invariant-culture integer argument value, or returns null when omitted.</summary>
    public static int? ParseInt(string[] args, string name)
    {
        var raw = ParseString(args, name);
        return raw is null ? null : Int32.Parse(raw, CultureInfo.InvariantCulture);
    }
}
