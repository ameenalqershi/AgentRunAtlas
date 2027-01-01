using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentRunAtlas.FileSystem;

/// <summary>Linux handle-relative metadata guard. Actual directory handles are pinned,
/// and openat2 prohibits symlink and mount traversal below the approved root. A
/// portable native watcher remains a hint; this is not a sandbox against a hostile
/// same-user process moving an already-open directory out of the root.</summary>
internal sealed class LinuxDirectoryIdentity : IDisposable
{
    private const ulong OPath = 0x200000, Directory = 0x10000, Cloexec = 0x80000;
    private const ulong NoXdev = 1, NoMagic = 2, NoSymlink = 4, Beneath = 8;
    private readonly SafeFileHandle root;
    private readonly Identity expected;
    internal readonly record struct Identity(ulong Inode, uint Major, uint Minor);
    internal LinuxDirectoryIdentity(string path) : this(path, Identify) { }
    internal LinuxDirectoryIdentity(string path, Func<SafeFileHandle, Identity> inspect)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        root = Open(-100, path, OPath | Directory | Cloexec, NoMagic | NoSymlink);
        try
        { expected = inspect(root); }
        catch { root.Dispose(); throw; }
    }
    internal string RootIdentity => FormattableString.Invariant($"linux-root:{expected.Major}:{expected.Minor}:{expected.Inode}");
    internal static bool Supported => Supports(OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture);
    internal static bool Supports(bool linux, Architecture architecture) => linux && architecture is Architecture.X64 or Architecture.Arm64;
    internal SafeFileHandle PinDirectory(string relative)
    {
        return Open(root.DangerousGetHandle().ToInt32(), relative.Length == 0 ? "." : relative,
            OPath | Directory | Cloexec, NoXdev | NoMagic | NoSymlink | Beneath);
    }
    internal void VerifyRoot(string path)
    {
        using var actual = Open(-100, path, OPath | Directory | Cloexec, NoMagic | NoSymlink);
        if (Identify(actual) != expected)
            throw new UnauthorizedAccessException("Authorized root identity changed.");
    }
    internal static Identity Identify(SafeFileHandle fd)
    {
        var data = new byte[256];
        return ParseDirectory(Statx(fd.DangerousGetHandle().ToInt32(), "", 0x1000, 0x7ff, data), data);
    }
    internal static Identity ParseDirectory(int result, byte[] data)
    {
        if (result != 0 ||
            (BitConverter.ToUInt32(data, 0) & 0x101) != 0x101 ||
            (BitConverter.ToUInt16(data, 28) & 0xf000) != 0x4000)
            throw new UnauthorizedAccessException("Directory identity unavailable.");
        return new(BitConverter.ToUInt64(data, 32), BitConverter.ToUInt32(data, 136), BitConverter.ToUInt32(data, 140));
    }
    internal static (bool Directory, FileStamp? File) ReadEntry(SafeFileHandle parent, string name)
    {
        var data = new byte[256];
        return ParseEntry(Statx(parent.DangerousGetHandle().ToInt32(), name, 0x100, 0x7ff | 0x800, data), data);
    }
    internal static (bool Directory, FileStamp? File) ParseEntry(int result, byte[] data)
    {
        if (result != 0)
            throw new IOException("Entry metadata unavailable.");
        var mask = BitConverter.ToUInt32(data, 0);
        if ((mask & 0x241) != 0x241)
            throw new IOException("Required metadata unavailable.");
        var type = BitConverter.ToUInt16(data, 28) & 0xf000;
        if (type == 0x4000)
            return (true, null);
        // No special files or symlinks; no read of contents.
        if (type != 0x8000)
            return (false, null);
        var length = BitConverter.ToInt64(data, 40);
        long Stamp(int offset) => checked(BitConverter.ToInt64(data, offset) * TimeSpan.TicksPerSecond +
            BitConverter.ToUInt32(data, offset + 8) / 100);
        return (false, new FileStamp(length, Stamp(112), (mask & 0x800) != 0 ? Stamp(80) : 0));
    }
    internal static string HandlePath(SafeFileHandle fd) => $"/proc/self/fd/{fd.DangerousGetHandle().ToInt32()}";
    private static SafeFileHandle Open(int dir, string path, ulong flags, ulong resolve)
    {
        var how = new OpenHow { Flags = flags, Resolve = resolve };
        var fd = Syscall(437, dir, path, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0)
            throw new UnauthorizedAccessException("Native directory confinement rejected.");
        return new((IntPtr)fd, true);
    }
    public void Dispose() => root.Dispose();
    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow { public ulong Flags, Mode, Resolve; }
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long Syscall(long number, int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] data);
}
