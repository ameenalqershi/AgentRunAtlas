using AgentRunAtlas.Node;

namespace AgentRunAtlas.Host.State;

/// <summary>Stores the hub membership of this state directory.</summary>
public static class NodeSettings
{
    private static string Location(AtlasState state) => Path.Combine(state.Home, "node.json");

    public static NodeMembership? Read(AtlasState state) => PrivateFiles.ReadJson<NodeMembership>(Location(state)) switch
    {
        null => null,
        { Schema: 1, Hub.Scheme: "https" } value => value,
        _ => throw new AtlasException("node-settings-invalid", "node.json is not supported by this version. Use `agentrunatlas node leave` and join again.")
    };

    /// <summary>Changes the file under a lock, because a command can change what is shared while the
    /// running host replaces a key. Returning null removes the membership.</summary>
    public static NodeMembership? Update(AtlasState state, Func<NodeMembership?, NodeMembership?> change)
    {
        using var held = Lock(Path.Combine(state.Home, "run", "node.lock"));
        var next = change(Read(state));
        if (next is null)
            File.Delete(Location(state));
        else
            PrivateFiles.WriteJson(Location(state), next);
        return next;
    }

    /// <summary>Removes the membership even when the file cannot be read.</summary>
    public static void Delete(AtlasState state)
    {
        using var held = Lock(Path.Combine(state.Home, "run", "node.lock"));
        File.Delete(Location(state));
    }

    private static FileStream Lock(string path)
    {
        for (int attempt = 0; ; attempt++)
            try
            { return new FileStream(path, PrivateFiles.Options(FileMode.OpenOrCreate, FileAccess.ReadWrite)); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(20); }
    }
}
