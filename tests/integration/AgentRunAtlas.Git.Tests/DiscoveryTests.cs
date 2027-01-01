using System.Diagnostics;
using System.Security.Cryptography;
using AgentRunAtlas.Graph;
namespace AgentRunAtlas.Git.Tests;

public sealed class DiscoveryTests : IDisposable
{
    private readonly string basePath;
    private readonly string root;
    private readonly string git;
    private readonly Guid project = Guid.NewGuid();
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    public DiscoveryTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-git-").FullName;
        basePath = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
        root = Directory.CreateDirectory(Path.Combine(basePath, "repository")).FullName;
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        git = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(x => Path.Combine(x.Trim('"'), name)).First(File.Exists);
        Run("init", "-b", "trunk");
        Run("config", "user.name", "Synthetic Fixture");
        Run("config", "user.email", "fixture@example.invalid");
        Run("config", "core.autocrlf", "false");
        Run("config", "maintenance.auto", "false");
        Run("config", "gc.auto", "0");
    }

    private string Run(params string[] args)
    {
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(10000));
        Assert.True(p.ExitCode == 0, error.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult();
    }
    private void Commit()
    {
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "first\r\nsecond\r\n");
        Run("add", "tracked.txt");
        Run("commit", "-m", "Synthetic fixture");
    }
    private Task<GitObservation> Observe() => new ReadOnlyGit(git).DiscoverAsync(root, project, key);
    private Dictionary<string, string> GitFiles() => Directory.EnumerateFiles(Path.Combine(root, ".git"), "*", SearchOption.AllDirectories)
        .ToDictionary(p => Path.GetRelativePath(root, p), p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))) + "|" + File.GetLastWriteTimeUtc(p).Ticks);
    private void AssertNoWrites(Dictionary<string, string> before)
    {
        var after = GitFiles();
        Assert.Equal(before.OrderBy(x => x.Key), after.OrderBy(x => x.Key));
    }

    [Fact]
    public async Task UnbornRepositoryDoesNotInventCommit()
    {
        var before = GitFiles();
        var observed = await Observe();
        Assert.Equal(project, observed.ProjectId);
        Assert.True(observed.IsUnborn);
        Assert.Equal("trunk", observed.Branch);
        Assert.Null(observed.Head);
        Assert.Empty(observed.Branches);
        Assert.Single(observed.Worktrees);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task TrunkDirtyCrlfAndDetachedHeadDoNotModifyGitFiles()
    {
        Commit();
        Run("branch", "feature");
        File.AppendAllText(Path.Combine(root, "tracked.txt"), "changed\r\n");
        File.WriteAllText(Path.Combine(root, "new file.txt"), "new");
        var before = GitFiles();
        var observed = await Observe();
        Assert.False(observed.IsUnborn);
        Assert.Equal("trunk", observed.Branch);
        Assert.Equal(2, observed.ChangedEntries);
        Assert.Equal(2, observed.Branches.Count);
        AssertNoWrites(before);
        Run("checkout", "--detach", "HEAD");
        before = GitFiles();
        var detached = await Observe();
        Assert.Null(detached.Branch);
        Assert.Equal(observed.Head, detached.Head);
        Assert.True(Assert.Single(detached.Worktrees).IsDetached);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task ExternalWorktreeIsOpaqueAndNotProbed()
    {
        Commit();
        string external = Path.Combine(basePath, "SYNTHETIC-PRIVATE-WORKTREE");
        Run("worktree", "add", "-b", "feature", external);
        File.WriteAllText(Path.Combine(external, "untracked"), "outside");
        var before = GitFiles();
        var observed = await Observe();
        Assert.Equal(0, observed.ChangedEntries);
        Assert.Equal(2, observed.Worktrees.Count);
        var other = Assert.Single(observed.Worktrees, x => !x.IsCurrent);
        Assert.Equal("feature", other.Branch);
        Assert.Equal(64, other.PathId.Length);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-WORKTREE", System.Text.Json.JsonSerializer.Serialize(observed));
        var different = await new ReadOnlyGit(git).DiscoverAsync(root, Guid.NewGuid(), key);
        Assert.NotEqual(other.PathId, Assert.Single(different.Worktrees, x => !x.IsCurrent).PathId);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task RejectsSubdirectoryAndMissingRepository()
    {
        Commit();
        var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        var reader = new ReadOnlyGit(git);
        await Assert.ThrowsAsync<GitDiscoveryException>(() => reader.DiscoverAsync(child, project, key));
        await Assert.ThrowsAsync<GitDiscoveryException>(() => reader.DiscoverAsync(Path.Combine(basePath, "missing"), project, key));
    }
    [Fact]
    public async Task ConfiguredFsMonitorIsNotExecuted()
    {
        Commit();
        Run("config", "core.fsmonitor", "nonexistent-fixture-hook");
        var before = GitFiles();
        var observation = await Observe();
        Assert.Equal(0, observation.ChangedEntries);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task ExactHistoryDistinguishesUnmergedAndMergedBranchesAndRemoteRefs()
    {
        Commit();
        string initial = Run("rev-parse", "HEAD").Trim();
        Run("checkout", "-b", "feature");
        File.WriteAllText(Path.Combine(root, "feature"), "feature");
        Run("add", "feature");
        Run("commit", "-m", "Same subject");
        string feature = Run("rev-parse", "HEAD").Trim();
        Run("checkout", "trunk");
        File.WriteAllText(Path.Combine(root, "trunk"), "trunk");
        Run("add", "trunk");
        Run("commit", "-m", "Same subject");
        string trunk = Run("rev-parse", "HEAD").Trim();
        Run("update-ref", "refs/remotes/origin/feature", feature);
        var before = GitFiles();
        var observed = await Observe();
        Assert.Equal("origin/feature", Assert.Single(observed.RemoteBranches).Name);
        Assert.Equal(3, observed.History.Commits.Count);
        var graph = new CommitGraph(observed.History);
        Assert.Equal(Ancestry.Reachable, graph.IsAncestor(initial, feature));
        Assert.Equal(Ancestry.NotReachable, graph.IsAncestor(feature, trunk));
        Assert.Equal(Ancestry.NotReachable, graph.IsAncestor(trunk, feature));
        AssertNoWrites(before);
        Run("merge", "--no-ff", "feature", "-m", "Synthetic merge");
        before = GitFiles();
        observed = await Observe();
        graph = new CommitGraph(observed.History);
        Assert.Equal(Ancestry.Reachable, graph.IsAncestor(feature, observed.Head!));
        Assert.Equal(2, Assert.Single(observed.History.Commits, x => x.Sha == observed.Head).Parents.Count);
        AssertNoWrites(before);
    }

    [Fact]
    public async Task TruncatedHistoryDoesNotClaimUnmerged()
    {
        Commit();
        string initial = Run("rev-parse", "HEAD").Trim();
        for (int i = 0; i < 3; i++)
        {
            File.AppendAllText(Path.Combine(root, "tracked.txt"), i.ToString());
            Run("add", "tracked.txt");
            Run("commit", "-m", "Next");
        }
        var observed = await new ReadOnlyGit(git, historyLimit: 1).DiscoverAsync(root, project, key);
        Assert.True(observed.History.Truncated);
        Assert.Single(observed.History.Commits);
        Assert.Equal(Ancestry.Unknown, new CommitGraph(observed.History).IsAncestor(initial, observed.Head!));
    }

    [Fact]
    public async Task ActualShallowCloneReportsUnknownBeyondBoundary()
    {
        Commit();
        string old = Run("rev-parse", "HEAD").Trim();
        File.AppendAllText(Path.Combine(root, "tracked.txt"), "next");
        Run("add", "tracked.txt");
        Run("commit", "-m", "Next");
        var clone = Path.Combine(basePath, "shallow");
        Run("clone", "--depth", "1", new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri, clone);
        var observation = await new ReadOnlyGit(git).DiscoverAsync(clone, project, key);
        Assert.True(observation.History.Shallow);
        Assert.Single(observation.History.Commits);
        Assert.Equal(Ancestry.Unknown, new CommitGraph(observation.History).IsAncestor(old, observation.Head!));
    }

    [Fact]
    public async Task LinkedRootIsRejectedBeforeGitStarts()
    {
        Commit();
        var link = Path.Combine(basePath, "alias");
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{root}\"") { UseShellExecute = false })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(link, root);
        try
        { await Assert.ThrowsAsync<GitDiscoveryException>(() => new ReadOnlyGit(git).DiscoverAsync(link, project, key)); }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task UnicodeAndStagedRenameAreCountedWithoutExposingNamesOrWritingIndex()
    {
        Commit();
        const string name = "\u0645\u0644\u0641-\u65e5\u672c.txt";
        Run("mv", "tracked.txt", name);
        File.WriteAllText(Path.Combine(root, "new-" + name), "untracked");
        var before = GitFiles();
        var observation = await Observe();
        // With --no-renames, a rename contributes deletion and addition.
        Assert.Equal(3, observation.ChangedEntries);
        Assert.DoesNotContain(name, System.Text.Json.JsonSerializer.Serialize(observation));
        AssertNoWrites(before);
    }

    [Fact]
    public async Task BranchNameCollisionAndLockedWorktreeKeepExactIdentity()
    {
        Commit();
        Run("tag", "trunk");
        string external = Path.Combine(basePath, "locked");
        Run("worktree", "add", "-b", "feature", external);
        Run("worktree", "lock", "--reason", "SYNTHETIC-PRIVATE-REASON", external);
        var before = GitFiles();
        var observation = await Observe();
        Assert.Equal("trunk", observation.Branch);
        Assert.True(Assert.Single(observation.Worktrees, x => !x.IsCurrent).IsLocked);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-REASON", System.Text.Json.JsonSerializer.Serialize(observation));
        AssertNoWrites(before);
    }

    [Fact]
    public async Task BareCommonRepositoryWithAuthorizedLinkedWorktree()
    {
        Commit();
        var bare = Path.Combine(basePath, "bare.git");
        Run("clone", "--bare", root, bare);
        var linked = Path.Combine(basePath, "linked");
        Run("--git-dir=" + bare, "worktree", "add", "-b", "linked", linked);
        var observed = await new ReadOnlyGit(git).DiscoverAsync(linked, project, key);
        Assert.Equal("linked", observed.Branch);
        Assert.True(Assert.Single(observed.Worktrees, x => !x.IsCurrent).IsBare);
        Assert.Single(observed.History.Commits);
    }

    [Fact]
    public async Task PrunableWorktreeIsReportedWithoutPublishingReason()
    {
        Commit();
        var external = Path.Combine(basePath, "gone");
        Run("worktree", "add", "-b", "gone", external);
        Directory.Delete(external, true);
        var before = GitFiles();
        var observation = await Observe();
        Assert.True(Assert.Single(observation.Worktrees, x => !x.IsCurrent).IsPrunable);
        Assert.True(observation.History.MissingTips);
        AssertNoWrites(before);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(key);
        // Git object files may be read-only on Windows.
        foreach (var file in Directory.EnumerateFiles(basePath, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(basePath, true);
    }
}
