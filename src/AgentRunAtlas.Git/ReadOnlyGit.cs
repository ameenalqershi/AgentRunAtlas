using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AgentRunAtlas.Git;

public sealed record GitBranch(string Name,string Commit);
public sealed record GitWorktree(string PathId,bool IsCurrent,bool IsBare,bool IsDetached,string? Branch,string? Commit);
public sealed record GitObservation(string? Branch,string? Head,bool IsUnborn,int ChangedEntries,
    IReadOnlyList<GitBranch> Branches,IReadOnlyList<GitWorktree> Worktrees);
public sealed class GitDiscoveryException(string message):Exception(message);

/// <summary>Metadata-only discovery of an owner-approved, trusted local Git repository.
/// Git configuration and the executable must be trusted. No commands probe external worktree
/// contents; paths are keyed identifiers. The observation is not a transactional Git snapshot.</summary>
public sealed class ReadOnlyGit
{
    private const int MaxOutput=4*1024*1024;
    private readonly string executable;
    private readonly TimeSpan deadline;
    public ReadOnlyGit(string trustedExecutable,TimeSpan? timeout=null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedExecutable);
        if(!Path.IsPathFullyQualified(trustedExecutable)) throw new ArgumentException("Absolute trusted Git executable required.");
        executable=trustedExecutable;
        deadline=timeout??TimeSpan.FromSeconds(10);
        if(deadline<=TimeSpan.Zero || deadline>TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public async Task<GitObservation> DiscoverAsync(string authorizedRoot,Guid project,ReadOnlyMemory<byte> ownerKey,
        CancellationToken cancellationToken=default)
    {
        if(project==Guid.Empty || ownerKey.Length!=32 || !Path.IsPathFullyQualified(authorizedRoot))
            throw new ArgumentException("Authorized absolute repository root, project and key required.");
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(authorizedRoot));
        for(var current=new DirectoryInfo(root);current is not null;current=current.Parent)
            if(!current.Exists || (current.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new GitDiscoveryException("Repository root is missing or linked.");
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(deadline);
        var ct=budget.Token;
        try
        {
            var top=await Run(root,["rev-parse","--show-toplevel"],ct);
            if(!SamePath(top.TrimEnd('\r','\n'),root)) throw new GitDiscoveryException("Exact approved repository root required.");
            var branch=await Branch(root,ct);
            var head=await Head(root,ct);
            if(branch is null && head is null) throw new GitDiscoveryException("Invalid HEAD.");
            var refs=await Run(root,["for-each-ref","--format=%(objectname)%00%(refname:short)","refs/heads"],ct);
            var branches=new List<GitBranch>();
            foreach(var line in refs.Split('\n',StringSplitOptions.RemoveEmptyEntries))
            {
                var parts=line.TrimEnd('\r').Split('\0');
                if(parts.Length!=2 || !ValidSha(parts[0]) || parts[1].Length is <1 or >1024 || branches.Count>=4096)
                    throw new GitDiscoveryException("Invalid or excessive branch metadata.");
                branches.Add(new(parts[1],parts[0]));
            }
            var raw=await Run(root,["worktree","list","--porcelain","-z"],ct);
            var trees=ParseTrees(raw,root,project,ownerKey.Span);
            var status=await Run(root,["status","--porcelain=v1","-z","--no-renames","--untracked-files=normal","--ignore-submodules=all"],ct);
            if(status.Length!=0 && !status.EndsWith('\0')) throw new GitDiscoveryException("Invalid status output.");
            int changed=0;
            foreach(var record in status.Split('\0',StringSplitOptions.RemoveEmptyEntries))
            {
                if(record.Length<4 || record[2]!=' ' || ++changed>100000)
                    throw new GitDiscoveryException("Invalid or excessive status metadata.");
            }
            // Reject detected HEAD races rather than mislabel a mixed observation.
            if(branch!=await Branch(root,ct) || head!=await Head(root,ct))
                throw new GitDiscoveryException("HEAD changed during discovery; retry.");
            return new(branch,head,head is null,changed,branches.AsReadOnly(),trees);
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested)
        { throw new GitDiscoveryException("Git observation deadline exceeded."); }
    }

    private async Task<string?> Branch(string root,CancellationToken ct)
    {
        var (code,text)=await Execute(root,["symbolic-ref","--quiet","--short","HEAD"],ct);
        if(code==1) return null;
        if(code!=0 || text.TrimEnd('\r','\n').Length is <1 or >1024) throw new GitDiscoveryException("Cannot read branch.");
        return text.TrimEnd('\r','\n');
    }
    private async Task<string?> Head(string root,CancellationToken ct)
    {
        var (code,text)=await Execute(root,["rev-parse","--verify","--quiet","HEAD"],ct);
        if(code==1) return null;
        var sha=text.TrimEnd('\r','\n');
        if(code!=0 || !ValidSha(sha)) throw new GitDiscoveryException("Cannot read HEAD.");
        return sha;
    }
    private static bool ValidSha(string s)=>s.Length is 40 or 64 && s.All(char.IsAsciiHexDigit);
    private static bool SamePath(string a,string b)=>string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
    private static IReadOnlyList<GitWorktree> ParseTrees(string raw,string root,Guid project,ReadOnlySpan<byte> key)
    {
        var trees=new List<GitWorktree>();
        string? path=null,sha=null,branch=null;
        bool bare=false,detached=false;
        foreach(var field in raw.Split('\0'))
        {
            if(field.Length==0)
            {
                if(path is null) continue;
                if(trees.Count>=1024 || (!bare && sha is null)) throw new GitDiscoveryException("Invalid worktree metadata.");
                var full=Path.GetFullPath(path);
                // No stat, opening, traversal or command in unapproved external worktrees.
                var normalized=OperatingSystem.IsWindows()?full.ToUpperInvariant():full;
                var id=Convert.ToHexStringLower(HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(project.ToString("D")+"\n"+normalized)));
                trees.Add(new(id,SamePath(full,root),bare,detached,branch,sha));
                path=sha=branch=null;bare=detached=false;
            }
            else if(field.StartsWith("worktree ",StringComparison.Ordinal) && path is null) path=field[9..];
            else if(field.StartsWith("HEAD ",StringComparison.Ordinal) && path is not null && ValidSha(field[5..])) sha=field[5..];
            else if(field.StartsWith("branch refs/heads/",StringComparison.Ordinal) && path is not null) branch=field[18..];
            else if(field=="bare") bare=true;
            else if(field=="detached") detached=true;
            else if(field=="locked" || field=="prunable" || field.StartsWith("locked ",StringComparison.Ordinal) || field.StartsWith("prunable ",StringComparison.Ordinal)) { }
            else throw new GitDiscoveryException("Unrecognized worktree metadata.");
        }
        if(path is not null || trees.Count==0 || trees.Count(t=>t.IsCurrent)!=1) throw new GitDiscoveryException("Worktree boundaries invalid.");
        return trees.AsReadOnly();
    }
    private async Task<string> Run(string root,string[] args,CancellationToken ct)
    {
        var (code,value)=await Execute(root,args,ct);
        if(code!=0) throw new GitDiscoveryException("Read-only Git command failed.");
        return value;
    }
    private async Task<(int Code,string Text)> Execute(string root,string[] args,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start=new ProcessStartInfo(executable){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true};
        foreach(var name in start.Environment.Keys.Where(k=>k.StartsWith("GIT_",StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
        start.Environment["GIT_OPTIONAL_LOCKS"]="0";
        start.Environment["GIT_TERMINAL_PROMPT"]="0";
        start.Environment["GIT_CONFIG_NOSYSTEM"]="1";
        start.Environment["GIT_CONFIG_GLOBAL"]=OperatingSystem.IsWindows()?"NUL":"/dev/null";
        start.Environment["GIT_NO_LAZY_FETCH"]="1";
        start.Environment["GIT_ALLOW_PROTOCOL"]="";
        start.Environment["GIT_NO_REPLACE_OBJECTS"]="1";
        start.Environment["LC_ALL"]="C";
        foreach(var arg in new[]{"--no-optional-locks","--no-pager","-c","core.fsmonitor=false","-c","core.untrackedCache=false",
            "-c","core.hooksPath=","-c","submodule.recurse=false","-c","maintenance.auto=false","-c","gc.auto=0"}) start.ArgumentList.Add(arg);
        foreach(var arg in args) start.ArgumentList.Add(arg);
        using var process=new Process{StartInfo=start};
        try { if(!process.Start()) throw new GitDiscoveryException("Git unavailable."); }
        catch(System.ComponentModel.Win32Exception) { throw new GitDiscoveryException("Git unavailable."); }
        process.StandardInput.Close();
        using var cancel=ct.Register(()=>{try{if(!process.HasExited)process.Kill(true);}catch(InvalidOperationException){}});
        var stdout=ReadBounded(process.StandardOutput.BaseStream,MaxOutput,ct);
        var stderr=ReadBounded(process.StandardError.BaseStream,64*1024,ct);
        // Kill immediately on either bounded pipe failure; do not wait on a blocked producer.
        void Abort(Task task){if(task.IsFaulted){try{if(!process.HasExited)process.Kill(true);}catch(InvalidOperationException){}}}
        _=stdout.ContinueWith(Abort,CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        _=stderr.ContinueWith(Abort,CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        try
        {
            await Task.WhenAll(stdout,stderr,process.WaitForExitAsync(ct));
            return (process.ExitCode,new UTF8Encoding(false,true).GetString(await stdout));
        }
        catch(DecoderFallbackException) { throw new GitDiscoveryException("Unsupported non-UTF8 Git metadata."); }
        finally { if(!process.HasExited) process.Kill(true); }
    }
    private static async Task<byte[]> ReadBounded(Stream stream,int limit,CancellationToken ct)
    {
        using var output=new MemoryStream();
        var buffer=new byte[8192];
        while(true)
        {
            int count=await stream.ReadAsync(buffer,ct);
            if(count==0) return output.ToArray();
            if(output.Length+count>limit) throw new GitDiscoveryException("Git output budget exceeded.");
            output.Write(buffer,0,count);
        }
    }
}
