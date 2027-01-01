using System.Security.Cryptography;
using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Providers.Claude;

public sealed record ClaudeSource(AtlasId Id, SessionKey Session);
public sealed record ClaudeDiscovery(IReadOnlyList<ClaudeSource> Sources, bool Complete, int EntriesExamined, int Rejected);

/// <summary>Explicit owner allowlist of Claude projects directories. Enumeration is a
/// bounded hint on owner-controlled topology; every content open is handle-relative
/// and identity checked. Never search the whole user's home or open unapproved logs.</summary>
public sealed class ClaudeSourceCatalog : IDisposable
{
    private readonly string projectsRoot;
    private readonly string[] approved;
    private readonly PinnedSourceRoot pinned;
    private readonly AtlasId device, project;
    private readonly byte[] key;
    private readonly object gate = new();
    private readonly int budget;
    private Dictionary<AtlasId, Entry> entries = [];
    private bool disposed;
    private sealed record Entry(ClaudeSource Source, string Relative, Guid ProviderSession, SourceFileIdentity Identity);

    public ClaudeSourceCatalog(string authorizedProjectsRoot, IEnumerable<string> approvedProjectDirectories,
        AtlasId device, AtlasId project, ReadOnlySpan<byte> ownerKey, int entryBudget = 4096)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(approvedProjectDirectories);
        if (!Path.IsPathFullyQualified(authorizedProjectsRoot) || ownerKey.Length != 32 || entryBudget is < 1 or > 10000)
            throw new ArgumentException("Authorized bounded catalog required.");
        approved = approvedProjectDirectories.Take(129).ToArray();
        if (approved.Length is < 1 or > 128 || approved.Any(x => !SafeName(x)) ||
            approved.Distinct(StringComparer.OrdinalIgnoreCase).Count() != approved.Length)
            throw new ArgumentException("Explicit unique project directories required.");
        projectsRoot = Path.GetFullPath(authorizedProjectsRoot);
        this.device = device;
        this.project = project;
        budget = entryBudget;
        pinned = new PinnedSourceRoot(projectsRoot);
        key = HMACSHA256.HashData(ownerKey, "atlas-claude-catalog-v1"u8);
    }

    /// <summary>Session key that this catalog reports for a native Claude session identifier, so that
    /// another authorized feed (hooks) describes the same session.</summary>
    public static SessionKey SessionIdentity(AtlasId device, AtlasId project, Guid nativeSession, ReadOnlySpan<byte> ownerKey)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        if (nativeSession == Guid.Empty || ownerKey.Length != 32)
            throw new ArgumentException("Native session and owner key required.");
        var catalogKey = HMACSHA256.HashData(ownerKey, "atlas-claude-catalog-v1"u8);
        try
        { return new(device, project, AgentProvider.ClaudeCode, Id(catalogKey, device, project, "session", nativeSession.ToString("D"))); }
        finally { CryptographicOperations.ZeroMemory(catalogKey); }
    }

    /// <summary>Whether a session of this provider directory ran inside the project. Claude Code replaces
    /// every separator in a directory name, so the name of `app-two` beside a project is the same as that of
    /// `app/two` in it. Only the working directory that a session states can tell them apart. Reads a bounded
    /// start of the newest sessions and keeps nothing.</summary>
    public static bool StartedInside(string authorizedProjectsRoot, string directory, string projectRoot)
    {
        const int files = 8, prefix = 256 * 1024;
        if (!SafeName(directory) || !Path.IsPathFullyQualified(projectRoot))
            return false;
        var path = Path.Combine(Path.GetFullPath(authorizedProjectsRoot), directory);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            return false;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        using var pinned = new PinnedSourceRoot(Path.GetFullPath(authorizedProjectsRoot));
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*.jsonl").Take(4096).OrderByDescending(f => f.LastWriteTimeUtc).Take(files))
        {
            try
            {
                using var stream = pinned.OpenReadWithIdentity(directory + "/" + file.Name).Stream;
                var buffer = new byte[(int)Math.Min(prefix, stream.Length)];
                var text = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
                for (int end; (end = text.IndexOf((byte)'\n')) >= 0; text = text[(end + 1)..])
                    if (ClaudeAdapter.WorkingDirectory(text[..end]) is { } cwd)
                    {
                        if (ClaudeAdapter.InScope(root, cwd))
                            return true;
                        break;
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    public ClaudeDiscovery Discover()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var found = new Dictionary<AtlasId, Entry>();
            int examined = 0, rejected = 0;
            bool complete = true;
            foreach (var dir in approved)
            {
                if (!complete)
                    break;
                try
                {
                    var path = Path.Combine(projectsRoot, dir);
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    { rejected++; complete = false; break; }
                    foreach (var file in Directory.EnumerateFileSystemEntries(path))
                    {
                        if (examined >= budget)
                        { complete = false; break; }
                        examined++;
                        var name = Path.GetFileName(file);
                        if (!name.EndsWith(".jsonl", StringComparison.Ordinal) ||
                            !Guid.TryParseExact(name[..^6], "D", out var session) || session == Guid.Empty)
                            continue;
                        string relative = dir + "/" + name;
                        try
                        {
                            var (stream, identity) = pinned.OpenReadWithIdentity(relative);
                            using (stream)
                            {
                                var id = Id("source", FormattableString.Invariant($"{relative}|{identity.Inode}|{identity.DeviceMajor}|{identity.DeviceMinor}"));
                                var sessionKey = new SessionKey(device, project, AgentProvider.ClaudeCode, Id("session", session.ToString("D")));
                                found.Add(id, new(new(id, sessionKey), relative, session, identity));
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { rejected++; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { complete = false; rejected++; }
            }
            // Fail closed: a partial scan does not authorize opening stale discoveries.
            entries = found;
            return new(found.Values.Select(x => x.Source).OrderBy(x => x.Id.ToString(), StringComparer.Ordinal).ToList().AsReadOnly(),
                complete && rejected == 0, examined, rejected);
        }
    }

    public FileStream Open(AtlasId id)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var entry = Get(id);
            var (stream, identity) = pinned.OpenReadWithIdentity(entry.Relative);
            if (identity != entry.Identity)
            { stream.Dispose(); throw new UnauthorizedAccessException("Source identity changed; rediscover."); }
            return stream;
        }
    }
    public ClaudeAdapter CreateAdapter(AtlasId id, AtlasId generation, string approvedWorkingRoot, ReadOnlySpan<byte> ownerKey)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var entry = Get(id);
            return new(entry.Source.Session, generation, entry.ProviderSession, approvedWorkingRoot, ownerKey);
        }
    }
    public ClaudeJournal CreateJournal(AtlasId id, string privateDatabase, string approvedWorkingRoot, ReadOnlySpan<byte> ownerKey)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var entry = Get(id);
            return new(privateDatabase, entry.Source.Session, id, entry.ProviderSession, approvedWorkingRoot, ownerKey);
        }
    }
    private Entry Get(AtlasId id) => entries.TryGetValue(id, out var entry) ? entry : throw new UnauthorizedAccessException("Source not discovered in this catalog.");
    private AtlasId Id(string kind, string value) => Id(key, device, project, kind, value);
    private static AtlasId Id(byte[] key, AtlasId device, AtlasId project, string kind, string value)
    {
        var bytes = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{device}|{project}|{kind}|{value}"));
        return new(new Guid(bytes.AsSpan(0, 16)));
    }
    private static bool SafeName(string? name)
        => name is { Length: > 0 and <= 255 } && name is not ("." or "..") &&
          !name.EndsWith('.') && !name.EndsWith(' ') &&
          name.All(c => !char.IsControl(c) && c is not ('/' or '\\' or ':' or '<' or '>' or '"' or '|' or '*' or '?'));
    public void Dispose()
    {
        lock (gate)
        { if (disposed) return; disposed = true; entries.Clear(); CryptographicOperations.ZeroMemory(key); pinned.Dispose(); }
    }
}
