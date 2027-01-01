using System.Text.Json;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.FileSystem;
using AgentRunAtlas.Graph;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Planning;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Host.Monitoring;

public sealed partial class ProjectRuntime
{
    private const int MaxListedSessions = 200, MaxBranches = 200, MaxExportActivity = 20_000;

    private sealed record View(SessionProjectionState[] Sessions, long Sequence, IReadOnlyList<ObservedFile>? Files, (string Path, FileChangeKind Kind, DateTimeOffset At)[] Changes,
        PlanView? Plan, DateTimeOffset? ScannedAt, WatchRefresh? Refresh);
    private View Capture()
    {
        lock (gate)
            return new([.. sessions.Values], sequence, currentFiles, [.. changes], plan, filesScannedAt, lastRefresh);
    }
    private string? PathName(AtlasId id)
    {
        lock (gate)
            return pathNames.GetValueOrDefault(id);
    }

    public ProjectSummaryDto Summary()
    {
        var view = Capture();
        return Summary(view, Sessions(view));
    }
    private SessionDto[] Sessions(View view)
    {
        var now = options.Clock.GetUtcNow();
        return [.. view.Sessions.Select(s => DashboardMapper.Session(s, now, options.StaleAfter, PathName)).OrderByDescending(s => s.LastActivityAt).ThenBy(s => s.Id, StringComparer.Ordinal)];
    }
    private ProjectSummaryDto Summary(View view, SessionDto[] all)
    {
        var sources = Enum.GetValues<ProviderLog>().Select(log => watchers.FirstOrDefault(w => w.Health.Log == log)?.Health is { } health
            ? new SourceHealthDto(DashboardMapper.Name(log), DashboardMapper.Name(health.State), health.Sessions, health.CheckedAt, health.Detail)
            : new SourceHealthDto(DashboardMapper.Name(log), "notApproved", 0, null)).ToList();
        sources.Add(new("files", view.Refresh is null ? "pending" : view.Refresh.Complete ? "watching" : "incomplete", 0, view.ScannedAt,
            view.Refresh is { Complete: false } ? "The project tree could not be scanned completely. The last complete scan is shown." :
            view.Refresh?.Coverage == WatchCoverage.PollingOnly ? "Large tree: changes are found by interval scan." : null));
        string? error;
        lock (gate)
            error = runtimeError;
        if (error is not null)
            sources.Add(new("runtime", "error", 0, options.Clock.GetUtcNow(), $"An internal step failed ({error}) and is retried."));
        return new(Id, Registration.Name, null, view.Sequence, DashboardMapper.Counts(all), all.Max(s => s.LastActivityAt), sources, GitSummary(), PlanSummary(view.Plan));
    }

    public ProjectSnapshotDto Snapshot()
    {
        var view = Capture();
        var all = Sessions(view);
        return new(Summary(view, all), view.Sequence, [.. all.Take(MaxListedSessions)], Math.Max(0, all.Length - MaxListedSessions));
    }

    private SessionKey? Find(string session)
    {
        lock (gate)
            return Guid.TryParseExact(session, "D", out var id) ? sessions.Keys.FirstOrDefault(s => s.SessionId.Value == id) : null;
    }

    public SessionDetailDto? Session(string session)
    {
        if (Find(session) is not { } key)
            return null;
        SessionProjectionState? state;
        lock (gate)
            state = sessions.GetValueOrDefault(key);
        return state is null ? null : DashboardMapper.Detail(state, options.Clock.GetUtcNow(), options.StaleAfter, PathName);
    }

    public ActivityPageDto? Activity(long after, int limit, string? session)
    {
        SessionKey? key = null;
        if (session is not null && (key = Find(session)) is null)
            return null;
        return DashboardMapper.Activity(store.ReadActivity(after, limit, key), after, PathName);
    }

    /// <summary>Writes that providers reported. A failed call is not a write.</summary>
    private IEnumerable<(string Path, DateTimeOffset At, string Session)> ReportedWrites(View view) => view.Sessions.SelectMany(s => s.Work
        .Where(w => w.Paths is { Count: > 0 } && w.ReportedStatus != ObservedWorkStatus.Failed)
        .SelectMany(w => w.Paths!.Select(PathName).OfType<string>().Select(p => (p, w.SourceAt ?? w.ObservedAt, s.Session.SessionId.ToString()))));

    private static ComponentMapper Mapper(PlanView? plan) => new((plan?.LastValid?.Components ?? []).Select(c => new AreaDeclaration(c.Id, c.Title, c.Files)));

    public ComponentMapDto Map()
    {
        var view = Capture();
        var mapper = Mapper(view.Plan);
        var touches = ReportedWrites(view).Select(w => new FileTouch(w.Path, w.At, TouchEvidence.Reported, w.Session))
            .Concat(view.Changes.Select(c => new FileTouch(c.Path, c.At, TouchEvidence.Observed))).ToArray();
        var map = mapper.Compose([.. (view.Files ?? []).Select(f => f.RelativePath)], touches, options.HandoffWindow);
        var declared = (view.Plan?.LastValid?.Components ?? []).ToDictionary(c => c.Id, StringComparer.Ordinal);
        return new(PlanSummary(view.Plan)!, [.. map.Areas.Select(area =>
        {
            var c = area.Provenance == AreaProvenance.Declared ? declared.GetValueOrDefault(area.Id) : null;
            return new ComponentDto(area.Id, area.Title, DashboardMapper.Name(area.Provenance), c is null ? null : DashboardMapper.Name(c.Status), c?.Tech, c?.By, c?.Kind, c?.Url,
                [.. (c?.Tasks ?? []).Select(t => new PlanTaskDto(t.Id, t.Title, DashboardMapper.Name(t.Status), t.Tech, t.By, DashboardMapper.Name(t.Origin)))],
                c?.Needs ?? [], c?.Links ?? [], area.Files, area.ReportedTouches, area.ObservedTouches, area.LastTouchAt,
                [.. area.Trail.Select(t => new TrailDto(t.At, DashboardMapper.Name(t.Evidence), t.Actor, t.Touches))]);
        })], [.. map.Handoffs.Select(h => new HandoffDto(h.AreaId, h.FromActor, h.ToActor, h.LastFrom, h.FirstTo, h.SharedFiles))],
            view.Plan?.LastValid?.Decisions ?? [], map.UnmappedFiles, map.OverlappingFiles, map.Truncated);
    }

    public FilePageDto? Files(string prefix, int offset, int limit)
    {
        prefix = prefix.Trim('/');
        if (prefix.Split('/').Any(s => s is "." or ".."))
            return null;
        var view = Capture();
        var mapper = Mapper(view.Plan);
        var under = prefix.Length == 0 ? "" : prefix + "/";
        var observed = view.Changes.GroupBy(c => c.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var reported = ReportedWrites(view).GroupBy(w => w.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var entries = new Dictionary<(bool Directory, string Name), (int Files, long Size, DateTimeOffset? Last, int Observed, int Reported, string Path)>();
        foreach (var file in view.Files ?? [])
        {
            if (!file.RelativePath.StartsWith(under, StringComparison.Ordinal))
                continue;
            var rest = file.RelativePath[under.Length..];
            var slash = rest.IndexOf('/');
            var key = (slash >= 0, slash >= 0 ? rest[..slash] : rest);
            var old = entries.GetValueOrDefault(key);
            entries[key] = (old.Files + 1, old.Size + file.Length, old.Last > file.LastWriteAt ? old.Last : file.LastWriteAt,
                old.Observed + observed.GetValueOrDefault(file.RelativePath), old.Reported + reported.GetValueOrDefault(file.RelativePath), under + key.Item2);
        }
        if (prefix.Length != 0 && entries.Count == 0)
            return null;
        var page = entries.OrderByDescending(e => e.Key.Directory).ThenBy(e => e.Key.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Key.Name, StringComparer.Ordinal)
            .Skip(offset).Take(limit).Select(e => new FileEntryDto(e.Key.Name, e.Value.Path, e.Key.Directory, e.Value.Files, e.Value.Size, e.Value.Last,
                e.Value.Observed, e.Value.Reported, e.Key.Directory ? null : mapper.OwnerOf(e.Value.Path))).ToArray();
        return new(prefix, page, entries.Count, offset + page.Length < entries.Count ? offset + page.Length : null, view.Refresh?.Complete == true, view.ScannedAt);
    }

    public FileChangesDto Changes(int limit)
    {
        var view = Capture();
        var mapper = Mapper(view.Plan);
        var items = view.Changes.Select(c => new FileChangeDto(c.Path, DashboardMapper.Name(c.Kind), c.At, "observed", null, mapper.OwnerOf(c.Path)))
            .Concat(ReportedWrites(view).Select(w => new FileChangeDto(w.Path, "write", w.At, "reported", w.Session, mapper.OwnerOf(w.Path))))
            .OrderByDescending(c => c.At).ToArray();
        return new([.. items.Take(limit)], items.Length > limit, view.Refresh is null ? "pending" : DashboardMapper.Name(view.Refresh.Coverage));
    }

    private GitSummaryDto GitSummary()
    {
        lock (gate)
            return new(gitState, gitView?.Branch, gitView?.Head, gitView?.ChangedEntries ?? 0, gitView?.Branches.Count ?? 0, gitView?.Worktrees.Count ?? 0, gitCheckedAt);
    }

    public GitDetailDto Git()
    {
        Git.GitObservation? view;
        lock (gate)
            view = gitView;
        if (view is null)
            return new(GitSummary(), [], [], false);
        var graph = new CommitGraph(view.History);
        GitBranchDto Branch(Git.GitBranch branch, bool remote) => new(branch.Name, branch.Commit, remote,
            DashboardMapper.Name(view.Head is null ? Ancestry.Unknown : graph.IsAncestor(branch.Commit, view.Head)));
        return new(GitSummary(), [.. view.Branches.Select(b => Branch(b, false)).Concat(view.RemoteBranches.Select(b => Branch(b, true))).Take(MaxBranches)],
            [.. view.Worktrees.Select(w => new GitWorktreeDto(w.PathId, w.IsCurrent, w.Branch, w.Commit, w.IsDetached, w.IsLocked, w.IsPrunable))],
            view.History.Truncated || view.History.Shallow || view.History.MissingTips);
    }

    private static PlanSummaryDto PlanSummary(PlanView? plan)
    {
        var tasks = plan?.LastValid?.Components.SelectMany(c => c.Tasks).ToArray() ?? [];
        return new(plan is null ? "pending" : DashboardMapper.Name(plan.Availability), plan?.LastValid?.Title, plan?.LastValid?.Components.Count ?? 0, tasks.Length,
            tasks.Count(t => t.Status == PlanStatus.Done), plan?.Stale ?? false, plan?.Error?.Code, plan?.Error?.Line);
    }

    /// <summary>Metadata export. File names, plan text and the project path are left out, and every
    /// identity is the keyed one that Atlas stores.</summary>
    public SessionExport? Export(string? session)
    {
        SessionKey? key = null;
        if (session is not null && (key = Find(session)) is null)
            return null;
        var now = options.Clock.GetUtcNow();
        var view = Capture();
        var chosen = view.Sessions.Where(s => key is null || s.Session == key).ToArray();
        var activity = new List<ActivityDto>();
        long after = 0;
        bool truncated = false;
        while (true)
        {
            var page = store.ReadActivity(after, 1024, key);
            activity.AddRange(DashboardMapper.Activity(page, after, _ => null).Items);
            if (page.Entries.Count < 1024)
                break;
            after = page.Next;
            if (activity.Count >= MaxExportActivity)
            {
                truncated = true;
                break;
            }
        }
        var content = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "atlas.session-export",
            version = 1,
            exportedAt = now,
            projectId = Id,
            evidence = "reported",
            activityTruncated = truncated,
            sessions = chosen.Select(s => DashboardMapper.Detail(s, now, options.StaleAfter, _ => null)),
            activity
        }, JsonSerializerOptions.Web);
        return new($"atlas-{(session ?? Id)[..8]}-{now:yyyyMMdd-HHmmss}.json", content);
    }

    public bool Delete(string session) => Find(session) is { } key && ForgetAsync(key, retire: true).GetAwaiter().GetResult();
}
