using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Monitoring.Tests;

public sealed partial class StoreScenarios
{
    [Fact]
    public void Long_sessions_drop_only_settled_work_and_disclose_the_count()
    {
        using var store = Open();
        store.Apply(Start(), Now);
        for (int page = 0; page < 3; page++)
        {
            var events = new List<MonitorEvent>();
            for (int i = 0; i < 400; i++)
            {
                var call = Id();
                events.Add(new(Id(), MonitorSignal.ToolStarted, Now, TurnId: turn, CallId: call, Tool: "Bash"));
                events.Add(new(Id(), MonitorSignal.ToolCompleted, Now, TurnId: turn, CallId: call));
            }
            store.Apply(new(session, feed, page + 1, page + 2, events), Now);
        }
        var state = store.ReadState(session);
        Assert.Equal(SessionProjection.MaxWorkItems, state.Work.Count);
        Assert.Equal(1201 - SessionProjection.MaxWorkItems, state.CompactedWork);
        Assert.Equal(ObservedWorkStatus.Running, Assert.Single(state.Work, w => w.Id == turn).ReportedStatus);
        Assert.Equal("Bash", state.Work.First(w => w.Kind == MonitoredWorkKind.Tool).Tool);
        Assert.Equal(state.CompactedWork, store.Read(session, Now, TimeSpan.FromMinutes(1)).CompactedWork);
    }

    [Fact]
    public void Repeated_stop_keeps_the_known_idle_state()
    {
        using var store = Open();
        store.Apply(Start(), Now);
        store.Apply(new(session, feed, 1, 2, [new(Id(), MonitorSignal.TurnStopped, Now)]), Now);
        store.Apply(new(session, feed, 2, 3, [new(Id(), MonitorSignal.TurnStopped, Now)]), Now);
        Assert.Equal(ObservedSessionStatus.Idle, store.ReadState(session).ReportedStatus);
    }

    [Fact]
    public void Attention_is_visible_until_work_continues()
    {
        using var store = Open();
        store.Apply(Start(), Now);
        store.Apply(new(session, feed, 1, 2, [new(Id(), MonitorSignal.AttentionRequested, Now)]), Now);
        Assert.True(store.Read(session, Now, TimeSpan.FromMinutes(1)).NeedsAttention);
        Assert.False(store.Read(session, Now.AddHours(1), TimeSpan.FromMinutes(1)).NeedsAttention);
        store.Apply(new(session, feed, 2, 3, [new(Id(), MonitorSignal.ToolStarted, Now, TurnId: turn, CallId: Id())]), Now);
        Assert.False(store.ReadState(session).NeedsAttention);
    }

    [Fact]
    public void Snapshot_and_activity_share_one_sequence_across_sessions()
    {
        using var store = Open();
        store.Apply(Start(), Now);
        var other = new SessionKey(session.DeviceId, session.ProjectId, AgentProvider.ClaudeCode, Id());
        store.Apply(Start() with { Session = other, Events = [new(Id(), MonitorSignal.TurnStarted, Now, TurnId: Id())] }, Now);
        var snapshot = store.ReadSnapshot();
        Assert.Equal(2, snapshot.Sequence);
        Assert.Equal(2, snapshot.Sessions.Count);
        Assert.Empty(store.ReadActivity(snapshot.Sequence).Entries);
        store.Apply(new(session, feed, 1, 2, [new(Id(), MonitorSignal.TurnCompleted, Now, TurnId: turn)]), Now);
        var next = store.ReadActivity(snapshot.Sequence);
        Assert.Equal(MonitorSignal.TurnCompleted, Assert.Single(next.Entries).Activity.Event.Signal);
        Assert.Equal(3, next.Next);
        Assert.Equal([1, 3], store.ReadActivity(0, session: session).Entries.Select(e => e.Sequence));
        Assert.Equal(1, store.ReadActivity(0, limit: 1).Next);
        Sql("UPDATE monitor_activity SET payload=zeroblob(20) WHERE sequence=2;");
        Assert.Throws<InvalidDataException>(() => store.ReadActivity(0));
    }

    [Fact]
    public void Deleted_sessions_leave_no_rows_and_activity_retention_reports_its_floor()
    {
        using var store = new SessionMonitorStore(Database, key, activityRetention: 10);
        store.Apply(Start(), Now);
        var other = new SessionKey(session.DeviceId, session.ProjectId, AgentProvider.ClaudeCode, Id());
        for (int page = 0; page < 2; page++)
            store.Apply(new(other, feed, page, page + 1, [.. Enumerable.Range(0, 600).Select(_ => new MonitorEvent(Id(), MonitorSignal.ContextObserved, Now))]), Now);
        var trimmed = store.ReadActivity(0);
        Assert.Equal(1191, trimmed.Floor);
        Assert.Equal(1201, trimmed.HighWatermark);
        Assert.Equal(10, trimmed.Entries.Count);
        Assert.True(store.Delete(other));
        Assert.False(store.Delete(other));
        Assert.Equal(session, Assert.Single(store.ReadSnapshot().Sessions).Session);
        Assert.Equal(0, store.ReadPosition(other, feed));
        Assert.Equal(1201, store.ReadActivity(0).Floor);
    }
}
