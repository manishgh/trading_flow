namespace TradingFlow.CandleService;

/// <summary>One place candle files come from. Kind says how to list them, Location is a dataset id or a folder.</summary>
public sealed record SourceSettings
{
    public required string Name { get; init; }

    public required string Kind { get; init; }

    public required string Location { get; init; }
}

/// <summary>All files with the same candle length and price adjustment, and why a day can be missing from them.</summary>
public sealed record SeriesSettings
{
    public required string Timeframe { get; init; }

    public required string Adjustment { get; init; }

    public required string MissingReason { get; init; }

    public required SourceSettings[] Sources { get; init; }
}

/// <summary>A period of whole days, both included.</summary>
public sealed record DayPeriod(DateOnly From, DateOnly Until);

/// <summary>The open periods to copy out of a daily dataset whose files also hold sealed months.</summary>
public sealed record HistoryCutSettings
{
    public required string Dataset { get; init; }

    public required DayPeriod[] Periods { get; init; }
}

/// <summary>Where the candle files are and which local port the service answers on.</summary>
public sealed record CandleServiceSettings
{
    public string DataRoot { get; init; } = String.Empty;

    public required string MarketPredictorRoot { get; init; }

    public required string CalendarDataset { get; init; }

    public required HistoryCutSettings HistoryCut { get; init; }

    public required SeriesSettings[] Series { get; init; }

    public int Port { get; init; } = 10091;

    /// <summary>The pipe programs connect to; only a trial copy beside the installed service uses another name.</summary>
    public string Pipe { get; init; } = CandlePipe.Name;

    /// <summary>How many calendar days of one-minute candles a newly registered stock gets; the same as TradingFlow's live calculations.</summary>
    public int HistoryDays { get; init; } = 45;

    /// <summary>The most stocks that are collected minute by minute.</summary>
    public int MaximumStocks { get; init; } = 1_000;

    /// <summary>
    /// Whether a reader may get daily candles of days that are sealed for it when it names live scoring as the purpose. Off until the user allows it; it is
    /// read from the settings file at each request, so allowing it needs no restart.
    /// </summary>
    public bool LiveScoringMayReadSealedDays { get; init; }

    /// <summary>Loading history waits while more of the computer's memory than this is in use.</summary>
    public int PauseAtMemoryPercent { get; init; } = 88;

    public string EvidenceRoot => Path.Combine(DataRoot, "research", "evidence");

    public string ServiceRoot => Path.Combine(DataRoot, "candle-service");

    /// <summary>Requires an explicit data folder, so a missing setting can never put candles on the system drive.</summary>
    public static CandleServiceSettings Read(IConfiguration configuration)
    {
        var dataRoot = configuration["TRADINGFLOW_DATA_ROOT"] ?? configuration["TradingFlow:DataRoot"];
        if (String.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
            throw new InvalidOperationException("Set TRADINGFLOW_DATA_ROOT to the full path of the TradingFlow data folder.");
        var settings = configuration.GetRequiredSection("CandleService").Get<CandleServiceSettings>()!;
        return settings with { DataRoot = dataRoot };
    }
}
