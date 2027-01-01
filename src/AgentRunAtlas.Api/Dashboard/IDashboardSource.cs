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
    ComponentMapDto? Map(string project);
    FilePageDto? Files(string project, string prefix, int offset, int limit);
    FileChangesDto? Changes(string project, int limit);
    GitDetailDto? Git(string project);
    SessionExport? Export(string project, string? session);
    bool Delete(string project, string session);
    /// <summary>Accepts one provider-neutral event. The error is a stable code.</summary>
    (IngestResult Result, string? Error) Ingest(string project, ReadOnlyMemory<byte> utf8);
}
