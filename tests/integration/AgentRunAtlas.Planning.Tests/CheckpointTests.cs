using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
namespace AgentRunAtlas.Planning.Tests;

public sealed class CheckpointTests : IDisposable
{
    private readonly string root;
    private readonly string source;
    private string Db => Path.Combine(root, "checkpoint.sqlite");
    private string Plan => Path.Combine(source, "PLAN.md");
    private const string Initial = "## Service {#service}\n- [ ] SYNTHETIC-PRIVATE-TITLE {#task}\n";
    private static string Changed => Initial.Replace("[ ]", "[x]", StringComparison.Ordinal);
    public CheckpointTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-plan-durable-").FullName;
        root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
        source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
    }
    private PlanCheckpoint Checkpoint() => new(Db, CrashHarness.Project, source, CrashHarness.Key);
    private void Seed()
    {
        File.WriteAllText(Plan, Initial);
        using var cp = Checkpoint();
        using var monitor = new PlanMonitor(CrashHarness.Project, source, cp);
        Assert.Equal(1, monitor.Refresh(CrashHarness.Now).Revision);
    }

    [Theory]
    [InlineData("before", 1)]
    [InlineData("after", 2)]
    public async Task ActualProcessKillBeforeOrAfterCommitRecoversExactly(string timing, int revision)
    {
        Seed();
        File.WriteAllText(Plan, Changed);
        string marker = Path.Combine(root, "marker");
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        using var child = Process.Start(new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            ArgumentList ={
            typeof(CrashHarness).Assembly.Location,"plan-crash",source,Db,timing,marker}
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(timing, File.ReadAllText(marker));
        File.Delete(Plan);
        using var cp = Checkpoint();
        using var monitor = new PlanMonitor(CrashHarness.Project, source, cp);
        var recovered = monitor.Refresh(CrashHarness.Now.AddMinutes(2));
        Assert.Equal(PlanAvailability.Missing, recovered.Availability);
        Assert.True(recovered.Stale);
        Assert.Equal(revision, recovered.Revision);
        Assert.Equal(revision == 1 ? PlanStatus.Pending : PlanStatus.Done, recovered.LastValid!.Components[0].Tasks[0].Status);
        File.WriteAllText(Plan, Changed);
        Assert.Equal(2, monitor.Refresh(CrashHarness.Now.AddMinutes(3)).Revision);
        foreach (var file in Directory.EnumerateFiles(root, "checkpoint.sqlite*"))
            Assert.DoesNotContain("SYNTHETIC-PRIVATE-TITLE", Encoding.UTF8.GetString(File.ReadAllBytes(file)));
    }

    [Fact]
    public void WrongScopeKeyAndTamperingFailClosed()
    {
        Seed();
        using (var wrong = new PlanCheckpoint(Db, CrashHarness.Project, source, new byte[32]))
            Assert.Throws<UnauthorizedAccessException>(() => new PlanMonitor(CrashHarness.Project, source, wrong));
        using (var correct = Checkpoint())
        {
            Assert.Throws<UnauthorizedAccessException>(() => new PlanMonitor(Guid.NewGuid(), source, correct));
            Assert.Throws<UnauthorizedAccessException>(() => new PlanMonitor(CrashHarness.Project, root, correct));
        }
        using (var other = new PlanCheckpoint(Db, Guid.NewGuid(), source, CrashHarness.Key))
            Assert.Null(other.Load());
        Execute("UPDATE plan_checkpoint SET tag=zeroblob(16)");
        using var corrupt = Checkpoint();
        Assert.Throws<InvalidDataException>(() => new PlanMonitor(CrashHarness.Project, source, corrupt));
    }

    [Fact]
    public void FailedWriteNeverPublishesNewRevisionAndRetryWorks()
    {
        Seed();
        using var cp = Checkpoint();
        using var monitor = new PlanMonitor(CrashHarness.Project, source, cp);
        File.WriteAllText(Plan, Changed);
        Execute("CREATE TRIGGER fail_update BEFORE UPDATE ON plan_checkpoint BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        var failed = monitor.Refresh(CrashHarness.Now.AddMinutes(1));
        Assert.Equal("checkpoint-write-failed", failed.Error!.Code);
        Assert.Equal(1, failed.Revision);
        Assert.Equal(PlanStatus.Pending, failed.LastValid!.Components[0].Status);
        Execute("DROP TRIGGER fail_update");
        Assert.Equal(2, monitor.Refresh(CrashHarness.Now.AddMinutes(2)).Revision);
    }

    [Fact]
    public void ConcurrentWriterCannotOverwriteNewerCheckpoint()
    {
        Seed();
        using var first = Checkpoint();
        using var second = Checkpoint();
        using var a = new PlanMonitor(CrashHarness.Project, source, first);
        using var b = new PlanMonitor(CrashHarness.Project, source, second);
        File.WriteAllText(Plan, Changed);
        Assert.Equal(2, a.Refresh(CrashHarness.Now.AddMinutes(1)).Revision);
        File.WriteAllText(Plan, Initial + "tech: another update");
        var rejected = b.Refresh(CrashHarness.Now.AddMinutes(2));
        Assert.Equal("checkpoint-write-failed", rejected.Error!.Code);
        Assert.Equal(1, rejected.Revision);
        Assert.Equal(2, first.Load()!.Revision);
    }

    [Fact]
    public void OversizedOrMalformedCheckpointIsRejectedBeforeDecryption()
    {
        Seed();
        Execute("UPDATE plan_checkpoint SET ciphertext=zeroblob(524289)");
        using var cp = Checkpoint();
        Assert.Throws<InvalidDataException>(() => cp.Load());
        Assert.Throws<ArgumentException>(() => new PlanCheckpoint(Db, Guid.Empty, source, CrashHarness.Key));
        Assert.Throws<ArgumentException>(() => new PlanCheckpoint(Db, CrashHarness.Project, source, new byte[31]));
    }
    [Theory]
    [InlineData("revision=0")]
    [InlineData("accepted=-1")]
    [InlineData("accepted=9223372036854775807")]
    [InlineData("nonce=zeroblob(11)")]
    [InlineData("ciphertext=zeroblob(0)")]
    [InlineData("tag=zeroblob(15)")]
    public void InvalidStoredMetadataIsRejected(string mutation)
    {
        Seed();
        Execute("UPDATE plan_checkpoint SET " + mutation);
        using var cp = Checkpoint();
        Assert.Throws<InvalidDataException>(() => cp.Load());
    }

    [Fact]
    public void MissingOrReboundRowCannotBeSilentlyOverwritten()
    {
        Seed();
        using var cp = Checkpoint();
        using var monitor = new PlanMonitor(CrashHarness.Project, source, cp);
        File.WriteAllText(Plan, Changed);
        Execute("UPDATE plan_checkpoint SET binding='wrong'");
        Assert.Equal("checkpoint-write-failed", monitor.Refresh(CrashHarness.Now).Error!.Code);
        Execute("DELETE FROM plan_checkpoint");
        Assert.Equal("checkpoint-write-failed", monitor.Refresh(CrashHarness.Now).Error!.Code);
        Assert.Null(cp.Load());
        Assert.Throws<ArgumentException>(() => cp.Save(1, 3, CrashHarness.Now, [1]));
        cp.Dispose();
        cp.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cp.Load());
    }

    [Fact]
    public void InvalidAuthenticatedPlanAndInvalidWriteArgumentsFailClosed()
    {
        using var cp = Checkpoint();
        Assert.Throws<ArgumentException>(() => cp.Save(-1, 0, CrashHarness.Now, [1]));
        Assert.Throws<ArgumentException>(() => cp.Save(0, 1, CrashHarness.Now, []));
        Assert.Throws<ArgumentException>(() => cp.Save(0, 1, CrashHarness.Now, new byte[PlanParser.MaxBytes + 1]));
        // Historical authorized writer supplied invalid content; load must revalidate.
        cp.Save(0, 1, CrashHarness.Now, "not a valid plan"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => cp.Load());
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => new PlanCheckpoint(Path.Combine(root, "missing", "db.sqlite"),
            CrashHarness.Project, source, CrashHarness.Key));
    }
    [Fact]
    public void BothTransactionCallbacksObserveCommitBoundaries()
    {
        var observed = new List<bool>();
        using var cp = new PlanCheckpoint(Db, CrashHarness.Project, source, CrashHarness.Key, committed => observed.Add(committed));
        File.WriteAllText(Plan, Initial);
        using var monitor = new PlanMonitor(CrashHarness.Project, source, cp);
        Assert.Equal(1, monitor.Refresh(CrashHarness.Now).Revision);
        Assert.Equal(new[] { false, true }, observed);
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
