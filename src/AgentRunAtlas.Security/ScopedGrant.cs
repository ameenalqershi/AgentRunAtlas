using System.Security.Cryptography;

namespace AgentRunAtlas.Security;

public enum LocalCapability { ReadMetadata = 1, IngestMetadata = 2 }

/// <summary>In-memory, single-project, single-capability bearer grant. No write/control capability.
/// Issuance must be wired only to an explicitly authorized owner. Not a replay-prevention protocol.</summary>
public sealed class ScopedGrant
{
    private readonly byte[] digest;
    private readonly string project;
    private readonly LocalCapability capability;
    private readonly DateTimeOffset issued, expires;
    private int revoked;

    private ScopedGrant(byte[] digest, string project, LocalCapability capability, DateTimeOffset issued, DateTimeOffset expires)
        => (this.digest, this.project, this.capability, this.issued, this.expires) = (digest, project, capability, issued, expires);

    public static (ScopedGrant Grant, string Token) Issue(string project, LocalCapability capability,
        DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        if (project.Length > 256)
            throw new ArgumentOutOfRangeException(nameof(project));
        if (!Enum.IsDefined(capability))
            throw new ArgumentOutOfRangeException(nameof(capability));
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        var secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            return (new ScopedGrant(SHA256.HashData(secret), project, capability, now, now.Add(lifetime)),
                Convert.ToHexString(secret));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public void Revoke() => Interlocked.Exchange(ref revoked, 1);

    public bool Allows(string? token, string? requestedProject, LocalCapability requestedCapability, DateTimeOffset now)
    {
        if (Volatile.Read(ref revoked) != 0 || now < issued || now >= expires ||
            !string.Equals(project, requestedProject, StringComparison.Ordinal) ||
            capability != requestedCapability || token is null || token.Length != 64)
            return false;
        byte[] bytes;
        try
        { bytes = Convert.FromHexString(token); }
        catch (FormatException) { return false; }
        try
        { return CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
