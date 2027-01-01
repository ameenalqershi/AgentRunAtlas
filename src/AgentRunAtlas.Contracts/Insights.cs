namespace AgentRunAtlas.Contracts;

/// <summary>A place that anyone can check again: the commit, the blob and the lines in it.</summary>
public sealed record SourceSpanDto(string Commit, string Path, string Blob, int StartLine, int EndLine);
/// <param name="Kind">added, removed, modified or moved.</param>
public sealed record SymbolChangeDto(string Kind, string Symbol, string SymbolKind, bool Partial, SourceSpanDto? Before, SourceSpanDto? After);
/// <param name="Analysis">symbols, notSupported, tooLarge or unreadable.</param>
public sealed record FileAnalysisDto(string Kind, string Path, string? OldPath, string? ComponentId, string Analysis, IReadOnlyList<SymbolChangeDto> Symbols);
/// <summary>A file that mentions a changed name. This is inferred and is not proof of a dependency.</summary>
public sealed record ImpactDto(string Path, string? ComponentId, IReadOnlyList<string> Names, bool AmbiguousNames);
/// <param name="State">ready, noRepository, noCommit, noBase, or unavailable.</param>
/// <param name="Against">Branch or commit that the base came from.</param>
public sealed record ChangeAnalysisDto(string State, string? Against, string? Base, string? Head, IReadOnlyList<FileAnalysisDto> Files, IReadOnlyList<ImpactDto> Impact, bool FilesTruncated, bool ImpactComplete);

public sealed record SessionRefDto(string Id, string Label);
/// <param name="Certainty">confirmed when Git reports it; otherwise inferred.</param>
public sealed record ConflictDto(string Kind, string Certainty, string Confidence, IReadOnlyList<string> Files, int FileCount, IReadOnlyList<SessionRefDto> Sessions,
    IReadOnlyList<string> Branches, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<string> Reasons);
public sealed record ConflictReportDto(IReadOnlyList<ConflictDto> Candidates, IReadOnlyList<string> MissingEvidence, bool Truncated);

public sealed record ToolMetricsDto(string Tool, int Calls, int Completed, int Failed, int Open, int Measured, double TotalSeconds, double? MedianSeconds, double? P95Seconds);
public sealed record SessionMetricsDto(SessionRefDto Session, int Calls, int Failed, int RetriesAfterFailure, int Turns, double? MedianTurnSeconds, DateTimeOffset? FirstAt, DateTimeOffset? LastAt,
    double ActiveSeconds, double IdleSeconds, double? SpanSeconds);
public sealed record LongCallDto(SessionRefDto Session, string? Tool, DateTimeOffset StartedAt, double Seconds, bool Failed);
public sealed record MetricsCoverageDto(int Events, int WithoutTime, int Unpaired, int ClockAnomalies, int SourceGaps, bool Truncated);
public sealed record MetricsDto(IReadOnlyList<ToolMetricsDto> Tools, IReadOnlyList<SessionMetricsDto> Sessions, IReadOnlyList<LongCallDto> Longest, MetricsCoverageDto Coverage);

/// <param name="Provenance">reported, observed or verified.</param>
public sealed record EvidenceDto(long Sequence, string Id, DateTimeOffset RecordedAt, string Kind, string State, string Provenance, string Commit, string Source, string Reference, string Subject,
    string? TaskId, int Attempt, string? Author, string? ArtifactSha256, DateTimeOffset? OccurredAt, string? Url);
/// <param name="Next">Pass as <c>before</c> to read older receipts.</param>
public sealed record EvidencePageDto(bool Intact, long Total, long? FirstBadSequence, IReadOnlyList<EvidenceDto> Items, long? Next);
public sealed record GateFindingDto(string Code, string Subject, string Effect, long? Receipt);
/// <param name="Outcome">qualified, pending or rejected. None of them changes a task.</param>
public sealed record GateDto(string Outcome, string Commit, string? TaskId, IReadOnlyList<GateFindingDto> Findings);

public sealed record LeaseDto(string Agent, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);
public sealed record CoordinatedTaskDto(string Id, string Title, IReadOnlyList<string> Scope, string State, long Revision, LeaseDto? Lease, DateTimeOffset UpdatedAt);
public sealed record TaskHandoffDto(string Id, string TaskId, long TaskRevision, string State, DateTimeOffset OfferedAt, string From, string Commit, IReadOnlyList<long> Receipts,
    IReadOnlyList<string> Blockers, string NextAction, string? AcceptedBy, DateTimeOffset? AcceptedAt);
public sealed record ProposalDto(string Id, string TaskId, string State, string Agent, string Kind, string Target, string Reason, string Preview, DateTimeOffset ProposedAt, DateTimeOffset? ApprovalExpiresAt, string? Result);
public sealed record AuditDto(long Sequence, DateTimeOffset At, string Event, string Subject, string Actor, string? Detail);
public sealed record CoordinationDto(IReadOnlyList<CoordinatedTaskDto> Tasks, IReadOnlyList<TaskHandoffDto> Handoffs, IReadOnlyList<ProposalDto> Proposals, IReadOnlyList<string> AllowedActions,
    IReadOnlyList<AuditDto> Audit, bool AuditIntact);
