namespace AgentRunAtlas.Domain;

/// <summary>A normalized identifier, never a raw provider payload or filesystem path.</summary>
public sealed record AtlasId
{
    public Guid Value { get; }

    public AtlasId(Guid value)
    {
        if (value == Guid.Empty)
            throw new ArgumentException("An identifier must not be empty.", nameof(value));
        Value = value;
    }

    public static AtlasId Parse(string value)
    {
        if (!Guid.TryParseExact(value, "D", out var id))
            throw new ArgumentException("An identifier must use the UUID D format.", nameof(value));
        return new AtlasId(id);
    }

    public override string ToString() => Value.ToString("D");
}

// Numeric values participate in the version 1 deduplication key; never renumber them.
public enum AgentProvider { ClaudeCode = 0, CodexCli = 1, Generic = 2, Pi = 3 }

public sealed record AgentIdentity
{
    public AtlasId DeviceId { get; }
    public AtlasId ProjectId { get; }
    public AgentProvider Provider { get; }
    public AtlasId AgentId { get; }

    public AgentIdentity(AtlasId deviceId, AtlasId projectId, AgentProvider provider, AtlasId agentId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentNullException.ThrowIfNull(agentId);
        if (!Enum.IsDefined(provider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        (DeviceId, ProjectId, Provider, AgentId) = (deviceId, projectId, provider, agentId);
    }
}

public sealed record SessionKey
{
    public AtlasId DeviceId { get; }
    public AtlasId ProjectId { get; }
    public AgentProvider Provider { get; }
    public AtlasId SessionId { get; }

    public SessionKey(AtlasId deviceId, AtlasId projectId, AgentProvider provider, AtlasId sessionId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentNullException.ThrowIfNull(sessionId);
        if (!Enum.IsDefined(provider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        (DeviceId, ProjectId, Provider, SessionId) = (deviceId, projectId, provider, sessionId);
    }

    public bool Contains(AgentIdentity identity) =>
        identity.DeviceId == DeviceId && identity.ProjectId == ProjectId && identity.Provider == Provider;
}

public sealed record RunKey
{
    public SessionKey Session { get; }
    public AtlasId RunId { get; }

    public RunKey(SessionKey session, AtlasId runId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(runId);
        (Session, RunId) = (session, runId);
    }
}

public sealed record TurnKey
{
    public RunKey Run { get; }
    public AtlasId TurnId { get; }

    public TurnKey(RunKey run, AtlasId turnId)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(turnId);
        (Run, TurnId) = (run, turnId);
    }
}

public sealed record ToolCallKey
{
    public TurnKey Turn { get; }
    public AtlasId ToolId { get; }
    public AtlasId CallId { get; }

    public ToolCallKey(TurnKey turn, AtlasId toolId, AtlasId callId)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(toolId);
        ArgumentNullException.ThrowIfNull(callId);
        (Turn, ToolId, CallId) = (turn, toolId, callId);
    }
}
