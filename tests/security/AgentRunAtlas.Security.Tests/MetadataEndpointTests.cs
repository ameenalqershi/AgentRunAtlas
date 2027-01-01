using System.Net;
using System.Text;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AgentRunAtlas.Security.Tests;

public sealed class MetadataEndpointTests
{
    private readonly AtlasId device = new(Guid.NewGuid()), project = new(Guid.NewGuid()), source = new(Guid.NewGuid()), session = new(Guid.NewGuid());
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    private byte[] Body(AtlasId? requestedProject = null, AtlasId? requestedSource = null)
    {
        var value = new AgentEvent(SchemaVersion.Current,
            new(new SessionKey(device, requestedProject ?? project, AgentProvider.CodexCli, session), requestedSource ?? source, 0),
            EventKind.SessionStarted, new(null, now, SourceTimeKind.Unknown), new(EvidenceKind.Reported));
        return EventJson.Serialize(EventNormalizer.ToContract(value));
    }

    private (LocalMetadataEndpoint Endpoint, string Token) Create()
    {
        var (grant, token) = SourceAccessGrant.Issue(device, project, AgentProvider.CodexCli, source, now, TimeSpan.FromMinutes(5));
        return (new(4321, grant, device, project, AgentProvider.CodexCli, source, 1), token);
    }

    private static DefaultHttpContext Request(string token, byte[] body)
    {
        var c = new DefaultHttpContext();
        c.Connection.RemoteIpAddress = IPAddress.Loopback;
        c.Request.Method = "POST";
        c.Request.Host = new HostString("localhost", 4321);
        c.Request.ContentType = "application/json";
        c.Request.Headers.Authorization = "Bearer " + token;
        c.Request.Body = new MemoryStream(body);
        c.Response.Body = new MemoryStream();
        return c;
    }

    [Theory]
    [InlineData("application/json", 202)]
    [InlineData("application/json; charset=utf-8", 202)]
    [InlineData("Application/JSON; Charset=\"UTF-8\"", 202)]
    [InlineData("application/json; charset=utf-16", 415)]
    [InlineData("application/json; charset=utf-8; charset=utf-8", 415)]
    [InlineData("application/json; other=value", 415)]
    [InlineData("application/json, text/html", 415)]
    [InlineData("text/plain; charset=utf-8", 415)]
    public async Task MediaTypeAcceptsOnlyUnambiguousUtf8Json(string mediaType, int expected)
    {
        var (endpoint, token) = Create();
        var request = Request(token, Body());
        request.Request.ContentType = mediaType;
        await endpoint.HandleAsync(request);
        Assert.Equal(expected, request.Response.StatusCode);
        Assert.Equal(expected == 202, endpoint.TryRead(out _));
    }

    [Fact]
    public async Task MetadataOnlyAndOverflowRecovery()
    {
        var (endpoint, token) = Create();
        var json = Encoding.UTF8.GetString(Body());
        var body = Encoding.UTF8.GetBytes(json[..^1] + ",\"unknownSecret\":\"synthetic-secret-marker<script>alert(1)</script>\"}");
        var first = Request(token, body);
        await endpoint.HandleAsync(first);
        Assert.Equal(202, first.Response.StatusCode);
        var overflow = Request(token, Body());
        await endpoint.HandleAsync(overflow);
        Assert.Equal(429, overflow.Response.StatusCode);
        Assert.True(endpoint.TryRead(out var value));
        Assert.DoesNotContain("synthetic-secret-marker", Encoding.UTF8.GetString(EventJson.Serialize(EventNormalizer.ToContract(value!))));
        Assert.Equal(0, first.Response.Body.Length);
        Assert.Equal("nosniff", first.Response.Headers.XContentTypeOptions.ToString());
        Assert.Contains("default-src 'none'", first.Response.Headers.ContentSecurityPolicy.ToString());
        var recovered = Request(token, Body());
        await endpoint.HandleAsync(recovered);
        Assert.Equal(202, recovered.Response.StatusCode);
    }

    [Fact]
    public async Task RejectUnauthorizedMalformedOversizeAndCrossSource()
    {
        var (endpoint, token) = Create();
        var requests = new List<(DefaultHttpContext C, int Status)>();
        var foreign = Request(token, Body());
        foreign.Request.Headers.Origin = "http://evil.invalid";
        requests.Add((foreign, 403));
        var duplicate = Request(token, Body());
        duplicate.Request.Headers.Origin = new Microsoft.Extensions.Primitives.StringValues(["http://localhost:4321", "http://localhost:4321"]);
        requests.Add((duplicate, 403));
        var remote = Request(token, Body());
        remote.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        remote.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        requests.Add((remote, 403));
        var wrong = Request("invalid", Body());
        requests.Add((wrong, 401));
        var get = Request(token, Body());
        get.Request.Method = "GET";
        requests.Add((get, 405));
        var media = Request(token, Body());
        media.Request.ContentType = "text/html";
        requests.Add((media, 415));
        requests.Add((Request(token, Body(new(Guid.NewGuid()))), 403));
        requests.Add((Request(token, Body(requestedSource: new(Guid.NewGuid()))), 403));
        requests.Add((Request(token, Encoding.UTF8.GetBytes("{broken")), 400));
        requests.Add((Request(token, new byte[EventJson.MaxBytes + 1]), 413));
        foreach (var (c, status) in requests)
        {
            await endpoint.HandleAsync(c);
            Assert.Equal(status, c.Response.StatusCode);
            Assert.Equal(0, c.Response.Body.Length);
        }
        Assert.False(endpoint.TryRead(out _));
    }

    [Fact]
    public void GrantCannotBeUsedBeforeIssuance()
    {
        var (grant, token) = SourceAccessGrant.Issue(device, project, AgentProvider.CodexCli, source, now, TimeSpan.FromMinutes(5));
        Assert.False(grant.Allows(token, device, project, AgentProvider.CodexCli, source, now.AddTicks(-1)));
    }

    [Fact]
    public async Task KestrelLoopbackBoundaryRunsOverRealHttp()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        LocalMetadataEndpoint? endpoint = null;
        app.Run(c => endpoint!.HandleAsync(c));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var (grant, token) = SourceAccessGrant.Issue(device, project, AgentProvider.CodexCli, source, now, TimeSpan.FromMinutes(5));
        endpoint = new LocalMetadataEndpoint(new Uri(address).Port, grant, device, project, AgentProvider.CodexCli, source, 1);
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var denied = new HttpRequestMessage(HttpMethod.Post, "/");
        denied.Headers.Authorization = new("Bearer", token);
        denied.Headers.Add("Origin", "http://evil.invalid");
        denied.Content = new ByteArrayContent(Body());
        denied.Content.Headers.ContentType = new("application/json");
        using var forbidden = await client.SendAsync(denied);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var allowed = new HttpRequestMessage(HttpMethod.Post, "/");
        allowed.Headers.Authorization = new("Bearer", token);
        allowed.Content = new ByteArrayContent(Body());
        allowed.Content.Headers.ContentType = new("application/json");
        using var accepted = await client.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.True(endpoint.TryRead(out var value));
        Assert.Equal(project, value!.Key.Session.ProjectId);
        grant.Revoke();
        using var revoked = new HttpRequestMessage(HttpMethod.Post, "/");
        revoked.Headers.Authorization = new("Bearer", token);
        revoked.Content = new ByteArrayContent(Body());
        revoked.Content.Headers.ContentType = new("application/json");
        using var unauthorized = await client.SendAsync(revoked);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        await app.StopAsync();
    }
    [Fact]
    public async Task GrantCannotBeReusedForAnotherSourceInSameProject()
    {
        var (grant, token) = SourceAccessGrant.Issue(device, project, AgentProvider.CodexCli, source, now, TimeSpan.FromMinutes(5));
        var another = new AtlasId(Guid.NewGuid());
        Assert.False(grant.Allows(token, device, project, AgentProvider.CodexCli, another, now));
        Assert.False(grant.Allows(token, another, project, AgentProvider.CodexCli, source, now));
        Assert.False(grant.Allows(token, device, project, AgentProvider.ClaudeCode, source, now));
        Assert.False(grant.Allows(token, device, another, AgentProvider.CodexCli, source, now));
        var endpoint = new LocalMetadataEndpoint(4321, grant, device, project, AgentProvider.CodexCli, another, 1);
        var request = Request(token, Body(requestedSource: another));
        await endpoint.HandleAsync(request);
        Assert.Equal(401, request.Response.StatusCode);
        Assert.False(endpoint.TryRead(out _));
    }

    [Fact]
    public async Task UntrustedHttpCannotClaimHostObservation()
    {
        var (endpoint, token) = Create();
        var json = Encoding.UTF8.GetString(Body()).Replace("\"reported\"", "\"observed\"", StringComparison.Ordinal);
        var req = Request(token, Encoding.UTF8.GetBytes(json));
        await endpoint.HandleAsync(req);
        Assert.Equal(400, req.Response.StatusCode);
        Assert.False(endpoint.TryRead(out _));
    }

    [Fact]
    public async Task ComposedHostBindsLoopbackAndExposesOnlyIngest()
    {
        var (grant, token) = SourceAccessGrant.Issue(device, project, AgentProvider.CodexCli, source, now, TimeSpan.FromMinutes(5));
        await using var host = await LocalIngressHost.StartAsync(grant, device, project, AgentProvider.CodexCli, source, 1);
        Assert.Equal("127.0.0.1", host.Address.Host);
        using var client = new HttpClient { BaseAddress = host.Address };
        using var missing = await client.GetAsync("/anything");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ingest");
        request.Headers.Authorization = new("Bearer", token);
        request.Content = new ByteArrayContent(Body());
        request.Content.Headers.ContentType = new("application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(host.TryRead(out var accepted));
        Assert.Equal(EvidenceKind.Reported, accepted!.Evidence.Kind);
        Assert.False(response.Headers.Contains("Server"));
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }
}
