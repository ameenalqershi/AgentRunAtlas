using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Hub.Auth;
using AgentRunAtlas.Hub.Ingestion;
using AgentRunAtlas.Node;
using AgentRunAtlas.Node.Sync;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Hub;

/// <summary>The only routes that another computer can reach. They accept signed metadata and answer with
/// positions; none of them reads stored sessions, and none returns a command.</summary>
internal sealed class NodeEndpoints(HubRuntime runtime)
{
    private const int MaxParallel = 16, MaxEnrollmentsPerMinute = 10;
    private readonly SemaphoreSlim capacity = new(MaxParallel, MaxParallel);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> nodes = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> enrollments = new();

    internal void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            try
            { await next(context); }
            catch (SqliteException) when (!context.Response.HasStarted)
            {
                // Nothing was acknowledged, so the node keeps its events and sends them again.
                context.Response.Headers.RetryAfter = "5";
                await DashboardEndpoints.Problem(503, "storage-busy", "The hub cannot store data now.").ExecuteAsync(context);
            }
        });
        app.MapPost(NodeProtocol.Enroll, EnrollAsync);
        app.MapPost(NodeProtocol.Heartbeat, c => SignedAsync<HeartbeatRequest>(c, (node, request, sentAt) =>
        {
            if (request.Protocol != NodeProtocol.Version || !IsInstance(request.Instance) || request.Projects is not { Count: <= NodeProtocol.MaxProjects } || request.Projects.Any(p => !Valid(p)) ||
                !Text(request.Version, 64))
                return Invalid();
            if (!runtime.Contacted(node, request.Instance, sentAt))
                return Duplicate();
            runtime.Registry.Seen(node.Id, request.Version);
            return Results.Ok(new HeartbeatResponse(runtime.Clock.GetUtcNow(), runtime.Report(node, request.Projects)));
        }));
        app.MapPost("/node/v1/projects/{project}/events", c => SignedAsync<SyncRequest>(c, (node, request, sentAt) =>
        {
            if (!IsInstance(request.Instance))
                return Invalid();
            if (!runtime.Contacted(node, request.Instance, sentAt))
                return Duplicate();
            try
            {
                return runtime.Apply(node, (string)c.Request.RouteValues["project"]!, request, c.RequestAborted) is { } acknowledged
                    ? Results.Ok(new SyncResponse(acknowledged)) : DashboardEndpoints.Problem(404, "project-not-accepted", "This node does not own the project.");
            }
            catch (RejectedBatchException ex) { return DashboardEndpoints.Problem(ex.Code == "position-mismatch" ? 409 : 422, ex.Code, ex.Message); }
        }));
        app.MapPost(NodeProtocol.Rotate, c => SignedAsync<RotateRequest>(c, (node, request, _) =>
        {
            try
            {
                var key = Convert.FromBase64String(request.PublicKey ?? "");
                using var candidate = NodeSignature.ImportPublic(key);
                // The proof shows that the node holds the new key and did not copy another node's public key.
                if (!candidate.VerifyData(Encoding.UTF8.GetBytes(NodeAgent.RotationText(node.Id, request.PublicKey!)), Convert.FromBase64String(request.Proof ?? ""), HashAlgorithmName.SHA256))
                    return Invalid();
                return runtime.Registry.ReplaceKey(node.Id, key) ? Results.Ok(new SyncResponse(0)) : DashboardEndpoints.Problem(409, "key-already-used", "The key is already in use.");
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException) { return Invalid(); }
        }));
        app.MapFallback(() => DashboardEndpoints.Problem(404, "not-found", "Not found."));
    }

    private async Task EnrollAsync(HttpContext context)
    {
        var now = runtime.Clock.GetUtcNow();
        lock (enrollments)
        {
            while (enrollments.TryPeek(out var old) && now - old > TimeSpan.FromMinutes(1))
                enrollments.Dequeue();
            if (enrollments.Count >= MaxEnrollmentsPerMinute)
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            else
                enrollments.Enqueue(now);
        }
        if (context.Response.StatusCode == StatusCodes.Status429TooManyRequests)
        {
            context.Response.Headers.RetryAfter = "60";
            await DashboardEndpoints.Problem(429, "too-many-requests", "Wait one minute and try again.").ExecuteAsync(context);
            return;
        }
        var request = await DashboardEndpoints.ReadAsync<EnrollRequest>(context, 4096);
        IResult result = Invalid();
        if (request is { Protocol: NodeProtocol.Version, Code: not null, PublicKey: not null } && Text(request.Name, 64) && Text(request.Version, 64) && Guid.TryParseExact(request.DeviceId, "D", out var device) &&
            device != Guid.Empty && PublicKey(request.PublicKey) is { } key)
        {
            var (node, problem) = runtime.Registry.Enroll(request.Code, request.Name, device, key, request.Version);
            result = node is not null ? Results.Ok(new EnrollResponse(node.Id, NodeProtocol.Version, NodeProtocol.Capabilities)) : problem switch
            {
                "invalid-code" => DashboardEndpoints.Problem(403, problem, "The code expired or was already used. Create a new one with `agentrunatlas hub enroll`."),
                "device-already-enrolled" => DashboardEndpoints.Problem(409, problem, "This computer already joined. Revoke the old node on the hub first."),
                _ => DashboardEndpoints.Problem(409, problem!, "The hub cannot add this node.")
            };
        }
        await result.ExecuteAsync(context);
    }

    private async Task SignedAsync<T>(HttpContext context, Func<RegisteredNode, T, DateTimeOffset, IResult> handle) where T : class
    {
        if (!capacity.Wait(0))
        {
            await BusyAsync(context);
            return;
        }
        try
        { await (await AuthenticateAsync(context, handle)).ExecuteAsync(context); }
        finally { capacity.Release(); }
    }

    private async Task<IResult> AuthenticateAsync<T>(HttpContext context, Func<RegisteredNode, T, DateTimeOffset, IResult> handle) where T : class
    {
        string Header(string name) => context.Request.Headers[name] is { Count: 1 } value ? value.ToString() : "";
        var signature = new NodeSignature(Header(NodeSignature.NodeHeader), Header(NodeSignature.TimeHeader), Header(NodeSignature.NonceHeader), Header(NodeSignature.SignatureHeader));
        if (!signature.IsWellFormed || signature.SentAt is not { } sentAt)
            return DashboardEndpoints.Problem(401, "signature-required", "A signed request is required.");
        // The node is looked up before the body is read, so an unknown sender cannot make the hub buffer data.
        if (runtime.Registry.Node(signature.Node) is not { } node)
            return DashboardEndpoints.Problem(401, "node-unknown", "This hub does not know the node.");
        var turn = nodes.GetOrAdd(node.Id, _ => new(1, 1));
        if (!turn.Wait(0))
        {
            context.Response.Headers.RetryAfter = "1";
            return DashboardEndpoints.Problem(429, "busy", "The hub is still working on the previous request.");
        }
        try
        {
            if (await DashboardEndpoints.ReadBytesAsync(context, NodeProtocol.MaxBody) is not { } body)
                return DashboardEndpoints.Problem(413, "payload-too-large", "The request is too large.");
            var target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
            if (!signature.Verify(node.PublicKey, context.Request.Method, target, body))
                return DashboardEndpoints.Problem(401, "invalid-signature", "The signature is not valid for this node.");
            if ((sentAt - runtime.Clock.GetUtcNow()).Duration() > NodeSignature.Window)
                return DashboardEndpoints.Problem(401, "clock-skew", "The clocks of the node and the hub differ by more than five minutes.");
            if (!runtime.Registry.UseNonce(node.Id, signature.Nonce))
                return DashboardEndpoints.Problem(409, "replayed-request", "This request was already used.");
            if (node.State != NodeState.Approved)
                return node.State == NodeState.Pending ? DashboardEndpoints.Problem(403, "node-pending", "The hub's owner has not approved this node yet.")
                    : DashboardEndpoints.Problem(403, "node-revoked", "The hub's owner revoked this node.");
            T? request;
            try
            { request = JsonSerializer.Deserialize<T>(body, NodeProtocol.Json); }
            // Identity types throw when a value is missing or empty.
            catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException) { request = null; }
            return request is null ? Invalid() : handle(node, request, sentAt);
        }
        finally { turn.Release(); }
    }

    private static async Task BusyAsync(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "2";
        await DashboardEndpoints.Problem(429, "busy", "The hub is busy.").ExecuteAsync(context);
    }
    private static byte[]? PublicKey(string text)
    {
        try
        {
            var key = Convert.FromBase64String(text);
            NodeSignature.ImportPublic(key).Dispose();
            return key;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return null; }
    }
    private static bool Text(string? value, int max) => value is { Length: > 0 } && value.Length <= max && !value.Any(char.IsControl) && value.Trim() == value;
    private static bool IsInstance(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);
    private static bool Valid(NodeProjectReport? report) => report is { Floor: >= 0, Summary: { Sources.Count: <= 16 } summary } && report.High >= report.Floor && Guid.TryParseExact(summary.Id, "D", out var id) &&
        id != Guid.Empty && summary.Id == id.ToString("D") && Text(summary.Name, 200) && summary.Sources.All(s => s is not null && Text(s.Source, 32) && Text(s.State, 32) && s.Detail is null) &&
        summary.Plan is null && (summary.Git is not { } git || Text(git.State, 32) && (git.Branch is null || Text(git.Branch, 255)) && (git.Head is null || Text(git.Head, 64)));
    private static IResult Invalid() => DashboardEndpoints.Problem(400, "invalid-request", "The request is not valid.");
    private static IResult Duplicate() => DashboardEndpoints.Problem(409, "duplicate-identity", "Another computer uses this node's identity. Leave the hub and join again on this computer.");
}
