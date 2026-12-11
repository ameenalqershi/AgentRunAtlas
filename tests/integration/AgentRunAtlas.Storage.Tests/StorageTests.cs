using AgentRunAtlas.Domain;
using AgentRunAtlas.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Storage.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-storage-").FullName;
    private readonly SourceScope scope = new(new(Guid.NewGuid()),new(Guid.NewGuid()),AgentProvider.CodexCli,new(Guid.NewGuid()));
    private readonly AtlasId session = new(Guid.NewGuid());
    private string Db => Path.Combine(root,"state.db");
    private AgentEvent Event(long position, EventKind kind = EventKind.SessionStarted, int ingestionSeconds = 0, SourceScope? source = null)
    {
        var s = source ?? scope;
        return new(SchemaVersion.Current,new(new SessionKey(s.DeviceId,s.ProjectId,s.Provider,session),s.Generation,position),
            kind,new EventTimes(null,DateTimeOffset.UnixEpoch.AddSeconds(ingestionSeconds),SourceTimeKind.Unknown),new(EvidenceKind.Observed));
    }

    [Fact]
    public void CommitRestartReplayConflictAndStale()
    {
        var store = new SqliteEventStore(Db);
        Assert.Equal(new CommitResult(CommitStatus.Committed,20),store.Commit(scope,0,20,[Event(0),Event(10)]));
        store = new SqliteEventStore(Db);
        Assert.Equal(20,store.GetCursor(scope));
        Assert.Equal(2,store.GetSessionEventCount(scope,session));
        Assert.Equal(CommitStatus.Replayed,store.Commit(scope,0,20,[Event(0,ingestionSeconds:5),Event(10)]).Status);
        Assert.Equal(CommitStatus.ConflictingReplay,store.Commit(scope,0,20,[Event(0,EventKind.SessionIdle),Event(10)]).Status);
        Assert.Equal(CommitStatus.StaleCursor,store.Commit(scope,0,30,[Event(0)]).Status);
        Assert.Equal(2,store.GetSessionEventCount(scope,session));
        Assert.Equal(CommitStatus.Committed,store.Commit(scope,20,40,[Event(20)]).Status);
        Assert.Equal(new CommitResult(CommitStatus.Replayed,40),store.Commit(scope,0,20,[Event(0),Event(10)]));
        Assert.Equal(3,store.GetSessionEventCount(scope,session));
    }

    [Fact]
    public void TransactionRollsBackEventsProjectionReceiptAndCursor()
    {
        var store = new SqliteEventStore(Db);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_cursor BEFORE INSERT ON cursors BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(()=>store.Commit(scope,0,20,[Event(0),Event(10)]));
        Assert.Equal(0,store.GetCursor(scope));
        Assert.Equal(0,store.GetSessionEventCount(scope,session));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT (SELECT count(*) FROM events)+(SELECT count(*) FROM batches);";
            Assert.Equal(0L,cmd.ExecuteScalar());
            cmd.CommandText = "DROP TRIGGER reject_cursor;";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(CommitStatus.Committed,new SqliteEventStore(Db).Commit(scope,0,20,[Event(0),Event(10)]).Status);
    }

    [Fact]
    public void RejectInvalidScopeOrderAndRange()
    {
        var store = new SqliteEventStore(Db);
        var other = new SourceScope(scope.DeviceId,new(Guid.NewGuid()),scope.Provider,scope.Generation);
        Assert.Throws<ArgumentException>(()=>store.Commit(scope,0,20,[Event(0,source:other)]));
        Assert.Throws<ArgumentException>(()=>store.Commit(scope,0,20,[Event(10),Event(0)]));
        Assert.Throws<ArgumentException>(()=>store.Commit(scope,0,20,[Event(0),Event(0)]));
        Assert.Throws<ArgumentException>(()=>store.Commit(scope,0,20,[Event(20)]));
        Assert.Throws<ArgumentException>(()=>store.Commit(scope,0,20,[]));
        Assert.Equal(0,store.GetCursor(scope));
    }

    [Fact]
    public void GenerationAndProjectIsolation()
    {
        var store = new SqliteEventStore(Db);
        var other = new SourceScope(scope.DeviceId,new(Guid.NewGuid()),scope.Provider,scope.Generation);
        var rotated = new SourceScope(scope.DeviceId,scope.ProjectId,scope.Provider,new(Guid.NewGuid()));
        store.Commit(scope,0,20,[Event(0)]);
        store.Commit(other,0,30,[Event(0,source:other)]);
        store.Commit(rotated,0,10,[Event(0,source:rotated)]);
        Assert.Equal(20,store.GetCursor(scope));
        Assert.Equal(30,store.GetCursor(other));
        Assert.Equal(10,store.GetCursor(rotated));
        Assert.Equal(1,store.GetSessionEventCount(scope,session));
        Assert.Equal(1,store.GetSessionEventCount(other,session));
        Assert.Equal(1,store.GetSessionEventCount(rotated,session));
    }

    [Fact]
    public async Task ConcurrentCommitHasOneWinner()
    {
        var store = new SqliteEventStore(Db);
        var results = await Task.WhenAll(Task.Run(()=>store.Commit(scope,0,20,[Event(0)])),Task.Run(()=>store.Commit(scope,0,20,[Event(0)])));
        Assert.Single(results,x=>x.Status==CommitStatus.Committed);
        Assert.Single(results,x=>x.Status==CommitStatus.Replayed);
        Assert.Equal(1,store.GetSessionEventCount(scope,session));
    }

    [Fact]
    public void ExistingCursorSurvivesFailedAdvance()
    {
        var store = new SqliteEventStore(Db);
        store.Commit(scope,0,10,[Event(0)]);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_update BEFORE UPDATE ON cursors BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(()=>store.Commit(scope,10,20,[Event(10)]));
        var reopened = new SqliteEventStore(Db);
        Assert.Equal(10,reopened.GetCursor(scope));
        Assert.Equal(1,reopened.GetSessionEventCount(scope,session));
    }

    [Fact]
    public async Task ConflictingConcurrentWritersDoNotDuplicate()
    {
        var store = new SqliteEventStore(Db);
        var results = await Task.WhenAll(Task.Run(()=>store.Commit(scope,0,20,[Event(0)])),
            Task.Run(()=>store.Commit(scope,0,20,[Event(0,EventKind.SessionIdle)])));
        Assert.Single(results,x=>x.Status==CommitStatus.Committed);
        Assert.Single(results,x=>x.Status==CommitStatus.ConflictingReplay);
        Assert.Equal(1,store.GetSessionEventCount(scope,session));
    }

    public void Dispose()=>Directory.Delete(root,true);
}
