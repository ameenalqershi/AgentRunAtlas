using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security.Redaction;
namespace AgentRunAtlas.Providers.Claude.Tests;

/// <summary>Regressions for row shapes that the installed CLI writes between conversation rows.
/// Every value here is synthetic.</summary>
public sealed class NativeTranscriptTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-claude-native-").FullName;
    private readonly Guid provider = Guid.NewGuid();
    private readonly SessionKey scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.ClaudeCode, new(Guid.NewGuid()));
    private readonly AtlasId source = new(Guid.NewGuid());
    private readonly byte[] key = new byte[32];
    private ClaudeAdapter Adapter(AtlasId? generation = null) => new(scope, generation ?? source, provider, root, key);
    private byte[] Row(string type, object? content, string? stop = null, string? subtype = null) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type,
        subtype,
        sessionId = provider,
        uuid = Guid.NewGuid(),
        cwd = root,
        timestamp = "2026-12-01T00:00:00Z",
        message = new { content, stop_reason = stop }
    });
    private static object Use(string id, string name, object input) => new { type = "tool_use", id, name, input };

    [Theory]
    [InlineData("""{"type":"last-prompt","prompt":"SYNTHETIC-SECRET"}""")]
    [InlineData("""{"type":"file-history-snapshot","messageId":"m","snapshot":{}}""")]
    [InlineData("""{"type":"queue-operation","operation":"enqueue","sessionId":"other"}""")]
    [InlineData("""{"type":"attachment","uuid":"","cwd":"/elsewhere"}""")]
    [InlineData("""{"type":"summary","summary":"SYNTHETIC-SECRET"}""")]
    public void Bookkeeping_rows_are_ignored_without_ending_known_work(string json)
    {
        using var adapter = Adapter();
        adapter.Read(Row("assistant", new[] { Use("one", "Read", new { }) }));
        var ignored = adapter.Read(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.Equal(RowStatus.Ignored, ignored.Status);
        Assert.Empty(ignored.Effects);
        var done = adapter.Read(Row("user", new[] { new { type = "tool_result", tool_use_id = "one" } }));
        Assert.Equal(ClaudeEffectKind.ToolCompleted, Assert.Single(done.Effects).Kind);
    }

    [Fact]
    public void Repeated_turn_boundaries_report_one_end()
    {
        using var adapter = Adapter();
        adapter.Read(Row("user", "question"));
        Assert.Equal(ClaudeEffectKind.TurnEnded, Assert.Single(adapter.Read(Row("assistant", "a", stop: "end_turn")).Effects).Kind);
        Assert.Empty(adapter.Read(Row("assistant", "b", stop: "end_turn")).Effects);
        Assert.Empty(adapter.Read(Row("system", null, subtype: "turn_duration")).Effects);
    }

    [Fact]
    public void Tool_names_use_the_public_vocabulary_and_paths_stay_opaque()
    {
        using var adapter = Adapter();
        var file = Path.Combine(root, "src", "secret-name.cs");
        var effects = adapter.Read(Row("assistant", new[]
        {
            Use("1", "Edit", new { file_path = file }), Use("2", "mcp__private-server__lookup", new { }),
            Use("3", "CompanyInternalTool", new { }), Use("4", "Write", new { file_path = Path.Combine(root, "..", "outside.txt") }),
            Use("5", "Read", new { file_path = file })
        })).Effects;
        Assert.Equal(new[] { "Edit", "mcp", "other", "Write", "Read" }, effects.Select(e => e.Tool));
        using var identity = new ProjectPathIdentity(key, scope.DeviceId, scope.ProjectId, root);
        Assert.Equal(identity.Create("src/secret-name.cs"), Assert.Single(effects[0].Paths!));
        Assert.All(effects.Skip(1), e => Assert.Null(e.Paths));
        var json = JsonSerializer.Serialize(effects);
        Assert.DoesNotContain("secret-name", json);
        Assert.DoesNotContain("private-server", json);
        Assert.DoesNotContain("CompanyInternalTool", json);
    }

    [Fact]
    public void Call_identity_is_shared_by_generations_but_not_by_sessions()
    {
        var row = Row("assistant", new[] { Use("call", "Bash", new { }) });
        using var one = Adapter();
        using var two = Adapter(new(Guid.NewGuid()));
        var first = Assert.Single(one.Read(row).Effects);
        var second = Assert.Single(two.Read(row).Effects);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.CallId, second.CallId);
        Assert.Equal(first.CallId, ClaudeAdapter.CallIdentity(scope, "call", key));
        var other = new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, new(Guid.NewGuid()));
        Assert.NotEqual(first.CallId, ClaudeAdapter.CallIdentity(other, "call", key));
    }

    [Fact]
    public void Batch_commit_matches_row_commits_and_stops_at_capacity()
    {
        var rows = new[] { Row("user", "q"), Row("assistant", new[] { Use("x", "Bash", new { }) }),
            Row("user", new[] { new { type = "tool_result", tool_use_id = "x" } }), Row("assistant", "done", stop: "end_turn") };
        var entries = new List<ClaudeJournalEntry>();
        long at = 0;
        foreach (var row in rows)
            entries.Add(new(at, at += row.Length + 1, row));
        entries.Add(new(at, at + 40, default, ClaudeGapKind.InvalidJson));
        ClaudeJournal Open(string name, int budget = 100) => new(Path.Combine(root, name), scope, source, provider, root, key, recordBudget: budget);
        using var single = Open("single.sqlite");
        using var batch = Open("batch.sqlite");
        foreach (var e in entries.Take(4))
            single.Append(e.Start, e.End, e.Row);
        single.AppendGap(at, at + 40, ClaudeGapKind.InvalidJson);
        Assert.Equal(at + 40, batch.AppendBatch(entries).Cursor);
        Assert.Equal(JsonSerializer.Serialize(single.ReadCommitted(0)), JsonSerializer.Serialize(batch.ReadCommitted(0)));
        Assert.Equal(JournalStatus.Replayed, batch.AppendBatch(entries).Status);
        Assert.Throws<ArgumentException>(() => batch.AppendBatch([entries[0], entries[2]]));
        using var small = Open("small.sqlite", 2);
        var full = small.AppendBatch(entries);
        Assert.Equal(JournalStatus.Capacity, full.Status);
        Assert.Equal(entries[1].End, full.Cursor);
        Assert.Equal(2, small.ReadCommitted(0).Records.Count);
    }
    public void Dispose() => Directory.Delete(root, true);
}
