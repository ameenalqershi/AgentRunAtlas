using System.Net;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Http;

namespace AgentRunAtlas.Security.Tests;

public sealed class QualificationTests : IDisposable
{
    private readonly AtlasId device = new(Guid.NewGuid()), project = new(Guid.NewGuid()), generation = new(Guid.NewGuid()), session = new(Guid.NewGuid());
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private readonly string temp = Directory.CreateTempSubdirectory("ara-sec-qualification-").FullName;
    private string Root => OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
    private (SourceAccessGrant Grant, string Token) Grant() => SourceAccessGrant.Issue(device, project, AgentProvider.ClaudeCode, generation, now, TimeSpan.FromMinutes(5));
    private LocalMetadataEndpoint Endpoint(SourceAccessGrant grant) => new(4321, grant, device, project, AgentProvider.ClaudeCode, generation, 16);
    private byte[] Body() => EventJson.Serialize(EventNormalizer.ToContract(new AgentEvent(SchemaVersion.Current,
        new(new SessionKey(device, project, AgentProvider.ClaudeCode, session), generation, 0),
        EventKind.SessionStarted, new(null, now, SourceTimeKind.Unknown), new(EvidenceKind.Reported))));
    private DefaultHttpContext Request(string token, Stream? stream = null)
    {
        var c = new DefaultHttpContext();
        c.Connection.RemoteIpAddress = IPAddress.Loopback;
        c.Request.Method = "POST";
        c.Request.Host = new HostString("localhost", 4321);
        c.Request.ContentType = "application/json";
        c.Request.Headers.Authorization = "Bearer " + token;
        c.Request.Body = stream ?? new MemoryStream(Body());
        return c;
    }
    [Fact]
    public void InvalidGrantInputsAndPreIssuance()
    {
        Assert.Throws<ArgumentException>(() => ScopedGrant.Issue(" ", LocalCapability.ReadMetadata, now, TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScopedGrant.Issue(new string('a', 257), LocalCapability.ReadMetadata, now, TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScopedGrant.Issue("p", (LocalCapability)123, now, TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SourceAccessGrant.Issue(device, project, (AgentProvider)123, generation, now, TimeSpan.FromMinutes(1)));
        var (grant, token) = ScopedGrant.Issue("p", LocalCapability.ReadMetadata, now, TimeSpan.FromMinutes(1));
        Assert.False(grant.Allows(token, "p", LocalCapability.ReadMetadata, now.AddTicks(-1)));
        Assert.False(grant.Allows("short", "p", LocalCapability.ReadMetadata, now));
    }
    [Fact]
    public async Task AdmissionRejectsLengthHeaderAndWrongAuthorizationScheme()
    {
        var (grant, token) = Grant();
        var endpoint = Endpoint(grant);
        var a = Request(token);
        a.Request.ContentLength = EventJson.MaxBytes + 1;
        var b = Request(token);
        b.Request.Headers.Authorization = "Basic " + token;
        var c = Request(token);
        c.Request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues(["Bearer " + token, "Bearer " + token]);
        var d = Request(token);
        d.Request.Headers.Host = default;
        foreach (var (request, status) in new[] { (a, 413), (b, 401), (c, 401), (d, 403) })
        { await endpoint.HandleAsync(request); Assert.Equal(status, request.Response.StatusCode); }
        Assert.False(endpoint.TryRead(out _));
    }
    [Fact]
    public async Task RevocationDuringBodyReadCannotAdmitEvent()
    {
        var (grant, token) = Grant();
        var endpoint = Endpoint(grant);
        var stream = new DeferredBody(Body());
        var request = Request(token, stream);
        var task = endpoint.HandleAsync(request);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        grant.Revoke();
        stream.Release.TrySetResult();
        await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(401, request.Response.StatusCode);
        Assert.False(endpoint.TryRead(out _));
    }
    [Fact]
    public async Task EightReadersAreBoundedAndCancellationReleasesAdmission()
    {
        var (grant, token) = Grant();
        var endpoint = Endpoint(grant);
        using var cancel = new CancellationTokenSource();
        var streams = Enumerable.Range(0, 8).Select(_ => new DeferredBody(Body())).ToArray();
        var requests = streams.Select(s => Request(token, s)).ToArray();
        foreach (var r in requests)
            r.RequestAborted = cancel.Token;
        var tasks = requests.Select(endpoint.HandleAsync).ToArray();
        try
        {
            await Task.WhenAll(streams.Select(s => s.Entered.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            var ninth = Request(token);
            await endpoint.HandleAsync(ninth);
            Assert.Equal(429, ninth.Response.StatusCode);
        }
        finally { cancel.Cancel(); await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.All(requests, r => Assert.Equal(408, r.Response.StatusCode));
        var recovered = Request(token);
        await endpoint.HandleAsync(recovered);
        Assert.Equal(202, recovered.Response.StatusCode);
    }
    [Fact]
    public async Task BodyIoFailureReleasesReaderAndReturnsBadRequest()
    {
        var (grant, token) = Grant();
        var endpoint = Endpoint(grant);
        var request = Request(token, new BrokenBody());
        await endpoint.HandleAsync(request);
        Assert.Equal(400, request.Response.StatusCode);
        Assert.False(endpoint.TryRead(out _));
        var next = Request(token);
        await endpoint.HandleAsync(next);
        Assert.Equal(202, next.Response.StatusCode);
    }
    [Fact]
    public async Task InvalidHostAndEndpointConfigurationIsRejected()
    {
        var (grant, _) = Grant();
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalMetadataEndpoint(4321, grant, device, project, (AgentProvider)99, generation, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalMetadataEndpoint(4321, grant, device, project, AgentProvider.ClaudeCode, generation, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LocalIngressHost.StartAsync(grant, device, project, (AgentProvider)99, generation, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LocalIngressHost.StartAsync(grant, device, project, AgentProvider.ClaudeCode, generation, 4097));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalIngressHost.StartAsync(grant, device, project, AgentProvider.ClaudeCode, generation, 1, canceled.Token));
    }
    [Fact]
    public void NativeOpenAndPreflightRejectInvalidRootsAndRelativePaths()
    {
        Assert.Throws<ArgumentException>(() => new PinnedSourceRoot("relative"));
        Assert.Throws<ArgumentException>(() => new PinnedSourceRoot(Root + "\0"));
        Assert.False(SourcePathPreflight.IsCandidate("relative", "log"));
        Assert.False(SourcePathPreflight.IsCandidate(Root, new string('a', 4097)));
        Assert.False(SourcePathPreflight.IsCandidate(Root, string.Join("/", Enumerable.Repeat("a", 129))));
        File.WriteAllText(Path.Combine(Root, "log"), "fixture");
        Assert.False(SourcePathPreflight.IsCandidate(Path.Combine(Root, "log"), "child"));
        using var pinned = new PinnedSourceRoot(Root);
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead(new string('a', 4097)));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead(string.Join("/", Enumerable.Repeat("a", 129))));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("missing"));
        var opened = pinned.OpenReadWithIdentity("log");
        using (opened.Stream)
        { Assert.Equal(opened.Identity, new SourceFileIdentity(opened.Identity.Inode, opened.Identity.DeviceMajor, opened.Identity.DeviceMinor)); }
        pinned.Dispose();
        pinned.Dispose();
        Assert.Throws<ObjectDisposedException>(() => pinned.OpenRead("log"));
    }
    [Fact]
    public async Task HostCannotDispatchBeforePolicyPublicationOrBindUnexpectedAddress()
    {
        var (grant, token) = Grant();
        var endpoint = Endpoint(grant);
        var request = Request(token);
        request.Request.Path = "/ingest";
        await LocalIngressHost.DispatchAsync(request, null);
        Assert.Equal(503, request.Response.StatusCode);
        Assert.False(endpoint.TryRead(out _));
        request = Request(token);
        request.Request.Path = "/unknown";
        await LocalIngressHost.DispatchAsync(request, endpoint);
        Assert.Equal(404, request.Response.StatusCode);
        Assert.False(endpoint.TryRead(out _));
        request = Request(token);
        request.Request.Path = "/ingest";
        await LocalIngressHost.DispatchAsync(request, endpoint);
        Assert.Equal(202, request.Response.StatusCode);
        Assert.True(endpoint.TryRead(out _));
        LocalIngressHost.ValidateListener(new Uri("http://127.0.0.1:4321"));
        Assert.Throws<InvalidOperationException>(() => LocalIngressHost.ValidateListener(new Uri("https://127.0.0.1:4321")));
        Assert.Throws<InvalidOperationException>(() => LocalIngressHost.ValidateListener(new Uri("http://0.0.0.0:4321")));
        Assert.Throws<InvalidOperationException>(() => LocalIngressHost.ValidateListener(new Uri("http://127.0.0.1:0")));
    }

    private sealed class DeferredBody(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
    private sealed class BrokenBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("Synthetic transport failure."));
    }
    public void Dispose() => Directory.Delete(temp, true);
}
