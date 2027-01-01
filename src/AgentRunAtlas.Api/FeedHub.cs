using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.SignalR;

namespace AgentRunAtlas.Api;

public sealed class FeedHub(FeedAccess access) : Hub
{
    public void Acknowledge(long nextOffset)
    {
        if (!access.Allows(access.Token(Context.GetHttpContext())) ||
           !access.Credits.TryGetValue(Context.ConnectionId, out var credit) ||
           !credit.Acknowledge(nextOffset))
            throw new HubException("Invalid acknowledgement.");
    }

    public async IAsyncEnumerable<FeedPage> Subscribe(long offset, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var token = access.Token(Context.GetHttpContext());
        if (!access.Allows(token))
            throw new HubException("Access denied.");
        if (!access.StreamSlots.Wait(0))
            throw new HubException("Stream capacity exhausted.");
        var credit = new FeedCredit();
        if (!access.Credits.TryAdd(Context.ConnectionId, credit))
        {
            access.StreamSlots.Release();
            throw new HubException("Only one subscription per connection.");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Context.ConnectionAborted);
        try
        {
            while (!linked.IsCancellationRequested)
            {
                if (!access.Allows(token))
                    throw new HubException("Access expired.");
                FeedPage page;
                try
                { page = access.Feed.Read(offset); }
                catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
                { throw new HubException("Invalid checkpoint; reload snapshot."); }
                if (!access.Allows(token))
                    throw new HubException("Access expired.");
                if (page.Records.Count != 0)
                {
                    offset = page.NextOffset;
                    var acknowledged = credit.Offer(offset);
                    yield return page;
                    try
                    { await acknowledged.WaitAsync(access.AckTimeout, linked.Token); }
                    catch (TimeoutException) { throw new HubException("Acknowledgement timed out; resume from applied offset."); }
                }
                else
                    await Task.Delay(250, linked.Token);
            }
        }
        finally
        {
            access.Credits.TryRemove(Context.ConnectionId, out _);
            access.StreamSlots.Release();
        }
    }
}
