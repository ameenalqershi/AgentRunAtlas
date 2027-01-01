using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentRunAtlas.Security;

/// <summary>Signed request between a node and a hub. The signature covers the method, the target, the
/// time, a single-use nonce and the body, so no part can be changed or sent again.</summary>
public sealed record NodeSignature(string Node, string Time, string Nonce, string Value)
{
    public const string NodeHeader = "X-Atlas-Node", TimeHeader = "X-Atlas-Time", NonceHeader = "X-Atlas-Nonce", SignatureHeader = "X-Atlas-Signature";
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    public static NodeSignature Create(ECDsa key, string node, string method, string target, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        var time = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return new(node, time, nonce, Convert.ToBase64String(key.SignData(Content(node, method, target, time, nonce, body), HashAlgorithmName.SHA256)));
    }

    public DateTimeOffset? SentAt => long.TryParse(Time, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms < 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    public bool IsWellFormed => Node is { Length: 32 } && Nonce is { Length: 32 } && Node.All(char.IsAsciiHexDigitLower) && Nonce.All(char.IsAsciiHexDigitLower) && Value is { Length: > 0 and <= 128 };

    public bool Verify(ReadOnlySpan<byte> publicKey, string method, string target, ReadOnlySpan<byte> body)
    {
        try
        {
            using var key = ImportPublic(publicKey);
            return key.VerifyData(Content(Node, method, target, Time, Nonce, body), Convert.FromBase64String(Value), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return false; }
    }

    /// <summary>Accepts only a complete P-256 public key.</summary>
    public static ECDsa ImportPublic(ReadOnlySpan<byte> spki)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length || key.KeySize != 256)
                throw new CryptographicException("A P-256 key is required.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Short text that a person can compare on two screens.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> publicKey) => string.Join('-', Convert.ToHexString(SHA256.HashData(publicKey).AsSpan(0, 10)).Chunk(4).Select(c => new string(c)));

    private static byte[] Content(string node, string method, string target, string time, string nonce, ReadOnlySpan<byte> body) =>
        Encoding.UTF8.GetBytes($"atlas-node-v1\n{node}\n{method}\n{target}\n{time}\n{nonce}\n{Convert.ToHexStringLower(SHA256.HashData(body))}");
}
