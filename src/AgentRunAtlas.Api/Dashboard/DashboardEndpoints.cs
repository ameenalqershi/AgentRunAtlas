using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentRunAtlas.Api.Panel;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AgentRunAtlas.Api.Dashboard;

public static class DashboardEndpoints
{
    public const string Prefix = "/api/v1";
    private const int MaxIngest = 8 * 1024;

    public static IServiceCollection AddDashboard(this IServiceCollection services, IDashboardSource source, DashboardAccess access)
    {
        services.AddSingleton(source);
        services.AddSingleton(access);
        services.AddSingleton<DashboardNotifier>();
        services.AddHostedService(p => p.GetRequiredService<DashboardNotifier>());
        services.Configure<JsonOptions>(o => Configure(o.SerializerOptions));
        services.AddSignalR(o =>
        {
            o.EnableDetailedErrors = false;
            o.MaximumReceiveMessageSize = 1024;
            o.MaximumParallelInvocationsPerClient = 1;
            o.ClientTimeoutInterval = TimeSpan.FromSeconds(40);
            o.KeepAliveInterval = TimeSpan.FromSeconds(15);
        });
        return services;
    }

    public static void Configure(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    }

    /// <summary>Maps the read API, the live notifier and the embedded web application. The caller has
    /// already rejected requests from an untrusted peer, host or origin.</summary>
    public static void MapDashboard(this WebApplication app)
    {
        var source = app.Services.GetRequiredService<IDashboardSource>();
        var access = app.Services.GetRequiredService<DashboardAccess>();
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            headers.CacheControl = "no-store";
            if (context.Request.Query.ContainsKey("access_token"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });

        var auth = app.MapGroup(Prefix + "/auth");
        auth.MapPost("/redeem", async (HttpContext context) =>
        {
            var request = await ReadAsync<CodeRequest>(context, 512);
            return access.Registry.Redeem(request?.Code, AccessRights.Read | AccessRights.Export | AccessRights.Delete) is { } issued
                ? Results.Ok(new { token = issued.Token, expiresAt = issued.Session.ExpiresAt, renewableUntil = issued.Session.RenewableUntil })
                : Problem(401, "invalid-code", "The link expired or was already used. Run `agentrunatlas open` for a new one.");
        });
        auth.MapPost("/renew", (HttpContext context) => access.Registry.Renew(DashboardAccess.BearerToken(context)) is { } session
            ? Results.Ok(new { expiresAt = session.ExpiresAt, renewableUntil = session.RenewableUntil }) : Unauthorized());
        auth.MapPost("/logout", (HttpContext context) => access.Registry.Revoke(DashboardAccess.BearerToken(context)) ? Results.NoContent() : Unauthorized());

        app.MapGet(Prefix + "/status", (HttpContext context) =>
        {
            if (access.Resolve(context) is not { } session || !session.Rights.HasFlag(AccessRights.Read))
                return Unauthorized();
            var status = source.Status();
            return Results.Ok(session.Project is null ? status : status with { Projects = [.. status.Projects.Where(p => p.Id == session.Project)], Nodes = [] });
        });

        var project = app.MapGroup(Prefix + "/projects/{project}");
        project.MapGet("/snapshot", (HttpContext c, string project) => Read(c, project, () => source.Snapshot(project)));
        project.MapGet("/sessions/{session}", (HttpContext c, string project, string session) => Read(c, project, () => source.Session(project, session)));
        project.MapGet("/activity", (HttpContext c, string project, long? after, int? limit, string? session) =>
            after < 0 || limit is < 1 or > 500 ? InvalidRange() : Read(c, project, () => source.Activity(project, after ?? 0, limit ?? 100, session)));
        project.MapGet("/timeline", (HttpContext c, string project, int? minutes) =>
            minutes is < 5 or > 1440 ? InvalidRange() : Read(c, project, () => source.Timeline(project, TimeSpan.FromMinutes(minutes ?? 60))));
        project.MapGet("/map", (HttpContext c, string project) => Read(c, project, () => source.Map(project)));
        project.MapGet("/files", (HttpContext c, string project, string? prefix, int? offset, int? limit) =>
            offset < 0 || limit is < 1 or > 500 || prefix?.Length > 4096 ? InvalidRange() : Read(c, project, () => source.Files(project, prefix ?? "", offset ?? 0, limit ?? 200)));
        project.MapGet("/changes", (HttpContext c, string project, int? limit) =>
            limit is < 1 or > 500 ? InvalidRange() : Read(c, project, () => source.Changes(project, limit ?? 100)));
        project.MapGet("/git", (HttpContext c, string project) => Read(c, project, () => source.Git(project)));
        project.MapGet("/analysis", (HttpContext c, string project, string? against) => against?.Length > 1024 ? Task.FromResult(InvalidRange()) : LoadAsync(c, project, () => source.AnalysisAsync(project, against, c.RequestAborted)));
        project.MapGet("/conflicts", (HttpContext c, string project) => LoadAsync(c, project, () => source.ConflictsAsync(project, c.RequestAborted)));
        project.MapGet("/metrics", (HttpContext c, string project, string? session) => Read(c, project, () => source.Metrics(project, session)));
        project.MapGet("/evidence", (HttpContext c, string project, string? commit, string? task, long? before, int? limit) =>
            before < 1 || limit is < 1 or > 500 ? InvalidRange() : Read(c, project, () => source.Evidence(project, commit, task, before ?? long.MaxValue, limit ?? 100)));
        project.MapGet("/gate", (HttpContext c, string project, string? commit, string? task) => Read(c, project, () => source.Gate(project, commit, task)));
        project.MapGet("/coordination", (HttpContext c, string project) => Read(c, project, () => source.Coordination(project)));
        project.MapGet("/panel", (HttpContext c, string project) => Read(c, project, () => source.Snapshot(project) is { } snapshot
            ? PanelFeed.Create(snapshot, source.Status().Now) : null));
        project.MapGet("/export", (HttpContext c, string project, string? session) =>
        {
            if (Authorize(c, project, AccessRights.Export) is { } denied)
                return denied;
            return source.Export(project, session) is { } export ? Results.File(export.Content, "application/json", export.FileName) : NotFound();
        });
        project.MapDelete("/sessions/{session}", (HttpContext c, string project, string session) =>
            Authorize(c, project, AccessRights.Delete) ?? (source.Delete(project, session) ? Results.NoContent() : NotFound()));
        project.MapPost("/events", async (HttpContext c, string project) =>
        {
            if (Authorize(c, project, AccessRights.Ingest) is { } denied)
                return denied;
            if (!c.Request.HasJsonContentType())
                return Problem(415, "json-required", "Send application/json.");
            if (await ReadBytesAsync(c, MaxIngest) is not { } body)
                return Problem(413, "payload-too-large", "An event must not exceed 8 KiB.");
            var (result, error) = source.Ingest(project, body);
            return error is not null ? Problem(400, error, "The event was rejected.") : result switch
            {
                IngestResult.Accepted => Results.Accepted(),
                IngestResult.Replayed => Results.Ok(),
                IngestResult.Conflict => Problem(409, "conflicting-event", "This event identifier was already used for a different event."),
                IngestResult.Capacity => Problem(507, "capacity", "The project's event store is full."),
                _ => NotFound()
            };
        });

        app.MapHub<DashboardHub>(Prefix + "/live", o =>
        {
            // Browsers cannot add a header to a WebSocket, so they use long polling.
            o.Transports = HttpTransportType.WebSockets | HttpTransportType.LongPolling;
            o.ApplicationMaxBufferSize = 4 * 1024;
            o.TransportMaxBufferSize = 64 * 1024;
            o.LongPolling.PollTimeout = TimeSpan.FromSeconds(25);
        });
        WebAssets.Map(app);

        IResult Read<T>(HttpContext context, string project, Func<T?> read) where T : class =>
            Authorize(context, project, AccessRights.Read) ?? (read() is { } value ? Results.Ok(value) : NotFound());
        async Task<IResult> LoadAsync<T>(HttpContext context, string project, Func<Task<T?>> read) where T : class =>
            Authorize(context, project, AccessRights.Read) ?? (await read() is { } value ? Results.Ok(value) : NotFound());
        IResult? Authorize(HttpContext context, string project, AccessRights rights)
        {
            if (access.Resolve(context) is not { } session)
                return Unauthorized();
            // A credential for another project gets the same answer as an unknown project.
            return session.Allows(rights, project) ? null : session.Rights.HasFlag(rights) ? NotFound() :
                Problem(403, "not-permitted", "This credential does not permit the operation.");
        }
    }

    public static IResult Problem(int status, string code, string message) => Results.Json(new ProblemDto(code, message), statusCode: status);
    private static IResult Unauthorized() => Problem(401, "sign-in-required", "Run `agentrunatlas open` to sign in.");
    private static IResult NotFound() => Problem(404, "not-found", "Not found.");
    private static IResult InvalidRange() => Problem(400, "invalid-range", "The requested range is invalid.");

    private sealed record CodeRequest(string? Code);
    public static async Task<T?> ReadAsync<T>(HttpContext context, int limit) where T : class
    {
        if (!context.Request.HasJsonContentType() || await ReadBytesAsync(context, limit) is not { } body)
            return null;
        try
        { return JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }
    public static async Task<byte[]?> ReadBytesAsync(HttpContext context, int limit)
    {
        if (context.Request.ContentLength > limit)
            return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int count;
        while ((count = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) != 0)
        {
            if (buffer.Length + count > limit)
                return null;
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }
}

/// <summary>Web application files that the build embedded in this assembly.</summary>
internal static class WebAssets
{
    private const string Root = "web/";
    private static readonly Dictionary<string, byte[]> Files = Load();
    private static readonly Dictionary<string, string> Types = new(StringComparer.Ordinal)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".woff2"] = "font/woff2",
        [".webmanifest"] = "application/manifest+json",
        [".json"] = "application/json"
    };

    internal static void Map(WebApplication app) => app.MapFallback("{*path}", (HttpContext context) =>
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) ||
            context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/control"))
            return DashboardEndpoints.Problem(404, "not-found", "Not found.");
        var path = context.Request.Path.Value!.TrimStart('/');
        if (!Files.TryGetValue(path, out var content))
        {
            // A project route can end with a directory name such as `src/app.web`. Any other path with
            // an extension is a missing file, which must not return the page.
            if (!path.StartsWith("projects/", StringComparison.Ordinal) && Path.HasExtension(path))
                return DashboardEndpoints.Problem(404, "not-found", "Not found.");
            path = "index.html";
            if (!Files.TryGetValue(path, out content))
                return Results.Text("This build does not contain the web application. Build apps/web first; see docs/getting-started.md.\n", statusCode: 503);
        }
        if (path.StartsWith("assets/", StringComparison.Ordinal))
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return Results.Bytes(content, Types.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream"));
    });

    private static Dictionary<string, byte[]> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Root, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            files[name[Root.Length..].Replace('\\', '/')] = buffer.ToArray();
        }
        return files;
    }
}
