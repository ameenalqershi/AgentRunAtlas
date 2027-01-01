namespace AgentRunAtlas.Domain;

public enum SessionState { Discovered, Active, Idle, Stopped, Archived }
public enum WorkState { Pending, Running, Waiting, Completed, Failed, Cancelled }

internal static class Lifecycle
{
    internal static DateTimeOffset Timestamp(DateTimeOffset value)
    {
        if (value == default)
            throw new ArgumentException("A timestamp must be explicit.", nameof(value));
        return value.ToUniversalTime();
    }

    internal static DateTimeOffset NextTimestamp(DateTimeOffset previous, DateTimeOffset next)
    {
        next = Timestamp(next);
        if (next < previous)
            throw new InvalidOperationException("A state transition cannot move observation time backwards.");
        return next;
    }

    internal static void Validate(WorkState current, WorkState next)
    {
        var allowed = (current, next) switch
        {
            (WorkState.Pending, WorkState.Running or WorkState.Cancelled) => true,
            (WorkState.Running, WorkState.Waiting or WorkState.Completed or WorkState.Failed or WorkState.Cancelled) => true,
            (WorkState.Waiting, WorkState.Running or WorkState.Completed or WorkState.Failed or WorkState.Cancelled) => true,
            _ => false
        };
        if (!allowed)
            throw new InvalidOperationException("The work state transition is not allowed.");
    }
}

/// <summary>Local observation state; stopping a session does not verify completion of its work.</summary>
public sealed record AgentSession
{
    public SessionKey Key { get; }
    public AgentIdentity? Agent { get; }
    public SessionState State { get; }
    public DateTimeOffset ObservedAt { get; }

    public AgentSession(SessionKey key, DateTimeOffset observedAt, AgentIdentity? agent = null)
        : this(key, agent, SessionState.Discovered, observedAt) { }

    private AgentSession(SessionKey key, AgentIdentity? agent, SessionState state, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (agent is not null && !key.Contains(agent))
            throw new ArgumentException("Agent identity belongs to another scope.", nameof(agent));
        (Key, Agent, State, ObservedAt) = (key, agent, state, Lifecycle.Timestamp(observedAt));
    }

    public AgentSession TransitionTo(SessionState next, DateTimeOffset observedAt)
    {
        var allowed = (State, next) switch
        {
            (SessionState.Discovered, SessionState.Active or SessionState.Stopped) => true,
            (SessionState.Active, SessionState.Idle or SessionState.Stopped) => true,
            (SessionState.Idle, SessionState.Active or SessionState.Stopped) => true,
            (SessionState.Stopped, SessionState.Archived) => true,
            _ => false
        };
        if (!allowed)
            throw new InvalidOperationException("The session state transition is not allowed.");
        return new AgentSession(Key, Agent, next, Lifecycle.NextTimestamp(ObservedAt, observedAt));
    }
}

public sealed record AgentRun
{
    public RunKey Key { get; }
    public WorkState State { get; }
    public DateTimeOffset ObservedAt { get; }

    public AgentRun(RunKey key, DateTimeOffset observedAt) : this(key, WorkState.Pending, observedAt) { }

    private AgentRun(RunKey key, WorkState state, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(key);
        (Key, State, ObservedAt) = (key, state, Lifecycle.Timestamp(observedAt));
    }

    public AgentRun TransitionTo(WorkState next, DateTimeOffset observedAt)
    {
        Lifecycle.Validate(State, next);
        return new AgentRun(Key, next, Lifecycle.NextTimestamp(ObservedAt, observedAt));
    }
}

public sealed record AgentTurn
{
    public TurnKey Key { get; }
    public WorkState State { get; }
    public DateTimeOffset ObservedAt { get; }

    public AgentTurn(TurnKey key, DateTimeOffset observedAt) : this(key, WorkState.Pending, observedAt) { }

    private AgentTurn(TurnKey key, WorkState state, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(key);
        (Key, State, ObservedAt) = (key, state, Lifecycle.Timestamp(observedAt));
    }

    public AgentTurn TransitionTo(WorkState next, DateTimeOffset observedAt)
    {
        Lifecycle.Validate(State, next);
        return new AgentTurn(Key, next, Lifecycle.NextTimestamp(ObservedAt, observedAt));
    }
}
