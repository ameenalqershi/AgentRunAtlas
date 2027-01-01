using System.Net;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentRunAtlas.Security;

/// <summary>Owner-invoked local transport composition, not a public grant issuance API.
/// The supplied grant is already authorized. The host never enables forwarded headers or
/// configuration-driven listeners, and does not log HTTP headers or bodies.</summary>
public sealed class LocalIngressHost : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly LocalMetadataEndpoint endpoint;
    public Uri Address { get; }
    private LocalIngressHost(WebApplication app, LocalMetadataEndpoint endpoint, Uri address)
        => (this.app, this.endpoint, Address) = (app, endpoint, address);
    public bool TryRead(out AgentEvent? value) => endpoint.TryRead(out value);

    public static async Task<LocalIngressHost> StartAsync(SourceAccessGrant grant, AtlasId device, AtlasId project,
        AgentProvider provider, AtlasId generation, int capacity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(generation);
        if (!Enum.IsDefined(provider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        if (capacity is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        // Remove environment/config-driven hosting URLs and Kestrel endpoint configuration.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true");
        builder.Configuration["FORWARDEDHEADERS_ENABLED"] = "false";
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.MaxRequestBodySize = EventJson.MaxBytes;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
            options.Limits.MaxRequestHeaderCount = 32;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        LocalMetadataEndpoint? endpoint = null;
        app.Run(context => DispatchAsync(context, Volatile.Read(ref endpoint)));
        try
        {
            await app.StartAsync(cancellationToken);
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            var address = new Uri(addresses.Single());
            ValidateListener(address);
            var ready = new LocalMetadataEndpoint(address.Port, grant, device, project, provider, generation, capacity);
            Volatile.Write(ref endpoint, ready);
            return new(app, ready, address);
        }
        catch { await app.DisposeAsync(); throw; }
    }

    internal static void ValidateListener(Uri address)
    {
        if (address.Scheme != "http" || address.Host != "127.0.0.1" || address.Port <= 0)
            throw new InvalidOperationException("Unexpected local listener.");
    }

    internal static async Task DispatchAsync(HttpContext context, LocalMetadataEndpoint? current)
    {
        if (current is null)
        { context.Response.StatusCode = 503; return; }
        if (context.Request.Path != "/ingest")
        { context.Response.StatusCode = 404; return; }
        await current.HandleAsync(context);
    }

    public async ValueTask DisposeAsync()
    {
        try
        { await app.StopAsync(); }
        finally { await app.DisposeAsync(); }
    }
}
