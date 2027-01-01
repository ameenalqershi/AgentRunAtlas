using System.Threading.Channels;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using Microsoft.AspNetCore.Http;

namespace AgentRunAtlas.Security;

/// <summary>Explicitly configured single-source ingress. Only normalized metadata enters the bounded queue.
/// The host must bind loopback and configure transport-level connection and request timeouts.</summary>
public sealed class LocalMetadataEndpoint
{
    private readonly LocalRequestPolicy policy;
    private readonly SourceAccessGrant grant;
    private readonly AtlasId device, project, generation;
    private readonly AgentProvider provider;
    private readonly TimeProvider clock;
    private readonly Channel<AgentEvent> queue;
    private readonly SemaphoreSlim readers = new(8, 8);
    public LocalMetadataEndpoint(int port, SourceAccessGrant grant, AtlasId device, AtlasId project,
        AgentProvider provider, AtlasId generation, int capacity, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(generation);
        if (!Enum.IsDefined(provider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        if (capacity is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        policy = new(port);
        (this.grant, this.device, this.project, this.provider, this.generation, this.clock) =
            (grant, device, project, provider, generation, clock ?? TimeProvider.System);
        queue = Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
    }

    public bool TryRead(out AgentEvent? value) => queue.Reader.TryRead(out value);

    // The normal .NET/JavaScript JSON client may include an explicit UTF-8 charset.
    // Accept exactly one media type and at most one supported charset parameter.
    private static bool IsUtf8Json(Microsoft.Extensions.Primitives.StringValues values)
    {
        if (values.Count != 1 || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(values[0], out var type) ||
            !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return false;
        if (type.Parameters.Count == 0)
            return true;
        if (type.Parameters.Count != 1)
            return false;
        var parameter = type.Parameters.Single();
        return string.Equals(parameter.Name, "charset", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(parameter.Value, "utf-8", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parameter.Value, "\"utf-8\"", StringComparison.OrdinalIgnoreCase));
    }

    public async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
        var request = context.Request;
        var headers = request.Headers;
        if (headers.Host.Count != 1 || headers.Origin.Count > 1 ||
            policy.Evaluate(context.Connection.RemoteIpAddress, headers.Host.ToString(),
                headers.Origin.Count == 0 ? null : headers.Origin.ToString()) != LocalRequestDecision.Allowed)
        { context.Response.StatusCode = 403; return; }
        if (!HttpMethods.IsPost(request.Method))
        { context.Response.StatusCode = 405; return; }
        if (headers.Authorization.Count != 1 ||
            !headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !grant.Allows(headers.Authorization.ToString()[7..], device, project, provider, generation, clock.GetUtcNow()))
        { context.Response.StatusCode = 401; return; }
        if (!IsUtf8Json(headers.ContentType))
        { context.Response.StatusCode = 415; return; }
        if (request.ContentLength > EventJson.MaxBytes)
        { context.Response.StatusCode = 413; return; }
        if (!readers.Wait(0))
        { context.Response.StatusCode = 429; return; }
        var buffer = new byte[EventJson.MaxBytes + 1];
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(count), timeout.Token);
                if (read == 0)
                    break;
                count += read;
            }
            if (count > EventJson.MaxBytes)
            { context.Response.StatusCode = 413; return; }
            var normalized = EventNormalizer.Read(buffer.AsMemory(0, count));
            if (!normalized.Accepted || normalized.Event is not { } value)
            { context.Response.StatusCode = 400; return; }
            if (value.Times.SourceKind == SourceTimeKind.HostObserved ||
                value.Evidence.Kind is EvidenceKind.Observed or EvidenceKind.Inferred)
            { context.Response.StatusCode = 400; return; }
            var scope = value.Key.Session;
            if (scope.DeviceId != device || scope.ProjectId != project || scope.Provider != provider || value.Key.SourceId != generation)
            { context.Response.StatusCode = 403; return; }
            // Authorization is rechecked after an untrusted slow body read.
            if (!grant.Allows(headers.Authorization.ToString()[7..], device, project, provider, generation, clock.GetUtcNow()))
            { context.Response.StatusCode = 401; return; }
            // 202 acknowledges admission only, never durable persistence.
            context.Response.StatusCode = queue.Writer.TryWrite(value) ? 202 : 429;
        }
        catch (OperationCanceledException) { context.Response.StatusCode = 408; }
        catch (IOException) { context.Response.StatusCode = 400; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); readers.Release(); }
    }
}
