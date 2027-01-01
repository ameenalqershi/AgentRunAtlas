using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Runtime.Monitoring;

public enum ObservedSessionStatus { Discovered, Active, Idle, Unknown, Ended }
public enum ObservedWorkStatus { Unknown, Running, Waiting, Completed, Failed, Interrupted, Ended }
public enum MonitoredWorkKind { Run, Turn, Tool, Subagent }
public enum ObservationFreshness { Current, Historical, Stale, ClockUncertain }
public enum ReportedTaskStatus { Pending, InProgress, Completed, Deleted }
public sealed record ReportedTask(AtlasId Id, ReportedTaskStatus Status);
public enum MonitorSignal
{
    SessionObserved, SessionResumed, SessionEnded, ContextObserved,
    RunStarted, RunCompleted, RunFailed, TurnStarted, TurnCompleted, TurnFailed, TurnInterrupted, TurnStopped,
    ToolStarted, ToolCompleted, ToolFailed, ToolUnknown,
    SubagentStarted, SubagentDetached, SubagentEnded, SubagentUnknown, ScopeLost, SourceGap, Unknown, AttentionRequested,
    TaskSnapshot, TaskReported
}

/// <summary>Normalized metadata from a committed provider receipt, never a raw payload.
/// An inferred turn ID identifies an observation, not a provider-native turn.</summary>
public sealed record MonitorEvent(AtlasId Id, MonitorSignal Signal, DateTimeOffset? SourceAt = null,
    AtlasId? RunId = null, AtlasId? TurnId = null, AtlasId? CallId = null,
    SessionKey? Parent = null, SessionKey? ForkedFrom = null, bool InferredTurn = false,
    string? Tool = null, IReadOnlyList<AtlasId>? Paths = null, AtlasId? TaskId = null,
    ReportedTaskStatus? TaskStatus = null);
public sealed record MonitoredWork(MonitoredWorkKind Kind, AtlasId Id, ObservedWorkStatus ReportedStatus,
    AtlasId? RunId, AtlasId? TurnId, DateTimeOffset? SourceAt, DateTimeOffset ObservedAt,
    bool Detached = false, bool InferredIdentity = false, bool TerminalSeen = false, DateTimeOffset? LastActivityAt = null,
    DateTimeOffset? StartedAt = null, string? Tool = null, IReadOnlyList<AtlasId>? Paths = null);
public sealed record SessionProjectionState(SessionKey Session, ObservedSessionStatus ReportedStatus,
    SessionKey? Parent, SessionKey? ForkedFrom, AtlasId? CurrentRun, AtlasId? CurrentTurn, AtlasId? CurrentTurnFeed,
    DateTimeOffset? LastObservedAt, DateTimeOffset? LastActivityAt, DateTimeOffset? LastSourceAt,
    long LateEvents, IReadOnlyList<MonitoredWork> Work)
{
    /// <summary>Settled work items dropped to stay within the projection budget.</summary>
    public long CompactedWork { get; init; }
    /// <summary>The provider reported that it waits for the person. Any later work clears it.</summary>
    public bool NeedsAttention { get; init; }
    /// <summary>Agent task list as reported by confirmed tool results. Titles are never kept.</summary>
    public IReadOnlyList<ReportedTask> Tasks { get; init; } = [];
    public static SessionProjectionState Discovered(SessionKey session) =>
        new(session, ObservedSessionStatus.Discovered, null, null, null, null, null, null, null, null, 0, []);
}
public sealed record MonitoredWorkView(MonitoredWork Report, ObservedWorkStatus Status);
public sealed record SessionMonitorView(SessionKey Session, ObservedSessionStatus Status, ObservationFreshness Freshness,
    SessionKey? Parent, SessionKey? ForkedFrom, DateTimeOffset? LastActivityAt, long LateEvents, IReadOnlyList<MonitoredWorkView> Work)
{
    public EvidenceKind Evidence => EvidenceKind.Reported;
    public long CompactedWork { get; init; }
    public bool NeedsAttention { get; init; }
    public IReadOnlyList<ReportedTask> Tasks { get; init; } = [];
}

/// <summary>Pure, bounded projection. Persistence must deduplicate event IDs and commit
/// this state with its consumer cursor. Provider time never drives host inactivity time.</summary>
public static class SessionProjection
{
    public const int MaxWorkItems = 512, MaxTasks = 256;
    public static SessionProjectionState Apply(SessionProjectionState state, AtlasId feed, MonitorEvent observation,
        DateTimeOffset observedAt, bool historical = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Id is null || !Enum.IsDefined(observation.Signal) || observedAt == default || observation.SourceAt == default(DateTimeOffset))
            throw new ArgumentException("Explicit normalized observation required.");
        ValidateLink(state.Session, observation.Parent);
        ValidateLink(state.Session, observation.ForkedFrom);
        observedAt = observedAt.ToUniversalTime();
        if (state.Work.Count > MaxWorkItems)
            throw new InvalidDataException("Monitor work budget exceeded.");
        var sourceAt = observation.SourceAt?.ToUniversalTime();
        bool retrospective = sourceAt is { } incoming && state.LastSourceAt is { } latest && incoming < latest;
        bool clockRegressed = state.LastObservedAt is { } last && observedAt < last;
        bool freshActivity = !historical && !clockRegressed && !retrospective;
        var next = state with { LastObservedAt = Later(state.LastObservedAt, observedAt) };
        SessionProjectionState Late() => next with { LateEvents = checked(state.LateEvents + 1) };
        var signal = observation.Signal;
        if (state.ReportedStatus == ObservedSessionStatus.Ended && signal is not
            (MonitorSignal.SessionResumed or MonitorSignal.SessionObserved or MonitorSignal.SessionEnded))
            return Late();
        if (signal is MonitorSignal.SessionEnded or MonitorSignal.SessionResumed or MonitorSignal.ContextObserved &&
            sourceAt is { } timestamp && state.LastSourceAt is { } previous && timestamp < previous)
            return Late();

        var work = state.Work.ToDictionary(w => (w.Kind, w.Id));
        var kind = Kind(signal);
        AtlasId? id = kind switch
        {
            MonitoredWorkKind.Run => observation.RunId,
            MonitoredWorkKind.Turn => observation.TurnId,
            MonitoredWorkKind.Tool or MonitoredWorkKind.Subagent => observation.CallId,
            _ => null
        };
        // Stop is a turn boundary. A legacy provider may have only the currently
        // observed turn, and may close it only from the same authorized feed.
        if (kind == MonitoredWorkKind.Turn && id is null && state.CurrentTurnFeed == feed &&
            (signal == MonitorSignal.TurnStopped || observation.InferredTurn))
            id = state.CurrentTurn;
        if (kind is { } entity)
        {
            if (id is null)
            {
                if (signal is not (MonitorSignal.TurnStopped or MonitorSignal.TurnInterrupted or MonitorSignal.TurnCompleted))
                    throw new ArgumentException("Work observation requires its own identity.");
                // A stop marker that follows an already closed turn repeats a known boundary.
                return signal == MonitorSignal.TurnStopped ? next : next with { ReportedStatus = ObservedSessionStatus.Unknown };
            }
            work.TryGetValue((entity, id), out var prior);
            var status = Status(signal);
            if (prior is not null)
            {
                if (sourceAt is { } at && prior.SourceAt is { } old && at < old)
                    return Late();
                if (prior.TerminalSeen)
                {
                    // Starts, ambiguous outputs and repeated terminals cannot revive work.
                    if (!Terminal(status) || status == prior.ReportedStatus)
                        return Late();
                    status = ObservedWorkStatus.Unknown; // Contradictory terminal reports are explicit uncertainty.
                }
            }
            else if (work.Count >= MaxWorkItems)
            {
                // Long sessions settle thousands of calls. Drop the oldest settled item and count
                // it; running work is never dropped.
                var settled = work.Values.Where(w => !Active(w) && !(w.Detached && w.ReportedStatus == ObservedWorkStatus.Running))
                    .OrderBy(w => Terminal(w.ReportedStatus) ? 0 : 1).ThenBy(w => w.ObservedAt).ThenBy(w => w.SourceAt).FirstOrDefault()
                    ?? throw new InvalidOperationException("Monitor capacity reached; too many concurrent work items.");
                work.Remove((settled.Kind, settled.Id));
                next = next with { CompactedWork = checked(next.CompactedWork + 1) };
            }
            bool terminalSeen = prior?.TerminalSeen == true || Terminal(status);
            if (prior is null && retrospective && status == ObservedWorkStatus.Running)
                status = ObservedWorkStatus.Unknown;
            var attributedTurn = observation.InferredTurn && entity is MonitoredWorkKind.Tool or MonitoredWorkKind.Subagent
                ? prior?.TurnId ?? (state.CurrentTurnFeed == feed ? state.CurrentTurn : null)
                : observation.TurnId ?? prior?.TurnId;
            var item = new MonitoredWork(entity, id, status, observation.RunId ?? prior?.RunId,
                attributedTurn, sourceAt ?? prior?.SourceAt, observedAt,
                signal == MonitorSignal.SubagentDetached || prior?.Detached == true,
                observation.InferredTurn || prior?.InferredIdentity == true, terminalSeen,
                freshActivity ? observedAt : prior?.LastActivityAt,
                prior?.StartedAt ?? (status == ObservedWorkStatus.Running ? sourceAt ?? observedAt : null),
                observation.Tool ?? prior?.Tool, observation.Paths ?? prior?.Paths);
            work[(entity, id)] = item;
            if (signal == MonitorSignal.RunStarted && !retrospective)
                next = next with { CurrentRun = id };
            if (signal == MonitorSignal.TurnStarted && !retrospective)
                next = next with { CurrentTurn = id, CurrentTurnFeed = feed };
            if (entity == MonitoredWorkKind.Turn && Terminal(status))
            {
                foreach (var pair in work.Where(w => w.Value.Kind == MonitoredWorkKind.Tool && w.Value.TurnId == id &&
                    !Terminal(w.Value.ReportedStatus)).ToArray())
                    work[pair.Key] = pair.Value with { ReportedStatus = ObservedWorkStatus.Unknown };
                if (next.CurrentTurn == id)
                    next = next with { CurrentTurn = null, CurrentTurnFeed = null };
            }
            if (entity == MonitoredWorkKind.Run && Terminal(status))
            {
                foreach (var pair in work.Where(w => w.Value.Kind != MonitoredWorkKind.Run && w.Value.RunId == id &&
                    !Terminal(w.Value.ReportedStatus)).ToArray())
                    work[pair.Key] = pair.Value with { ReportedStatus = ObservedWorkStatus.Unknown };
                if (next.CurrentRun == id)
                    next = next with { CurrentRun = null, CurrentTurn = null, CurrentTurnFeed = null };
            }
            next = next with { NeedsAttention = false };
            next = next with { ReportedStatus = work.Values.Any(Active) ? ObservedSessionStatus.Active : ObservedSessionStatus.Idle };
        }
        else
            switch (signal)
            {
                case MonitorSignal.SessionObserved:
                    if (state.Parent is not null && observation.Parent is not null && state.Parent != observation.Parent ||
                        state.ForkedFrom is not null && observation.ForkedFrom is not null && state.ForkedFrom != observation.ForkedFrom)
                        throw new InvalidDataException("Conflicting session relationship.");
                    next = next with { Parent = observation.Parent ?? state.Parent, ForkedFrom = observation.ForkedFrom ?? state.ForkedFrom };
                    break;
                case MonitorSignal.SessionResumed:
                    next = next with { ReportedStatus = ObservedSessionStatus.Active };
                    break;
                case MonitorSignal.SessionEnded:
                    next = next with { ReportedStatus = ObservedSessionStatus.Ended, NeedsAttention = false, CurrentRun = null, CurrentTurn = null, CurrentTurnFeed = null };
                    foreach (var pair in work.Where(w => !Terminal(w.Value.ReportedStatus)).ToArray())
                        work[pair.Key] = pair.Value with { ReportedStatus = ObservedWorkStatus.Unknown };
                    break;
                case MonitorSignal.TaskSnapshot:
                    next = next with { Tasks = [] };
                    break;
                case MonitorSignal.TaskReported:
                    if (observation.TaskId is null || observation.TaskStatus is not { } reported || !Enum.IsDefined(reported))
                        throw new ArgumentException("Task observation requires an identity and a status.");
                    var others = state.Tasks.Where(t => t.Id != observation.TaskId).ToList();
                    if (reported != ReportedTaskStatus.Deleted)
                    {
                        // A list beyond the bound is no longer a faithful count, so start it again.
                        if (others.Count >= MaxTasks)
                            others.Clear();
                        others.Add(new(observation.TaskId, reported));
                    }
                    next = next with { Tasks = others.OrderBy(t => t.Id.Value).ToArray() };
                    break;
                case MonitorSignal.AttentionRequested:
                    next = next with { NeedsAttention = true };
                    break;
                case MonitorSignal.ContextObserved:
                    // Context alone does not assert that a turn has started or completed.
                    break;
                case MonitorSignal.SourceGap:
                case MonitorSignal.ScopeLost:
                    next = next with { ReportedStatus = ObservedSessionStatus.Unknown, CurrentRun = null, CurrentTurn = null, CurrentTurnFeed = null };
                    foreach (var pair in work.Where(w => !Terminal(w.Value.ReportedStatus)).ToArray())
                        work[pair.Key] = pair.Value with { ReportedStatus = ObservedWorkStatus.Unknown };
                    break;
                case MonitorSignal.Unknown:
                    return next; // Unsupported events do not count as activity or completion.
            }
        return next with
        {
            Work = work.Values.OrderBy(w => w.Kind).ThenBy(w => w.Id.Value).ToArray(),
            LastSourceAt = sourceAt is { } source ? Later(state.LastSourceAt, source) : state.LastSourceAt,
            LastActivityAt = freshActivity ? observedAt : state.LastActivityAt
        };
    }

    public static SessionMonitorView View(SessionProjectionState state, DateTimeOffset now, TimeSpan staleAfter)
    {
        if (now == default || staleAfter <= TimeSpan.Zero || staleAfter > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(staleAfter));
        var freshness = state.LastActivityAt is not { } last ? ObservationFreshness.Historical :
            now < last || now < state.LastObservedAt ? ObservationFreshness.ClockUncertain :
            now - last >= staleAfter ? ObservationFreshness.Stale : ObservationFreshness.Current;
        bool current = freshness == ObservationFreshness.Current;
        var status = state.ReportedStatus == ObservedSessionStatus.Ended || current ? state.ReportedStatus : ObservedSessionStatus.Unknown;
        var work = state.Work.Select(w => new MonitoredWorkView(w,
            Terminal(w.ReportedStatus) || current && w.LastActivityAt is { } activity && now >= activity &&
                now >= w.ObservedAt && now - activity < staleAfter
                ? w.ReportedStatus : ObservedWorkStatus.Unknown)).ToArray();
        return new(state.Session, status, freshness, state.Parent, state.ForkedFrom, state.LastActivityAt, state.LateEvents, work)
        { CompactedWork = state.CompactedWork, NeedsAttention = state.NeedsAttention && current, Tasks = state.Tasks };
    }

    private static bool Active(MonitoredWork work) => !work.Detached && work.ReportedStatus is ObservedWorkStatus.Running or ObservedWorkStatus.Waiting;
    private static bool Terminal(ObservedWorkStatus status) => status is ObservedWorkStatus.Completed or ObservedWorkStatus.Failed or ObservedWorkStatus.Interrupted or ObservedWorkStatus.Ended;
    private static DateTimeOffset Later(DateTimeOffset? previous, DateTimeOffset value) => previous is { } p && p > value ? p : value;
    private static void ValidateLink(SessionKey session, SessionKey? link)
    {
        if (link is not null && (link == session || link.DeviceId != session.DeviceId || link.ProjectId != session.ProjectId || link.Provider != session.Provider))
            throw new ArgumentException("Session relationships must remain within their provider/device/project scope.");
    }
    private static MonitoredWorkKind? Kind(MonitorSignal signal) => signal switch
    {
        MonitorSignal.RunStarted or MonitorSignal.RunCompleted or MonitorSignal.RunFailed => MonitoredWorkKind.Run,
        MonitorSignal.TurnStarted or MonitorSignal.TurnCompleted or MonitorSignal.TurnFailed or MonitorSignal.TurnInterrupted or MonitorSignal.TurnStopped => MonitoredWorkKind.Turn,
        MonitorSignal.ToolStarted or MonitorSignal.ToolCompleted or MonitorSignal.ToolFailed or MonitorSignal.ToolUnknown => MonitoredWorkKind.Tool,
        MonitorSignal.SubagentStarted or MonitorSignal.SubagentDetached or MonitorSignal.SubagentEnded or MonitorSignal.SubagentUnknown => MonitoredWorkKind.Subagent,
        _ => null
    };
    private static ObservedWorkStatus Status(MonitorSignal signal) => signal switch
    {
        MonitorSignal.RunStarted or MonitorSignal.TurnStarted or MonitorSignal.ToolStarted or MonitorSignal.SubagentStarted or MonitorSignal.SubagentDetached => ObservedWorkStatus.Running,
        MonitorSignal.RunCompleted or MonitorSignal.TurnCompleted or MonitorSignal.ToolCompleted => ObservedWorkStatus.Completed,
        MonitorSignal.RunFailed or MonitorSignal.TurnFailed or MonitorSignal.ToolFailed => ObservedWorkStatus.Failed,
        MonitorSignal.TurnInterrupted => ObservedWorkStatus.Interrupted,
        MonitorSignal.TurnStopped or MonitorSignal.SubagentEnded => ObservedWorkStatus.Ended,
        _ => ObservedWorkStatus.Unknown
    };
}
