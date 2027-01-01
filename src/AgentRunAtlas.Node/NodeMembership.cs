using System.Security.Cryptography;

namespace AgentRunAtlas.Node;

/// <summary>This computer's membership of one hub. It holds a private key, so the host stores it in an
/// owner-only file.</summary>
/// <param name="PendingKey">A new key that the hub may or may not have accepted yet.</param>
/// <param name="Shared">Projects whose session metadata the owner chose to send.</param>
public sealed record NodeMembership(int Schema, Uri Hub, string Pin, string NodeId, string Name, byte[] PrivateKey, byte[]? PendingKey,
    DateTimeOffset JoinedAt, DateTimeOffset KeyCreatedAt, IReadOnlyList<Guid> Shared)
{
    public bool SameMembership(NodeMembership other) => NodeId == other.NodeId && Hub == other.Hub && Pin == other.Pin &&
        (PrivateKey.AsSpan().SequenceEqual(other.PrivateKey) || PendingKey is not null && PendingKey.AsSpan().SequenceEqual(other.PrivateKey));
    public byte[] PublicKey()
    {
        using var key = Import(PrivateKey);
        return key.ExportSubjectPublicKeyInfo();
    }
    public static byte[] NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKey();
    }
    public static ECDsa Import(byte[] pkcs8)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        return key;
    }
}
