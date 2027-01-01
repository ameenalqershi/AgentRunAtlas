using System.Net;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Security.Tests;

public class LocalTrustTests
{
    [Theory]
    [InlineData("127.0.0.1", "localhost:4321", null, LocalRequestDecision.Allowed)]
    [InlineData("::1", "[::1]:4321", "http://[::1]:4321", LocalRequestDecision.Allowed)]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1:4321", null, LocalRequestDecision.Allowed)]
    [InlineData("192.0.2.1", "localhost:4321", null, LocalRequestDecision.NonLoopback)]
    [InlineData("::ffff:192.0.2.1", "localhost:4321", null, LocalRequestDecision.NonLoopback)]
    [InlineData(null, "localhost:4321", null, LocalRequestDecision.NonLoopback)]
    [InlineData("127.0.0.1", null, null, LocalRequestDecision.InvalidHost)]
    [InlineData("127.0.0.1", "localhost:4322", null, LocalRequestDecision.InvalidHost)]
    [InlineData("127.0.0.1", "evil.test:4321", null, LocalRequestDecision.InvalidHost)]
    [InlineData("127.0.0.1", "localhost:4321,evil.test", null, LocalRequestDecision.InvalidHost)]
    [InlineData("127.0.0.1", "localhost:4321 ", null, LocalRequestDecision.InvalidHost)]
    [InlineData("127.0.0.1", "localhost:4321", "https://localhost:4321", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "localhost:4321", "http://evil.test:4321", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "localhost:4321", "http://127.0.0.1:4321", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "localhost:4321", "null", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "localhost:4321", "", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "localhost:4321", "http://localhost:4321/", LocalRequestDecision.InvalidOrigin)]
    public void LocalBoundary(string? peer, string? host, string? origin, LocalRequestDecision expected)
        => Assert.Equal(expected, new LocalRequestPolicy(4321).Evaluate(peer is null ? null : IPAddress.Parse(peer), host, origin));

    /// <summary>A tunnel on this computer keeps the peer on loopback and sends its public name.</summary>
    [Theory]
    [InlineData("127.0.0.1", "atlas.example.net", null, LocalRequestDecision.Allowed)]
    [InlineData("127.0.0.1", "atlas.example.net", "https://atlas.example.net", LocalRequestDecision.Allowed)]
    [InlineData("127.0.0.1", "atlas.example.net", "http://atlas.example.net", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "atlas.example.net", "https://evil.example", LocalRequestDecision.InvalidOrigin)]
    [InlineData("127.0.0.1", "localhost:4321", "https://atlas.example.net", LocalRequestDecision.InvalidOrigin)]
    [InlineData("203.0.113.9", "atlas.example.net", null, LocalRequestDecision.NonLoopback)]
    [InlineData("127.0.0.1", "evil.example", null, LocalRequestDecision.InvalidHost)]
    public void PublicOriginAddsOneNameAndNothingElse(string peer, string host, string? origin, LocalRequestDecision expected)
        => Assert.Equal(expected, new LocalRequestPolicy(4321, new("https://atlas.example.net")).Evaluate(IPAddress.Parse(peer), host, origin));

    [Theory]
    [InlineData("http://atlas.example.net")]
    [InlineData("https://atlas.example.net/path")]
    [InlineData("https://user@atlas.example.net")]
    public void PublicOriginMustBeAPlainHttpsAddress(string origin) => Assert.Throws<ArgumentException>(() => new LocalRequestPolicy(4321, new(origin)));

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void InvalidPort(int port) => Assert.Throws<ArgumentOutOfRangeException>(() => new LocalRequestPolicy(port));

    [Fact]
    public void GrantIsScopedExpiringAndRevocable()
    {
        var now = DateTimeOffset.UnixEpoch;
        var (grant, token) = ScopedGrant.Issue("project-A", LocalCapability.ReadMetadata, now, TimeSpan.FromMinutes(1));
        Assert.True(grant.Allows(token, "project-A", LocalCapability.ReadMetadata, now));
        Assert.False(grant.Allows(token, "project-B", LocalCapability.ReadMetadata, now));
        Assert.False(grant.Allows(token, "project-a", LocalCapability.ReadMetadata, now));
        Assert.False(grant.Allows(token, "project-A", LocalCapability.IngestMetadata, now));
        Assert.False(grant.Allows(token, "project-A", (LocalCapability)999, now));
        Assert.False(grant.Allows(null, "project-A", LocalCapability.ReadMetadata, now));
        Assert.False(grant.Allows(new string('?', 64), "project-A", LocalCapability.ReadMetadata, now));
        var (_, other) = ScopedGrant.Issue("project-A", LocalCapability.ReadMetadata, now, TimeSpan.FromMinutes(1));
        Assert.False(grant.Allows(other, "project-A", LocalCapability.ReadMetadata, now));
        Assert.False(grant.Allows(token, "project-A", LocalCapability.ReadMetadata, now.AddMinutes(1)));
        grant.Revoke();
        Assert.False(grant.Allows(token, "project-A", LocalCapability.ReadMetadata, now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(61)]
    public void RejectInvalidLifetime(int minutes)
        => Assert.Throws<ArgumentOutOfRangeException>(() => ScopedGrant.Issue("p", LocalCapability.ReadMetadata, DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(minutes)));
}
