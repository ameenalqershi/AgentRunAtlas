namespace AgentRunAtlas.Intelligence.Conflicts;

/// <summary>One write that a provider reported for a session. <paramref name="Parent"/> is the session
/// that started it, when known.</summary>
public sealed record SessionWrite(string Session, string? Parent, string Path, DateTimeOffset At);
/// <param name="Files">Files that differ from the common base with <paramref name="Against"/>.</param>
public sealed record BranchFiles(string Branch, string Against, IReadOnlyList<string> Files);
public enum ConflictKind { UnmergedFile, ConcurrentWrites, DuplicatedWork, BranchOverlap }
/// <summary>Confirmed means that Git reported the state. Everything else is inferred from overlap.</summary>
public enum ConflictCertainty { Confirmed, Inferred }
public enum ConflictConfidence { Low, Medium, High }
/// <param name="Reasons">Stable codes of the facts that support or weaken the candidate.</param>
public sealed record ConflictCandidate(ConflictKind Kind, ConflictCertainty Certainty, ConflictConfidence Confidence, IReadOnlyList<string> Files, int FileCount,
    IReadOnlyList<string> Sessions, IReadOnlyList<string> Branches, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<string> Reasons);
/// <param name="MissingEvidence">What the detector could not see.</param>
public sealed record ConflictReport(IReadOnlyList<ConflictCandidate> Candidates, IReadOnlyList<string> MissingEvidence, bool Truncated);

/// <summary>Finds work that may collide. Overlap is a reason to look; only Git's own unmerged state is
/// reported as a confirmed conflict.</summary>
public static class ConflictDetector
{
    public const int MaxCandidates = 100, MaxListedFiles = 20, MinDuplicatedFiles = 3;
    public const double DuplicateSimilarity = 0.6;

    public static ConflictReport Detect(IReadOnlyCollection<SessionWrite> writes, IReadOnlyCollection<BranchFiles> branches, IReadOnlyCollection<string> unmerged, TimeSpan window, IReadOnlyList<string> missingEvidence)
    {
        if (window <= TimeSpan.Zero || window > TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(window));
        var found = new List<ConflictCandidate>();
        if (unmerged.Count != 0)
            found.Add(new(ConflictKind.UnmergedFile, ConflictCertainty.Confirmed, ConflictConfidence.High, Listed(unmerged), unmerged.Count, [], [], null, null, ["gitReportsUnmerged"]));

        var sessions = writes.GroupBy(w => w.Session, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Id: g.Key, Parent: g.Select(w => w.Parent).FirstOrDefault(p => p is not null), Files: g.GroupBy(w => w.Path, StringComparer.Ordinal).ToDictionary(f => f.Key, f => f.Select(w => w.At).Order().ToArray(), StringComparer.Ordinal))).ToArray();
        for (int i = 0; i < sessions.Length; i++)
            for (int j = i + 1; j < sessions.Length; j++)
            {
                var (a, b) = (sessions[i], sessions[j]);
                // Writes of one file count together only when they are close in time.
                var shared = a.Files.Keys.Where(b.Files.ContainsKey).Where(f => Near(a.Files[f], b.Files[f], window)).Order(StringComparer.Ordinal).ToArray();
                if (shared.Length == 0)
                    continue;
                bool alternating = shared.Any(f => Alternate(a.Files[f], b.Files[f]));
                bool related = a.Parent == b.Id || b.Parent == a.Id || a.Parent is not null && a.Parent == b.Parent;
                var reasons = new List<string> { "sameFileReportedByTwoSessions" };
                if (alternating)
                    reasons.Add("writesAlternate");
                if (related)
                    reasons.Add("sessionsAreRelated");
                var confidence = alternating ? related ? ConflictConfidence.Medium : ConflictConfidence.High : related ? ConflictConfidence.Low : ConflictConfidence.Medium;
                var times = shared.SelectMany(f => a.Files[f].Concat(b.Files[f])).ToArray();
                double similarity = (double)shared.Length / a.Files.Keys.Union(b.Files.Keys, StringComparer.Ordinal).Count();
                bool duplicated = shared.Length >= MinDuplicatedFiles && similarity >= DuplicateSimilarity && !related;
                if (duplicated)
                    reasons.Add("mostFilesAreTheSame");
                found.Add(new(duplicated ? ConflictKind.DuplicatedWork : ConflictKind.ConcurrentWrites, ConflictCertainty.Inferred, confidence, Listed(shared), shared.Length,
                    [a.Id, b.Id], [], times.Min(), times.Max(), reasons));
            }

        foreach (var group in branches.GroupBy(b => b.Against, StringComparer.Ordinal))
        {
            var all = group.OrderBy(b => b.Branch, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < all.Length; i++)
                for (int j = i + 1; j < all.Length; j++)
                {
                    var shared = all[i].Files.Intersect(all[j].Files, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                    if (shared.Length != 0)
                        found.Add(new(ConflictKind.BranchOverlap, ConflictCertainty.Inferred, ConflictConfidence.Medium, Listed(shared), shared.Length, [], [all[i].Branch, all[j].Branch], null, null, ["sameFileChangedOnTwoBranches"]));
                }
        }
        var ordered = found.OrderBy(c => c.Certainty).ThenByDescending(c => c.Confidence).ThenByDescending(c => c.To).ThenByDescending(c => c.FileCount).ToArray();
        return new([.. ordered.Take(MaxCandidates)], missingEvidence, ordered.Length > MaxCandidates);
    }

    private static string[] Listed(IEnumerable<string> files) => [.. files.Order(StringComparer.Ordinal).Take(MaxListedFiles)];
    private static bool Near(DateTimeOffset[] a, DateTimeOffset[] b, TimeSpan window)
    {
        for (int i = 0, j = 0; i < a.Length && j < b.Length;)
        {
            if ((a[i] - b[j]).Duration() <= window)
                return true;
            if (a[i] < b[j])
                i++;
            else
                j++;
        }
        return false;
    }
    /// <summary>One session wrote between two writes of the other.</summary>
    private static bool Alternate(DateTimeOffset[] a, DateTimeOffset[] b) => b.Any(t => a[0] < t && t < a[^1]) || a.Any(t => b[0] < t && t < b[^1]);
}
