using AgentRunAtlas.Storage;
using Microsoft.AspNetCore.Http;

namespace AgentRunAtlas.Api;

public sealed class FeedAccess
{
    private readonly ReadAccessGrant grant;
    private readonly SourceScope scope;
    private readonly TimeProvider clock;
    internal CommittedFeed Feed { get; }
    internal SemaphoreSlim StreamSlots { get; }=new(8,8);
    public FeedAccess(SqliteEventStore store,SourceScope scope,ReadAccessGrant grant,TimeProvider? clock=null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(grant);
        (this.scope,this.grant,this.clock)=(scope,grant,clock??TimeProvider.System);
        Feed=new(store,scope);
    }
    internal string? Token(HttpContext? context)
    {
        if(context is null || context.Request.Headers.Authorization.Count!=1) return null;
        var value=context.Request.Headers.Authorization.ToString();
        return value.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)?value[7..]:null;
    }
    internal bool Allows(string? token)=>grant.Allows(scope,token,clock.GetUtcNow());
}
