using AgentRunAtlas.Graph;
namespace AgentRunAtlas.Git.Tests;

public sealed class GraphTests
{
    private static string Id(int n) => n.ToString("x40");
    private static CommitNode Node(int n, params int[] parents) => new(Id(n), parents.Select(Id).ToArray());

    [Fact]
    public void ExactEdgesOnlyNoGuessingAcrossMissingHistory()
    {
        var graph = new CommitGraph(new([Node(3, 2), Node(2, 1)], true, false));
        Assert.Equal(Ancestry.Reachable, graph.IsAncestor(Id(1), Id(3)));
        Assert.Equal(Ancestry.Unknown, graph.IsAncestor(Id(4), Id(3)));
        Assert.Equal(Ancestry.Unknown, graph.IsAncestor(Id(3), Id(4)));
        Assert.Equal(Ancestry.Reachable, graph.IsAncestor(Id(3), Id(3)));
        Assert.Throws<ArgumentException>(() => graph.IsAncestor("invalid", Id(3)));
        Assert.Equal(Ancestry.Unknown, new CommitGraph(new([Node(3, 2)], false, false)).IsAncestor(Id(4), Id(3)));
    }
    [Fact]
    public void InvalidOrCyclicGraphsRejected()
    {
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([Node(1, 2), Node(2, 1)], false, false)));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([Node(1), Node(1)], false, false)));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([new("bad", [])], false, false)));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([new(Id(1), [new string('a', 64)])], false, false)));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([Node(1, Enumerable.Range(2, 129).ToArray())], false, false)));
    }
    [Fact]
    public void MissingTipsAndCanonicalIdsHaveExplicitSemantics()
    {
        var graph = new CommitGraph(new([Node(2, 1), Node(1)], false, false) { MissingTips = true });
        Assert.Equal(Ancestry.Reachable, graph.IsAncestor(Id(1), Id(2)));
        Assert.Equal(Ancestry.Unknown, graph.IsAncestor(Id(3), Id(2)));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([new(new string('A', 40), [])], false, false)));
        Assert.Throws<ArgumentException>(() => graph.IsAncestor(Id(1), "invalid"));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new([new(Id(1), ["bad"])], false, false)));
    }

    [Fact]
    public void TwentyThousandCommitChainIsIterativeAndBounded()
    {
        var nodes = Enumerable.Range(1, 20000).Select(i => i == 1 ? Node(i) : Node(i, i - 1)).ToArray();
        var graph = new CommitGraph(new(nodes, false, false));
        Assert.Equal(Ancestry.Reachable, graph.IsAncestor(Id(1), Id(20000)));
        Assert.Equal(Ancestry.NotReachable, graph.IsAncestor(Id(20000), Id(1)));
        Assert.Throws<ArgumentException>(() => new CommitGraph(new(nodes.Append(Node(20001)).ToArray(), false, false)));
    }
}
