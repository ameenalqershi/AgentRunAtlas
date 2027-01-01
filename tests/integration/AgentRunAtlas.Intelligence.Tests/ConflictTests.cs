using AgentRunAtlas.Intelligence.Conflicts;
using Xunit;

namespace AgentRunAtlas.Intelligence.Tests;

public sealed class ConflictTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static SessionWrite Write(string session, string path, double minute, string? parent = null) => new(session, parent, path, Start.AddMinutes(minute));
    private static ConflictReport Detect(params SessionWrite[] writes) => ConflictDetector.Detect(writes, [], [], TimeSpan.FromMinutes(30), []);

    [Fact]
    public void AlternatingWritesAreStrongerThanCloseWrites()
    {
        var alternating = Assert.Single(Detect(Write("a", "x", 0), Write("b", "x", 1), Write("a", "x", 2)).Candidates);
        Assert.Equal((ConflictKind.ConcurrentWrites, ConflictCertainty.Inferred, ConflictConfidence.High), (alternating.Kind, alternating.Certainty, alternating.Confidence));
        Assert.Contains("writesAlternate", alternating.Reasons);
        Assert.Equal(ConflictConfidence.Medium, Assert.Single(Detect(Write("a", "x", 0), Write("b", "x", 10)).Candidates).Confidence);
    }

    [Fact]
    public void DisjointScopesAndDistantWritesAreNotCandidates()
    {
        Assert.Empty(Detect(Write("a", "x", 0), Write("b", "y", 0)).Candidates);
        Assert.Empty(Detect(Write("a", "x", 0), Write("b", "x", 31)).Candidates);
        Assert.Empty(Detect(Write("a", "x", 0), Write("a", "x", 1)).Candidates);
    }

    [Fact]
    public void MostlyEqualFilesAreDuplicatedWorkUnlessOneSessionStartedTheOther()
    {
        SessionWrite[] Work(string? parent) => [.. new[] { "1", "2", "3", "4" }.SelectMany(f => new[] { Write("a", f, 0), Write("b", f, 5, parent) })];
        var found = Assert.Single(Detect(Work(null)).Candidates);
        Assert.Equal((ConflictKind.DuplicatedWork, 4), (found.Kind, found.FileCount));
        var related = Assert.Single(Detect(Work("a")).Candidates);
        Assert.Equal((ConflictKind.ConcurrentWrites, ConflictConfidence.Low), (related.Kind, related.Confidence));
        Assert.Contains("sessionsAreRelated", related.Reasons);
        Assert.Equal(ConflictKind.ConcurrentWrites, Assert.Single(Detect([.. Work(null), .. Enumerable.Range(10, 9).Select(i => Write("a", "only" + i, 0))]).Candidates).Kind);
    }

    [Fact]
    public void OnlyGitConfirmsAndMissingEvidenceIsPassedOn()
    {
        var report = ConflictDetector.Detect([Write("a", "x", 0), Write("b", "x", 1)], [new("one", "main", ["f", "g"]), new("two", "main", ["g"]), new("three", "release", ["g"])], ["merge.txt"], TimeSpan.FromMinutes(5), ["gitIsUnavailable"]);
        Assert.Equal((ConflictKind.UnmergedFile, ConflictCertainty.Confirmed), (report.Candidates[0].Kind, report.Candidates[0].Certainty));
        Assert.All(report.Candidates.Skip(1), c => Assert.Equal(ConflictCertainty.Inferred, c.Certainty));
        var branches = Assert.Single(report.Candidates, c => c.Kind == ConflictKind.BranchOverlap);
        Assert.Equal(["one", "two", "g"], branches.Branches.Concat(branches.Files));
        Assert.Equal(["gitIsUnavailable"], report.MissingEvidence);
    }

    [Fact]
    public void ResultIsBounded()
    {
        var report = Detect([.. Enumerable.Range(0, 20).Select(i => Write("s" + i, "x", i))]);
        Assert.Equal(ConflictDetector.MaxCandidates, report.Candidates.Count);
        Assert.True(report.Truncated);
    }
}
