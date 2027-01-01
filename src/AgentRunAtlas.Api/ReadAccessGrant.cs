using AgentRunAtlas.Security;
using AgentRunAtlas.Storage;

namespace AgentRunAtlas.Api;

/// <summary>Owner-issued exact-source read capability, distinct from ingestion credentials.</summary>
public sealed class ReadAccessGrant
{
    private readonly SourceScope scope;
    private readonly ScopedGrant grant;
    private ReadAccessGrant(SourceScope scope, ScopedGrant grant) => (this.scope, this.grant) = (scope, grant);
    public static (ReadAccessGrant Grant, string Token) Issue(SourceScope scope, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var (grant, token) = ScopedGrant.Issue(scope.ProjectId.ToString(), LocalCapability.ReadMetadata, now, duration);
        return (new(scope, grant), token);
    }
    public bool Allows(SourceScope requested, string? token, DateTimeOffset now)
        => scope == requested && grant.Allows(token, scope.ProjectId.ToString(), LocalCapability.ReadMetadata, now);
    public void Revoke() => grant.Revoke();
}
