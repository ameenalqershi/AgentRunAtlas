using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentRunAtlas.Security;

/// <summary>Conservative NTFS-only handle-relative opener. Each directory component is
/// opened without reparse traversal and kept alive without delete sharing until the leaf opens.
/// No fallback to path-based file opening.</summary>
internal sealed class WindowsPinnedRoot : IDisposable
{
    private const uint ReadAttributes = 0x80, ListDirectory = 1, ReadData = 1, Synchronize = 0x100000;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    private const uint DirectoryFile = 1, NonDirectoryFile = 0x40, Synchronous = 0x20, OpenReparsePoint = 0x00200000;
    private const uint DirectoryAttribute = 0x10, ReparseAttribute = 0x400;
    private const uint OpenExisting = 3, BackupSemantics = 0x02000000, Win32OpenReparsePoint = 0x00200000;
    private readonly List<SafeFileHandle> anchors = new();
    private readonly uint volume;

    public WindowsPinnedRoot(string path)
    {
        // Owner-selected normal local drive paths only; no UNC, device namespace or ADS.
        var full = Path.GetFullPath(path);
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' ||
            full.AsSpan(2).Contains(':'))
            throw new UnauthorizedAccessException("Only a normal local drive path is accepted.");
        var parts = full[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(SourcePathPreflight.InvalidSegment))
            throw new UnauthorizedAccessException("Invalid root component.");
        try
        {
            var disk = CreateFileW(full[..3], ListDirectory | ReadAttributes | Synchronize, ShareRead | ShareWrite, IntPtr.Zero,
                OpenExisting, BackupSemantics | Win32OpenReparsePoint, IntPtr.Zero);
            if (disk.IsInvalid)
            { disk.Dispose(); throw Denied(); }
            anchors.Add(disk);
            var fs = new StringBuilder(32);
            RequireNtfs(GetVolumeInformationByHandleW(disk, null, 0, out _, out _, out _, fs, (uint)fs.Capacity), fs.ToString());
            volume = Inspect(disk, true).VolumeSerialNumber;
            foreach (var part in parts)
            {
                var dir = OpenComponent(anchors[^1], part, true);
                anchors.Add(dir);
                RequireVolume(Inspect(dir, true).VolumeSerialNumber, volume);
            }
        }
        catch { Dispose(); throw; }
    }

    public (FileStream Stream, SourceFileIdentity Identity) OpenRead(string[] parts)
    {
        var dirs = new List<SafeFileHandle>();
        try
        {
            var parent = anchors[^1];
            for (var i = 0; i < parts.Length - 1; i++)
            {
                parent = OpenComponent(parent, parts[i], true);
                dirs.Add(parent);
                RequireVolume(Inspect(parent, true).VolumeSerialNumber, volume);
            }
            var leaf = OpenComponent(parent, parts[^1], false);
            try
            {
                var info = Inspect(leaf, false);
                RequireLeaf(info.VolumeSerialNumber, volume, info.NumberOfLinks);
                var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                return (new FileStream(leaf, FileAccess.Read), new SourceFileIdentity(index, volume, 0));
            }
            catch { leaf.Dispose(); throw; }
        }
        finally { for (var i = dirs.Count - 1; i >= 0; i--) dirs[i].Dispose(); }
    }

    private static SafeFileHandle OpenComponent(SafeFileHandle parent, string name, bool directory)
    {
        // Exactly one component; no separator, traversal or device syntax can enter NtCreateFile.
        RequireComponent(name);
        var stringPointer = Marshal.StringToHGlobalUni(name);
        var unicodePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            var length = checked((ushort)(name.Length * 2));
            Marshal.StructureToPtr(new UnicodeString { Length = length, MaximumLength = (ushort)(length + 2), Buffer = stringPointer }, unicodePointer, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicodePointer,
                Attributes = 0x40
            }; // OBJ_CASE_INSENSITIVE
            var access = ReadAttributes | Synchronize | (directory ? ListDirectory : ReadData);
            var share = ShareRead | ShareWrite | (directory ? 0 : ShareDelete);
            var status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0, share, 1,
                Synchronous | OpenReparsePoint | (directory ? DirectoryFile : NonDirectoryFile), IntPtr.Zero, 0);
            RequireNativeOpen(status, handle);
            return new SafeFileHandle(handle, true);
        }
        finally { Marshal.FreeHGlobal(unicodePointer); Marshal.FreeHGlobal(stringPointer); }
    }

    internal static FileInformation Inspect(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != 1)
            throw Denied();
        return RequireFileInformation(GetFileInformationByHandle(handle, out var info), info, directory);
    }

    internal static FileInformation RequireFileInformation(bool success, FileInformation info, bool directory)
    {
        if (!success)
            throw Denied();
        RequireAttributes(info.FileAttributes, directory);
        return info;
    }

    internal static void RequireNtfs(bool success, string filesystem)
    {
        if (!success || !string.Equals(filesystem, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Only NTFS is qualified for this opener.");
    }
    internal static void RequireComponent(string name)
    {
        if (name.Contains('\\') || name.Contains('/') || SourcePathPreflight.InvalidSegment(name))
            throw Denied();
    }

    internal static void RequireVolume(uint actual, uint expected)
    {
        if (actual != expected)
            throw Denied();
    }
    internal static void RequireLeaf(uint actual, uint expected, uint links)
    {
        RequireVolume(actual, expected);
        if (links != 1)
            throw Denied();
    }
    internal static void RequireNativeOpen(int status, IntPtr handle)
    {
        if (status < 0 || handle == IntPtr.Zero || handle == new IntPtr(-1))
            throw Denied();
    }
    internal static void RequireAttributes(uint attributes, bool directory)
    {
        if ((attributes & ReparseAttribute) != 0 || ((attributes & DirectoryAttribute) != 0) != directory)
            throw Denied();
    }
    private static UnauthorizedAccessException Denied() => new("Native source open rejected.");
    public void Dispose()
    {
        for (var i = anchors.Count - 1; i >= 0; i--)
            anchors[i].Dispose();
        anchors.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out IntPtr file, uint desiredAccess, ref ObjectAttributes attributes, out IoStatusBlock io,
        IntPtr allocationSize, uint fileAttributes, uint shareAccess, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder? volumeName, uint volumeNameLength,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder fs, uint fsLength);
}
