using AgentRunAtlas.Git;
using AgentRunAtlas.Graph;

namespace AgentRunAtlas.Planning.Tests;

public sealed class ProjectionTests
{
    private static readonly Guid Project = Guid.NewGuid();
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static PlanView View(PlanAvailability availability, PlanDocument? last = null)
        => new(Project, availability, last is null ? 0 : 1, last, null, last is not null, last is null ? null : PlanEvidence.Declared, null);
    private static GitObservation Git(Guid project) => new("trunk", Sha, false, 0, [new("trunk", Sha)], [])
    { ProjectId = project, History = new([new(Sha, [])], false, false), RemoteBranches = [new("origin/trunk", Sha)] };
    [Fact]
    public void MissingPlanUsesSeparateInferenceAndKeepsLastValidDeclaration()
    {
        var last = new PlanDocument(1, "declared", [], [], []);
        var projection = PlanProjection.Compose(View(PlanAvailability.Missing, last), Git(Project));
        Assert.Same(last, projection.Declaration.LastValid);
        Assert.Equal(PlanEvidence.Inferred, projection.DisplayEvidence);
        Assert.Equal(2, projection.Inference!.Branches.Count);
        Assert.Equal(Ancestry.Reachable, projection.Inference.Branches[0].Reachability);
        Assert.True(projection.Inference.Branches[1].Remote);
        var restored = PlanProjection.Compose(View(PlanAvailability.Declared, last), Git(Project));
        Assert.Equal(PlanEvidence.Declared, restored.DisplayEvidence);
        Assert.Null(restored.Inference);
    }
    [Fact]
    public void InvalidPlanWithoutInferenceNeverInventsState()
    {
        Assert.Null(PlanProjection.Compose(View(PlanAvailability.Invalid), null).DisplayEvidence);
        var last = new PlanDocument(1, "old", [], [], []);
        Assert.Equal(PlanEvidence.Declared, PlanProjection.Compose(View(PlanAvailability.Invalid, last), null).DisplayEvidence);
        Assert.Throws<UnauthorizedAccessException>(() => PlanProjection.Compose(View(PlanAvailability.Missing), Git(Guid.NewGuid())));
    }
    [Fact]
    public void MissingHistoryOrUnbornHeadCannotAssertAncestry()
    {
        var git = Git(Project) with { Head = null, History = new([], true, false) };
        var result = PlanProjection.Compose(View(PlanAvailability.Missing), git);
        Assert.True(result.Inference!.Incomplete);
        Assert.All(result.Inference.Branches, b => Assert.Equal(Ancestry.Unknown, b.Reachability));
        Assert.Throws<ArgumentException>(() => PlanProjection.Compose(View(PlanAvailability.Missing),
            git with { Branches = Enumerable.Repeat(new GitBranch("a", Sha), 4097).ToArray() }));
    }
}
