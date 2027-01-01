using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentRunAtlas.Security;

public readonly record struct SourceFileIdentity(ulong Inode, uint DeviceMajor, uint DeviceMinor);

/// <summary>Handle-relative, no-follow local regular-file opening on Linux, NTFS Windows and supported macOS. Unsupported
/// kernels/platforms fail closed; no path-based fallback. The caller authorizes the root,
/// pins it once, and tracks source identity across reads.</summary>
public sealed class PinnedSourceRoot : IDisposable
{
    private const long OpenAt2 = 437;
    private const int AtFdcwd = -100;
    private const ulong OPath = 0x200000, ODirectory = 0x10000, OCloexec = 0x80000;
    private const ulong NoXdev = 1, NoMagicLinks = 2, NoSymlinks = 4, Beneath = 8;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxBasicStats = 0x7ff;
    private readonly SafeFileHandle? root;
    private readonly Func<string, int> reopen;
    private readonly WindowsPinnedRoot? windows;
    private readonly MacPinnedRoot? mac;
    private bool disposed;
    private readonly object gate = new();

    public PinnedSourceRoot(string authorizedRoot) : this(authorizedRoot, static path => NativeOpen(path, 0x80000 | 0x800)) { }
    internal PinnedSourceRoot(string authorizedRoot, Func<string, int> reopen)
    {
        ArgumentNullException.ThrowIfNull(reopen);
        this.reopen = reopen;
        if (!Path.IsPathFullyQualified(authorizedRoot) || authorizedRoot.Contains('\0'))
            throw new ArgumentException("An authorized absolute root is required.");
        if (OperatingSystem.IsWindows())
        {
            windows = new WindowsPinnedRoot(authorizedRoot);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            mac = new MacPinnedRoot(authorizedRoot);
            return;
        }
        RequireLinuxSupport(OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture);
        root = Open(AtFdcwd, authorizedRoot, OPath | ODirectory | OCloexec, NoMagicLinks | NoSymlinks);
    }

    public FileStream OpenRead(string relativePath) => OpenReadWithIdentity(relativePath).Stream;

    public (FileStream Stream, SourceFileIdentity Identity) OpenReadWithIdentity(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var segments = relativePath.Split('/');
        if (relativePath.Length > 4096 || segments.Length > 128 || segments.Any(SourcePathPreflight.InvalidSegment))
            throw new UnauthorizedAccessException("Source path rejected.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (windows is not null)
                return windows.OpenRead(segments);
            if (mac is not null)
                return mac.OpenRead(relativePath);
            // First acquire an O_PATH handle, so a special device or FIFO is never opened for I/O.
            using var candidate = Open(root!.DangerousGetHandle().ToInt32(), relativePath,
                OPath | OCloexec, Beneath | NoXdev | NoMagicLinks | NoSymlinks);
            var identity = Identify(candidate);
            // Reopen the already pinned inode via procfs, never the original mutable name.
            var fd = reopen($"/proc/self/fd/{candidate.DangerousGetHandle().ToInt32()}");
            if (fd < 0)
                throw new UnauthorizedAccessException("Source open rejected.");
            var readable = new SafeFileHandle((IntPtr)fd, true);
            try
            {
                if (Identify(readable) != identity)
                    throw new UnauthorizedAccessException("Source identity changed.");
                return (new FileStream(readable, FileAccess.Read), identity);
            }
            catch { readable.Dispose(); throw; }
        }
    }

    internal static void RequireLinuxSupport(bool linux, Architecture architecture)
    {
        if (!linux || architecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException("Handle-relative source opening is not qualified on this platform.");
    }

    private static SafeFileHandle Open(int dir, string path, ulong flags, ulong resolve)
    {
        var how = new OpenHow { Flags = flags, Resolve = resolve };
        var fd = Syscall(OpenAt2, dir, path, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0)
            throw new UnauthorizedAccessException("Source open rejected or kernel unsupported.");
        return new SafeFileHandle((IntPtr)fd, true);
    }

    internal static SourceFileIdentity Identify(SafeFileHandle file)
    {
        var data = new byte[256];
        if (Statx(file.DangerousGetHandle().ToInt32(), "", AtEmptyPath, StatxBasicStats, data) != 0)
            throw new UnauthorizedAccessException("Source identity unavailable.");
        var mask = BitConverter.ToUInt32(data, 0);
        var links = BitConverter.ToUInt32(data, 16);
        var mode = BitConverter.ToUInt16(data, 28);
        if ((mask & 0x105) != 0x105 || (mode & 0xf000) != 0x8000 || links != 1)
            throw new UnauthorizedAccessException("Only single-link regular files are accepted.");
        return new(BitConverter.ToUInt64(data, 32), BitConverter.ToUInt32(data, 136), BitConverter.ToUInt32(data, 140));
    }

    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; root?.Dispose(); windows?.Dispose(); mac?.Dispose(); } }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow { public ulong Flags; public ulong Mode; public ulong Resolve; }
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long Syscall(long number, int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] data);
}
