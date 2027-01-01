using System.Net;
using System.Net.Sockets;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentRunAtlas.Host;

public sealed record LaunchResult(string Url);

/// <summary>Serves the dashboard of a local host or a hub on IPv4 loopback only. Control routes need
/// proof that the caller can read the owner key; a browser session can never use them.</summary>
public sealed class DashboardServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly AtlasState state;
    private readonly Uri? publicOrigin;
    private readonly TaskCompletionSource stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LocalRequestPolicy? policy;
    public AccessRegistry Access { get; }
    public HostDescriptor Descriptor { get; private set; } = null!;
    /// <summary>Completes when an authenticated local command asked this process to stop.</summary>
    public Task StopRequested => stopRequested.Task;

    private DashboardServer(WebApplication app, AtlasState state, AccessRegistry access, Uri? publicOrigin) =>
        (this.app, this.state, Access, this.publicOrigin) = (app, state, access, publicOrigin);

    /// <param name="port">A port that the caller requires, or null to prefer <paramref name="preferredPort"/>
    /// and use any free port when it is taken.</param>
    public static async Task<DashboardServer> StartAsync(AtlasState state, IDashboardSource source, string instance, TimeProvider clock, int preferredPort, int? port,
        Uri? publicOrigin, Action<RouteGroupBuilder, DashboardServer>? control, CancellationToken cancellationToken)
    {
        if (publicOrigin is not null && !LocalRequestPolicy.IsPublicOrigin(publicOrigin))
            throw new AtlasException("public-origin-invalid", "--public-origin must be an https address without a path, for example https://atlas.example.net.");
        var registry = new AccessRegistry(clock);
        var ownerKey = state.CopyOwnerKey();
        var access = new DashboardAccess(registry, proof => OwnerProof.Verify(ownerKey, instance, proof));
        IOException? failure = null;
        foreach (var candidate in port is { } required ? [required] : (int[])[preferredPort, 0])
        {
            var app = Build(source, access, candidate);
            try
            {
                var server = new DashboardServer(app, state, registry, publicOrigin);
                server.Map(access, control);
                await app.StartAsync(cancellationToken);
                var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
                if (address.Scheme != "http" || address.Host != "127.0.0.1")
                    throw new InvalidOperationException("Unexpected listener.");
                server.Descriptor = new(1, instance, address, Environment.ProcessId, clock.GetUtcNow(), LocalRuntime.Version);
                Volatile.Write(ref server.policy, new(address.Port, publicOrigin));
                return server;
            }
            catch (IOException ex) when (ex.InnerException is AddressInUseException or SocketException)
            {
                failure = ex;
                await app.DisposeAsync();
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }
        throw new AtlasException("port-in-use", $"Port {port} is already in use. Choose another port or omit --port.", failure!);
    }

    /// <summary>Lets other commands find this process. Call it when the data source is ready.</summary>
    public void Publish() => state.Publish(Descriptor);

    private static WebApplication Build(IDashboardSource source, DashboardAccess access, int port)
    {
        var builder = CreateBuilder();
        builder.WebHost.UseKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxConcurrentConnections = 128;
            o.Limits.MaxConcurrentUpgradedConnections = 32;
            o.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            o.Limits.MaxRequestBodySize = 64 * 1024;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            o.Listen(IPAddress.Loopback, port, l => l.Protocols = HttpProtocols.Http1);
        });
        builder.Services.AddDashboard(source, access);
        return builder.Build();
    }

    /// <summary>Ambient configuration must not add a listener, a hosting plug-in or forwarded headers.</summary>
    public static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = "agentrunatlas" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true");
        builder.Logging.ClearProviders();
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
        return builder;
    }

    private void Map(DashboardAccess access, Action<RouteGroupBuilder, DashboardServer>? map)
    {
        app.Use(async (context, next) =>
        {
            var headers = context.Request.Headers;
            if (Volatile.Read(ref policy) is not { } current)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            // The Host and Origin checks stop a web page or a rebound name from reaching this API.
            if (headers.Host.Count != 1 || headers.Origin.Count > 1 || current.Evaluate(context.Connection.RemoteIpAddress, headers.Host.ToString(),
                headers.Origin.Count == 0 ? null : headers.Origin.ToString()) != LocalRequestDecision.Allowed)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context);
        });
        app.MapDashboard();
        var control = app.MapGroup("/control").AddEndpointFilter(async (invocation, next) =>
            access.Resolve(invocation.HttpContext)?.Rights.HasFlag(AccessRights.Control) == true
                ? await next(invocation) : DashboardEndpoints.Problem(403, "owner-proof-required", "Use the agentrunatlas command on this computer."));
        control.MapPost("/launch", () => Results.Ok(new LaunchResult($"{publicOrigin ?? Descriptor.Address}#launch={Access.IssueLaunchCode()}")));
        control.MapPost("/stop", () =>
        {
            stopRequested.TrySetResult();
            return Results.Accepted();
        });
        map?.Invoke(control, this);
    }

    public async ValueTask DisposeAsync()
    {
        try
        { await app.StopAsync(); }
        finally
        {
            await app.DisposeAsync();
            state.Unpublish();
        }
    }
}
