using System.Security.Cryptography;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Host.State;

public sealed record HostDescriptor(int Schema, string InstanceId, Uri Address, int ProcessId, DateTimeOffset StartedAt, string Version);

/// <summary>The private state directory of one operating system user on one device. Nothing is ever
/// written inside a monitored project.</summary>
public sealed class AtlasState
{
    public const string HomeVariable = "ATLAS_HOME";
    public const int CurrentSchema = 1;
    private readonly byte[] ownerKey;
    public string Home { get; }
    public AtlasId DeviceId { get; }
    public ReadOnlySpan<byte> OwnerKey => ownerKey;
    public byte[] CopyOwnerKey() => [.. ownerKey];
    public ProjectRegistry Registry { get; }
    internal string LockPath => Path.Combine(Home, "run", "host.lock");
    private string DescriptorPath => Path.Combine(Home, "run", "host.json");
    public string LogPath => Path.Combine(Home, "run", "host.log");

    private AtlasState(string home, AtlasId device, byte[] key)
    {
        (Home, DeviceId, ownerKey) = (home, device, key);
        Registry = new(Path.Combine(home, "registry.json"));
    }

    public static string DefaultHome()
    {
        if (Environment.GetEnvironmentVariable(HomeVariable) is { Length: > 0 } configured)
            return Path.GetFullPath(configured);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "AgentRunAtlas");
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        return Path.Combine(Path.IsPathFullyQualified(state ?? "") ? state! : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"), "agentrunatlas");
    }

    public static bool Exists(string home) => File.Exists(Path.Combine(home, "owner.key"));

    public static AtlasState Open(string? home = null)
    {
        home = Path.GetFullPath(home ?? DefaultHome());
        try
        {
            PrivateFiles.CreateDirectory(home);
            PrivateFiles.CreateDirectory(Path.Combine(home, "run"));
            PrivateFiles.CreateDirectory(Path.Combine(home, "projects"));
            CheckVersion(Path.Combine(home, "state.json"));
            var key = ReadOrCreate(Path.Combine(home, "owner.key"), 32, () => RandomNumberGenerator.GetBytes(32));
            var device = ReadOrCreate(Path.Combine(home, "device.id"), 16, () => Guid.NewGuid().ToByteArray());
            return new(home, new(new Guid(device)), key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { throw new AtlasException("state-unavailable", $"The state directory {home} cannot be used: {ex.Message}", ex); }
    }

    private sealed record StateVersion(int Schema);
    /// <summary>One number covers every store in the directory. An older program must not read or write
    /// what a newer one left.</summary>
    private static void CheckVersion(string path)
    {
        if (PrivateFiles.ReadJson<StateVersion>(path) is not { } found)
            PrivateFiles.WriteJson(path, new StateVersion(CurrentSchema));
        else if (found.Schema != CurrentSchema)
            throw new AtlasException("state-version", $"{Path.GetDirectoryName(path)} has state version {found.Schema}, and this program uses version {CurrentSchema}. Nothing was changed. Use the matching program, or restore a backup.");
    }

    private static byte[] ReadOrCreate(string path, int length, Func<byte[]> create)
    {
        if (!File.Exists(path))
        {
            // Two first runs can race. Only the complete file that wins the move is used.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, PrivateFiles.Options(FileMode.CreateNew, FileAccess.Write)))
                {
                    stream.Write(create());
                    stream.Flush(flushToDisk: true);
                }
                try
                { File.Move(temporary, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temporary); }
        }
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new UnauthorizedAccessException($"{Path.GetFileName(path)} must be readable only by its owner. Run: chmod 600 {path}");
        var content = File.ReadAllBytes(path);
        return content.Length == length ? content : throw new InvalidDataException($"{Path.GetFileName(path)} is damaged.");
    }

    public string ProjectDirectory(AtlasId project)
    {
        var path = Path.Combine(Home, "projects", project.ToString());
        PrivateFiles.CreateDirectory(path);
        PrivateFiles.CreateDirectory(Path.Combine(path, "journals"));
        return path;
    }

    public void DeleteProjectData(AtlasId project)
    {
        var path = Path.Combine(Home, "projects", project.ToString());
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    /// <summary>Descriptor of the running host, or null when no process holds the host lock. A stale
    /// descriptor after a crash is not reported, and its process identifier is never used to stop anything.</summary>
    public HostDescriptor? RunningHost()
    {
        if (TryLock() is { } free)
        {
            free.Dispose();
            return null;
        }
        return PrivateFiles.ReadJson<HostDescriptor>(DescriptorPath) is { Schema: 1 } descriptor && descriptor.Address.Scheme == "http" &&
            descriptor.Address.Host == "127.0.0.1" ? descriptor : null;
    }

    internal FileStream? TryLock()
    {
        try
        { return new FileStream(LockPath, PrivateFiles.Options(FileMode.OpenOrCreate, FileAccess.ReadWrite)); }
        catch (IOException) { return null; }
    }
    internal void Publish(HostDescriptor descriptor) => PrivateFiles.WriteJson(DescriptorPath, descriptor);
    internal void Unpublish() => File.Delete(DescriptorPath);
    public string OwnerProofFor(HostDescriptor host) => OwnerProof.Create(ownerKey, host.InstanceId);
}
