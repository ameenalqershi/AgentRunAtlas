namespace AgentRunAtlas.Security.Redaction;

/// <summary>Bounded public vocabulary for tool names. Anything outside the list may embed
/// private text (custom commands, server names), so it is reported only as a category.</summary>
public static class ToolVocabulary
{
    public const string Other = "other", Mcp = "mcp";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        // Claude Code
        "Agent", "AskUserQuestion", "Bash", "BashOutput", "Edit", "EnterPlanMode", "ExitPlanMode", "Glob", "Grep",
        "KillShell", "LS", "LSP", "MultiEdit", "NotebookEdit", "NotebookRead", "Read", "Skill", "Task", "TaskCreate",
        "TaskGet", "TaskList", "TaskOutput", "TaskStop", "TaskUpdate", "TodoRead", "TodoWrite", "ToolSearch",
        "WebFetch", "WebSearch", "Write",
        // Codex CLI and pi
        "apply_patch", "bash", "edit", "exec_command", "find", "grep", "ls", "read", "shell", "shell_command",
        "spawn_agent", "todo", "update_plan", "view_image", "wait", "web_search", "write", "write_stdin"
    };

    private static readonly HashSet<string> Writers = new(StringComparer.Ordinal)
    {
        "Edit", "MultiEdit", "NotebookEdit", "Write", "apply_patch", "edit", "write"
    };

    public static string? Normalize(string? raw) => raw switch
    {
        null or "" => null,
        _ when Known.Contains(raw) => raw,
        _ when raw.StartsWith("mcp__", StringComparison.Ordinal) => Mcp,
        _ => Other
    };

    public static bool IsNormalized(string? value) => value is null or Other or Mcp || Known.Contains(value);

    /// <summary>True when the named tool reports a file path that it intends to change.</summary>
    public static bool WritesFiles(string? normalized) => normalized is not null && Writers.Contains(normalized);
}
