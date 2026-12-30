using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class DailyLogFileTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("tf-daily-log-").FullName;

    // Each UTC day gets its own file; site logs of 14 days ago and older go, every other file stays.
    [Fact]
    public void Write_StartsAFileEachDayAndDeletesOnlyOldSiteLogs()
    {
        foreach (var name in new[] { "site-20261216.log", "site-20261217.log", "site-errors-20261113-20261118.log", "site.log", "memory-20261101.log" })
            File.WriteAllText(Path.Combine(folder, name), "old");
        var clock = new TestClock { Now = new DateTimeOffset(2026, 12, 29, 23, 59, 0, TimeSpan.Zero) };
        using (var log = new DailyLogFile(folder, clock))
        {
            log.Write("one\n");
            clock.Now = clock.Now.AddMinutes(2);
            log.Write("two\n");
            log.WriteLine("three");
        }
        using (var restarted = new DailyLogFile(folder, clock))
            restarted.Write("four\n");

        Assert.Equal("one\n", File.ReadAllText(Path.Combine(folder, "site-20261229.log")));
        Assert.Equal(["two", "three", "four"], File.ReadAllLines(Path.Combine(folder, "site-20261230.log")));
        Assert.Equal(["memory-20261101.log", "site-20261217.log", "site-20261229.log", "site-20261230.log", "site-errors-20261113-20261118.log", "site.log"],
            Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // With redirected output .NET's console logger hands over text spans; each must arrive as one piece.
    [Fact]
    public void Write_KeepsAMessageOfTheConsoleLoggerWhole()
    {
        var clock = new TestClock { Now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero) };
        using (var log = new DailyLogFile(folder, clock))
        {
            log.Write("one message\n".AsSpan());
            log.Write("-two-\n".ToCharArray(), 1, 3);
        }

        Assert.Equal("one message\ntwo", File.ReadAllText(Path.Combine(folder, "site-20261229.log")));
        Assert.Equal(2, clock.Reads);
    }

    /// <summary>Remove this test's own folder.</summary>
    public void Dispose() => Directory.Delete(folder, recursive: true);

    // A clock the test moves over midnight.
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public int Reads { get; private set; }

        // Every write asks for the time once, so the number of reads is the number of writes.
        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return Now;
        }
    }
}
