using System.Security.Cryptography;
using System.Text;

namespace AgentRunAtlas.Security;

[Flags]
public enum AccessRights { None = 0, Read = 1, Ingest = 2, Export = 4, Delete = 8, Control = 16 }

/// <summary>One bearer credential. <paramref name="Project"/> is null for every project of the owner.</summary>
public sealed record AccessSession(string Id, AccessRights Rights, string? Project, DateTimeOffset ExpiresAt, DateTimeOffset RenewableUntil)
{
    public bool Allows(AccessRights required, string? project) => (Rights & required) == required &&
        (Project is null || project is not null && string.Equals(Project, project, StringComparison.Ordinal));
}

/// <summary>In-memory access sessions of one host process. Only digests of secrets are kept, so a
/// restart invalidates every credential.</summary>
public sealed class AccessRegistry(TimeProvider? clock = null)
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(1), MaxRenewal = TimeSpan.FromHours(12), LaunchLifetime = TimeSpan.FromMinutes(2);
    private const int MaxSessions = 256, MaxLaunchCodes = 32;
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, AccessSession> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> launches = new(StringComparer.Ordinal);

    public (AccessSession Session, string Token) Issue(AccessRights rights, string? project = null, TimeSpan? lifetime = null)
    {
        var duration = lifetime ?? SessionLifetime;
        if (rights == AccessRights.None || duration <= TimeSpan.Zero || duration > MaxRenewal || project is { Length: 0 or > 64 })
            throw new ArgumentException("Bounded rights, project and lifetime required.");
        var now = clock.GetUtcNow();
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var session = new AccessSession(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), rights, project, now + duration, now + MaxRenewal);
        lock (gate)
        {
            Expire(now);
            if (sessions.Count >= MaxSessions)
                throw new InvalidOperationException("Access session capacity reached.");
            sessions.Add(Digest(token), session);
        }
        return (session, token);
    }

    /// <summary>Single-use code that a local command places in a browser address fragment. The
    /// browser exchanges it at once, so a credential never stays in history or in a server log.</summary>
    public string IssueLaunchCode()
    {
        var now = clock.GetUtcNow();
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (gate)
        {
            Expire(now);
            if (launches.Count >= MaxLaunchCodes)
                launches.Remove(launches.MinBy(l => l.Value).Key);
            launches.Add(Digest(code), now + LaunchLifetime);
        }
        return code;
    }

    public (AccessSession Session, string Token)? Redeem(string? code, AccessRights rights)
    {
        if (!WellFormed(code))
            return null;
        lock (gate)
        {
            if (!launches.Remove(Digest(code!), out var expires) || clock.GetUtcNow() >= expires)
                return null;
        }
        return Issue(rights);
    }

    public AccessSession? Authenticate(string? token)
    {
        if (!WellFormed(token))
            return null;
        lock (gate)
            return sessions.TryGetValue(Digest(token!), out var session) && clock.GetUtcNow() < session.ExpiresAt ? session : null;
    }

    public AccessSession? Renew(string? token)
    {
        if (!WellFormed(token))
            return null;
        var now = clock.GetUtcNow();
        lock (gate)
        {
            var digest = Digest(token!);
            if (!sessions.TryGetValue(digest, out var session) || now >= session.ExpiresAt || now >= session.RenewableUntil)
                return null;
            var until = now + SessionLifetime;
            return sessions[digest] = session with { ExpiresAt = until < session.RenewableUntil ? until : session.RenewableUntil };
        }
    }

    public bool Revoke(string? token)
    {
        if (!WellFormed(token))
            return false;
        lock (gate)
            return sessions.Remove(Digest(token!));
    }

    private void Expire(DateTimeOffset now)
    {
        foreach (var key in sessions.Where(s => now >= s.Value.ExpiresAt).Select(s => s.Key).ToArray())
            sessions.Remove(key);
        foreach (var key in launches.Where(l => now >= l.Value).Select(l => l.Key).ToArray())
            launches.Remove(key);
    }
    private static bool WellFormed(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
}

/// <summary>Proof that a local command can read the owner key. It is bound to one running host
/// instance, so a captured value is useless after that host stops.</summary>
public static class OwnerProof
{
    public const string Scheme = "Atlas-Owner";
    public static string Create(ReadOnlySpan<byte> ownerKey, string instanceId)
    {
        if (ownerKey.Length != 32 || string.IsNullOrEmpty(instanceId) || instanceId.Length > 128)
            throw new ArgumentException("Owner key and host instance required.");
        return Convert.ToHexStringLower(HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes("atlas-owner-proof-v1|" + instanceId)));
    }
    public static bool Verify(ReadOnlySpan<byte> ownerKey, string instanceId, string? proof) => proof is { Length: 64 } &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Create(ownerKey, instanceId)), Encoding.UTF8.GetBytes(proof));
}
