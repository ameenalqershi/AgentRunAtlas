using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Monitoring.Tests;

public sealed partial class StoreScenarios : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("atlas-monitor-").FullName;
    private readonly byte[] key = Enumerable.Repeat((byte)19, 32).ToArray();
    private static AtlasId Id() => new(Guid.NewGuid());
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private readonly SessionKey session = new(Id(), Id(), AgentProvider.CodexCli, Id());
    private readonly AtlasId feed = Id(), turn = Id();
    private string Database => Path.Combine(directory, "monitor.sqlite");
    private SessionMonitorStore Open() => new(Database, key);
    private MonitorPage Start() => new(session, feed, 0, 1, [new(Id(), MonitorSignal.TurnStarted, Now, TurnId: turn)]);

    [Fact]
    public async Task Transaction_failure_and_concurrent_retry_preserve_one_projection_and_checkpoint()
    {
        var page = Start();
        using (var store = Open())
        {
            Sql("CREATE TRIGGER reject_monitor BEFORE INSERT ON monitor_feed BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;");
            Assert.Throws<SqliteException>(() => store.Apply(page, Now));
            Assert.Equal(0, store.ReadPosition(session, feed));
            Assert.Empty(store.ReadState(session).Work);
            Sql("DROP TRIGGER reject_monitor;");
        }
        using var first = Open();
        using var second = Open();
        using var barrier = new ManualResetEventSlim();
        var tasks = new[] { first, second }.Select(store => Task.Run(() => { barrier.Wait(); return store.Apply(page, Now); })).ToArray();
        barrier.Set();
        var results = await Task.WhenAll(tasks);
        Assert.Contains(MonitorCommit.Applied, results);
        Assert.Contains(MonitorCommit.Replayed, results);
        Assert.Equal(1, first.ReadPosition(session, feed));
        Assert.Single(first.ReadState(session).Work);
        // Duplicates from another authorized feed are consumed without refreshing activity.
        var copy = page with { Feed = Id() };
        first.Apply(copy, Now.AddHours(1));
        Assert.Equal(Now, first.ReadState(session).LastActivityAt);
        Assert.Equal(1, first.ReadPosition(session, copy.Feed));
        Assert.Throws<InvalidDataException>(() => first.Apply(new(session, feed, 1, 2,
            [page.Events[0] with { Signal = MonitorSignal.TurnFailed }]), Now));
        Assert.Equal(1, first.ReadPosition(session, feed));
        var changedReplay = page with { Events = [new(Id(), MonitorSignal.TurnStarted, TurnId: Id())] };
        Assert.Throws<InvalidOperationException>(() => first.Apply(changedReplay, Now));
    }

    [Fact]
    public void Scope_collision_restart_staleness_and_authenticated_state_remain_distinct()
    {
        var page = Start();
        var claude = new SessionKey(session.DeviceId, session.ProjectId, AgentProvider.ClaudeCode, session.SessionId);
        var project = new SessionKey(session.DeviceId, Id(), session.Provider, session.SessionId);
        using (var store = Open())
        {
            store.Apply(page, Now);
            store.Apply(page with { Session = claude }, Now, historical: true);
            store.Apply(page with { Session = project }, Now, historical: true);
        }
        using (var store = Open())
        {
            Assert.Equal(ObservedSessionStatus.Active, store.Read(session, Now, TimeSpan.FromMinutes(1)).Status);
            Assert.Equal(ObservationFreshness.Historical, store.Read(claude, Now, TimeSpan.FromMinutes(1)).Freshness);
            Assert.Equal(ObservationFreshness.Historical, store.Read(project, Now, TimeSpan.FromMinutes(1)).Freshness);
            Assert.Equal(ObservedSessionStatus.Unknown, store.Read(session, Now.AddMinutes(2), TimeSpan.FromMinutes(1)).Status);
            store.Apply(new(session, feed, 1, 2, [new(Id(), MonitorSignal.TurnCompleted, Now.AddSeconds(2), TurnId: turn)]), Now.AddSeconds(2));
            Assert.Equal(ObservedWorkStatus.Completed, Assert.Single(store.ReadState(session).Work).ReportedStatus);
            Assert.Equal(ObservedWorkStatus.Running, Assert.Single(store.ReadState(claude).Work).ReportedStatus);
        }
        using (var wrongKey = new SessionMonitorStore(Database, new byte[32]))
            Assert.Throws<InvalidDataException>(() => wrongKey.ReadState(session));
        Sql("UPDATE monitor_feed SET position=position+1;");
        using var reopened = Open();
        Assert.Throws<InvalidDataException>(() => reopened.ReadPosition(session, feed));
    }

    [Fact]
    public void Cancellation_capacity_and_invalid_relationship_do_not_advance_the_consumer()
    {
        using var store = Open();
        var page = Start();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => store.Apply(page, Now, cancellationToken: cancelled.Token));
        Assert.Equal(0, store.ReadPosition(session, feed));
        var full = new MonitorPage(session, feed, 0, 512, Enumerable.Range(0, 512)
            .Select(_ => new MonitorEvent(Id(), MonitorSignal.TurnStarted, Now, TurnId: Id())).ToArray());
        store.Apply(full, Now);
        var before = JsonSerializer.Serialize(store.ReadState(session));
        Assert.Throws<InvalidOperationException>(() => store.Apply(new(session, feed, 512, 513,
            [new(Id(), MonitorSignal.TurnStarted, TurnId: Id())]), Now));
        Assert.Equal(512, store.ReadPosition(session, feed));
        Assert.Equal(before, JsonSerializer.Serialize(store.ReadState(session)));
        var foreign = new SessionKey(session.DeviceId, Id(), session.Provider, Id());
        Assert.Throws<ArgumentException>(() => store.Apply(new(session, feed, 512, 513,
            [new(Id(), MonitorSignal.SessionObserved, Parent: foreign)]), Now));
        Assert.Equal(512, store.ReadPosition(session, feed));
    }

    private void Sql(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
    public void Dispose() => Directory.Delete(directory, true);
}
