namespace TradingFlow.NewsService;

/// <summary>Where the service keeps its data and which local port it answers on.</summary>
public sealed record NewsServiceSettings(string DataRoot, int Port)
{
    public string DatabasePath => Path.Combine(DataRoot, "news-service", "news.db");

    /// <summary>Requires an explicit data folder, so a missing setting can never put news on the system drive.</summary>
    public static NewsServiceSettings Read(IConfiguration configuration)
    {
        var dataRoot = configuration["TRADINGFLOW_DATA_ROOT"] ?? configuration["TradingFlow:DataRoot"];
        if (String.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
            throw new InvalidOperationException("Set TRADINGFLOW_DATA_ROOT to the full path of the TradingFlow data folder.");
        return new(dataRoot, configuration.GetValue("NewsService:Port", 10090));
    }

    /// <summary>Reads a setting of this process or, failing that, of the signed-in Windows user.</summary>
    public static string? UserSetting(string name) =>
        Environment.GetEnvironmentVariable(name) ??
        (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null);
}
