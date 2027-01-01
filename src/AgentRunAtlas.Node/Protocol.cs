using System.Text;
using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Monitoring;

namespace AgentRunAtlas.Node;

/// <summary>Version 1 of the node to hub protocol. Requests go only from the node to the hub, and no
/// response contains a command: a hub cannot make a node do anything.</summary>
public static class NodeProtocol
{
    public const int Version = 1, MaxBatch = 256, MaxBody = 1024 * 1024, MaxProjects = 64;
    public const string Enroll = "/node/v1/enroll", Heartbeat = "/node/v1/heartbeat", Rotate = "/node/v1/rotate";
    public static string Events(string project) => $"/node/v1/projects/{project}/events";
    public static readonly string[] Capabilities = ["sessions.read"];
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };
}

public sealed record EnrollRequest(int Protocol, string Code, string Name, string DeviceId, string PublicKey, string Version, IReadOnlyList<string> Capabilities);
public sealed record EnrollResponse(string NodeId, int Protocol, IReadOnlyList<string> Capabilities);
/// <param name="Floor">Activity up to this sequence is no longer stored on the node.</param>
public sealed record NodeProjectReport(ProjectSummaryDto Summary, long Floor, long High);
/// <param name="Instance">Random value of one running host. Two alternating values show that two computers
/// use the same identity.</param>
public sealed record HeartbeatRequest(int Protocol, string Version, string Instance, IReadOnlyList<NodeProjectReport> Projects);
/// <param name="Problem">Stable code when the hub does not accept this project.</param>
public sealed record ProjectPosition(string ProjectId, long Acknowledged, string? Problem);
public sealed record HeartbeatResponse(DateTimeOffset HubTime, IReadOnlyList<ProjectPosition> Projects);
public sealed record SyncItem(long Sequence, MonitorActivity Activity);
/// <summary>Everything after <paramref name="After"/> up to <paramref name="Through"/>. When
/// <paramref name="Floor"/> is above <paramref name="After"/>, the events between them are lost, and
/// the hub records that as a gap.</summary>
public sealed record SyncRequest(string Instance, long After, long Floor, long Through, IReadOnlyList<SyncItem> Items);
/// <summary>Sent only after the hub committed the batch.</summary>
public sealed record SyncResponse(long Acknowledged);
public sealed record RotateRequest(string PublicKey, string Proof);

/// <summary>What the owner copies from the hub to a new node. It contains the hub's key pin, so the
/// first connection is already authenticated, and a code that works once for a short time.</summary>
public sealed record JoinTicket(Uri Hub, string Pin, string Code)
{
    private const string Prefix = "atlas-join-1.";
    public override string ToString() => Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Hub.Authority}|{Pin}|{Code}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static JoinTicket? Parse(string text)
    {
        if (!text.StartsWith(Prefix, StringComparison.Ordinal) || text.Length > 1024)
            return null;
        try
        {
            var body = text[Prefix.Length..].Replace('-', '+').Replace('_', '/');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(body.PadRight((body.Length + 3) / 4 * 4, '='))).Split('|');
            return parts.Length == 3 && Uri.TryCreate("https://" + parts[0] + "/", UriKind.Absolute, out var hub) && hub.PathAndQuery == "/" && hub.UserInfo.Length == 0 &&
                IsHex(parts[1]) && IsHex(parts[2]) ? new(hub, parts[1], parts[2]) : null;
        }
        catch (FormatException) { return null; }
    }
    private static bool IsHex(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
}
