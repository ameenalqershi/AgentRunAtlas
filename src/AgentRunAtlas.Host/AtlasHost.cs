using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Node;
using AgentRunAtlas.Node.Sync;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AgentRunAtlas.Host;

/// <summary>The one local host of a state directory: monitoring, the loopback dashboard and, when this
/// computer joined a hub, the outgoing connection to it.</summary>
public sealed class AtlasHost : IAsyncDisposable
{
    public const int DefaultPort = 47820;
    private readonly FileStream hostLock;
    private readonly DashboardServer server;
    private readonly AtlasState state;
    private readonly RuntimeOptions options;
    private readonly SemaphoreSlim nodeGate = new(1, 1);
    private NodeAgent? agent;
    private int disposed;
    public LocalRuntime Runtime { get; }
    public HostDescriptor Descriptor => server.Descriptor;
    public Task StopRequested => server.StopRequested;

    private AtlasHost(AtlasState state, RuntimeOptions options, FileStream hostLock, LocalRuntime runtime, DashboardServer server) =>
        (this.state, this.options, this.hostLock, Runtime, this.server) = (state, options, hostLock, runtime, server);

    /// <param name="port">A port that the caller requires, or null to prefer <see cref="DefaultPort"/>
    /// and use any free port when it is taken.</param>
    public static async Task<AtlasHost> StartAsync(AtlasState state, RuntimeOptions? options = null, int? port = null, CancellationToken cancellationToken = default, Uri? publicOrigin = null)
    {
        options ??= new();
        var hostLock = state.TryLock() ?? throw new AtlasException("already-running", "A host is already running for this state directory. Use `agentrunatlas status` or `agentrunatlas open`.");
        LocalRuntime? runtime = null;
        DashboardServer? server = null;
        AtlasHost? host = null;
        try
        {
            var instance = Guid.NewGuid().ToString("N");
            runtime = new LocalRuntime(state, options, instance);
            server = await DashboardServer.StartAsync(state, runtime, instance, options.Clock, DefaultPort, port, publicOrigin, (control, s) =>
            {
                control.MapPost("/reload", async () =>
                {
                    await host!.ReloadAsync();
                    return Results.NoContent();
                });
                control.MapPost("/token", (string project, int? minutes) => runtime.Find(project) is null ? DashboardEndpoints.Problem(404, "not-found", "Not found.") :
                    minutes is < 1 or > 720 ? DashboardEndpoints.Problem(400, "invalid-range", "Choose 1 to 720 minutes.") :
                    Results.Ok(new { token = s.Access.Issue(AccessRights.Ingest, project, TimeSpan.FromMinutes(minutes ?? 60)).Token }));
                control.MapPost("/changed", (string project) =>
                {
                    runtime.Find(project)?.Touch();
                    return Results.NoContent();
                });
                control.MapGet("/node", () => Results.Ok(host!.agent?.Status ?? NodeAgentStatus.NotJoined));
            }, cancellationToken);
            host = new(state, options, hostLock, runtime, server);
            await host.ReloadAsync();
            server.Publish();
            return host;
        }
        catch
        {
            if (server is not null)
                await server.DisposeAsync();
            if (runtime is not null)
                await runtime.DisposeAsync();
            await hostLock.DisposeAsync();
            throw;
        }
    }

    /// <summary>Applies the saved projects and hub membership.</summary>
    private async Task ReloadAsync()
    {
        await nodeGate.WaitAsync();
        try
        {
            await Runtime.ReconcileAsync(state.Registry.Read());
            var settings = NodeSettings.Read(state);
            if (agent is not null && (settings is null || !agent.Settings.SameMembership(settings)))
            {
                await agent.DisposeAsync();
                agent = null;
            }
            if (settings is not null)
            {
                if (agent is null)
                    agent = NodeAgent.Start(settings, Runtime, options.Clock, options.Node, updated => NodeSettings.Update(state, current =>
                        current?.NodeId == updated.NodeId ? current with { PrivateKey = updated.PrivateKey, PendingKey = updated.PendingKey, KeyCreatedAt = updated.KeyCreatedAt } : current));
                else
                    agent.Refresh(settings);
            }
        }
        finally { nodeGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        { await server.DisposeAsync(); }
        finally
        {
            if (agent is not null)
                await agent.DisposeAsync();
            await Runtime.DisposeAsync();
            await hostLock.DisposeAsync();
        }
    }
}
