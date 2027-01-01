using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Node.Sync;

namespace AgentRunAtlas.Host.Monitoring;

/// <summary>All approved projects of one host process.</summary>
public sealed class LocalRuntime(AtlasState state, RuntimeOptions options, string instanceId) : IDashboardSource, IActivityOutbox, IAsyncDisposable
{
    public static string Version { get; } = typeof(LocalRuntime).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    private readonly ConcurrentDictionary<string, ProjectRuntime> projects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (ProjectRegistration Project, string Reason)> unavailable = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim changes = new(1, 1);
    private readonly string? git = FindOnPath(OperatingSystem.IsWindows() ? "git.exe" : "git");
    public DateTimeOffset StartedAt { get; } = options.Clock.GetUtcNow();
    public string? GitExecutable => git;
    public event Action<ProjectChange>? Changed;

    /// <summary>Matches the running projects to the registry. A project that cannot start is
    /// reported and does not stop the others.</summary>
    public async Task ReconcileAsync(IReadOnlyCollection<ProjectRegistration> wanted)
    {
        await changes.WaitAsync();
        try
        {
            var registered = wanted.ToDictionary(p => p.Id.ToString("D"), StringComparer.Ordinal);
            foreach (var (id, runtime) in projects.ToArray())
                if (!registered.TryGetValue(id, out var next) || !Same(next, runtime.Registration))
                {
                    projects.TryRemove(id, out _);
                    runtime.Changed -= Forward;
                    await runtime.DisposeAsync();
                }
            unavailable.Clear();
            foreach (var (id, registration) in registered)
            {
                if (projects.ContainsKey(id))
                    continue;
                try
                {
                    if (!Directory.Exists(registration.Root))
                        throw new DirectoryNotFoundException();
                    var runtime = new ProjectRuntime(registration, state, options, git);
                    runtime.Changed += Forward;
                    projects[id] = runtime;
                    runtime.Start();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or PlatformNotSupportedException)
                {
                    unavailable[id] = (registration, ex switch
                    {
                        DirectoryNotFoundException => "The project directory no longer exists.",
                        Microsoft.Data.Sqlite.SqliteException or InvalidDataException => "The project's private database cannot be opened.",
                        _ => "The project directory cannot be opened safely."
                    });
                }
            }
        }
        finally { changes.Release(); }
        foreach (var id in wanted.Select(p => p.Id.ToString("D")))
            Forward(new(id, 0));
    }
    private static bool Same(ProjectRegistration a, ProjectRegistration b) => a.Name == b.Name && a.Root == b.Root && a.RetentionDays == b.RetentionDays && a.Logs.SequenceEqual(b.Logs);
    private void Forward(ProjectChange change) => Changed?.Invoke(change);

    public ProjectRuntime? Find(string project) => projects.GetValueOrDefault(project);

    ProjectSummaryDto? IActivityOutbox.Summary(Guid project) => Find(project.ToString("D"))?.Summary();
    MonitorActivityPage? IActivityOutbox.ReadActivity(Guid project, long after, int limit) => Find(project.ToString("D"))?.Store.ReadActivity(after, limit);

    public HostStatusDto Status() => new("AgentRunAtlas", Version, DashboardContract.Version, "local", instanceId, RuntimeInformation.RuntimeIdentifier, StartedAt, options.Clock.GetUtcNow(),
        [.. projects.Values.Select(p => p.Summary()).Concat(unavailable.Values.Select(u => new ProjectSummaryDto(u.Project.Id.ToString("D"), u.Project.Name, null, 0,
            new(0, 0, 0, 0, 0, 0), null, [new("project", "error", 0, options.Clock.GetUtcNow(), u.Reason)], null, null)))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal)], []);

    public ProjectSnapshotDto? Snapshot(string project) => Find(project)?.Snapshot();
    public SessionDetailDto? Session(string project, string session) => Find(project)?.Session(session);
    public ActivityPageDto? Activity(string project, long after, int limit, string? session) => Find(project)?.Activity(after, limit, session);
    public TimelineDto? Timeline(string project, TimeSpan range) => Find(project)?.Timeline(range);
    public ComponentMapDto? Map(string project) => Find(project)?.Map();
    public FilePageDto? Files(string project, string prefix, int offset, int limit) => Find(project)?.Files(prefix, offset, limit);
    public FileChangesDto? Changes(string project, int limit) => Find(project)?.Changes(limit);
    public GitDetailDto? Git(string project) => Find(project)?.Git();
    public async Task<ChangeAnalysisDto?> AnalysisAsync(string project, string? against, CancellationToken cancellationToken) => Find(project) is { } found ? await found.AnalysisAsync(against, cancellationToken) : null;
    public async Task<ConflictReportDto?> ConflictsAsync(string project, CancellationToken cancellationToken) => Find(project) is { } found ? await found.ConflictsAsync(cancellationToken) : null;
    public MetricsDto? Metrics(string project, string? session) => Find(project)?.Metrics(session);
    public EvidencePageDto? Evidence(string project, string? commit, string? task, long before, int limit) => Find(project)?.Evidence(commit, task, before, limit);
    public GateDto? Gate(string project, string? commit, string? task) => Find(project)?.Gate(commit, task);
    public CoordinationDto? Coordination(string project) => Find(project)?.Coordination();
    public SessionExport? Export(string project, string? session) => Find(project)?.Export(session);
    public bool Delete(string project, string session) => Find(project)?.Delete(session) ?? false;
    public (IngestResult Result, string? Error) Ingest(string project, ReadOnlyMemory<byte> utf8) => Find(project)?.Ingest(utf8) ?? (IngestResult.UnknownProject, null);

    /// <summary>First regular file with this name in an absolute PATH entry. The current directory and
    /// relative entries are ignored, so a monitored project cannot supply the program.</summary>
    public static string? FindOnPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Where(Path.IsPathFullyQualified).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    public async ValueTask DisposeAsync()
    {
        foreach (var runtime in projects.Values)
        {
            runtime.Changed -= Forward;
            await runtime.DisposeAsync();
        }
        projects.Clear();
        changes.Dispose();
    }
}
