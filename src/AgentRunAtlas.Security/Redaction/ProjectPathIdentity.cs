using System.Security.Cryptography;
using System.Text;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Security.Redaction;

/// <summary>Keyed identity for a path inside one approved project root. Provider adapters store
/// this opaque value instead of the path. The local host can name it again only by hashing files
/// that it may already list. Classification is lexical and never opens the file.</summary>
public sealed class ProjectPathIdentity : IDisposable
{
    public const int MaxPathLength = 4096;
    private readonly byte[] key;
    private readonly string root;

    public ProjectPathIdentity(ReadOnlySpan<byte> ownerKey, AtlasId device, AtlasId project, string approvedRoot)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        if (ownerKey.Length != 32 || !Path.IsPathFullyQualified(approvedRoot))
            throw new ArgumentException("A 32-byte owner key and absolute approved root are required.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot));
        key = HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes($"atlas-project-path-v1|{device}|{project}"));
    }

    /// <summary>Identifies an absolute path, or a path relative to <paramref name="workingDirectory"/>.
    /// Returns null for anything outside the approved root.</summary>
    public AtlasId? Identify(string? path, string? workingDirectory = null)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength || path.Any(char.IsControl))
            return null;
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                if (workingDirectory is null || !Path.IsPathFullyQualified(workingDirectory))
                    return null;
                path = Path.Combine(workingDirectory, path);
            }
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.Ordinal) ? Create(full[prefix.Length..].Replace('\\', '/')) : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Identifies an already validated, slash-separated path relative to the root.</summary>
    public AtlasId Create(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        return new(new Guid(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(relativePath)).AsSpan(0, 16)));
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}
