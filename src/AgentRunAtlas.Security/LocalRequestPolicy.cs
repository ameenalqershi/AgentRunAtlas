using System.Net;

namespace AgentRunAtlas.Security;

public enum LocalRequestDecision { Allowed, NonLoopback, InvalidHost, InvalidOrigin }

/// <summary>Fail-closed local HTTP boundary. Pass the actual socket peer, never a forwarded header.
/// The host must also bind to loopback and independently require authorization. An optional public
/// origin serves a tunnel or reverse proxy on this computer that terminates HTTPS.</summary>
public sealed class LocalRequestPolicy
{
    private readonly string[] hosts;
    private readonly Uri? publicOrigin;
    public LocalRequestPolicy(int port, Uri? publicOrigin = null)
    {
        if (publicOrigin is not null && !IsPublicOrigin(publicOrigin))
            throw new ArgumentException("A public origin is an https address without a path.", nameof(publicOrigin));
        this.publicOrigin = publicOrigin;
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        hosts = [$"127.0.0.1:{port}", $"localhost:{port}", $"[::1]:{port}"];
    }

    public static bool IsPublicOrigin(Uri origin) => origin is { IsAbsoluteUri: true, Scheme: "https", PathAndQuery: "/", Fragment: "", UserInfo: "" };

    public LocalRequestDecision Evaluate(IPAddress? peer, string? host, string? origin)
    {
        if (peer is null || !IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer))
            return LocalRequestDecision.NonLoopback;
        if (publicOrigin is not null && string.Equals(publicOrigin.Authority, host, StringComparison.OrdinalIgnoreCase))
            return origin is null || string.Equals("https://" + host, origin, StringComparison.OrdinalIgnoreCase) ? LocalRequestDecision.Allowed : LocalRequestDecision.InvalidOrigin;
        if (!hosts.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase)))
            return LocalRequestDecision.InvalidHost;
        // Absent Origin is allowed for non-browser clients, not a substitute for a grant.
        if (origin is not null && !string.Equals("http://" + host, origin, StringComparison.OrdinalIgnoreCase))
            return LocalRequestDecision.InvalidOrigin;
        return LocalRequestDecision.Allowed;
    }
}
