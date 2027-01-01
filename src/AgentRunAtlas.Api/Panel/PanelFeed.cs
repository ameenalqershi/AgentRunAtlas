using AgentRunAtlas.Contracts;

namespace AgentRunAtlas.Api.Panel;

/// <param name="Tone">neutral, active, attention, error or muted.</param>
public sealed record PanelRow(string Key, string Label, string Value, string Tone);
public sealed record PanelSession(string Id, string Label, string Status, string Freshness, string Tone, string? Detail, DateTimeOffset? LastActivityAt);
/// <summary>Compact feed for a terminal panel. <paramref name="Sequence"/> never decreases for a
/// project, so a consumer drops a reply that is older than the one it shows.</summary>
public sealed record PanelDocument(int Schema, string ProjectId, string ProjectName, long Sequence, DateTimeOffset GeneratedAt, string Headline,
    string Tone, IReadOnlyList<PanelRow> Rows, IReadOnlyList<PanelSession> Sessions, int OmittedSessions);

public static class PanelFeed
{
    public const int Schema = 1, MaxSessions = 12;

    public static PanelDocument Create(ProjectSnapshotDto snapshot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var counts = snapshot.Project.Sessions;
        var tone = counts.NeedsAttention > 0 ? "attention" : counts.Active > 0 ? "active" : "neutral";
        var headline = counts.NeedsAttention > 0 ? Count(counts.NeedsAttention, "session needs you", "sessions need you") :
            counts.Active > 0 ? Count(counts.Active, "active session", "active sessions") : "No active session";
        var rows = new List<PanelRow> { new("sessions", "Sessions", $"{counts.Active} active, {counts.Idle} idle, {counts.Unknown} unknown", tone) };
        if (snapshot.Project.Git is { State: "ready" } git)
            rows.Add(new("branch", "Branch", git.Branch ?? "detached " + git.Head?[..Math.Min(8, git.Head.Length)], "neutral"));
        if (snapshot.Project.Plan is { State: "declared" } plan)
            rows.Add(new("plan", "Plan", $"{plan.TasksDone}/{plan.Tasks} done" + (plan.Stale ? ", stale" : ""), plan.Stale ? "attention" : "neutral"));
        foreach (var source in snapshot.Project.Sources.Where(s => s.State is not ("watching" or "notApproved" or "notFound")))
            rows.Add(new("source." + source.Source, source.Source, source.State, "error"));
        var ordered = snapshot.Sessions.OrderByDescending(s => s.NeedsAttention).ThenByDescending(s => s.Status == "active")
            .ThenByDescending(s => s.LastActivityAt).Take(MaxSessions).Select(s => new PanelSession(s.Id, s.Label, s.Status, s.Freshness,
                s.NeedsAttention ? "attention" : s.Status == "active" ? "active" : s.Status == "unknown" ? "muted" : "neutral",
                s.Current.FirstOrDefault(w => w.Kind == "tool")?.Tool, s.LastActivityAt)).ToArray();
        return new(Schema, snapshot.Project.Id, snapshot.Project.Name, snapshot.Sequence, now, headline, tone, rows, ordered,
            snapshot.Sessions.Count - ordered.Length + snapshot.OmittedSessions);
    }
    private static string Count(int value, string one, string many) => $"{value} {(value == 1 ? one : many)}";
}
