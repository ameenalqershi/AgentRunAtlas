using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.FileSystem.Tests;

public sealed class JournalTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-fsj-").FullName;
    private readonly Guid project = Guid.NewGuid();
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private string Db => Path.Combine(root, "activity.sqlite");

    [Fact]
    public void NativeObservedDeltaPersistsWithoutRawPathAndIsProjectScoped()
    {
        const string marker = "SYNTHETIC-PRIVATE-PATH";
        var canonical = OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
        var source = Directory.CreateDirectory(Path.Combine(canonical, "source")).FullName;
        using var monitor = new ProjectFileMonitor(source);
        Assert.True(monitor.Refresh().Complete);
        File.WriteAllText(Path.Combine(source, marker), "synthetic");
        var batch = monitor.Refresh();
        Assert.Single(batch.Activities);
        using (var journal = new FileActivityJournal(Db, project, key))
        {
            Assert.Equal(JournalWrite.Committed, journal.Write(batch));
            Assert.Equal(JournalWrite.Replayed, journal.Write(batch));
            Assert.Equal(JournalWrite.Conflict, journal.Write(batch with { Activities = [new("different", FileChangeKind.Created)] }));
        }
        using var reopened = new FileActivityJournal(Db, project, key);
        var entry = Assert.Single(reopened.Read(batch.BatchId));
        Assert.Equal(FileChangeKind.Created, entry.Kind);
        Assert.Equal(64, entry.PathId.Length);
        using var foreign = new FileActivityJournal(Db, Guid.NewGuid(), key);
        Assert.Empty(foreign.Read(batch.BatchId));
        Assert.Equal(JournalWrite.Committed, foreign.Write(batch));
        Assert.NotEqual(entry.PathId, Assert.Single(foreign.Read(batch.BatchId)).PathId);
        foreach (var path in Directory.EnumerateFiles(root, "activity.sqlite*"))
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TransactionFailureLeavesNoPartialBatchAndRetryWorks()
    {
        using var journal = new FileActivityJournal(Db, project, key);
        var batch = new WatchRefresh(true, WatchCoverage.NativeHints, 1, false, [new("a", FileChangeKind.Created), new("b", FileChangeKind.Modified)]);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_second BEFORE INSERT ON fs_activities WHEN NEW.ordinal=1 BEGIN SELECT RAISE(ABORT,'fixture'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => journal.Write(batch));
        Assert.Empty(journal.Read(batch.BatchId));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TRIGGER fail_second;";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(JournalWrite.Committed, journal.Write(batch));
        Assert.Equal(2, journal.Read(batch.BatchId).Count);
    }
    [Fact]
    public void ActualSqliteFullLeavesNoPartialActivityAndAllowsRetry()
    {
        using var limited = new FileActivityJournal(Db, project, key, 16);
        var batch = new WatchRefresh(true, WatchCoverage.NativeHints, 1, false,
            Enumerable.Range(0, 2000).Select(i => new FileActivity("item-" + i, FileChangeKind.Created)).ToArray());
        var failure = Assert.Throws<SqliteException>(() => limited.Write(batch));
        Assert.Equal(13, failure.SqliteErrorCode);
        Assert.Empty(limited.Read(batch.BatchId));
        using var unrestricted = new FileActivityJournal(Db, project, key);
        Assert.Equal(JournalWrite.Committed, unrestricted.Write(batch));
        Assert.Equal(1024, unrestricted.Read(batch.BatchId, 0, 1024).Count);
        Assert.Equal(976, unrestricted.Read(batch.BatchId, 1024, 1024).Count);
    }

    public void Dispose() { CryptographicOperations.ZeroMemory(key); Directory.Delete(root, true); }
}
