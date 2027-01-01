using System.Text.Json;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Host.Monitoring;

/// <summary>Builds the metadata export of the local host and of the hub.</summary>
public static class SessionExporter
{
    private const int MaxActivity = 20_000;

    public static SessionExport Create(SessionMonitorStore store, string project, IReadOnlyList<SessionProjectionState> sessions, SessionKey? only, DateTimeOffset now, TimeSpan staleAfter)
    {
        var activity = new List<ActivityDto>();
        long after = 0;
        bool truncated = false;
        while (true)
        {
            var page = store.ReadActivity(after, 1024, only);
            activity.AddRange(DashboardMapper.Activity(page, after, _ => null).Items);
            if (page.Entries.Count < 1024)
                break;
            after = page.Next;
            if (activity.Count >= MaxActivity)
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
            projectId = project,
            evidence = "reported",
            activityTruncated = truncated,
            sessions = sessions.Select(s => DashboardMapper.Detail(s, now, staleAfter, _ => null)),
            activity
        }, JsonSerializerOptions.Web);
        return new($"atlas-{(only?.SessionId.ToString() ?? project)[..8]}-{now:yyyyMMdd-HHmmss}.json", content);
    }
}
