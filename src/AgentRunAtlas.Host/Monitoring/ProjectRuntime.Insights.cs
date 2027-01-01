using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Git;
using AgentRunAtlas.Host.Insights;
using AgentRunAtlas.Intelligence.Changes;
using AgentRunAtlas.Intelligence.Conflicts;
using AgentRunAtlas.Runtime.Monitoring;
using AgentRunAtlas.Verification.Checks;

namespace AgentRunAtlas.Host.Monitoring;

/// <summary>Analysis on request. Results for two fixed commits never change, so they are kept.</summary>
public sealed partial class ProjectRuntime
{
    private const int MaxComparedBranches = 8;
    private static readonly string[] DefaultBranches = ["main", "master", "trunk", "develop"];
    private readonly SemaphoreSlim analysisGate = new(1, 1);
    private readonly Dictionary<(string, string), ChangeAnalysisDto> analyses = [];
    private readonly Dictionary<(string, string), GitComparison> comparisons = [];

    private GitObservation? GitView()
    {
        lock (gate)
            return gitView;
    }

    /// <param name="against">Branch or complete commit to compare with. Null uses the default branch, or
    /// the previous commit when the project is on the default branch.</param>
    public async Task<ChangeAnalysisDto?> AnalysisAsync(string? against, CancellationToken cancellationToken)
    {
        if (git is null || GitView() is not { } view)
            return InsightMapper.Unavailable(gitState == "notRepository" ? "noRepository" : "unavailable");
        if (view.Head is not { } head)
            return InsightMapper.Unavailable("noCommit");
        await analysisGate.WaitAsync(cancellationToken);
        try
        {
            string? start = null, label = against;
            if (against is not null)
            {
                var tip = view.Branches.Concat(view.RemoteBranches).FirstOrDefault(b => b.Name == against)?.Commit ?? view.History.Commits.FirstOrDefault(c => c.Sha == against)?.Sha;
                if (tip is null)
                    return null;
                start = await git.MergeBaseAsync(Registration.Root, tip, head, cancellationToken);
            }
            else
            {
                if (DefaultBranch(view) is { } main && main.Name != view.Branch)
                    (start, label) = (await git.MergeBaseAsync(Registration.Root, main.Commit, head, cancellationToken), main.Name);
                if (start is null || start == head)
                    (start, label) = (view.History.Commits.FirstOrDefault(c => c.Sha == head)?.Parents.FirstOrDefault(), "previous commit");
            }
            if (start is null)
                return InsightMapper.Unavailable("noBase", head);
            if (analyses.TryGetValue((start, head), out var known))
                return known with { Against = label };
            var result = InsightMapper.Changes(await new ChangeAnalyzer(git).AnalyzeAsync(Registration.Root, start, head, Mapper(Capture().Plan), cancellationToken), label!);
            if (analyses.Count >= 8)
                analyses.Clear();
            return analyses[(start, head)] = result;
        }
        catch (GitDiscoveryException) { return InsightMapper.Unavailable("unavailable", head); }
        finally { analysisGate.Release(); }
    }

    private static GitBranch? DefaultBranch(GitObservation view) => DefaultBranches.Select(n => view.Branches.FirstOrDefault(b => b.Name == n)).FirstOrDefault(b => b is not null)
        ?? DefaultBranches.Select(n => view.RemoteBranches.FirstOrDefault(b => b.Name == "origin/" + n)).FirstOrDefault(b => b is not null);

    public async Task<ConflictReportDto> ConflictsAsync(CancellationToken cancellationToken)
    {
        var view = Capture();
        var missing = new List<string>();
        var writes = view.Sessions.SelectMany(s => s.Work.Where(w => w.Paths is { Count: > 0 } && w.ReportedStatus != ObservedWorkStatus.Failed)
            .SelectMany(w => w.Paths!.Select(PathName).OfType<string>().Select(p => new SessionWrite(s.Session.SessionId.ToString(), s.Parent?.SessionId.ToString(), p, w.SourceAt ?? w.ObservedAt)))).ToArray();
        if (view.Sessions.SelectMany(s => s.Work).SelectMany(w => w.Paths ?? []).Any(p => PathName(p) is null))
            missing.Add("someFilesHaveNoKnownName");
        if (view.Sessions.Any(s => s.CompactedWork > 0))
            missing.Add("oldWorkWasCompacted");
        var observed = GitView();
        var branches = new List<BranchFiles>();
        if (git is null || observed is null)
            missing.Add("gitIsUnavailable");
        else if (DefaultBranch(observed) is { } main)
            try
            {
                // Only branches that are checked out now: those are where agents can be working.
                foreach (var tree in observed.Worktrees.Where(w => !w.IsPrunable && w.Branch is not null && w.Branch != main.Name && w.Commit is not null).Take(MaxComparedBranches))
                    if (await git.MergeBaseAsync(Registration.Root, main.Commit, tree.Commit!, cancellationToken) is { } start && start != tree.Commit)
                        branches.Add(new(tree.Branch!, main.Name, [.. (await CompareAsync(start, tree.Commit!, cancellationToken)).Files.Select(f => f.Path)]));
            }
            catch (GitDiscoveryException) { missing.Add("gitIsUnavailable"); }
        // A shell command can change files without reporting which ones.
        if (view.Sessions.SelectMany(s => s.Work).Any(w => w.Kind == MonitoredWorkKind.Tool && w.Paths is null or { Count: 0 } && w.Tool is "Bash" or "shell" or "exec_command" or "bash"))
            missing.Add("shellCommandsDoNotReportFiles");
        var labels = view.Sessions.ToDictionary(s => s.Session.SessionId.ToString(), s => DashboardMapper.Label(s.Session), StringComparer.Ordinal);
        return InsightMapper.Conflicts(ConflictDetector.Detect(writes, branches, observed?.UnmergedPaths ?? [], options.ConflictWindow, missing), id => labels[id]);
    }
    private async Task<GitComparison> CompareAsync(string start, string head, CancellationToken cancellationToken)
    {
        lock (comparisons)
            if (comparisons.TryGetValue((start, head), out var known))
                return known;
        var result = await git!.CompareAsync(Registration.Root, start, head, cancellationToken);
        lock (comparisons)
        {
            if (comparisons.Count >= 64)
                comparisons.Clear();
            return comparisons[(start, head)] = result;
        }
    }

    public MetricsDto? Metrics(string? session)
    {
        SessionKey? key = null;
        return session is not null && (key = Find(session)) is null ? null : InsightMapper.Metrics(store, key, Capture().Sequence);
    }

    public EvidencePageDto Evidence(string? commit, string? task, long before, int limit) => InsightMapper.Evidence(evidence, commit, task, before, limit);
    public GateDto? Gate(string? commit, string? task) => (commit ?? GitView()?.Head) is { } head
        ? InsightMapper.Gate(AcceptanceGate.Evaluate(ProjectStores.Policy(state, Registration.Id), head, task, evidence.Verify().Intact ? ProjectStores.ForCommit(evidence, head) : [])) : null;
    public CoordinationDto Coordination() => InsightMapper.Coordination(coordination);
    /// <summary>A command changed stored data of this project.</summary>
    public void Touch() => Notify();
}
