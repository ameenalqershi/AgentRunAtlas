using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Runtime.Monitoring;
using AgentRunAtlas.Security.Redaction;

namespace AgentRunAtlas.Providers.Generic;

/// <summary>Maps one opt-in Claude Code hook payload to metadata for the same session that the
/// transcript adapter reports. Hooks add what a transcript cannot show in time: session end and a
/// pending question. Turn boundaries stay with the transcript, which identifies them.</summary>
public static class ClaudeHookNormalizer
{
    public const int MaxBytes = 4 * 1024 * 1024;
    /// <summary>Events that the installer registers. Others are ignored.</summary>
    public static IReadOnlyList<string> SupportedEvents { get; } =
        ["SessionStart", "SessionEnd", "PreToolUse", "PostToolUse", "PostToolUseFailure", "Notification"];

    /// <summary>Returns null when the payload is invalid, unsupported or outside the approved root.</summary>
    public static IngressObservation? Normalize(ReadOnlyMemory<byte> utf8, AtlasId device, AtlasId project, string approvedRoot,
        ReadOnlySpan<byte> ownerKey, DateTimeOffset observedAt)
    {
        if (utf8.Length is 0 or > MaxBytes)
            return null;
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 64 });
            var row = document.RootElement;
            if (!Guid.TryParseExact(Text(row, "session_id"), "D", out var native) || native == Guid.Empty || Text(row, "cwd") is not { } cwd)
                return null;
            using var paths = new ProjectPathIdentity(ownerKey, device, project, approvedRoot);
            if (!Path.IsPathFullyQualified(cwd) || Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot)) &&
                paths.Identify(cwd) is null)
                return null;
            var session = ClaudeSourceCatalog.SessionIdentity(device, project, native, ownerKey);
            MonitorSignal? signal = Text(row, "hook_event_name") switch
            {
                "SessionStart" => MonitorSignal.SessionResumed,
                "SessionEnd" => MonitorSignal.SessionEnded,
                "PreToolUse" => MonitorSignal.ToolStarted,
                "PostToolUse" => MonitorSignal.ToolCompleted,
                "PostToolUseFailure" => MonitorSignal.ToolFailed,
                "Notification" when Text(row, "notification_type") is null or "permission_prompt" or "agent_needs_input" or "elicitation_dialog" or "elicitation_url_dialog" => MonitorSignal.AttentionRequested,
                _ => null
            };
            if (signal is null)
                return null;
            AtlasId? call = null;
            string? tool = null;
            AtlasId? changed = null;
            if (signal is MonitorSignal.ToolStarted or MonitorSignal.ToolCompleted or MonitorSignal.ToolFailed)
            {
                if (Text(row, "tool_use_id") is not { Length: > 0 and <= 256 } nativeCall)
                    return null;
                call = ClaudeAdapter.CallIdentity(session, nativeCall, ownerKey);
                tool = ToolVocabulary.Normalize(Text(row, "tool_name"));
                if (ToolVocabulary.WritesFiles(tool) && row.TryGetProperty("tool_input", out var input))
                    changed = paths.Identify(Text(input, "file_path") ?? Text(input, "notebook_path"), cwd);
            }
            // Tool events happen once per call, so a repeated delivery has the same identity.
            // Session and attention events can repeat, so each delivery is its own observation.
            var identity = call is null ? FormattableString.Invariant($"{signal}|{observedAt.UtcTicks}|{Guid.NewGuid():N}") : $"{signal}|{call}";
            var id = new AtlasId(new Guid(HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes(
                $"atlas-claude-hook-v1|{session.DeviceId}|{session.ProjectId}|{session.SessionId}|{identity}")).AsSpan(0, 16)));
            return new(session, new(id, signal.Value, observedAt, CallId: call, InferredTurn: call is not null, Tool: tool, Paths: changed is null ? null : [changed]));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
