namespace AgentRunAtlas.Graph;

public enum AreaProvenance { Declared, Inferred }
public enum TouchEvidence { Reported, Observed }
/// <param name="Patterns">Empty when the plan declares no files for the component.</param>
public sealed record AreaDeclaration(string Id, string Title, IReadOnlyList<string> Patterns);
/// <summary>One change to a file. <paramref name="Actor"/> is set only when a provider reported the
/// write; a filesystem observation alone never names an agent.</summary>
public sealed record FileTouch(string Path, DateTimeOffset At, TouchEvidence Evidence, string? Actor = null);
public sealed record TrailEntry(DateTimeOffset At, TouchEvidence Evidence, string? Actor, int Touches);
/// <summary>Two sessions reported writes to one area close together. This is a prompt to look, not
/// evidence that work was handed over.</summary>
public sealed record HandoffCandidate(string AreaId, string FromActor, string ToActor, DateTimeOffset LastFrom, DateTimeOffset FirstTo, int SharedFiles);
public sealed record MappedArea(string Id, string Title, AreaProvenance Provenance, int Files, int ReportedTouches, int ObservedTouches,
    DateTimeOffset? LastTouchAt, IReadOnlyList<TrailEntry> Trail);
public sealed record ComponentMap(IReadOnlyList<MappedArea> Areas, IReadOnlyList<HandoffCandidate> Handoffs, int UnmappedFiles,
    int OverlappingFiles, bool Truncated);

/// <summary>Assigns files and activity to declared components, or to top-level directories when no
/// plan declares them. The most specific pattern owns a file; an equal claim goes to the earlier
/// component and counts as an overlap.</summary>
public sealed class ComponentMapper
{
    public const int MaxAreas = 512, MaxFiles = 200_000, MaxTouches = 50_000, MaxTrail = 50;
    private readonly (AreaDeclaration Area, GlobPattern[] Patterns)[] declared;
    private readonly Dictionary<string, (string? Owner, bool Overlap)> owners = new(StringComparer.Ordinal);

    public ComponentMapper(IEnumerable<AreaDeclaration> declarations)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        declared = declarations.Take(MaxAreas + 1).Select(a => (a, a.Patterns.Select(p => new GlobPattern(p)).ToArray())).ToArray();
        if (declared.Length > MaxAreas || declared.Select(d => d.Area.Id).Distinct(StringComparer.Ordinal).Count() != declared.Length)
            throw new ArgumentException("Bounded areas with unique identifiers required.");
    }

    public bool HasDeclaredFiles => declared.Any(d => d.Patterns.Length != 0);

    /// <summary>Owner of a path, or null when nothing claims it.</summary>
    public string? OwnerOf(string path) => Resolve(path).Owner;

    public ComponentMap Compose(IReadOnlyCollection<string> files, IReadOnlyCollection<FileTouch> touches, TimeSpan handoffWindow)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(touches);
        if (handoffWindow <= TimeSpan.Zero || handoffWindow > TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(handoffWindow));
        bool truncated = files.Count > MaxFiles || touches.Count > MaxTouches;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int unmapped = 0, overlapping = 0;
        foreach (var file in files.Take(MaxFiles))
        {
            var (owner, overlap) = Resolve(file);
            if (owner is null)
                unmapped++;
            else
                counts[owner] = counts.GetValueOrDefault(owner) + 1;
            if (overlap)
                overlapping++;
        }
        var byArea = touches.OrderByDescending(t => t.At).Take(MaxTouches).Select(t => (Owner: OwnerOf(t.Path), Touch: t))
            .Where(t => t.Owner is not null).GroupBy(t => t.Owner!, t => t.Touch, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var areas = new List<MappedArea>();
        foreach (var (area, _) in declared)
            areas.Add(Create(area.Id, area.Title, AreaProvenance.Declared));
        if (!HasDeclaredFiles)
        {
            var inferred = counts.Keys.Concat(byArea.Keys).Where(IsInferred).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            truncated |= inferred.Length > MaxAreas;
            areas.AddRange(inferred.Take(MaxAreas).Select(id => Create(id, id["area:".Length..], AreaProvenance.Inferred)));
        }
        return new(areas, byArea.SelectMany(a => Handoffs(a.Key, a.Value, handoffWindow)).OrderByDescending(h => h.FirstTo).Take(100).ToArray(),
            unmapped, overlapping, truncated);

        MappedArea Create(string id, string title, AreaProvenance provenance)
        {
            var own = byArea.GetValueOrDefault(id) ?? [];
            var trail = own.GroupBy(t => (t.Evidence, t.Actor)).Select(g => new TrailEntry(g.Max(t => t.At), g.Key.Evidence, g.Key.Actor, g.Count()))
                .OrderByDescending(t => t.At).Take(MaxTrail).ToArray();
            return new(id, title, provenance, counts.GetValueOrDefault(id), own.Count(t => t.Evidence == TouchEvidence.Reported),
                own.Count(t => t.Evidence == TouchEvidence.Observed), own.Length == 0 ? null : own.Max(t => t.At), trail);
        }
    }

    private static IEnumerable<HandoffCandidate> Handoffs(string area, FileTouch[] touches, TimeSpan window)
    {
        var actors = touches.Where(t => t is { Evidence: TouchEvidence.Reported, Actor: not null }).GroupBy(t => t.Actor!, StringComparer.Ordinal)
            .Select(g => (Actor: g.Key, First: g.Min(t => t.At), Last: g.Max(t => t.At), Files: g.Select(t => t.Path).ToHashSet(StringComparer.Ordinal)))
            .OrderBy(a => a.First).ToArray();
        for (int i = 1; i < actors.Length; i++)
        {
            var (from, to) = (actors[i - 1], actors[i]);
            // Interleaved work is concurrency, which conflict detection reports instead.
            if (to.First >= from.Last && to.First - from.Last <= window)
                yield return new(area, from.Actor, to.Actor, from.Last, to.First, from.Files.Count(to.Files.Contains));
        }
    }

    private static bool IsInferred(string id) => id.StartsWith("area:", StringComparison.Ordinal);
    private (string? Owner, bool Overlap) Resolve(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (owners.TryGetValue(path, out var known))
            return known;
        string? owner = null;
        int best = -1, claims = 0;
        foreach (var (area, patterns) in declared)
        {
            int specificity = -1;
            foreach (var pattern in patterns)
                if (pattern.Specificity > specificity && pattern.IsMatch(path))
                    specificity = pattern.Specificity;
            if (specificity < 0)
                continue;
            claims++;
            if (specificity > best)
                (owner, best) = (area.Id, specificity);
        }
        if (!HasDeclaredFiles)
            owner = "area:" + (path.IndexOf('/') is > 0 and var slash ? path[..slash] : "(root)");
        return owners[path] = (owner, claims > 1);
    }
}
