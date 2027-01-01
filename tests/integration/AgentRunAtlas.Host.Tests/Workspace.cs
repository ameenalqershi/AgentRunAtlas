using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunAtlas.Cli;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Host.Tests;

/// <summary>Temporary state directory, projects and synthetic provider logs. No test reads the real
/// user's logs: both provider roots are always overridden.</summary>
public sealed class Workspace : IDisposable
{
    public string Root { get; }
    public string Home => Path.Combine(Root, "state");
    public string ClaudeRoot => Path.Combine(Root, "claude", "projects");
    public string CodexRoot => Path.Combine(Root, "codex", "sessions");
    public RuntimeOptions Options { get; init; }
    public Workspace()
    {
        Root = ProjectRegistry.Canonicalize(Directory.CreateTempSubdirectory("atlas-host-").FullName);
        Options = new()
        {
            ClaudeProjectsRoot = ClaudeRoot,
            CodexSessionsRoot = CodexRoot,
            SourceInterval = TimeSpan.FromMilliseconds(50),
            DiscoveryInterval = TimeSpan.FromMilliseconds(100),
            FileInterval = TimeSpan.FromMilliseconds(50),
            FilePollInterval = TimeSpan.FromMilliseconds(100),
            GitInterval = TimeSpan.FromMilliseconds(500)
        };
    }

    public string Project(string name)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.Combine(path, "src"));
        File.WriteAllText(Path.Combine(path, "src", "main.cs"), "// fixture");
        return path;
    }

    public AtlasState State() => AtlasState.Open(Home);
    public AtlasState Approve(params string[] projects)
    {
        var state = State();
        foreach (var project in projects)
            state.Registry.Add(project, [ProviderLog.Claude, ProviderLog.Codex], DateTimeOffset.UtcNow);
        return state;
    }

    public static object Use(string id, string tool, object? input = null) => new { type = "tool_use", id, name = tool, input = input ?? new { } };
    public static object Result(string id, bool failed = false) => new { type = "tool_result", tool_use_id = id, is_error = failed, content = "PRIVATE_OUTPUT" };
    public void Claude(string project, Guid session, string type, object content, string? stop = null)
    {
        var folder = Path.Combine(ClaudeRoot, SourceWatcher.ClaudeDirectoryName(project));
        Directory.CreateDirectory(folder);
        File.AppendAllText(Path.Combine(folder, session.ToString("D") + ".jsonl"), JsonSerializer.Serialize(new
        {
            type,
            sessionId = session,
            uuid = Guid.NewGuid(),
            cwd = project,
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            message = new { content, stop_reason = stop }
        }) + "\n");
    }
    public void Codex(string project, Guid session, params (string Type, object Payload)[] rows)
    {
        var folder = Path.Combine(CodexRoot, DateTime.Now.ToString("yyyy"), DateTime.Now.ToString("MM"), DateTime.Now.ToString("dd"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"rollout-{session:D}.jsonl");
        if (!File.Exists(path))
            rows = [("session_meta", new { id = session, cwd = project }), .. rows];
        File.AppendAllText(path, string.Concat(rows.Select(r => JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow.ToString("O"), type = r.Type, payload = r.Payload }) + "\n")));
    }

    public async Task<(int Code, string Output, string Error)> CliInputAsync(string input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await new AtlasCli(output, error, new StringReader(input), () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input)), interactive: false, Home, Options).RunAsync(args);
        return (code, output.ToString(), error.ToString());
    }
    public Task<(int Code, string Output, string Error)> CliAsync(params string[] args) => CliInputAsync("", args);

    public static HttpClient Client(AtlasHost host, AtlasState? owner = null)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host.Descriptor.Address };
        if (owner is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(OwnerProof.Scheme, owner.OwnerProofFor(host.Descriptor));
        return client;
    }

    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> accept, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = await read();
            if (accept(value))
                return value;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Expected state was not reached. Last value: " + JsonSerializer.Serialize(value));
            await Task.Delay(50);
        }
    }

    public void Dispose()
    {
        try
        { Directory.Delete(Root, true); }
        catch (IOException) { }
    }
}
