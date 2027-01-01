using System.Diagnostics;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Eventing.Tests;

internal static class ProjectionCrash
{
    internal static readonly SessionKey Scope = new(new(Guid.Parse("50000000-0000-0000-0000-000000000001")), new(Guid.Parse("50000000-0000-0000-0000-000000000002")), AgentProvider.ClaudeCode, new(Guid.Parse("50000000-0000-0000-0000-000000000003")));
    internal static readonly AtlasId Generation = new(Guid.Parse("50000000-0000-0000-0000-000000000004"));
    internal static readonly Guid Provider = Guid.Parse("50000000-0000-0000-0000-000000000005");
    internal static ClaudeJournal Open(string root) => new(Path.Combine(root, "journal.sqlite"), Scope, Generation, Provider, root, new byte[32]);
    public static int Run(string[] args)
    {
        if (args.Length != 3 || args[0] != "projection-crash")
            return 2;
        using var journal = Open(args[1]);
        var projection = new ClaudeReceiptProjection(Path.Combine(args[1], "projection.sqlite"), journal, committed =>
        {
            if (committed != (args[2] == "after"))
                return;
            File.WriteAllText(Path.Combine(args[1], "marker"), args[2]);
            Process.GetCurrentProcess().Kill();
        });
        projection.ApplyNext();
        return 3;
    }
}
public sealed class ProjectionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-projection-").FullName;
    private string Db => Path.Combine(root, "projection.sqlite");
    private ClaudeJournal Open() => ProjectionCrash.Open(root);
    private long Seed(ClaudeJournal journal)
    {
        byte[] Row(string type, object content, object? result = null) => JsonSerializer.SerializeToUtf8Bytes(new
        { type, uuid = Guid.NewGuid(), sessionId = ProjectionCrash.Provider, cwd = root, message = new { content }, toolUseResult = result, timestamp = "2026-01-01T00:00:00Z" });
        var a = Row("assistant", new[] { new { type = "tool_use", id = "private-call", name = "TaskUpdate", input = new { taskId = "private-task" } } });
        var b = Row("user", new[] { new { type = "tool_result", tool_use_id = "private-call", content = "PRIVATE-FIXTURE" } }, new { task = new { id = "private-task", status = "completed" } });
        long first = a.Length + 1, end = first + b.Length + 1;
        Assert.Equal(JournalStatus.Committed, journal.Append(0, first, a).Status);
        Assert.Equal(2, journal.Append(first, end, b).Result!.Effects.Count);
        Assert.Equal(RowStatus.Duplicate, journal.Append(end, end + b.Length + 1, b).Result!.Status);
        return journal.Cursor;
    }
    private long Count(string table)
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + table;
        return (long)cmd.ExecuteScalar()!;
    }
    private void Execute(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task ActualConsumerTerminationRecoversWholeGroupsAndOffset(string timing)
    {
        using var journal = Open();
        long end = Seed(journal);
        _ = new ClaudeReceiptProjection(Db, journal);
        using var child = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, ArgumentList = { typeof(ProjectionCrash).Assembly.Location, "projection-crash", root, timing } })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(timing, File.ReadAllText(Path.Combine(root, "marker")));
        var reopened = new ClaudeReceiptProjection(Db, journal);
        Assert.Equal(timing == "before" ? 0 : end, reopened.Offset);
        Assert.Equal(timing == "before" ? 0 : 3, Count("claude_projection_effect"));
        Assert.Equal(timing == "before" ? 0 : 3, Count("claude_projection_receipt"));
        Assert.Equal(timing == "before" ? ProjectionStatus.Applied : ProjectionStatus.CaughtUp, reopened.ApplyNext().Status);
        Assert.Equal(end, reopened.Offset);
        Assert.Equal(ProjectionStatus.CaughtUp, reopened.ApplyNext().Status);
        Assert.Equal(3, Count("claude_projection_effect"));
        Assert.Equal(3, Count("claude_projection_receipt"));
        Assert.DoesNotContain("PRIVATE-FIXTURE", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Db)));
    }
    [Fact]
    public void FailedCheckpointWriteRollsBackAllEffectsAndCanRetry()
    {
        using var journal = Open();
        long end = Seed(journal);
        var projection = new ClaudeReceiptProjection(Db, journal);
        Execute("CREATE TRIGGER fixture_fail BEFORE INSERT ON claude_projection_cursor BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        Assert.Throws<SqliteException>(() => projection.ApplyNext());
        Assert.Equal(0, projection.Offset);
        Assert.Equal(0, Count("claude_projection_effect"));
        Assert.Equal(0, Count("claude_projection_receipt"));
        Execute("DROP TRIGGER fixture_fail");
        Assert.Equal(new ProjectionProgress(ProjectionStatus.Applied, end, 3, 3), projection.ApplyNext());
    }
    [Fact]
    public async Task TwoConsumersCannotApplySameReceiptTwiceAndOtherScopeRemainsSeparate()
    {
        using var journal = Open();
        long end = Seed(journal);
        var a = new ClaudeReceiptProjection(Db, journal);
        var b = new ClaudeReceiptProjection(Db, journal);
        using var barrier = new Barrier(2);
        var results = await Task.WhenAll(Task.Run(() => { barrier.SignalAndWait(); return a.ApplyNext(); }), Task.Run(() => { barrier.SignalAndWait(); return b.ApplyNext(); }));
        Assert.Single(results, r => r.Status == ProjectionStatus.Applied);
        Assert.Equal(end, a.Offset);
        Assert.Equal(end, b.Offset);
        Assert.Equal(3, Count("claude_projection_effect"));
        var foreign = new SessionKey(ProjectionCrash.Scope.DeviceId, new(Guid.NewGuid()), AgentProvider.ClaudeCode, ProjectionCrash.Scope.SessionId);
        using var other = new ClaudeJournal(Path.Combine(root, "journal.sqlite"), foreign, ProjectionCrash.Generation, ProjectionCrash.Provider, root, new byte[32]);
        other.AppendGap(0, 8, ClaudeGapKind.InvalidJson);
        var isolated = new ClaudeReceiptProjection(Db, other);
        Assert.Equal(0, isolated.Offset);
        Assert.Equal(8, isolated.ApplyNext().Offset);
        Assert.Equal(end, a.Offset);
        Assert.Equal(4, Count("claude_projection_effect"));
        using var wrong = new ClaudeJournal(Path.Combine(root, "journal.sqlite"), ProjectionCrash.Scope, ProjectionCrash.Generation, ProjectionCrash.Provider, root, Enumerable.Repeat((byte)1, 32).ToArray());
        Assert.Throws<UnauthorizedAccessException>(() => new ClaudeReceiptProjection(Db, wrong).ApplyNext());
    }
    [Fact]
    public void TypedReceiptProjectionCoexistsWithNormalizedEventStoreWithoutChangingItsCursor()
    {
        using var journal = Open();
        long end = Seed(journal);
        var store = new AgentRunAtlas.Storage.SqliteEventStore(Db);
        var session = new SessionKey(ProjectionCrash.Scope.DeviceId, ProjectionCrash.Scope.ProjectId, AgentProvider.CodexCli, new(Guid.NewGuid()));
        var generation = new AtlasId(Guid.NewGuid());
        var scope = new AgentRunAtlas.Storage.SourceScope(session.DeviceId, session.ProjectId, session.Provider, generation);
        var value = new AgentEvent(SchemaVersion.Current, new(session, generation, 0), EventKind.SessionStarted,
            new(null, DateTimeOffset.UnixEpoch, SourceTimeKind.Unknown), new(EvidenceKind.Reported));
        Assert.Equal(AgentRunAtlas.Storage.CommitStatus.Committed, store.Commit(scope, new(0), new(10), [value],
            [new(0, 10, AgentRunAtlas.Storage.RangeKind.Event)]).Status);
        var projection = new ClaudeReceiptProjection(Db, journal);
        Assert.Equal(new ProjectionProgress(ProjectionStatus.Applied, end, 3, 3), projection.ApplyNext());
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT payload FROM claude_projection_receipt ORDER BY start";
            using var reader = cmd.ExecuteReader();
            var groups = new List<ClaudeRowResult>();
            while (reader.Read())
                groups.Add(JsonSerializer.Deserialize<ClaudeRowResult>((byte[])reader.GetValue(0))!);
            Assert.Equal(3, groups.Count);
            Assert.Equal(new[] { ClaudeEffectKind.ToolCompleted, ClaudeEffectKind.TaskReported }, groups[1].Effects.Select(e => e.Kind));
            Assert.Equal(RowStatus.Duplicate, groups[2].Status);
            Assert.Empty(groups[2].Effects);
        }
        var reopened = new AgentRunAtlas.Storage.SqliteEventStore(Db);
        Assert.Equal(10, reopened.GetCursor(scope));
        Assert.True(reopened.VerifyCoverage(scope));
        Assert.Single(reopened.ReadCommittedPage(scope, 0, 10).Records);
        Assert.Equal(ProjectionStatus.CaughtUp, new ClaudeReceiptProjection(Db, journal).ApplyNext().Status);
    }
    public void Dispose() => Directory.Delete(root, true);
}
