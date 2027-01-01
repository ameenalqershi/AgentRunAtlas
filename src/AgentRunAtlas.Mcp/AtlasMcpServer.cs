using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentRunAtlas.Mcp;

/// <summary>Reads one path of the dashboard API. It throws <see cref="AtlasReadException"/> when the host
/// refuses or cannot be reached.</summary>
public delegate Task<JsonElement> AtlasRead(string path, CancellationToken cancellationToken);
public sealed class AtlasReadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Model Context Protocol server over the dashboard's read API. It has no tool that writes,
/// approves or starts anything, and it never reads a file or a database itself.</summary>
public static class AtlasMcpServer
{
    public const int MaxResult = 256 * 1024;
    private const string Instructions = "Read-only status of coding agent sessions that AgentRunAtlas monitors. Each fact has a provenance: reported (an agent or its log said so), observed (the host saw it in files or Git), " +
        "inferred (derived, can be wrong) or verified (read from the system that produced it). Do not present reported or inferred facts as verified. Missing data means unknown, not success.";

    /// <param name="projects">Identifiers or names that this server may show. Empty means every project of
    /// the host. Other projects are answered as unknown.</param>
    public static async Task RunAsync(Stream input, Stream output, AtlasRead read, IReadOnlyCollection<string> projects, string version, CancellationToken cancellationToken)
    {
        var tools = new AtlasTools(read, projects);
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "agentrunatlas", Title = "AgentRunAtlas", Version = version },
            ServerInstructions = Instructions,
            ToolCollection = []
        };
        foreach (var (name, title, description, method) in tools.All)
            options.ToolCollection.Add(McpServerTool.Create(method, new()
            {
                Name = name,
                Title = title,
                Description = description,
                ReadOnly = true,
                Destructive = false,
                Idempotent = true,
                OpenWorld = false
            }));
        await using var transport = new StreamServerTransport(input, output, "agentrunatlas", NullLoggerFactory.Instance);
        await using var server = McpServer.Create(transport, options, NullLoggerFactory.Instance);
        await server.RunAsync(cancellationToken);
    }
}

internal sealed class AtlasTools(AtlasRead read, IReadOnlyCollection<string> scope)
{
    private const string ProjectHelp = "Project identifier or name from list_projects.";
    public IEnumerable<(string Name, string Title, string Description, Delegate Method)> All =>
    [
        ("list_projects", "List projects", "Projects with session counts, source health, Git state and plan progress.", ListProjectsAsync),
        ("list_sessions", "List sessions", "Sessions of a project, newest activity first, with status, freshness and running work.", ListSessionsAsync),
        ("get_session", "Read a session", "One session with its turns, tool calls and subagents. Tool arguments and output are never stored.", GetSessionAsync),
        ("list_activity", "List activity", "Committed activity in order. Continue with the returned `next`. `reset: true` means that older entries were removed.", ListActivityAsync),
        ("get_component_map", "Read the component map", "Components and tasks that PLAN.md declares, with reported and observed changes to their files.", GetMapAsync),
        ("get_repository", "Read repository state", "Branches, worktrees and the current commit as Git reports them.", GetRepositoryAsync),
        ("analyze_changes", "Analyze changes", "Changed C# symbols with exact lines, and files that mention them. The mentions are inferred by name.", AnalyzeAsync),
        ("list_conflicts", "List possible conflicts", "Work that may collide. Only `certainty: confirmed` comes from Git; everything else is a reason to look.", ConflictsAsync),
        ("get_timing", "Read timing", "Durations, failures, repeated calls and idle time from provider times, with counts of what is missing.", TimingAsync),
        ("list_evidence", "List evidence", "Receipts of checks, reviews and artifacts for commits and tasks, newest first. Continue with `before` set to the returned `next`.", EvidenceAsync),
        ("check_acceptance", "Check acceptance evidence", "Whether the evidence for one exact commit is complete. This never accepts or changes a task.", GateAsync),
        ("list_tasks", "List coordinated tasks", "Tasks, lease holders, handoffs and action proposals with their state.", TasksAsync)
    ];

    private Task<CallToolResult> ListProjectsAsync(CancellationToken ct) => AnswerAsync(async () =>
    {
        var status = await read("status", ct);
        return new { asOf = status.GetProperty("now"), role = status.GetProperty("role"), projects = Visible(status).ToArray(), nodes = scope.Count == 0 ? status.GetProperty("nodes") : (object)Array.Empty<object>() };
    });
    private Task<CallToolResult> ListSessionsAsync([Description(ProjectHelp)] string project, [Description("active, idle, unknown, ended or discovered")] string? status = null,
        [Description("Sessions to skip")] int offset = 0, [Description("1 to 100")] int limit = 25, CancellationToken ct = default) => AnswerAsync(async () =>
    {
        Range(offset, 0, 100_000, nameof(offset));
        Range(limit, 1, 100, nameof(limit));
        var snapshot = await read($"projects/{await ResolveAsync(project, ct)}/snapshot", ct);
        var all = snapshot.GetProperty("sessions").EnumerateArray().Where(s => status is null || s.GetProperty("status").GetString() == status).ToArray();
        return new { evidence = "reported", sequence = snapshot.GetProperty("sequence"), total = all.Length, notListed = snapshot.GetProperty("omittedSessions"), next = offset + limit < all.Length ? offset + limit : (int?)null, sessions = all.Skip(offset).Take(limit) };
    });
    private Task<CallToolResult> GetSessionAsync([Description(ProjectHelp)] string project, [Description("Session identifier from list_sessions")] string session, CancellationToken ct = default) =>
        ReadAsync(project, _ => "sessions/" + Escape(session), ct);
    private Task<CallToolResult> ListActivityAsync([Description(ProjectHelp)] string project, [Description("Return entries after this sequence")] long after = 0, [Description("1 to 200")] int limit = 50,
        [Description("Only this session")] string? session = null, CancellationToken ct = default) => ReadAsync(project, _ =>
    {
        Range(limit, 1, 200, nameof(limit));
        Range(after, 0, long.MaxValue, nameof(after));
        return $"activity?after={after}&limit={limit}{(session is null ? "" : "&session=" + Escape(session))}";
    }, ct);
    private Task<CallToolResult> GetMapAsync([Description(ProjectHelp)] string project, CancellationToken ct = default) => ReadAsync(project, _ => "map", ct);
    private Task<CallToolResult> GetRepositoryAsync([Description(ProjectHelp)] string project, CancellationToken ct = default) => ReadAsync(project, _ => "git", ct);
    private Task<CallToolResult> AnalyzeAsync([Description(ProjectHelp)] string project, [Description("Branch name or complete commit to compare with")] string? against = null, CancellationToken ct = default) =>
        ReadAsync(project, _ => "analysis" + (against is null ? "" : "?against=" + Escape(against)), ct);
    private Task<CallToolResult> ConflictsAsync([Description(ProjectHelp)] string project, CancellationToken ct = default) => ReadAsync(project, _ => "conflicts", ct);
    private Task<CallToolResult> TimingAsync([Description(ProjectHelp)] string project, [Description("Only this session")] string? session = null, CancellationToken ct = default) =>
        ReadAsync(project, _ => "metrics" + (session is null ? "" : "?session=" + Escape(session)), ct);
    private Task<CallToolResult> EvidenceAsync([Description(ProjectHelp)] string project, [Description("Complete commit identifier")] string? commit = null, [Description("Task identifier")] string? task = null,
        [Description("Return receipts before this sequence")] long? before = null, [Description("1 to 200")] int limit = 50, CancellationToken ct = default) => ReadAsync(project, _ =>
    {
        Range(limit, 1, 200, nameof(limit));
        return $"evidence?limit={limit}{Query("commit", commit)}{Query("task", task)}{Query("before", before?.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
    }, ct);
    private Task<CallToolResult> GateAsync([Description(ProjectHelp)] string project, [Description("Complete commit identifier. The current commit when omitted.")] string? commit = null, [Description("Task identifier")] string? task = null, CancellationToken ct = default) =>
        ReadAsync(project, _ => "gate?" + (Query("commit", commit) + Query("task", task)).TrimStart('&'), ct);
    private Task<CallToolResult> TasksAsync([Description(ProjectHelp)] string project, CancellationToken ct = default) => ReadAsync(project, _ => "coordination", ct);

    private Task<CallToolResult> ReadAsync(string project, Func<string, string> path, CancellationToken ct) => AnswerAsync(async () =>
    {
        // Check the arguments before the project, so a wrong range does not depend on what exists.
        var rest = path(project);
        return await read($"projects/{await ResolveAsync(project, ct)}/{rest}", ct);
    });

    private IEnumerable<JsonElement> Visible(JsonElement status) => status.GetProperty("projects").EnumerateArray().Where(p => scope.Count == 0 || scope.Any(s => Names(p, s)));
    private static bool Names(JsonElement project, string value) => project.GetProperty("id").GetString() == value || string.Equals(project.GetProperty("name").GetString(), value, StringComparison.OrdinalIgnoreCase);
    private async Task<string> ResolveAsync(string project, CancellationToken ct)
    {
        var matches = Visible(await read("status", ct)).Where(p => Names(p, project)).ToArray();
        return matches.Length == 1 ? matches[0].GetProperty("id").GetString()! : throw new AtlasReadException(matches.Length == 0 ? "project-not-found" : "project-ambiguous", matches.Length == 0 ? "No visible project matches. Use list_projects." : "More than one project matches. Use its identifier.");
    }

    private static async Task<CallToolResult> AnswerAsync<T>(Func<Task<T>> answer)
    {
        try
        {
            var element = JsonSerializer.SerializeToElement(await answer(), JsonSerializerOptions.Web);
            var text = element.GetRawText();
            return text.Length > AtlasMcpServer.MaxResult ? Error("result-too-large", "The result is too large. Use a smaller limit, one session or one task.")
                : new() { Content = [new TextContentBlock { Text = text }], StructuredContent = element };
        }
        catch (AtlasReadException ex) { return Error(ex.Code, ex.Message); }
    }
    private static CallToolResult Error(string code, string message) => new() { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { code, message }, JsonSerializerOptions.Web) }] };
    private static void Range(long value, long min, long max, string name)
    {
        if (value < min || value > max)
            throw new AtlasReadException("invalid-range", $"{name} must be from {min} to {max}.");
    }
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string Query(string name, string? value) => value is null ? "" : $"&{name}={Escape(value)}";
}
