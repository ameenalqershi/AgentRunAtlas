using AgentRunAtlas.Storage;
using Microsoft.AspNetCore.Http;

namespace AgentRunAtlas.Api;

public sealed class FeedAccess
{
    private readonly ReadAccessGrant grant;
    private readonly SourceScope scope;
    private readonly TimeProvider clock;
    internal CommittedFeed Feed { get; }
    internal SemaphoreSlim StreamSlots { get; } = new(8, 8);
    internal System.Collections.Concurrent.ConcurrentDictionary<string, FeedCredit> Credits { get; } = new();
    internal TimeSpan AckTimeout { get; }
    public FeedAccess(SqliteEventStore store, SourceScope scope, ReadAccessGrant grant, TimeProvider? clock = null, TimeSpan? ackTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(grant);
        (this.scope, this.grant, this.clock) = (scope, grant, clock ?? TimeProvider.System);
        Feed = new(store, scope);
        AckTimeout = ackTimeout ?? TimeSpan.FromSeconds(10);
        if (AckTimeout <= TimeSpan.Zero || AckTimeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(ackTimeout));
    }
    internal string? Token(HttpContext? context)
    {
        if (context is null || context.Request.Headers.Authorization.Count != 1)
            return null;
        var value = context.Request.Headers.Authorization.ToString();
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..] : null;
    }
    internal bool Allows(string? token) => grant.Allows(scope, token, clock.GetUtcNow());
}
