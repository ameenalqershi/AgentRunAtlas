using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AgentRunAtlas.Graph;

namespace AgentRunAtlas.Git;

public sealed record GitBranch(string Name, string Commit);
public sealed record GitWorktree(string PathId, bool IsCurrent, bool IsBare, bool IsDetached, string? Branch, string? Commit)
{
    public bool IsLocked { get; init; }
    public bool IsPrunable { get; init; }
}
public sealed record GitObservation(string? Branch, string? Head, bool IsUnborn, int ChangedEntries,
    IReadOnlyList<GitBranch> Branches, IReadOnlyList<GitWorktree> Worktrees)
{
    public Guid ProjectId { get; init; }
    public IReadOnlyList<GitBranch> RemoteBranches { get; init; } = [];
    /// <summary>Paths that Git itself reports as unmerged in this working tree.</summary>
    public IReadOnlyList<string> UnmergedPaths { get; init; } = [];
    public CommitGraphSnapshot History { get; init; } = new([], false, false);
}
public sealed class GitDiscoveryException(string message) : Exception(message);

/// <summary>Metadata-only discovery of an owner-approved, trusted local Git repository.
/// Git configuration and the executable must be trusted. No commands probe external worktree
/// contents; paths are keyed identifiers. The observation is not a transactional Git snapshot.</summary>
public sealed partial class ReadOnlyGit
{
    private const int MaxOutput = 4 * 1024 * 1024;
    private readonly string executable;
    private readonly TimeSpan deadline;
    private readonly int historyLimit;
    private readonly Func<Process, bool> startProcess;
    private readonly SemaphoreSlim slots = new(1, 1);
    public ReadOnlyGit(string trustedExecutable, TimeSpan? timeout = null, int historyLimit = 4000)
        : this(trustedExecutable, timeout, historyLimit, static process => process.Start()) { }
    // Internal host-launch seam: the default path still launches the trusted executable.
    internal ReadOnlyGit(string trustedExecutable, TimeSpan? timeout, int historyLimit, Func<Process, bool> startProcess)
    {
        ArgumentNullException.ThrowIfNull(startProcess);
        this.startProcess = startProcess;
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedExecutable);
        if (!Path.IsPathFullyQualified(trustedExecutable))
            throw new ArgumentException("Absolute trusted Git executable required.");
        executable = trustedExecutable;
        if (historyLimit is < 1 or > 20000)
            throw new ArgumentOutOfRangeException(nameof(historyLimit));
        this.historyLimit = historyLimit;
        deadline = timeout ?? TimeSpan.FromSeconds(10);
        if (deadline <= TimeSpan.Zero || deadline > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public async Task<GitObservation> DiscoverAsync(string authorizedRoot, Guid project, ReadOnlyMemory<byte> ownerKey,
        CancellationToken cancellationToken = default)
    {
        if (project == Guid.Empty || ownerKey.Length != 32 || !Path.IsPathFullyQualified(authorizedRoot))
            throw new ArgumentException("Authorized absolute repository root, project and key required.");
        var root = ApprovedRoot(authorizedRoot);
        if (!slots.Wait(0))
            throw new GitDiscoveryException("Git discovery already active.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(deadline);
        var ct = budget.Token;
        try
        {
            var top = await Run(root, ["rev-parse", "--show-toplevel"], ct);
            if (!SamePath(top.TrimEnd('\r', '\n'), root))
                throw new GitDiscoveryException("Exact approved repository root required.");
            var branch = await Branch(root, ct);
            var head = await Head(root, ct);
            if (branch is null && head is null)
                throw new GitDiscoveryException("Invalid HEAD.");
            var refs = await Run(root, ["for-each-ref", "--format=%(objectname)%00%(refname)", "refs/heads", "refs/remotes"], ct);
            var branches = new List<GitBranch>();
            var remoteBranches = new List<GitBranch>();
            var refNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in refs.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\0');
                if (parts.Length != 2 || !ValidSha(parts[0]) || parts[1].Length is < 1 or > 1024 || branches.Count + remoteBranches.Count >= 4096 || !refNames.Add(parts[1]))
                    throw new GitDiscoveryException("Invalid or excessive branch metadata.");
                if (parts[1].StartsWith("refs/heads/", StringComparison.Ordinal) && parts[1].Length > 11)
                    branches.Add(new(parts[1][11..], parts[0]));
                else if (parts[1].StartsWith("refs/remotes/", StringComparison.Ordinal) && parts[1].Length > 13)
                    remoteBranches.Add(new(parts[1][13..], parts[0]));
                else
                    throw new GitDiscoveryException("Unexpected ref namespace.");
            }
            var raw = await Run(root, ["worktree", "list", "--porcelain", "-z"], ct);
            var trees = ParseTrees(raw, root, project, ownerKey.Span);
            var status = await Run(root, ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=normal", "--ignore-submodules=all"], ct);
            if (status.Length != 0 && !status.EndsWith('\0'))
                throw new GitDiscoveryException("Invalid status output.");
            int changed = 0;
            var conflicts = new List<string>();
            foreach (var record in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (record.Length < 4 || record[2] != ' ' || ++changed > 100000)
                    throw new GitDiscoveryException("Invalid or excessive status metadata.");
                if (record[..2] is "DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU" && conflicts.Count < 1000)
                    conflicts.Add(record[3..]);
            }
            var shallow = await Run(root, ["rev-parse", "--is-shallow-repository"], ct);
            if (shallow.Trim() is not ("true" or "false"))
                throw new GitDiscoveryException("Invalid shallow state.");
            var tips = branches.Concat(remoteBranches).Select(x => x.Commit).Concat(trees.Where(x => !x.IsBare && !x.IsPrunable).Select(x => x.Commit))
                .Append(head).Where(x => x is not null && x.Any(c => c != '0')).Distinct(StringComparer.Ordinal).Cast<string>().ToArray();
            var history = (await ReadHistory(root, tips, shallow.Trim() == "true", ct)) with { MissingTips = trees.Any(x => x.IsPrunable) };
            if (refs != await Run(root, ["for-each-ref", "--format=%(objectname)%00%(refname)", "refs/heads", "refs/remotes"], ct) ||
                raw != await Run(root, ["worktree", "list", "--porcelain", "-z"], ct))
                throw new GitDiscoveryException("Refs/worktrees changed during discovery; retry.");
            // Reject detected HEAD races rather than mislabel a mixed observation.
            if (branch != await Branch(root, ct) || head != await Head(root, ct))
                throw new GitDiscoveryException("HEAD changed during discovery; retry.");
            return new(branch, head, head is null, changed, branches.AsReadOnly(), trees) { ProjectId = project, RemoteBranches = remoteBranches.AsReadOnly(), History = history, UnmergedPaths = conflicts.AsReadOnly() };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new GitDiscoveryException("Git observation deadline exceeded."); }
        finally { slots.Release(); }
    }

    private static string ApprovedRoot(string authorizedRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(authorizedRoot));
        for (var current = new DirectoryInfo(root); current is not null; current = current.Parent)
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new GitDiscoveryException("Repository root is missing or linked.");
        return root;
    }

    private async Task<CommitGraphSnapshot> ReadHistory(string root, string[] tips, bool shallow, CancellationToken ct)
    {
        if (tips.Length == 0)
            return new([], false, shallow);
        var (code, raw) = await Execute(root, ["rev-list", "--parents", "--max-count=" + (historyLimit + 1), "--stdin"], ct,
            string.Join('\n', tips) + "\n");
        if (code != 0)
            throw new GitDiscoveryException("History unavailable.");
        var nodes = new List<CommitNode>();
        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length is < 1 or > 129 || fields.Any(x => !ValidSha(x)) || nodes.Count > historyLimit)
                throw new GitDiscoveryException("Invalid or excessive history.");
            nodes.Add(new(fields[0], Array.AsReadOnly(fields[1..])));
        }
        var truncated = nodes.Count > historyLimit;
        if (truncated)
            nodes.RemoveAt(nodes.Count - 1);
        var snapshot = new CommitGraphSnapshot(nodes.AsReadOnly(), truncated, shallow);
        try
        { _ = new CommitGraph(snapshot); }
        catch (ArgumentException) { throw new GitDiscoveryException("Invalid history graph."); }
        return snapshot;
    }

    private async Task<string?> Branch(string root, CancellationToken ct)
    {
        var (code, text) = await Execute(root, ["symbolic-ref", "--quiet", "HEAD"], ct);
        if (code == 1)
            return null;
        var full = text.TrimEnd('\r', '\n');
        if (code != 0 || !full.StartsWith("refs/heads/", StringComparison.Ordinal) || full.Length is < 12 or > 1035)
            throw new GitDiscoveryException("Cannot read branch.");
        return full[11..];
    }
    private async Task<string?> Head(string root, CancellationToken ct)
    {
        var (code, text) = await Execute(root, ["rev-parse", "--verify", "--quiet", "HEAD"], ct);
        if (code == 1)
            return null;
        var sha = text.TrimEnd('\r', '\n');
        if (code != 0 || !ValidSha(sha))
            throw new GitDiscoveryException("Cannot read HEAD.");
        return sha;
    }
    private static bool ValidSha(string s) => s.Length is 40 or 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static IReadOnlyList<GitWorktree> ParseTrees(string raw, string root, Guid project, ReadOnlySpan<byte> key)
    {
        var trees = new List<GitWorktree>();
        string? path = null, sha = null, branch = null;
        bool bare = false, detached = false, locked = false, prunable = false;
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in raw.Split('\0'))
        {
            if (field.Length == 0)
            {
                if (path is null)
                    continue;
                if (trees.Count >= 1024 || (!bare && sha is null))
                    throw new GitDiscoveryException("Invalid worktree metadata.");
                if (!Path.IsPathFullyQualified(path) || path.Length > 4096 || (bare && (branch is not null || detached)) || (detached && branch is not null))
                    throw new GitDiscoveryException("Invalid worktree metadata.");
                var full = Path.GetFullPath(path);
                // No stat, opening, traversal or command in unapproved external worktrees.
                var normalized = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
                var id = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(project.ToString("D") + "\n" + normalized)));
                if (!seenPaths.Add(id))
                    throw new GitDiscoveryException("Duplicate worktree identity.");
                trees.Add(new(id, SamePath(full, root), bare, detached, branch, sha) { IsLocked = locked, IsPrunable = prunable });
                path = sha = branch = null;
                bare = detached = locked = prunable = false;
            }
            else if (field.StartsWith("worktree ", StringComparison.Ordinal) && path is null)
                path = field[9..];
            else if (field.StartsWith("HEAD ", StringComparison.Ordinal) && path is not null && sha is null && ValidSha(field[5..]))
                sha = field[5..];
            else if (field.StartsWith("branch refs/heads/", StringComparison.Ordinal) && path is not null && branch is null && field.Length is > 18 and <= 1042)
                branch = field[18..];
            else if (field == "bare" && path is not null && !bare)
                bare = true;
            else if (field == "detached" && path is not null && !detached)
                detached = true;
            else if (path is not null && !locked && (field == "locked" || field.StartsWith("locked ", StringComparison.Ordinal)))
                locked = true;
            else if (path is not null && !prunable && (field == "prunable" || field.StartsWith("prunable ", StringComparison.Ordinal)))
                prunable = true;
            else
                throw new GitDiscoveryException("Unrecognized worktree metadata.");
        }
        if (path is not null || trees.Count == 0 || trees.Count(t => t.IsCurrent) != 1)
            throw new GitDiscoveryException("Worktree boundaries invalid.");
        return trees.AsReadOnly();
    }
    private async Task<string> Run(string root, string[] args, CancellationToken ct)
    {
        var (code, value) = await Execute(root, args, ct);
        if (code != 0)
            throw new GitDiscoveryException("Read-only Git command failed.");
        return value;
    }
    private async Task<(int Code, string Text)> Execute(string root, string[] args, CancellationToken ct, string? input = null)
    {
        var (code, bytes) = await ExecuteBytes(root, args, ct, input, MaxOutput);
        try
        { return (code, new UTF8Encoding(false, true).GetString(bytes)); }
        catch (DecoderFallbackException) { throw new GitDiscoveryException("Unsupported non-UTF8 Git metadata."); }
    }
    private async Task<(int Code, byte[] Output)> ExecuteBytes(string root, string[] args, CancellationToken ct, string? input, int maxOutput)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "";
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        start.Environment["LC_ALL"] = "C";
        foreach (var arg in new[]{"--no-optional-locks","--no-pager","-c","core.fsmonitor=false","-c","core.untrackedCache=false",
            "-c","core.hooksPath=","-c","submodule.recurse=false","-c","maintenance.auto=false","-c","gc.auto=0"})
            start.ArgumentList.Add(arg);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try
        { if (!startProcess(process)) throw new GitDiscoveryException("Git unavailable."); }
        catch (System.ComponentModel.Win32Exception) { throw new GitDiscoveryException("Git unavailable."); }
        using var cancel = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        var stdout = ReadBounded(process.StandardOutput.BaseStream, maxOutput, ct);
        var stderr = ReadBounded(process.StandardError.BaseStream, 64 * 1024, ct);
        // Kill immediately on either bounded pipe failure; do not wait on a blocked producer.
        void Abort(Task task)
        { if (task.IsFaulted) { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } } }
        _ = stdout.ContinueWith(Abort, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = stderr.ContinueWith(Abort, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        async Task SendInput()
        {
            try
            { if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), ct); }
            finally { process.StandardInput.Close(); }
        }
        try
        {
            await Task.WhenAll(stdout, stderr, SendInput(), process.WaitForExitAsync(ct));
            return (process.ExitCode, await stdout);
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
    private static async Task<byte[]> ReadBounded(Stream stream, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(buffer, ct);
            if (count == 0)
                return output.ToArray();
            if (output.Length + count > limit)
                throw new GitDiscoveryException("Git output budget exceeded.");
            output.Write(buffer, 0, count);
        }
    }
}
