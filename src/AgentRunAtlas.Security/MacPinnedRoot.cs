using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentRunAtlas.Security;

/// <summary>Darwin 15.4+ kernel-constrained read-only opening. No legacy path-walk fallback.
/// Root is owner-approved and must not contain symlink components. A pre-open metadata
/// check and post-open identity/type check prevent returning an unexpected handle.
/// Privileged mutation of device nodes or mount configuration is outside this trust boundary.</summary>
internal sealed class MacPinnedRoot : IDisposable
{
    // Darwin fcntl.h; not Linux flag values.
    private const int NoFollowAny = 0x20000000, Beneath = 0x1000, Unique = 0x2000;
    private const int Cloexec = 0x01000000, DirectoryOnly = 0x00100000, Nonblock = 4, NoCtty = 0x20000;
    private const int AtCwd = -2, AtNoFollow = 0x20 | 0x0800, AtBeneath = 0x2000;
    private const ushort TypeMask = 0xf000, Regular = 0x8000, DirectoryType = 0x4000;
    private readonly SafeFileHandle root;
    private readonly uint device;
    private readonly bool modernFlags;
    private readonly Func<SafeFileHandle, FileInfoNative> inspect;

    public MacPinnedRoot(string path) : this(path, Inspect) { }
    internal MacPinnedRoot(string path, Func<SafeFileHandle, FileInfoNative> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        this.inspect = inspect;
        RequireSupport(OperatingSystem.IsMacOSVersionAtLeast(15, 4), RuntimeInformation.ProcessArchitecture);
        modernFlags = OperatingSystem.IsMacOSVersionAtLeast(26);
        root = Open(AtCwd, path, DirectoryOnly | NoFollowAny | Cloexec);
        try
        {
            var info = inspect(root);
            RequireDirectory(info);
            device = info.Device;
        }
        catch { root.Dispose(); throw; }
    }

    public (FileStream Stream, SourceFileIdentity Identity) OpenRead(string relative)
    {
        var dir = root.DangerousGetHandle().ToInt32();
        // Metadata lookup is not an authorization; confinement applies to the actual open.
        // The trusted root excludes device creation by privileged local actors.
        // XNU 11417 (macOS 15) rejects AT_RESOLVE_BENEATH; XNU 12377
        // (macOS 26) supports it and O_UNIQUE. The older metadata check uses
        // validated relative segments and no symlink traversal. Actual open
        // always uses O_RESOLVE_BENEATH and O_NOFOLLOW_ANY, with pre/post
        // single-link and identity checks before exposing a readable stream.
        var before = StatAt(dir, relative, MetadataFlags(modernFlags));
        CheckRegular(before, device);
        var leaf = Open(dir, relative, ReadFlags(modernFlags));
        try
        {
            var after = inspect(leaf);
            CheckRegular(after, device);
            RequireSameIdentity(before, after);
            return (new FileStream(leaf, FileAccess.Read), new(after.Inode, after.Device, 0));
        }
        catch { leaf.Dispose(); throw; }
    }

    internal static int MetadataFlags(bool modern) => AtNoFollow | (modern ? AtBeneath : 0);
    internal static int ReadFlags(bool modern) => NoFollowAny | Beneath | Nonblock | NoCtty | Cloexec | (modern ? Unique : 0);

    internal static void RequireSupport(bool supportedVersion, Architecture architecture)
    {
        if (!supportedVersion || architecture is not (Architecture.Arm64 or Architecture.X64))
            throw new PlatformNotSupportedException("Darwin kernel confinement requires macOS 15.4 or newer.");
    }
    internal static void RequireDirectory(FileInfoNative info)
    {
        if ((info.Mode & TypeMask) != DirectoryType)
            throw Denied();
    }
    internal static void RequireSameIdentity(FileInfoNative before, FileInfoNative after)
    {
        if (before.Inode != after.Inode || before.Device != after.Device)
            throw Denied();
    }

    internal static void CheckRegular(FileInfoNative info, uint device)
    {
        if ((info.Mode & TypeMask) != Regular || info.Links != 1 || info.Device != device)
            throw Denied();
    }

    private static SafeFileHandle Open(int dir, string path, int flags)
    {
        int fd = OpenAt(dir, path, flags);
        if (fd < 0)
            throw Denied();
        return new SafeFileHandle((IntPtr)fd, true);
    }

    private static FileInfoNative StatAt(int dir, string path, int flags)
    {
        var bytes = new byte[256];
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? Fstatat64(dir, path, bytes, flags) : Fstatat(dir, path, bytes, flags);
        if (result != 0)
            throw Denied();
        return Parse(bytes);
    }

    internal static FileInfoNative Inspect(SafeFileHandle handle)
    {
        var bytes = new byte[256];
        var fd = handle.DangerousGetHandle().ToInt32();
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? Fstat64(fd, bytes) : Fstat(fd, bytes);
        if (result != 0)
            throw Denied();
        return Parse(bytes);
    }

    // Darwin 64-bit inode stat ABI, first four fields, identical on x64 and arm64.
    private static FileInfoNative Parse(byte[] data) => new(BitConverter.ToUInt32(data, 0),
        BitConverter.ToUInt16(data, 4), BitConverter.ToUInt16(data, 6), BitConverter.ToUInt64(data, 8));
    internal readonly record struct FileInfoNative(uint Device, ushort Mode, ushort Links, ulong Inode);
    private static UnauthorizedAccessException Denied() => new("Darwin source open rejected.");
    public void Dispose() => root.Dispose();

    [DllImport("libSystem.B.dylib", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)]
    private static extern int Fstat(int fd, [Out] byte[] data);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int Fstat64(int fd, [Out] byte[] data);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstatat", SetLastError = true)]
    private static extern int Fstatat(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] data, int flags);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstatat$INODE64", SetLastError = true)]
    private static extern int Fstatat64(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] data, int flags);
}
