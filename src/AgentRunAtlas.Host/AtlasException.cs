namespace AgentRunAtlas.Host;

/// <summary>An expected failure with a stable code and a message that is safe to show. It never
/// contains transcript data or a credential.</summary>
public sealed class AtlasException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
