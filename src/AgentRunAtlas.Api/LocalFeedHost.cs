using System.Net;
using AgentRunAtlas.Security;
using AgentRunAtlas.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentRunAtlas.Api;

/// <summary>Owner-composed read-only local API. No scope selector, control route,
/// public listener, query-string credential, or pre-commit publication.</summary>
public sealed class LocalFeedHost : IAsyncDisposable
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private readonly WebApplication app;
    private readonly FeedAccess access;
    public Uri Address { get; }
    private LocalFeedHost(WebApplication app, FeedAccess access, Uri address) =>
        (this.app, this.access, Address) = (app, access, address);

    public static async Task<LocalFeedHost> StartAsync(SqliteEventStore store, SourceScope scope,
        ReadAccessGrant grant, CancellationToken cancellationToken = default, TimeProvider? clock = null, TimeSpan? ackTimeout = null)
    {
        var access = new FeedAccess(store, scope, grant, clock, ackTimeout);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true");
        builder.Configuration["FORWARDEDHEADERS_ENABLED"] = "false";
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxConcurrentConnections = 32;
            o.Limits.MaxConcurrentUpgradedConnections = 16;
            o.Limits.MaxRequestHeadersTotalSize = 8192;
            o.Limits.MaxRequestHeaderCount = 32;
            o.Limits.MaxRequestBodySize = 16 * 1024;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1);
        });
        builder.Services.AddSingleton(access);
        builder.Services.AddSignalR(o =>
        {
            o.EnableDetailedErrors = false;
            o.MaximumReceiveMessageSize = 4096;
            o.MaximumParallelInvocationsPerClient = 2;
            o.StreamBufferCapacity = 2;
            o.ClientTimeoutInterval = TimeSpan.FromSeconds(20);
        });
        var app = builder.Build();
        LocalRequestPolicy? policy = null;
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            var rejection = AdmissionStatus(context, Volatile.Read(ref policy), access);
            if (rejection != 0)
            { context.Response.StatusCode = rejection; return; }
            await next(context);
        });
        app.MapGet("/snapshot", (HttpContext context, long? offset, int? limit, long? through) =>
            ReadSnapshot(context, access, offset, limit, through));
        app.MapHub<FeedHub>("/live", o =>
        {
            // Header credentials only. Browser clients must use long polling; no token in URL.
            o.Transports = HttpTransportType.WebSockets | HttpTransportType.LongPolling;
            o.ApplicationMaxBufferSize = 64 * 1024;
            o.TransportMaxBufferSize = 64 * 1024;
            o.TransportSendTimeout = TimeSpan.FromSeconds(10);
        });
        try
        {
            await app.StartAsync(cancellationToken);
            var uri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            ValidateListener(uri);
            Volatile.Write(ref policy, new LocalRequestPolicy(uri.Port));
            return new(app, access, uri);
        }
        catch { await app.DisposeAsync(); throw; }
    }
    internal static void ValidateListener(Uri uri)
    {
        if (uri.Scheme != "http" || uri.Host != "127.0.0.1")
            throw new InvalidOperationException("Unexpected listener.");
    }

    // Shared admission logic is independently testable during startup before the listener
    // policy is published, without weakening the actual loopback listener.
    internal static int AdmissionStatus(HttpContext context, LocalRequestPolicy? current, FeedAccess access)
    {
        var headers = context.Request.Headers;
        if (current is null)
            return 503;
        if (headers.Host.Count != 1 || headers.Origin.Count > 1 ||
            current.Evaluate(context.Connection.RemoteIpAddress, headers.Host.ToString(),
                headers.Origin.Count == 0 ? null : headers.Origin.ToString()) != LocalRequestDecision.Allowed)
            return 403;
        if (context.Request.Query.ContainsKey("access_token") || !access.Allows(access.Token(context)))
            return 401;
        return 0;
    }

    internal static IResult ReadSnapshot(HttpContext context, FeedAccess access, long? offset, int? limit, long? through)
    {
        try
        {
            var page = access.Feed.Read(offset ?? 0, limit ?? 32, through);
            return access.Allows(access.Token(context)) ? Results.Ok(page) : Results.Unauthorized();
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (InvalidDataException) { return Results.Conflict(); }
    }
    public async ValueTask DisposeAsync()
    {
        try
        { await app.StopAsync(); }
        finally { await app.DisposeAsync(); }
        // SignalR cancels a stream when its connection ends but does not wait for it. A read
        // may still hold the database, so the host is closed only when every stream has ended.
        await access.DrainAsync(DrainTimeout);
    }
}
