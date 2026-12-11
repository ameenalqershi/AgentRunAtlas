using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.SignalR;

namespace AgentRunAtlas.Api;

public sealed class FeedHub(FeedAccess access) : Hub
{
    public async IAsyncEnumerable<FeedPage> Subscribe(long offset,[EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var token=access.Token(Context.GetHttpContext());
        if(!access.Allows(token)) throw new HubException("Access denied.");
        if(!access.StreamSlots.Wait(0)) throw new HubException("Stream capacity exhausted.");
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,Context.ConnectionAborted);
        try
        {
            while(!linked.IsCancellationRequested)
            {
                if(!access.Allows(token)) throw new HubException("Access expired.");
                FeedPage page;
                try { page=access.Feed.Read(offset); }
                catch(Exception ex) when(ex is ArgumentException or InvalidDataException)
                { throw new HubException("Invalid checkpoint; reload snapshot."); }
                if(!access.Allows(token)) throw new HubException("Access expired.");
                if(page.Records.Count!=0)
                {
                    offset=page.NextOffset;
                    yield return page;
                }
                else await Task.Delay(250,linked.Token);
            }
        }
        finally { access.StreamSlots.Release(); }
    }
}
