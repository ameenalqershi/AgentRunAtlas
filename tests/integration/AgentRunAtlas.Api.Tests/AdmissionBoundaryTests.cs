using System.Net;
using System.Security.Claims;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security;
using AgentRunAtlas.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Primitives;

namespace AgentRunAtlas.Api.Tests;

public sealed class AdmissionBoundaryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-api-admission-").FullName;
    private readonly SourceScope scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.CodexCli, new(Guid.NewGuid()));
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private (FeedAccess Access, DefaultHttpContext Http, SqliteEventStore Store) Setup(TimeProvider? clock = null)
    {
        var store = new SqliteEventStore(Path.Combine(root, "feed.db"));
        var (grant, token) = ReadAccessGrant.Issue(scope, now, TimeSpan.FromMinutes(1));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Host = new HostString("127.0.0.1", 4321);
        http.Request.Headers.Authorization = "Bearer " + token;
        return (new(store, scope, grant, clock), http, store);
    }

    [Fact]
    public void StartupAndInvalidHeaderMultiplicityFailClosed()
    {
        var (access, http, _) = Setup();
        var policy = new LocalRequestPolicy(4321);
        Assert.Equal(503, LocalFeedHost.AdmissionStatus(http, null, access));
        Assert.Equal(0, LocalFeedHost.AdmissionStatus(http, policy, access));
        http.Request.Headers.Host = default;
        Assert.Equal(403, LocalFeedHost.AdmissionStatus(http, policy, access));
        http.Request.Host = new HostString("127.0.0.1", 4321);
        http.Request.Headers.Origin = new StringValues(["http://127.0.0.1:4321", "http://127.0.0.1:4321"]);
        Assert.Equal(403, LocalFeedHost.AdmissionStatus(http, policy, access));
        http.Request.Headers.Origin = "http://127.0.0.1:4321";
        Assert.Equal(0, LocalFeedHost.AdmissionStatus(http, policy, access));
        LocalFeedHost.ValidateListener(new Uri("http://127.0.0.1:4321"));
        Assert.Throws<InvalidOperationException>(() => LocalFeedHost.ValidateListener(new Uri("https://127.0.0.1:4321")));
        Assert.Throws<InvalidOperationException>(() => LocalFeedHost.ValidateListener(new Uri("http://0.0.0.0:4321")));
    }

    [Fact]
    public void SnapshotRechecksAuthorizationAfterRead()
    {
        var (access, http, _) = Setup(new SequenceClock(now, 0));
        var result = LocalFeedHost.ReadSnapshot(http, access, 0, 32, null);
        Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }
    [Theory]
    [InlineData(0, "Access denied.")]
    [InlineData(1, "Access expired.")]
    [InlineData(2, "Access expired.")]
    public async Task ExpiryAtEachSubscriptionBoundaryNeverLeaksPage(int validCalls, string message)
    {
        var (access, http, store) = Setup(new SequenceClock(now, validCalls));
        var session = new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, new(Guid.NewGuid()));
        var ev = new AgentEvent(SchemaVersion.Current, new(session, scope.Generation, 0), EventKind.SessionStarted,
            new(null, now, SourceTimeKind.Unknown), new(EvidenceKind.Reported));
        Assert.Equal(CommitStatus.Committed, store.Commit(scope, new(0), new(10), [ev], [new(0, 10, RangeKind.Event)]).Status);
        using var hub = new FeedHub(access) { Context = new Caller(http) };
        await using var stream = hub.Subscribe(0, CancellationToken.None).GetAsyncEnumerator();
        var ex = await Assert.ThrowsAsync<HubException>(async () => await stream.MoveNextAsync());
        Assert.Equal(message, ex.Message);
        Assert.Equal(8, access.StreamSlots.CurrentCount);
        Assert.Empty(access.Credits);
    }

    [Fact]
    public async Task AlreadyCanceledSubscriptionReleasesSlotWithoutReading()
    {
        var (access, http, _) = Setup();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        using var hub = new FeedHub(access) { Context = new Caller(http) };
        await using var stream = hub.Subscribe(0, cancel.Token).GetAsyncEnumerator();
        Assert.False(await stream.MoveNextAsync());
        Assert.Equal(8, access.StreamSlots.CurrentCount);
        Assert.Empty(access.Credits);
    }
    private sealed class SequenceClock(DateTimeOffset now, int validCalls) : TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref calls) <= validCalls ? now : now.AddMinutes(2);
    }
    private sealed class ContextFeature(HttpContext http) : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; } = http;
    }
    private sealed class Caller : HubCallerContext
    {
        public Caller(HttpContext http) { Features.Set<IHttpContextFeature>(new ContextFeature(http)); }
        public override string ConnectionId => "fixture";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => throw new InvalidOperationException("Unexpected abort");
    }
    public void Dispose() => Directory.Delete(root, true);
}
