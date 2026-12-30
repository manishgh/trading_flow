using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>
/// Where the service keeps its data, which local port shows its health, which pipe programs use, and whether it has taken over from the
/// site. Only then does it hold Alpaca's one live news connection and read Finviz every minute, because the site no longer does. OlderNewsFrom is the first
/// New York day whose Alpaca news must be complete; OlderNewsFiles is a folder beside the news file with days that were downloaded earlier.
/// </summary>
public sealed record NewsServiceSettings(string DataRoot, int Port, string Pipe = NewsStreamMessage.Pipe, bool ReplacesSite = false, DateOnly? OlderNewsFrom = null, string? OlderNewsFiles = null)
{
    public string DatabasePath => Path.Combine(DataRoot, "news-service", "news.db");

    /// <summary>Requires an explicit data folder, so a missing setting can never put news on the system drive.</summary>
    public static NewsServiceSettings Read(IConfiguration configuration)
    {
        var dataRoot = configuration["TRADINGFLOW_DATA_ROOT"] ?? configuration["TradingFlow:DataRoot"];
        if (String.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
            throw new InvalidOperationException("Set TRADINGFLOW_DATA_ROOT to the full path of the TradingFlow data folder.");
        return new(dataRoot, configuration.GetValue("NewsService:Port", 10090), configuration["NewsService:Pipe"] ?? NewsStreamMessage.Pipe,
            configuration.GetValue<bool>("NewsService:ReplacesSite"), configuration.GetValue<DateOnly?>("NewsService:OlderNewsFrom"), configuration["NewsService:OlderNewsFiles"]);
    }

    /// <summary>Reads a setting of this process or, failing that, of the signed-in Windows user.</summary>
    public static string? UserSetting(string name) =>
        Environment.GetEnvironmentVariable(name) ??
        (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null);
}
