using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Providers.Generic;

public enum IngressKind
{
    SessionStarted, SessionResumed, SessionEnded, TurnStarted, TurnCompleted, TurnFailed, TurnInterrupted,
    ToolStarted, ToolCompleted, ToolFailed, SubagentStarted, SubagentEnded, AttentionRequested, TaskUpdated
}

/// <summary>Version 1 of the provider-neutral ingestion contract. Identifiers are opaque to Atlas
/// and are replaced by keyed identities before anything is stored. There is no field for prompts,
/// arguments, output or file contents, and an unknown field rejects the envelope.</summary>
public sealed record IngressEnvelope(AgentProvider Provider, string Session, string EventId, IngressKind Kind,
    DateTimeOffset? At, string? Turn, string? Call, string? Tool, string? Path, string? Parent, string? Task, string? TaskStatus)
{
    public const int SchemaVersion = 1, MaxBytes = 8 * 1024, MaxIdentifier = 256;
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
        { "schema", "provider", "session", "event", "kind", "at", "turn", "call", "tool", "path", "parent", "task", "taskStatus" };

    public static string KindName(IngressKind kind) => kind switch
    {
        IngressKind.SessionStarted => "session.started",
        IngressKind.SessionResumed => "session.resumed",
        IngressKind.SessionEnded => "session.ended",
        IngressKind.TurnStarted => "turn.started",
        IngressKind.TurnCompleted => "turn.completed",
        IngressKind.TurnFailed => "turn.failed",
        IngressKind.TurnInterrupted => "turn.interrupted",
        IngressKind.ToolStarted => "tool.started",
        IngressKind.ToolCompleted => "tool.completed",
        IngressKind.ToolFailed => "tool.failed",
        IngressKind.SubagentStarted => "subagent.started",
        IngressKind.SubagentEnded => "subagent.ended",
        IngressKind.AttentionRequested => "attention.requested",
        IngressKind.TaskUpdated => "task.updated",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Strict parser. The error is a stable code and never repeats input.</summary>
    public static (IngressEnvelope? Value, string? Error) Parse(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxBytes)
            return (null, "payload-too-large");
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(utf8.Span);
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "invalid-json");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return (null, "duplicate-field");
                if (!Fields.Contains(property.Name))
                    return (null, "unknown-field");
                if (property.Name == "schema" ? property.Value.ValueKind != JsonValueKind.Number : property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return (null, "invalid-field");
            }
            if (!root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out var version) || version != SchemaVersion)
                return (null, "unsupported-schema");
            string? Text(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
            AgentProvider? provider = Text("provider") switch { "generic" => AgentProvider.Generic, "pi" => AgentProvider.Pi, _ => null };
            if (provider is null)
                return (null, "unsupported-provider");
            IngressKind? kind = Enum.GetValues<IngressKind>().Where(k => KindName(k) == Text("kind")).Select(k => (IngressKind?)k).FirstOrDefault();
            if (kind is null)
                return (null, "unsupported-kind");
            DateTimeOffset? at = null;
            if (Text("at") is { } time)
            {
                if (!(time.EndsWith('Z') || time.Length >= 6 && time[^6] is '+' or '-') ||
                    !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed) || parsed == default)
                    return (null, "invalid-time");
                at = parsed;
            }
            var value = new IngressEnvelope(provider.Value, Text("session") ?? "", Text("event") ?? "", kind.Value, at, Text("turn"),
                Text("call"), Text("tool"), Text("path"), Text("parent"), Text("task"), Text("taskStatus"));
            return value.Validate() is { } error ? (null, error) : (value, null);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        { return (null, "invalid-json"); }
    }

    public string? Validate()
    {
        static bool Valid(string? id) => id is { Length: > 0 and <= MaxIdentifier } && !id.Any(char.IsControl);
        if (!Valid(Session) || !Valid(EventId) || new[] { Turn, Call, Parent, Task }.Any(x => x is not null && !Valid(x)))
            return "invalid-identifier";
        if (Parent == Session)
            return "invalid-parent";
        bool turn = Kind is IngressKind.TurnStarted or IngressKind.TurnCompleted or IngressKind.TurnFailed or IngressKind.TurnInterrupted;
        bool call = Kind is IngressKind.ToolStarted or IngressKind.ToolCompleted or IngressKind.ToolFailed or IngressKind.SubagentStarted or IngressKind.SubagentEnded;
        if (turn && Turn is null || call && Call is null)
            return "missing-identifier";
        if (Kind == IngressKind.TaskUpdated && (Task is null || TaskStatus is not ("pending" or "in_progress" or "completed" or "deleted")))
            return "invalid-task";
        return Path is { Length: > 4096 } || Tool is { Length: > MaxIdentifier } ? "invalid-field" : null;
    }
}
