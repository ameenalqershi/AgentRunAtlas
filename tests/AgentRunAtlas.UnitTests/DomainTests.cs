using AgentRunAtlas.Domain;

namespace AgentRunAtlas.UnitTests;

public sealed class DomainTests
{
    internal static readonly AtlasId Device = AtlasId.Parse("11111111-1111-1111-1111-111111111111");
    internal static readonly AtlasId Project = AtlasId.Parse("22222222-2222-2222-2222-222222222222");
    internal static readonly AtlasId Session = AtlasId.Parse("33333333-3333-3333-3333-333333333333");
    internal static readonly AtlasId Other = AtlasId.Parse("44444444-4444-4444-4444-444444444444");
    internal static readonly DateTimeOffset Time = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
    internal static SessionKey Key(AgentProvider provider = AgentProvider.CodexCli) => new(Device, Project, provider, Session);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("../secret")]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("{11111111-1111-1111-1111-111111111111}")]
    [InlineData(null)]
    public void Invalid_identifiers_are_rejected_without_echoing_input(string? value)
    {
        var exception = Assert.Throws<ArgumentException>(() => AtlasId.Parse(value!));
        Assert.DoesNotContain("../secret", exception.Message);
    }

    [Fact]
    public void Equality_includes_every_scope_dimension()
    {
        var key = Key();
        Assert.Equal(key, new SessionKey(Device, Project, AgentProvider.CodexCli, Session));
        Assert.NotEqual(key, Key(AgentProvider.ClaudeCode));
        Assert.NotEqual(key, new SessionKey(Other, Project, key.Provider, Session));
        Assert.NotEqual(key, new SessionKey(Device, Other, key.Provider, Session));
        Assert.NotEqual(key, new SessionKey(Device, Project, key.Provider, Other));
        Assert.NotEqual(new RunKey(key, Other), new RunKey(Key(AgentProvider.ClaudeCode), Other));
        Assert.Throws<ArgumentOutOfRangeException>(() => Key((AgentProvider)999));
        Assert.Throws<ArgumentNullException>(() => new SessionKey(null!, Project, key.Provider, Session));
    }

    [Fact]
    public void Agent_identity_cannot_cross_project_or_provider_scope()
    {
        var agent = new AgentIdentity(Device, Project, AgentProvider.CodexCli, Other);
        Assert.Equal(agent, new AgentSession(Key(), Time, agent).Agent);
        Assert.Throws<ArgumentException>(() => new AgentSession(Key(AgentProvider.ClaudeCode), Time, agent));
        Assert.Throws<ArgumentException>(() => new AgentSession(new SessionKey(Device, Other, agent.Provider, Session), Time, agent));
        Assert.Null(new AgentSession(Key(), Time).Agent);
    }

    [Fact]
    public void Session_lifecycle_preserves_original_and_requires_observed_stop_before_archive()
    {
        var initial = new AgentSession(Key(), Time);
        var active = initial.TransitionTo(SessionState.Active, Time.AddSeconds(1));
        var idle = active.TransitionTo(SessionState.Idle, Time.AddSeconds(2));
        var resumed = idle.TransitionTo(SessionState.Active, Time.AddSeconds(3));
        var stopped = resumed.TransitionTo(SessionState.Stopped, Time.AddSeconds(4));
        var archived = stopped.TransitionTo(SessionState.Archived, Time.AddSeconds(5));
        Assert.Equal(SessionState.Discovered, initial.State);
        Assert.Equal(SessionState.Archived, archived.State);
        Assert.Throws<InvalidOperationException>(() => active.TransitionTo(SessionState.Archived, Time.AddSeconds(2)));
        Assert.Throws<InvalidOperationException>(() => stopped.TransitionTo(SessionState.Active, Time.AddSeconds(5)));
        Assert.Throws<InvalidOperationException>(() => archived.TransitionTo(SessionState.Active, Time.AddSeconds(6)));
        Assert.Throws<InvalidOperationException>(() => initial.TransitionTo((SessionState)999, Time));
    }

    [Theory]
    [InlineData(WorkState.Completed)]
    [InlineData(WorkState.Failed)]
    [InlineData(WorkState.Cancelled)]
    public void Runs_and_turns_reject_restart_after_terminal_state(WorkState terminal)
    {
        var runKey = new RunKey(Key(), Other);
        var run = new AgentRun(runKey, Time).TransitionTo(WorkState.Running, Time)
            .TransitionTo(WorkState.Waiting, Time).TransitionTo(WorkState.Running, Time).TransitionTo(terminal, Time);
        var turn = new AgentTurn(new TurnKey(runKey, Session), Time)
            .TransitionTo(WorkState.Running, Time).TransitionTo(terminal, Time);
        Assert.Equal(terminal, run.State);
        Assert.Equal(terminal, turn.State);
        Assert.Throws<InvalidOperationException>(() => run.TransitionTo(WorkState.Running, Time));
        Assert.Throws<InvalidOperationException>(() => turn.TransitionTo(WorkState.Running, Time));
    }

    [Fact]
    public void Pending_work_cannot_be_declared_completed()
    {
        var run = new AgentRun(new RunKey(Key(), Other), Time);
        Assert.Throws<InvalidOperationException>(() => run.TransitionTo(WorkState.Completed, Time));
        Assert.Throws<InvalidOperationException>(() => run.TransitionTo((WorkState)999, Time));
        Assert.Equal(WorkState.Cancelled, run.TransitionTo(WorkState.Cancelled, Time).State);
    }

    [Fact]
    public void Observation_time_is_utc_and_cannot_move_backwards()
    {
        var session = new AgentSession(Key(), Time.ToOffset(TimeSpan.FromHours(3)));
        Assert.Equal(TimeSpan.Zero, session.ObservedAt.Offset);
        Assert.Throws<InvalidOperationException>(() => session.TransitionTo(SessionState.Active, Time.AddTicks(-1)));
        Assert.Throws<ArgumentException>(() => new AgentSession(Key(), default));
        Assert.Throws<InvalidOperationException>(() => new AgentRun(new RunKey(Key(), Other), Time)
            .TransitionTo(WorkState.Running, Time.AddTicks(-1)));
        Assert.Throws<InvalidOperationException>(() => new AgentTurn(new TurnKey(new RunKey(Key(), Other), Session), Time)
            .TransitionTo(WorkState.Running, Time.AddTicks(-1)));
    }
}
