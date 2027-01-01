using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Host.Monitoring;

/// <summary>Projection state to the public read contract. Used by the local host and by the hub.</summary>
public static class DashboardMapper
{
    public const int MaxCurrent = 16, MaxWork = 300, MaxLanes = 12, MaxSpans = 400;
    public static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    public static string Label(SessionKey session) => (session.Provider switch
    {
        AgentProvider.ClaudeCode => "Claude Code",
        AgentProvider.CodexCli => "Codex CLI",
        AgentProvider.Pi => "pi",
        _ => "Agent"
    }) + " " + session.SessionId.ToString()[..4].ToUpperInvariant();

    public static SessionDto Session(SessionProjectionState state, DateTimeOffset now, TimeSpan staleAfter, Func<AtlasId, string?> pathName)
    {
        var view = SessionProjection.View(state, now, staleAfter);
        var tools = view.Work.Where(w => w.Report.Kind == MonitoredWorkKind.Tool).ToArray();
        var tasks = view.Tasks.Count == 0 ? null : new TaskCountsDto(view.Tasks.Count(t => t.Status == ReportedTaskStatus.Pending),
            view.Tasks.Count(t => t.Status == ReportedTaskStatus.InProgress), view.Tasks.Count(t => t.Status == ReportedTaskStatus.Completed));
        return new(state.Session.SessionId.ToString(), Name(state.Session.Provider), Label(state.Session), Name(view.Status), Name(view.Freshness),
            view.NeedsAttention, view.Parent?.SessionId.ToString(), view.ForkedFrom?.SessionId.ToString(), view.LastActivityAt,
            tools.Count(w => w.Status == ObservedWorkStatus.Running), tools.Count(w => w.Status == ObservedWorkStatus.Failed),
            view.Work.Count(w => w.Report.Kind == MonitoredWorkKind.Subagent && w.Status == ObservedWorkStatus.Running),
            view.Work.Where(w => w.Status is ObservedWorkStatus.Running or ObservedWorkStatus.Waiting).OrderByDescending(w => w.Report.ObservedAt)
                .Take(MaxCurrent).Select(w => Work(w, pathName)).ToArray(), tasks, view.CompactedWork, view.LateEvents, Name(view.Evidence));
    }

    public static SessionDetailDto Detail(SessionProjectionState state, DateTimeOffset now, TimeSpan staleAfter, Func<AtlasId, string?> pathName)
    {
        var view = SessionProjection.View(state, now, staleAfter);
        var work = view.Work.OrderByDescending(w => w.Report.SourceAt ?? w.Report.ObservedAt).Take(MaxWork).Select(w => Work(w, pathName)).ToArray();
        return new(Session(state, now, staleAfter, pathName), work, view.Work.Count - work.Length);
    }

    private static WorkDto Work(MonitoredWorkView view, Func<AtlasId, string?> pathName)
    {
        var report = view.Report;
        var names = (report.Paths ?? []).Select(pathName).ToArray();
        return new(Name(report.Kind), report.Id.ToString(), Name(view.Status), Name(report.ReportedStatus), report.Tool, report.TurnId?.ToString(),
            report.StartedAt, report.SourceAt, report.ObservedAt, report.Detached, report.InferredIdentity,
            names.OfType<string>().ToArray(), names.Count(n => n is null));
    }

    /// <summary>When each session worked. Only reported times are used, so work without a stated end has none.</summary>
    public static TimelineDto Timeline(IEnumerable<SessionProjectionState> sessions, DateTimeOffset now, TimeSpan range, TimeSpan staleAfter)
    {
        var from = now - range;
        var lanes = new List<(TimelineLaneDto Lane, DateTimeOffset Last)>();
        foreach (var state in sessions)
        {
            var view = SessionProjection.View(state, now, staleAfter);
            var spans = view.Work.Where(w => w.Report.Kind is not MonitoredWorkKind.Run).Select(w => Span(w)).ToArray();
            var inside = spans.Where(s => s.StartedAt <= now && (s.EndedAt ?? (s.Status is "running" or "waiting" ? now : s.StartedAt)) >= from)
                .OrderByDescending(s => s.StartedAt).ToArray();
            if (inside.Length == 0)
                continue;
            bool compacted = view.CompactedWork > 0 && spans.Min(s => s.StartedAt) > from;
            lanes.Add((new(state.Session.SessionId.ToString(), Label(state.Session), Name(view.Status), [.. inside.Take(MaxSpans).Reverse()], compacted || inside.Length > MaxSpans),
                inside.Max(s => s.EndedAt ?? s.StartedAt)));
        }
        return new(from, now, [.. lanes.OrderByDescending(l => l.Last).ThenBy(l => l.Lane.SessionId, StringComparer.Ordinal).Take(MaxLanes).Select(l => l.Lane)], Math.Max(0, lanes.Count - MaxLanes));
        static TimelineSpanDto Span(MonitoredWorkView work)
        {
            var at = work.Report.SourceAt ?? work.Report.ObservedAt;
            var start = work.Report.StartedAt ?? at;
            return new(Name(work.Report.Kind), work.Report.Tool, Name(work.Status), start, work.Report.TerminalSeen && at >= start ? at : null);
        }
    }

    /// <param name="call">Finds a known call. A log names the tool only when the call starts, and the reader needs the name when it ends.</param>
    public static ActivityPageDto Activity(MonitorActivityPage page, long after, Func<AtlasId, string?> pathName, Func<SessionKey, AtlasId, MonitoredWork?>? call = null) => new(page.Floor, page.HighWatermark, page.Next, after < page.Floor,
        page.Entries.Select(e => new ActivityDto(e.Sequence, e.Activity.Session.SessionId.ToString(), Name(e.Activity.Session.Provider), Name(e.Activity.Event.Signal),
            e.Activity.Event.SourceAt, e.Activity.ObservedAt, e.Activity.Historical,
            e.Activity.Event.Tool ?? (call is not null && e.Activity.Event.CallId is { } id ? call(e.Activity.Session, id)?.Tool : null), e.Activity.Event.CallId?.ToString(),
            (e.Activity.Event.Paths ?? []).Select(pathName).OfType<string>().ToArray())).ToArray());

    public static MonitoredWork? Call(SessionProjectionState? state, AtlasId id) => state?.Work.FirstOrDefault(w => w.Kind == MonitoredWorkKind.Tool && w.Id == id);

    public static SessionCountsDto Counts(IReadOnlyCollection<SessionDto> sessions) => new(sessions.Count, sessions.Count(s => s.Status == "active"),
        sessions.Count(s => s.Status is "idle" or "discovered"), sessions.Count(s => s.Status == "unknown"), sessions.Count(s => s.Status == "ended"), sessions.Count(s => s.NeedsAttention));
}
