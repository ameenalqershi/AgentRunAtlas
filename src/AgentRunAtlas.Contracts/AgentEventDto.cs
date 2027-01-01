namespace AgentRunAtlas.Contracts;

public sealed record SessionScopeDto
{
    public required string DeviceId { get; init; }
    public required string ProjectId { get; init; }
    public required string Provider { get; init; }
    public required string SessionId { get; init; }
}

public sealed record EventReferenceDto
{
    public required SessionScopeDto Scope { get; init; }
    public required string SourceId { get; init; }
    public required long Position { get; init; }
}

/// <summary>Version 1 transport metadata. Unknown properties are discarded, never retained.</summary>
public sealed record AgentEventDto
{
    public required int SchemaMajor { get; init; }
    public required int SchemaMinor { get; init; }
    public required EventReferenceDto Identity { get; init; }
    public required string Kind { get; init; }
    public DateTimeOffset? OccurredAt { get; init; }
    public required DateTimeOffset IngestedAt { get; init; }
    public required string SourceTime { get; init; }
    public required string Evidence { get; init; }
    public double? Confidence { get; init; }
    public required string Privacy { get; init; }
    public string? RunId { get; init; }
    public string? TurnId { get; init; }
    public string? ToolId { get; init; }
    public string? CallId { get; init; }
    public EventReferenceDto? Correlation { get; init; }
    public EventReferenceDto? Causation { get; init; }
}
