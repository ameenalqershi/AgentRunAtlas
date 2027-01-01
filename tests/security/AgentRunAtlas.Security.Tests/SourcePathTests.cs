using AgentRunAtlas.Security;

namespace AgentRunAtlas.Security.Tests;

public sealed class SourcePathTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-path-").FullName;

    [Fact]
    public void ExistingNestedFileIsCandidate()
    {
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        File.WriteAllText(Path.Combine(root, "logs", "sample.jsonl"), "{}");
        Assert.True(SourcePathPreflight.IsCandidate(root, "logs/sample.jsonl"));
        Assert.False(SourcePathPreflight.IsCandidate(root, "logs"));
        Assert.False(SourcePathPreflight.IsCandidate(root, "missing"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("logs/../../outside")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/outside")]
    [InlineData("logs\\file")]
    [InlineData("logs//file")]
    [InlineData("logs/./file")]
    [InlineData("logs/file:stream")]
    [InlineData("logs/NUL.txt")]
    [InlineData("logs/COM¹.txt")]
    [InlineData("logs/file. ")]
    [InlineData("")]
    [InlineData(null)]
    public void RejectUnsafeRelativePath(string? path) => Assert.False(SourcePathPreflight.IsCandidate(root, path));

    [Fact]
    [Trait("Platform", "UnixSymlinks")]
    public void RejectSymlinkWhenSupported()
    {
        var target = Path.Combine(root, "target");
        File.WriteAllText(target, "{}");
        var link = Path.Combine(root, "link");
        // Windows symlink creation requires developer mode or privilege; do not silently
        // count an unavailable capability as a verified symlink test.
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Run on Unix; Windows junction coverage is pending.");
        File.CreateSymbolicLink(link, target);
        Assert.False(SourcePathPreflight.IsCandidate(root, "link"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "data"), "{}");
        Directory.CreateSymbolicLink(Path.Combine(root, "alias"), Path.Combine(root, "sub"));
        Assert.False(SourcePathPreflight.IsCandidate(root, "alias/data"));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("COM0")]
    [InlineData("LPT9")]
    [InlineData("COM²")]
    [InlineData("LPT³")]
    [InlineData("bad.")]
    [InlineData("bad?name")]
    public void RejectAdditionalReservedAndMalformedSegments(string segment)
        => Assert.False(SourcePathPreflight.IsCandidate(root, segment));

    [Fact]
    public void SimilarNonDeviceNamesCanBeCandidates()
    {
        foreach (var name in new[] { "COMa", "LPTa", "ABC1", "ordinary" })
        {
            File.WriteAllText(Path.Combine(root, name), "fixture");
            Assert.True(SourcePathPreflight.IsCandidate(root, name));
        }
        Assert.False(SourcePathPreflight.IsCandidate(root, new string('a', 256)));
        Assert.False(SourcePathPreflight.IsCandidate(root, "ordinary/child"));
        Assert.False(SourcePathPreflight.IsCandidate(root + "\0", "ordinary"));
    }
    public void Dispose() => Directory.Delete(root, true);
}
