using System.Collections.Concurrent;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;

namespace AgentRunAtlas.Api.Dashboard;

/// <summary>Sends only "this project reached this sequence". Clients then read committed data
/// through the snapshot and activity endpoints, so a lost notice never loses data.</summary>
public sealed class DashboardHub(DashboardNotifier notifier) : Hub
{
    public const int MaxConnections = 32;
    public override Task OnConnectedAsync()
    {
        if (!notifier.Add(Context))
            Context.Abort();
        return base.OnConnectedAsync();
    }
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        notifier.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

public sealed class DashboardNotifier(IDashboardSource source, DashboardAccess access, IHubContext<DashboardHub> hub) : BackgroundService
{
    private sealed class Client(HubCallerContext context)
    {
        public HubCallerContext Context { get; } = context;
        public ConcurrentDictionary<string, long> Pending { get; } = new(StringComparer.Ordinal);
        public Task Sending { get; set; } = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, Client> clients = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim signal = new(0, 1);

    internal bool Add(HubCallerContext context)
    {
        if (clients.Count >= DashboardHub.MaxConnections || access.Resolve(context.GetHttpContext())?.Rights.HasFlag(AccessRights.Read) != true)
            return false;
        return clients.TryAdd(context.ConnectionId, new(context));
    }
    internal void Remove(string connection) => clients.TryRemove(connection, out _);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        source.Changed += OnChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // The timeout also closes connections whose credential expired or was revoked.
                await signal.WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
                foreach (var (id, client) in clients)
                {
                    var session = access.Resolve(client.Context.GetHttpContext());
                    if (session is null)
                    {
                        Remove(id);
                        client.Context.Abort();
                        continue;
                    }
                    // One send in flight per client. Later changes replace the pending sequence, so a
                    // slow client costs a bounded amount of memory and still reaches the last state.
                    if (!client.Sending.IsCompleted || client.Pending.IsEmpty)
                        continue;
                    var batch = client.Pending.ToArray();
                    foreach (var change in batch)
                        client.Pending.TryRemove(change);
                    var visible = batch.Where(c => session.Allows(AccessRights.Read, c.Key)).Select(c => new ProjectChange(c.Key, c.Value)).ToArray();
                    if (visible.Length != 0)
                        client.Sending = SendAsync(id, visible, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { source.Changed -= OnChanged; }
    }

    private async Task SendAsync(string connection, ProjectChange[] changes, CancellationToken cancellationToken)
    {
        try
        { await hub.Clients.Client(connection).SendAsync("changed", changes, cancellationToken); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        { Remove(connection); }
        Wake();
    }
    private void OnChanged(ProjectChange change)
    {
        foreach (var client in clients.Values)
            client.Pending.AddOrUpdate(change.ProjectId, change.Sequence, (_, old) => Math.Max(old, change.Sequence));
        Wake();
    }
    private void Wake()
    {
        try
        { signal.Release(); }
        catch (SemaphoreFullException) { }
    }
}
