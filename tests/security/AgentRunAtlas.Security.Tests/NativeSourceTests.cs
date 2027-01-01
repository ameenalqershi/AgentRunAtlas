using System.Diagnostics;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Security.Tests;

public sealed class NativeSourceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-native-").FullName;
    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void PinnedFileRejectsLinksSpecialFilesAndTraversal()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();
        var real = Path.Combine(root, "real");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "log"), "inside");
        using var pinned = new PinnedSourceRoot(real);
        using (var file = pinned.OpenRead("log"))
        using (var reader = new StreamReader(file))
            Assert.Equal("inside", reader.ReadToEnd());
        File.WriteAllText(Path.Combine(root, "outside"), "outside");
        File.CreateSymbolicLink(Path.Combine(real, "link"), Path.Combine(root, "outside"));
        Directory.CreateSymbolicLink(Path.Combine(real, "alias"), root);
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("link"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("alias/outside"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("../outside"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("missing"));
        using (var p = Process.Start(new ProcessStartInfo("mkfifo", Path.Combine(real, "pipe")) { UseShellExecute = false })!)
        { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("pipe"));
        using (var p = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { Path.Combine(root, "outside"), Path.Combine(real, "hard") } })!)
        { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("hard"));
        Directory.Move(real, Path.Combine(root, "moved"));
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "log"), "replacement");
        using var original = new StreamReader(pinned.OpenRead("log"));
        Assert.Equal("inside", original.ReadToEnd());
    }

    [Fact]
    [Trait("Platform", "WindowsJunction")]
    public void WindowsJunctionPreflightDeniesEscape()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var allowed = Path.Combine(root, "allowed");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(allowed);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret"), "synthetic");
        var link = Path.Combine(allowed, "alias");
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        try
        { Assert.False(SourcePathPreflight.IsCandidate(allowed, "alias/secret")); }
        finally { Directory.Delete(link); }
    }

    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void ReplacementChangesPinnedFileIdentity()
    {
        var file = Path.Combine(root, "log");
        File.WriteAllText(file, "old");
        using var pinned = new PinnedSourceRoot(root);
        var first = pinned.OpenReadWithIdentity("log");
        using var old = first.Stream;
        File.Move(file, Path.Combine(root, "archived"));
        File.WriteAllText(file, "new");
        var second = pinned.OpenReadWithIdentity("log");
        using var replacement = second.Stream;
        Assert.NotEqual(first.Identity, second.Identity);
        var renamed = pinned.OpenReadWithIdentity("archived");
        using var archived = renamed.Stream;
        Assert.Equal(first.Identity, renamed.Identity);
        using var reader = new StreamReader(old);
        Assert.Equal("old", reader.ReadToEnd());
    }

    [Fact]
    [Trait("Platform", "WindowsJunction")]
    public void WindowsPinnedRootRejectsJunctionAndHardLink()
    {
        var allowed = Path.Combine(root, "allowed");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(allowed);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(allowed, "log"), "inside");
        File.WriteAllText(Path.Combine(outside, "secret"), "outside");
        using var pinned = new PinnedSourceRoot(allowed);
        var opened = pinned.OpenReadWithIdentity("log");
        using (var file = opened.Stream)
        using (var reader = new StreamReader(file))
            Assert.Equal("inside", reader.ReadToEnd());
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("../outside/secret"));
        var link = Path.Combine(allowed, "alias");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false })!)
        { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        try
        { Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("alias/secret")); }
        finally { Directory.Delete(link); }
        var hard = Path.Combine(allowed, "hard");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /H \"{hard}\" \"{Path.Combine(outside, "secret")}\"") { UseShellExecute = false })!)
        { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("hard"));
        File.Move(Path.Combine(allowed, "log"), Path.Combine(allowed, "old"));
        File.WriteAllText(Path.Combine(allowed, "log"), "replacement");
        var replacement = pinned.OpenReadWithIdentity("log");
        using (replacement.Stream)
            Assert.NotEqual(opened.Identity, replacement.Identity);
    }

    [Fact]
    [Trait("Platform", "MacNative")]
    public void MacPinnedRootRejectsLinksAndKeepsActualFileIdentity()
    {
        // Resolve the standard /var -> /private/var alias in the fixture only.
        var canonical = root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
        var real = Path.Combine(canonical, "allowed");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "log"), "inside");
        var outside = Path.Combine(canonical, "outside");
        File.WriteAllText(outside, "outside");
        using var pinned = new PinnedSourceRoot(real);
        var first = pinned.OpenReadWithIdentity("log");
        using var old = first.Stream;
        File.CreateSymbolicLink(Path.Combine(real, "link"), outside);
        Directory.CreateSymbolicLink(Path.Combine(real, "alias"), canonical);
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("link"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("alias/outside"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("../outside"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("missing"));
        using (var p = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { Path.Combine(real, "pipe") }, UseShellExecute = false })!)
        { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("pipe"));
        using (var p = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { outside, Path.Combine(real, "hard") }, UseShellExecute = false })!)
        { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("hard"));
        File.Move(Path.Combine(real, "log"), Path.Combine(real, "old"));
        File.WriteAllText(Path.Combine(real, "log"), "replacement");
        var replacement = pinned.OpenReadWithIdentity("log");
        using (replacement.Stream)
            Assert.NotEqual(first.Identity, replacement.Identity);
        using (var reader = new StreamReader(old))
            Assert.Equal("inside", reader.ReadToEnd());
    }

    [Fact]
    public void MissingAndNonDirectoryRootsAndDirectoryLeavesFailClosed()
    {
        var canonical = OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
        var regular = Path.Combine(canonical, "regular");
        File.WriteAllText(regular, "fixture");
        Directory.CreateDirectory(Path.Combine(canonical, "dir"));
        Assert.Throws<UnauthorizedAccessException>(() => new PinnedSourceRoot(Path.Combine(canonical, "missing")));
        Assert.Throws<UnauthorizedAccessException>(() => new PinnedSourceRoot(regular));
        using var pinned = new PinnedSourceRoot(canonical);
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("dir"));
        Assert.Throws<UnauthorizedAccessException>(() => pinned.OpenRead("regular/child"));
    }

    [Fact]
    [Trait("Platform", "WindowsJunction")]
    public void WindowsRejectsDeviceNamespaceUncAndReservedRootComponents()
    {
        Assert.True(OperatingSystem.IsWindows());
        Assert.Throws<UnauthorizedAccessException>(() => new PinnedSourceRoot(@"\\localhost\synthetic-unapproved-share"));
        Assert.Throws<UnauthorizedAccessException>(() => new PinnedSourceRoot(@"\\?\" + root));
        Assert.Throws<UnauthorizedAccessException>(() => new PinnedSourceRoot(Path.Combine(root, "CON")));
        var allowed = Directory.CreateDirectory(Path.Combine(root, "allowed")).FullName;
        var link = Path.Combine(root, "alias");
        using (var child = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{allowed}\"") { UseShellExecute = false })!)
        { Assert.True(child.WaitForExit(10000)); Assert.Equal(0, child.ExitCode); }
        try
        { Assert.Throws<UnauthorizedAccessException>(() => new PinnedSourceRoot(link)); }
        finally { Directory.Delete(link); }
    }
    public void Dispose() => Directory.Delete(root, true);
}
