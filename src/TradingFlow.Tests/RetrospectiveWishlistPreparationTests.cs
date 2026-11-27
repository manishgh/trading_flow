using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Tests;

public sealed class RetrospectiveWishlistPreparationTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);

    /// <summary>Changed or missing prepared request evidence is refused before any provider or simulator is entered.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("cutoff")]
    [InlineData("non-utc-cutoff")]
    [InlineData("foreign-book")]
    [InlineData("csv")]
    [InlineData("after-cutoff")]
    public async Task PreparedRequest_RejectsUnboundOrChangedGeometry(string change)
    {
        using var owner = new TemporaryFolder();
        var admission = Admission();
        var run = Run(owner.Path);
        var request = new PreparedMarketDataRequest(1, "synthetic-retrospective", Cutoff, [new("book-a", run), new("book-b", run)]);
        request = change switch
        {
            "cutoff" => request with { EvaluationCutoffUtc = Cutoff.AddTicks(1) },
            "non-utc-cutoff" => request with { EvaluationCutoffUtc = Cutoff.ToOffset(TimeSpan.FromHours(1)) },
            "foreign-book" => request with { Books = [new("book-a", run), new("book-c", run)] },
            "csv" => request with { Books = [new("book-a", run with { Provider = "csv" }), new("book-b", run)] },
            "after-cutoff" => request with { Books = [new("book-a", run with { TimeWindow = run.TimeWindow with { End = Cutoff.AddTicks(1) } }), new("book-b", run)] },
            _ => request
        };
        var reference = change == "missing" ? null : await PreparedMarketDataService.WriteRequestAsync(request, Path.Combine(owner.Path, "request.json"), default);
        if (change == "corrupt") await File.AppendAllTextAsync(reference!.Path, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => RetrospectiveWishlistPreparation.RequireRequestAsync(admission, "book-a", reference, default));
        Assert.Empty(Directory.GetFiles(owner.Path, "snapshot.json", SearchOption.AllDirectories));
    }

    /// <summary>A correct request is still insufficient: a made-up summary cannot replace real verified source preparation.</summary>
    [Fact]
    public async Task CorrectRequest_DoesNotSelfCertifyPreparedSources()
    {
        using var owner = new TemporaryFolder();
        var admission = Admission();
        var run = Run(owner.Path);
        var request = new PreparedMarketDataRequest(1, "synthetic-retrospective", Cutoff, [new("book-a", run), new("book-b", run)]);
        var reference = await PreparedMarketDataService.WriteRequestAsync(request, Path.Combine(owner.Path, "request.json"), default);
        await RetrospectiveWishlistPreparation.RequireRequestAsync(admission, "book-a", reference, default);
        using var scope = RetrospectiveWishlistExecution.Enter(admission);
        var summary = new PreparedMarketDataSummary("fake", new string('a', 64), Cutoff, Cutoff.AddDays(-1), Cutoff,
            ["alpaca"], ["sip"], ["all"], 0, 1, "not verified");
        Assert.Throws<InvalidDataException>(() => scope!.RequireResult(summary));
    }

    /// <summary>Uses only synthetic plan/membership facts and an exact two-book matrix.</summary>
    private static RetrospectiveWishlistAdmission Admission() => new(new string('b', 64), "synthetic exact review", Cutoff,
        Guid.Parse("12345678-1234-1234-1234-1234567890ab"), ["book-a", "book-b"]);

    /// <summary>Reads public profile shape but redirects every mutable root into this isolated fixture.</summary>
    private static BacktestRunConfig Run(string root) => new SimpleYamlReader().ReadBacktestRun(Path.Combine(TestRepository.FindRoot(),
        "configs", "backtest", "swing-backtest-profile.yaml")) with { RunName = "synthetic-retrospective", Tickers = ["AAA"],
        TimeWindow = new("fixed", 0, Cutoff.AddDays(-1), Cutoff), RawRoot = Path.Combine(root, "raw"),
        NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results") };
}
