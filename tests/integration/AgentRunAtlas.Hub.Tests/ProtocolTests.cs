using System.Security.Cryptography;
using System.Text;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Host.Tests;
using AgentRunAtlas.Hub.Auth;
using AgentRunAtlas.Hub.Health;
using AgentRunAtlas.Hub.Ingestion;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Node;
using AgentRunAtlas.Node.Sync;
using AgentRunAtlas.Runtime.Monitoring;
using AgentRunAtlas.Security;
using Xunit;

namespace AgentRunAtlas.Hub.Tests;

public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan by) => now += by;
}

/// <summary>A running hub and hand-made signed requests, without a node process.</summary>
public sealed class ProtocolTests : IAsyncLifetime
{
    private readonly Workspace workspace = new();
    private readonly ManualClock clock = new();
    private AtlasState state = null!;
    private HubHost hub = null!;

    public async Task InitializeAsync()
    {
        state = HubSettings.Open(workspace.Home);
        hub = await StartAsync();
    }
    public async Task DisposeAsync()
    {
        await hub.DisposeAsync();
        workspace.Dispose();
    }
    private Task<HubHost> StartAsync() => HubHost.StartAsync(state, HubSettings.Default with { Listen = "127.0.0.1:0" }, new() { Clock = clock }, 0);

    private sealed class TestNode(ProtocolTests test, string id, Guid device, byte[] key) : IDisposable
    {
        private readonly HubConnection connection = new(new($"https://{test.hub.NodeEndpoint}/"), test.hub.Pin);
        public string Id => id;
        public Guid Device => device;
        public byte[] Key { get; set; } = key;
        public string Instance { get; set; } = Guid.NewGuid().ToString("N");
        public async Task<T> SendAsync<T>(string target, object body, TimeProvider? clock = null) where T : class
        {
            using var signer = NodeMembership.Import(Key);
            return await connection.SendAsync<T>(target, body, signer, id, clock ?? test.clock, default);
        }
        public Task<HeartbeatResponse> BeatAsync(Guid project, long high, long floor = 0) => SendAsync<HeartbeatResponse>(NodeProtocol.Heartbeat, new HeartbeatRequest(1, "1.0", Instance, [Report(project, high, floor)]));
        public Task<SyncResponse> SyncAsync(Guid project, long after, params SyncItem[] items) =>
            SendAsync<SyncResponse>(NodeProtocol.Events(project.ToString("D")), new SyncRequest(Instance, after, after, items[^1].Sequence, items));
        public SyncItem Item(long sequence, Guid project, Guid session, MonitorSignal signal = MonitorSignal.ToolStarted, Guid? otherDevice = null) => new(sequence,
            new(new(new(otherDevice ?? device), new(project), AgentProvider.ClaudeCode, new(session)), new(session), new(new(Guid.NewGuid()), signal, CallId: new(Guid.NewGuid()), Tool: "Bash", Paths: [new(Guid.NewGuid())]), test.clock.GetUtcNow(), false));
        public void Dispose() => connection.Dispose();
    }
    private static NodeProjectReport Report(Guid project, long high, long floor = 0) =>
        new(new(project.ToString("D"), "app", null, 0, new(0, 0, 0, 0, 0, 0), null, [new("claude", "watching", 1, null)], null, null), floor, high);

    private async Task<TestNode> JoinAsync(string name = "laptop", bool approve = true, Guid? device = null)
    {
        var key = NodeMembership.NewKey();
        using var signer = NodeMembership.Import(key);
        using var connection = new HubConnection(new($"https://{hub.NodeEndpoint}/"), hub.Pin);
        var id = device ?? Guid.NewGuid();
        var answer = await connection.EnrollAsync(new(1, hub.Runtime.Registry.CreateCode(), name, id.ToString("D"), Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()), "1.0", []), default);
        if (approve)
            Assert.True(hub.Runtime.Registry.SetState(answer.NodeId, NodeState.Approved));
        return new(this, answer.NodeId, id, key);
    }
    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<HubException>(action)).Code;

    [Fact]
    public async Task JoinCodeWorksOnceForAShortTimeAndTheOwnerMustApprove()
    {
        using var node = await JoinAsync(approve: false);
        var project = Guid.NewGuid();
        Assert.Equal("node-pending", await RefusedAsync(() => node.BeatAsync(project, 0)));
        Assert.Empty(hub.Runtime.Status().Projects);

        using var connection = new HubConnection(new($"https://{hub.NodeEndpoint}/"), hub.Pin);
        EnrollRequest Request(string code, Guid device)
        {
            using var key = NodeMembership.Import(NodeMembership.NewKey());
            return new(1, code, "other", device.ToString("D"), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), "1.0", []);
        }
        var used = hub.Runtime.Registry.CreateCode();
        _ = await connection.EnrollAsync(Request(used, Guid.NewGuid()), default);
        Assert.Equal("invalid-code", await RefusedAsync(() => connection.EnrollAsync(Request(used, Guid.NewGuid()), default)));
        var expired = hub.Runtime.Registry.CreateCode();
        clock.Advance(NodeRegistry.CodeLifetime);
        Assert.Equal("invalid-code", await RefusedAsync(() => connection.EnrollAsync(Request(expired, Guid.NewGuid()), default)));
        Assert.Equal("device-already-enrolled", await RefusedAsync(() => connection.EnrollAsync(Request(hub.Runtime.Registry.CreateCode(), node.Device), default)));
        Assert.Equal("invalid-request", await RefusedAsync(() => connection.EnrollAsync(Request(hub.Runtime.Registry.CreateCode(), Guid.NewGuid()) with { PublicKey = "AAAA" }, default)));
    }

    [Fact]
    public async Task RevokedNodeIsRefusedAtOnceAndTheSameComputerCanJoinAgain()
    {
        var project = Guid.NewGuid();
        using var node = await JoinAsync();
        await node.BeatAsync(project, 1);
        await node.SyncAsync(project, 0, node.Item(1, project, Guid.NewGuid()));
        Assert.True(hub.Runtime.Registry.SetState(node.Id, NodeState.Revoked));
        Assert.Equal("node-revoked", await RefusedAsync(() => node.BeatAsync(project, 1)));
        Assert.False(hub.Runtime.Registry.SetState(node.Id, NodeState.Approved));
        using var again = await JoinAsync("laptop", device: node.Device);
        Assert.Equal(1, Assert.Single((await again.BeatAsync(project, 1)).Projects).Acknowledged);
    }

    [Fact]
    public async Task HubWithAnotherKeyIsNotTrusted()
    {
        using var connection = new HubConnection(new($"https://{hub.NodeEndpoint}/"), new string('0', 64));
        Assert.Equal("untrusted-hub", await RefusedAsync(() => connection.EnrollAsync(new(1, new string('0', 64), "x", Guid.NewGuid().ToString("D"), "", "1", []), default)));
    }

    [Fact]
    public async Task ChangedReplayedOrLateRequestsAreRefused()
    {
        using var node = await JoinAsync();
        using var http = new HttpClient(new SocketsHttpHandler { SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true } }) { BaseAddress = new($"https://{hub.NodeEndpoint}/") };
        var body = Encoding.UTF8.GetBytes($$"""{"protocol":1,"version":"1","instance":"{{node.Instance}}","projects":[]}""");
        using var key = NodeMembership.Import(node.Key);
        async Task<string> SendAsync(NodeSignature s, byte[] content, string target = NodeProtocol.Heartbeat)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(content) };
            request.Headers.Add(NodeSignature.NodeHeader, s.Node);
            request.Headers.Add(NodeSignature.TimeHeader, s.Time);
            request.Headers.Add(NodeSignature.NonceHeader, s.Nonce);
            request.Headers.Add(NodeSignature.SignatureHeader, s.Value);
            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode ? "ok" : System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString()!;
        }
        NodeSignature Sign(DateTimeOffset at) => NodeSignature.Create(key, node.Id, "POST", NodeProtocol.Heartbeat, body, at);
        var good = Sign(clock.GetUtcNow());
        Assert.Equal("ok", await SendAsync(good, body));
        Assert.Equal("replayed-request", await SendAsync(good, body));
        Assert.Equal("invalid-signature", await SendAsync(Sign(clock.GetUtcNow()), [.. body, (byte)' ']));
        Assert.Equal("invalid-signature", await SendAsync(Sign(clock.GetUtcNow()), body, NodeProtocol.Rotate));
        Assert.Equal("clock-skew", await SendAsync(Sign(clock.GetUtcNow() - TimeSpan.FromMinutes(6)), body));
        Assert.Equal("node-unknown", await SendAsync(good with { Node = new string('a', 32) }, body));
        Assert.Equal("signature-required", await SendAsync(good with { Nonce = "short" }, body));

        // A used nonce is still refused after the hub restarts.
        await hub.DisposeAsync();
        hub = await StartAsync();
        using var next = new HttpClient(new SocketsHttpHandler { SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true } }) { BaseAddress = new($"https://{hub.NodeEndpoint}/") };
        using var replay = new HttpRequestMessage(HttpMethod.Post, NodeProtocol.Heartbeat) { Content = new ByteArrayContent(body) };
        replay.Headers.Add(NodeSignature.NodeHeader, good.Node);
        replay.Headers.Add(NodeSignature.TimeHeader, good.Time);
        replay.Headers.Add(NodeSignature.NonceHeader, good.Nonce);
        replay.Headers.Add(NodeSignature.SignatureHeader, good.Value);
        Assert.Equal(409, (int)(await next.SendAsync(replay)).StatusCode);
    }

    [Fact]
    public async Task NodeListenerServesNoDashboardAndTheDashboardServesNoNodeRoute()
    {
        using var outside = new HttpClient(new SocketsHttpHandler { SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true } }) { BaseAddress = new($"https://{hub.NodeEndpoint}/") };
        foreach (var path in new[] { "/", "/api/v1/status", "/control/launch", "/node/v1/heartbeat" })
            Assert.Equal(404, (int)(await outside.GetAsync(path)).StatusCode);
        using var inside = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = hub.Descriptor.Address };
        Assert.Equal(404, (int)(await inside.PostAsync(NodeProtocol.Heartbeat, null)).StatusCode);
    }

    [Fact]
    public async Task NodeCannotReachAnotherNodesProjectOrUseAForeignIdentity()
    {
        var project = Guid.NewGuid();
        using var owner = await JoinAsync("owner");
        using var other = await JoinAsync("other");
        await owner.BeatAsync(project, 5);
        Assert.Equal("project-not-accepted", Assert.Single((await other.BeatAsync(project, 5)).Projects).Problem);
        Assert.Equal("project-not-accepted", await RefusedAsync(() => other.SyncAsync(project, 0, other.Item(1, project, Guid.NewGuid()))));
        Assert.Equal("project-not-accepted", await RefusedAsync(() => owner.SyncAsync(Guid.NewGuid(), 0, owner.Item(1, project, Guid.NewGuid()))));
        // The path is right, but an event names another project or device.
        Assert.Equal("events-rejected", await RefusedAsync(() => owner.SyncAsync(project, 0, owner.Item(1, Guid.NewGuid(), Guid.NewGuid()))));
        Assert.Equal("events-rejected", await RefusedAsync(() => owner.SyncAsync(project, 0, owner.Item(1, project, Guid.NewGuid(), otherDevice: other.Device))));
        Assert.Empty(hub.Runtime.Snapshot(project.ToString("D"))!.Sessions);
        Assert.Contains("The hub refused events of a project", hub.Runtime.Status().Nodes.Single(n => n.Name == "owner").Reasons);
    }

    [Fact]
    public async Task EachEventAppliesOnceAcrossLostAnswersAndACrashBeforeThePositionIsSaved()
    {
        var (project, session) = (Guid.NewGuid(), Guid.NewGuid());
        using var node = await JoinAsync();
        await node.BeatAsync(project, 4);
        SyncItem[] items = [node.Item(1, project, session), node.Item(2, project, session), node.Item(4, project, Guid.NewGuid())];
        var record = hub.Runtime.Registry.Projects().Single();
        await hub.DisposeAsync();

        // Events are committed, then the process "stops" before the position is saved.
        var registry = new NodeRegistry(state, clock);
        var request = new SyncRequest(node.Instance, 0, 0, 4, items);
        using (var first = new HubProject(state, registry, record) { BeforePosition = () => throw new IOException("stop") })
            Assert.Throws<IOException>(() => first.Apply(request, default));
        Assert.Equal(0, registry.Projects().Single().Acknowledged);
        using (var second = new HubProject(state, registry, registry.Projects().Single()))
        {
            Assert.Equal(4, second.Apply(request, default));
            Assert.Equal(3, second.Store.ReadActivity(0).Entries.Count);
            // The answer was lost, so the node repeats the same batch.
            Assert.Equal("position-mismatch", Assert.Throws<RejectedBatchException>(() => second.Apply(request, default)).Code);
            Assert.Equal(3, second.Store.ReadActivity(0).Entries.Count);
            Assert.Equal(2, second.Capture().Sessions.Length);
        }
        hub = await StartAsync();
        Assert.Equal(4, hub.Runtime.Registry.Projects().Single().Acknowledged);
    }

    [Fact]
    public async Task MissingEventsAndAResetHistoryAreReportedNotHidden()
    {
        var project = Guid.NewGuid();
        using var node = await JoinAsync();
        await node.BeatAsync(project, 20, floor: 10);
        var item = node.Item(11, project, Guid.NewGuid());
        var answer = await node.SendAsync<SyncResponse>(NodeProtocol.Events(project.ToString("D")), new SyncRequest(node.Instance, 0, 10, 11, [item]));
        Assert.Equal(11, answer.Acknowledged);
        var health = Assert.Single(hub.Runtime.Status().Nodes);
        Assert.Equal(("degraded", 1, 9L), (health.State, health.Gaps, health.Lag));

        Assert.Equal("node-history-behind", Assert.Single((await node.BeatAsync(project, 3)).Projects).Problem);
        Assert.Contains(hub.Runtime.Status().Nodes.Single().Reasons, r => r.Contains("was reset", StringComparison.Ordinal));
        Assert.True(hub.Runtime.Forget(project.ToString("D")));
        Assert.Equal(new ProjectPosition(project.ToString("D"), 0, null), Assert.Single((await node.BeatAsync(project, 3)).Projects));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(5, 0, 6)]
    [InlineData(0, 7, 6)]
    public async Task InvalidRangesAreRefused(long after, long floor, long through)
    {
        var project = Guid.NewGuid();
        using var node = await JoinAsync();
        await node.BeatAsync(project, 6);
        var code = await RefusedAsync(() => node.SendAsync<SyncResponse>(NodeProtocol.Events(project.ToString("D")), new SyncRequest(node.Instance, after, floor, through, [])));
        Assert.Equal(after == 5 ? "position-mismatch" : "events-rejected", code);
    }

    [Fact]
    public async Task KeyRotationReplacesTheKeyAndNeedsProofOfTheNewOne()
    {
        var project = Guid.NewGuid();
        using var node = await JoinAsync();
        var next = NodeMembership.NewKey();
        using var nextKey = NodeMembership.Import(next);
        var text = Convert.ToBase64String(nextKey.ExportSubjectPublicKeyInfo());
        string Proof(ECDsa with) => Convert.ToBase64String(with.SignData(Encoding.UTF8.GetBytes(NodeAgent.RotationText(node.Id, text)), HashAlgorithmName.SHA256));
        using (var old = NodeMembership.Import(node.Key))
            Assert.Equal("invalid-request", await RefusedAsync(() => node.SendAsync<SyncResponse>(NodeProtocol.Rotate, new RotateRequest(text, Proof(old)))));
        await node.SendAsync<SyncResponse>(NodeProtocol.Rotate, new RotateRequest(text, Proof(nextKey)));
        Assert.Equal("invalid-signature", await RefusedAsync(() => node.BeatAsync(project, 0)));
        node.Key = next;
        await node.BeatAsync(project, 0);
    }

    [Fact]
    public async Task OneIdentityOnTwoComputersIsDetected()
    {
        var project = Guid.NewGuid();
        using var node = await JoinAsync();
        await node.BeatAsync(project, 0);
        var first = node.Instance;
        node.Instance = Guid.NewGuid().ToString("N");
        await node.BeatAsync(project, 0);
        node.Instance = first;
        Assert.Equal("duplicate-identity", await RefusedAsync(() => node.BeatAsync(project, 0)));
        Assert.Contains(hub.Runtime.Status().Nodes.Single().Reasons, r => r.StartsWith("Two computers", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeletedSessionStaysDeletedWhenItsNodeSendsMore()
    {
        var (project, session, kept) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var node = await JoinAsync();
        await node.BeatAsync(project, 3);
        await node.SyncAsync(project, 0, node.Item(1, project, session), node.Item(2, project, kept));
        Assert.True(hub.Runtime.Delete(project.ToString("D"), session.ToString("D")));
        Assert.Equal(3, (await node.SyncAsync(project, 2, node.Item(3, project, session))).Acknowledged);
        Assert.Equal(kept.ToString("D"), Assert.Single(hub.Runtime.Snapshot(project.ToString("D"))!.Sessions).Id);
    }

    [Fact]
    public async Task HealthComesOnlyFromSignedContact()
    {
        var project = Guid.NewGuid();
        using var node = await JoinAsync();
        Assert.Equal("unknown", hub.Runtime.Status().Nodes.Single().State);
        await node.BeatAsync(project, 0);
        Assert.Equal("online", hub.Runtime.Status().Nodes.Single().State);
        clock.Advance(NodeHealth.OfflineAfter + TimeSpan.FromSeconds(1));
        var offline = hub.Runtime.Status().Nodes.Single();
        Assert.Equal("offline", offline.State);
        Assert.StartsWith("No signed contact", offline.Reasons.Single());
        await hub.DisposeAsync();
        hub = await StartAsync();
        Assert.Equal("unknown", hub.Runtime.Status().Nodes.Single().State);
        clock.Advance(NodeHealth.OfflineAfter);
        Assert.Equal("offline", hub.Runtime.Status().Nodes.Single().State);
    }

    [Theory]
    [InlineData(1000, 0, 30, "online")]
    [InlineData(1001, 0, 0, "degraded")]
    [InlineData(0, 1, 0, "degraded")]
    [InlineData(0, 0, -31, "degraded")]
    public void ConnectedNodeIsDegradedOnlyForAStatedReason(long lag, int gaps, double skew, string expected)
    {
        var now = clock.GetUtcNow();
        var (health, reasons) = NodeHealth.Evaluate(new(now, now, now, skew, lag, gaps, []), now);
        Assert.Equal((expected, expected == "online" ? 0 : 1), (health, reasons.Count));
    }

    [Fact]
    public void JoinTicketRoundTripsAndRejectsDamage()
    {
        var ticket = new JoinTicket(new("https://atlas.example.net:47821/"), new string('a', 64), new string('b', 64));
        Assert.Equal(ticket, JoinTicket.Parse(ticket.ToString()));
        foreach (var text in new[] { "", "atlas-join-1.", ticket.ToString()[..^4], ticket.ToString() + "%", new JoinTicket(ticket.Hub, "zz", ticket.Code).ToString() })
            Assert.Null(JoinTicket.Parse(text));
    }
}
