using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Application;

public enum EventRejection { None, InputTooLarge, InvalidJson, UnsupportedVersion, InvalidMetadata }

public sealed record EventNormalizationResult(AgentEvent? Event, EventRejection Rejection)
{
    public bool Accepted => Event is not null && Rejection == EventRejection.None;
}

/// <summary>Parses the normalized transport schema. Provider adapters must supply authorized, normalized IDs.</summary>
public static class EventNormalizer
{
    public static EventNormalizationResult Read(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > EventJson.MaxBytes)
            return new(null, EventRejection.InputTooLarge);
        try
        {
            return FromContract(EventJson.Deserialize(utf8));
        }
        catch (JsonException)
        {
            // Do not leak a token, path or raw record through diagnostics.
            return new(null, EventRejection.InvalidJson);
        }
    }

    public static EventNormalizationResult FromContract(AgentEventDto dto)
    {
        if (dto is null)
            return new(null, EventRejection.InvalidMetadata);
        if (dto.SchemaMajor != SchemaVersion.SupportedMajor || dto.SchemaMinor < 0)
            return new(null, EventRejection.UnsupportedVersion);
        try
        {
            if (dto.Privacy != "metadata-only")
                throw Invalid();
            var key = Reference(dto.Identity);
            var run = dto.RunId is null ? null : new RunKey(key.Session, AtlasId.Parse(dto.RunId));
            if (dto.TurnId is not null && run is null)
                throw Invalid();
            var turn = dto.TurnId is null ? null : new TurnKey(run!, AtlasId.Parse(dto.TurnId));
            if ((dto.ToolId is null) != (dto.CallId is null) || dto.CallId is not null && turn is null)
                throw Invalid();
            var toolCall = dto.CallId is null ? null : new ToolCallKey(turn!, AtlasId.Parse(dto.ToolId!), AtlasId.Parse(dto.CallId));
            var sourceTime = dto.SourceTime switch
            {
                "unknown" => SourceTimeKind.Unknown,
                "provider" => SourceTimeKind.ProviderReported,
                "host" => SourceTimeKind.HostObserved,
                _ => throw Invalid()
            };
            var evidence = dto.Evidence switch
            {
                "unknown" => EvidenceKind.Unknown,
                "reported" => EvidenceKind.Reported,
                "observed" => EvidenceKind.Observed,
                "inferred" => EvidenceKind.Inferred,
                _ => throw Invalid()
            };
            var value = new AgentEvent(new SchemaVersion(dto.SchemaMajor, dto.SchemaMinor), key, ParseKind(dto.Kind),
                new EventTimes(dto.OccurredAt, dto.IngestedAt, sourceTime), new EventEvidence(evidence, dto.Confidence),
                run, turn, toolCall, dto.Correlation is null ? null : Reference(dto.Correlation),
                dto.Causation is null ? null : Reference(dto.Causation));
            return new(value, EventRejection.None);
        }
        catch (ArgumentException)
        {
            return new(null, EventRejection.InvalidMetadata);
        }
    }

    public static AgentEventDto ToContract(AgentEvent value) => new()
    {
        SchemaMajor = value.Version.Major,
        SchemaMinor = value.Version.Minor,
        Identity = Reference(value.Key),
        Kind = FormatKind(value.Kind),
        OccurredAt = value.Times.OccurredAt,
        IngestedAt = value.Times.IngestedAt,
        SourceTime = value.Times.SourceKind switch
        {
            SourceTimeKind.ProviderReported => "provider",
            SourceTimeKind.HostObserved => "host",
            _ => "unknown"
        },
        Evidence = value.Evidence.Kind switch
        {
            EvidenceKind.Reported => "reported",
            EvidenceKind.Observed => "observed",
            EvidenceKind.Inferred => "inferred",
            _ => "unknown"
        },
        Confidence = value.Evidence.Confidence,
        Privacy = "metadata-only",
        RunId = value.Run?.RunId.ToString(),
        TurnId = value.Turn?.TurnId.ToString(),
        ToolId = value.ToolCall?.ToolId.ToString(),
        CallId = value.ToolCall?.CallId.ToString(),
        Correlation = value.Correlation is null ? null : Reference(value.Correlation),
        Causation = value.Causation is null ? null : Reference(value.Causation)
    };

    private static EventKey Reference(EventReferenceDto dto)
    {
        if (dto?.Scope is null)
            throw Invalid();
        var scope = dto.Scope;
        var provider = scope.Provider switch
        {
            "claude-code" => AgentProvider.ClaudeCode,
            "codex-cli" => AgentProvider.CodexCli,
            "generic" => AgentProvider.Generic,
            "pi" => AgentProvider.Pi,
            _ => throw Invalid()
        };
        return new EventKey(new SessionKey(AtlasId.Parse(scope.DeviceId), AtlasId.Parse(scope.ProjectId),
            provider, AtlasId.Parse(scope.SessionId)), AtlasId.Parse(dto.SourceId), dto.Position);
    }

    private static EventReferenceDto Reference(EventKey value) => new()
    {
        Scope = new SessionScopeDto
        {
            DeviceId = value.Session.DeviceId.ToString(),
            ProjectId = value.Session.ProjectId.ToString(),
            SessionId = value.Session.SessionId.ToString(),
            Provider = value.Session.Provider switch
            {
                AgentProvider.ClaudeCode => "claude-code",
                AgentProvider.CodexCli => "codex-cli",
                AgentProvider.Generic => "generic",
                AgentProvider.Pi => "pi",
                _ => throw Invalid()
            }
        },
        SourceId = value.SourceId.ToString(),
        Position = value.Position
    };

    private static EventKind ParseKind(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 ||
            value.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')))
            throw Invalid();
        return value switch
        {
            "session.started" => EventKind.SessionStarted,
            "session.idle" => EventKind.SessionIdle,
            "session.stopped" => EventKind.SessionStopped,
            "run.started" => EventKind.RunStarted,
            "run.completed" => EventKind.RunCompleted,
            "run.failed" => EventKind.RunFailed,
            "turn.started" => EventKind.TurnStarted,
            "turn.completed" => EventKind.TurnCompleted,
            "tool.started" => EventKind.ToolStarted,
            "tool.completed" => EventKind.ToolCompleted,
            "tool.failed" => EventKind.ToolFailed,
            _ => EventKind.Unknown
        };
    }

    private static string FormatKind(EventKind value) => value switch
    {
        EventKind.SessionStarted => "session.started",
        EventKind.SessionIdle => "session.idle",
        EventKind.SessionStopped => "session.stopped",
        EventKind.RunStarted => "run.started",
        EventKind.RunCompleted => "run.completed",
        EventKind.RunFailed => "run.failed",
        EventKind.TurnStarted => "turn.started",
        EventKind.TurnCompleted => "turn.completed",
        EventKind.ToolStarted => "tool.started",
        EventKind.ToolCompleted => "tool.completed",
        EventKind.ToolFailed => "tool.failed",
        _ => "unknown"
    };

    private static ArgumentException Invalid() => new("Invalid event metadata.");
}
