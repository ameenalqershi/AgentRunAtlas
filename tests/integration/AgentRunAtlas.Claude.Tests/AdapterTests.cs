using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
namespace AgentRunAtlas.Providers.Claude.Tests;

public sealed class AdapterTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-claude-").FullName;
    private readonly Guid provider = Guid.NewGuid();
    private readonly SessionKey scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.ClaudeCode, new(Guid.NewGuid()));
    private readonly AtlasId source = new(Guid.NewGuid());
    private readonly byte[] key = new byte[32];
    private ClaudeAdapter Adapter() => new(scope, source, provider, root, key);
    private byte[] Row(string type, object? content = null, object? result = null, string? cwd = null, Guid? id = null,
        string? error = null, string? stop = null, string? subtype = null, bool side = false, Guid? session = null, string? timestamp = "2026-01-01T00:00:00.000Z")
        => JsonSerializer.SerializeToUtf8Bytes(new
        {
            type,
            sessionId = session ?? provider,
            uuid = id ?? Guid.NewGuid(),
            cwd = cwd ?? root,
            timestamp,
            isSidechain = side,
            error,
            subtype,
            message = new { content, stop_reason = stop },
            toolUseResult = result
        });
    private static object Call(string id, string name) => new { type = "tool_use", id, name, input = new { prompt = "SYNTHETIC-SECRET", command = "SYNTHETIC-SECRET" } };
    private static object Result(string id, bool failed = false) => new { type = "tool_result", tool_use_id = id, is_error = failed, content = "SYNTHETIC-SECRET" };
    [Fact]
    public void MultiToolCorrelationAndPrivacy()
    {
        using var a = Adapter();
        var first = a.Read(Row("assistant", new[] { Call("call-one", "Read"), Call("call-two", "Write") }));
        Assert.Equal(RowStatus.Accepted, first.Status);
        Assert.Equal(2, first.Effects.Count);
        var end = a.Read(Row("user", new[] { Result("call-two", true), Result("call-one") }));
        Assert.Equal(new[] { ClaudeEffectKind.ToolFailed, ClaudeEffectKind.ToolCompleted }, end.Effects.Select(e => e.Kind));
        Assert.Equal(first.Effects[1].CallId, end.Effects[0].CallId);
        Assert.Equal(first.Effects[0].CallId, end.Effects[1].CallId);
        var json = JsonSerializer.Serialize(new[] { first, end });
        Assert.DoesNotContain("SYNTHETIC-SECRET", json);
        Assert.DoesNotContain("call-one", json);
        Assert.DoesNotContain(root, json);
        Assert.Empty(a.Read(Row("assistant", new[] { Call("call-one", "Read") })).Effects);
        Assert.Empty(a.Read(Row("user", new[] { Result("unknown") })).Effects);
    }
    [Fact]
    public void ReplayedRowIsStableAndScoped()
    {
        var bytes = Row("assistant", new[] { Call("call-one", "Read") });
        using var one = Adapter();
        using var two = Adapter();
        var first = one.Read(bytes);
        Assert.Equal(RowStatus.Duplicate, one.Read(bytes).Status);
        Assert.Equal(first.Effects, two.Read(bytes).Effects);
        using var foreign = new ClaudeAdapter(new(scope.DeviceId, new(Guid.NewGuid()), scope.Provider, scope.SessionId), source, provider, root, key);
        Assert.NotEqual(first.Effects[0].Id, foreign.Read(bytes).Effects[0].Id);
        Assert.Equal(RowStatus.Rejected, one.Read(Row("user", "text", session: Guid.NewGuid())).Status);
        var left = one.Read(Row("user", "text", cwd: root + "-other"));
        Assert.Equal(RowStatus.Accepted, left.Status);
        Assert.Equal(new[] { ClaudeEffectKind.ToolAbandoned, ClaudeEffectKind.ScopeUnavailable }, left.Effects.Select(x => x.Kind));
        Assert.All(left.Effects, x => Assert.Null(x.At));
        Assert.Equal(RowStatus.Ignored, one.Read(Row("user", "text", cwd: root + "-other")).Status);
        Assert.Equal(RowStatus.Accepted, one.Read(Row("user", "text", cwd: Path.Combine(root, "src"))).Status);
        Assert.Equal(RowStatus.Ignored, one.Read(Row("user", "text", side: true)).Status);
    }
    [Fact]
    public void AuthenticationFailureEndsTurnAndAbandonsOutstandingCalls()
    {
        using var a = Adapter();
        Assert.Equal(ClaudeEffectKind.TurnStarted, Assert.Single(a.Read(Row("user", "SYNTHETIC-SECRET")).Effects).Kind);
        a.Read(Row("assistant", new[] { Call("call-one", "Write") }));
        var failed = a.Read(Row("assistant", error: "authentication_failed"));
        Assert.Equal(new[] { ClaudeEffectKind.ToolAbandoned, ClaudeEffectKind.AuthenticationFailed }, failed.Effects.Select(e => e.Kind));
        Assert.Empty(a.Read(Row("user", new[] { Result("call-one") })).Effects);
        Assert.Equal(ClaudeEffectKind.TurnStarted, Assert.Single(a.Read(Row("user", "resume")).Effects).Kind);
        Assert.Equal(ClaudeEffectKind.TurnEnded, Assert.Single(a.Read(Row("system", subtype: "turn_duration")).Effects).Kind);
    }
    [Theory]
    [InlineData("async_launched", false, ClaudeEffectKind.SubagentDetached)]
    [InlineData("teammate_spawned", false, ClaudeEffectKind.SubagentDetached)]
    [InlineData("completed", false, ClaudeEffectKind.SubagentEnded)]
    [InlineData("async_launched", true, ClaudeEffectKind.SubagentEnded)]
    public void DetachedSubagentIsNotEnded(string status, bool error, ClaudeEffectKind expected)
    {
        using var a = Adapter();
        var started = a.Read(Row("assistant", new[] { Call("agent", "Agent") }));
        Assert.Equal(ClaudeEffectKind.SubagentStarted, started.Effects[1].Kind);
        var end = a.Read(Row("user", new[] { Result("agent", error) }, new { status }));
        Assert.Equal(expected, end.Effects[1].Kind);
    }
    [Fact]
    public void TaskProposalAndUnconfirmedResponseDoNotReportCompletion()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("task1", "TaskUpdate") }));
        Assert.Single(a.Read(Row("user", new[] { Result("task1") })).Effects);
        a.Read(Row("assistant", new[] { Call("task2", "TaskUpdate") }));
        var failed = a.Read(Row("user", new[] { Result("task2") }, new { success = false, task = new { id = "private-id", status = "completed" } }));
        Assert.Equal(ClaudeEffectKind.ToolFailed, Assert.Single(failed.Effects).Kind);
        a.Read(Row("assistant", new[] { Call("task3", "TaskUpdate") }));
        var reported = a.Read(Row("user", new[] { Result("task3") }, new { task = new { id = "private-id", status = "completed", subject = "SYNTHETIC-SECRET" } }));
        Assert.Equal(ClaudeEffectKind.TaskReported, reported.Effects[1].Kind);
        Assert.Equal(ClaudeTaskStatus.Completed, reported.Effects[1].TaskStatus);
        Assert.DoesNotContain("private-id", JsonSerializer.Serialize(reported));
        Assert.DoesNotContain("SYNTHETIC-SECRET", JsonSerializer.Serialize(reported));
    }
    [Fact]
    public void InvalidRowsDoNotPartiallyMutatePendingState()
    {
        using var a = Adapter();
        var bad = a.Read(Row("assistant", new[] { Call("valid", "Read"), Call("", "Read") }));
        Assert.Equal(RowStatus.Rejected, bad.Status);
        Assert.Empty(a.Read(Row("user", new[] { Result("valid") })).Effects);
        Assert.Equal(RowStatus.Rejected, a.Read(Encoding.UTF8.GetBytes("{\"type\":\"a\",\"type\":\"b\"}")).Status);
        Assert.Equal(RowStatus.Rejected, a.Read(Encoding.UTF8.GetBytes("{")).Status);
        Assert.Equal(RowStatus.Rejected, a.Read(new byte[ClaudeAdapter.MaxRowBytes + 1]).Status);
        Assert.Equal("block-limit", a.Read(Row("assistant", Enumerable.Range(0, 129).Select(i => Call(i.ToString(), "Read")).ToArray())).Diagnostic);
    }
    [Fact]
    public void BoundedPendingDoesNotDiscardUnresolvedCalls()
    {
        using var a = Adapter();
        for (int i = 0; i < 2; i++)
            Assert.Equal(128, a.Read(Row("assistant", Enumerable.Range(i * 128, 128).Select(j => Call(j.ToString(), "Read")).ToArray())).Effects.Count);
        Assert.Equal(RowStatus.Capacity, a.Read(Row("assistant", new[] { Call("overflow", "Read") })).Status);
        Assert.Equal(257, a.Read(Row("system", subtype: "turn_duration")).Effects.Count);
        Assert.Single(a.Read(Row("assistant", new[] { Call("overflow", "Read") })).Effects);
    }
    [Fact]
    public void ExplicitControlMarkersAndUnknownTimestamp()
    {
        using var a = Adapter();
        Assert.Empty(a.Read(Row("user", "<local-command-stdout>fixture")).Effects);
        Assert.Empty(a.Read(Row("user", "<task-notification>fixture")).Effects);
        Assert.Equal(ClaudeEffectKind.Interrupted, Assert.Single(a.Read(Row("user", "[Request interrupted by user]")).Effects).Kind);
        Assert.Null(Assert.Single(a.Read(Row("user", "next", timestamp: "invalid")).Effects).At);
        Assert.NotNull(Assert.Single(a.Read(Row("user", "next")).Effects).At);
        Assert.Equal(RowStatus.Ignored, a.Read(Row("other")).Status);
    }
    [Fact]
    public void StructuredListIsAtomicAndUnconfirmedOrPartialListDoesNotReplace()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("list1", "TaskList") }));
        var list = a.Read(Row("user", new[] { Result("list1") }, new
        {
            tasks = new[]{
            new{id=1,status="pending"},new{id=2,status="completed"}}
        }));
        Assert.Equal(new[] { ClaudeEffectKind.ToolCompleted, ClaudeEffectKind.TaskSnapshot, ClaudeEffectKind.TaskReported, ClaudeEffectKind.TaskReported },
            list.Effects.Select(x => x.Kind));
        a.Read(Row("assistant", new[] { Call("list2", "TaskList") }));
        var bad = a.Read(Row("user", new[] { Result("list2") }, new { tasks = new[] { new { id = "x", status = "completed" }, new { id = "x", status = "pending" } } }));
        Assert.Single(bad.Effects);
        a.Read(Row("assistant", new[] { new { type = "tool_use", id = "todo", name = "TodoWrite", input = new { merge = true } } }));
        Assert.Single(a.Read(Row("user", new[] { Result("todo") }, new { newTodos = Array.Empty<object>() })).Effects);
        a.Read(Row("assistant", new[] { Call("empty", "TaskList") }));
        Assert.Equal(ClaudeEffectKind.TaskSnapshot, a.Read(Row("user", new[] { Result("empty") }, new { tasks = Array.Empty<object>() })).Effects[1].Kind);
    }
    [Fact]
    public void TaskAcknowledgementMustMatchRequestedTaskAndWrappedJsonIsSupported()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { new { type = "tool_use", id = "u1", name = "TaskUpdate", input = new { taskId = "one", status = "completed" } } }));
        var mismatch = a.Read(Row("user", new[] { Result("u1") }, new { success = true, taskId = "two", statusChange = new { to = "completed" } }));
        Assert.Single(mismatch.Effects);
        a.Read(Row("assistant", new[] { new { type = "tool_use", id = "u2", name = "TaskUpdate", input = new { taskId = "one" } } }));
        var ok = a.Read(Row("user", new[] { Result("u2") }, new { success = true, taskId = "one", statusChange = new { to = "in_progress" } }));
        Assert.Equal(ClaudeTaskStatus.InProgress, ok.Effects[1].TaskStatus);
        a.Read(Row("assistant", new[] { Call("get", "TaskGet") }));
        var wrapped = a.Read(Row("user", new[]{new{type="tool_result",tool_use_id="get",content=new[]{
            new{type="text",text="{\"task\":{\"id\":\"one\",\"status\":\"completed\"}}"}}}}));
        Assert.Equal(ok.Effects[1].TaskId, wrapped.Effects[1].TaskId);
        Assert.Equal(ClaudeTaskStatus.Completed, wrapped.Effects[1].TaskStatus);
    }
    [Fact]
    public void DetachedNotificationMustMatchKnownCallAndUnknownResultIsNotCompletion()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("agent", "Agent") }));
        var launched = a.Read(Row("user", new[] { Result("agent") }, new { status = "async_launched" }));
        string Notification(string id) => "<task-notification><tool-use-id>" + id + "</tool-use-id><status>completed</status></task-notification>";
        Assert.Empty(a.Read(Row("user", Notification("other"))).Effects);
        var ended = Assert.Single(a.Read(Row("user", Notification("agent"))).Effects);
        Assert.Equal(ClaudeEffectKind.SubagentEnded, ended.Kind);
        Assert.Equal(launched.Effects[1].CallId, ended.CallId);
        Assert.Empty(a.Read(Row("user", Notification("agent"))).Effects);
        a.Read(Row("assistant", new[] { Call("unknown", "Agent") }));
        Assert.Equal(ClaudeEffectKind.SubagentUnknown, a.Read(Row("user", new[] { Result("unknown") })).Effects[1].Kind);
    }
    [Fact]
    public void RowWindowIsBoundedAndASessionNeverStops()
    {
        using var a = Adapter();
        var first = Row("user", "one");
        var original = a.Read(first);
        Assert.Equal(RowStatus.Duplicate, a.Read(first).Status);
        byte[] last = [];
        for (int i = 0; i < ClaudeAdapter.MaxSeen * 2; i++)
            Assert.Equal(RowStatus.Accepted, a.Read(last = Row("user", "fixture")).Status);
        Assert.Equal(RowStatus.Duplicate, a.Read(last).Status);
        // Outside the window a repeat keeps the same identity, so the store still discards it.
        Assert.Equal(original.Effects.Select(e => e.Id), a.Read(first).Effects.Select(e => e.Id));
    }
    [Fact]
    public void WrappedFailureCannotBecomeSuccessfulToolOrTask()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("u", "TaskUpdate") }));
        var failure = a.Read(Row("user", new[]{new{type="tool_result",tool_use_id="u",
            content="{\"success\":false,\"task\":{\"id\":\"one\",\"status\":\"completed\"}}"}}));
        Assert.Equal(ClaudeEffectKind.ToolFailed, Assert.Single(failure.Effects).Kind);
    }
    [Fact]
    public void NestedAndConflictingNotificationsDoNotEndDetachedWork()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("agent", "Agent") }));
        a.Read(Row("user", new[] { Result("agent") }, new { status = "async_launched" }));
        Assert.Empty(a.Read(Row("user", "<task-notification><tool-use-id>agent</tool-use-id><summary><status>completed</status></summary></task-notification>")).Effects);
        Assert.Empty(a.Read(Row("user", "<task-notification><tool-use-id>agent</tool-use-id><status>running</status><status>completed</status></task-notification>")).Effects);
        Assert.Empty(a.Read(Row("user", "<task-notification><tool-use-id>agent</tool-use-id><status>completed</status><broken></task-notification>")).Effects);
        Assert.Equal(ClaudeEffectKind.SubagentEnded, Assert.Single(a.Read(Row("user",
            "<task-notification><tool-use-id>agent</tool-use-id><status>completed</status></task-notification>")).Effects).Kind);
    }
    [Fact]
    public void InvalidEncodingAndNestedDuplicatePropertiesRejectEvenIgnoredPayloads()
    {
        using var a = Adapter();
        var bytes = Row("user", "SYNTHETIC-SECRET");
        int at = Array.IndexOf(bytes, (byte)'S');
        bytes[at] = 0xff;
        Assert.Equal(RowStatus.Rejected, a.Read(bytes).Status);
        Assert.Equal(RowStatus.Rejected, a.Read(Encoding.UTF8.GetBytes("{\"ignored\":{\"x\":1,\"x\":2}}")).Status);
        Assert.Equal(RowStatus.Rejected, a.Read(Encoding.UTF8.GetBytes("[]")).Status);
    }
    [Fact]
    public void ScopeDepartureInvalidatesDetachedWorkWithoutFalseCompletion()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("agent", "Agent") }));
        var launched = a.Read(Row("user", new[] { Result("agent") }, new { status = "async_launched" }));
        var left = a.Read(Row("user", "SYNTHETIC-SECRET", cwd: root + "-foreign"));
        Assert.Equal(new[] { ClaudeEffectKind.SubagentUnknown, ClaudeEffectKind.ScopeUnavailable }, left.Effects.Select(x => x.Kind));
        Assert.Equal(launched.Effects[1].CallId, left.Effects[0].CallId);
        Assert.DoesNotContain("SYNTHETIC-SECRET", JsonSerializer.Serialize(left));
        Assert.Empty(a.Read(Row("user", "<task-notification><tool-use-id>agent</tool-use-id><status>completed</status></task-notification>")).Effects);
        Assert.Equal(ClaudeEffectKind.TurnStarted, Assert.Single(a.Read(Row("user", "resume")).Effects).Kind);
    }
    public void Dispose() => Directory.Delete(root, true);
}
