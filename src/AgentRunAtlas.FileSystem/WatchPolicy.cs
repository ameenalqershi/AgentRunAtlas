namespace AgentRunAtlas.FileSystem;

/// <summary>Owner-approved local project root; directory names excluded conservatively
/// on every OS. No source contents are opened by this component.</summary>
public sealed class WatchPolicy
{
    private readonly HashSet<string> excluded = new(StringComparer.OrdinalIgnoreCase)
        { ".git","node_modules","bin","obj","build","dist",".vs",".next",".cache" };
    public int DirectoryBudget { get; }
    public int EntryBudget { get; }
    public int MaxDepth { get; }
    /// <summary>Directories that may hold a native watcher. A larger tree is scanned by interval
    /// only, because every watcher uses a per-user operating system resource.</summary>
    public int WatcherBudget { get; }
    public WatchPolicy(int directoryBudget = 128, int entryBudget = 20000, int maxDepth = 32, IEnumerable<string>? additionalExcluded = null,
        int? watcherBudget = null)
    {
        if (directoryBudget is < 1 or > 4096 || entryBudget is < 1 or > 200000 || maxDepth is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(directoryBudget));
        (DirectoryBudget, EntryBudget, MaxDepth) = (directoryBudget, entryBudget, maxDepth);
        WatcherBudget = watcherBudget ?? directoryBudget;
        if (WatcherBudget < 0 || WatcherBudget > directoryBudget)
            throw new ArgumentOutOfRangeException(nameof(watcherBudget));
        foreach (var name in additionalExcluded ?? [])
        {
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\'))
                throw new ArgumentException("Exclusion must be one directory name.");
            excluded.Add(name);
        }
    }
    internal bool Excludes(string name) => excluded.Contains(name);
    // Exclusions define the observed namespace; changing them needs a new generation.
    internal string NamespaceIdentity => System.Text.Json.JsonSerializer.Serialize(excluded.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(x => x.ToUpperInvariant()));
}

public enum FileChangeKind { Created, Modified, Deleted }
public sealed record FileActivity(string RelativePath, FileChangeKind Kind);
public enum WatchCoverage { NativeHints, PollingOnly }
/// <summary>File metadata from the last complete scan. Names and times only, never contents.</summary>
public sealed record ObservedFile(string RelativePath, long Length, DateTimeOffset LastWriteAt);
public sealed record WatchRefresh(bool Complete, WatchCoverage Coverage, int WatchCount, bool OverflowRecovery,
    IReadOnlyList<FileActivity> Activities)
{
    public Guid BatchId { get; init; } = Guid.NewGuid();
    public bool ObservationGap { get; init; }
}
