using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Cli;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Integrations.GitHub;
using AgentRunAtlas.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentRunAtlas.Host.Tests;

/// <summary>Analysis, evidence and coordination through the same commands, routes and MCP tools that
/// people and agents use.</summary>
public sealed class WorkTests : IDisposable
{
    private readonly Workspace work = new();
    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(work.Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        work.Dispose();
    }
    private static string Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in (string[])["-c", "user.name=Synthetic", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", .. args])
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output.Trim();
    }
    private string Repository(string name)
    {
        var root = work.Project(name);
        File.WriteAllText(Path.Combine(root, "src", "main.cs"), "class Store { void Keep() { } }\n");
        File.WriteAllText(Path.Combine(root, "src", "user.cs"), "class User { void Go() => Keep(); }\n");
        Git(root, "init", "-b", "main");
        Git(root, "add", "-A");
        Git(root, "commit", "-m", "Synthetic");
        Git(root, "checkout", "-b", "feature");
        File.WriteAllText(Path.Combine(root, "src", "main.cs"), "class Store { void Keep() { return; } }\n");
        Git(root, "commit", "-am", "Synthetic");
        return root;
    }
    private async Task<(int Code, string Output, string Error)> PersonAsync(string typed, GitHubClient? github, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await new AtlasCli(output, error, new StringReader(typed), () => Stream.Null, interactive: true, work.Home, work.Options) { ConnectGitHub = _ => github ?? throw new InvalidOperationException("No connection is expected.") }.RunAsync(args);
        return (code, output.ToString(), error.ToString());
    }
    private async Task<JsonElement> JsonAsync(params string[] args)
    {
        var (code, output, error) = await work.CliAsync([.. args, "--json"]);
        Assert.True(code == 0, output + error);
        return JsonDocument.Parse(output).RootElement;
    }

    private sealed class GitHub(string commit) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            object body = request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/check-runs", StringComparison.Ordinal) => new { check_runs = new[] { new { id = 1, name = "build", head_sha = commit, status = "completed", conclusion = "success", completed_at = "2026-12-01T09:00:00Z", html_url = "https://github.com/o/r/runs/1" } } },
                var p when p.EndsWith("/pulls", StringComparison.Ordinal) => new[] { new { number = 7, title = "API-1: fixture", body = "", user = new { login = "author" } } },
                _ => new[] { new { id = 2, user = new { login = "reviewer" }, state = "APPROVED", commit_id = commit, submitted_at = "2026-12-01T09:00:00Z" } }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
        }
    }

    [Fact]
    public async Task Evidence_coordination_and_a_controlled_completion_work_end_to_end()
    {
        var root = Repository("alpha");
        var head = Git(root, "rev-parse", "HEAD");
        work.Approve(root);

        await JsonAsync("tasks", "add", "API-1", "--title", "Write the endpoint", "--scope", "src/**");
        var lease = (await JsonAsync("tasks", "claim", "API-1", "--agent", "claude")).GetProperty("lease").GetString()!;
        Assert.Equal(ExitCode.Rejected, (await work.CliAsync("tasks", "claim", "API-1", "--agent", "codex")).Code);
        Assert.Equal(ExitCode.Success, (await work.CliAsync("tasks", "check-scope", "API-1", "src/main.cs", "--lease", lease)).Code);
        Assert.Equal(ExitCode.Rejected, (await work.CliAsync("tasks", "check-scope", "API-1", "README.md", "--lease", lease)).Code);

        // What an agent says about itself never completes the gate.
        Assert.Equal("reported", (await JsonAsync("evidence", "add", "--kind", "check", "--subject", "build", "--task", "API-1")).GetProperty("provenance").GetString());
        var artifact = Path.Combine(work.Root, "app.bin");
        File.WriteAllText(artifact, "fixture");
        Assert.Equal("observed", (await JsonAsync("evidence", "add", "--file", artifact, "--subject", "app.bin")).GetProperty("provenance").GetString());
        var early = await work.CliAsync("evidence", "gate", "--task", "API-1", "--json");
        Assert.Equal((ExitCode.Failure, "pending"), (early.Code, JsonDocument.Parse(early.Output).RootElement.GetProperty("outcome").GetString()));

        // Nobody can allow or approve an action without a terminal.
        var refused = await work.CliInputAsync("allow\n", "actions", "allow", "task.complete");
        Assert.Equal(ExitCode.Rejected, refused.Code);
        Assert.Contains("person-required", refused.Error);
        Assert.Equal(ExitCode.Rejected, (await PersonAsync("yes\n", null, "actions", "allow", "task.complete")).Code);
        Assert.Equal(ExitCode.Success, (await PersonAsync("allow\n", null, "actions", "allow", "task.complete")).Code);
        string[] propose = ["actions", "propose", "task.complete", "--task", "API-1", "--lease", lease, "--set", "commit=" + head, "--reason", "Work is finished"];
        Assert.Equal(ExitCode.Rejected, (await work.CliAsync(propose)).Code);

        using (var github = new GitHubClient("o/r", null, new GitHub(head)))
        {
            var sync = await PersonAsync("", github, "evidence", "sync", "--repo", "o/r");
            Assert.True(sync.Code == 0, sync.Error);
            Assert.Contains("2 new", sync.Output);
        }
        Assert.Equal("qualified", (await JsonAsync("evidence", "gate", "--task", "API-1")).GetProperty("outcome").GetString());

        var proposal = (await JsonAsync(propose)).GetProperty("id").GetString()!;
        Assert.Equal(ExitCode.Rejected, (await work.CliAsync("actions", "run", proposal)).Code);
        Assert.Contains("person-required", (await work.CliInputAsync("approve\n", "actions", "approve", proposal)).Error);
        Assert.Equal(ExitCode.Success, (await PersonAsync("approve\n", null, "actions", "approve", proposal)).Code);
        Assert.Equal("executed", (await JsonAsync("actions", "run", proposal)).GetProperty("state").GetString());
        Assert.Equal(ExitCode.Rejected, (await work.CliAsync("actions", "run", proposal)).Code);
        Assert.Equal("completed", (await JsonAsync("tasks", "list")).GetProperty("tasks")[0].GetProperty("state").GetString());
        Assert.Equal(ExitCode.Success, (await work.CliAsync("tasks", "audit")).Code);
        Assert.Equal(ExitCode.Success, (await work.CliAsync("evidence", "verify")).Code);
    }

    [Fact]
    public async Task Handoff_through_the_command_line_checks_commit_and_receipts()
    {
        var root = Repository("alpha");
        work.Approve(root);
        await JsonAsync("tasks", "add", "API-1", "--title", "Write the endpoint", "--scope", "src/**");
        var lease = (await JsonAsync("tasks", "claim", "API-1", "--agent", "claude")).GetProperty("lease").GetString()!;
        await JsonAsync("evidence", "add", "--subject", "tests pass locally", "--task", "API-1");
        string[] Offer(string receipt) => ["tasks", "handoff", "API-1", "--lease", lease, "--next", "Add validation", "--receipt", receipt];
        var unknown = (await JsonAsync(Offer("9"))).GetProperty("id").GetString()!;
        Assert.Contains("evidence-missing", (await work.CliAsync("tasks", "accept", unknown, "--agent", "codex")).Error);
        var offer = (await JsonAsync(Offer("1"))).GetProperty("id").GetString()!;
        var old = Git(root, "rev-parse", "HEAD~1");
        Assert.Contains("commit-mismatch", (await work.CliAsync("tasks", "accept", offer, "--agent", "codex", "--commit", old)).Error);
        Assert.Equal("codex", (await JsonAsync("tasks", "accept", offer, "--agent", "codex")).GetProperty("task").GetProperty("lease").GetProperty("agent").GetString());
    }

    [Fact]
    public async Task Api_serves_analysis_conflicts_timing_and_work_for_one_project_only()
    {
        var (alpha, beta) = (Repository("alpha"), work.Project("beta"));
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var session in new[] { one, two })
        {
            work.Claude(alpha, session, "user", "PRIVATE_PROMPT");
            work.Claude(alpha, session, "assistant", new[] { Workspace.Use("call-" + session, "Edit", new { file_path = Path.Combine(alpha, "src", "main.cs"), new_string = "PRIVATE_EDIT" }) });
            work.Claude(alpha, session, "user", new[] { Workspace.Result("call-" + session) });
        }
        var state = work.Approve(alpha, beta);
        var projects = state.Registry.Read();
        await using var host = await AtlasHost.StartAsync(state, work.Options, 0);
        using var client = Workspace.Client(host, state);
        string Api(int project, string path) => $"/api/v1/projects/{projects[project].Id:D}/{path}";

        var analysis = await Workspace.EventuallyAsync(async () => (await client.GetFromJsonAsync<ChangeAnalysisDto>(Api(0, "analysis")))!, a => a.State == "ready");
        Assert.Equal(("main", "Store.Keep()"), (analysis.Against, Assert.Single(Assert.Single(analysis.Files).Symbols).Symbol));
        Assert.Equal("src/user.cs", Assert.Single(analysis.Impact).Path);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api(0, "analysis?against=missing"))).StatusCode);
        Assert.Contains((await client.GetFromJsonAsync<ChangeAnalysisDto>(Api(1, "analysis")))!.State, new[] { "noRepository", "unavailable" });

        var conflicts = await Workspace.EventuallyAsync(async () => (await client.GetFromJsonAsync<ConflictReportDto>(Api(0, "conflicts")))!, c => c.Candidates.Count == 1);
        Assert.Equal(("inferred", 2, "src/main.cs"), (conflicts.Candidates[0].Certainty, conflicts.Candidates[0].Sessions.Count, conflicts.Candidates[0].Files[0]));
        Assert.Empty((await client.GetFromJsonAsync<ConflictReportDto>(Api(1, "conflicts")))!.Candidates);

        var metrics = (await client.GetFromJsonAsync<MetricsDto>(Api(0, "metrics")))!;
        Assert.Equal(("Edit", 2, 2), (metrics.Tools[0].Tool, metrics.Tools[0].Calls, metrics.Tools[0].Completed));
        Assert.Single((await client.GetFromJsonAsync<MetricsDto>(Api(0, "metrics?session=" + metrics.Sessions[0].Session.Id)))!.Sessions);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api(1, "metrics?session=" + metrics.Sessions[0].Session.Id))).StatusCode);

        var before = (await client.GetFromJsonAsync<JsonElement>(Api(0, "snapshot"))).GetRawText();
        await JsonAsync("tasks", "add", "API-1", "--title", "Write", "--scope", "src/**", "--project", "alpha");
        await JsonAsync("evidence", "add", "--subject", "claimed", "--project", "alpha");
        Assert.Single((await client.GetFromJsonAsync<CoordinationDto>(Api(0, "coordination")))!.Tasks);
        Assert.Empty((await client.GetFromJsonAsync<CoordinationDto>(Api(1, "coordination")))!.Tasks);
        Assert.Equal(1, (await client.GetFromJsonAsync<EvidencePageDto>(Api(0, "evidence")))!.Total);
        Assert.Equal(0, (await client.GetFromJsonAsync<EvidencePageDto>(Api(1, "evidence")))!.Total);
        Assert.Equal("pending", (await client.GetFromJsonAsync<GateDto>(Api(0, "gate")))!.Outcome);
        foreach (var bad in new[] { "evidence?limit=0", "evidence?limit=100000", "evidence?before=-1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Api(0, bad))).StatusCode);
        foreach (var path in new[] { "analysis", "conflicts", "metrics", "evidence", "gate", "coordination" })
        {
            using var anonymous = Workspace.Client(host);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Api(0, path))).StatusCode);
            Assert.DoesNotContain("PRIVATE_", await client.GetStringAsync(Api(0, path)));
        }
        foreach (var view in new[] { "changes", "conflicts", "timing" })
            Assert.Equal(ExitCode.Success, (await work.CliAsync("insights", view, "--project", "alpha")).Code);
        Assert.DoesNotContain("PRIVATE_", before);
    }

    [Fact]
    public async Task Mcp_client_sees_only_read_tools_of_the_selected_project()
    {
        var (alpha, beta) = (Repository("alpha"), work.Project("beta"));
        work.Claude(alpha, Guid.NewGuid(), "user", "PRIVATE_PROMPT");
        work.Claude(beta, Guid.NewGuid(), "user", "PRIVATE_PROMPT");
        var state = work.Approve(alpha, beta);
        var host = await AtlasHost.StartAsync(state, work.Options, 0);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (toServer, toClient) = (new Pipe(), new Pipe());
        var server = AtlasMcpServer.RunAsync(toServer.Reader.AsStream(), toClient.Writer.AsStream(), AtlasCli.ReadHostAsync(state), ["alpha"], "1.0", stop.Token);
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: stop.Token))
        {
            async Task<(bool Error, JsonElement Body)> CallAsync(string tool, params (string, object?)[] arguments)
            {
                var result = await client.CallToolAsync(tool, arguments.ToDictionary(a => a.Item1, a => a.Item2), cancellationToken: stop.Token);
                var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
                Assert.DoesNotContain("PRIVATE_", text);
                return (result.IsError == true, JsonDocument.Parse(text).RootElement);
            }
            var tools = await client.ListToolsAsync(cancellationToken: stop.Token);
            Assert.Equal(12, tools.Count);
            Assert.All(tools, t =>
            {
                Assert.True(t.ProtocolTool.Annotations!.ReadOnlyHint);
                Assert.False(t.ProtocolTool.Annotations.DestructiveHint);
                Assert.Equal("object", t.JsonSchema.GetProperty("type").GetString());
            });
            var projects = (await CallAsync("list_projects")).Body.GetProperty("projects");
            Assert.Equal("alpha", Assert.Single(projects.EnumerateArray()).GetProperty("name").GetString());
            await Workspace.EventuallyAsync(async () => (await CallAsync("list_sessions", ("project", "alpha"))).Body.GetProperty("total").GetInt32(), n => n == 1);
            foreach (var tool in tools.Select(t => t.Name).Where(n => n is not ("list_projects" or "get_session")))
            {
                Assert.False((await CallAsync(tool, ("project", "alpha"))).Error, tool);
                // A project outside the selection is answered like one that does not exist.
                Assert.Equal((true, "project-not-found"), (await CallAsync(tool, ("project", state.Registry.Read()[1].Id.ToString("D")))) is var hidden ? (hidden.Error, hidden.Body.GetProperty("code").GetString()) : default);
            }
            Assert.Equal("invalid-range", (await CallAsync("list_sessions", ("project", "alpha"), ("limit", 5000))).Body.GetProperty("code").GetString());
            Assert.True((await CallAsync("get_session", ("project", "alpha"), ("session", "../../status"))).Error);
            await host.DisposeAsync();
            Assert.Equal((true, "not-running"), (await CallAsync("list_projects")) is var down ? (down.Error, down.Body.GetProperty("code").GetString()) : default);
        }
        toServer.Writer.Complete();
        await stop.CancelAsync();
        try
        { await server; }
        catch (OperationCanceledException) { }
    }
}
