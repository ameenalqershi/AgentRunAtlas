using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AgentRunAtlas.Cli;
using AgentRunAtlas.Host.State;

namespace AgentRunAtlas.Host.Tests;

public sealed class CliTests : IDisposable
{
    private readonly Workspace work = new();

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("status --colour")]
    [InlineData("status extra")]
    [InlineData("watch . --port")]
    [InlineData("watch . --port 99999")]
    [InlineData("watch . --logs vim")]
    [InlineData("projects explode")]
    public async Task Usage_mistakes_exit_with_two_and_change_nothing(string line)
    {
        var (code, output, error) = await work.CliAsync(line.Split(' '));
        Assert.Equal(ExitCode.Usage, code);
        Assert.Empty(output);
        Assert.Contains("agentrunatlas help", error);
        Assert.False(File.Exists(Path.Combine(work.Home, "registry.json")));
    }

    [Fact]
    public async Task Missing_path_root_path_and_absent_host_have_distinct_results()
    {
        Assert.Equal(ExitCode.Success, (await work.CliAsync("help")).Code);
        var missing = await work.CliAsync("watch", Path.Combine(work.Root, "absent"), "--logs", "none");
        Assert.Equal(ExitCode.Failure, missing.Code);
        Assert.Contains("path-not-found", missing.Error);
        Assert.Contains("path-too-broad", (await work.CliAsync("projects", "add", Path.GetPathRoot(work.Root)!, "--logs", "none")).Error);
        foreach (var command in new[] { "status", "stop", "open" })
            Assert.Equal(ExitCode.NotRunning, (await work.CliAsync(command)).Code);
    }

    [Fact]
    public async Task One_host_serves_a_state_directory_and_stops_only_on_request()
    {
        var (alpha, beta) = (work.Project("alpha"), work.Project("beta"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var output = new StringWriter();
        var watch = new AtlasCli(output, output, TextReader.Null, () => Stream.Null, false, work.Home, work.Options).RunAsync(["watch", alpha, "--logs", "none", "--no-open"], stop.Token);
        var state = work.State();
        await Workspace.EventuallyAsync(() => Task.FromResult(state.RunningHost()), h => h is not null);
        await Assert.ThrowsAsync<AtlasException>(() => AtlasHost.StartAsync(state, work.Options, 0));
        var second = await work.CliAsync("watch", beta, "--logs", "none", "--no-open");
        Assert.Equal(ExitCode.Success, second.Code);
        Assert.Contains("running host", second.Output);
        var status = await work.CliAsync("status", "--json");
        Assert.Equal(["alpha", "beta"], JsonNode.Parse(status.Output)!["status"]!["projects"]!.AsArray().Select(p => p!["name"]!.ToString()));
        Assert.Equal(ExitCode.Success, (await work.CliAsync("doctor")).Code);
        Assert.Contains("No active session", (await work.CliAsync("panel", "--project", "alpha")).Output);
        Assert.Equal(ExitCode.Success, (await work.CliAsync("stop")).Code);
        Assert.Equal(ExitCode.Success, await watch);
        Assert.Equal(ExitCode.NotRunning, (await work.CliAsync("status")).Code);
    }

    [Fact]
    public async Task A_required_port_fails_when_taken_and_a_stale_descriptor_is_ignored()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        var port = ((IPEndPoint)busy.LocalEndpoint).Port;
        var result = await work.CliAsync("watch", work.Project("alpha"), "--logs", "none", "--port", port.ToString(), "--no-open");
        Assert.Equal(ExitCode.Failure, result.Code);
        Assert.Contains("port-in-use", result.Error);
        // A crash leaves the descriptor but not the lock.
        var state = work.State();
        state.Publish(new(1, "stale", new("http://127.0.0.1:1/"), Environment.ProcessId, DateTimeOffset.UtcNow, "0"));
        Assert.Null(state.RunningHost());
        Assert.Equal(ExitCode.NotRunning, (await work.CliAsync("stop")).Code);
        await using var host = await AtlasHost.StartAsync(state, work.Options, 0);
        Assert.NotEqual("stale", state.RunningHost()!.InstanceId);
    }

    [Fact]
    public async Task Init_previews_before_writing_and_keeps_an_existing_plan()
    {
        var alpha = work.Project("alpha");
        var plan = Path.Combine(alpha, "PLAN.md");
        var preview = await work.CliAsync("init", alpha);
        Assert.Contains("## src {#src}", preview.Output);
        Assert.False(File.Exists(plan));
        Assert.Equal(0, (await work.CliAsync("init", alpha, "--apply")).Code);
        var parsed = Planning.PlanParser.Parse(File.ReadAllBytes(plan));
        Assert.Null(parsed.Error);
        Assert.Equal("src", Assert.Single(parsed.Document!.Components).Id);
        File.WriteAllText(plan, "# Mine\n");
        Assert.Equal(0, (await work.CliAsync("init", alpha, "--apply")).Code);
        Assert.Equal("# Mine\n", File.ReadAllText(plan));
    }

    [Fact]
    public async Task Configuration_moves_without_secrets_and_rejects_other_schemas()
    {
        var alpha = work.Project("alpha");
        await work.CliAsync("projects", "add", alpha, "--logs", "claude", "--retention-days", "7");
        var file = Path.Combine(work.Root, "export.json");
        Assert.Equal(0, (await work.CliAsync("config", "export", file)).Code);
        Assert.Contains("file-exists", (await work.CliAsync("config", "export", file)).Error);
        var text = File.ReadAllText(file);
        var state = work.State();
        foreach (var secret in new[] { Convert.ToHexString(state.OwnerKey), state.DeviceId.ToString(), state.Registry.Read()[0].Id.ToString("D") })
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        using var other = new Workspace();
        Assert.Equal(ExitCode.Rejected, (await other.CliAsync("config", "import", file)).Code);
        Assert.Empty(other.State().Registry.Read());
        Assert.Equal(0, (await other.CliAsync("config", "import", file, "--yes")).Code);
        var imported = Assert.Single(other.State().Registry.Read());
        Assert.Equal((alpha, 7), (imported.Root, imported.RetentionDays));
        Assert.Equal([ProviderLog.Claude], imported.Logs);
        foreach (var bad in new[] { "{", "[]", text.Replace("\"version\": 1", "\"version\": 9"), text.Replace("\"name\"", "\"command\"") })
        {
            File.WriteAllText(file, bad);
            Assert.Equal(ExitCode.Failure, (await other.CliAsync("config", "import", file, "--yes")).Code);
        }
        Assert.Equal(imported.Id, Assert.Single(other.State().Registry.Read()).Id);
    }

    [Fact]
    public async Task State_of_another_version_stops_every_command_and_stays_unchanged()
    {
        var state = work.Approve(work.Project("alpha"));
        var version = Path.Combine(state.Home, "state.json");
        Assert.Contains("1", File.ReadAllText(version));
        File.WriteAllText(version, """{"schema":2}""");
        var before = Directory.EnumerateFiles(state.Home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        foreach (var command in new[] { "projects", "doctor", "up", "stop" })
        {
            var (code, output, error) = await work.CliAsync(command);
            Assert.NotEqual(ExitCode.Success, code);
            Assert.Contains("state version 2", output + error);
        }
        Assert.Equal(before, Directory.EnumerateFiles(state.Home, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes));
    }

    [Fact]
    public async Task Removing_a_project_purges_only_its_private_data()
    {
        var alpha = work.Project("alpha");
        await work.CliAsync("projects", "add", alpha, "--logs", "none");
        var state = work.State();
        var id = state.Registry.Read()[0];
        var data = state.ProjectDirectory(id.ProjectId);
        Assert.Equal(ExitCode.Rejected, (await work.CliAsync("projects", "remove", "alpha", "--purge")).Code);
        Assert.Equal(0, (await work.CliAsync("projects", "remove", "alpha", "--purge", "--yes")).Code);
        Assert.False(Directory.Exists(data));
        Assert.True(File.Exists(Path.Combine(alpha, "src", "main.cs")));
        Assert.Empty(state.Registry.Read());
    }

    [Fact]
    public async Task Hook_settings_are_previewed_idempotent_reversible_and_keep_other_settings()
    {
        var alpha = work.Project("alpha");
        Assert.Contains("project-not-found", (await work.CliAsync("hooks", "install", "claude", alpha)).Error);
        await work.CliAsync("projects", "add", alpha, "--logs", "none");
        var path = Path.Combine(alpha, ".claude", "settings.local.json");
        Assert.Contains("SessionEnd", (await work.CliAsync("hooks", "install", "claude", alpha)).Output);
        Assert.False(File.Exists(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string original = """{"permissions":{"allow":["Bash(ls)"]},"hooks":{"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"mine.sh"}]}]}}""";
        File.WriteAllText(path, original);
        // Unit level: the command line test host is not named atlas.
        var settings = JsonNode.Parse(original)!.AsObject();
        ClaudeHookSettings.Update(settings, true, "/opt/agentrunatlas", ["hook", "claude"]);
        var once = settings.ToJsonString();
        ClaudeHookSettings.Update(settings, true, "/opt/agentrunatlas", ["hook", "claude"]);
        Assert.Equal(once, settings.ToJsonString());
        Assert.Equal(2, settings["hooks"]!["PreToolUse"]!.AsArray().Count);
        Assert.Null(settings["hooks"]!["SessionEnd"]![0]!["hooks"]![0]!["async"]);
        ClaudeHookSettings.Update(settings, false, "/opt/agentrunatlas", []);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(original), settings));
        Assert.Equal(0, (await work.CliAsync("hooks", "install", "claude", alpha, "--apply")).Code);
        Assert.Contains("mine.sh", File.ReadAllText(path));
        File.WriteAllText(path, "{ broken");
        Assert.Contains("settings-invalid", (await work.CliAsync("hooks", "install", "claude", alpha, "--apply")).Error);
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    [Fact]
    public async Task An_event_stream_keeps_good_lines_and_reports_codes_for_bad_ones()
    {
        var alpha = work.Project("alpha");
        await work.CliAsync("projects", "add", alpha, "--logs", "none");
        string Event(int id, string kind = "session.resumed") => $$"""{"schema":1,"provider":"generic","session":"s","event":"{{id}}","kind":"{{kind}}"}""";
        var text = string.Join('\n', Event(1), "", "PRIVATE nonsense", Event(2), Event(1, "session.ended"), new string('x', 40_000), Event(3) + "\r", Event(4));
        var (code, output, error) = await work.CliInputAsync(text, "emit", "--stream", "--project", "alpha");
        Assert.Equal(ExitCode.Rejected, code);
        Assert.Contains("4 accepted, 3 rejected", output);
        Assert.Equal(["Rejected: invalid-json", "Rejected: conflicting-event", "Rejected: payload-too-large"], error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        Assert.Equal(0, (await work.CliInputAsync(text.Split('\n')[0], "emit", "--stream", "--project", "alpha")).Code);
        Assert.Contains("replayed", (await work.CliInputAsync(Event(1), "emit", "--project", "alpha")).Output);
    }

    [Fact]
    public async Task Herdr_receives_one_bounded_token_and_cannot_block()
    {
        if (OperatingSystem.IsWindows())
            return;
        var (log, slow) = (Path.Combine(work.Root, "calls"), Path.Combine(work.Root, "slow"));
        string Script(string name, string body)
        {
            var path = Path.Combine(work.Root, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return path;
        }
        await new HerdrReporter(Script("herdr", $"printf '%s\\n' \"$@\" >> '{log}'"), "w1-1").ReportAsync(new string('h', 200), TimeSpan.FromSeconds(2), default);
        var arguments = File.ReadAllLines(log);
        Assert.Equal(["pane", "report-metadata", "w1-1", "--source", "custom:agentrunatlas", "--token", "atlas=" + new string('h', 80), "--seq"], arguments[..8]);
        Assert.Equal(["--ttl-ms", "15000"], arguments[9..]);
        var hanging = new HerdrReporter(Script("hang", $"echo x >> '{slow}'; exec sleep 30"), "w1-1");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await hanging.ReportAsync("a", TimeSpan.FromSeconds(2), default);
        await hanging.ReportAsync("b", TimeSpan.FromSeconds(2), default);
        Assert.InRange(watch.Elapsed.TotalSeconds, 1, 10);
        Assert.Single(File.ReadAllLines(slow));
        await new HerdrReporter(Path.Combine(work.Root, "absent"), "w1-1").ReportAsync("a", TimeSpan.FromSeconds(2), default);
    }
    public void Dispose() => work.Dispose();
}
