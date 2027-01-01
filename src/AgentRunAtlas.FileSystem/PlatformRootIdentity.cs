using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentRunAtlas.FileSystem;

/// <summary>Pins the approved root on Windows and supported Darwin. Windows denies
/// delete sharing on the root itself. This does not make path-based descendant
/// enumeration an adversarial sandbox; owner-controlled topology remains required.</summary>
internal sealed class PlatformRootIdentity : IDisposable
{
    private readonly SafeFileHandle root;
    internal string Identity { get; }
    internal PlatformRootIdentity(string path)
    {
        root = Open(path);
        try
        { Identity = Inspect(root); }
        catch { root.Dispose(); throw; }
    }
    internal void Verify(string path)
    {
        using var current = Open(path);
        if (Inspect(current) != Identity)
            throw new UnauthorizedAccessException("Authorized root identity changed.");
    }
    private static SafeFileHandle Open(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = CreateFileW(path, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid)
            { handle.Dispose(); throw Denied(); }
            return handle;
        }
        RequireDarwin(OperatingSystem.IsMacOSVersionAtLeast(15, 4), RuntimeInformation.ProcessArchitecture);
        int fd = OpenAt(-2, path, 0x20000000 | 0x00100000 | 0x01000000);
        if (fd < 0)
            throw Denied();
        return new((IntPtr)fd, true);
    }
    private static string Inspect(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            return ParseWindows(GetFileInformationByHandle(handle, out var info), info);
        }
        var data = new byte[256];
        var fd = handle.DangerousGetHandle().ToInt32();
        int result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? Fstat64(fd, data) : Fstat(fd, data);
        return ParseDarwin(result, data);
    }
    internal static string ParseWindows(bool success, FileInfoNative info)
    {
        if (!success || (info.Attributes & 0x410) != 0x10)
            throw Denied();
        return FormattableString.Invariant($"windows-root:{info.Volume}:{info.IndexHigh}:{info.IndexLow}");
    }
    internal static string ParseDarwin(int result, byte[] data)
    {
        if (result != 0 || (BitConverter.ToUInt16(data, 4) & 0xf000) != 0x4000)
            throw Denied();
        return FormattableString.Invariant($"darwin-root:{BitConverter.ToUInt32(data, 0)}:{BitConverter.ToUInt64(data, 8)}");
    }
    internal static void RequireDarwin(bool version, Architecture architecture)
    {
        if (!version || architecture is not (Architecture.Arm64 or Architecture.X64))
            throw new PlatformNotSupportedException("Native root identity requires supported Darwin.");
    }
    private static UnauthorizedAccessException Denied() => new("Native root identity unavailable.");
    public void Dispose() => root.Dispose();
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInfoNative
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("libSystem.B.dylib", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)]
    private static extern int Fstat(int fd, [Out] byte[] data);
    [DllImport("libSystem.B.dylib", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int Fstat64(int fd, [Out] byte[] data);
}
