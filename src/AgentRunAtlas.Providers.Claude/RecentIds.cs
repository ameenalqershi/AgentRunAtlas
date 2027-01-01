using System.Collections;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Providers.Claude;

/// <summary>Bounded set that remembers the most recent identities in arrival order. A session can run
/// for weeks, so remembering every row would either stop monitoring or grow without limit. Each byte
/// of a log is read once, so a repeat comes only from the provider and follows its original closely.
/// A repeat from outside the window keeps its identity, and the monitor store discards it.</summary>
internal sealed class RecentIds(int capacity) : IEnumerable<AtlasId>
{
    private readonly HashSet<AtlasId> ids = [];
    private readonly Queue<AtlasId> order = new();

    public int Count => ids.Count;
    public bool Contains(AtlasId id) => ids.Contains(id);

    /// <param name="keep">Identities that are still in use and must not be forgotten.</param>
    public void Add(AtlasId id, Func<AtlasId, bool>? keep = null)
    {
        if (!ids.Add(id))
            return;
        order.Enqueue(id);
        for (int attempts = order.Count; ids.Count > capacity && attempts > 0; attempts--)
        {
            var oldest = order.Dequeue();
            if (keep?.Invoke(oldest) == true)
                order.Enqueue(oldest);
            else
                ids.Remove(oldest);
        }
    }
    public void Clear()
    {
        ids.Clear();
        order.Clear();
    }
    public IEnumerator<AtlasId> GetEnumerator() => order.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
