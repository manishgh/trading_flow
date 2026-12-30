using System.Globalization;
using System.Text;

namespace TradingFlow.Web.Services;

/// <summary>
/// Writes console text to one file per UTC day, "site-20261229.log", and deletes such files after <see cref="KeepDays"/> days.
/// The site's console output goes here when TRADINGFLOW_LOG_DIRECTORY names a folder; elsewhere it stays on the console.
/// </summary>
public sealed class DailyLogFile(string folder, TimeProvider clock) : TextWriter
{
    /// <summary>How many days a file is kept, today included.</summary>
    public const int KeepDays = 14;

    private const string NameFormat = "'site-'yyyyMMdd'.log'";
    private readonly Lock gate = new();
    private StreamWriter? file;
    private DateOnly day;

    /// <inheritdoc />
    public override Encoding Encoding => Encoding.UTF8;

    /// <inheritdoc />
    public override void Write(char value) => Write([value]);

    /// <inheritdoc />
    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    /// <inheritdoc />
    public override void Write(string? value) => Write(value.AsSpan());

    /// <summary>
    /// Appends the text to today's file in one write; .NET's console logger uses this overload when the output is redirected.
    /// A full or missing disk must not stop the site, so a failed write is dropped.
    /// </summary>
    public override void Write(ReadOnlySpan<char> value)
    {
        lock (gate)
        {
            try
            {
                OpenToday().Write(value);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                CloseFile();
            }
        }
    }

    // Close the present file; closing it can fail for the same reason as the write.
    private void CloseFile()
    {
        try
        {
            file?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        file = null;
    }

    // Return today's file; on the first text of a day, close the day before and delete the files that are too old.
    private StreamWriter OpenToday()
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        if (file is not null && day == today)
            return file;
        CloseFile();
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, today.ToString(NameFormat, CultureInfo.InvariantCulture));
        file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
        day = today;
        DeleteOldFiles(today);
        return file;
    }

    // Only files with this exact kind of name and an old date are deleted; a file in use stays until the next day.
    private void DeleteOldFiles(DateOnly today)
    {
        foreach (var path in Directory.GetFiles(folder, "site-*.log"))
        {
            if (!DateOnly.TryParseExact(Path.GetFileName(path), NameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var written) ||
                written > today.AddDays(-KeepDays))
                continue;
            try
            {
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        lock (gate)
        {
            CloseFile();
        }
        base.Dispose(disposing);
    }
}
