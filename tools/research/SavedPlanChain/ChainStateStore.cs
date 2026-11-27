using System.Text.Json;

namespace TradingFlow.SavedPlanChain;

/// <summary>Owns only the chain's manifest, state and stable exclusive lock; never deletes operator evidence.</summary>
public static class ChainStateStore
{
    /// <summary>Holds one stable lock file across inspection, admission and the durable state update.</summary>
    public static FileStream Lock(string manifestPath) => new(manifestPath + ".lock", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    /// <summary>Loads an existing JSON artifact without applying defaults from another runtime.</summary>
    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), ChainJson.Options)
        ?? throw new InvalidDataException("The chain JSON artifact is empty: " + path);

    /// <summary>Flushes a new complete manifest before publishing it atomically without replacing an existing manifest.</summary>
    public static void Create(string path, ChainManifest manifest)
    {
        var temporary = path + ".init-" + Guid.NewGuid().ToString("N") + ".pending";
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, ChainJson.Options));
            file.Flush(true);
        }
        File.Move(temporary, path);
    }

    /// <summary>Replaces state atomically only after the complete new bytes are flushed; a crash retains the previous state.</summary>
    public static void Save(string manifestPath, ChainState state)
    {
        var path = manifestPath + ".state.json";
        var temporary = path + ".pending";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(state, ChainJson.Options));
            file.Flush(true);
        }
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }
}
