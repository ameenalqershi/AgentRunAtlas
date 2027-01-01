using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Providers.Codex;

public sealed record CodexSource(AtlasId Generation, SessionKey Session);
public sealed record CodexDiscovery(IReadOnlyList<CodexSource> Sources, bool Complete, int Examined, int Rejected);

/// <summary>Scans an explicit sessions root and at most 31 requested date directories.
/// Directory enumeration is a hint; content is always opened through SEC-01's pinned root.</summary>
public sealed class CodexSourceCatalog : IDisposable
{
    private readonly string root, workingRoot;
    private readonly AtlasId device, project;
    private readonly byte[] key;
    private readonly PinnedSourceRoot pinned;
    private readonly object gate = new();
    private Dictionary<AtlasId, Entry> entries = [];
    private bool disposed;
    private sealed record Entry(CodexSource Source, string Relative, Guid Thread, SourceFileIdentity Identity, byte[] Header);

    public CodexSourceCatalog(string authorizedSessionsRoot, string approvedWorkingRoot, AtlasId device,
        AtlasId project, ReadOnlySpan<byte> ownerKey)
    {
        using var validation = new CodexAdapter(device, project, Guid.NewGuid(), approvedWorkingRoot, ownerKey);
        if (!Path.IsPathFullyQualified(authorizedSessionsRoot))
            throw new ArgumentException("Authorized sessions root required.");
        root = Path.GetFullPath(authorizedSessionsRoot);
        workingRoot = approvedWorkingRoot;
        this.device = device;
        this.project = project;
        key = ownerKey.ToArray();
        pinned = new(root);
    }

    public CodexDiscovery Discover(DateOnly first, DateOnly last, int entryBudget = 4096, int sourceBudget = 128)
    {
        if (last < first || last.DayNumber - first.DayNumber >= 31 || entryBudget is < 1 or > 10000 || sourceBudget is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(last), "A bounded date range and budgets are required.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var found = new Dictionary<AtlasId, Entry>();
            int examined = 0, rejected = 0;
            bool complete = true;
            for (int day = first.DayNumber; day <= last.DayNumber && complete; day++)
            {
                var relativeDirectory = DateOnly.FromDayNumber(day).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
                var directory = root;
                try
                {
                    bool exists = true;
                    foreach (var part in relativeDirectory.Split('/'))
                    {
                        directory = Path.Combine(directory, part);
                        if (!Directory.Exists(directory))
                        { exists = false; break; }
                        if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                            throw new UnauthorizedAccessException("Linked date directories are not supported.");
                    }
                    if (!exists)
                        continue;
                    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (examined >= entryBudget || found.Count >= sourceBudget)
                        { complete = false; break; }
                        examined++;
                        var name = Path.GetFileName(path);
                        if (!name.StartsWith("rollout-", StringComparison.Ordinal) || !name.EndsWith(".jsonl", StringComparison.Ordinal))
                            continue;
                        var relative = relativeDirectory + "/" + name;
                        try
                        {
                            var (stream, identity) = pinned.OpenReadWithIdentity(relative);
                            using (stream)
                            {
                                var header = ReadHeader(stream);
                                using var json = JsonDocument.Parse(header, new JsonDocumentOptions { MaxDepth = 24 });
                                if (CodexAdapter.Text(json.RootElement, "type") != "session_meta" ||
                                    !Guid.TryParseExact(CodexAdapter.Text(CodexAdapter.Property(json.RootElement, "payload"), "id"), "D", out var thread) || thread == Guid.Empty)
                                    throw new InvalidDataException("Session metadata required.");
                                using var adapter = new CodexAdapter(device, project, thread, workingRoot, key);
                                var generation = adapter.Identity("source", FormattableString.Invariant(
                                    $"{relative}|{identity.Inode}|{identity.DeviceMajor}|{identity.DeviceMinor}|{Convert.ToHexString(SHA256.HashData(header))}"));
                                var result = adapter.Read(header, generation, 0);
                                // A rollout of another project is normal, not a discovery failure.
                                if (result.Effects.Any(x => x.Kind == CodexEffectKind.ScopeUnavailable))
                                    continue;
                                if (result.Status != CodexRowStatus.Accepted || !result.Effects.Any(x => x.Kind == CodexEffectKind.SessionStarted))
                                    throw new InvalidDataException("Session metadata rejected.");
                                // Store only a digest; never retain metadata payloads in the catalog.
                                found.Add(generation, new(new(generation, adapter.Session), relative, thread, identity, SHA256.HashData(header)));
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                        { rejected++; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { complete = false; rejected++; }
            }
            entries = found;
            return new(found.Values.Select(e => e.Source).OrderBy(e => e.Generation.ToString(), StringComparer.Ordinal).ToArray(),
                complete && rejected == 0, examined, rejected);
        }
    }

    public FileStream OpenRead(AtlasId generation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var entry = Get(generation);
            var (stream, identity) = pinned.OpenReadWithIdentity(entry.Relative);
            try
            {
                if (identity != entry.Identity || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(ReadHeader(stream)), entry.Header))
                    throw new UnauthorizedAccessException("Source changed; rediscover before reading.");
                stream.Position = 0;
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }
    }

    public CodexAdapter CreateAdapter(AtlasId generation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return new(device, project, Get(generation).Thread, workingRoot, key);
        }
    }

    public CodexJournal CreateJournal(AtlasId generation, string privateDatabase)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return new(privateDatabase, device, project, Get(generation).Thread, workingRoot, key);
        }
    }
    private Entry Get(AtlasId id) => entries.TryGetValue(id, out var entry) ? entry : throw new UnauthorizedAccessException("Source not discovered.");
    private static byte[] ReadHeader(Stream stream)
    {
        var buffer = new byte[16 * 1024];
        int length = 0;
        while (length <= CodexAdapter.MaxRowBytes)
        {
            if (length == buffer.Length)
                Array.Resize(ref buffer, Math.Min(buffer.Length * 4, CodexAdapter.MaxRowBytes + 1));
            int count = stream.Read(buffer.AsSpan(length, Math.Min(4096, buffer.Length - length)));
            if (count == 0)
                break;
            int lf = buffer.AsSpan(length, count).IndexOf((byte)'\n');
            if (lf >= 0)
            {
                int end = length + lf;
                if (end > 0 && buffer[end - 1] == '\r')
                    end--;
                return buffer.AsSpan(0, end).ToArray();
            }
            length += count;
        }
        throw new InvalidDataException("Complete bounded metadata header required.");
    }
    public void Dispose()
    {
        lock (gate)
        { if (disposed) return; disposed = true; entries.Clear(); pinned.Dispose(); CryptographicOperations.ZeroMemory(key); }
    }
}
