using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.State;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace AgentRunAtlas.Hub;

/// <summary>Two separate servers: the loopback dashboard for the owner, and an HTTPS listener that only
/// accepts signed node requests.</summary>
public sealed class HubHost : IAsyncDisposable
{
    private readonly FileStream hostLock;
    private readonly DashboardServer dashboard;
    private readonly WebApplication listener;
    private readonly X509Certificate2 certificate;
    public HubRuntime Runtime { get; }
    public HostDescriptor Descriptor => dashboard.Descriptor;
    /// <summary>Address that the node listener is bound to.</summary>
    public IPEndPoint NodeEndpoint { get; }
    public string Pin { get; }
    public Task StopRequested => dashboard.StopRequested;

    private HubHost(FileStream hostLock, HubRuntime runtime, DashboardServer dashboard, WebApplication listener, X509Certificate2 certificate, IPEndPoint endpoint) =>
        (this.hostLock, Runtime, this.dashboard, this.listener, this.certificate, NodeEndpoint, Pin) = (hostLock, runtime, dashboard, listener, certificate, endpoint, HubSettings.Pin(certificate));

    public static async Task<HubHost> StartAsync(AtlasState state, HubSettings settings, HubOptions? options = null, int? port = null, Uri? publicOrigin = null, CancellationToken cancellationToken = default)
    {
        options ??= new() { RetentionDays = settings.RetentionDays };
        var endpoint = HubSettings.Endpoint(settings.Listen);
        var hostLock = state.TryLock() ?? throw new AtlasException("already-running", "A hub is already running for this state directory.");
        HubRuntime? runtime = null;
        DashboardServer? dashboard = null;
        WebApplication? listener = null;
        X509Certificate2? certificate = null;
        try
        {
            certificate = HubSettings.Certificate(state);
            var instance = Guid.NewGuid().ToString("N");
            runtime = new(state, options, instance);
            var source = runtime;
            dashboard = await DashboardServer.StartAsync(state, runtime, instance, options.Clock, HubSettings.DefaultDashboardPort, port, publicOrigin, (control, _) =>
                control.MapPost("/forget", (string project) => source.Forget(project) ? Results.NoContent() : DashboardEndpoints.Problem(404, "not-found", "Not found.")), cancellationToken);
            listener = Listener(endpoint, certificate);
            new NodeEndpoints(runtime).Map(listener);
            try
            { await listener.StartAsync(cancellationToken); }
            catch (IOException ex) { throw new AtlasException("port-in-use", $"The node listener cannot use {endpoint}: {ex.Message}", ex); }
            var bound = new Uri(listener.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            dashboard.Publish();
            return new(hostLock, runtime, dashboard, listener, certificate, new(endpoint.Address, bound.Port));
        }
        catch
        {
            if (listener is not null)
                await listener.DisposeAsync();
            if (dashboard is not null)
                await dashboard.DisposeAsync();
            runtime?.Dispose();
            certificate?.Dispose();
            await hostLock.DisposeAsync();
            throw;
        }
    }

    private static WebApplication Listener(IPEndPoint endpoint, X509Certificate2 certificate)
    {
        var builder = DashboardServer.CreateBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.UseKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxConcurrentConnections = 512;
            o.Limits.MaxConcurrentUpgradedConnections = 0;
            o.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            o.Limits.MaxRequestBodySize = Node.NodeProtocol.MaxBody;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            o.Limits.MinRequestBodyDataRate = new(240, TimeSpan.FromSeconds(5));
            o.Listen(endpoint, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.UseHttps(certificate, h =>
                {
                    h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    h.HandshakeTimeout = TimeSpan.FromSeconds(5);
                });
            });
        });
        return builder.Build();
    }

    public async ValueTask DisposeAsync()
    {
        try
        { await listener.StopAsync(); }
        finally
        {
            await listener.DisposeAsync();
            await dashboard.DisposeAsync();
            Runtime.Dispose();
            certificate.Dispose();
            await hostLock.DisposeAsync();
        }
    }
}
