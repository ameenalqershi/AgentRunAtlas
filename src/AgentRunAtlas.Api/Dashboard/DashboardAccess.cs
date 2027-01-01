using AgentRunAtlas.Security;
using Microsoft.AspNetCore.Http;

namespace AgentRunAtlas.Api.Dashboard;

/// <summary>Resolves the single Authorization header of a request. Credentials in a query string or
/// cookie are never read, so another site cannot make a browser send them.</summary>
public sealed class DashboardAccess(AccessRegistry registry, Func<string, bool> isOwnerProof)
{
    private static readonly AccessSession Owner = new("owner", (AccessRights)31, null, DateTimeOffset.MaxValue, DateTimeOffset.MaxValue);
    public AccessRegistry Registry { get; } = registry;

    public static string? BearerToken(HttpContext? context) => Credential(context, "Bearer ");

    public AccessSession? Resolve(HttpContext? context)
    {
        if (BearerToken(context) is { } token)
            return Registry.Authenticate(token);
        return Credential(context, OwnerProof.Scheme + " ") is { } proof && isOwnerProof(proof) ? Owner : null;
    }

    private static string? Credential(HttpContext? context, string scheme)
    {
        if (context is null || context.Request.Headers.Authorization.Count != 1)
            return null;
        var value = context.Request.Headers.Authorization.ToString();
        return value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? value[scheme.Length..] : null;
    }
}
