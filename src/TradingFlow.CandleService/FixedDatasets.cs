using System.Text.RegularExpressions;

namespace TradingFlow.CandleService;

/// <summary>
/// Keeps every fixed dataset as a small file of its own, apart from the file catalogue, which can be rebuilt. These cannot:
/// finished training runs refer to them, so they are never changed or deleted.
/// </summary>
public sealed partial class FixedDatasets(CandleServiceSettings settings)
{
    /// <summary>Stores a dataset once; the same id always keeps its first content.</summary>
    public void Save(string id, string content)
    {
        SaveOnce(PathOf(id), content);
    }

    /// <summary>Writes a small file that is never changed afterwards; when it exists already nothing happens.</summary>
    internal static void SaveOnce(string path, string content)
    {
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.writing";
        using (var stream = File.Create(temporary))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }

        // Two requests for the same new file write the same content, so it does not matter which one wins.
        try
        {
            File.Move(temporary, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            File.Delete(temporary);
        }
    }

    /// <summary>Reads a dataset exactly as it was fixed, or null. An id that this service cannot have made is never looked up.</summary>
    public string? Find(string id) => IdForm().IsMatch(id) && File.Exists(PathOf(id)) ? File.ReadAllText(PathOf(id)) : null;

    private string PathOf(string id) => Path.Combine(settings.ServiceRoot, "datasets", id + ".json");

    [GeneratedRegex("^candles-[a-z0-9]+-[0-9a-f]{24}\\z")]
    private static partial Regex IdForm();
}
