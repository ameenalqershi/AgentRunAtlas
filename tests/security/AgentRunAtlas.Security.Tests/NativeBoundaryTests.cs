using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace AgentRunAtlas.Security.Tests;

public sealed class NativeBoundaryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-native-boundary-").FullName;
    [Fact]
    public void DarwinVersionFlagsPreserveConstrainedOpenAndNoFollow()
    {
        Assert.Equal(0x0820, MacPinnedRoot.MetadataFlags(false));
        Assert.Equal(0x2820, MacPinnedRoot.MetadataFlags(true));
        Assert.Equal(0x21021004, MacPinnedRoot.ReadFlags(false));
        Assert.Equal(0x21023004, MacPinnedRoot.ReadFlags(true));
    }

    [Fact]
    public void UnsupportedArchitectureAndVersionCannotEnterNativeOpen()
    {
        PinnedSourceRoot.RequireLinuxSupport(true, Architecture.X64);
        PinnedSourceRoot.RequireLinuxSupport(true, Architecture.Arm64);
        Assert.Throws<PlatformNotSupportedException>(() => PinnedSourceRoot.RequireLinuxSupport(false, Architecture.X64));
        Assert.Throws<PlatformNotSupportedException>(() => PinnedSourceRoot.RequireLinuxSupport(true, Architecture.X86));
        MacPinnedRoot.RequireSupport(true, Architecture.X64);
        MacPinnedRoot.RequireSupport(true, Architecture.Arm64);
        Assert.Throws<PlatformNotSupportedException>(() => MacPinnedRoot.RequireSupport(false, Architecture.Arm64));
        Assert.Throws<PlatformNotSupportedException>(() => MacPinnedRoot.RequireSupport(true, Architecture.X86));
    }

    [Fact]
    public void DarwinMetadataPolicyRejectsUnexpectedTypeLinkVolumeAndIdentity()
    {
        var file = new MacPinnedRoot.FileInfoNative(1, 0x8000, 1, 9);
        MacPinnedRoot.CheckRegular(file, 1);
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.CheckRegular(file with { Mode = 0x4000 }, 1));
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.CheckRegular(file with { Links = 2 }, 1));
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.CheckRegular(file, 2));
        MacPinnedRoot.RequireDirectory(file with { Mode = 0x4000 });
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.RequireDirectory(file));
        MacPinnedRoot.RequireSameIdentity(file, file);
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.RequireSameIdentity(file, file with { Inode = 10 }));
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.RequireSameIdentity(file, file with { Device = 2 }));
    }

    [Fact]
    public void WindowsNativeResultPoliciesRejectInvalidHandlesAndVolumeTransitions()
    {
        WindowsPinnedRoot.RequireNativeOpen(0, new IntPtr(42));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireNativeOpen(-1, new IntPtr(42)));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireNativeOpen(0, IntPtr.Zero));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireNativeOpen(0, new IntPtr(-1)));
        WindowsPinnedRoot.RequireVolume(1, 1);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireVolume(1, 2));
        WindowsPinnedRoot.RequireLeaf(1, 1, 1);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireLeaf(2, 1, 1));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireLeaf(1, 1, 2));
        WindowsPinnedRoot.RequireAttributes(0x10, true);
        WindowsPinnedRoot.RequireAttributes(0, false);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireAttributes(0x410, true));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireAttributes(0x10, false));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireAttributes(0, true));
    }

    [Fact]
    public void WindowsRejectsNonNtfsAndInvalidSingleComponents()
    {
        WindowsPinnedRoot.RequireNtfs(true, "ntfs");
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireNtfs(false, "NTFS"));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireNtfs(true, "FAT32"));
        WindowsPinnedRoot.RequireComponent("ordinary");
        foreach (var name in new[] { "a/b", "a\\b", "..", "CON" })
            Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireComponent(name));
    }
    [Fact]
    [Trait("Platform", "WindowsJunction")]
    public void WindowsNonDiskAndUnopenedDriveAreRejected()
    {
        using var invalid = new SafeFileHandle(new IntPtr(-1), false);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.Inspect(invalid, false));
        using var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var borrowed = new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(), false);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.Inspect(borrowed, false));
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var missing = Enumerable.Range('D', 23).Select(x => (char)x).FirstOrDefault(x => !used.Contains(x));
        Assert.NotEqual('\0', missing);
        Assert.Throws<UnauthorizedAccessException>(() => new WindowsPinnedRoot(missing + ":\\"));
    }

    [Fact]
    public void WindowsFailedMetadataCannotReturnAnOtherwiseValidRecord()
    {
        var info = new WindowsPinnedRoot.FileInformation { FileAttributes = 0x10, VolumeSerialNumber = 1 };
        Assert.Equal(1u, WindowsPinnedRoot.RequireFileInformation(true, info, true).VolumeSerialNumber);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPinnedRoot.RequireFileInformation(false, info, true));
    }

    [Fact]
    [Trait("Platform", "MacNative")]
    public void DarwinRealHandlesAreDisposedOnInjectedInspectionFailureAndIdentityMismatch()
    {
        var canonical = root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
        SafeFileHandle? captured = null;
        Assert.Throws<UnauthorizedAccessException>(() => new MacPinnedRoot(canonical, handle =>
        {
            captured = handle;
            Assert.False(handle.IsInvalid);
            throw new UnauthorizedAccessException("Synthetic root inspection fault");
        }));
        Assert.NotNull(captured);
        Assert.True(captured.IsClosed);
        File.WriteAllText(Path.Combine(canonical, "fixture"), "fixture");
        SafeFileHandle? leaf = null;
        using var pin = new MacPinnedRoot(canonical, handle =>
        {
            var info = MacPinnedRoot.Inspect(handle);
            if ((info.Mode & 0xf000) == 0x4000)
                return info;
            leaf = handle;
            return info with { Inode = info.Inode + 1 };
        });
        Assert.Throws<UnauthorizedAccessException>(() => pin.OpenRead("fixture"));
        Assert.NotNull(leaf);
        Assert.True(leaf.IsClosed);
        // The root was not closed by a failed leaf admission.
        Assert.Throws<UnauthorizedAccessException>(() => pin.OpenRead("fixture"));
    }

    [Fact]
    [Trait("Platform", "MacNative")]
    public void DarwinInvalidDescriptorReturnsNativeError()
    {
        using var invalid = new SafeFileHandle(new IntPtr(-1), false);
        Assert.Throws<UnauthorizedAccessException>(() => MacPinnedRoot.Inspect(invalid));
    }

    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void LinuxReopenFailureAndWrongInodeCannotReturnAStream()
    {
        var first = Path.Combine(root, "first");
        var second = Path.Combine(root, "second");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        using (var denied = new PinnedSourceRoot(root, _ => -1))
            Assert.Throws<UnauthorizedAccessException>(() => denied.OpenRead("first"));
        int opened = -1;
        using (var changed = new PinnedSourceRoot(root, _ => opened = Open(second, 0x80000)))
            Assert.Throws<UnauthorizedAccessException>(() => changed.OpenRead("first"));
        Assert.True(opened >= 0);
        // The production catch must have closed the substituted handle.
        Assert.Equal(-1, Fcntl(opened, 1));
        using var invalid = new SafeFileHandle(new IntPtr(-1), false);
        Assert.Throws<UnauthorizedAccessException>(() => PinnedSourceRoot.Identify(invalid));
        using var normal = new PinnedSourceRoot(root);
        using var reader = new StreamReader(normal.OpenRead("first"));
        Assert.Equal("first", reader.ReadToEnd());
    }
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int cmd);
    public void Dispose() => Directory.Delete(root, true);
}
