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
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentRunAtlas.Host;

public sealed record LaunchResult(string Url);

/// <summary>The one local host of a state directory. It listens on IPv4 loopback only. Control routes
/// need proof that the caller can read the owner key; a browser session can never use them.</summary>
public sealed class AtlasHost : IAsyncDisposable
{
    public const int DefaultPort = 47820;
    private readonly WebApplication app;
    private readonly AtlasState state;
    private readonly FileStream hostLock;
    private readonly TaskCompletionSource stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int disposed;
    public LocalRuntime Runtime { get; }
    public AccessRegistry Access { get; }
    public HostDescriptor Descriptor { get; private set; } = null!;
    /// <summary>Completes when an authenticated local command asked this host to stop.</summary>
    public Task StopRequested => stopRequested.Task;

    private AtlasHost(WebApplication app, AtlasState state, FileStream hostLock, LocalRuntime runtime, AccessRegistry access) =>
        (this.app, this.state, this.hostLock, Runtime, Access) = (app, state, hostLock, runtime, access);

    /// <param name="port">A port that the caller requires, or null to prefer <see cref="DefaultPort"/>
    /// and use any free port when it is taken.</param>
    public static async Task<AtlasHost> StartAsync(AtlasState state, RuntimeOptions? options = null, int? port = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        var hostLock = state.TryLock() ?? throw new AtlasException("already-running", "A host is already running for this state directory. Use `atlas status` or `atlas open`.");
        LocalRuntime? runtime = null;
        AtlasHost? host = null;
        WebApplication? app = null;
        try
        {
            var instance = Guid.NewGuid().ToString("N");
            runtime = new LocalRuntime(state, options, instance);
            var registry = new AccessRegistry(options.Clock);
            var ownerKey = state.CopyOwnerKey();
            var access = new DashboardAccess(registry, proof => OwnerProof.Verify(ownerKey, instance, proof));
            Exception? failure = null;
            foreach (var candidate in port is { } required ? [required] : (int[])[DefaultPort, 0])
            {
                app = Build(runtime, access, candidate);
                host = new(app, state, hostLock, runtime, registry);
                host.Map(access);
                try
                {
                    await app.StartAsync(cancellationToken);
                    failure = null;
                    break;
                }
                catch (IOException ex) when (ex.InnerException is AddressInUseException or SocketException)
                {
                    failure = ex;
                    await app.DisposeAsync();
                    app = null;
                }
            }
            if (failure is not null)
                throw new AtlasException("port-in-use", $"Port {port} is already in use. Choose another port or omit --port.", failure);
            var address = new Uri(app!.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            if (address.Scheme != "http" || address.Host != "127.0.0.1")
                throw new InvalidOperationException("Unexpected listener.");
            Volatile.Write(ref host!.policy, new LocalRequestPolicy(address.Port));
            host.Descriptor = new(1, instance, address, Environment.ProcessId, options.Clock.GetUtcNow(), LocalRuntime.Version);
            await runtime.ReconcileAsync(state.Registry.Read());
            state.Publish(host.Descriptor);
            return host;
        }
        catch
        {
            if (app is not null)
                await app.DisposeAsync();
            if (runtime is not null)
                await runtime.DisposeAsync();
            await hostLock.DisposeAsync();
            throw;
        }
    }

    private LocalRequestPolicy? policy;

    private static WebApplication Build(LocalRuntime runtime, DashboardAccess access, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = "atlas" });
        // Ambient configuration must not add a listener, a hosting plug-in or forwarded headers.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true");
        builder.Logging.ClearProviders();
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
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
        builder.Services.AddDashboard(runtime, access);
        return builder.Build();
    }

    private void Map(DashboardAccess access)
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
                ? await next(invocation) : DashboardEndpoints.Problem(403, "owner-proof-required", "Use the atlas command on this computer."));
        control.MapPost("/launch", () => Results.Ok(new LaunchResult($"{Descriptor.Address}#launch={Access.IssueLaunchCode()}")));
        control.MapPost("/reload", async () =>
        {
            await Runtime.ReconcileAsync(state.Registry.Read());
            return Results.NoContent();
        });
        control.MapPost("/token", (string project, int? minutes) => Runtime.Find(project) is null ? DashboardEndpoints.Problem(404, "not-found", "Not found.") :
            minutes is < 1 or > 720 ? DashboardEndpoints.Problem(400, "invalid-range", "Choose 1 to 720 minutes.") :
            Results.Ok(new { token = Access.Issue(AccessRights.Ingest, project, TimeSpan.FromMinutes(minutes ?? 60)).Token }));
        control.MapPost("/stop", () =>
        {
            stopRequested.TrySetResult();
            return Results.Accepted();
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        { await app.StopAsync(); }
        finally
        {
            await app.DisposeAsync();
            await Runtime.DisposeAsync();
            state.Unpublish();
            await hostLock.DisposeAsync();
        }
    }
}
