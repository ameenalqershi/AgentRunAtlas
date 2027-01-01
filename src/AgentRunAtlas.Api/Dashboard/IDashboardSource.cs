using AgentRunAtlas.Contracts;

namespace AgentRunAtlas.Api.Dashboard;

public sealed record ProjectChange(string ProjectId, long Sequence);
public enum IngestResult { Accepted, Replayed, Conflict, Capacity, UnknownProject }
public sealed record SessionExport(string FileName, byte[] Content);

/// <summary>Read side of a monitoring runtime. A null result means that the project or item is
/// unknown to this source; callers report it as not found without saying more.</summary>
public interface IDashboardSource
{
    /// <summary>Raised after data is committed. Handlers must return at once.</summary>
    event Action<ProjectChange>? Changed;
    HostStatusDto Status();
    ProjectSnapshotDto? Snapshot(string project);
    SessionDetailDto? Session(string project, string session);
    ActivityPageDto? Activity(string project, long after, int limit, string? session);
    TimelineDto? Timeline(string project, TimeSpan range);
    ComponentMapDto? Map(string project);
    FilePageDto? Files(string project, string prefix, int offset, int limit);
    FileChangesDto? Changes(string project, int limit);
    GitDetailDto? Git(string project);
    Task<ChangeAnalysisDto?> AnalysisAsync(string project, string? against, CancellationToken cancellationToken) => Task.FromResult<ChangeAnalysisDto?>(null);
    Task<ConflictReportDto?> ConflictsAsync(string project, CancellationToken cancellationToken) => Task.FromResult<ConflictReportDto?>(null);
    MetricsDto? Metrics(string project, string? session) => null;
    EvidencePageDto? Evidence(string project, string? commit, string? task, long before, int limit) => null;
    GateDto? Gate(string project, string? commit, string? task) => null;
    CoordinationDto? Coordination(string project) => null;
    SessionExport? Export(string project, string? session);
    bool Delete(string project, string session);
    /// <summary>Accepts one provider-neutral event. The error is a stable code.</summary>
    (IngestResult Result, string? Error) Ingest(string project, ReadOnlyMemory<byte> utf8);
}
