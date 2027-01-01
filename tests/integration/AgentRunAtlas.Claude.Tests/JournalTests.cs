using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using Microsoft.Data.Sqlite;
namespace AgentRunAtlas.Providers.Claude.Tests;

internal static class JournalCrash
{
    internal static readonly SessionKey Scope = new(new(Guid.Parse("10000000-0000-0000-0000-000000000001")),
        new(Guid.Parse("10000000-0000-0000-0000-000000000002")), AgentProvider.ClaudeCode, new(Guid.Parse("10000000-0000-0000-0000-000000000003")));
    internal static readonly AtlasId Generation = new(Guid.Parse("10000000-0000-0000-0000-000000000004"));
    internal static readonly Guid Provider = Guid.Parse("10000000-0000-0000-0000-000000000005");
    internal static byte[] Key => Enumerable.Repeat((byte)7, 32).ToArray();
    internal static byte[] Start(string root) => Row(root, "assistant", new[] { new { type = "tool_use", id = "call-secret", name = "TaskUpdate", input = new { taskId = "task-secret" } } },
        Guid.Parse("10000000-0000-0000-0000-000000000006"));
    internal static byte[] Finish(string root) => Row(root, "user", new[] { new { type = "tool_result", tool_use_id = "call-secret", content = "SYNTHETIC-PRIVATE-OUTPUT" } },
        Guid.Parse("10000000-0000-0000-0000-000000000007"), new { task = new { id = "task-secret", status = "completed" } });
    internal static byte[] Row(string root, string type, object content, Guid id, object? result = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type, sessionId = Provider, uuid = id, cwd = root, message = new { content }, toolUseResult = result, timestamp = "2026-01-01T00:00:00Z" });
    public static int Main(string[] args)
    {
        if (args.Length != 5 || args[0] is not ("journal-crash" or "gap-crash"))
            return 2;
        using var journal = new ClaudeJournal(args[1], Scope, Generation, Provider, args[2], Key, committed =>
        {
            if (committed != (args[3] == "after"))
                return;
            File.WriteAllText(args[4], args[3]);
            Process.GetCurrentProcess().Kill();
        });
        var row = Finish(args[2]);
        var start = Start(args[2]).Length + 1;
        if (args[0] == "gap-crash")
            journal.AppendGap(start, start + 32, ClaudeGapKind.OversizedRecord, true);
        else
            journal.Append(start, start + row.Length + 1, row);
        return 3;
    }
}

public sealed class JournalTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-claude-journal-").FullName;
    private string Db => Path.Combine(root, "journal.sqlite");
    private ClaudeJournal Open() => new(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key);
    private long Seed()
    {
        using var j = Open();
        Assert.Equal(0, j.Cursor);
        var row = JournalCrash.Start(root);
        var end = row.Length + 1;
        var result = j.Append(0, end, row);
        Assert.Equal(JournalStatus.Committed, result.Status);
        Assert.Equal(ClaudeEffectKind.ToolStarted, Assert.Single(result.Result!.Effects).Kind);
        return end;
    }
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task RealProcessKillRecoversAtomicCursorCorrelationAndEffects(string timing)
    {
        long start = Seed();
        var row = JournalCrash.Finish(root);
        long end = start + row.Length + 1;
        var marker = Path.Combine(root, "marker");
        using var child = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, ArgumentList = { typeof(JournalCrash).Assembly.Location, "journal-crash", Db, root, timing, marker } })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(timing, File.ReadAllText(marker));
        using var j = Open();
        Assert.Equal(timing == "before" ? start : end, j.Cursor);
        var recoveredPage = j.ReadCommitted(start);
        if (timing == "before")
            Assert.Empty(recoveredPage.Records);
        else
            Assert.Equal(new[] { ClaudeEffectKind.ToolCompleted, ClaudeEffectKind.TaskReported },
            Assert.Single(recoveredPage.Records).Result.Effects.Select(e => e.Kind));
        var result = j.Append(start, end, row);
        Assert.Equal(timing == "before" ? JournalStatus.Committed : JournalStatus.Replayed, result.Status);
        Assert.Equal(new[] { ClaudeEffectKind.ToolCompleted, ClaudeEffectKind.TaskReported }, result.Result!.Effects.Select(x => x.Kind));
        Assert.Equal(ClaudeTaskStatus.Completed, result.Result.Effects[1].TaskStatus);
        Assert.Equal(end, j.Cursor);
        var replay = j.Append(start, end, row);
        Assert.Equal(JournalStatus.Replayed, replay.Status);
        Assert.Equal(result.Result.Effects, replay.Result!.Effects);
        var duplicate = j.Append(end, end + row.Length + 1, row);
        Assert.Equal(RowStatus.Duplicate, duplicate.Result!.Status);
        Assert.Empty(duplicate.Result.Effects);
        foreach (var file in Directory.EnumerateFiles(root, "journal.sqlite*"))
        {
            string data = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain("SYNTHETIC-PRIVATE-OUTPUT", data);
            Assert.DoesNotContain("task-secret", data);
            Assert.DoesNotContain("call-secret", data);
            Assert.DoesNotContain(root, data);
        }
    }
    [Fact]
    public void FailedWriteRollsBackReceiptStateAndCursor()
    {
        long start = Seed();
        var row = JournalCrash.Finish(root);
        long end = start + row.Length + 1;
        using var a = Open();
        using var b = Open();
        Execute("CREATE TRIGGER fail_cursor BEFORE UPDATE ON claude_cursor BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        Assert.Throws<SqliteException>(() => a.Append(start, end, row));
        Assert.Equal(start, b.Cursor);
        Execute("DROP TRIGGER fail_cursor");
        Assert.Equal(JournalStatus.Committed, b.Append(start, end, row).Status);
        Assert.Equal(JournalStatus.Replayed, a.Append(start, end, row).Status);
        Assert.Equal(JournalStatus.Conflict, a.Append(end + 1, end + row.Length + 2, row).Status);
        Assert.Equal(JournalStatus.Conflict, a.Append(start, end + 1, row).Status);
        var changed = (byte[])row.Clone();
        changed[0] = (byte)'!';
        Assert.Equal(JournalStatus.Conflict, a.Append(start, end, changed).Status);
    }
    [Fact]
    public void RejectedRecordIsReceiptedAndInvalidFramingRejected()
    {
        using var j = Open();
        byte[] invalid = [0xff];
        var bad = j.Append(0, 2, invalid);
        Assert.Equal(RowStatus.Rejected, bad.Result!.Status);
        Assert.Equal(2, j.Cursor);
        var replay = j.Append(0, 2, invalid);
        Assert.Equal(RowStatus.Rejected, replay.Result!.Status);
        Assert.Throws<ArgumentException>(() => j.Append(2, 2, invalid));
        Assert.Throws<ArgumentException>(() => j.Append(2, 5, new byte[ClaudeAdapter.MaxRowBytes + 1]));
        Assert.Throws<ArgumentException>(() => new ClaudeJournal("relative", JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key));
        j.Dispose();
        j.Dispose();
        Assert.Throws<ObjectDisposedException>(() => j.Append(2, 4, invalid));
        Assert.Throws<ObjectDisposedException>(() => j.Cursor);
    }
    [Fact]
    public void ScopeKeyAndTamperedStateFailClosed()
    {
        Seed();
        using (var wrong = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, new byte[32]))
            Assert.Throws<UnauthorizedAccessException>(() => wrong.Cursor);
        using (var foreign = new ClaudeJournal(Db, JournalCrash.Scope, new(Guid.NewGuid()), JournalCrash.Provider, root, JournalCrash.Key))
            Assert.Equal(0, foreign.Cursor);
        using var j = Open();
        Execute("UPDATE claude_cursor SET mac=zeroblob(32)");
        Assert.Throws<InvalidDataException>(() => j.Cursor);
    }
    [Fact]
    public void ReceiptTamperingCannotBeReplayedAsValidEvidence()
    {
        long end = Seed();
        using var j = Open();
        Execute("UPDATE claude_receipt SET payload=x'7b7d'");
        Assert.Throws<InvalidDataException>(() => j.Append(0, end, JournalCrash.Start(root)));
    }
    [Fact]
    public void OwnerRecordQuotaStopsWithoutAdvancingAndCanResume()
    {
        long start = Seed();
        var row = JournalCrash.Finish(root);
        long end = start + row.Length + 1;
        using (var limited = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key, recordBudget: 1))
        {
            Assert.Equal(JournalStatus.Capacity, limited.Append(start, end, row).Status);
            Assert.Equal(start, limited.Cursor);
            Assert.Equal(JournalStatus.Replayed, limited.Append(0, start, JournalCrash.Start(root)).Status);
        }
        using var j = Open();
        Assert.Equal(JournalStatus.Committed, j.Append(start, end, row).Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key, recordBudget: 0));
        Assert.Throws<ArgumentException>(() => j.Append(end, end + 2, new byte[] { 10 }));
        Assert.Throws<ArgumentException>(() => j.Append(-1, 1, new byte[] { 1 }));
        Assert.Throws<ArgumentException>(() => j.Append(end, end + 4, new byte[] { 1 }));
    }
    [Theory]
    [InlineData("position=0")]
    [InlineData("records=0")]
    [InlineData("records=32769")]
    [InlineData("state=zeroblob(0)")]
    [InlineData("state=zeroblob(4194305)")]
    public void InvalidCheckpointBoundsAreRejected(string mutation)
    {
        Seed();
        Execute("UPDATE claude_cursor SET " + mutation);
        using var journal = Open();
        Assert.Throws<InvalidDataException>(() => journal.Cursor);
    }
    [Fact]
    public void MissingReceiptAndExcessivePayloadCannotBeAcceptedAsReplay()
    {
        var end = Seed();
        using var journal = Open();
        Execute("UPDATE claude_receipt SET payload=zeroblob(4194305)");
        Assert.Throws<InvalidDataException>(() => journal.Append(0, end, JournalCrash.Start(root)));
        Execute("DELETE FROM claude_receipt");
        Assert.Equal(JournalStatus.Conflict, journal.Append(0, end, JournalCrash.Start(root)).Status);
    }
    [Fact]
    public void AdapterCapacityDoesNotPersistARejectedTransition()
    {
        using var j = Open();
        long pos = 0;
        for (int i = 0; i < 2; i++)
        {
            var content = Enumerable.Range(i * 128, 128).Select(x => new { type = "tool_use", id = x.ToString(), name = "Read" }).ToArray();
            var row = JournalCrash.Row(root, "assistant", content, Guid.NewGuid());
            var end = pos + row.Length + 1;
            Assert.Equal(JournalStatus.Committed, j.Append(pos, end, row).Status);
            pos = end;
        }
        var extra = JournalCrash.Row(root, "assistant", new[] { new { type = "tool_use", id = "extra", name = "Read" } }, Guid.NewGuid());
        Assert.Equal(JournalStatus.Capacity, j.Append(pos, pos + extra.Length + 1, extra).Status);
        Assert.Equal(pos, j.Cursor);
        // Explicit interruption, not a guessed completion.
        var stop = JournalCrash.Row(root, "user", "[Request interrupted by user]", Guid.NewGuid());
        Assert.Equal(257, j.Append(pos, pos + stop.Length + 1, stop).Result!.Effects.Count);
        pos += stop.Length + 1;
        Assert.Equal(JournalStatus.Committed, j.Append(pos, pos + extra.Length + 1, extra).Status);
    }
    [Fact]
    public void AuthenticatedStateRoundTripIncludesDetachedAndPending()
    {
        using var a = new ClaudeAdapter(JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key);
        var start = JournalCrash.Row(root, "assistant", new[] { new { type = "tool_use", id = "agent", name = "Agent" } }, Guid.NewGuid());
        var launch = JournalCrash.Row(root, "user", new[] { new { type = "tool_result", tool_use_id = "agent" } }, Guid.NewGuid(), new { status = "async_launched" });
        a.Read(start);
        a.Read(launch);
        a.Read(JournalCrash.Start(root));
        var bytes = a.CaptureState();
        using var b = new ClaudeAdapter(JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key);
        b.RestoreState(bytes);
        Assert.Equal(RowStatus.Duplicate, b.Read(start).Status);
        Assert.Equal(ClaudeTaskStatus.Completed, b.Read(JournalCrash.Finish(root)).Effects[1].TaskStatus);
        var notification = JournalCrash.Row(root, "user", "<task-notification><tool-use-id>agent</tool-use-id><status>completed</status></task-notification>", Guid.NewGuid());
        Assert.Equal(ClaudeEffectKind.SubagentEnded, Assert.Single(b.Read(notification).Effects).Kind);
        Assert.Throws<InvalidDataException>(() => b.RestoreState("null"u8.ToArray()));
        a.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.CaptureState());
        Assert.Throws<ObjectDisposedException>(() => a.RestoreState(bytes));
    }
    [Fact]
    public void ExplicitCommitCallbacksObserveTransactionBoundary()
    {
        var observations = new List<bool>();
        using var j = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key,
            committed => observations.Add(committed));
        var row = JournalCrash.Start(root);
        Assert.Equal(JournalStatus.Committed, j.Append(0, row.Length + 2, row).Status);
        Assert.Equal(new[] { false, true }, observations);
    }

    [Fact]
    public void InaccessibleDatabaseDoesNotSilentlyCreateUntrackedState()
    {
        Assert.Throws<SqliteException>(() => new ClaudeJournal(Path.Combine(root, "missing", "journal.sqlite"),
            JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key));
    }

    [Fact]
    public void StateRestoreRejectsUnsupportedOversizedAndInconsistentSnapshots()
    {
        using var a = new ClaudeAdapter(JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key);
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        object Pending(Guid call, int task = 0) => new { Id = call, Subagent = false, Task = task, ProposedTask = (Guid?)null, PartialTodo = false };
        byte[] State(Guid[]? seen, Guid[]? calls, Guid[]? detached, object[]? pending, int version = 1) =>
            JsonSerializer.SerializeToUtf8Bytes(new { Version = version, Seen = seen, Calls = calls, Detached = detached, Pending = pending, TurnActive = false });
        byte[][] invalid = [
            State([],[],[],[],2),State(null,[],[],[]),State([],null,[],[]),State([],[],null,[]),State([],[],[],null),
            State(new Guid[ClaudeAdapter.MaxSeen+1],[],[],[]),State([],new Guid[ClaudeAdapter.MaxSeen+1],[],[]),
            State([],[],new Guid[ClaudeAdapter.MaxPending+1],[]),
            State([],[],[],Enumerable.Repeat(Pending(id),ClaudeAdapter.MaxPending+1).ToArray()),
            State([id,id],[],[],[]),State([],[id,id],[],[]),State([],[id],[id,id],[]),
            State([],[],[id],[]),State([],[],[],[Pending(id)]),
            State([],[id],[id],[Pending(id)]),State([],[other],[],[Pending(other,99)])
        ];
        foreach (var snapshot in invalid)
            Assert.Throws<InvalidDataException>(() => a.RestoreState(snapshot));
        Assert.Equal(ClaudeEffectKind.ToolStarted, Assert.Single(a.Read(JournalCrash.Start(root)).Effects).Kind);
    }
    [Fact]
    public void PayloadQuotaPreventsBothLargeStateAndLargeReceiptWrites()
    {
        var row = JournalCrash.Start(root);
        using (var tooSmall = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root,
            JournalCrash.Key, payloadBudget: 1))
        {
            Assert.Equal(JournalStatus.Capacity, tooSmall.Append(0, row.Length + 1, row).Status);
            Assert.Equal(0, tooSmall.Cursor);
        }
        // A dense result snapshot can exceed the compact state. Derive the budget
        // from the actual normalized bytes, without persisting the raw input.
        var start = JournalCrash.Row(root, "assistant", new[] { new { type = "tool_use", id = "list", name = "TaskList" } }, Guid.NewGuid());
        var finish = JournalCrash.Row(root, "user", new[] { new { type = "tool_result", tool_use_id = "list" } }, Guid.NewGuid(),
            new { tasks = Enumerable.Range(1, 100).Select(i => new { id = i, status = "completed" }).ToArray() });
        using var adapter = new ClaudeAdapter(JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key);
        var first = adapter.Read(start);
        int firstState = adapter.CaptureState().Length;
        var second = adapter.Read(finish);
        int secondState = adapter.CaptureState().Length;
        int bound = Math.Max(Math.Max(firstState, secondState), JsonSerializer.SerializeToUtf8Bytes(first).Length);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(second).Length > bound);
        using (var limited = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key, payloadBudget: bound))
        {
            long end = start.Length + 1;
            Assert.Equal(JournalStatus.Committed, limited.Append(0, end, start).Status);
            Assert.Equal(JournalStatus.Capacity, limited.Append(end, end + finish.Length + 1, finish).Status);
            Assert.Equal(end, limited.Cursor);
        }
        using var normal = Open();
        Assert.Equal(JournalStatus.Committed, normal.Append(start.Length + 1, start.Length + 1 + finish.Length + 1, finish).Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation,
            JournalCrash.Provider, root, JournalCrash.Key, payloadBudget: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation,
            JournalCrash.Provider, root, JournalCrash.Key, payloadBudget: 4194305));
    }

    [Fact]
    public void AuthenticatedButUnsupportedReceiptFormatIsRejected()
    {
        // Emulates a buggy authorized historical writer, not an attacker with no key.
        long end = Seed();
        byte[] digest, payload = "null"u8.ToArray();
        string binding;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
        db.Open();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT binding,digest FROM claude_cursor JOIN claude_receipt USING(scope)";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            binding = reader.GetString(0);
            digest = (byte[])reader.GetValue(1);
        }
        var macKey = System.Security.Cryptography.HMACSHA256.HashData(JournalCrash.Key, "atlas-claude-journal-v1"u8);
        using var h = System.Security.Cryptography.IncrementalHash.CreateHMAC(System.Security.Cryptography.HashAlgorithmName.SHA256, macKey);
        h.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{binding}|receipt|0|{end}|{digest.Length}|")));
        h.AppendData(digest);
        h.AppendData(payload);
        using (var update = db.CreateCommand())
        {
            update.CommandText = "UPDATE claude_receipt SET payload=$p,mac=$m";
            update.Parameters.AddWithValue("$p", payload);
            update.Parameters.AddWithValue("$m", h.GetHashAndReset());
            update.ExecuteNonQuery();
        }
        using var j = Open();
        Assert.Throws<InvalidDataException>(() => j.Append(0, end, JournalCrash.Start(root)));
    }
    [Fact]
    public void LegacyCheckpointMigrationAndGapInvalidateOnlyKnownWork()
    {
        long start = Seed();
        // Restore the exact legacy table shape; prior receipt and state MAC are unchanged.
        Execute("ALTER TABLE claude_cursor DROP COLUMN discarding");
        using var j = Open();
        Assert.Equal(new ClaudeCheckpoint(start, false), j.ReadCheckpoint());
        var gap = j.AppendGap(start, start + 32, ClaudeGapKind.InvalidJson);
        Assert.Equal(JournalStatus.Committed, gap.Status);
        Assert.Equal(new[] { ClaudeEffectKind.ToolUnknown, ClaudeEffectKind.SourceGap }, gap.Result!.Effects.Select(x => x.Kind));
        Assert.All(gap.Result.Effects, e => Assert.Null(e.At));
        var replay = j.AppendGap(start, start + 32, ClaudeGapKind.InvalidJson);
        Assert.Equal(JournalStatus.Replayed, replay.Status);
        Assert.Equal(gap.Result.Effects, replay.Result!.Effects);
        Assert.Equal(JournalStatus.Conflict, j.AppendGap(start, start + 32, ClaudeGapKind.InvalidEncoding).Status);
        var finish = JournalCrash.Finish(root);
        var after = j.Append(start + 32, start + 33 + finish.Length, finish);
        Assert.Equal(JournalStatus.Committed, after.Status);
        Assert.DoesNotContain(after.Result!.Effects, e => e.Kind is ClaudeEffectKind.ToolCompleted or ClaudeEffectKind.TaskReported);
    }
    [Fact]
    public void OversizedContinuationIsAuthenticatedAndCannotBeSkipped()
    {
        long start = Seed();
        long next = start + 64;
        using (var j = Open())
        {
            Assert.Equal(JournalStatus.Committed, j.AppendGap(start, next, ClaudeGapKind.OversizedRecord, true).Status);
            Assert.Equal(new ClaudeCheckpoint(next, true), j.ReadCheckpoint());
        }
        using (var j = Open())
        {
            Assert.Equal(new ClaudeCheckpoint(next, true), j.ReadCheckpoint());
            var row = JournalCrash.Finish(root);
            Assert.Equal(JournalStatus.Conflict, j.Append(next, next + row.Length + 1, row).Status);
            Assert.Equal(JournalStatus.Conflict, j.AppendGap(next, next + 8, ClaudeGapKind.InvalidJson).Status);
            Assert.Equal(JournalStatus.Conflict, j.AppendGap(start, next, ClaudeGapKind.OversizedRecord, false).Status);
            Assert.Equal(JournalStatus.Committed, j.AppendGap(next, next + 12, ClaudeGapKind.OversizedRecord).Status);
            Assert.Equal(new ClaudeCheckpoint(next + 12, false), j.ReadCheckpoint());
            Assert.Equal(JournalStatus.Committed, j.Append(next + 12, next + 13 + row.Length, row).Status);
        }
        Execute("UPDATE claude_cursor SET discarding=1");
        using var tampered = Open();
        Assert.Throws<InvalidDataException>(() => tampered.ReadCheckpoint());
    }
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task ActualProcessKillDuringGapCommitPreservesDiscardAndReceipt(string timing)
    {
        long start = Seed();
        long end = start + 32;
        var marker = Path.Combine(root, "gap-marker");
        using var child = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, ArgumentList = { typeof(JournalCrash).Assembly.Location, "gap-crash", Db, root, timing, marker } })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(timing, File.ReadAllText(marker));
        using var j = Open();
        Assert.Equal(timing == "before" ? new ClaudeCheckpoint(start, false) : new ClaudeCheckpoint(end, true), j.ReadCheckpoint());
        var result = j.AppendGap(start, end, ClaudeGapKind.OversizedRecord, true);
        Assert.Equal(timing == "before" ? JournalStatus.Committed : JournalStatus.Replayed, result.Status);
        Assert.Equal(new[] { ClaudeEffectKind.ToolUnknown, ClaudeEffectKind.SourceGap }, result.Result!.Effects.Select(e => e.Kind));
        Assert.Equal(new ClaudeCheckpoint(end, true), j.ReadCheckpoint());
    }
    [Fact]
    public void GapWriteFailureAndCapacityDoNotAdvanceCursor()
    {
        long start = Seed();
        using var j = Open();
        Execute("CREATE TRIGGER fail_gap BEFORE UPDATE ON claude_cursor BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        Assert.Throws<SqliteException>(() => j.AppendGap(start, start + 32, ClaudeGapKind.InvalidJson));
        Assert.Equal(new ClaudeCheckpoint(start, false), j.ReadCheckpoint());
        Execute("DROP TRIGGER fail_gap");
        using (var limited = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key, recordBudget: 1))
            Assert.Equal(JournalStatus.Capacity, limited.AppendGap(start, start + 32, ClaudeGapKind.InvalidJson).Status);
        Assert.Equal(start, j.Cursor);
        Assert.Throws<ArgumentException>(() => j.AppendGap(start, start + 32, ClaudeGapKind.InvalidJson, true));
        Assert.Throws<ArgumentException>(() => j.AppendGap(start + 1, start, ClaudeGapKind.InvalidJson));
        Assert.Throws<ArgumentException>(() => j.AppendGap(start, start + 32, (ClaudeGapKind)99));
        Assert.Equal(JournalStatus.Committed, j.AppendGap(start, start + 32, ClaudeGapKind.InvalidJson).Status);
    }

    [Fact]
    public void CommittedPagesPinHistoryAndRecoverMultipleEffectsWithoutTranscript()
    {
        long start = Seed();
        var row = JournalCrash.Finish(root);
        long end = start + row.Length + 1;
        using (var writer = Open())
            Assert.Equal(JournalStatus.Committed, writer.Append(start, end, row).Status);
        using var reader = Open();
        var first = reader.ReadCommitted(0, 1);
        Assert.Equal(end, first.HighWatermark);
        Assert.Equal(start, first.NextOffset);
        Assert.Equal(ClaudeEffectKind.ToolStarted, Assert.Single(Assert.Single(first.Records).Result.Effects).Kind);
        using (var writer = Open())
            Assert.Equal(JournalStatus.Committed, writer.AppendGap(end, end + 8, ClaudeGapKind.InvalidJson).Status);
        var second = reader.ReadCommitted(start, 1, first.HighWatermark);
        Assert.Equal(end, second.NextOffset);
        Assert.Equal(end, second.HighWatermark);
        var receipt = Assert.Single(second.Records);
        Assert.Equal(new[] { ClaudeEffectKind.ToolCompleted, ClaudeEffectKind.TaskReported }, receipt.Result.Effects.Select(e => e.Kind));
        Assert.Equal(receipt.Result.Effects, Assert.Single(reader.ReadCommitted(start, 1, end).Records).Result.Effects);
        Assert.Empty(reader.ReadCommitted(end, 1, end).Records);
        Assert.Equal(ClaudeEffectKind.SourceGap, Assert.Single(Assert.Single(reader.ReadCommitted(end).Records).Result.Effects).Kind);
        Assert.Throws<InvalidDataException>(() => reader.ReadCommitted(start + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadCommitted(0, 513));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadCommitted(end + 9));
    }
    [Fact]
    public void PageRejectsMissingOrModifiedCommittedReceiptsBeforeReturningAnyEffects()
    {
        long start = Seed();
        var row = JournalCrash.Finish(root);
        long end = start + row.Length + 1;
        using var reader = Open();
        reader.Append(start, end, row);
        Execute("UPDATE claude_receipt SET payload=x'7b7d' WHERE start=0");
        Assert.Throws<InvalidDataException>(() => reader.ReadCommitted(0));
        Execute("DELETE FROM claude_receipt WHERE start=0");
        Assert.Throws<InvalidDataException>(() => reader.ReadCommitted(0));
        Assert.Equal(end, reader.Cursor);
    }
    [Fact]
    public void PageIsolationAndWrongKeyFailClosed()
    {
        long start = Seed();
        var foreign = new SessionKey(JournalCrash.Scope.DeviceId, new(Guid.NewGuid()), AgentProvider.ClaudeCode, JournalCrash.Scope.SessionId);
        using var j = new ClaudeJournal(Db, foreign, JournalCrash.Generation, JournalCrash.Provider, root, JournalCrash.Key);
        Assert.Empty(j.ReadCommitted(0).Records);
        j.AppendGap(0, 8, ClaudeGapKind.InvalidJson);
        using var original = Open();
        Assert.Equal(start, original.ReadCommitted(0).HighWatermark);
        using var wrong = new ClaudeJournal(Db, JournalCrash.Scope, JournalCrash.Generation, JournalCrash.Provider, root, new byte[32]);
        Assert.Throws<UnauthorizedAccessException>(() => wrong.ReadCommitted(0));
    }
    [Fact]
    public async Task ConcurrentReaderPinsACompletePrefixWhileAnotherJournalCommits()
    {
        using var reader = Open();
        using var writer = Open();
        for (int i = 0; i < 70; i++)
            Assert.Equal(JournalStatus.Committed, writer.AppendGap(i * 8, i * 8 + 8, ClaudeGapKind.EmptyRecord).Status);
        var first = reader.ReadCommitted(0, 64);
        Assert.Equal(560, first.HighWatermark);
        Assert.Equal(512, first.NextOffset);
        Assert.Equal(64, first.Records.Count);
        await Task.Run(() => { for (int i = 70; i < 90; i++) Assert.Equal(JournalStatus.Committed, writer.AppendGap(i * 8, i * 8 + 8, ClaudeGapKind.InvalidJson).Status); });
        var tail = reader.ReadCommitted(first.NextOffset, 64, first.HighWatermark);
        Assert.Equal(560, tail.NextOffset);
        Assert.Equal(6, tail.Records.Count);
        Assert.Equal(Enumerable.Range(0, 70).Select(i => (long)i * 8), first.Records.Concat(tail.Records).Select(r => r.Start));
        Assert.Equal(70, first.Records.Concat(tail.Records).SelectMany(r => r.Result.Effects).Select(e => e.Id).Distinct().Count());
        Assert.Equal(20, reader.ReadCommitted(560, 64).Records.Count);
    }
    private void Execute(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    public void Dispose() => Directory.Delete(root, true);
}
