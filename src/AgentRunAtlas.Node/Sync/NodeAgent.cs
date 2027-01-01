using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Node.Sync;

/// <summary>The stored activity of this host. It is already durable, so it is also the outbox: nothing
/// is copied or queued for sending, and a restart continues from the hub's position.</summary>
public interface IActivityOutbox
{
    ProjectSummaryDto? Summary(Guid project);
    MonitorActivityPage? ReadActivity(Guid project, long after, int limit);
}

public sealed record NodeTiming
{
    public TimeSpan Heartbeat { get; init; } = NodeProtocol.HeartbeatInterval;
    public TimeSpan Sync { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MinBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan KeyLifetime { get; init; } = TimeSpan.FromDays(30);
}

public sealed record NodeProjectStatus(Guid ProjectId, long Acknowledged, long High, string? Problem);
/// <param name="State">notJoined, connecting, waitingForApproval, connected, retrying or rejected.</param>
public sealed record NodeAgentStatus(string State, DateTimeOffset? LastContactAt, string? Error, double? ClockSkewSeconds, IReadOnlyList<NodeProjectStatus> Projects)
{
    public static readonly NodeAgentStatus NotJoined = new("notJoined", null, null, null, []);
}

/// <summary>Sends heartbeats and activity to the hub. Delivery is at least once and the hub applies each
/// event once. A failure never reaches local monitoring; it only delays the next attempt.</summary>
public sealed class NodeAgent : IAsyncDisposable
{
    private readonly IActivityOutbox outbox;
    private readonly TimeProvider clock;
    private readonly NodeTiming timing;
    private readonly Action<NodeMembership> save;
    private readonly HubConnection hub;
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<Guid, NodeProjectStatus> projects = [];
    private readonly object gate = new();
    private readonly Task loop;
    private readonly string instance = Guid.NewGuid().ToString("N");
    private NodeMembership settings;
    private NodeAgentStatus status = new("connecting", null, null, null, []);

    private NodeAgent(NodeMembership settings, IActivityOutbox outbox, TimeProvider clock, NodeTiming timing, Action<NodeMembership> save)
    {
        (this.settings, this.outbox, this.clock, this.timing, this.save) = (settings, outbox, clock, timing, save);
        hub = new(settings.Hub, settings.Pin);
        loop = Task.Run(() => RunAsync(stop.Token));
    }
    public static NodeAgent Start(NodeMembership settings, IActivityOutbox outbox, TimeProvider clock, NodeTiming timing, Action<NodeMembership> save) => new(settings, outbox, clock, timing, save);

    public NodeMembership Settings { get { lock (gate) return settings; } }
    public NodeAgentStatus Status { get { lock (gate) return status with { Projects = [.. projects.Values] }; } }

    /// <summary>Applies a changed list of shared projects and a requested key change. Events that the
    /// hub already has stay there.</summary>
    public void Refresh(NodeMembership saved)
    {
        lock (gate)
        {
            settings = settings with { Shared = saved.Shared, KeyCreatedAt = settings.PrivateKey.AsSpan().SequenceEqual(saved.PrivateKey) ? saved.KeyCreatedAt : settings.KeyCreatedAt };
            foreach (var removed in projects.Keys.Where(p => !saved.Shared.Contains(p)).ToArray())
                projects.Remove(removed);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        int failures = 0;
        long nextHeartbeat = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                if (Environment.TickCount64 >= nextHeartbeat)
                {
                    await HeartbeatAsync(cancellationToken);
                    nextHeartbeat = Environment.TickCount64 + (long)timing.Heartbeat.TotalMilliseconds;
                    if (clock.GetUtcNow() - Settings.KeyCreatedAt > timing.KeyLifetime)
                        await RotateAsync(cancellationToken);
                }
                var more = await SyncAsync(cancellationToken);
                failures = 0;
                wait = more ? TimeSpan.Zero : timing.Sync;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (HubException ex)
            {
                failures = Math.Min(failures + 1, 16);
                nextHeartbeat = 0;
                var delay = TimeSpan.FromTicks(Math.Min(timing.MaxBackoff.Ticks, timing.MinBackoff.Ticks << failures - 1));
                // Random spread stops many nodes from returning in the same moment after an outage.
                wait = ex.RetryAfter > delay ? ex.RetryAfter.Value : delay * (0.5 + Random.Shared.NextDouble() / 2);
                lock (gate)
                    status = status with { State = ex.Code switch { "node-pending" => "waitingForApproval", "node-revoked" or "node-unknown" or "duplicate-identity" or "untrusted-hub" => "rejected", _ => "retrying" }, Error = ex.Message };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A defect or a full disk here must not end the host. It stays visible in the status.
                failures = Math.Min(failures + 1, 16);
                wait = timing.MaxBackoff;
                lock (gate)
                    status = status with { State = "retrying", Error = $"An internal step failed ({ex.GetType().Name})." };
            }
            try
            { await Task.Delay(wait, cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<T> SendAsync<T>(string target, object body, CancellationToken cancellationToken) where T : class
    {
        var current = Settings;
        try
        { return await SendAsync<T>(current.PrivateKey, current.NodeId, target, body, cancellationToken); }
        catch (HubException ex) when (ex.Code == "invalid-signature" && current.PendingKey is { } pending)
        {
            // The hub accepted a rotation whose answer was lost. The pending key is the valid one.
            var result = await SendAsync<T>(pending, current.NodeId, target, body, cancellationToken);
            Update(s => s with { PrivateKey = pending, PendingKey = null, KeyCreatedAt = clock.GetUtcNow() });
            return result;
        }
    }
    private async Task<T> SendAsync<T>(byte[] privateKey, string node, string target, object body, CancellationToken cancellationToken) where T : class
    {
        using var key = NodeMembership.Import(privateKey);
        return await hub.SendAsync<T>(target, body, key, node, clock, cancellationToken);
    }
    private void Update(Func<NodeMembership, NodeMembership> change)
    {
        NodeMembership next;
        lock (gate)
            next = settings = change(settings);
        save(next);
    }

    private async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        var reports = new List<NodeProjectReport>();
        foreach (var project in Settings.Shared.Take(NodeProtocol.MaxProjects))
            if (outbox.Summary(project) is { } summary && outbox.ReadActivity(project, 0, 1) is { } page)
                // Details of a source can name local paths, so only its state leaves this computer.
                reports.Add(new(summary with { Sources = [.. summary.Sources.Select(s => s with { Detail = null })], Plan = null }, page.Floor, page.HighWatermark));
        var response = await SendAsync<HeartbeatResponse>(NodeProtocol.Heartbeat, new HeartbeatRequest(NodeProtocol.Version, AgentVersion, instance, reports), cancellationToken);
        var now = clock.GetUtcNow();
        lock (gate)
        {
            foreach (var position in response.Projects)
                if (Guid.TryParse(position.ProjectId, out var id) && reports.FirstOrDefault(r => r.Summary.Id == position.ProjectId) is { } report)
                    projects[id] = new(id, position.Acknowledged, report.High, position.Problem);
            status = status with { State = "connected", LastContactAt = now, Error = null, ClockSkewSeconds = Math.Round((now - response.HubTime).TotalSeconds, 1) };
        }
    }

    /// <summary>Sends one batch for each project, so a large project cannot hold back a small one.</summary>
    private async Task<bool> SyncAsync(CancellationToken cancellationToken)
    {
        NodeProjectStatus[] current;
        lock (gate)
            current = [.. projects.Values];
        bool more = false;
        foreach (var project in current)
        {
            if (project.Problem is not null || outbox.ReadActivity(project.ProjectId, project.Acknowledged, NodeProtocol.MaxBatch) is not { } page)
                continue;
            if (page.HighWatermark <= project.Acknowledged)
            {
                Set(project with { High = page.HighWatermark });
                continue;
            }
            var floor = Math.Max(page.Floor, project.Acknowledged);
            var request = new SyncRequest(instance, project.Acknowledged, floor, Math.Max(page.Next, floor), [.. page.Entries.Select(e => new SyncItem(e.Sequence, e.Activity))]);
            try
            {
                var response = await SendAsync<SyncResponse>(NodeProtocol.Events(project.ProjectId.ToString("D")), request, cancellationToken);
                if (response.Acknowledged < project.Acknowledged || response.Acknowledged > request.Through)
                    throw new HubException("invalid-response", "The hub acknowledged events that were not sent.");
                Set(project with { Acknowledged = response.Acknowledged, High = page.HighWatermark });
                lock (gate)
                    status = status with { LastContactAt = clock.GetUtcNow() };
                more |= response.Acknowledged < page.HighWatermark;
            }
            catch (HubException ex) when (ex.Code is "events-rejected" or "project-not-accepted")
            {
                // Only this project is affected. The next heartbeat reports its position and problem again.
                Set(project with { Problem = ex.Code });
            }
        }
        return more;
        void Set(NodeProjectStatus value)
        {
            lock (gate)
                if (projects.ContainsKey(value.ProjectId))
                    projects[value.ProjectId] = value;
        }
    }

    private async Task RotateAsync(CancellationToken cancellationToken)
    {
        // The new key is saved before the hub sees it, so no moment exists in which the only valid key is lost.
        var next = Settings.PendingKey ?? NodeMembership.NewKey();
        Update(s => s with { PendingKey = next });
        using var key = NodeMembership.Import(next);
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var proof = Convert.ToBase64String(key.SignData(System.Text.Encoding.UTF8.GetBytes(RotationText(Settings.NodeId, publicKey)), System.Security.Cryptography.HashAlgorithmName.SHA256));
        await SendAsync<SyncResponse>(NodeProtocol.Rotate, new RotateRequest(publicKey, proof), cancellationToken);
        Update(s => s with { PrivateKey = next, PendingKey = null, KeyCreatedAt = clock.GetUtcNow() });
    }
    public static string RotationText(string node, string publicKey) => $"atlas-node-rotate-v1\n{node}\n{publicKey}";

    private static string AgentVersion { get; } = typeof(NodeAgent).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await loop;
        hub.Dispose();
        stop.Dispose();
    }
}
