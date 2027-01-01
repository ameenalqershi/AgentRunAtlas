using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentRunAtlas.Host.Tests;

public sealed class LocalSliceTests : IDisposable
{
    private readonly Workspace work = new();
    private static string Api(ProjectRegistration project, string path) => $"/api/v1/projects/{project.Id:D}/{path}";
    private static Task<ProjectSnapshotDto> Snapshot(HttpClient client, ProjectRegistration project, Func<ProjectSnapshotDto, bool> accept) =>
        Workspace.EventuallyAsync(async () => (await client.GetFromJsonAsync<ProjectSnapshotDto>(Api(project, "snapshot")))!, accept);

    [Fact]
    public async Task Provider_logs_reach_the_api_live_survive_a_restart_and_never_leave_private_text()
    {
        var (alpha, beta) = (work.Project("alpha"), work.Project("beta"));
        var (claude, codex) = (Guid.NewGuid(), Guid.NewGuid());
        work.Claude(alpha, claude, "user", "PRIVATE_PROMPT");
        work.Claude(alpha, claude, "assistant", new[] { Workspace.Use("call-private", "Edit", new { file_path = Path.Combine(alpha, "src", "main.cs"), new_string = "PRIVATE_EDIT" }) });
        work.Codex(beta, codex, ("event_msg", new { type = "task_started", turn_id = "t" }), ("response_item", new { type = "function_call", call_id = "c", name = "shell", arguments = "PRIVATE_ARGUMENT" }));
        var before = Tree(alpha);
        var state = work.Approve(alpha, beta);
        var projects = state.Registry.Read();
        long sequence;
        await using (var host = await AtlasHost.StartAsync(state, work.Options, 0))
        {
            using var client = Workspace.Client(host, state);
            var first = await Snapshot(client, projects[0], s => s.Sessions.Count == 1 && s.Sessions[0].RunningTools == 1);
            Assert.Equal(("claudeCode", "active", "current", "reported"), (first.Sessions[0].Provider, first.Sessions[0].Status, first.Sessions[0].Freshness, first.Sessions[0].Evidence));
            var second = await Snapshot(client, projects[1], s => s.Sessions.Count == 1 && s.Sessions[0].RunningTools == 1);
            Assert.Equal("codexCli", second.Sessions[0].Provider);
            // A session of one project is unknown to the other.
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Api(projects[1], "sessions/" + first.Sessions[0].Id))).StatusCode);

            await using var live = new HubConnectionBuilder().WithUrl(new Uri(host.Descriptor.Address, "/api/v1/live"), o =>
            {
                o.Headers["Authorization"] = client.DefaultRequestHeaders.Authorization!.ToString();
                o.Proxy = null;
            }).Build();
            var changes = new System.Collections.Concurrent.ConcurrentQueue<ProjectChange>();
            live.On<ProjectChange[]>("changed", batch => Array.ForEach(batch, changes.Enqueue));
            await live.StartAsync();
            work.Claude(alpha, claude, "user", new[] { Workspace.Result("call-private") });
            work.Claude(alpha, claude, "assistant", new[] { new { type = "text", text = "PRIVATE_ANSWER" } }, stop: "end_turn");
            var idle = await Snapshot(client, projects[0], s => s.Sessions[0].Status == "idle");
            await Workspace.EventuallyAsync(() => Task.FromResult(changes.ToArray()), c => c.Any(x => x.ProjectId == projects[0].Id.ToString("D") && x.Sequence == idle.Sequence));
            sequence = idle.Sequence;
            var page = (await client.GetFromJsonAsync<ActivityPageDto>(Api(projects[0], $"activity?after={first.Sequence}")))!;
            Assert.False(page.Reset);
            Assert.Equal(["toolCompleted", "turnStopped"], page.Items.Select(i => i.Signal));
            // The log names the tool only when the call starts.
            Assert.Equal("Edit", page.Items[0].Tool);
            var timeline = (await client.GetFromJsonAsync<TimelineDto>(Api(projects[0], "timeline?minutes=15")))!;
            var lane = Assert.Single(timeline.Lanes);
            Assert.Equal(first.Sessions[0].Id, lane.SessionId);
            var call = Assert.Single(lane.Spans, s => s.Kind == "tool");
            Assert.Equal(("Edit", "completed", true), (call.Tool, call.Status, call.EndedAt >= call.StartedAt));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Api(projects[0], "timeline?minutes=1441"))).StatusCode);

            var map = (await client.GetFromJsonAsync<ComponentMapDto>(Api(projects[0], "map")))!;
            var area = Assert.Single(map.Components, c => c.Id == "area:src");
            Assert.Equal(("inferred", 1, first.Sessions[0].Id), (area.Provenance, area.ReportedTouches, Assert.Single(area.Trail).SessionId));
            File.WriteAllText(Path.Combine(alpha, "src", "added.cs"), "// new");
            var files = await Workspace.EventuallyAsync(async () => (await client.GetFromJsonAsync<FilePageDto>(Api(projects[0], "files?prefix=src")))!, f => f.Entries.Any(e => e.Name == "added.cs" && e.ObservedChanges == 1));
            Assert.Equal(1, files.Entries.Single(e => e.Name == "main.cs").ReportedWrites);
            Assert.InRange(files.Entries[0].LastWriteAt!.Value, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddMinutes(1));
            File.Delete(Path.Combine(alpha, "src", "added.cs"));
            foreach (var path in new[] { "snapshot", "activity", "sessions/" + first.Sessions[0].Id, "export", "panel" })
            {
                var text = await client.GetStringAsync(Api(projects[0], path));
                Assert.DoesNotContain("PRIVATE_", text);
                Assert.DoesNotContain("call-private", text);
                Assert.DoesNotContain(claude.ToString("D"), text);
                Assert.DoesNotContain(work.Root, text);
            }
            Assert.DoesNotContain("main.cs", await client.GetStringAsync(Api(projects[0], "export")));
        }
        Assert.Null(state.RunningHost());
        Assert.Equal(before, Tree(alpha));
        await using (var host = await AtlasHost.StartAsync(state, work.Options, 0))
        {
            using var client = Workspace.Client(host, state);
            var again = await Snapshot(client, projects[0], s => s.Sessions.Count == 1 && s.Project.Sources.Any(x => x is { Source: "claude", State: "watching" }));
            await Task.Delay(300);
            Assert.Equal(sequence, (await client.GetFromJsonAsync<ProjectSnapshotDto>(Api(projects[0], "snapshot")))!.Sequence);
            Assert.Equal("idle", again.Sessions[0].Status);
        }
        foreach (var file in Directory.EnumerateFiles(work.Home, "*", SearchOption.AllDirectories).Where(f => f.Contains("sqlite")))
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            foreach (var secret in new[] { "PRIVATE_", "call-private", "main.cs", claude.ToString("D") })
                Assert.DoesNotContain(secret, text);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public async Task Sessions_started_below_a_project_belong_to_it_and_those_of_a_similar_neighbour_do_not()
    {
        var (app, neighbour) = (work.Project("app"), work.Project("app-web"));
        // Both directories get names that start with the name of `app`.
        work.Claude(Path.Combine(app, "src"), Guid.NewGuid(), "user", "x");
        work.Claude(neighbour, Guid.NewGuid(), "user", "x");
        var state = work.Approve(app);
        await using var host = await AtlasHost.StartAsync(state, work.Options, 0);
        using var client = Workspace.Client(host, state);
        var project = Assert.Single(state.Registry.Read());
        await Snapshot(client, project, s => s.Sessions.Count == 1);
        // A session can start below the project at any time.
        work.Claude(Path.Combine(app, "src", "late"), Guid.NewGuid(), "user", "x");
        await Snapshot(client, project, s => s.Sessions.Count == 2);
        await Task.Delay(400);
        var source = (await Snapshot(client, project, _ => true)).Project.Sources.Single(s => s.Source == "claude");
        Assert.Equal(("watching", 2), (source.State, source.Sessions));
    }

    private static string Tree(string root) => string.Join('\n', Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => p + "|" + (File.Exists(p) ? File.ReadAllText(p) + File.GetLastWriteTimeUtc(p).Ticks : "")));

    [Fact]
    public async Task Access_is_denied_without_a_scoped_unexpired_credential()
    {
        var (alpha, beta) = (work.Project("alpha"), work.Project("beta"));
        var state = work.Approve(alpha, beta);
        var projects = state.Registry.Read();
        await using var host = await AtlasHost.StartAsync(state, work.Options, 0);
        using var anonymous = Workspace.Client(host);
        using var owner = Workspace.Client(host, state);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.PostAsync("/control/stop", null)).StatusCode);
        foreach (var (name, value) in new[] { ("Origin", "http://attacker.example"), ("Origin", "null"), ("Host", "attacker.example") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status") { Headers = { { name, value } } };
            request.Headers.Authorization = owner.DefaultRequestHeaders.Authorization;
            Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(request)).StatusCode);
        }
        var launch = (await (await owner.PostAsync("/control/launch", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        var code = launch[(launch.IndexOf("#launch=", StringComparison.Ordinal) + 8)..];
        var redeemed = await anonymous.PostAsJsonAsync("/api/v1/auth/redeem", new { code });
        var token = (await redeemed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/auth/redeem", new { code })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/status?access_token=" + token)).StatusCode);
        using var browser = Workspace.Client(host);
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync("/control/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync(Api(projects[0], "events"), JsonContent.Create(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/api/v1/auth/renew", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/v1/status")).StatusCode);

        // An ingestion token cannot read, and cannot write to another project.
        var ingest = (await (await owner.PostAsync($"/control/token?project={projects[0].Id:D}", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var sender = Workspace.Client(host);
        sender.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ingest);
        object Event(string id, string kind) => new { schema = 1, provider = "generic", session = "s", @event = id, kind, turn = "t" };
        Assert.Equal(HttpStatusCode.Accepted, (await sender.PostAsJsonAsync(Api(projects[0], "events"), Event("1", "turn.started"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await sender.PostAsJsonAsync(Api(projects[0], "events"), Event("1", "turn.started"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await sender.PostAsJsonAsync(Api(projects[0], "events"), Event("1", "turn.failed"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sender.PostAsJsonAsync(Api(projects[0], "events"), new { schema = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await sender.PostAsJsonAsync(Api(projects[0], "events"), new { padding = new string('x', 9000) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await sender.PostAsJsonAsync(Api(projects[1], "events"), Event("1", "turn.started"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sender.GetAsync(Api(projects[0], "snapshot"))).StatusCode);
        await Snapshot(owner, projects[0], s => s.Sessions is [{ Provider: "generic", Status: "active" }]);
        Assert.Empty((await owner.GetFromJsonAsync<ProjectSnapshotDto>(Api(projects[1], "snapshot")))!.Sessions);
    }

    [Fact]
    public async Task Deleted_session_data_is_gone_and_stays_hidden_while_the_log_is_untouched()
    {
        var alpha = work.Project("alpha");
        var (gone, kept) = (Guid.NewGuid(), Guid.NewGuid());
        work.Claude(alpha, gone, "user", "one");
        work.Claude(alpha, kept, "user", "two");
        var state = work.Approve(alpha);
        var project = state.Registry.Read()[0];
        var log = Directory.EnumerateFiles(work.ClaudeRoot, gone.ToString("D") + "*", SearchOption.AllDirectories).Single();
        var original = File.ReadAllBytes(log);
        string id;
        await using (var host = await AtlasHost.StartAsync(state, work.Options, 0))
        {
            using var client = Workspace.Client(host, state);
            await Snapshot(client, project, s => s.Sessions.Count == 2);
            id = Providers.Claude.ClaudeSourceCatalog.SessionIdentity(state.DeviceId, project.ProjectId, gone, state.OwnerKey).SessionId.ToString();
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Api(project, "sessions/" + id))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(Api(project, "sessions/" + id))).StatusCode);
            work.Claude(alpha, gone, "assistant", "more", stop: "end_turn");
            await Task.Delay(500);
            Assert.DoesNotContain((await client.GetFromJsonAsync<ProjectSnapshotDto>(Api(project, "snapshot")))!.Sessions, s => s.Id == id);
        }
        Assert.Empty(Directory.EnumerateFiles(work.Home, $"*{id}*", SearchOption.AllDirectories));
        Assert.True(File.ReadAllBytes(log).AsSpan().StartsWith(original));
        await using (var host = await AtlasHost.StartAsync(state, work.Options, 0))
        {
            using var client = Workspace.Client(host, state);
            await Task.Delay(500);
            Assert.Single((await client.GetFromJsonAsync<ProjectSnapshotDto>(Api(project, "snapshot")))!.Sessions);
        }
    }

    [Fact]
    public async Task Old_logs_are_outside_retention_and_finished_history_is_not_shown_as_current()
    {
        var alpha = work.Project("alpha");
        var (ancient, yesterday) = (Guid.NewGuid(), Guid.NewGuid());
        work.Claude(alpha, ancient, "user", "one");
        work.Claude(alpha, yesterday, "user", "two");
        string Log(Guid id) => Directory.EnumerateFiles(work.ClaudeRoot, id.ToString("D") + "*", SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(Log(ancient), DateTime.UtcNow.AddDays(-40));
        File.SetLastWriteTimeUtc(Log(yesterday), DateTime.UtcNow.AddDays(-1));
        var state = work.Approve(alpha);
        await using var host = await AtlasHost.StartAsync(state, work.Options, 0);
        using var client = Workspace.Client(host, state);
        var snapshot = await Snapshot(client, state.Registry.Read()[0], s => s.Sessions.Count != 0);
        await Task.Delay(300);
        var session = Assert.Single(snapshot.Sessions);
        Assert.Equal(("unknown", "stale"), (session.Status, session.Freshness));
        Assert.InRange(session.LastActivityAt!.Value, DateTimeOffset.UtcNow.AddHours(-25), DateTimeOffset.UtcNow.AddHours(-23));
    }

    [Fact]
    public async Task Hooks_and_transcript_describe_one_session_and_report_attention_and_end()
    {
        var alpha = work.Project("alpha");
        var native = Guid.NewGuid();
        work.Claude(alpha, native, "user", "question");
        work.Claude(alpha, native, "assistant", new[] { Workspace.Use("toolu_1", "Bash") });
        var state = work.Approve(alpha);
        var project = state.Registry.Read()[0];
        string Hook(string name, object? extra = null)
        {
            var fields = JsonSerializer.SerializeToNode(extra ?? new { })!.AsObject();
            fields["session_id"] = native.ToString("D");
            fields["cwd"] = alpha;
            fields["hook_event_name"] = name;
            return fields.ToJsonString();
        }
        // Works before any host exists, and always stays silent.
        Assert.Equal((0, "", ""), await work.CliInputAsync(Hook("PreToolUse", new { tool_name = "Bash", tool_use_id = "toolu_1", tool_input = new { command = "PRIVATE" } }), "hook", "claude"));
        foreach (var invalid in new[] { "", "{", "[]", Hook("PreToolUse"), Hook("Unknown"), Hook("SessionEnd").Replace("alpha", "other") })
            Assert.Equal((0, "", ""), await work.CliInputAsync(invalid, "hook", "claude"));
        await using var host = await AtlasHost.StartAsync(state, work.Options, 0);
        using var client = Workspace.Client(host, state);
        var running = await Snapshot(client, project, s => s.Sessions is [{ RunningTools: 1 }]);
        Assert.False(running.Sessions[0].NeedsAttention);
        await work.CliInputAsync(Hook("Notification", new { notification_type = "permission_prompt", message = "PRIVATE" }), "hook", "claude");
        await Snapshot(client, project, s => s.Sessions[0].NeedsAttention);
        await work.CliInputAsync(Hook("SessionEnd", new { reason = "other" }), "hook", "claude");
        var ended = await Snapshot(client, project, s => s.Sessions[0].Status == "ended");
        Assert.False(ended.Sessions[0].NeedsAttention);
        Assert.Equal(0, ended.Sessions[0].RunningTools);
        Assert.Single(ended.Sessions);
    }
    public void Dispose() => work.Dispose();
}
