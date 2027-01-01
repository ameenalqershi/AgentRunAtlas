using AgentRunAtlas.Git;
using AgentRunAtlas.Graph;

namespace AgentRunAtlas.Planning;

public sealed record InferredBranch(string Name, bool Remote, string Commit, Ancestry Reachability);
public sealed record InferredMap(string? CurrentBranch, string? Head, bool Incomplete, IReadOnlyList<InferredBranch> Branches);
public sealed record PlanningProjection(PlanView Declaration, InferredMap? Inference, PlanEvidence? DisplayEvidence);

/// <summary>Inferred Git observations are separate from declarations, never synthesized
/// task completion. A missing or invalid plan preserves the last valid declaration.</summary>
public static class PlanProjection
{
    public static PlanningProjection Compose(PlanView declaration, GitObservation? git)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (git is not null && git.ProjectId != declaration.ProjectId)
            throw new UnauthorizedAccessException("Cross-project inference rejected.");
        if (declaration.Availability == PlanAvailability.Declared)
            return new(declaration, null, PlanEvidence.Declared);
        if (git is null)
            return new(declaration, null, declaration.LastValid is null ? null : PlanEvidence.Declared);
        if (git.Branches.Count + git.RemoteBranches.Count > 4096)
            throw new ArgumentException("Branch budget exceeded.");
        var graph = new CommitGraph(git.History);
        var branches = new List<InferredBranch>();
        foreach (var branch in git.Branches)
            branches.Add(Create(branch, false));
        foreach (var branch in git.RemoteBranches)
            branches.Add(Create(branch, true));
        var map = new InferredMap(git.Branch, git.Head, git.History.Shallow || git.History.Truncated || git.History.MissingTips,
            branches.AsReadOnly());
        // Last-valid remains separately available, including when the display uses inference.
        return new(declaration, map, PlanEvidence.Inferred);
        InferredBranch Create(GitBranch branch, bool remote) => new(branch.Name, remote, branch.Commit,
            git.Head is null ? Ancestry.Unknown : graph.IsAncestor(branch.Commit, git.Head));
    }
}
