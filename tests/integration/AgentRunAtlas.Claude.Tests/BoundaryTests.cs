using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
namespace AgentRunAtlas.Providers.Claude.Tests;

public sealed class BoundaryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-claude-boundary-").FullName;
    private readonly Guid provider = Guid.NewGuid();
    private readonly SessionKey scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.ClaudeCode, new(Guid.NewGuid()));
    private readonly AtlasId source = new(Guid.NewGuid());
    private readonly byte[] key = new byte[32];
    private ClaudeAdapter Adapter() => new(scope, source, provider, root, key);
    private byte[] Row(string type, object? content = null, object? result = null, string? cwd = null, Guid? id = null,
        string? apiError = null, string? stop = null, bool meta = false, bool compact = false, string? timestamp = "2026-01-01T00:00:00Z")
        => JsonSerializer.SerializeToUtf8Bytes(new
        {
            type,
            sessionId = provider,
            uuid = id ?? Guid.NewGuid(),
            cwd = cwd ?? root,
            timestamp,
            isMeta = meta,
            isCompactSummary = compact,
            apiError,
            message = new { content, stop_reason = stop },
            toolUseResult = result
        });
    private static object Call(string id, string name = "Read") => new { type = "tool_use", id, name };
    private static object Finish(string id, object? content = null) => new { type = "tool_result", tool_use_id = id, content };

    [Fact]
    public void InvalidConstructionAndDisposedAdaptersRejectOperations()
    {
        Assert.Throws<ArgumentException>(() => new ClaudeAdapter(scope, source, Guid.Empty, root, key));
        Assert.Throws<ArgumentException>(() => new ClaudeAdapter(scope, source, provider, root, new byte[31]));
        Assert.Throws<ArgumentException>(() => new ClaudeAdapter(scope, source, provider, "relative", key));
        using var adapter = Adapter();
        adapter.Dispose();
        Assert.Throws<ObjectDisposedException>(() => adapter.Read(Row("user", "text")));
    }

    [Fact]
    public void AuxiliaryRowsAndInvalidIdentityAreExplicit()
    {
        using var a = Adapter();
        Assert.Equal("auxiliary-row", a.Read(Row("user", "text", meta: true)).Diagnostic);
        Assert.Equal("auxiliary-row", a.Read(Row("user", "text", compact: true)).Diagnostic);
        Assert.Equal("missing-record-id", a.Read(Row("user", "text", id: Guid.Empty)).Diagnostic);
        Assert.Equal("cwd-scope", a.Read(Row("user", "text", cwd: "relative")).Diagnostic);
        Assert.Equal("cwd-scope", a.Read(Row("user", "text", cwd: new string('a', 4097))).Diagnostic);
        Assert.Equal("cwd-scope", a.Read(Row("user", "text", cwd: Path.Combine(root, "..\0outside"))).Diagnostic);
        Assert.Equal("invalid-block", a.Read(Row("assistant", new[] { 42 })).Diagnostic);
        Assert.Equal("invalid-result", a.Read(Row("user", new[] { Finish("") })).Diagnostic);
        Assert.Empty(a.Read(Row("user")).Effects);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-01-01T00:00:00")]
    [InlineData("0001-01-01T00:00:00Z")]
    public void MissingOrUnqualifiedTimeDoesNotInventTimestamp(string? stamp)
    {
        using var a = Adapter();
        Assert.Null(Assert.Single(a.Read(Row("user", "text", timestamp: stamp)).Effects).At);
    }

    [Fact]
    public void NumericOffsetAndTurnBoundaryAreNormalized()
    {
        using var a = Adapter();
        var started = a.Read(Row("assistant", new[] { Call("one") }, timestamp: "2026-01-01T03:00:00+03:00"));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddYears(56), started.Effects[0].At);
        var ended = a.Read(Row("assistant", new[] { new { type = "text", text = "answer" } }, stop: "end_turn"));
        Assert.Equal(new[] { ClaudeEffectKind.ToolAbandoned, ClaudeEffectKind.TurnEnded }, ended.Effects.Select(x => x.Kind));
        Assert.Equal(ClaudeEffectKind.AuthenticationFailed, Assert.Single(a.Read(Row("assistant", apiError: "authentication_failed")).Effects).Kind);
        Assert.Empty(a.Read(Row("user", new[] { new { type = "text", text = "<command-name>fixture" } })).Effects);
        Assert.Empty(a.Read(Row("user", "<command-message>fixture")).Effects);
    }

    [Fact]
    public void DuplicateCallsWithinSingleRecordDoNotCreateDuplicateEffects()
    {
        using var a = Adapter();
        Assert.Single(a.Read(Row("assistant", new[] { Call("same"), Call("same") })).Effects);
        Assert.Single(a.Read(Row("user", new[] { Finish("same"), Finish("same") })).Effects);
    }

    [Fact]
    public void CallWindowForgetsOnlyOldSettledCalls()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("child", "Agent") }));
        for (int i = 0; i < ClaudeAdapter.MaxSeen / 128 + 1; i++)
        {
            var calls = Enumerable.Range(i * 128, 128).Select(j => Call(j.ToString())).ToArray();
            Assert.Equal(128, a.Read(Row("assistant", calls)).Effects.Count);
            a.Read(Row("user", Enumerable.Range(i * 128, 128).Select(j => Finish(j.ToString())).ToArray()));
        }
        // The open call is older than the whole window and still completes once.
        Assert.Empty(a.Read(Row("assistant", new[] { Call("child", "Agent"), Call((ClaudeAdapter.MaxSeen + 1).ToString()) })).Effects);
        Assert.NotEmpty(a.Read(Row("user", new[] { Finish("child") })).Effects);
        Assert.Empty(a.Read(Row("user", new[] { Finish("child") })).Effects);
        using var restored = Adapter();
        restored.RestoreState(a.CaptureState());
        Assert.Equal(a.CaptureState(), restored.CaptureState());
    }

    [Fact]
    public void DetachedCapacityKeepsPendingCallUntilARealSlotIsFreed()
    {
        using var a = Adapter();
        for (int i = 0; i < ClaudeAdapter.MaxPending; i++)
        {
            a.Read(Row("assistant", new[] { Call("agent-" + i, "Agent") }));
            Assert.Equal(ClaudeEffectKind.SubagentDetached, a.Read(Row("user", new[] { Finish("agent-" + i) }, new { status = "async_launched" })).Effects[1].Kind);
        }
        a.Read(Row("assistant", new[] { Call("extra", "Agent") }));
        var completion = Row("user", new[] { Finish("extra") }, new { status = "async_launched" });
        Assert.Equal("detached-limit", a.Read(completion).Diagnostic);
        var ended = a.Read(Row("user", "<task-notification><tool-use-id>agent-0</tool-use-id><status>completed</status></task-notification>"));
        Assert.Equal(ClaudeEffectKind.SubagentEnded, Assert.Single(ended.Effects).Kind);
        Assert.Equal(ClaudeEffectKind.SubagentDetached, a.Read(completion).Effects[1].Kind);
    }

    [Theory]
    [InlineData("is_error")]
    [InlineData("isError")]
    [InlineData("error")]
    public void FailureFieldsNeverPublishTaskCompletion(string name)
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("one", "TaskCreate") }));
        var result = new Dictionary<string, object> { { name, true }, { "task", new { id = "one", status = "completed" } } };
        Assert.Equal(ClaudeEffectKind.ToolFailed, Assert.Single(a.Read(Row("user", new[] { Finish("one") }, result)).Effects).Kind);
    }

    [Fact]
    public void MalformedWrappedResultIsRejectedWithoutLosingPendingCorrelation()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("one", "TaskGet") }));
        Assert.Equal("invalid-result", a.Read(Row("user", new[] { Finish("one", "{\"task\":{},\"task\":{}}") })).Diagnostic);
        var ok = a.Read(Row("user", new[] { Finish("one") }, new { task = new { id = 1, status = "deleted" } }));
        Assert.Equal(ClaudeTaskStatus.Deleted, ok.Effects[1].TaskStatus);
    }

    [Fact]
    public void InvalidSnapshotDoesNotPublishPartialTaskState()
    {
        using var a = Adapter();
        object[] invalid = [
            new{tasks=Enumerable.Range(0,101).Select(i=>new{id=i,status="pending"}).ToArray()},
            new{tasks=new[]{new{id="one",status="unknown"}}},
            new{tasks=new[]{new{id="one",status="deleted"}}},
            new{tasks=new[]{new{id=-1,status="pending"}}},
            new{tasks=new[]{new{id="",status="pending"}}},
            new{tasks=Array.Empty<object>(),merge=true}
        ];
        for (int i = 0; i < invalid.Length; i++)
        {
            var id = "list-" + i;
            a.Read(Row("assistant", new[] { Call(id, "TaskList") }));
            Assert.Single(a.Read(Row("user", new[] { Finish(id) }, invalid[i])).Effects);
        }
        a.Read(Row("assistant", new[] { Call("todo", "TodoWrite") }));
        var todo = a.Read(Row("user", new[] { Finish("todo") }, new { newTodos = new[] { new { id = "one", status = "pending" } } }));
        Assert.Equal(ClaudeEffectKind.TaskSnapshot, todo.Effects[1].Kind);
        Assert.Equal(ClaudeTaskStatus.Pending, todo.Effects[2].TaskStatus);
    }

    [Fact]
    public void MissingTaskIdentityOrUnknownStatusDoesNotCreateReport()
    {
        using var a = Adapter();
        object[] invalid = [new { task = new { status = "completed" } }, new { task = new { id = "one", status = "unrecognized" } }];
        for (int i = 0; i < invalid.Length; i++)
        {
            string id = "get-" + i;
            a.Read(Row("assistant", new[] { Call(id, "TaskGet") }));
            Assert.Single(a.Read(Row("user", new[] { Finish(id) }, invalid[i])).Effects);
        }
    }

    [Fact]
    public void MissingNestedAndInvalidNotificationFieldsDoNotEndWork()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("agent", "Agent") }));
        a.Read(Row("user", new[] { Finish("agent") }, new { status = "async_launched" }));
        string[] invalid = [
            "<status>completed</status>",
            "<tool-use-id>agent</tool-use-id>",
            "<tool-use-id><x>agent</x></tool-use-id><status>completed</status>",
            "<tool-use-id>agent</tool-use-id><status><x>completed</x></status>",
            "<tool-use-id>agent</tool-use-id><status>running</status>",
            "<tool-use-id></tool-use-id><status>completed</status>",
            "<tool-use-id>agent</tool-use-id><tool-use-id>other</tool-use-id><status>completed</status>"
        ];
        foreach (var fields in invalid)
            Assert.Empty(a.Read(Row("user", "<task-notification>" + fields + "</task-notification>")).Effects);
        Assert.Equal(ClaudeEffectKind.SubagentEnded, Assert.Single(a.Read(Row("user",
            "<task-notification><tool-use-id>agent</tool-use-id><status>completed</status></task-notification>")).Effects).Kind);
    }

    [Fact]
    public void NestedArrayDuplicatePropertyIsRejected()
    {
        using var a = Adapter();
        Assert.Equal("invalid-schema", a.Read(Encoding.UTF8.GetBytes("{\"ignored\":[{\"x\":1,\"x\":2}]}")).Diagnostic);
    }

    [Fact]
    public void SiblingParentAndCaseMismatchedPathsAreNotInAuthorizedScope()
    {
        using var a = Adapter();
        var parent = Directory.GetParent(root)!.FullName;
        Assert.Equal("cwd-scope", a.Read(Row("user", "text", cwd: parent)).Diagnostic);
        Assert.Equal("cwd-scope", a.Read(Row("user", "text", cwd: root + "-sibling")).Diagnostic);
        var differentCase = Path.Combine(parent, Path.GetFileName(root).ToUpperInvariant());
        Assert.Equal("cwd-scope", a.Read(Row("user", "text", cwd: differentCase)).Diagnostic);
        Assert.Equal(RowStatus.Accepted, a.Read(Row("user", "text", cwd: Path.Combine(root, "child", ".."))).Status);
    }

    [Fact]
    public void NamespacedNotificationCannotBeMistakenForTerminalProviderMarker()
    {
        using var a = Adapter();
        a.Read(Row("assistant", new[] { Call("agent", "Agent") }));
        a.Read(Row("user", new[] { Finish("agent") }, new { status = "async_launched" }));
        Assert.Empty(a.Read(Row("user", "<task-notification xmlns=\"urn:fixture\"><tool-use-id>agent</tool-use-id><status>completed</status></task-notification>")).Effects);
        Assert.Equal(ClaudeEffectKind.SubagentEnded, Assert.Single(a.Read(Row("user",
            "<task-notification><tool-use-id>agent</tool-use-id><status>completed</status></task-notification>")).Effects).Kind);
    }


    [Fact]
    public void AuthorizedFilesystemRootDoesNotRequireAnExtraSeparator()
    {
        // Synthetic row only: no filesystem-root enumeration or file reads.
        var volume = Path.GetPathRoot(root)!;
        using var a = new ClaudeAdapter(scope, source, provider, volume, key);
        Assert.Equal(RowStatus.Accepted, a.Read(Row("user", "fixture", cwd: volume)).Status);
        Assert.Equal(RowStatus.Accepted, a.Read(Row("user", "fixture", cwd: root)).Status);
    }

    public void Dispose() => Directory.Delete(root, true);
}
