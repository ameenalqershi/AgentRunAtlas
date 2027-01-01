using AgentRunAtlas.Git;
using AgentRunAtlas.Graph;

namespace AgentRunAtlas.Intelligence.Changes;

public enum SymbolChangeKind { Added, Removed, Modified, Moved }
/// <summary>Location that anyone can check again: the commit, the blob and the lines in it.</summary>
public sealed record SourceSpan(string Commit, string Path, string Blob, int StartLine, int EndLine);
/// <param name="Before">Null for an added symbol.</param>
/// <param name="After">Null for a removed symbol.</param>
public sealed record SymbolChange(SymbolChangeKind Kind, string Symbol, string Name, string SymbolKind, bool Partial, SourceSpan? Before, SourceSpan? After);
/// <param name="Analysis">symbols, notSupported, tooLarge or unreadable.</param>
public sealed record FileChangeAnalysis(GitChangeKind Kind, string Path, string? OldPath, string? ComponentId, string Analysis, IReadOnlyList<SymbolChange> Symbols);
/// <summary>A file that mentions the name of a changed symbol. Names are not resolved, so this is a
/// place to look at and not proof of a dependency.</summary>
public sealed record ImpactCandidate(string Path, string? ComponentId, IReadOnlyList<string> Names, bool AmbiguousNames);
/// <param name="ImpactComplete">False when a budget stopped the search for uses.</param>
public sealed record ChangeAnalysisResult(string Base, string Head, IReadOnlyList<FileChangeAnalysis> Files, IReadOnlyList<ImpactCandidate> Impact, bool FilesTruncated, bool ImpactComplete);

/// <summary>Maps a Git comparison to C# declarations, components and files that may be affected.</summary>
public sealed class ChangeAnalyzer(ReadOnlyGit git)
{
    private const int MaxFileBytes = 512 * 1024, MaxAnalyzed = 400, MaxSearched = 3000, MaxImpact = 200, ReadBatch = 200, MinName = 4;

    public async Task<ChangeAnalysisResult> AnalyzeAsync(string root, string @base, string head, ComponentMapper components, CancellationToken cancellationToken = default)
    {
        var comparison = await git.CompareAsync(root, @base, head, cancellationToken);
        var sources = comparison.Files.Where(f => IsCSharp(f.Path)).Take(MaxAnalyzed).ToArray();
        var texts = await ReadAsync(root, [.. sources.SelectMany(f => new[] { f.OldBlob, f.NewBlob }).OfType<string>()], cancellationToken);
        var analyzed = sources.ToDictionary(f => f.Path, f => Analyze(f, comparison, texts, cancellationToken), StringComparer.Ordinal);
        var moved = Moves(analyzed.Values.SelectMany(a => a.Symbols));
        var files = comparison.Files.Select(f =>
        {
            var (state, symbols) = analyzed.TryGetValue(f.Path, out var found) ? found : (IsCSharp(f.Path) ? "tooLarge" : "notSupported", []);
            return new FileChangeAnalysis(f.Kind, f.Path, f.OldPath, components.OwnerOf(f.Path), state,
                [.. symbols.Where(s => !moved.Removed.Contains(s)).Select(s => moved.Added.GetValueOrDefault(s, s)).OrderBy(s => (s.After ?? s.Before)!.StartLine)]);
        }).ToArray();
        var (impact, complete) = await ImpactAsync(root, head, files, components, cancellationToken);
        return new(@base, head, files, impact, comparison.Truncated || comparison.Files.Count(f => IsCSharp(f.Path)) > MaxAnalyzed, complete);
    }

    private static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    private async Task<Dictionary<string, string>> ReadAsync(string root, IReadOnlyCollection<string> blobs, CancellationToken cancellationToken)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var batch in blobs.Distinct(StringComparer.Ordinal).Chunk(ReadBatch))
            foreach (var (blob, text) in await git.ReadTextAsync(root, batch, MaxFileBytes, cancellationToken))
                texts[blob] = text;
        return texts;
    }

    private static (string State, IReadOnlyList<SymbolChange> Symbols) Analyze(GitFileChange file, GitComparison comparison, Dictionary<string, string> texts, CancellationToken cancellationToken)
    {
        if (file.OldBlob is { } o && !texts.ContainsKey(o) || file.NewBlob is { } n && !texts.ContainsKey(n))
            return ("unreadable", []);
        var before = Read(file.OldBlob);
        var after = Read(file.NewBlob);
        SourceSpan Before(DeclaredSymbol s) => new(comparison.Base, file.OldPath ?? file.Path, file.OldBlob!, s.StartLine, s.EndLine);
        SourceSpan After(DeclaredSymbol s) => new(comparison.Head, file.Path, file.NewBlob!, s.StartLine, s.EndLine);
        var changes = new List<SymbolChange>();
        foreach (var (id, old) in before)
            if (!after.TryGetValue(id, out var current))
                changes.Add(new(SymbolChangeKind.Removed, old.Id, old.Name, old.Kind, old.Part, Before(old), null));
            else if (current.Digest != old.Digest)
                changes.Add(new(SymbolChangeKind.Modified, current.Id, current.Name, current.Kind, current.Part, Before(old), After(current)));
        changes.AddRange(after.Where(a => !before.ContainsKey(a.Key)).Select(a => new SymbolChange(SymbolChangeKind.Added, a.Value.Id, a.Value.Name, a.Value.Kind, a.Value.Part, null, After(a.Value))));
        return ("symbols", changes);

        // Two parts of one partial type, or code under different conditions, can repeat an identity.
        Dictionary<(string, int), DeclaredSymbol> Read(string? blob) => blob is null ? [] : CSharpSymbols.Read(texts[blob], cancellationToken)
            .GroupBy(s => s.Id, StringComparer.Ordinal).SelectMany(g => g.OrderBy(s => s.StartLine).Select((s, i) => (Key: (g.Key, i), s))).ToDictionary(s => s.Key, s => s.s);
    }

    /// <summary>A symbol that left one file and appeared once in another file is a move.</summary>
    private static (HashSet<SymbolChange> Removed, Dictionary<SymbolChange, SymbolChange> Added) Moves(IEnumerable<SymbolChange> changes)
    {
        var (removed, added) = (new HashSet<SymbolChange>(), new Dictionary<SymbolChange, SymbolChange>());
        foreach (var group in changes.Where(c => c.Kind is SymbolChangeKind.Added or SymbolChangeKind.Removed).GroupBy(c => (c.Symbol, c.SymbolKind)))
            if (group.Count(c => c.Kind == SymbolChangeKind.Added) == 1 && group.Count(c => c.Kind == SymbolChangeKind.Removed) == 1)
            {
                var (from, to) = (group.Single(c => c.Kind == SymbolChangeKind.Removed), group.Single(c => c.Kind == SymbolChangeKind.Added));
                removed.Add(from);
                added[to] = to with { Kind = SymbolChangeKind.Moved, Before = from.Before };
            }
        return (removed, added);
    }

    private async Task<(IReadOnlyList<ImpactCandidate>, bool)> ImpactAsync(string root, string head, IReadOnlyList<FileChangeAnalysis> files, ComponentMapper components, CancellationToken cancellationToken)
    {
        // An added symbol has no earlier user. A very short name matches too much to be useful.
        var names = files.SelectMany(f => f.Symbols).Where(s => s.Kind != SymbolChangeKind.Added && s.Name.Length >= MinName && s.SymbolKind is not ("constructor" or "finalizer"))
            .Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0)
            return ([], true);
        var changed = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var tree = (await git.ListFilesAsync(root, head, cancellationToken)).Where(f => IsCSharp(f.Path)).ToArray();
        var searched = tree.Where(f => f.Size <= MaxFileBytes).Take(MaxSearched).ToArray();
        var declaredIn = new Dictionary<string, int>(StringComparer.Ordinal);
        var found = new List<(string Path, string[] Names)>();
        bool complete = searched.Length == tree.Length;
        foreach (var batch in searched.Chunk(ReadBatch))
        {
            var texts = await git.ReadTextAsync(root, [.. batch.Select(f => f.Blob)], MaxFileBytes, cancellationToken);
            foreach (var file in batch)
            {
                if (!texts.TryGetValue(file.Blob, out var text))
                {
                    complete = false;
                    continue;
                }
                var used = CSharpSymbols.Identifiers(text, cancellationToken).Where(names.Contains).ToArray();
                if (used.Length == 0)
                    continue;
                foreach (var name in CSharpSymbols.Read(text, cancellationToken).Select(s => s.Name).Where(names.Contains).Distinct(StringComparer.Ordinal))
                    declaredIn[name] = declaredIn.GetValueOrDefault(name) + 1;
                if (!changed.Contains(file.Path))
                    found.Add((file.Path, used));
            }
        }
        var impact = found.Select(f => new ImpactCandidate(f.Path, components.OwnerOf(f.Path), [.. f.Names.Order(StringComparer.Ordinal).Take(20)], f.Names.All(n => declaredIn.GetValueOrDefault(n) > 1)))
            .OrderBy(i => i.AmbiguousNames).ThenByDescending(i => i.Names.Count).ThenBy(i => i.Path, StringComparer.Ordinal).ToArray();
        return ([.. impact.Take(MaxImpact)], complete && impact.Length <= MaxImpact);
    }
}
