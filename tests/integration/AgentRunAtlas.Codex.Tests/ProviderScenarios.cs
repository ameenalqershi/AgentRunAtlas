using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Codex;

namespace AgentRunAtlas.Codex.Tests;

public sealed partial class ProviderScenarios : IDisposable
{
    private readonly string directory;
    private readonly AtlasId device = new(Guid.NewGuid()), project = new(Guid.NewGuid()), generation = new(Guid.NewGuid());
    private readonly Guid thread = Guid.NewGuid();
    private readonly byte[] key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    public ProviderScenarios()
    {
        var path = Directory.CreateTempSubdirectory("atlas-codex-").FullName;
        // Darwin's /var alias is a symlink; authorize the physical fixture root.
        directory = OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + path : path;
    }
    private CodexAdapter Adapter() => new(device, project, thread, directory, key);
    private byte[] Meta(Guid? id = null) => Row("session_meta", new { id = id ?? thread, cwd = directory });
    private static byte[] Row(string type, object payload) => JsonSerializer.SerializeToUtf8Bytes(new
    { timestamp = "2026-12-12T12:00:00Z", type, payload });

    [Fact]
    public void Tool_failure_patch_and_interruption_remain_reported_metadata()
    {
        using var adapter = Adapter();
        Assert.Equal(CodexEffectKind.SessionStarted, Assert.Single(adapter.Read(Meta(), generation, 0).Effects).Kind);
        adapter.Read(Row("event_msg", new { type = "task_started", turn_id = "turn-one" }), generation, 100);
        adapter.Read(Row("response_item", new { type = "function_call", call_id = "call-one", name = "exec_command", arguments = "PRIVATE_ARGUMENT" }), generation, 200);
        var unknown = adapter.Read(Row("response_item", new { type = "function_call_output", call_id = "call-one", output = "PRIVATE_OUTPUT success" }), generation, 300);
        Assert.Equal(CodexEffectKind.ToolOutcomeUnknown, Assert.Single(unknown.Effects).Kind);
        var failed = adapter.Read(Row("event_msg", new { type = "exec_command_end", call_id = "call-one", turn_id = "turn-one", exit_code = 1, status = "completed", aggregated_output = "PRIVATE_OUTPUT" }), generation, 400);
        Assert.Equal(CodexEffectKind.ToolFailed, Assert.Single(failed.Effects).Kind);
        adapter.Read(Row("event_msg", new { type = "patch_apply_begin", call_id = "patch-one", turn_id = "turn-one", changes = new { secret = "PRIVATE_PATCH" } }), generation, 500);
        var patch = adapter.Read(Row("event_msg", new { type = "patch_apply_end", call_id = "patch-one", success = false, status = "completed" }), generation, 600);
        Assert.Equal(CodexEffectKind.PatchFailed, Assert.Single(patch.Effects).Kind);
        adapter.Read(Row("response_item", new { type = "function_call", call_id = "pending", name = "exec_command" }), generation, 700);
        var interrupted = adapter.Read(Row("event_msg", new { type = "turn_aborted", turn_id = "turn-one", reason = "interrupted" }), generation, 800);
        Assert.Equal(new[] { CodexEffectKind.ToolOutcomeUnknown, CodexEffectKind.TurnInterrupted }, interrupted.Effects.Select(x => x.Kind));
        Assert.All(interrupted.Effects, x => Assert.Equal(EvidenceKind.Reported, x.Evidence));
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(new[] { unknown, failed, patch, interrupted }));
    }

    [Fact]
    public void Parent_identity_is_stable_but_fork_and_foreign_project_are_separate()
    {
        using var adapter = Adapter();
        var parent = Guid.NewGuid();
        var fork = Guid.NewGuid();
        var row = Row("session_meta", new
        {
            id = thread,
            cwd = directory,
            forked_from_id = fork,
            source = new { subagent = new { thread_spawn = new { parent_thread_id = parent, depth = 1 } } }
        });
        var effect = Assert.Single(adapter.Read(row, generation, 0).Effects);
        using var parentAdapter = new CodexAdapter(device, project, parent, directory, key);
        Assert.Equal(parentAdapter.Session.SessionId, effect.ParentSessionId);
        Assert.NotEqual(effect.ParentSessionId, effect.ForkedFromSessionId);
        using var other = new CodexAdapter(device, new(Guid.NewGuid()), parent, directory, key);
        Assert.NotEqual(other.Session.SessionId, effect.ParentSessionId);
        Assert.Equal(CodexRowStatus.Rejected, adapter.Read(Meta(Guid.NewGuid()), generation, 10).Status);
        Assert.Equal(CodexEffectKind.ScopeUnavailable, Assert.Single(adapter.Read(Row("turn_context", new { cwd = Path.GetPathRoot(directory), turn_id = "foreign" }), generation, 20).Effects).Kind);
        Assert.Equal(CodexRowStatus.Ignored, adapter.Read(Row("event_msg", new { type = "task_complete", turn_id = "foreign" }), generation, 30).Status);
        parentAdapter.Read(Row("session_meta", new { id = parent, cwd = directory }), generation, 0);
        Assert.Equal(CodexEffectKind.Unknown,
            Assert.Single(parentAdapter.Read(Row("future_schema", new { private_data = "PRIVATE_UNKNOWN" }), generation, 100).Effects).Kind);
    }

    [Fact]
    public void Discovery_resumes_same_thread_across_dates_and_rejects_replaced_file()
    {
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);
        string Write(int day)
        {
            var folder = Path.Combine(sessions, "2026", "12", day.ToString("D2"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, $"rollout-2026-12-{day:D2}T12-00-00-{Guid.NewGuid():D}.jsonl");
            File.WriteAllBytes(file, [.. Meta(), (byte)'\n']);
            return file;
        }
        var one = Write(11);
        _ = Write(12);
        using var catalog = new CodexSourceCatalog(sessions, directory, device, project, key);
        var discovered = catalog.Discover(new(2026, 12, 11), new(2026, 12, 12));
        Assert.True(discovered.Complete);
        Assert.Equal(2, discovered.Sources.Count);
        Assert.Single(discovered.Sources.Select(x => x.Session).Distinct());
        foreach (var source in discovered.Sources)
        { using var stream = catalog.OpenRead(source.Generation); Assert.Equal(0, stream.Position); }
        File.Move(one, one + ".old");
        File.WriteAllBytes(one, [.. Meta(), (byte)'\n']);
        var failures = 0;
        foreach (var source in discovered.Sources)
            try
            { using var stream = catalog.OpenRead(source.Generation); }
            catch (UnauthorizedAccessException) { failures++; }
        Assert.Equal(1, failures);
        var bounded = catalog.Discover(new(2026, 12, 11), new(2026, 12, 12), sourceBudget: 1);
        Assert.False(bounded.Complete);
        Assert.Single(bounded.Sources);
    }

    public void Dispose() => Directory.Delete(directory, true);
}
