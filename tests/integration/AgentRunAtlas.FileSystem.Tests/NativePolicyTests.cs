using System.Runtime.InteropServices;
namespace AgentRunAtlas.FileSystem.Tests;

public sealed class NativePolicyTests
{
    [Fact]
    public void UnsupportedRootStrategyIsNeverAdmitted()
    {
        ProjectFileMonitor.RequireNativeRoot(true, false);
        ProjectFileMonitor.RequireNativeRoot(false, true);
        Assert.Throws<PlatformNotSupportedException>(() => ProjectFileMonitor.RequireNativeRoot(false, false));
    }
    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void ActualPinnedRootHandleIsClosedWhenIdentityInspectionFails()
    {
        var root = Directory.CreateTempSubdirectory("ara-native-cleanup-").FullName;
        Microsoft.Win32.SafeHandles.SafeFileHandle? captured = null;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => new LinuxDirectoryIdentity(root, handle =>
            {
                captured = handle;
                Assert.False(handle.IsInvalid);
                throw new UnauthorizedAccessException("Synthetic identity inspection failure");
            }));
            Assert.NotNull(captured);
            Assert.True(captured.IsClosed);
            using var normal = new LinuxDirectoryIdentity(root);
            normal.VerifyRoot(root);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnsupportedPlatformsAndArchitecturesAreExplicit()
    {
        Assert.True(LinuxDirectoryIdentity.Supports(true, Architecture.X64));
        Assert.True(LinuxDirectoryIdentity.Supports(true, Architecture.Arm64));
        Assert.False(LinuxDirectoryIdentity.Supports(false, Architecture.X64));
        Assert.False(LinuxDirectoryIdentity.Supports(true, Architecture.X86));
        PlatformRootIdentity.RequireDarwin(true, Architecture.X64);
        PlatformRootIdentity.RequireDarwin(true, Architecture.Arm64);
        Assert.Throws<PlatformNotSupportedException>(() => PlatformRootIdentity.RequireDarwin(false, Architecture.X64));
        Assert.Throws<PlatformNotSupportedException>(() => PlatformRootIdentity.RequireDarwin(true, Architecture.X86));
    }
    [Fact]
    public void LinuxStatxPolicyValidatesMaskTypeAndOptionalBirthTime()
    {
        byte[] data = new byte[256];
        Assert.Throws<UnauthorizedAccessException>(() => LinuxDirectoryIdentity.ParseDirectory(-1, data));
        Assert.Throws<UnauthorizedAccessException>(() => LinuxDirectoryIdentity.ParseDirectory(0, data));
        Assert.Throws<IOException>(() => LinuxDirectoryIdentity.ParseEntry(-1, data));
        Assert.Throws<IOException>(() => LinuxDirectoryIdentity.ParseEntry(0, data));
        BitConverter.GetBytes(0x241u | 0x100).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)0x4000).CopyTo(data, 28);
        BitConverter.GetBytes(17ul).CopyTo(data, 32);
        Assert.Equal(17ul, LinuxDirectoryIdentity.ParseDirectory(0, data).Inode);
        Assert.True(LinuxDirectoryIdentity.ParseEntry(0, data).Directory);
        BitConverter.GetBytes((ushort)0x8000).CopyTo(data, 28);
        Assert.Throws<UnauthorizedAccessException>(() => LinuxDirectoryIdentity.ParseDirectory(0, data));
        BitConverter.GetBytes(42L).CopyTo(data, 40);
        var file = LinuxDirectoryIdentity.ParseEntry(0, data).File!;
        Assert.Equal(42, file.Length);
        Assert.Equal(0, file.CreationTicks);
        BitConverter.GetBytes(0x241u | 0x800).CopyTo(data, 0);
        BitConverter.GetBytes(2L).CopyTo(data, 80);
        Assert.Equal(2 * TimeSpan.TicksPerSecond, LinuxDirectoryIdentity.ParseEntry(0, data).File!.CreationTicks);
        BitConverter.GetBytes((ushort)0xa000).CopyTo(data, 28);
        Assert.Null(LinuxDirectoryIdentity.ParseEntry(0, data).File);
    }
    [Fact]
    public void WindowsAndDarwinRejectInvalidNativeMetadata()
    {
        var info = new PlatformRootIdentity.FileInfoNative { Attributes = 0x10, Volume = 1, IndexHigh = 2, IndexLow = 3 };
        Assert.Equal("windows-root:1:2:3", PlatformRootIdentity.ParseWindows(true, info));
        Assert.Throws<UnauthorizedAccessException>(() => PlatformRootIdentity.ParseWindows(false, info));
        info.Attributes = 0x410;
        Assert.Throws<UnauthorizedAccessException>(() => PlatformRootIdentity.ParseWindows(true, info));
        var data = new byte[256];
        Assert.Throws<UnauthorizedAccessException>(() => PlatformRootIdentity.ParseDarwin(-1, data));
        Assert.Throws<UnauthorizedAccessException>(() => PlatformRootIdentity.ParseDarwin(0, data));
        BitConverter.GetBytes((ushort)0x4000).CopyTo(data, 4);
        Assert.Equal("darwin-root:0:0", PlatformRootIdentity.ParseDarwin(0, data));
    }
    [Fact]
    [Trait("Platform", "PortableNative")]
    public void NativeRootOpenRejectsMissingDirectoryAndRegularFile()
    {
        var temp = Directory.CreateTempSubdirectory("ara-root-native-").FullName;
        var root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => new PlatformRootIdentity(Path.Combine(root, "missing")));
            var file = Path.Combine(root, "regular");
            File.WriteAllText(file, "fixture");
            Assert.Throws<UnauthorizedAccessException>(() => new PlatformRootIdentity(file));
            using var identity = new PlatformRootIdentity(root);
            identity.Verify(root);
        }
        finally { Directory.Delete(temp, true); }
    }
}
