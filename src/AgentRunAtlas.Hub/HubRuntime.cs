using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host.Insights;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Hub.Auth;
using AgentRunAtlas.Hub.Health;
using AgentRunAtlas.Hub.Ingestion;
using AgentRunAtlas.Node;

namespace AgentRunAtlas.Hub;

public sealed record HubOptions
{
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(15);
    public int RetentionDays { get; init; } = 90;
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>Everything that the hub knows, in the same read contract as a local host. File names, plans
/// and repository details stay on the nodes, so those views do not exist here.</summary>
public sealed class HubRuntime : IDashboardSource, IDisposable
{
    private sealed class Contact
    {
        public DateTimeOffset? At;
        public double? SkewSeconds;
        public string? Instance;
        public readonly HashSet<string> Retired = new(StringComparer.Ordinal);
        public DateTimeOffset? DuplicateAt;
    }

    private const int MaxListedSessions = 200;
    private readonly AtlasState state;
    private readonly HubOptions options;
    private readonly string instanceId;
    private readonly ConcurrentDictionary<string, HubProject> projects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Contact> contacts = new(StringComparer.Ordinal);
    private readonly object projectGate = new();
    private readonly Timer retention;
    public NodeRegistry Registry { get; }
    public DateTimeOffset StartedAt { get; }
    public TimeProvider Clock => options.Clock;
    public event Action<ProjectChange>? Changed;

    public HubRuntime(AtlasState state, HubOptions options, string instanceId)
    {
        (this.state, this.options, this.instanceId) = (state, options, instanceId);
        Registry = new(state, options.Clock);
        StartedAt = options.Clock.GetUtcNow();
        foreach (var record in Registry.Projects())
            projects[record.Id] = new(state, Registry, record);
        retention = new(_ => ApplyRetention(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
    }

    /// <summary>Records signed contact. False means that an earlier process of the same identity came
    /// back, which happens only when two computers use one identity.</summary>
    public bool Contacted(RegisteredNode node, string instance, DateTimeOffset sentAt)
    {
        var contact = contacts.GetOrAdd(node.Id, _ => new());
        var now = options.Clock.GetUtcNow();
        lock (contact)
        {
            if (contact.Retired.Contains(instance))
            {
                contact.DuplicateAt = now;
                return false;
            }
            if (contact.Instance is { } old && old != instance)
            {
                if (contact.Retired.Count >= 64)
                    contact.Retired.Clear();
                contact.Retired.Add(old);
            }
            (contact.Instance, contact.At, contact.SkewSeconds) = (instance, now, Math.Round((sentAt - now).TotalSeconds, 1));
            return true;
        }
    }

    public IReadOnlyList<ProjectPosition> Report(RegisteredNode node, IReadOnlyList<NodeProjectReport> reports)
    {
        var positions = new List<ProjectPosition>();
        foreach (var report in reports)
        {
            var id = report.Summary.Id;
            HubProject? project;
            lock (projectGate)
                if (!projects.TryGetValue(id, out project) && projects.Count < NodeRegistry.MaxProjects)
                {
                    var record = new HubProjectRecord(id, node.Device, node.Id, 0, report.High, 0, report.Summary);
                    Registry.Save(record);
                    projects[id] = project = new(state, Registry, record);
                }
            // The first device that reports a project owns it. Another device cannot read or extend it.
            if (project is null || project.Record.Device != node.Device)
            {
                positions.Add(new(id, 0, "project-not-accepted"));
                continue;
            }
            var problem = project.Report(node.Id, report);
            positions.Add(new(id, project.Record.Acknowledged, problem));
            Notify(project);
        }
        return positions;
    }

    /// <returns>The committed position, or null when this node does not own the project.</returns>
    public long? Apply(RegisteredNode node, string projectId, SyncRequest request, CancellationToken cancellationToken)
    {
        if (!projects.TryGetValue(projectId, out var project) || project.Record.Device != node.Device)
            return null;
        var acknowledged = project.Apply(request, cancellationToken);
        Notify(project);
        return acknowledged;
    }
    private void Notify(HubProject project) => Changed?.Invoke(new(project.Record.Id, project.Capture().Sequence));

    /// <summary>Deletes a project here. Its node sends it again only if it is still shared there.</summary>
    public bool Forget(string id)
    {
        lock (projectGate)
        {
            if (!projects.TryRemove(id, out var project))
                return false;
            project.Dispose();
            Registry.Forget(id);
            state.DeleteProjectData(AtlasId.Parse(id));
        }
        Changed?.Invoke(new(id, 0));
        return true;
    }

    private void ApplyRetention()
    {
        var limit = options.Clock.GetUtcNow() - TimeSpan.FromDays(options.RetentionDays);
        foreach (var project in projects.Values)
            try
            {
                foreach (var session in project.Capture().Sessions.Where(s => s.LastObservedAt < limit))
                    project.Delete(session.Session, permanent: false);
            }
            // Retention runs again in an hour. A timer exception would end the process.
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or InvalidDataException or IOException) { }
    }

    public HostStatusDto Status()
    {
        var now = options.Clock.GetUtcNow();
        var all = projects.Values.ToArray();
        var summaries = all.Select(p => Summary(p, now)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
        var nodes = Registry.Nodes().Where(n => n.State == NodeState.Approved).Select(n => Health(n, [.. all.Where(p => p.Record.Node == n.Id)], now))
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new("AgentRunAtlas", LocalRuntime.Version, DashboardContract.Version, "hub", instanceId, RuntimeInformation.RuntimeIdentifier, StartedAt, now, summaries, nodes);
    }

    private NodeDto Health(RegisteredNode node, HubProject[] owned, DateTimeOffset now)
    {
        DateTimeOffset? at = null, duplicate = null;
        double? skew = null;
        if (contacts.TryGetValue(node.Id, out var contact))
            lock (contact)
                (at, duplicate, skew) = (contact.At, contact.DuplicateAt, contact.SkewSeconds);
        var records = owned.Select(p => p.Record).ToArray();
        long lag = records.Sum(r => Math.Max(0, r.High - r.Acknowledged));
        var problems = new List<string>();
        if (now - duplicate < TimeSpan.FromMinutes(10))
            problems.Add("Two computers use this node's identity; revoke it and join again on each computer");
        if (owned.Any(p => p.Problem == "node-history-behind"))
            problems.Add("A project's history on the node was reset; run `agentrunatlas hub forget PROJECT` to receive it again");
        if (owned.Any(p => p.Problem == "events-rejected"))
            problems.Add("The hub refused events of a project");
        problems.AddRange(records.SelectMany(r => r.Summary.Sources.Where(s => s.State == "error").Select(s => $"{r.Summary.Name}: source {s.Source} reports an error")).Take(5));
        var (health, reasons) = NodeHealth.Evaluate(new(StartedAt, at, node.LastSeenAt, skew, lag, records.Sum(r => r.Gaps), problems), now);
        return new(node.Id, node.Name, health, at ?? node.LastSeenAt, owned.SelectMany(p => p.Capture().Sessions).Max(s => s.LastObservedAt), skew,
            records.Sum(r => r.Acknowledged), records.Sum(r => r.High), lag, records.Sum(r => r.Gaps), node.Version, reasons);
    }

    private SessionDto[] Sessions(HubProject project, DateTimeOffset now) => [.. project.Capture().Sessions.Select(s => DashboardMapper.Session(s, now, options.StaleAfter, _ => null))
        .OrderByDescending(s => s.LastActivityAt).ThenBy(s => s.Id, StringComparer.Ordinal)];
    private ProjectSummaryDto Summary(HubProject project, DateTimeOffset now) => Summary(project, Sessions(project, now));
    private static ProjectSummaryDto Summary(HubProject project, SessionDto[] sessions)
    {
        var record = project.Record;
        // Counts come from events that are committed here, never from the node's own claim.
        return new(record.Id, record.Summary.Name, record.Node, project.Capture().Sequence, DashboardMapper.Counts(sessions), sessions.Max(s => s.LastActivityAt), record.Summary.Sources, record.Summary.Git, null);
    }

    private HubProject? Find(string project) => projects.GetValueOrDefault(project);
    public ProjectSnapshotDto? Snapshot(string project)
    {
        if (Find(project) is not { } found)
            return null;
        var all = Sessions(found, options.Clock.GetUtcNow());
        return new(Summary(found, all), found.Capture().Sequence, [.. all.Take(MaxListedSessions)], Math.Max(0, all.Length - MaxListedSessions));
    }
    public SessionDetailDto? Session(string project, string session) => Find(project) is { } found && found.Find(session) is { } key && found.State(key) is { } value
        ? DashboardMapper.Detail(value, options.Clock.GetUtcNow(), options.StaleAfter, _ => null) : null;
    public ActivityPageDto? Activity(string project, long after, int limit, string? session)
    {
        if (Find(project) is not { } found)
            return null;
        SessionKey? key = null;
        return session is not null && (key = found.Find(session)) is null ? null : DashboardMapper.Activity(found.Store.ReadActivity(after, limit, key), after, _ => null, (owner, id) => DashboardMapper.Call(found.State(owner), id));
    }
    public TimelineDto? Timeline(string project, TimeSpan range) => Find(project) is { } found
        ? DashboardMapper.Timeline(found.Capture().Sessions, options.Clock.GetUtcNow(), range, options.StaleAfter) : null;
    public ComponentMapDto? Map(string project) => null;
    public FilePageDto? Files(string project, string prefix, int offset, int limit) => null;
    public FileChangesDto? Changes(string project, int limit) => null;
    public GitDetailDto? Git(string project) => null;
    public MetricsDto? Metrics(string project, string? session)
    {
        if (Find(project) is not { } found)
            return null;
        SessionKey? key = null;
        return session is not null && (key = found.Find(session)) is null ? null : InsightMapper.Metrics(found.Store, key, found.Capture().Sequence);
    }
    public SessionExport? Export(string project, string? session)
    {
        if (Find(project) is not { } found)
            return null;
        SessionKey? key = null;
        return session is not null && (key = found.Find(session)) is null ? null : SessionExporter.Create(found.Store, project,
            [.. found.Capture().Sessions.Where(s => key is null || s.Session == key)], key, options.Clock.GetUtcNow(), options.StaleAfter);
    }
    public bool Delete(string project, string session)
    {
        if (Find(project) is not { } found || found.Find(session) is not { } key || !found.Delete(key, permanent: true))
            return false;
        Notify(found);
        return true;
    }
    public (IngestResult Result, string? Error) Ingest(string project, ReadOnlyMemory<byte> utf8) => (IngestResult.UnknownProject, null);

    public void Dispose()
    {
        retention.Dispose();
        foreach (var project in projects.Values)
            project.Dispose();
    }
}
