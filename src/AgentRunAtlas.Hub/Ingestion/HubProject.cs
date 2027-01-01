using AgentRunAtlas.Domain;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Hub.Auth;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Node;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Hub.Ingestion;

/// <param name="Code">Stable problem code for the node.</param>
public sealed class RejectedBatchException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One synchronized project. Events are committed first and the project position after them.
/// A crash between the two makes the node send the batch again, and every session skips what it has.</summary>
public sealed class HubProject : IDisposable
{
    private const int MaxTool = 128, MaxPaths = 256;
    private readonly NodeRegistry registry;
    private readonly SessionMonitorStore store;
    private readonly object gate = new();
    private readonly Dictionary<SessionKey, SessionProjectionState> sessions;
    private readonly HashSet<string> deleted;
    private HubProjectRecord record;
    private long sequence;
    private string? problem;
    /// <summary>Lets a test stop between the commit of events and the commit of the position.</summary>
    internal Action? BeforePosition { get; set; }

    public HubProject(AtlasState state, NodeRegistry registry, HubProjectRecord record)
    {
        this.registry = registry;
        this.record = record;
        store = new(PrivateFiles.Reserve(Path.Combine(state.ProjectDirectory(AtlasId.Parse(record.Id)), "monitor.sqlite")), state.OwnerKey);
        var snapshot = store.ReadSnapshot();
        sessions = snapshot.Sessions.ToDictionary(s => s.Session);
        sequence = snapshot.Sequence;
        deleted = registry.DeletedSessions(record.Id).ToHashSet(StringComparer.Ordinal);
    }

    public SessionMonitorStore Store => store;
    public HubProjectRecord Record { get { lock (gate) return record; } }
    public string? Problem { get { lock (gate) return problem; } }
    public (SessionProjectionState[] Sessions, long Sequence) Capture()
    {
        lock (gate)
            return ([.. sessions.Values], sequence);
    }

    /// <summary>Applies a node's report. Returns a problem when this project cannot continue.</summary>
    public string? Report(string node, NodeProjectReport report)
    {
        lock (gate)
        {
            // A restored or recreated node database would reuse sequences that mean other events here.
            problem = report.High < record.Acknowledged ? "node-history-behind" : null;
            var next = record with { Node = node, High = report.High, Summary = report.Summary };
            if (!Same(record, next))
                registry.Save(next);
            record = next;
            return problem;
        }
    }
    private static bool Same(HubProjectRecord a, HubProjectRecord b) => a.Node == b.Node && a.High == b.High && a.Summary.Name == b.Summary.Name &&
        a.Summary.Git == b.Summary.Git && a.Summary.Sources.Select(s => (s.Source, s.State)).SequenceEqual(b.Summary.Sources.Select(s => (s.Source, s.State)));

    public long Apply(SyncRequest request, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (request.After != record.Acknowledged)
                throw new RejectedBatchException("position-mismatch", "The batch does not continue from the hub's position.");
            try
            { Validate(request); }
            catch (RejectedBatchException ex)
            {
                problem = ex.Code;
                throw;
            }
            foreach (var group in Group(request.Items.Where(i => !deleted.Contains(i.Activity.Session.SessionId.ToString()))))
            {
                var first = group[0].Activity;
                long position = store.ReadPosition(first.Session, first.Feed);
                var fresh = group.Where(i => i.Sequence > position).ToArray();
                if (fresh.Length == 0)
                    continue;
                try
                {
                    store.Apply(new(first.Session, first.Feed, position, fresh[^1].Sequence, [.. fresh.Select(i => i.Activity.Event)]), first.ObservedAt, first.Historical, cancellationToken);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException and not ObjectDisposedException)
                {
                    problem = "events-rejected";
                    throw new RejectedBatchException("events-rejected", "The hub cannot apply these events.");
                }
                sessions[first.Session] = store.ReadState(first.Session);
            }
            sequence = store.ReadActivity(long.MaxValue - 1, 1).HighWatermark;
            BeforePosition?.Invoke();
            var next = record with { Acknowledged = request.Through, High = Math.Max(record.High, request.Through), Gaps = record.Gaps + (request.Floor > request.After ? 1 : 0) };
            registry.Save(next);
            record = next;
            problem = null;
            return next.Acknowledged;
        }
    }

    private void Validate(SyncRequest request)
    {
        if (request.Items is null || request.Items.Count > NodeProtocol.MaxBatch || request.Floor < request.After || request.Through <= request.After || request.Through < request.Floor)
            throw new RejectedBatchException("events-rejected", "The batch range is invalid.");
        long previous = request.Floor;
        foreach (var item in request.Items)
        {
            if (item?.Activity is not { Session: { } session, Feed: not null, Event: { Id: not null } e } activity || item.Sequence <= previous || item.Sequence > request.Through ||
                !Enum.IsDefined(e.Signal) || activity.ObservedAt == default)
                throw new RejectedBatchException("events-rejected", "The batch contains an invalid event.");
            previous = item.Sequence;
            // Each identity must belong to the device and project of the signed request.
            if (new[] { session, e.Parent, e.ForkedFrom }.OfType<SessionKey>().Any(s => s.DeviceId.Value != record.Device || s.ProjectId.ToString() != record.Id))
                throw new RejectedBatchException("events-rejected", "An event belongs to another device or project.");
            if (e.Tool is { } tool && (tool.Length is 0 or > MaxTool || tool.Any(char.IsControl)) || e.Paths?.Count > MaxPaths)
                throw new RejectedBatchException("events-rejected", "An event exceeds its limits.");
        }
    }

    /// <summary>Neighbouring events that one transaction can commit.</summary>
    private static IEnumerable<List<SyncItem>> Group(IEnumerable<SyncItem> items)
    {
        List<SyncItem>? group = null;
        foreach (var item in items)
        {
            if (group is not null && group[0].Activity is var a && a.Session == item.Activity.Session && a.Feed == item.Activity.Feed &&
                a.ObservedAt == item.Activity.ObservedAt && a.Historical == item.Activity.Historical)
            {
                group.Add(item);
                continue;
            }
            if (group is not null)
                yield return group;
            group = [item];
        }
        if (group is not null)
            yield return group;
    }

    public SessionKey? Find(string session)
    {
        lock (gate)
            return Guid.TryParseExact(session, "D", out var id) ? sessions.Keys.FirstOrDefault(s => s.SessionId.Value == id) : null;
    }
    public SessionProjectionState? State(SessionKey session)
    {
        lock (gate)
            return sessions.GetValueOrDefault(session);
    }

    /// <summary>Deletes one session. A session that the owner deleted stays deleted when its node sends
    /// more events; a session that only expired can return.</summary>
    public bool Delete(SessionKey session, bool permanent)
    {
        lock (gate)
        {
            if (!sessions.Remove(session))
                return false;
            if (permanent)
            {
                deleted.Add(session.SessionId.ToString());
                registry.DeleteSession(record.Id, session.SessionId.ToString());
            }
            return store.Delete(session);
        }
    }
    public void Dispose()
    {
        lock (gate)
            store.Dispose();
    }
}
