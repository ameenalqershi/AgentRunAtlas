using System.Diagnostics;
using System.Security.Cryptography;
namespace AgentRunAtlas.Git.Tests;

public sealed class DiscoveryTests : IDisposable
{
    private readonly string basePath;
    private readonly string root;
    private readonly string git;
    private readonly Guid project=Guid.NewGuid();
    private readonly byte[] key=RandomNumberGenerator.GetBytes(32);
    public DiscoveryTests()
    {
        var temp=Directory.CreateTempSubdirectory("ara-git-").FullName;
        basePath=OperatingSystem.IsMacOS()&&temp.StartsWith("/var/",StringComparison.Ordinal)?"/private"+temp:temp;
        root=Directory.CreateDirectory(Path.Combine(basePath,"repository")).FullName;
        var name=OperatingSystem.IsWindows()?"git.exe":"git";
        git=(Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)
            .Select(x=>Path.Combine(x.Trim('"'),name)).First(File.Exists);
        Run("init","-b","trunk");
        Run("config","user.name","Synthetic Fixture");
        Run("config","user.email","fixture@example.invalid");
        Run("config","core.autocrlf","false");
    }

    private string Run(params string[] args)
    {
        var start=new ProcessStartInfo(git){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var p=Process.Start(start)!;
        var output=p.StandardOutput.ReadToEndAsync();var error=p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(10000));
        Assert.True(p.ExitCode==0,error.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult();
    }
    private void Commit()
    {
        File.WriteAllText(Path.Combine(root,"tracked.txt"),"first\r\nsecond\r\n");
        Run("add","tracked.txt");Run("commit","-m","Synthetic fixture");
    }
    private Task<GitObservation> Observe()=>new ReadOnlyGit(git).DiscoverAsync(root,project,key);
    private Dictionary<string,string> GitFiles()=>Directory.EnumerateFiles(Path.Combine(root,".git"),"*",SearchOption.AllDirectories)
        .ToDictionary(p=>Path.GetRelativePath(root,p),p=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
    private void AssertNoWrites(Dictionary<string,string> before)
    {
        var after=GitFiles();Assert.Equal(before.OrderBy(x=>x.Key),after.OrderBy(x=>x.Key));
    }

    [Fact]
    public async Task UnbornRepositoryDoesNotInventCommit()
    {
        var before=GitFiles();
        var observed=await Observe();
        Assert.True(observed.IsUnborn);Assert.Equal("trunk",observed.Branch);Assert.Null(observed.Head);
        Assert.Empty(observed.Branches);Assert.Single(observed.Worktrees);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task TrunkDirtyCrlfAndDetachedHeadDoNotModifyGitFiles()
    {
        Commit();Run("branch","feature");
        File.AppendAllText(Path.Combine(root,"tracked.txt"),"changed\r\n");
        File.WriteAllText(Path.Combine(root,"new file.txt"),"new");
        var before=GitFiles();
        var observed=await Observe();
        Assert.False(observed.IsUnborn);Assert.Equal("trunk",observed.Branch);
        Assert.Equal(2,observed.ChangedEntries);Assert.Equal(2,observed.Branches.Count);
        AssertNoWrites(before);
        Run("checkout","--detach","HEAD");
        before=GitFiles();
        var detached=await Observe();
        Assert.Null(detached.Branch);Assert.Equal(observed.Head,detached.Head);
        Assert.True(Assert.Single(detached.Worktrees).IsDetached);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task ExternalWorktreeIsOpaqueAndNotProbed()
    {
        Commit();
        string external=Path.Combine(basePath,"SYNTHETIC-PRIVATE-WORKTREE");
        Run("worktree","add","-b","feature",external);
        File.WriteAllText(Path.Combine(external,"untracked"),"outside");
        var before=GitFiles();
        var observed=await Observe();
        Assert.Equal(0,observed.ChangedEntries);
        Assert.Equal(2,observed.Worktrees.Count);
        var other=Assert.Single(observed.Worktrees,x=>!x.IsCurrent);
        Assert.Equal("feature",other.Branch);Assert.Equal(64,other.PathId.Length);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-WORKTREE",System.Text.Json.JsonSerializer.Serialize(observed));
        var different=await new ReadOnlyGit(git).DiscoverAsync(root,Guid.NewGuid(),key);
        Assert.NotEqual(other.PathId,Assert.Single(different.Worktrees,x=>!x.IsCurrent).PathId);
        AssertNoWrites(before);
    }
    [Fact]
    public async Task RejectsSubdirectoryAndMissingRepository()
    {
        Commit();var child=Directory.CreateDirectory(Path.Combine(root,"child")).FullName;
        var reader=new ReadOnlyGit(git);
        await Assert.ThrowsAsync<GitDiscoveryException>(()=>reader.DiscoverAsync(child,project,key));
        await Assert.ThrowsAsync<GitDiscoveryException>(()=>reader.DiscoverAsync(Path.Combine(basePath,"missing"),project,key));
    }
    [Fact]
    public async Task ConfiguredFsMonitorIsNotExecuted()
    {
        Commit();
        Run("config","core.fsmonitor","nonexistent-fixture-hook");
        var before=GitFiles();
        var observation=await Observe();
        Assert.Equal(0,observation.ChangedEntries);
        AssertNoWrites(before);
    }
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(key);
        // Git object files may be read-only on Windows.
        foreach(var file in Directory.EnumerateFiles(basePath,"*",SearchOption.AllDirectories))
            File.SetAttributes(file,FileAttributes.Normal);
        Directory.Delete(basePath,true);
    }
}
