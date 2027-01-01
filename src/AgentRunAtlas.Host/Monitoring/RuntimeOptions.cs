using AgentRunAtlas.Node.Sync;

namespace AgentRunAtlas.Host.Monitoring;

/// <summary>Cadence and bounds of one host. Tests shorten the intervals.</summary>
public sealed record RuntimeOptions
{
    public TimeSpan SourceInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan DiscoveryInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan FileInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan FileReconcileInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan FilePollInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan GitInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan RetentionInterval { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan HandoffWindow { get; init; } = TimeSpan.FromHours(4);
    public TimeSpan ConflictWindow { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>Overrides for provider directories. Null uses the provider's own default.</summary>
    public string? ClaudeProjectsRoot { get; init; }
    public string? CodexSessionsRoot { get; init; }
    public NodeTiming Node { get; init; } = new();
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public string ResolveClaudeRoot() => ClaudeProjectsRoot ?? Path.Combine(Absolute("CLAUDE_CONFIG_DIR") ?? Home(".claude"), "projects");
    public string ResolveCodexRoot() => CodexSessionsRoot ?? Path.Combine(Absolute("CODEX_HOME") ?? Home(".codex"), "sessions");
    private static string? Absolute(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value && Path.IsPathFullyQualified(value) ? value : null;
    private static string Home(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), name);
}
