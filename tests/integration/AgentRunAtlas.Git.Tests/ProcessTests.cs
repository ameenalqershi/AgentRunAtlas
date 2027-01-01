using System.Diagnostics;
namespace AgentRunAtlas.Git.Tests;

public sealed class ProcessTests : IDisposable
{
    private readonly string root;
    private readonly string executable;
    public ProcessTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-gitproc-").FullName;
        root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
        executable = Path.Combine(AppContext.BaseDirectory, "AgentRunAtlas.Git.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Assert.True(File.Exists(executable));
    }
    [Theory]
    [InlineData("stdout", "budget")]
    [InlineData("stderr", "budget")]
    [InlineData("utf8", "UTF8")]
    [InlineData("fail", "failed")]
    public async Task RealChildOutputFailureIsBounded(string mode, string message)
    {
        File.WriteAllText(Path.Combine(root, "fixture-mode"), mode);
        var error = await Assert.ThrowsAsync<GitDiscoveryException>(() => new ReadOnlyGit(executable).DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
        Assert.Contains(message, error.Message);
    }
    [Fact]
    public async Task DeadlineTerminatesRealUnresponsiveChild()
    {
        File.WriteAllText(Path.Combine(root, "fixture-mode"), "hang");
        var error = await Assert.ThrowsAsync<GitDiscoveryException>(() => new ReadOnlyGit(executable, TimeSpan.FromSeconds(3)).DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
        Assert.Contains("deadline", error.Message);
        AssertTerminated();
    }
    [Fact]
    public async Task CancellationAndConcurrentAdmissionAreExplicit()
    {
        File.WriteAllText(Path.Combine(root, "fixture-mode"), "hang");
        var reader = new ReadOnlyGit(executable);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = reader.DiscoverAsync(root, Guid.NewGuid(), new byte[32], cancel.Token);
        while (!File.Exists(Path.Combine(root, "fixture-pid")))
            await Task.Delay(20, cancel.Token);
        var error = await Assert.ThrowsAsync<GitDiscoveryException>(() => reader.DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
        Assert.Contains("already active", error.Message);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        AssertTerminated();
    }
    [Theory]
    [InlineData("nohead", "Invalid HEAD")]
    [InlineData("brancherror", "Cannot read branch")]
    [InlineData("badhead", "Cannot read HEAD")]
    [InlineData("invalidhex-/", "Cannot read HEAD")]
    [InlineData("invalidhex-:", "Cannot read HEAD")]
    [InlineData("invalidhex-G", "Cannot read HEAD")]
    [InlineData("invalidhex-g", "Cannot read HEAD")]
    [InlineData("badref", "branch metadata")]
    [InlineData("badrefsha", "branch metadata")]
    [InlineData("longref", "branch metadata")]
    [InlineData("manyrefs", "branch metadata")]
    [InlineData("duplicateref", "branch metadata")]
    [InlineData("badbranch", "Cannot read branch")]
    [InlineData("emptybranch", "Cannot read branch")]
    [InlineData("longbranch", "Cannot read branch")]
    [InlineData("duplicatetree", "Duplicate worktree")]
    [InlineData("longtree", "worktree metadata")]
    [InlineData("manytrees", "worktree metadata")]
    [InlineData("baretree", "worktree metadata")]
    [InlineData("detachedbranch", "worktree metadata")]
    [InlineData("emptytrees", "Worktree boundaries")]
    [InlineData("unfinishedtree", "Worktree boundaries")]
    [InlineData("treerace", "Refs/worktrees changed")]
    [InlineData("namespace", "namespace")]
    [InlineData("badtree", "worktree metadata")]
    [InlineData("unknownfield", "Unrecognized worktree")]
    [InlineData("missingtree", "worktree metadata")]
    [InlineData("badstatus", "status metadata")]
    [InlineData("unterminated", "status output")]
    [InlineData("badshallow", "shallow state")]
    [InlineData("historyerror", "History unavailable")]
    [InlineData("badhistory", "history")]
    [InlineData("whitespacehistory", "history")]
    [InlineData("manyparents", "history")]
    [InlineData("cycle", "history graph")]
    [InlineData("refrace", "Refs/worktrees changed")]
    [InlineData("headrace", "HEAD changed")]
    public async Task MalformedProtocolAndRacesAreRejected(string mode, string expected)
    {
        File.WriteAllText(Path.Combine(root, "fixture-mode"), "protocol-" + mode);
        var error = await Assert.ThrowsAsync<GitDiscoveryException>(() => new ReadOnlyGit(executable).DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task InvalidInputsAndUnavailableExecutableFailExplicitly()
    {
        Assert.Throws<ArgumentException>(() => new ReadOnlyGit("relative"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReadOnlyGit(executable, historyLimit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReadOnlyGit(executable, TimeSpan.Zero));
        var reader = new ReadOnlyGit(executable);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.DiscoverAsync(root, Guid.Empty, new byte[32]));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.DiscoverAsync(root, Guid.NewGuid(), new byte[31]));
        await Assert.ThrowsAsync<GitDiscoveryException>(() => new ReadOnlyGit(Path.Combine(root, "nonexistent")).DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
    }

    [Fact]
    [Trait("Platform", "WindowsNative")]
    public async Task WindowsChildHasNoVisibleConsoleWindow()
    {
        Assert.True(OperatingSystem.IsWindows());
        File.WriteAllText(Path.Combine(root, "fixture-mode"), "protocol-console");
        var observed = await new ReadOnlyGit(executable).DiscoverAsync(root, Guid.NewGuid(), new byte[32]);
        Assert.Equal("trunk", observed.Branch);
        Assert.Equal("no-visible-console", File.ReadAllText(Path.Combine(root, "console-probe")));
    }

    [Fact]
    public async Task Sha256ObjectIdentifiersRemainExact()
    {
        File.WriteAllText(Path.Combine(root, "fixture-mode"), "protocol-sha256");
        var observed = await new ReadOnlyGit(executable).DiscoverAsync(root, Guid.NewGuid(), new byte[32]);
        Assert.Equal(new string('a', 64), observed.Head);
        Assert.Single(observed.History.Commits);
        Assert.Equal(observed.Head, observed.History.Commits[0].Sha);
    }

    [Fact]
    public async Task HistoryProviderCannotExceedRequestedLookahead()
    {
        File.WriteAllText(Path.Combine(root, "fixture-mode"), "protocol-manyhistory");
        var error = await Assert.ThrowsAsync<GitDiscoveryException>(() => new ReadOnlyGit(executable, historyLimit: 1).DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
        Assert.Contains("history", error.Message);
    }
    [Fact]
    public async Task InheritedGitEnvironmentIsRemovedBeforeLaunchingChild()
    {
        const string variable = "GIT_ATLAS_SYNTHETIC_PROBE";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "fixture");
            File.WriteAllText(Path.Combine(root, "fixture-mode"), "protocol-environment");
            var observed = await new ReadOnlyGit(executable).DiscoverAsync(root, Guid.NewGuid(), new byte[32]);
            Assert.Equal("trunk", observed.Branch);
            Assert.Equal("fixture", Environment.GetEnvironmentVariable(variable));
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Fact]
    public async Task LauncherDecliningToStartDoesNotLeakAdmissionOrReadPipes()
    {
        int attempts = 0;
        var reader = new ReadOnlyGit(executable, TimeSpan.FromSeconds(3), 1, process =>
        {
            Assert.False(process.StartInfo.UseShellExecute);
            Assert.True(process.StartInfo.RedirectStandardOutput);
            attempts++;
            return false;
        });
        for (int i = 0; i < 2; i++)
        {
            var failure = await Assert.ThrowsAsync<GitDiscoveryException>(() => reader.DiscoverAsync(root, Guid.NewGuid(), new byte[32]));
            Assert.Equal("Git unavailable.", failure.Message);
        }
        Assert.Equal(2, attempts);
    }

    private void AssertTerminated()
    {
        int pid = int.Parse(File.ReadAllText(Path.Combine(root, "fixture-pid")), System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var child = Process.GetProcessById(pid);
            Assert.True(child.WaitForExit(3000));
        }
        catch (ArgumentException) { } // already reaped
    }
    public void Dispose() => Directory.Delete(root, true);
}
