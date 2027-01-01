using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
namespace AgentRunAtlas.FileSystem.Tests;

public sealed class DurableTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-fsd-").FullName;
    private string Db => Path.Combine(root, "journal.sqlite");
    private string Source
    {
        get
        {
            var canonical = OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
            return Directory.CreateDirectory(Path.Combine(canonical, "source")).FullName;
        }
    }
    private FileActivityJournal Journal() => new(Db, CrashHarness.Project, CrashHarness.Key);

    [Theory]
    [InlineData("before", 1)]
    [InlineData("after", 2)]
    public async Task KilledChildPreservesAtomicBaselineAndActivity(string timing, int expectedRevision)
    {
        string path = Source;
        File.WriteAllText(Path.Combine(path, "original"), "old");
        using (var journal = Journal())
        using (var monitor = new ProjectFileMonitor(path))
        {
            var first = monitor.RefreshDurable(journal, CrashHarness.Generation);
            Assert.Equal(1, first.Revision);
            Assert.Equal(0, first.ActivityCount);
        }
        const string secret = "SYNTHETIC-PRIVATE-FILE";
        File.Delete(Path.Combine(path, "original"));
        File.WriteAllText(Path.Combine(path, secret), "new");
        string marker = Path.Combine(root, "crash-marker");
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        using var child = Process.Start(new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            ArgumentList ={
            typeof(CrashHarness).Assembly.Location,"fs-crash",path,Db,timing,marker}
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(timing, File.ReadAllText(marker));
        using var reopened = Journal();
        var revisions = reopened.ReadRevisions(CrashHarness.Generation);
        Assert.Equal(expectedRevision, revisions.Count);
        if (timing == "after")
            Assert.Equal(2, reopened.Read(revisions[^1].BatchId).Count);
        using var recovered = new ProjectFileMonitor(path);
        var receipt = recovered.RefreshDurable(reopened, CrashHarness.Generation);
        Assert.Equal(expectedRevision + 1, receipt.Revision);
        Assert.True(receipt.ObservationGap);
        Assert.Equal(timing == "before" ? 2 : 0, receipt.ActivityCount);
        var history = reopened.ReadRevisions(CrashHarness.Generation);
        var changes = history.SelectMany(r => reopened.Read(r.BatchId)).ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Contains(changes, x => x.Kind == FileChangeKind.Created);
        Assert.Contains(changes, x => x.Kind == FileChangeKind.Deleted);
        foreach (var file in Directory.EnumerateFiles(root, "journal.sqlite*"))
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public void IncompleteScanAndFailedTransactionDoNotAdvanceDurableRevision()
    {
        using var journal = Journal();
        string path = Source;
        using var monitor = new ProjectFileMonitor(path, new(directoryBudget: 1));
        Assert.Equal(1, monitor.RefreshDurable(journal, CrashHarness.Generation).Revision);
        Directory.CreateDirectory(Path.Combine(path, "extra"));
        Assert.False(monitor.RefreshDurable(journal, CrashHarness.Generation).Complete);
        Assert.Single(journal.ReadRevisions(CrashHarness.Generation));
        Directory.Delete(Path.Combine(path, "extra"));
        File.WriteAllText(Path.Combine(path, "new"), "new");
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_revision BEFORE INSERT ON fs_revisions BEGIN SELECT RAISE(ABORT,'fixture'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => monitor.RefreshDurable(journal, CrashHarness.Generation));
        Assert.Single(journal.ReadRevisions(CrashHarness.Generation));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TRIGGER reject_revision;";
            cmd.ExecuteNonQuery();
        }
        var recovered = monitor.RefreshDurable(journal, CrashHarness.Generation);
        Assert.Equal(2, recovered.Revision);
        Assert.Equal(1, recovered.ActivityCount);
        Assert.True(recovered.ObservationGap);
    }

    [Fact]
    public void BaselineRejectsWrongKeyAndRootAndIsolatesGenerations()
    {
        using var journal = Journal();
        using var monitor = new ProjectFileMonitor(Source);
        monitor.RefreshDurable(journal, CrashHarness.Generation);
        using var wrong = new FileActivityJournal(Db, CrashHarness.Project, new byte[32]);
        Assert.Throws<UnauthorizedAccessException>(() => monitor.RefreshDurable(wrong, CrashHarness.Generation));
        using var other = new ProjectFileMonitor(Directory.CreateDirectory(Path.Combine(Source, "other")).FullName);
        Assert.Throws<UnauthorizedAccessException>(() => other.RefreshDurable(journal, CrashHarness.Generation));
        var generation = Guid.NewGuid();
        Assert.Empty(journal.ReadRevisions(generation));
        Assert.Equal(1, other.RefreshDurable(journal, generation).Revision);
        using var foreign = new FileActivityJournal(Db, Guid.NewGuid(), CrashHarness.Key);
        Assert.Empty(foreign.ReadRevisions(CrashHarness.Generation));
        Assert.Single(journal.ReadRevisions(CrashHarness.Generation));
    }

    [Fact]
    public void ChangingExclusionPolicyRequiresNewGenerationInsteadOfFalseDeletion()
    {
        using var journal = Journal();
        var path = Source;
        Directory.CreateDirectory(Path.Combine(path, "generated"));
        File.WriteAllText(Path.Combine(path, "generated", "a"), "a");
        using (var old = new ProjectFileMonitor(path))
            Assert.Equal(1, old.RefreshDurable(journal, CrashHarness.Generation).Revision);
        using var changed = new ProjectFileMonitor(path, new(additionalExcluded: ["generated"]));
        Assert.Throws<UnauthorizedAccessException>(() => changed.RefreshDurable(journal, CrashHarness.Generation));
        Assert.Single(journal.ReadRevisions(CrashHarness.Generation));
        Assert.Equal(0, changed.RefreshDurable(journal, Guid.NewGuid()).ActivityCount);
    }

    public void Dispose() => Directory.Delete(root, true);
}
