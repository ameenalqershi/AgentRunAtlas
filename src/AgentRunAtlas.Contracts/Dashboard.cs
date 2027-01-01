namespace AgentRunAtlas.Contracts;

/// <summary>Read contract shared by the local host, the hub and every client. Enumerations are
/// lower camel case strings. Nothing here carries prompts, arguments, output or file contents.</summary>
public static class DashboardContract
{
    public const int Version = 1;
}

public sealed record HostStatusDto(string Product, string Version, int ApiVersion, string Role, string InstanceId, string Platform,
    DateTimeOffset StartedAt, DateTimeOffset Now, IReadOnlyList<ProjectSummaryDto> Projects, IReadOnlyList<NodeDto> Nodes);

/// <param name="State">online, degraded, offline or unknown.</param>
public sealed record NodeDto(string Id, string Name, string State, DateTimeOffset? LastSeenAt, DateTimeOffset? LastObservationAt, double? ClockSkewSeconds,
    long AcknowledgedSequence, long ReportedSequence, long Lag, int Gaps, string? AgentVersion, IReadOnlyList<string> Reasons);

/// <param name="State">watching, notApproved, notFound, incomplete, capacity, rotated or error.</param>
public sealed record SourceHealthDto(string Source, string State, int Sessions, DateTimeOffset? CheckedAt, string? Detail = null);
public sealed record SessionCountsDto(int Total, int Active, int Idle, int Unknown, int Ended, int NeedsAttention);
public sealed record GitSummaryDto(string State, string? Branch, string? Head, int ChangedEntries, int Branches, int Worktrees, DateTimeOffset? CheckedAt);
public sealed record PlanSummaryDto(string State, string? Title, int Components, int Tasks, int TasksDone, bool Stale, string? Error, int? ErrorLine);
public sealed record ProjectSummaryDto(string Id, string Name, string? NodeId, long Sequence, SessionCountsDto Sessions,
    DateTimeOffset? LastActivityAt, IReadOnlyList<SourceHealthDto> Sources, GitSummaryDto? Git, PlanSummaryDto? Plan);

public sealed record TaskCountsDto(int Pending, int InProgress, int Completed);
/// <param name="Status">Visible status after staleness is applied.</param>
/// <param name="ReportedStatus">Last status that the provider reported.</param>
public sealed record WorkDto(string Kind, string Id, string Status, string ReportedStatus, string? Tool, string? TurnId,
    DateTimeOffset? StartedAt, DateTimeOffset? SourceAt, DateTimeOffset ObservedAt, bool Detached, bool Inferred,
    IReadOnlyList<string> Files, int UnresolvedFiles);
public sealed record SessionDto(string Id, string Provider, string Label, string Status, string Freshness, bool NeedsAttention, string? ParentId,
    string? ForkedFromId, DateTimeOffset? LastActivityAt, int RunningTools, int FailedTools, int Subagents, IReadOnlyList<WorkDto> Current,
    TaskCountsDto? Tasks, long CompactedWork, long LateEvents, string Evidence);
public sealed record SessionDetailDto(SessionDto Session, IReadOnlyList<WorkDto> Work, int OmittedWork);

/// <summary><paramref name="Sequence"/> is the activity position that this snapshot includes.</summary>
public sealed record ProjectSnapshotDto(ProjectSummaryDto Project, long Sequence, IReadOnlyList<SessionDto> Sessions, int OmittedSessions);

public sealed record ActivityDto(long Sequence, string SessionId, string Provider, string Signal, DateTimeOffset? SourceAt, DateTimeOffset ObservedAt,
    bool Historical, string? Tool, string? CallId, IReadOnlyList<string> Files);
/// <param name="Reset">The requested position was compacted away. Load a snapshot and continue from it.</param>
public sealed record ActivityPageDto(long Floor, long HighWatermark, long Next, bool Reset, IReadOnlyList<ActivityDto> Items);

/// <param name="Kind">turn, tool or subagent.</param>
/// <param name="EndedAt">Absent while the work runs and when no source stated its end.</param>
public sealed record TimelineSpanDto(string Kind, string? Tool, string Status, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);
/// <param name="Incomplete">Older work of this session inside the range is not listed.</param>
public sealed record TimelineLaneDto(string SessionId, string Label, string Status, IReadOnlyList<TimelineSpanDto> Spans, bool Incomplete);
public sealed record TimelineDto(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<TimelineLaneDto> Lanes, int OmittedSessions);

public sealed record PlanTaskDto(string Id, string Title, string Status, string? Tech, string? By, string Origin);
public sealed record TrailDto(DateTimeOffset At, string Evidence, string? SessionId, int Touches);
public sealed record ComponentDto(string Id, string Title, string Provenance, string? Status, string? Tech, string? By, string? Kind, string? Url,
    IReadOnlyList<PlanTaskDto> Tasks, IReadOnlyList<string> Needs, IReadOnlyList<string> Links, int Files, int ReportedTouches,
    int ObservedTouches, DateTimeOffset? LastTouchAt, IReadOnlyList<TrailDto> Trail);
public sealed record HandoffDto(string ComponentId, string FromSessionId, string ToSessionId, DateTimeOffset LastFrom, DateTimeOffset FirstTo, int SharedFiles);
public sealed record ComponentMapDto(PlanSummaryDto Plan, IReadOnlyList<ComponentDto> Components, IReadOnlyList<HandoffDto> HandoffCandidates,
    IReadOnlyList<string> Decisions, int UnmappedFiles, int OverlappingFiles, bool Truncated);

public sealed record FileEntryDto(string Name, string Path, bool Directory, int Files, long Size, DateTimeOffset? LastWriteAt,
    int ObservedChanges, int ReportedWrites, string? ComponentId);
public sealed record FilePageDto(string Prefix, IReadOnlyList<FileEntryDto> Entries, int Total, int? NextOffset, bool Complete, DateTimeOffset? ScannedAt);
public sealed record FileChangeDto(string Path, string Kind, DateTimeOffset At, string Evidence, string? SessionId, string? ComponentId);
public sealed record FileChangesDto(IReadOnlyList<FileChangeDto> Items, bool Truncated, string Coverage);

public sealed record GitBranchDto(string Name, string Commit, bool Remote, string MergedIntoHead);
public sealed record GitWorktreeDto(string Id, bool Current, string? Branch, string? Commit, bool Detached, bool Locked, bool Prunable);
public sealed record GitDetailDto(GitSummaryDto Summary, IReadOnlyList<GitBranchDto> Branches, IReadOnlyList<GitWorktreeDto> Worktrees, bool HistoryIncomplete);

public sealed record ProblemDto(string Code, string Message);
