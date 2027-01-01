using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.UnitTests;

public sealed class SessionMonitoringScenarios
{
    private static AtlasId Id() => new(Guid.NewGuid());
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private readonly SessionKey session = new(Id(), Id(), AgentProvider.CodexCli, Id());
    private readonly AtlasId feed = Id();
    private SessionProjectionState Apply(SessionProjectionState state, MonitorSignal signal, int seconds,
        AtlasId? run = null, AtlasId? turn = null, AtlasId? call = null, int? sourceSeconds = null) =>
        SessionProjection.Apply(state, feed, new(Id(), signal, Now.AddSeconds(sourceSeconds ?? seconds), run, turn, call), Now.AddSeconds(seconds));

    [Fact]
    public void Stop_ends_only_the_turn_and_explicit_session_end_never_completes_pending_work()
    {
        var run = Id();
        var turn = Id();
        var call = Id();
        var state = Apply(SessionProjectionState.Discovered(session), MonitorSignal.RunStarted, 0, run);
        state = Apply(state, MonitorSignal.TurnStarted, 1, run, turn);
        state = Apply(state, MonitorSignal.ToolStarted, 2, run, turn, call);
        state = Apply(state, MonitorSignal.TurnStopped, 3, turn: turn);
        Assert.NotEqual(ObservedSessionStatus.Ended, state.ReportedStatus);
        Assert.Equal(ObservedWorkStatus.Ended, state.Work.Single(x => x.Kind == MonitoredWorkKind.Turn).ReportedStatus);
        Assert.Equal(ObservedWorkStatus.Unknown, state.Work.Single(x => x.Kind == MonitoredWorkKind.Tool).ReportedStatus);
        Assert.Equal(ObservedWorkStatus.Running, state.Work.Single(x => x.Kind == MonitoredWorkKind.Run).ReportedStatus);
        state = Apply(state, MonitorSignal.SessionEnded, 4);
        Assert.Equal(ObservedSessionStatus.Ended, state.ReportedStatus);
        Assert.DoesNotContain(state.Work, x => x.ReportedStatus == ObservedWorkStatus.Completed);
        var late = Apply(state, MonitorSignal.TurnStarted, 5, turn: Id());
        Assert.Equal(ObservedSessionStatus.Ended, late.ReportedStatus);
        state = Apply(late, MonitorSignal.SessionResumed, 6);
        Assert.Equal(ObservedSessionStatus.Active, state.ReportedStatus);
    }

    [Fact]
    public void Timeout_and_history_are_unknown_until_fresh_activity_and_backward_clock_is_explicit()
    {
        var turn = Id();
        var started = new MonitorEvent(Id(), MonitorSignal.TurnStarted, Now, TurnId: turn);
        var history = SessionProjection.Apply(SessionProjectionState.Discovered(session), feed, started, Now, historical: true);
        Assert.Equal(ObservationFreshness.Historical, SessionProjection.View(history, Now, TimeSpan.FromMinutes(1)).Freshness);
        var state = Apply(history, MonitorSignal.ToolStarted, 1, turn: turn, call: Id());
        var stale = SessionProjection.View(state, Now.AddMinutes(2), TimeSpan.FromMinutes(1));
        Assert.Equal(ObservedSessionStatus.Unknown, stale.Status);
        Assert.All(stale.Work, w => Assert.Equal(ObservedWorkStatus.Unknown, w.Status));
        Assert.All(stale.Work, w => Assert.Equal(ObservedWorkStatus.Running, w.Report.ReportedStatus));
        state = Apply(state, MonitorSignal.TurnStarted, 121, turn: Id());
        Assert.Equal(ObservedSessionStatus.Active, SessionProjection.View(state, Now.AddSeconds(122), TimeSpan.FromMinutes(1)).Status);
        Assert.Equal(ObservationFreshness.ClockUncertain, SessionProjection.View(state, Now, TimeSpan.FromMinutes(1)).Freshness);
    }

    [Fact]
    public void Late_terminals_do_not_stop_a_new_turn_and_terminal_work_cannot_be_revived()
    {
        var oldTurn = Id();
        var newTurn = Id();
        var state = Apply(SessionProjectionState.Discovered(session), MonitorSignal.TurnStarted, 0, turn: oldTurn);
        state = Apply(state, MonitorSignal.TurnStarted, 10, turn: newTurn);
        state = Apply(state, MonitorSignal.TurnCompleted, 11, turn: oldTurn, sourceSeconds: 5);
        Assert.Equal(newTurn, state.CurrentTurn);
        Assert.Equal(ObservedSessionStatus.Active, state.ReportedStatus);
        Assert.Equal(Now.AddSeconds(10), state.LastActivityAt);
        var unseenOldTurn = Id();
        state = Apply(state, MonitorSignal.TurnStarted, 12, turn: unseenOldTurn, sourceSeconds: 2);
        Assert.Equal(newTurn, state.CurrentTurn);
        Assert.Equal(ObservedWorkStatus.Unknown, state.Work.Single(x => x.Id == unseenOldTurn).ReportedStatus);
        var revived = Apply(state, MonitorSignal.TurnStarted, 20, turn: oldTurn, sourceSeconds: 1);
        Assert.Equal(1, revived.LateEvents);
        Assert.Equal(state.LastActivityAt, revived.LastActivityAt);
        Assert.Equal(ObservedWorkStatus.Completed, revived.Work.Single(x => x.Id == oldTurn).ReportedStatus);
        var ended = Apply(revived, MonitorSignal.SessionEnded, 21, sourceSeconds: 2);
        Assert.Equal(ObservedSessionStatus.Active, ended.ReportedStatus);
        Assert.Equal(2, ended.LateEvents);
    }

    [Fact]
    public void Detached_subagent_survives_parent_turn_stop_and_relationships_cannot_cross_scope()
    {
        var turn = Id();
        var child = Id();
        var parent = new SessionKey(session.DeviceId, session.ProjectId, session.Provider, Id());
        var state = SessionProjection.Apply(SessionProjectionState.Discovered(session), feed,
            new(Id(), MonitorSignal.SessionObserved, Parent: parent), Now);
        state = Apply(state, MonitorSignal.TurnStarted, 1, turn: turn);
        state = Apply(state, MonitorSignal.SubagentStarted, 2, turn: turn, call: child);
        state = Apply(state, MonitorSignal.SubagentDetached, 3, turn: turn, call: child);
        state = Apply(state, MonitorSignal.TurnStopped, 4, turn: turn);
        var subagent = state.Work.Single(x => x.Kind == MonitoredWorkKind.Subagent);
        Assert.True(subagent.Detached);
        Assert.Equal(ObservedWorkStatus.Running, subagent.ReportedStatus);
        Assert.Equal(ObservedSessionStatus.Idle, state.ReportedStatus);
        Assert.Equal(parent, state.Parent);
        var foreign = parent with { };
        foreign = new(foreign.DeviceId, Id(), foreign.Provider, foreign.SessionId);
        Assert.Throws<ArgumentException>(() => SessionProjection.Apply(state, feed, new(Id(), MonitorSignal.SessionObserved, Parent: foreign), Now));
        state = Apply(state, MonitorSignal.SubagentEnded, 5, call: child);
        Assert.Equal(ObservedWorkStatus.Ended, state.Work.Single(x => x.Kind == MonitoredWorkKind.Subagent).ReportedStatus);
    }

    [Fact]
    public void Fresh_activity_does_not_refresh_unrelated_historical_or_stale_work()
    {
        var oldTurn = Id();
        var liveTurn = Id();
        var laterTurn = Id();
        var state = SessionProjection.Apply(SessionProjectionState.Discovered(session), feed,
            new(Id(), MonitorSignal.TurnStarted, Now, TurnId: oldTurn), Now, historical: true);
        state = Apply(state, MonitorSignal.TurnStarted, 1, turn: liveTurn);
        var view = SessionProjection.View(state, Now.AddSeconds(2), TimeSpan.FromMinutes(1));
        Assert.Equal(ObservedWorkStatus.Unknown, view.Work.Single(w => w.Report.Id == oldTurn).Status);
        Assert.Equal(ObservedWorkStatus.Running, view.Work.Single(w => w.Report.Id == liveTurn).Status);
        state = Apply(state, MonitorSignal.TurnStarted, 120, turn: laterTurn);
        view = SessionProjection.View(state, Now.AddSeconds(121), TimeSpan.FromMinutes(1));
        Assert.Equal(ObservedSessionStatus.Active, view.Status);
        Assert.Equal(ObservedWorkStatus.Unknown, view.Work.Single(w => w.Report.Id == liveTurn).Status);
        Assert.Equal(ObservedWorkStatus.Running, view.Work.Single(w => w.Report.Id == laterTurn).Status);
    }

    [Fact]
    public void Inferred_tool_results_keep_original_turn_and_turn_stop_is_confined_to_its_feed()
    {
        var oldTurn = Id();
        var newTurn = Id();
        var call = Id();
        var state = Apply(SessionProjectionState.Discovered(session), MonitorSignal.TurnStarted, 0, turn: oldTurn);
        state = SessionProjection.Apply(state, feed, new(Id(), MonitorSignal.ToolStarted, Now, CallId: call, InferredTurn: true), Now);
        state = Apply(state, MonitorSignal.TurnStarted, 1, turn: newTurn);
        state = SessionProjection.Apply(state, feed, new(Id(), MonitorSignal.ToolCompleted, Now.AddSeconds(2), CallId: call, InferredTurn: true), Now.AddSeconds(2));
        Assert.Equal(oldTurn, state.Work.Single(w => w.Id == call).TurnId);
        Assert.Equal(newTurn, state.CurrentTurn);
        state = SessionProjection.Apply(state, Id(), new(Id(), MonitorSignal.TurnStopped, InferredTurn: true), Now.AddSeconds(3));
        Assert.Equal(newTurn, state.CurrentTurn);
        Assert.Equal(ObservedWorkStatus.Running, state.Work.Single(w => w.Id == newTurn).ReportedStatus);
        state = SessionProjection.Apply(state, feed, new(Id(), MonitorSignal.TurnInterrupted, InferredTurn: true), Now.AddSeconds(4));
        Assert.Null(state.CurrentTurn);
        Assert.Equal(ObservedWorkStatus.Interrupted, state.Work.Single(w => w.Id == newTurn).ReportedStatus);
    }
}
