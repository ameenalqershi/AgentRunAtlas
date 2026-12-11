using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Storage;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentRunAtlas.Api.Tests;

public sealed class FeedTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("ara-api-").FullName;
    private readonly SourceScope scope=new(new(Guid.NewGuid()),new(Guid.NewGuid()),AgentProvider.CodexCli,new(Guid.NewGuid()));
    private readonly AtlasId session=new(Guid.NewGuid());
    private SqliteEventStore Store()=>new(Path.Combine(root,"db.sqlite"));
    private AgentEvent Event(long position,SourceScope? source=null)
    {
        var s=source??scope;
        return new(SchemaVersion.Current,new(new SessionKey(s.DeviceId,s.ProjectId,s.Provider,session),s.Generation,position),
            EventKind.SessionStarted,new(null,DateTimeOffset.UnixEpoch,SourceTimeKind.Unknown),new(EvidenceKind.Reported));
    }
    private void Commit(SqliteEventStore store,long start,SourceScope? source=null)
    {
        var s=source??scope;
        Assert.Equal(CommitStatus.Committed,store.Commit(s,new(start),new(start+10),[Event(start,s)],[new(start,start+10,RangeKind.Event)]).Status);
    }

    private static HubConnection Connect(Uri address,string token,HttpTransportType transport=HttpTransportType.WebSockets)=>new HubConnectionBuilder()
        .WithUrl(new Uri(address,"/live"),o=>
        {
            o.Transports=transport;
            o.AccessTokenProvider=()=>Task.FromResult<string?>(token);
        }).Build();

    [Fact]
    public void SnapshotPinsWatermarkAcrossNewCommits()
    {
        var store=Store();
        Commit(store,0); Commit(store,10);
        var feed=new CommittedFeed(store,scope);
        var first=feed.Read(0,1);
        Assert.Equal(20,first.HighWatermark);
        Assert.Equal(10,first.NextOffset);
        Commit(store,20);
        var second=feed.Read(first.NextOffset,1,first.HighWatermark);
        Assert.Equal(20,second.HighWatermark);
        Assert.Equal(20,second.NextOffset);
        Assert.Single(second.Records);
        Assert.Equal(30,feed.Read(20).NextOffset);
        Assert.Throws<ArgumentException>(()=>feed.Read(0,65));
        Assert.Throws<ArgumentException>(()=>feed.Read(0,32,15));
        Assert.Throws<InvalidDataException>(()=>feed.Read(5));
    }

    [Fact]
    public async Task RealHttpRejectsCrossSourceTokenForeignOriginAndQueryToken()
    {
        var store=Store(); Commit(store,0);
        var foreign=new SourceScope(scope.DeviceId,new(Guid.NewGuid()),scope.Provider,scope.Generation);
        Commit(store,0,foreign);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        var (_,wrong)=ReadAccessGrant.Issue(foreign,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant);
        using var client=new HttpClient{BaseAddress=host.Address};
        using var anonymous=await client.GetAsync("/snapshot");
        Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",wrong);
        using var denied=await client.GetAsync("/snapshot");
        Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var origin=new HttpRequestMessage(HttpMethod.Get,"/snapshot");
        origin.Headers.Add("Origin","http://evil.invalid");
        using var cross=await client.SendAsync(origin);
        Assert.Equal(HttpStatusCode.Forbidden,cross.StatusCode);
        using var query=await client.GetAsync("/snapshot?access_token=synthetic");
        Assert.Equal(HttpStatusCode.Unauthorized,query.StatusCode);
        var page=await client.GetFromJsonAsync<FeedPage>("/snapshot");
        Assert.Equal(10,page!.NextOffset);
        var record=Assert.Single(page.Records);
        Assert.Equal(scope.ProjectId.ToString(),record.Event!.Identity.Scope.ProjectId);
        grant.Revoke();
        using var revoked=await client.GetAsync("/snapshot");
        Assert.Equal(HttpStatusCode.Unauthorized,revoked.StatusCode);
    }

    [Fact]
    public async Task RealSignalRResumesAfterDisconnectWithoutMissingCommittedRecords()
    {
        var store=Store(); Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant);
        var snapshot=new CommittedFeed(store,scope).Read(0);
        Commit(store,10); // between snapshot and subscription
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using(var connection=Connect(host.Address,token))
        {
            await connection.StartAsync(timeout.Token);
            await using var stream=connection.StreamAsync<FeedPage>("Subscribe",snapshot.HighWatermark,timeout.Token).GetAsyncEnumerator(timeout.Token);
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(10,Assert.Single(stream.Current.Records).Start);
            Assert.Equal(20,stream.Current.NextOffset);
        }
        // Disconnected; a committed rejection and event arrive, then reconnect at last acknowledged offset.
        Assert.Equal(CommitStatus.Committed,store.Commit(scope,new(20),new(30),[],[new(20,30,RangeKind.InvalidJson)]).Status);
        Commit(store,30);
        await using(var connection=Connect(host.Address,token))
        {
            await connection.StartAsync(timeout.Token);
            await using var stream=connection.StreamAsync<FeedPage>("Subscribe",20L,timeout.Token).GetAsyncEnumerator(timeout.Token);
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal(new long[]{20,30},stream.Current.Records.Select(x=>x.Start));
            Assert.Equal(40,stream.Current.NextOffset);
            Assert.Null(stream.Current.Records[0].Event);
        }
    }

    [Fact]
    public async Task RealSignalRRejectsInvalidCheckpoint()
    {
        var store=Store(); Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection=Connect(host.Address,token);
        await connection.StartAsync(timeout.Token);
        await using var stream=connection.StreamAsync<FeedPage>("Subscribe",5L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        await Assert.ThrowsAsync<HubException>(async()=>await stream.MoveNextAsync());
    }


    [Fact]
    public async Task LongPollingRequiresAcknowledgementAndResumes()
    {
        var store=Store(); Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var connection=Connect(host.Address,token,HttpTransportType.LongPolling);
        await connection.StartAsync(timeout.Token);
        await using var stream=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(10,stream.Current.NextOffset);
        await Assert.ThrowsAsync<HubException>(()=>connection.InvokeAsync("Acknowledge",999L,timeout.Token));
        Commit(store,10);
        await connection.InvokeAsync("Acknowledge",10L,timeout.Token);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(20,stream.Current.NextOffset);
        await connection.InvokeAsync("Acknowledge",20L,timeout.Token);
    }

    [Fact]
    public async Task UnacknowledgedPageTimesOutWithoutSendingNextPage()
    {
        var store=Store(); Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant,ackTimeout:TimeSpan.FromSeconds(1));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection=Connect(host.Address,token);
        await connection.StartAsync(timeout.Token);
        await using var stream=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await stream.MoveNextAsync());
        Commit(store,10);
        await Assert.ThrowsAsync<HubException>(async()=>await stream.MoveNextAsync());
        // New subscription starts at last applied offset after previous credit was released.
        await using var resumed=connection.StreamAsync<FeedPage>("Subscribe",10L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await resumed.MoveNextAsync());
        Assert.Equal(20,resumed.Current.NextOffset);
    }

    [Fact]
    public async Task ExpiredGrantStopsExistingStreamAndSnapshot()
    {
        var store=Store(); Commit(store,0);
        var clock=new ManualClock(DateTimeOffset.UtcNow);
        var (grant,token)=ReadAccessGrant.Issue(scope,clock.GetUtcNow(),TimeSpan.FromMinutes(1));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant,clock:clock);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection=Connect(host.Address,token);
        await connection.StartAsync(timeout.Token);
        await using var stream=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await stream.MoveNextAsync());
        await connection.InvokeAsync("Acknowledge",10L,timeout.Token);
        clock.Advance(TimeSpan.FromMinutes(2));
        Commit(store,10);
        await Assert.ThrowsAsync<HubException>(async()=>await stream.MoveNextAsync());
        using var client=new HttpClient{BaseAddress=host.Address};
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var denied=await client.GetAsync("/snapshot",timeout.Token);
        Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
    }

    [Fact]
    public void FeedBoundariesAndCreditCannotSkipPages()
    {
        var store=Store();Commit(store,0);Commit(store,10);
        var feed=new CommittedFeed(store,scope);
        Assert.Empty(feed.Read(0,32,0).Records);
        Assert.Equal(0,feed.Read(0,32,0).NextOffset);
        Assert.Throws<ArgumentException>(()=>feed.Read(0,32,21));
        Assert.Throws<ArgumentException>(()=>feed.Read(-1));
        Assert.Throws<ArgumentException>(()=>feed.Read(0,0));
        Assert.Throws<ArgumentException>(()=>feed.Read(10,32,0));
        var credit=new FeedCredit();
        var signal=credit.Offer(10);
        Assert.False(signal.IsCompleted);
        Assert.Throws<InvalidOperationException>(()=>{_ = credit.Offer(20);});
        Assert.False(credit.Acknowledge(20));
        Assert.True(credit.Acknowledge(10));Assert.True(signal.IsCompletedSuccessfully);
        Assert.False(credit.Acknowledge(10));
    }

    [Fact]
    public async Task SnapshotReturnsBadRequestOrConflictAndHostCancellationIsExplicit()
    {
        var store=Store();Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        Assert.False(grant.Allows(new SourceScope(scope.DeviceId,new(Guid.NewGuid()),scope.Provider,scope.Generation),token,DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentOutOfRangeException>(()=>new FeedAccess(store,scope,grant,ackTimeout:TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(()=>new FeedAccess(store,scope,grant,ackTimeout:TimeSpan.FromSeconds(61)));
        using var canceled=new CancellationTokenSource();canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>LocalFeedHost.StartAsync(store,scope,grant,canceled.Token));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant);
        using var client=new HttpClient{BaseAddress=host.Address};
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Basic",token);
        using var basic=await client.GetAsync("/snapshot");Assert.Equal(HttpStatusCode.Unauthorized,basic.StatusCode);
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var invalid=await client.GetAsync("/snapshot?limit=0");Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        using var conflict=await client.GetAsync("/snapshot?offset=5");Assert.Equal(HttpStatusCode.Conflict,conflict.StatusCode);
        using var future=await client.GetAsync("/snapshot?through=11");Assert.Equal(HttpStatusCode.BadRequest,future.StatusCode);
        using var foreign=new HttpRequestMessage(HttpMethod.Get,"/snapshot");foreign.Headers.Host="evil.invalid";
        using var denied=await client.SendAsync(foreign);Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
    }

    [Fact]
    public async Task EightActiveSubscriptionsRejectNinthAndReleaseAfterCancellation()
    {
        var store=Store();Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant,ackTimeout:TimeSpan.FromSeconds(45));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connections=new List<HubConnection>();
        var streams=new List<IAsyncEnumerator<FeedPage>>();
        try
        {
            for(int i=0;i<9;i++)
            {
                var connection=Connect(host.Address,token);connections.Add(connection);
                await connection.StartAsync(timeout.Token);
                var stream=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
                streams.Add(stream);
                if(i<8)Assert.True(await stream.MoveNextAsync());
                else await Assert.ThrowsAsync<HubException>(async()=>await stream.MoveNextAsync());
            }
            // All eight credits are deliberately unacknowledged.
            await streams[0].DisposeAsync();await connections[0].StopAsync(timeout.Token);
            // Server disconnect completion is asynchronous; retry only capacity rejection.
            bool admitted=false;
            while(!admitted)
            {
                timeout.Token.ThrowIfCancellationRequested();
                await using var retry=connections[8].StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
                try{admitted=await retry.MoveNextAsync();}
                catch(HubException ex) when(ex.Message.Contains("Stream capacity exhausted",StringComparison.Ordinal)){await Task.Delay(50,timeout.Token);}
            }
            Assert.True(admitted);
        }
        finally
        {
            foreach(var stream in streams)await stream.DisposeAsync();
            foreach(var connection in connections)await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task SingleConnectionCannotOpenTwoSubscriptionsOrAcknowledgeWithoutCredit()
    {
        var store=Store();Commit(store,0);
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant,ackTimeout:TimeSpan.FromSeconds(30));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection=Connect(host.Address,token);
        await connection.StartAsync(timeout.Token);
        await Assert.ThrowsAsync<HubException>(()=>connection.InvokeAsync("Acknowledge",10L,timeout.Token));
        await using var stream=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await stream.MoveNextAsync());
        await using(var second=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token))
        {
            var rejected=await Assert.ThrowsAsync<HubException>(async()=>await second.MoveNextAsync());
            Assert.Contains("Only one subscription",rejected.Message);
        }
        await connection.InvokeAsync("Acknowledge",10L,timeout.Token);
        Commit(store,10);
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(20,stream.Current.NextOffset);
    }

    [Fact]
    public async Task EmptyFeedWaitsForCommittedDataInsteadOfPublishingEmptyPage()
    {
        var store=Store();
        var (grant,token)=ReadAccessGrant.Issue(scope,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5));
        await using var host=await LocalFeedHost.StartAsync(store,scope,grant);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection=Connect(host.Address,token);
        await connection.StartAsync(timeout.Token);
        await using var stream=connection.StreamAsync<FeedPage>("Subscribe",0L,timeout.Token).GetAsyncEnumerator(timeout.Token);
        var next=stream.MoveNextAsync().AsTask();
        await Task.Delay(600,timeout.Token);
        Assert.False(next.IsCompleted);
        Commit(store,0);
        Assert.True(await next.WaitAsync(timeout.Token));
        Assert.Single(stream.Current.Records);
        Assert.Equal(10,stream.Current.NextOffset);
        await connection.InvokeAsync("Acknowledge",10L,timeout.Token);
    }

    private sealed class ManualClock(DateTimeOffset initial):TimeProvider
    {
        private long ticks=initial.UtcTicks;
        public override DateTimeOffset GetUtcNow()=>new(Interlocked.Read(ref ticks),TimeSpan.Zero);
        public void Advance(TimeSpan amount)=>Interlocked.Add(ref ticks,amount.Ticks);
    }

    public void Dispose()=>Directory.Delete(root,true);
}
