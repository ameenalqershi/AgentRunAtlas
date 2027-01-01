namespace AgentRunAtlas.Graph;

public sealed record CommitNode(string Sha, IReadOnlyList<string> Parents);
public enum Ancestry { Unknown, Reachable, NotReachable }
public sealed record CommitGraphSnapshot(IReadOnlyList<CommitNode> Commits, bool Truncated, bool Shallow)
{
    public bool MissingTips { get; init; }
}
/// <summary>Only exact object identity and parent edges establish ancestry. Missing
/// history cannot prove non-reachability; no timestamp/subject matching is used.</summary>
public sealed class CommitGraph
{
    private readonly Dictionary<string, string[]> nodes = new(StringComparer.Ordinal);
    private readonly bool partial;
    public CommitGraph(CommitGraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Commits.Count > 20000)
            throw new ArgumentException("Commit budget exceeded.");
        partial = snapshot.Truncated || snapshot.Shallow || snapshot.MissingTips;
        foreach (var node in snapshot.Commits)
        {
            if (!IsSha(node.Sha) || node.Parents.Count > 128 || node.Parents.Any(x => !IsSha(x) || x.Length != node.Sha.Length) ||
                !nodes.TryAdd(node.Sha, node.Parents.ToArray()))
                throw new ArgumentException("Invalid graph.");
        }
        // Iterative topological validation also rejects forged cycles without recursion.
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var indegree = nodes.Keys.ToDictionary(x => x, _ => 0, StringComparer.Ordinal);
        foreach (var (child, parents) in nodes)
            foreach (var parent in parents)
                if (nodes.ContainsKey(parent))
                {
                    if (!children.TryGetValue(parent, out var list))
                        children[parent] = list = [];
                    list.Add(child);
                    indegree[child]++;
                }
        var ready = new Queue<string>(indegree.Where(x => x.Value == 0).Select(x => x.Key));
        int visited = 0;
        while (ready.TryDequeue(out var sha))
        {
            visited++;
            if (children.TryGetValue(sha, out var list))
                foreach (var child in list)
                    if (--indegree[child] == 0)
                        ready.Enqueue(child);
        }
        if (visited != nodes.Count)
            throw new ArgumentException("Cyclic commit graph.");
    }
    public Ancestry IsAncestor(string ancestor, string descendant)
    {
        if (!IsSha(ancestor) || !IsSha(descendant))
            throw new ArgumentException("Invalid object ID.");
        if (!nodes.ContainsKey(descendant))
            return Ancestry.Unknown;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(descendant);
        bool missing = partial;
        while (pending.TryPop(out var sha))
        {
            if (!visited.Add(sha))
                continue;
            if (sha == ancestor)
                return Ancestry.Reachable;
            if (nodes.TryGetValue(sha, out var parents))
                foreach (var p in parents)
                    pending.Push(p);
            else
                missing = true;
        }
        return missing ? Ancestry.Unknown : Ancestry.NotReachable;
    }
    private static bool IsSha(string? value) => value is not null && value.Length is 40 or 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
